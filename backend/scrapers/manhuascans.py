import json
import re
import time
from html import unescape
from urllib.parse import quote, urljoin, urlparse

from .cache import cached
from ._cf import build_sessions, is_cloudflare_block, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import (
    NON_CONTENT_IMAGE_SKIP,
    manga_slug_from_href,
    normalize_chapter_page_urls,
    make_soup,
    response_text,
    parse_retry_after_seconds,
)
from ._time_utils import append_release_label
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors


_WS_RE = re.compile(r"\s+")
_DASH_RE = re.compile(r"[-_]+")
_SERIES_SLUG_RE = re.compile(r"[a-z0-9][a-z0-9-]*")
_NORM_RE = re.compile(r"[^a-z0-9]+")
_IMG_EXT_RE = re.compile(r"\.(?:webp|png|jpe?g)(?:\?|$)", flags=re.IGNORECASE)
_IMG_URL_RE = re.compile(
    r"https://[^\"'\s>]+\.(?:webp|png|jpe?g)",
    flags=re.IGNORECASE,
)
_CHAPTER_PREFIX_RE = re.compile(r"^chapter\s+[\d.]+\s*", flags=re.IGNORECASE)
_CHAPTER_WORD_PREFIX_RE = re.compile(r"^chapter\s+", flags=re.IGNORECASE)
_CHAPTER_MID_RE = re.compile(r"chapter\s+[\d.]+\s+(.+)$", flags=re.IGNORECASE)
_ONGOING_SUFFIX_RE = re.compile(r"\s+ongoing\s*$", flags=re.IGNORECASE)


class ManhuaScans:

    SITE_TAG = "manhuascans"
    DOMAIN = "https://manhuascans.org"

    _RESERVED_SLUGS = {
        "",
        "manga",
        "manga-tag",
        "manga-genre",
        "manga-author",
        "search",
        "s",
        "hots",
        "dayup",
        "newss",
    }

    _CHAPTER_IMAGE_SKIP = NON_CONTENT_IMAGE_SKIP + (
        "/encover/",
        "/offer/",
        "mgsearch",
        "defaultcover",
        "default-cover",
        "social_home",
    )

    _TITLE_NOISE_RE = re.compile(
        r"^(?:just now|\d+[mhd]|[a-z]{3}\s+\d{1,2})\s+",
        flags=re.IGNORECASE,
    )
    _CHAPTER_WALK_MAX_STEPS = 120
    _CHAPTER_WALK_MAX_SECONDS = 45.0
    _CHAPTER_WALK_RATE_LIMIT_RETRIES = 1
    _CHAPTER_WALK_STEP_SLEEP = 0.35

    def __init__(self):
        self.domain = self.DOMAIN
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            use_cloudscraper=True,
        )
        self._sessions = [s for s in (self.cf_session, self.session) if s is not None]

    @staticmethod
    def _clean_text(value):
        text = unescape(str(value or ""))
        return _WS_RE.sub(" ", text).strip()

    @staticmethod
    def _humanize_slug(value):
        text = _DASH_RE.sub(" ", str(value or "")).strip()
        if not text:
            return "Untitled"
        return " ".join(part.capitalize() for part in text.split())

    def _full_url(self, path):
        value = self._clean_text(path)
        if not value:
            return self.domain
        if value.startswith("http://"):
            return "https://" + value[7:]
        if value.startswith("https://"):
            return value
        if value.startswith("//"):
            return f"https:{value}"
        return urljoin(f"{self.domain}/", value.lstrip("/"))

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _get_soup(self, url, *, referer=None):
        headers = {}
        if referer:
            headers["Referer"] = referer
        resp = self._request("GET", url, headers=headers)
        if is_cloudflare_block(resp):
            raise CloudflareBlockedError("Cloudflare blocked request")
        return resp, make_soup(response_text(resp))

    def _is_series_slug(self, slug):
        value = self._clean_text(slug).lower().strip("/")
        if not value or value in self._RESERVED_SLUGS:
            return False
        if value.startswith(("manga-tag/", "manga-genre/", "manga-author/")):
            return False
        return bool(_SERIES_SLUG_RE.fullmatch(value))

    def _normalize_series_slug(self, manga_id):
        value = self._clean_text(manga_id)
        if not value:
            return ""

        if value.startswith("http://") or value.startswith("https://"):
            value = (urlparse(value).path or "").strip("/")

        parts = [part for part in value.strip("/").split("/") if part]
        if not parts:
            return ""

        if parts[0] == "manga" and len(parts) >= 2:
            slug = parts[1].lower()
            return slug if self._is_series_slug(slug) else ""

        slug = parts[0].lower()
        return slug if self._is_series_slug(slug) else ""

    def _slug_from_href(self, href):
        value = self._full_url(href)
        slug = manga_slug_from_href(value)
        if slug and self._is_series_slug(slug):
            return slug

        path = (urlparse(value).path or "").strip("/")
        parts = [part for part in path.split("/") if part]
        if len(parts) >= 2 and parts[0] == "manga":
            slug = parts[1].lower()
            if self._is_series_slug(slug):
                return slug
        return ""

    def _best_image_url(self, img):
        if img is None:
            return ""

        candidates = [
            img.get("data-src"),
            img.get("data-lazy-src"),
            img.get("src"),
        ]
        srcset = self._clean_text(img.get("srcset"))
        if srcset:
            for token in srcset.split(","):
                maybe = self._clean_text(token).split(" ")[0].strip()
                if maybe:
                    candidates.append(maybe)

        for raw in candidates:
            value = self._clean_text(raw)
            if not value or value.lower().startswith("data:image"):
                continue
            low = value.lower()
            if "defaultcover" in low or "default-cover" in low:
                continue
            return self._full_url(value)
        return ""

    def _clean_card_title(self, raw_title, slug):
        title = self._clean_text(raw_title)
        title = self._TITLE_NOISE_RE.sub("", title)
        title = _CHAPTER_PREFIX_RE.sub("", title).strip()
        if not title:
            return self._humanize_slug(slug)

        match = _CHAPTER_MID_RE.search(title)
        if match:
            title = match.group(1).strip()

        if title.lower().startswith(slug.replace("-", " ")):
            return self._humanize_slug(slug) if len(title) <= len(slug) + 2 else title

        return title

    def _card_from_anchor(self, anchor):
        if anchor is None:
            return None

        slug = self._slug_from_href(anchor.get("href"))
        if not slug:
            return None

        title_node = anchor.select_one("h3, h4, .title")
        title = self._clean_card_title(
            (title_node.get_text(" ", strip=True) if title_node else "")
            or anchor.get("title")
            or anchor.get_text(" ", strip=True),
            slug,
        )
        image = self._best_image_url(anchor.select_one("img"))
        return {
            "id": slug,
            "mangaId": slug,
            "title": title,
            "image": image,
        }

    def _extract_cards_from_soup(self, soup, *, limit=0):
        cards_by_id = {}
        order = []

        selectors = (
            "a[href*='/manga/']",
            "a[href*='manhuascans.org/manga/']",
        )
        seen_nodes = set()
        for selector in selectors:
            for anchor in soup.select(selector):
                node_id = id(anchor)
                if node_id in seen_nodes:
                    continue
                seen_nodes.add(node_id)

                card = self._card_from_anchor(anchor)
                if not card:
                    continue

                slug = card["id"]
                existing = cards_by_id.get(slug)
                if existing is None:
                    cards_by_id[slug] = card
                    order.append(slug)
                    continue

                if not existing.get("image") and card.get("image"):
                    existing["image"] = card["image"]
                if len(card.get("title", "")) > len(existing.get("title", "")):
                    existing["title"] = card["title"]

                if limit and len(order) >= limit:
                    break
            if limit and len(order) >= limit:
                break

        return [cards_by_id[slug] for slug in order]

    def _section_cards(self, soup, heading_markers):
        markers = tuple(m.lower() for m in heading_markers)
        rows = []

        for heading in soup.select("h2"):
            text = self._clean_text(heading.get_text(" ", strip=True)).lower()
            if text not in markers:
                continue

            container = heading.parent
            for _ in range(5):
                if container is None:
                    break
                cards = self._extract_cards_from_soup(container)
                if cards:
                    rows = cards
                    break
                container = container.parent

            if rows:
                break

        return rows

    @staticmethod
    def _dedupe_cards(rows):
        seen = set()
        out = []
        for row in rows or []:
            manga_id = str(row.get("id", "")).strip()
            if not manga_id or manga_id in seen:
                continue
            seen.add(manga_id)
            out.append(row)
        return out

    def _series_context(self, slug):
        context = {
            "slug": slug,
            "numeric_id": "",
            "first_route": "",
            "first_title": "",
            "series_path": f"/manga/{slug}",
        }
        if not slug:
            return context

        try:
            url = f"{self.domain}/manga/{slug}"
            _, soup = self._get_soup(url, referer=f"{self.domain}/")
            first = soup.select_one("#firstchap")
            if first is not None:
                context["numeric_id"] = self._clean_text(first.get("data-mid"))
                context["first_route"] = self._clean_text(first.get("data-cs"))
                context["first_title"] = self._clean_text(first.get("data-ct"))
                mp = self._clean_text(first.get("data-mp"))
                if mp:
                    context["series_path"] = mp

            if not context["numeric_id"]:
                for node in soup.select("[data-mid]"):
                    numeric_id = self._clean_text(node.get("data-mid"))
                    if numeric_id.isdigit():
                        context["numeric_id"] = numeric_id
                        break
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return context

    def _fetch_manga_get_html(self, numeric_id, *, mode_all=False):
        if not numeric_id:
            return ""

        params = f"mid={numeric_id}"
        if mode_all:
            params += "&mode=all"

        referer = f"{self.domain}/chapterlist/series"
        try:
            resp = self._request(
                "GET",
                f"{self.domain}/manga/get?{params}",
                headers={
                    "Referer": referer,
                    "Accept": "text/html,*/*",
                    "X-Requested-With": "XMLHttpRequest",
                },
            )
            text = resp.text or ""
            head = text[:320].lower()
            if is_cloudflare_block(resp) or "just a moment" in head or "cloudflare" in head:
                raise CloudflareBlockedError("Cloudflare blocked request")
            if resp.status_code >= 400:
                return ""
            return text
        except CloudflareBlockedError:
            raise
        except Exception:
            return ""

    def _chapter_route_from_href(self, slug, href):
        value = self._clean_text(href)
        if not value:
            return ""

        path = (urlparse(self._full_url(value)).path or "").strip("/")
        parts = [part for part in path.split("/") if part]
        if len(parts) >= 3 and parts[0] == "manga" and parts[1] == slug:
            return parts[2]
        return ""

    def _parse_chapters_from_manga_get(self, slug, html_text):
        if not html_text:
            return []

        soup = make_soup(html_text)
        chapters = []
        seen = set()

        def _append(route, name, release_hint=""):
            route_id = self._clean_text(route)
            if not route_id or route_id in seen:
                return
            seen.add(route_id)
            label = self._clean_text(name) or route_id
            label = _CHAPTER_WORD_PREFIX_RE.sub("Chapter ", label)
            if not label.lower().startswith("chapter"):
                label = f"Chapter {label}"
            chapters.append(
                {
                    "id": route_id,
                    "name": append_release_label(label, release_hint, label),
                }
            )

        for anchor in soup.select("a[href], a[data-cs]"):
            route = self._chapter_route_from_href(slug, anchor.get("href"))
            if not route:
                route = self._clean_text(anchor.get("data-cs"))
                if route.isdigit():
                    continue

            title = (
                anchor.get("data-ct")
                or anchor.get("title")
                or anchor.get_text(" ", strip=True)
            )
            parent = anchor.find_parent(["li", "tr", "div"])
            row_text = " ".join(parent.stripped_strings) if parent else ""
            _append(route, title, row_text)

        return chapters

    @staticmethod
    def _retry_after_seconds(resp, default=2.0):
        return parse_retry_after_seconds(
            getattr(resp, "headers", None), default=default)

    def _walk_chapters(self, slug, first_route, *, max_steps=None):
        if not slug or not first_route:
            return []

        chapters = []
        seen_routes = set()
        route = self._clean_text(first_route)
        referer = f"{self.domain}/manga/{slug}"
        step_limit = min(
            self._CHAPTER_WALK_MAX_STEPS,
            max(1, int(max_steps or self._CHAPTER_WALK_MAX_STEPS)),
        )
        deadline = time.monotonic() + self._CHAPTER_WALK_MAX_SECONDS

        for _ in range(step_limit):
            if not route or route in seen_routes or time.monotonic() >= deadline:
                break
            seen_routes.add(route)

            chapter_url = f"{self.domain}/manga/{slug}/{route}"
            retries = 0
            resp = None
            while retries <= self._CHAPTER_WALK_RATE_LIMIT_RETRIES:
                try:
                    resp = self._request(
                        "GET",
                        chapter_url,
                        headers={"Referer": referer},
                    )
                except CloudflareBlockedError:
                    raise
                except Exception:
                    resp = None

                if resp is not None and is_cloudflare_block(resp):
                    raise CloudflareBlockedError("Cloudflare blocked request")

                if (
                    resp is not None
                    and resp.status_code == 429
                    and retries < self._CHAPTER_WALK_RATE_LIMIT_RETRIES
                    and time.monotonic() < deadline
                ):
                    retries += 1
                    time.sleep(self._retry_after_seconds(resp, default=2.0))
                    continue
                break

            if resp is None or resp.status_code != 200:
                break

            soup = make_soup(response_text(resp))
            content = soup.select_one("#chapterContent")
            title = self._clean_text(content.get("data-ct") if content else "") or route
            chapters.append(
                {
                    "id": route,
                    "name": append_release_label(title, title),
                }
            )

            next_link = soup.select_one("#nextChapterLink")
            href = self._clean_text(next_link.get("href") if next_link else "")
            if not href:
                break

            next_route = self._chapter_route_from_href(slug, href)
            if not next_route:
                break

            route = next_route
            referer = chapter_url
            if time.monotonic() >= deadline:
                break
            time.sleep(self._CHAPTER_WALK_STEP_SLEEP)

        return chapters

    def _get_chapter_context(self, slug, chapter_id):
        route = self._clean_text(chapter_id).strip("/")
        if not route:
            return {}

        if route.isdigit():
            route = ""

        if not route:
            return {}

        try:
            chapter_url = f"{self.domain}/manga/{slug}/{route}"
            resp = self._request(
                "GET",
                chapter_url,
                headers={"Referer": f"{self.domain}/manga/{slug}"},
            )
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            if resp.status_code == 429:
                time.sleep(self._retry_after_seconds(resp, default=2.0))
                resp = self._request(
                    "GET",
                    chapter_url,
                    headers={"Referer": f"{self.domain}/manga/{slug}"},
                )
                if is_cloudflare_block(resp):
                    raise CloudflareBlockedError("Cloudflare blocked request")
            if resp.status_code != 200:
                return {}
            content = make_soup(response_text(resp)).select_one("#chapterContent")
            if content is None:
                return {}
            return {
                "route": route,
                "numeric_id": self._clean_text(content.get("data-ms")),
                "content_id": self._clean_text(content.get("data-cs")),
                "title": self._clean_text(content.get("data-ct")),
                "referer": chapter_url,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return {}

    def _pages_from_getcontent(self, numeric_id, content_id, referer):
        if not numeric_id or not content_id:
            return []

        try:
            url = f"{self.domain}/chapter/getcontent?m={numeric_id}&c={content_id}"
            headers = {"Referer": referer or f"{self.domain}/"}
            resp = self._request("GET", url, headers=headers)
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            if resp.status_code == 429:
                time.sleep(self._retry_after_seconds(resp, default=2.0))
                resp = self._request("GET", url, headers=headers)
                if is_cloudflare_block(resp):
                    raise CloudflareBlockedError("Cloudflare blocked request")
            if resp.status_code != 200:
                return []
            return self._extract_pages_from_html(resp.text or "")
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def _extract_pages_from_html(self, html_text):
        pages = []
        seen = set()

        soup = make_soup(html_text or "")
        for img in soup.select("img[src], img[data-src], source[srcset]"):
            candidates = []
            if img.name == "source":
                srcset = self._clean_text(img.get("srcset"))
                if srcset:
                    candidates.append(srcset.split(",")[0].split(" ")[0].strip())
            else:
                candidates.extend([img.get("data-src"), img.get("src")])

            for raw in candidates:
                url = self._full_url(self._clean_text(raw))
                if not url:
                    continue
                low = url.lower()
                if any(skip in low for skip in self._CHAPTER_IMAGE_SKIP):
                    continue
                if not _IMG_EXT_RE.search(low):
                    continue
                if url in seen:
                    continue
                seen.add(url)
                pages.append(url)

        if not pages:
            found = _IMG_URL_RE.findall(html_text or "")
            for raw in found:
                url = self._full_url(raw)
                low = url.lower()
                if any(skip in low for skip in self._CHAPTER_IMAGE_SKIP):
                    continue
                if url in seen:
                    continue
                seen.add(url)
                pages.append(url)

        return normalize_chapter_page_urls(pages)

    def _details_from_soup(self, slug, soup):
        details = {
            "id": slug,
            "title": self._humanize_slug(slug),
            "image": "",
            "description": "",
        }

        for script in soup.select('script[type="application/ld+json"]'):
            try:
                data = json.loads(script.string or "")
            except Exception:
                continue

            nodes = []
            if isinstance(data, dict):
                graph = data.get("@graph")
                nodes = graph if isinstance(graph, list) else [data]
            elif isinstance(data, list):
                nodes = data

            for node in nodes:
                if not isinstance(node, dict):
                    continue
                if node.get("@type") not in ("ComicSeries", "Book", "CreativeWork"):
                    continue
                details["title"] = self._clean_text(node.get("name")) or details["title"]
                desc = self._clean_text(node.get("description"))
                if desc:
                    details["description"] = make_soup(desc).get_text(" ", strip=True)
                image = node.get("image")
                if isinstance(image, str):
                    details["image"] = self._full_url(image)
                elif isinstance(image, list) and image:
                    details["image"] = self._full_url(image[0])
                break

        title_node = soup.select_one("h1")
        if title_node:
            title = self._clean_text(title_node.get_text(" ", strip=True))
            title = _ONGOING_SUFFIX_RE.sub("", title).strip()
            if title:
                details["title"] = title

        if not details["image"]:
            og = soup.select_one('meta[property="og:image"]')
            if og and og.get("content"):
                details["image"] = self._full_url(og.get("content"))

        if not details["image"]:
            cover = soup.select_one("figure img, .cover img, img[alt]")
            details["image"] = self._best_image_url(cover)

        if not details["description"]:
            meta = soup.select_one('meta[property="og:description"], meta[name="description"]')
            if meta and meta.get("content"):
                details["description"] = self._clean_text(
                    make_soup(meta.get("content")).get_text(" ", strip=True)
                )

        tags = first_nonempty(
            from_labeled_rows(soup),
            from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
            from_ld_json(soup),
        )
        details["description"] = append_marker(details["description"], tags, max_chars=0)

        return details

    @cached("manhuascans_home_v1", ttl_seconds=14400)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}

        try:
            resp = self._request("GET", f"{self.domain}/")
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            soup = make_soup(response_text(resp))

            sections["updated"] = self._section_cards(soup, ("updated",))
            sections["popular"] = self._section_cards(
                soup,
                ("trending", "top & hot", "top and hot"),
            )
            sections["featured"] = self._section_cards(soup, ("new",))

            if not sections["updated"]:
                sections["updated"] = self._extract_cards_from_soup(soup)[:36]

            if not sections["popular"]:
                try:
                    pop_resp = self._request("GET", f"{self.domain}/hots/")
                    if is_cloudflare_block(pop_resp):
                        raise CloudflareBlockedError("Cloudflare blocked request")
                    sections["popular"] = self._extract_cards_from_soup(
                        make_soup(response_text(pop_resp))
                    )[:24]
                except CloudflareBlockedError:
                    raise
                except Exception:
                    pass

            if not sections["featured"]:
                try:
                    new_resp = self._request("GET", f"{self.domain}/newss")
                    if is_cloudflare_block(new_resp):
                        raise CloudflareBlockedError("Cloudflare blocked request")
                    sections["featured"] = self._extract_cards_from_soup(
                        make_soup(response_text(new_resp))
                    )[:18]
                except CloudflareBlockedError:
                    raise
                except Exception:
                    pass

            sections["updated"] = self._dedupe_cards(sections["updated"])
            sections["popular"] = self._dedupe_cards(sections["popular"])
            sections["featured"] = self._dedupe_cards(sections["featured"])

            if not sections["popular"] and sections["updated"]:
                sections["popular"] = sections["updated"][:12]
            if not sections["featured"] and sections["popular"]:
                sections["featured"] = sections["popular"][:12]
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return sections

    @cached("manhuascans_latest_pool_v1", ttl_seconds=900)
    def _get_latest_pool(self):
        latest = []
        seen = set()

        def _add(rows):
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                latest.append(row)

        try:
            sections = self.get_home_page_sections()
            _add(sections.get("updated", []))
            _add(sections.get("popular", []))
            _add(sections.get("featured", []))

            for page in range(1, 3):
                before = len(latest)
                for path in (
                    f"/s/all?page={page}",
                    f"/manga/page/{page}",
                ):
                    try:
                        resp = self._request("GET", f"{self.domain}{path}")
                        if is_cloudflare_block(resp):
                            raise CloudflareBlockedError("Cloudflare blocked request")
                        _add(self._extract_cards_from_soup(make_soup(response_text(resp))))
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue
                if len(latest) == before:
                    break
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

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

    @cached("manhuascans_catalog_v1", ttl_seconds=43200)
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
            _add(sections.get("featured", []))

            stale = 0
            for page in range(1, 12):
                before = len(catalog)
                try:
                    resp = self._request("GET", f"{self.domain}/manga/page/{page}")
                    if is_cloudflare_block(resp):
                        raise CloudflareBlockedError("Cloudflare blocked request")
                    _add(self._extract_cards_from_soup(make_soup(response_text(resp))))
                except CloudflareBlockedError:
                    raise
                except Exception:
                    pass

                if len(catalog) == before:
                    stale += 1
                    if stale >= 2:
                        break
                else:
                    stale = 0
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return catalog

    @cached("manhuascans_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        slug = self._normalize_series_slug(manga_id)
        details = {
            "id": slug,
            "title": self._humanize_slug(slug),
            "image": "",
            "description": "",
        }
        if not slug:
            return details

        try:
            _, soup = self._get_soup(f"{self.domain}/manga/{slug}", referer=f"{self.domain}/")
            details = self._details_from_soup(slug, soup)
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return details

    @cached("manhuascans_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = self._normalize_series_slug(manga_id)
        if not slug:
            return []

        context = self._series_context(slug)
        numeric_id = context.get("numeric_id", "")
        chapters = []

        for mode_all in (True, False):
            html_text = self._fetch_manga_get_html(numeric_id, mode_all=mode_all)
            chapters = self._parse_chapters_from_manga_get(slug, html_text)
            if chapters:
                break

        if not chapters and context.get("first_route"):
            chapters = self._walk_chapters(slug, context["first_route"])

        if not chapters and context.get("first_route"):
            title = context.get("first_title") or context["first_route"]
            chapters = [
                {
                    "id": context["first_route"],
                    "name": append_release_label(title, title),
                }
            ]

        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        slug = self._normalize_series_slug(manga_id)
        chapter_key = self._clean_text(chapter_id)
        pages = []

        if not slug or not chapter_key:
            return {"id": chapter_key, "mangaId": slug, "pages": pages}

        context = self._get_chapter_context(slug, chapter_key)
        if context:
            pages = self._pages_from_getcontent(
                context.get("numeric_id"),
                context.get("content_id"),
                context.get("referer"),
            )
            chapter_key = context.get("route") or chapter_key

        return {
            "id": chapter_key,
            "mangaId": slug,
            "pages": pages,
        }

    @cached("manhuascans_search_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = self._clean_text(query)
        if not q_raw:
            return []

        def _norm(value):
            return _NORM_RE.sub(" ", (value or "").lower()).strip()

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
            title = str(row.get("title", "") or "").strip() or self._humanize_slug(manga_id)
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
            encoded = quote(q_raw)
            search_paths = [
                f"/s/{encoded}",
                f"/s/{encoded}?page=1",
            ]
            for path in search_paths:
                try:
                    resp = self._request("GET", f"{self.domain}{path}")
                    if is_cloudflare_block(resp):
                        raise CloudflareBlockedError("Cloudflare blocked request")
                    soup = make_soup(response_text(resp))
                    for card in self._extract_cards_from_soup(soup):
                        _upsert(card, source_bias=140)
                except CloudflareBlockedError:
                    raise
                except Exception:
                    continue

                if ranked and len(ranked) >= 4:
                    break

            if not ranked:
                sections = self.get_home_page_sections()
                for row in sections.get("updated", []):
                    _upsert(row, source_bias=30)
                for row in sections.get("popular", []):
                    _upsert(row, source_bias=24)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

        ordered = sorted(ranked.values(), key=lambda entry: entry.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:200]]

    def download_image(self, url):
        from ._cf import download_image_with_sessions

        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{self.domain}/",
            origin=self.domain,
            site_hint=self.SITE_TAG,
            timeout=self.timeout,
        )

    def close(self):
        for sess in self._sessions:
            try:
                sess.close()
            except Exception:
                pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._get_soup(f"{self.domain}/manga/{slug}", referer=f"{self.domain}/"), offset=offset, limit=limit)


SCRAPER_CLASS = ManhuaScans
