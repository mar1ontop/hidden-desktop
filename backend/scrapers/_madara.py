import re

from urllib.parse import quote_plus, urlparse

from .cache import cached
from ._cf import (
    build_sessions,
    download_image_with_sessions,
    home_sections_from_rows,
    is_cloudflare_block,
    load_cleared_home_pages,
    refresh_saved_cookies,
    request_with_fallback,
)
from ._comments import series_page_comments
from ._errors import CloudflareBlockedError, reraise_cloudflare
from ._http import last_srcset_candidate, make_soup, normalize_chapter_page_urls, response_text


_THUMB_SIZE_SUFFIX_RE = re.compile(r"-(?:110x150|175x238|193x278|350x476)")


class MadaraScraper:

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
    _FALLBACK_IMAGE_RE = re.compile(r"https://[^\"'\s>]+\.(?:webp|png|jpg|jpeg)", re.I)

    def __init__(
        self,
        base_url,
        chapter_endpoint=1,
        use_post_ids=False,
        has_protected=False,
        directory_path="manga",
        site_tag=None,
    ):
        self.base_url = base_url.rstrip("/")
        self.chapter_endpoint = chapter_endpoint
        self.use_post_ids = use_post_ids
        self.has_protected = has_protected
        self.directory_path = directory_path
        self.site_tag = (site_tag or "").strip().lower() or self._guess_site_tag()
        self.timeout = 8

        self.session, self.cf_session, _ua = build_sessions(
            self.site_tag,
            f"{self.base_url}/",
        )
        self._sessions = [self.session]

    def _guess_site_tag(self):
        host = self.base_url.split("//", 1)[-1].split("/", 1)[0].lower()
        host = host[4:] if host.startswith("www.") else host
        return host.split(".", 1)[0]

    def _request(self, method, url, **kwargs):
        refresh_saved_cookies(self.session, self.site_tag, f"{self.base_url}/")
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.site_tag)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    @classmethod
    def _is_protection_error(cls, exc: Exception) -> bool:
        text = str(exc or "").lower()
        return any(marker in text for marker in cls._PROTECTION_ERROR_MARKERS)

    def _get_soup(self, url, method="GET", data=None, headers=None):
        if method == "POST":
            resp = self._request("POST", url, data=data or {}, headers=headers or {})
        else:
            resp = self._request("GET", url)
        body = response_text(resp)
        head = (body or "")[:400].lower()
        if "account suspended" in head:
            return make_soup("")
        resp.raise_for_status()
        return make_soup(body)

    def _get_image(self, img_tag):
        if not img_tag:
            return ""
        # The cheap attributes win most of the time; only parse srcset as a
        # fallback so the common path skips the split/parse work per image.
        for raw in (
            img_tag.get("data-src"),
            img_tag.get("data-lazy-src"),
            img_tag.get("data-original"),
            img_tag.get("src"),
        ):
            value = (raw or "").strip()
            if value and not value.startswith("data:image"):
                src = value
                break
        else:
            src = last_srcset_candidate(img_tag.get("srcset")).strip()
            if not src or src.startswith("data:image"):
                return ""

        if src.startswith("//"):
            src = "https:" + src
        if src.startswith("/"):
            src = self.base_url + src
        return _THUMB_SIZE_SUFFIX_RE.sub("", src)

    def _extract_cards_from_soup(self, soup, limit=24):
        cards = []
        seen = set()
        selectors = (
            "div.page-item-detail",
            "div.c-tabs-item__content",
            "div.item-summary",
            "div.slide__item",
            ".manga-item",
            ".popular-slider .slider__item",
        )

        link_selector = (
            f"a[href*='/{self.directory_path}/'], a[href*='/manga/'], a[href]"
        )
        directory_needle = f"/{self.directory_path}/"
        for selector in selectors:
            for item in soup.select(selector):
                a = item.select_one(link_selector)
                if not a:
                    continue
                href = (a.get("href") or "").strip()
                if directory_needle not in href and "/manga/" not in href:
                    continue
                if "/chapter" in href.lower():
                    continue
                mid = href.rstrip("/").split("/")[-1]
                if not mid or mid in seen:
                    continue
                seen.add(mid)
                title_node = item.select_one("h3.h5 a, h3 a, .post-title, .item-title")
                title = (
                    (title_node.get_text(strip=True) if title_node else "")
                    or a.get("title")
                    or a.get_text(strip=True)
                    or mid.replace("-", " ").title()
                )
                image = self._get_image(item.select_one("img"))
                cards.append({"id": mid, "mangaId": mid, "title": title, "image": image})
                if len(cards) >= limit:
                    return cards
        return cards

    def _ajax_search_manga(self, query: str) -> list[dict]:
        q_raw = (query or "").strip()
        if not q_raw:
            return []
        ajax_url = f"{self.base_url}/wp-admin/admin-ajax.php"
        payloads = [
            {"action": "wp-manga-search-manga", "title": q_raw},
            {"action": "wp-manga-search-manga", "search": q_raw},
            {"action": "madara_ajax_search", "title": q_raw},
        ]
        for payload in payloads:
            try:
                soup = self._get_soup(ajax_url, method="POST", data=payload)
                cards = self._extract_cards_from_soup(soup, limit=20)
                if cards:
                    return cards
            except Exception as exc:
                if self._is_protection_error(exc):
                    raise
                continue
        return []

    def _listing_search_fallback(self, query: str, limit: int = 20) -> list[dict]:
        q = (query or "").strip().lower()
        paths = (
            f"/{self.directory_path}/",
            "/manga/",
            "/manga/?m_orderby=latest",
            "/page/1/?post_type=wp-manga",
        )
        for path in paths:
            try:
                soup = self._get_soup(f"{self.base_url}{path}")
                cards = self._extract_cards_from_soup(soup, limit=40)
                if not cards:
                    continue
                if q:
                    matched = [
                        c for c in cards
                        if q in str(c.get("title", "")).lower()
                        or q in str(c.get("id", "")).lower()
                    ]
                    if matched:
                        return matched[:limit]
                return cards[:limit]
            except Exception as exc:
                if self._is_protection_error(exc):
                    raise
                continue
        return []

    @cached("madara_search_v2", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            cards = self._ajax_search_manga(query)
            if cards:
                return cards
            search_url = f"{self.base_url}/?s={quote_plus(query.strip())}&post_type=wp-manga"
            soup = self._get_soup(search_url)
            cards = self._extract_cards_from_soup(soup, limit=20)
            if cards:
                return cards
            soup = self._get_soup(f"{self.base_url}/?s={quote_plus(query.strip())}")
            cards = self._extract_cards_from_soup(soup, limit=20)
            if cards:
                return cards
            return self._listing_search_fallback(query, limit=20)
        except Exception as exc:
            reraise_cloudflare(exc)
            return []

    def parse_captured_home(self):
        host = urlparse(self.base_url or "").hostname or ""
        pages = load_cleared_home_pages(self.site_tag, host)
        if not pages:
            return None
        cards = []
        seen = set()
        for page in pages:
            try:
                soup = make_soup(page.get("html") or "")
                rows = self._extract_cards_from_soup(soup, limit=24)
            except Exception:
                continue
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                cards.append(row)
            if len(cards) >= 24:
                break
        return home_sections_from_rows(cards)

    @cached("madara_home_v2", ttl_seconds=7200)
    def get_home_page_sections(self):
        cards = []
        try:
            soup = self._get_soup(self.base_url)
            cards = self._extract_cards_from_soup(soup, limit=24)
        except CloudflareBlockedError:
            raise
        except Exception as exc:
            if self._is_protection_error(exc):
                raise CloudflareBlockedError("Cloudflare blocked request") from exc
            cards = []

        if not cards:
            fallback_paths = [
                f"/{self.directory_path}/",
                "/manga/",
                "/page/1/?post_type=wp-manga",
                "/manga/?m_orderby=latest",
            ]
            seen_paths = set()
            for path in fallback_paths:
                if path in seen_paths:
                    continue
                seen_paths.add(path)
                try:
                    soup = self._get_soup(f"{self.base_url}{path}")
                    cards = self._extract_cards_from_soup(soup, limit=24)
                    if cards:
                        break
                except CloudflareBlockedError:
                    raise
                except Exception as exc:
                    if self._is_protection_error(exc):
                        raise CloudflareBlockedError("Cloudflare blocked request") from exc
                    continue

        if not cards:
            return {"updated": [], "popular": [], "featured": []}

        featured = cards[: min(12, len(cards))]
        return {
            "updated": cards,
            "popular": cards[: min(15, len(cards))],
            "featured": featured,
        }

    @cached("madara_manga_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        try:
            url = f"{self.base_url}/{self.directory_path}/{manga_id}/"
            soup = self._get_soup(url)
            og_title = soup.select_one('meta[property="og:title"]')
            if og_title and og_title.get("content"):
                title = og_title.get("content", "").strip() or manga_id
            else:
                title_el = soup.select_one("h1, .post-title h1, .entry-title")
                title = title_el.get_text(strip=True) if title_el else manga_id
            desc = ""
            og_desc = soup.select_one('meta[property="og:description"], meta[name="description"]')
            if og_desc and og_desc.get("content"):
                desc = og_desc.get("content", "").strip()[:600]
            if not desc:
                desc_el = soup.select_one(".summary__content, .description-summary, #summary")
                if desc_el:
                    desc = desc_el.get_text(" ", strip=True)[:600]
            image = ""
            og = soup.select_one('meta[property="og:image"], meta[name="twitter:image"]')
            if og and og.get("content"):
                image = og.get("content").strip()
            if not image:
                img = soup.select_one(".summary_image img, .tab-summary img, .wp-post-image")
                image = self._get_image(img)
            return {
                "id": manga_id,
                "title": title,
                "description": desc,
                "image": image,
            }
        except Exception as exc:
            reraise_cloudflare(exc)
            return {"id": manga_id, "title": manga_id, "description": "", "image": ""}

    @cached("madara_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        try:
            if self.chapter_endpoint == 1:
                url = f"{self.base_url}/{self.directory_path}/{manga_id}/ajax/chapters/"
                soup = self._get_soup(
                    url,
                    method="POST",
                    data={},
                    headers={
                        "X-Requested-With": "XMLHttpRequest",
                        "Referer": f"{self.base_url}/{self.directory_path}/{manga_id}/",
                        "Origin": self.base_url,
                    },
                )
            else:
                url = f"{self.base_url}/{self.directory_path}/{manga_id}/"
                soup = self._get_soup(url)

            chapters = []
            seen = set()
            mid_lower = (manga_id or "").strip().lower()
            for li in soup.select(
                "li.wp-manga-chapter, .wp-manga-chapter, .listing-chapters a, a[href*='chapter']"
            ):
                a = li if li.name == "a" else li.select_one("a")
                if not a:
                    continue
                href = (a.get("href") or "").strip()
                if not href or "chapter" not in href.lower():
                    continue
                cid = href.rstrip("/").split("/")[-1]
                if not cid or cid in seen:
                    continue
                seen.add(cid)
                name = a.get_text(strip=True) or cid
                chapters.append({"id": cid, "name": name, "_href": href})
            if mid_lower:
                scoped = [ch for ch in chapters if mid_lower in ch["_href"].lower()]
                if scoped:
                    chapters = scoped
            for ch in chapters:
                ch.pop("_href", None)
            chapters.reverse()
            return chapters[:200]
        except Exception as exc:
            reraise_cloudflare(exc)
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        try:
            url = f"{self.base_url}/{self.directory_path}/{manga_id}/{chapter_id}/"
            resp = self._request(
                "GET",
                url,
                headers={"Referer": f"{self.base_url}/{self.directory_path}/{manga_id}/"},
            )
            resp.raise_for_status()
            soup = make_soup(response_text(resp))
            pages = []
            seen = set()

            for img in soup.select(
                "div.page-break img, .reading-content img, img.wp-manga-chapter-img, #readerarea img"
            ):
                src = self._get_image(img)
                if not src:
                    src = last_srcset_candidate(img.get("srcset"))
                if not src or src in seen:
                    continue
                seen.add(src)
                pages.append(src)

            if not pages:
                page_text = str(soup)
                found = self._FALLBACK_IMAGE_RE.findall(page_text)
                for src in found:
                    low = src.lower()
                    if any(skip in low for skip in ("logo", "avatar", "banner", "cover")):
                        continue
                    if src not in seen:
                        seen.add(src)
                        pages.append(src)

            normalized = normalize_chapter_page_urls(pages)
            if not normalized and pages:
                normalized = pages

            return {
                "id": chapter_id,
                "mangaId": manga_id,
                "chapterId": chapter_id,
                "pages": normalized,
            }
        except Exception as exc:
            reraise_cloudflare(exc)
            return {
                "id": chapter_id,
                "mangaId": manga_id,
                "chapterId": chapter_id,
                "pages": [],
            }

    def get_series_comments(self, manga_id, offset=0, limit=30):
        url = f"{self.base_url}/{self.directory_path}/{manga_id}/"
        resp = self._request("GET", url)
        try:
            body = response_text(resp)
        except Exception:
            body = getattr(resp, "text", "") or ""
        if "account suspended" in (body or "")[:400].lower():
            return {"supported": False, "comments": [], "has_more": False}
        try:
            blocked = is_cloudflare_block(resp)
        except Exception:
            blocked = False
        if blocked:
            raise CloudflareBlockedError("Cloudflare blocked request")
        if hasattr(resp, "raise_for_status"):
            try:
                resp.raise_for_status()
            except Exception as exc:
                reraise_cloudflare(exc)
                raise
        if not str(getattr(resp, "url", "") or "").startswith("http"):
            try:
                resp.url = url
            except Exception:
                pass
        return series_page_comments(self._request, resp, self.base_url, offset=offset, limit=limit)

    def download_image(self, url):
        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{self.base_url}/",
            origin=self.base_url,
            site_hint=self.site_tag,
            timeout=self.timeout,
        )

    def close(self):
        for sess in self._sessions:
            try:
                sess.close()
            except Exception:
                pass
