import html
import re
from urllib.parse import urlparse

from .async_http import parallel_map
from .cache import cached
from ._cf import (
    build_sessions,
    download_image_with_sessions,
    home_sections_from_rows,
    load_cleared_home_pages,
    load_cleared_page,
    request_with_fallback,
)
from ._comments import series_page_comments
from ._errors import exception_is_cloudflare_block, reraise_cloudflare
from ._http import (
    NON_CONTENT_IMAGE_SKIP,
    make_soup,
    strip_html_fast,
    response_text,
)
from ._time_utils import append_release_label
from ._genres import (
    append_marker,
    first_nonempty,
    from_labeled_rows,
    from_ld_json,
    from_link_selectors,
)


_META_TAG_RE = re.compile(r"<meta\b[^>]*>", re.IGNORECASE)
_META_ATTRIBUTE_RE = re.compile(
    r"([^\s=/>]+)\s*=\s*(?:\"([^\"]*)\"|'([^']*)'|([^\s\"'=<>`]+))",
    re.IGNORECASE,
)
_SRCSET_WIDTH_RE = re.compile(r"(\d+)w", re.IGNORECASE)
_SRCSET_DENSITY_RE = re.compile(r"([\d.]+)x", re.IGNORECASE)
_DETAIL_META_KEYS = frozenset(
    {
        "og:title",
        "twitter:title",
        "og:image",
        "twitter:image",
        "og:description",
        "description",
    }
)
_TITLE_NOISE_SELECTORS = ".chapter, .vol, .font-meta, .latest-chap, .desc, .description"
_WS_RE = re.compile(r"\s+")
_TITLE_CHAPTER_SUFFIX_RE = re.compile(r"\s*[-–|]\s*chapter\s*\d+.*$", re.I)
_TITLE_TRAILING_CHAPTER_RE = re.compile(r"\s+chapter\s+\d+\s*$", re.I)
_SEARCH_NORM_RE = re.compile(r"[^a-z0-9]+")
_POST_ID_RE = re.compile(r'"manga_id"\s*:\s*"?(\d+)"?')
_NONCE_RES = (
    re.compile(r'"ajax_nonce"\s*:\s*"([^"]+)"'),
    re.compile(r'"nonce"\s*:\s*"([^"]+)"'),
    re.compile(r'"madara_load_nonce"\s*:\s*"([^"]+)"'),
    re.compile(r"data-nonce=['\"]([^'\"]+)['\"]"),
)
_CHAPTER_IMG_RE = re.compile(
    r'https://[^"\'< >\s]+\.(?:webp|png|jpg|jpeg)',
    re.IGNORECASE,
)


def _is_placeholder_image_url(candidate: str) -> bool:
    low = candidate.lower()
    return (
        low.startswith("data:image/")
        or "placeholder" in low
        or "blank.gif" in low
        or "spacer.gif" in low
        or "loading6.svg" in low
    )


_GENERIC_HEADINGS = frozenset({
    "manga", "manhwa", "manhua", "home", "read", "comic", "comics", "webtoon",
})
_CHROME_COVER_RE = re.compile(
    r"logo|favicon|gravatar\.com|site-logo|apple-touch-icon|android-chrome|"
    r"/icons?/|sprite|-social\.|/social\.|social\.(?:webp|png|jpe?g)",
    re.I,
)
_TITLE_SEPARATOR_RE = re.compile(r"\s[-–—]\s")


def _cover_is_site_chrome(url: str) -> bool:
    return bool(_CHROME_COVER_RE.search(url or ""))


def _og_title_needs_heading(title: str, host: str) -> bool:
    raw = title or ""
    text = html.unescape(raw).strip()
    if not text:
        return False
    if any(token in text for token in ("|", "•")) or "&#" in raw:
        return True
    if text.lower().startswith("read ") or text.startswith("["):
        return True
    label = (host or "").lower().removeprefix("www.").split(".")[0].replace("-", "")
    compact = re.sub(r"[^a-z0-9]", "", text.lower())
    return bool(label and len(label) >= 5 and label in compact and _TITLE_SEPARATOR_RE.search(text))


def _prefer_heading_title(og_title: str, heading: str) -> str:
    og = html.unescape((og_title or "").strip())
    heading = html.unescape((heading or "").strip())
    if heading.lower() in _GENERIC_HEADINGS or len(heading) < 2:
        return og
    if not og:
        return heading
    if heading.lower() in og.lower() and len(heading) + 6 <= len(og):
        return heading
    # The document title is often a shortened "Name | Site" while the h1 is the full name.
    if "|" in heading or "•" in heading or heading.lower().startswith("read ") or len(heading) > 160:
        return og
    lead = re.split(r"\s*[|•]\s*|\s[-–—]\s", og, maxsplit=1)[0].strip()
    if len(lead) >= 8 and lead.lower() in heading.lower():
        return heading
    return og


class MadaraSiteScraper:
    SITE_TAG = ""
    DOMAIN = ""
    EXTRA_COOKIE_FILES = ()
    # Madara post-type slug for series routes. Most themes use "manga";
    # DragonTea serves series under "novel" and KissManga under "kissmanga".
    MANGA_SLUG = "manga"
    HOME_MAX_PAGES = 2
    HOME_TARGET_UPDATED = 32
    HOME_LATEST_PATHS = (
        "/manga/?m_orderby=latest",
        "/manga/?m_orderby=new-manga",
        "/manga/",
    )
    HOME_TRENDING_PATHS = (
        "/manga/?m_orderby=trending",
        "/manga/?m_orderby=views",
    )
    HOME_LATEST_FALLBACK_PATHS = (
        "/manga/?m_orderby=latest",
        "/manga/?m_orderby=new-manga",
        "/manga/",
    )

    _PROTECTION_ERROR_MARKERS = (
        "cloudflare",
        "cf-ray",
        "cf-mitigated",
        "just a moment",
        "attention required",
        "cf-browser-verification",
        "challenge running",
        "turnstile",
        "security check to access",
        "403 client error",
        "503 service unavailable",
    )

    def __init__(self):
        self.domain = self.DOMAIN
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            extra_cookie_names=self.EXTRA_COOKIE_FILES,
        )
        self._sessions = [self.session]

    @property
    def _content_slug(self) -> str:
        slug = str(getattr(self, "MANGA_SLUG", "") or "").strip().strip("/")
        if not slug or "/" in slug or len(slug) > 64:
            return "manga"
        return slug

    def _listing_base_paths(self) -> list:
        slug = self._content_slug
        return [
            f"/{slug}/?m_orderby=latest",
            f"/{slug}/?m_orderby=new-manga",
            f"/{slug}/",
        ]

    def _listing_page_paths(self, page: int) -> list:
        paths = []
        for base in self._listing_base_paths():
            if page == 1:
                paths.append(base)
            else:
                connector = "&" if "?" in base else "?"
                paths.append(f"{base}{connector}page={page}")
                paths.append(f"{base}{connector}paged={page}")
        paths.append(f"/{self._content_slug}/page/{page}/")
        return paths

    def _fetch_listing_page_cards(self, page: int, blocked: list):
        for path in self._listing_page_paths(page):
            try:
                resp = self._request("GET", self._full_url(path), timeout=min(self.timeout, 8))
                if resp.status_code == 200:
                    soup = self._soup(self._body(resp))
                    cards = self._extract_manga_cards(soup)
                    soup.decompose()
                    if cards:
                        return cards
            except Exception as ex:
                if exception_is_cloudflare_block(ex):
                    blocked.append(ex)
                    raise
                if self._is_protection_error(ex):
                    return []
                continue
        return []

    def _soup(self, markup):
        return make_soup(markup)

    def _body(self, resp) -> str:
        return response_text(resp)

    @classmethod
    def _is_protection_error(cls, exc: Exception) -> bool:
        text = str(exc or "").lower()
        return any(marker in text for marker in cls._PROTECTION_ERROR_MARKERS)

    def _full_url(self, path):
        if path.startswith("http://"):
            return "https://" + path[7:]
        if path.startswith("https://"):
            return path
        if path.startswith("//"):
            return f"https:{path}"
        return f"{self.domain}{path}"

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _clean_title(self, raw_title, manga_id):
        title = html.unescape((raw_title or "").strip())
        if not title:
            title = str(manga_id).replace("-", " ").replace("_", " ").strip().title()
        title = re.sub(r"\s+scan\s+\d+$", "", title, flags=re.IGNORECASE).strip()
        host = urlparse(getattr(self, "domain", "") or "").hostname or ""
        label = host.lower().removeprefix("www.").split(".")[0]
        if label and len(label) >= 5:
            title = re.sub(rf"\s+on\s+{re.escape(label)}\s*$", "", title, flags=re.I).strip()
        return title or str(manga_id)

    def _clean_image_value(self, value):
        if not value:
            return ""
        out = str(value).strip()
        if not out or _is_placeholder_image_url(out):
            return ""
        if out.startswith("/"):
            out = self._full_url(out)
        return out

    @staticmethod
    def _best_srcset_url(srcset):
        try:
            best_url = ""
            best_width = -1
            best_density = -1.0
            for item in str(srcset).split(","):
                token = item.strip()
                if not token:
                    continue
                values = token.split()
                url_token = values[0]
                desc = values[1] if len(values) > 1 else ""
                width = 0
                density = 0.0

                width_match = _SRCSET_WIDTH_RE.search(desc)
                if width_match:
                    width = int(width_match.group(1))
                else:
                    density_match = _SRCSET_DENSITY_RE.search(desc)
                    if density_match:
                        density = float(density_match.group(1))

                if (width, density) > (best_width, best_density):
                    best_url = url_token
                    best_width = width
                    best_density = density

            return best_url
        except Exception:
            return ""

    def _best_image_url(self, img):
        if img is None:
            return ""

        # Cheap attributes first; the srcset parse only runs when they miss.
        for attr in ("data-src", "data-lazy-src", "data-original"):
            found = self._clean_image_value(img.get(attr))
            if found:
                return found

        srcset = img.get("data-srcset") or img.get("srcset")
        if srcset:
            found = self._clean_image_value(self._best_srcset_url(srcset))
            if found:
                return found

        return self._clean_image_value(img.get("src"))

    @staticmethod
    def _extract_detail_meta(markup: str) -> dict[str, str]:
        values: dict[str, str] = {}
        for tag in _META_TAG_RE.findall(markup or ""):
            attrs: dict[str, str] = {}
            for match in _META_ATTRIBUTE_RE.finditer(tag):
                name = match.group(1).lower()
                value = next((group for group in match.groups()[1:] if group is not None), "")
                attrs[name] = value.strip()
            key = (attrs.get("property") or attrs.get("name") or "").lower()
            content = attrs.get("content") or ""
            if key in _DETAIL_META_KEYS and content and key not in values:
                values[key] = content
        return values

    def _extract_title_text(self, node):
        if node is None:
            return ""
        text = node.get_text(" ", strip=True) or ""
        # Tags have no cheap clone, so subtract noise text instead of
        # decomposing nodes. The scrubbed text only wins when non-empty.
        if node.select_one(_TITLE_NOISE_SELECTORS) is not None:
            scrubbed = text
            for bad in node.select(_TITLE_NOISE_SELECTORS):
                try:
                    snippet = bad.get_text(" ", strip=True)
                except Exception:
                    continue
                if snippet:
                    scrubbed = scrubbed.replace(snippet, " ")
            scrubbed = _WS_RE.sub(" ", scrubbed).strip()
            if scrubbed:
                text = scrubbed
        text = _TITLE_CHAPTER_SUFFIX_RE.sub("", text).strip()
        text = _TITLE_TRAILING_CHAPTER_RE.sub("", text).strip()
        return text

    def _extract_manga_cards(self, soup):
        cards_by_id = {}
        order = []

        def _title_quality(value):
            title = (value or "").strip()
            if not title:
                return 0
            score = 1
            if "chapter" not in title.lower():
                score += 2
            if not re.search(r"\d$", title):
                score += 1
            return score

        needle = f"/{self._content_slug}/"
        link_selector = f"a[href*='{needle}']"
        items = soup.select(".page-item-detail, .manga-item, .c-tabs-item__content, .tab-thumb")
        if len(items) < 6:
            items = list(items) + list(soup.select(link_selector))

        for item in items:
            link = item if getattr(item, "name", "") == "a" else item.select_one(link_selector)
            if not link:
                continue

            href = (link.get("href") or "").strip().rstrip("/")
            if needle not in href or "/chapter/" in href.lower():
                continue

            manga_id = href.split(needle)[-1].split("/")[0].strip()
            if not manga_id or manga_id.startswith("?"):
                continue

            title_node = (
                item.select_one("span.name")
                or item.select_one(".post-title a")
                or item.select_one(".post-title")
                or item.select_one("h3 a")
                or item.select_one("h3")
                or item.select_one("h4 a")
                or item.select_one("h4")
                or item.select_one(".manga-title")
            )
            if title_node is None and item.parent is not None:
                title_node = (
                    item.parent.select_one(".post-title a")
                    or item.parent.select_one(".post-title")
                    or item.parent.select_one("h3 a")
                    or item.parent.select_one("h3")
                )

            img = item.select_one("img")
            if img is None and item.parent is not None:
                img = item.parent.select_one("img")

            raw_title = (
                self._extract_title_text(title_node)
                or link.get("title")
                or (img.get("alt") if img else "")
                or link.get_text(" ", strip=True)
            )
            alt = (img.get("alt") or "").strip() if img is not None else ""
            if (
                len(raw_title) > 90
                and alt
                and alt.lower() not in _GENERIC_HEADINGS
                and len(alt) + 12 < len(raw_title)
                and alt.lower() in raw_title.lower()
            ):
                raw_title = alt
            title = self._clean_title(raw_title, manga_id)

            image = self._best_image_url(img)
            if image.startswith("/") or image.startswith("//"):
                image = self._full_url(image)

            candidate = {
                "id": manga_id,
                "mangaId": manga_id,
                "title": title,
                "image": image,
            }

            existing = cards_by_id.get(manga_id)
            if existing is None:
                cards_by_id[manga_id] = candidate
                order.append(manga_id)
                continue

            if (not existing.get("image")) and candidate.get("image"):
                existing["image"] = candidate["image"]
            if _title_quality(candidate.get("title")) > _title_quality(existing.get("title")):
                existing["title"] = candidate["title"]

        return [cards_by_id[manga_id] for manga_id in order]

    def parse_captured_home(self):
        host = urlparse(self.domain or "").hostname or ""
        pages = load_cleared_home_pages(getattr(self, "SITE_TAG", ""), host)
        if not pages:
            return None
        updated = []
        seen = set()
        for page in pages:
            try:
                soup = make_soup(page.get("html") or "")
                rows = self._extract_manga_cards(soup)
            except Exception:
                continue
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                updated.append(row)
            if len(updated) >= 48:
                break
        return home_sections_from_rows(updated)

    @cached("get_home_page_sections_v7", ttl_seconds=14400)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}
        seen_updated = set()
        seen_popular = set()

        def _append(target, seen, rows):
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id.startswith("?") or manga_id in seen:
                    continue
                seen.add(manga_id)
                target.append(row)

        def _fetch_cards(path):
            feed = self._request(
                "GET", self._full_url(path), timeout=min(self.timeout, 6)
            )
            feed_soup = self._soup(self._body(feed))
            rows = self._extract_manga_cards(feed_soup)
            _append(sections["updated"], seen_updated, rows)
            return len(rows) > 0

        try:
            resp = self._request("GET", f"{self.domain}/", timeout=min(self.timeout, 6))
            soup = self._soup(self._body(resp))

            main = soup.select_one(".page-content-listing") or soup
            _append(sections["updated"], seen_updated, self._extract_manga_cards(main))

            pop_widget = soup.select_one(".c-popular.manga-widget, .widget-manga-recent, .c-popular")
            if pop_widget is not None:
                _append(sections["popular"], seen_popular, self._extract_manga_cards(pop_widget))

            target_updated = int(getattr(self, "HOME_TARGET_UPDATED", 32) or 32)
            if len(sections["updated"]) < min(20, target_updated):
                for base in list(self.HOME_LATEST_PATHS)[:2]:
                    try:
                        if _fetch_cards(base):
                            break
                    except Exception as ex:
                        reraise_cloudflare(ex)
                        if self._is_protection_error(ex):
                            raise
                        continue

            if len(sections["popular"]) == 0:
                for trending_path in list(self.HOME_TRENDING_PATHS)[:1]:
                    try:
                        tr = self._request(
                            "GET",
                            self._full_url(trending_path),
                            timeout=min(self.timeout, 5),
                        )
                        tr_soup = self._soup(self._body(tr))
                        _append(
                            sections["popular"],
                            seen_popular,
                            self._extract_manga_cards(tr_soup),
                        )
                        if sections["popular"]:
                            break
                    except Exception as ex:
                        reraise_cloudflare(ex)
                        if self._is_protection_error(ex):
                            raise
                        continue

            if len(sections["updated"]) == 0:
                for latest_path in list(self.HOME_LATEST_FALLBACK_PATHS)[:1]:
                    try:
                        lr = self._request(
                            "GET",
                            self._full_url(latest_path),
                            timeout=min(self.timeout, 5),
                        )
                        lr_soup = self._soup(self._body(lr))
                        _append(
                            sections["updated"],
                            seen_updated,
                            self._extract_manga_cards(lr_soup),
                        )
                        if sections["updated"]:
                            break
                    except Exception as ex:
                        reraise_cloudflare(ex)
                        if self._is_protection_error(ex):
                            raise
                        continue
        except Exception as e:
            reraise_cloudflare(e)
            if self._is_protection_error(e):
                raise
            pass

        if not sections.get("popular") and sections.get("updated"):
            sections["popular"] = sections["updated"][:10]

        return sections

    @cached("latest_pool_v1", ttl_seconds=900)
    def _get_latest_pool(self):
        latest = []
        seen = set()

        def _add(rows):
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id.startswith("?") or manga_id in seen:
                    continue
                seen.add(manga_id)
                latest.append(row)

        try:
            sections = self.get_home_page_sections()
            _add(sections.get("updated", []))

            blocked_cf = []

            def fetch_page_cards_latest(page):
                return self._fetch_listing_page_cards(page, blocked_cf)

            if len(latest) < 36:
                try:
                    max_pages = max(1, min(int(getattr(self, "HOME_MAX_PAGES", 2) or 2), 3))
                except (TypeError, ValueError):
                    max_pages = 2
                pages_list = list(range(1, 1 + max_pages))
                results = parallel_map(fetch_page_cards_latest, pages_list, max_workers=2)
                if blocked_cf:
                    reraise_cloudflare(blocked_cf[0])
                for cards in results:
                    _add(cards)
        except Exception as exc:
            reraise_cloudflare(exc)

        return latest

    def get_latest_batch(self, offset=0, limit=30):
        safe_offset = max(0, int(offset or 0))
        safe_limit = max(1, min(int(limit or 30), 80))

        latest = self._get_latest_pool()
        cards = latest[safe_offset: safe_offset + safe_limit]
        next_offset = safe_offset + len(cards)
        has_more = next_offset < len(latest)

        return {
            "cards": cards,
            "hasMore": has_more,
            "nextOffset": next_offset,
        }

    @cached("get_series_catalog_v1", ttl_seconds=43200)
    def get_series_catalog(self):
        catalog = []
        seen = set()

        def _add(rows):
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                catalog.append(row)

        try:
            sections = self.get_home_page_sections()
            _add(sections.get("updated", []))
            _add(sections.get("popular", []))

            blocked_cf = []

            def fetch_page_cards(page):
                return self._fetch_listing_page_cards(page, blocked_cf)

            batch_size = 4
            stale_batches = 0
            for start_page in range(1, 5, batch_size):
                end_page = min(start_page + batch_size, 5)
                pages_in_batch = list(range(start_page, end_page))

                before_batch = len(catalog)
                results = parallel_map(fetch_page_cards, pages_in_batch, max_workers=batch_size)
                if blocked_cf:
                    reraise_cloudflare(blocked_cf[0])

                had_new = False
                for cards in results:
                    if cards:
                        before_add = len(catalog)
                        _add(cards)
                        if len(catalog) > before_add:
                            had_new = True

                if len(catalog) == before_batch or not had_new:
                    stale_batches += 1
                    if stale_batches >= 2:
                        break
                else:
                    stale_batches = 0
        except Exception as exc:
            reraise_cloudflare(exc)

        return catalog

    def get_series_comments(self, manga_id, offset=0, limit=30):
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            resp = self._request(
                "GET",
                f"{self.domain}/{self._content_slug}/{slug}/",
                timeout=min(getattr(self, "timeout", 8) or 8, 8),
            )
        except Exception as exc:
            reraise_cloudflare(exc)
            return {"supported": False, "comments": [], "has_more": False}
        return series_page_comments(self._request, resp, self.domain, offset=offset, limit=limit)

    def _series_page_url(self, manga_id):
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return ""
        return f"{self.domain}/{self._content_slug}/{slug}/"

    def _chapter_page_url(self, manga_id, chapter_id):
        series = self._series_page_url(manga_id)
        chapter = str(chapter_id or "").strip().strip("/")
        if not series or not chapter:
            return ""
        return f"{series}{chapter}/"

    def _captured_page_html(self, url):
        host = urlparse(self.domain or "").hostname or ""
        return load_cleared_page(getattr(self, "SITE_TAG", ""), host, url)

    def _details_from_html(self, manga_id, html):
        details = {"id": manga_id, "title": manga_id, "image": "", "description": ""}
        try:
            meta = self._extract_detail_meta(html)
            og_title = meta.get("og:title") or meta.get("twitter:title") or ""
            og_img = meta.get("og:image") or meta.get("twitter:image") or ""
            og_desc = meta.get("og:description") or meta.get("description") or ""
            if og_title:
                details["title"] = og_title
            if og_img and not _cover_is_site_chrome(og_img):
                details["image"] = self._full_url(og_img) if og_img.startswith("/") else og_img
            if og_desc:
                details["description"] = strip_html_fast(og_desc)[:600]

            host = urlparse(getattr(self, "domain", "") or "").hostname or ""
            title_is_chrome = _og_title_needs_heading(details["title"], host)
            need_soup = (
                title_is_chrome
                or not details["title"]
                or details["title"] == manga_id
                or not details["image"]
                or not details["description"]
            )
            soup = None
            if need_soup:
                soup = self._soup(html)
                if title_is_chrome or not og_title:
                    title_elem = soup.select_one(
                        "h1.manga-title, h1.post-title, h1.entry-title, .post-title h1, .summary__content h1, h1"
                    )
                    if title_elem:
                        details["title"] = _prefer_heading_title(
                            details["title"] if og_title else "",
                            title_elem.get_text(" ", strip=True),
                        )
                details["title"] = self._clean_title(details["title"], manga_id)
                if not details["image"]:
                    img_elem = soup.select_one(
                        ".summary_image img, .summary__image img, .manga-image-container img, "
                        ".thumb img, .tab-summary img"
                    )
                    if img_elem:
                        details["image"] = self._best_image_url(img_elem)
                        if details["image"].startswith("/"):
                            details["image"] = self._full_url(details["image"])
                if not details["description"]:
                    desc_elem = soup.select_one(
                        ".description, .summary__content, .summary_content_wrap, .post-content, .entry-content"
                    )
                    if desc_elem:
                        details["description"] = desc_elem.get_text(" ", strip=True)[:600]
            if "genres:" not in (details.get("description") or "").lower():
                try:
                    if soup is None:
                        soup = self._soup(html)
                    tags = first_nonempty(
                        from_labeled_rows(soup),
                        from_link_selectors(
                            soup,
                            [
                                ".genres-content a",
                                ".manga-genres a",
                                ".summary-content .genres-content a",
                                ".post-content_item a[href*='/genre']",
                            ],
                        ),
                        from_ld_json(soup),
                    )
                    details["description"] = append_marker(
                        details.get("description") or "", tags, max_chars=600
                    )
                except Exception:
                    pass
        except Exception:
            pass
        return details

    def _details_are_usable(self, details, manga_id):
        if not isinstance(details, dict):
            return False
        if str(details.get("description") or "").strip():
            return True
        if str(details.get("image") or "").strip():
            return True
        title = str(details.get("title") or "").strip()
        return bool(title) and title != str(manga_id or "").strip()

    @cached("get_manga_details_v3", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        page_url = self._series_page_url(manga_id)
        captured = self._captured_page_html(page_url) if page_url else ""
        if captured:
            details = self._details_from_html(manga_id, captured)
            if self._details_are_usable(details, manga_id):
                return details
        details = {"id": manga_id, "title": manga_id, "image": "", "description": ""}
        try:
            resp = self._request(
                "GET",
                page_url or f"{self.domain}/{self._content_slug}/{manga_id}/",
                timeout=min(getattr(self, "timeout", 8) or 8, 6),
            )
            parsed = self._details_from_html(manga_id, self._body(resp))
            if isinstance(parsed, dict):
                return parsed
        except Exception as exc:
            reraise_cloudflare(exc)
        return details

    def _is_target_chapter_url(self, url, normalized_manga_id):
        if not url:
            return False
        candidate = url.strip()
        if candidate.startswith("/"):
            candidate = self._full_url(candidate)
        try:
            path = (urlparse(candidate).path or "").lower()
        except Exception:
            path = candidate.lower()
        prefix = f"/{self._content_slug}/{normalized_manga_id}/"
        if prefix in path:
            return True
        alt_prefix = f"/{normalized_manga_id}/"
        return alt_prefix in path and "chapter" in path

    def _chapter_id_from_url(self, url):
        candidate = url.strip()
        if candidate.startswith("/"):
            candidate = self._full_url(candidate)
        path = (urlparse(candidate).path or "").strip("/")
        if not path:
            return ""
        return path.split("/")[-1]

    def _parse_chapter_anchors(self, soup_obj, normalized_manga_id):
        parsed = []
        selectors = [
            "#manga-chapters-holder .wp-manga-chapter a",
            ".listing-chapters_wrap ul.main.version-chap .wp-manga-chapter a",
            "ul.main.version-chap .wp-manga-chapter a",
            "#chapterlist .eph-num a",
            "a.chapter-row",
            ".page-content-listing .wp-manga-chapter a",
            ".wp-manga-chapter a",
            ".chapter a",
        ]
        seen_urls = set()
        for selector in selectors:
            for ch in soup_obj.select(selector):
                url = (ch.get("href") or "").strip()
                if not url or not self._is_target_chapter_url(url, normalized_manga_id):
                    continue
                full_url = url if not url.startswith("/") else self._full_url(url)
                canonical = full_url.rstrip("/")
                if canonical in seen_urls:
                    continue
                seen_urls.add(canonical)
                chapter_id = self._chapter_id_from_url(full_url)
                if not chapter_id:
                    continue
                name_elem = (
                    ch.select_one(".chapter-link")
                    or ch.select_one(".chapternum")
                    or ch.select_one(".chapter-row__l")
                )
                name = name_elem.get_text(" ", strip=True) if name_elem else ch.get_text(" ", strip=True)
                if not name:
                    name = chapter_id
                parent = ch.find_parent(["li", "tr", "article", "div"])
                if parent:
                    release_node = parent.select_one(
                        ".chapter-release-date, .chapter-row__d, .post-on, time"
                    )
                else:
                    release_node = None
                release_text = release_node.get_text(" ", strip=True) if release_node else ""
                row_text = " ".join(parent.stripped_strings) if parent else ""
                parsed.append({"id": chapter_id, "name": append_release_label(name, release_text or row_text)})
            if parsed:
                break
        return parsed

    def _dedupe_chapters(self, chapters):
        seen_ids = set()
        deduped = []
        for chapter in chapters or []:
            chapter_id = str(chapter.get("id", "")).strip()
            if not chapter_id or chapter_id in seen_ids:
                continue
            seen_ids.add(chapter_id)
            deduped.append({"id": chapter_id, "name": chapter.get("name", chapter_id)})
        return deduped

    def _chapters_from_html(self, manga_id, html):
        normalized = str(manga_id or "").strip().strip("/").lower()
        if not normalized or not html:
            return []
        return self._dedupe_chapters(self._parse_chapter_anchors(self._soup(html), normalized))

    def _pages_from_chapter_html(self, html):
        pages = []
        seen = set()
        soup = self._soup(html)
        for img in soup.select("#readerarea img, .reading-content img, .wp-manga-chapter-img"):
            url = self._best_image_url(img)
            if not url and img.get("srcset"):
                try:
                    src_parts = []
                    for item in str(img.get("srcset")).split(","):
                        token = item.strip()
                        if not token:
                            continue
                        src_parts.append(token.split()[0])
                    if src_parts:
                        url = src_parts[-1]
                except Exception:
                    pass
            if not url:
                continue
            clean = url.strip()
            if clean.startswith("/"):
                clean = self._full_url(clean)
            if clean in seen:
                continue
            seen.add(clean)
            pages.append(clean)
        if pages:
            return pages
        for url in _CHAPTER_IMG_RE.findall(html or ""):
            low = url.lower()
            if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                continue
            if url in seen:
                continue
            seen.add(url)
            pages.append(url)
        return pages

    @cached("get_chapters_v2", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        chapters = []
        normalized_manga_id = (manga_id or "").strip().strip("/").lower()
        captured_html = self._captured_page_html(self._series_page_url(manga_id))
        if captured_html:
            captured_chapters = self._chapters_from_html(manga_id, captured_html)
            if captured_chapters:
                return captured_chapters

        def _parse_chapter_nodes(soup_obj):
            return self._parse_chapter_anchors(soup_obj, normalized_manga_id)

        try:
            resp = self._request("GET", f"{self.domain}/{self._content_slug}/{manga_id}/")
            try:
                body = resp.content.decode("utf-8", errors="replace") if resp.content else (resp.text or "")
            except Exception:
                body = resp.text or ""
            soup = self._soup(body)
            series_url = (resp.url or f"{self.domain}/{self._content_slug}/{manga_id}/").split("#", 1)[0]
            if "?" in series_url:
                series_url = series_url.split("?", 1)[0]
            if not series_url.endswith("/"):
                series_url += "/"

            chapters = _parse_chapter_nodes(soup)

            if not chapters:
                try:
                    headers = {
                        "X-Requested-With": "XMLHttpRequest",
                        "Referer": series_url,
                        "Origin": self.domain,
                    }
                    ajax_resp = self._request("POST", f"{series_url}ajax/chapters/", data={}, headers=headers)
                    if ajax_resp.ok:
                        ajax_body = ""
                        try:
                            ajax_body = (
                                ajax_resp.content.decode("utf-8", errors="replace")
                                if ajax_resp.content
                                else (ajax_resp.text or "")
                            )
                        except Exception:
                            ajax_body = ajax_resp.text or ""
                        if ajax_body:
                            ajax_soup = self._soup(ajax_body)
                            chapters = _parse_chapter_nodes(ajax_soup)
                except Exception as ex:
                    reraise_cloudflare(ex)
                    if self._is_protection_error(ex):
                        raise
                    pass

            if not chapters:
                post_id = None
                nonce = None

                for selector in ("[data-post-id]", "[data-id]", ".wp-manga", "#manga-chapters-holder"):
                    host = soup.select_one(selector)
                    if host:
                        post_id = host.get("data-post-id") or host.get("data-id")
                        if post_id:
                            break

                post_match = _POST_ID_RE.search(body)
                if not post_id and post_match:
                    post_id = post_match.group(1)

                for pattern in _NONCE_RES:
                    match = pattern.search(body)
                    if match:
                        nonce = match.group(1)
                        break

                if post_id:
                    payload_attempts = [
                        {"action": "manga_get_chapters", "manga": str(post_id)},
                        {"action": "manga_get_chapters", "manga": str(post_id), "manga_id": str(post_id)},
                    ]

                    headers = {
                        "X-Requested-With": "XMLHttpRequest",
                        "Referer": series_url,
                        "Origin": self.domain,
                    }

                    for payload in payload_attempts:
                        if nonce:
                            payload["nonce"] = nonce
                            payload["_wpnonce"] = nonce

                        ajax_resp = self._request(
                            "POST",
                            f"{self.domain}/wp-admin/admin-ajax.php",
                            data=payload,
                            headers=headers,
                        )
                        if not (ajax_resp.ok and ajax_resp.text):
                            continue

                        ajax_text = ajax_resp.text
                        try:
                            ajax_json = ajax_resp.json()
                            if isinstance(ajax_json, dict):
                                ajax_text = ajax_json.get("data") or ajax_json.get("html") or ajax_text
                            elif isinstance(ajax_json, str):
                                ajax_text = ajax_json
                        except Exception:
                            pass

                        ajax_soup = self._soup(ajax_text)
                        chapters = _parse_chapter_nodes(ajax_soup)
                        if chapters:
                            break

            chapters = self._dedupe_chapters(chapters)
        except Exception as e:
            reraise_cloudflare(e)
            if self._is_protection_error(e):
                raise
            pass

        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        page_url = self._chapter_page_url(manga_id, chapter_id)
        captured = self._captured_page_html(page_url) if page_url else ""
        if captured:
            pages = self._pages_from_chapter_html(captured)
            if pages:
                return {"id": chapter_id, "mangaId": manga_id, "pages": pages}
        pages = []
        try:
            resp = self._request("GET", page_url or f"{self.domain}/{self._content_slug}/{manga_id}/{chapter_id}/")
            pages = self._pages_from_chapter_html(self._body(resp))
        except Exception as e:
            reraise_cloudflare(e)
            if self._is_protection_error(e):
                raise
            pass

        return {"id": chapter_id, "mangaId": manga_id, "pages": pages}

    def download_image(self, url):
        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{self.domain}/",
            origin=self.domain,
            timeout=min(getattr(self, "timeout", 8) or 8, 6),
            site_hint=self.SITE_TAG or "madara",
        )

    @cached("search_manga_v3", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = (query or "").strip()
        if not q_raw:
            return []

        def _norm(value):
            return _SEARCH_NORM_RE.sub(" ", (value or "").lower()).strip()

        q_norm = _norm(q_raw)
        q_compact = q_norm.replace(" ", "")
        tokens = [t for t in q_norm.split(" ") if t]
        if not q_norm:
            return []

        def _score(title, manga_id):
            best = 0
            for candidate in (_norm(title), _norm(manga_id)):
                if not candidate:
                    continue

                if candidate == q_norm:
                    best = max(best, 1200)
                elif candidate.startswith(q_norm):
                    best = max(best, 950)
                elif q_norm in candidate:
                    best = max(best, 760)

                compact = candidate.replace(" ", "")
                if q_compact and q_compact in compact:
                    best = max(best, 820)

                if tokens:
                    hits = sum(1 for token in tokens if token in candidate)
                    if hits:
                        token_score = hits * 120
                        if hits == len(tokens) and len(tokens) > 1:
                            token_score += 220
                        best = max(best, token_score)

            return best

        ranked = {}

        def _upsert(row, source_bias=0):
            manga_id = str(row.get("id", "")).strip()
            if not manga_id:
                return

            title = str(row.get("title", "") or "").strip() or manga_id.replace("-", " ").title()
            image = str(row.get("image", "") or "").strip()

            score = _score(title, manga_id)
            if score <= 0:
                return

            score += source_bias
            existing = ranked.get(manga_id)
            candidate = {
                "id": manga_id,
                "mangaId": manga_id,
                "title": title,
                "image": image,
            }

            if existing is None:
                ranked[manga_id] = {"score": score, "row": candidate}
                return

            if score > existing["score"]:
                existing["score"] = score
            if not existing["row"].get("image") and image:
                existing["row"]["image"] = image
            if len(title) > len(str(existing["row"].get("title", ""))):
                existing["row"]["title"] = title

        try:
            search_paths = [
                ("/", {"s": q_raw, "post_type": "wp-manga"}),
            ]

            for path, params in search_paths:
                try:
                    resp = self._request(
                        "GET",
                        self._full_url(path),
                        params=params,
                        timeout=min(self.timeout, 6),
                    )
                    soup = self._soup(self._body(resp))
                    for card in self._extract_manga_cards(soup):
                        _upsert(card, source_bias=120)
                except Exception as ex:
                    reraise_cloudflare(ex)
                    if self._is_protection_error(ex):
                        raise
                    continue

                max_direct_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
                if ranked and max_direct_score >= 700:
                    break
                if len(ranked) >= 6:
                    break

            pre_section_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
            if not ranked or pre_section_score < 400:
                sections = self.get_home_page_sections()
                for row in sections.get("updated", []) or []:
                    _upsert(row, source_bias=30)
                for row in sections.get("popular", []) or []:
                    _upsert(row, source_bias=24)

            if not ranked:
                for path in (f"/{self._content_slug}/?m_orderby=latest",):
                    try:
                        resp = self._request(
                            "GET",
                            self._full_url(path),
                            timeout=min(self.timeout, 6),
                        )
                        soup = self._soup(self._body(resp))
                        for row in self._extract_manga_cards(soup):
                            _upsert(row, source_bias=12)
                    except Exception as ex:
                        reraise_cloudflare(ex)
                        if self._is_protection_error(ex):
                            raise
                        continue
        except Exception as e:
            reraise_cloudflare(e)
            if self._is_protection_error(e):
                raise
            return []

        if not ranked:
            return []

        ordered = sorted(ranked.values(), key=lambda entry: entry.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:200]]
