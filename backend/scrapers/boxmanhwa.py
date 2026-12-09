import json
import re
from urllib.parse import urlparse

import requests

from .cache import cached
from ._http import normalize_asset_url, make_soup, response_text
from ._cf import build_sessions, download_image_with_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._genres import append_marker, from_api_items


class BoxManhwa:
    SITE_TAG = "boxmanhwa"
    DOMAIN = "https://mangak.io"
    EXTRA_COOKIE_FILES = ("cf_cookies_mangak.json",)

    def __init__(self):
        self.domain = self.DOMAIN
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            extra_cookie_names=self.EXTRA_COOKIE_FILES,
        )
        self._sessions = [self.session]

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _get_soup(self, url):
        resp = self._request("GET", url)
        resp.raise_for_status()
        return make_soup(response_text(resp))

    def _get_next_data(self, url):
        soup = self._get_soup(url)
        script = soup.find("script", id="__NEXT_DATA__")
        if script and script.string:
            try:
                return json.loads(script.string)
            except Exception:
                pass
        raise RuntimeError("Could not find or parse __NEXT_DATA__ script tag")

    _BLOCKED_SLUGS = {
        "home",
        "latest",
        "popular",
        "search",
        "genre",
        "genres",
        "login",
        "register",
        "contact",
        "privacy",
        "terms",
        "dmca",
        "static",
        "api",
        "chapter",
    }

    def _extract_cards_from_html(self, html_text):
        cards_by_id = {}
        order = []
        soup = make_soup(html_text)

        for anchor in soup.select("a[href]"):
            href = (anchor.get("href") or "").strip()
            if not href or href.startswith(("#", "javascript:")):
                continue
            if href.startswith(("http://", "https://", "//")):
                if not href.startswith(self.domain):
                    continue
                path = (urlparse(href).path or "").strip("/")
            else:
                path = href.split("?", 1)[0].split("#", 1)[0].strip("/")
            if not path or "/" in path:
                continue
            slug = path.lower()
            if slug in self._BLOCKED_SLUGS or not _CARD_SLUG_RE.fullmatch(slug):
                continue

            title = (
                anchor.get("title")
                or anchor.get("aria-label")
                or anchor.get_text(" ", strip=True)
                or slug.replace("-", " ").title()
            )
            img = anchor.select_one("img")
            image = ""
            if img is not None:
                image = normalize_asset_url(
                    img.get("src") or img.get("data-src") or img.get("data-original") or "",
                    self.domain,
                )

            candidate = {
                "id": slug,
                "mangaId": slug,
                "title": title,
                "image": image,
            }
            if slug not in cards_by_id:
                cards_by_id[slug] = candidate
                order.append(slug)
            elif not cards_by_id[slug].get("image") and image:
                cards_by_id[slug]["image"] = image

        return [cards_by_id[slug] for slug in order]

    def _full_url(self, path):
        value = (path or "").strip()
        if value.startswith("http://") or value.startswith("https://"):
            return value
        if value.startswith("//"):
            return f"https:{value}"
        if not value.startswith("/"):
            value = f"/{value}"
        return f"{self.domain}{value}"

    def _load_page_props(self, path):
        for page_path in (path, "/latest" if path in ("/home", "/") else path):
            try:
                return self._get_next_data(f"{self.domain}{page_path}").get("props", {}).get("pageProps", {})
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
        return {}

    def _cards_from_items(self, items):
        cards = []
        for item in items or []:
            slug = item.get("slug")
            name = item.get("name") or slug
            if slug:
                cover = normalize_asset_url(item.get("cover") or "", self.domain)
                cards.append({
                    "id": slug,
                    "mangaId": slug,
                    "title": name,
                    "image": cover,
                })
        return cards

    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            url = f"{self.domain}/search?q={requests.utils.quote(query.strip())}"
            payload = self._get_next_data(url)
            page_props = payload.get("props", {}).get("pageProps", {})
            items = page_props.get("ssrItems", [])
            return self._cards_from_items(items)[:40]
        except Exception:
            pass

        try:
            resp = self._request("GET", f"{self.domain}/search", params={"q": query.strip()})
            cards = self._extract_cards_from_html(resp.text)
            if cards:
                return cards[:40]
        except Exception:
            pass
        return []

    @cached("boxmanhwa_home_v3", ttl_seconds=7200)
    def get_home_page_sections(self):
        try:
            page_props = self._load_page_props("/home")

            updated_items = page_props.get("latest", {}).get("items", [])
            popular_items = page_props.get("popularItems", [])
            if not popular_items:
                popular_items = page_props.get("trendingItems", [])

            updated = self._cards_from_items(updated_items)
            popular = self._cards_from_items(popular_items)

            if updated or popular:
                return {
                    "updated": updated,
                    "popular": popular,
                }
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        try:
            resp = self._request("GET", f"{self.domain}/latest")
            cards = self._extract_cards_from_html(resp.text)
            if cards:
                return {"updated": cards[:60], "popular": cards[:30]}
        except CloudflareBlockedError:
            raise
        except Exception:
            pass
        return {"updated": [], "popular": []}

    def get_manga_details(self, manga_id):
        try:
            page_props = self._load_page_props(f"/{manga_id}")
            initial_manga = page_props.get("initialManga", {})
            title = initial_manga.get("name") or manga_id
            desc = (initial_manga.get("summary") or "")[:500]
            cover = normalize_asset_url(initial_manga.get("cover") or "", self.domain)
            tags = from_api_items(initial_manga.get("genres")) or from_api_items(initial_manga.get("tags"))
            desc = append_marker(desc, tags, max_chars=0)
            return {
                "id": manga_id,
                "title": title,
                "description": desc,
                "image": cover,
            }
        except Exception:
            return {"id": manga_id, "title": manga_id, "description": "", "image": ""}

    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        if not slug:
            return []
        try:
            page_props = self._load_page_props(f"/{slug}")
            initial_manga = page_props.get("initialManga", {})
            chapters = initial_manga.get("chapters", [])
            chs = []
            for ch in chapters:
                ch_slug = ch.get("slug")
                name = ch.get("name") or ch_slug
                if ch_slug:
                    chs.append({"id": ch_slug, "name": name})
            if chs:
                chs.reverse()
                return chs[:150]
        except Exception:
            pass

        try:
            resp = self._request("GET", f"{self.domain}/{slug}")
            chs = []
            seen = set()
            for href in re.findall(
                rf'href=["\']/{re.escape(slug)}/([^"\']+)["\']',
                resp.text,
                flags=re.IGNORECASE,
            ):
                chapter_id = href.strip().strip("/")
                if not chapter_id or chapter_id in seen:
                    continue
                seen.add(chapter_id)
                chs.append({"id": chapter_id, "name": chapter_id.replace("-", " ").title()})
            return chs[:150]
        except Exception:
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        try:
            page_props = self._load_page_props(f"/{manga_id}/{chapter_id}")
            initial_chapter = page_props.get("initialChapter", {})
            images = initial_chapter.get("images", [])
            pages = []
            for src in images:
                normalized = normalize_asset_url(src or "", self.domain)
                if normalized:
                    pages.append(normalized)
            return {
                "id": chapter_id,
                "mangaId": manga_id,
                "chapterId": chapter_id,
                "pages": pages,
            }
        except Exception:
            return {"id": chapter_id, "mangaId": manga_id, "chapterId": chapter_id, "pages": []}

    def download_image(self, url):
        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{self.domain}/",
            timeout=self.timeout,
            site_hint=self.SITE_TAG,
        )

    def close(self):
        for sess in self._sessions:
            try:
                sess.close()
            except Exception:
                pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        return fetch_title_comments(self, manga_id, offset=offset, limit=limit)


_TITLE_ID_RE = re.compile(r"^[A-Za-z0-9_-]{1,40}$")
_WS_RE = re.compile(r"\s+")
_DIGIT_RE = re.compile(r"\d+")
_CARD_SLUG_RE = re.compile(r"[a-z0-9][a-z0-9-]*")
_CURSOR_RE = re.compile(r"^[A-Za-z0-9_=+/-]{1,200}$")
_NEXT_DATA_RE = re.compile(r'<script id="__NEXT_DATA__"[^>]*>(.*?)</script>', re.S)
_UNSUPPORTED = {"supported": False, "comments": [], "has_more": False}


def fetch_title_comments(scraper, manga_id, offset=0, limit=30):
    """Read the title comment GET the series page already calls."""
    from ._errors import CloudflareBlockedError

    slug = str(manga_id or "").strip().strip("/")
    if not slug or "/" in slug or slug in getattr(scraper, "_BLOCKED_SLUGS", ()):
        return dict(_UNSUPPORTED)
    domain = str(getattr(scraper, "domain", "") or "").rstrip("/")
    try:
        response = scraper._request("GET", f"{domain}/{slug}")
    except CloudflareBlockedError:
        raise
    except Exception:
        return dict(_UNSUPPORTED)
    props = _page_props(response_text(response))
    manga = props.get("initialManga") if isinstance(props.get("initialManga"), dict) else {}
    latest = manga.get("latestComments")
    site_config = props.get("siteConfig") if isinstance(props.get("siteConfig"), dict) else {}
    api = _same_site_api(site_config.get("apiUrl"), domain)
    title_id = str(manga.get("id") or "")
    if api and _TITLE_ID_RE.fullmatch(title_id):
        try:
            loaded = _load_title_comments(scraper, api, title_id, domain, slug)
        except CloudflareBlockedError:
            raise
        except Exception:
            loaded = None
        if loaded is not None:
            items, has_more = loaded
            return parse_title_comment_items(items, has_more, offset, limit)
    if isinstance(latest, list):
        return parse_title_comment_items(latest, False, offset, limit)
    return dict(_UNSUPPORTED)


def parse_title_comment_items(items, has_more, offset=0, limit=30):
    return parse_title_comment_payload(
        {"success": True, "data": {"items": items, "has_more": bool(has_more)}},
        offset=offset,
        limit=limit,
    )


def parse_title_comment_payload(payload, offset=0, limit=30):
    from ._comments import pack_comment_threads

    items, has_more, _cursor = _split_title_payload(payload)
    if items is None:
        return None
    parents = []
    seen = set()
    for row in items:
        item = _title_comment(row)
        if not item or item["key"] in seen:
            continue
        seen.add(item["key"])
        parents.append(item)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    if has_more:
        result["has_more"] = True
    return result


def _load_title_comments(scraper, api, title_id, domain, slug):
    from ._errors import CloudflareBlockedError

    headers = {"Accept": "application/json", "Referer": f"{domain}/{slug}"}
    params = {"page": "1", "sort": "newest"}
    collected = []
    seen = set()
    has_more = False
    seen_cursors = set()
    for _ in range(3):
        try:
            response = scraper._request(
                "GET",
                f"{api}/comments/title/{title_id}",
                params=params,
                headers=headers,
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            if collected:
                return collected, True
            return None
        try:
            payload = response.json()
        except Exception:
            if collected:
                return collected, True
            return None
        batch, more, cursor = _split_title_payload(payload)
        if batch is None:
            if collected:
                return collected, True
            return None
        for row in batch:
            key = str(row.get("id") or "") if isinstance(row, dict) else ""
            if key and key in seen:
                continue
            if key:
                seen.add(key)
            collected.append(row)
        has_more = bool(more)
        if not has_more or len(collected) >= 30:
            break
        if not cursor or not _CURSOR_RE.fullmatch(cursor) or cursor in seen_cursors:
            break
        seen_cursors.add(cursor)
        params = {"cursor": cursor, "sort": "newest"}
    return collected, has_more


def _split_title_payload(payload):
    if not isinstance(payload, dict) or payload.get("success") is not True:
        return None, False, ""
    data = payload.get("data")
    if not isinstance(data, dict) or not isinstance(data.get("items"), list):
        return None, False, ""
    cursor = data.get("next_cursor")
    return data["items"], bool(data.get("has_more")), cursor if isinstance(cursor, str) else ""


def _title_comment(row):
    from ._comments import _plain

    if not isinstance(row, dict) or row.get("is_deleted"):
        return None
    key = str(row.get("id") or "")
    if not _TITLE_ID_RE.fullmatch(key):
        return None
    text = _plain(str(row.get("content") or ""))
    if not text:
        return None
    user = row.get("user") if isinstance(row.get("user"), dict) else {}
    author = _WS_RE.sub(" ", str(user.get("name") or "")).strip()
    likes = _bounded_likes(row.get("likes"))
    if likes is None:
        likes = _bounded_likes(row.get("likes_count"))
    replies = []
    children = row.get("replies")
    if isinstance(children, list):
        for child in children:
            parsed = _title_comment(child)
            if parsed:
                replies.append(parsed)
    return {
        "key": key,
        "author": (author or "Reader")[:80],
        "text": text,
        "likes": 0 if likes is None else likes,
        "replies": replies,
    }


def _bounded_likes(value):
    if isinstance(value, bool) or value is None:
        return None
    if isinstance(value, str):
        match = _DIGIT_RE.search(value)
        if not match:
            return None
        value = match.group(0)
    try:
        number = int(value)
    except (TypeError, ValueError):
        return None
    return min(1_000_000, max(0, number))


def _same_site_api(api_url, page_domain):
    parsed = urlparse(str(api_url or "").strip())
    page = urlparse(str(page_domain or "").strip())
    host = (parsed.hostname or "").lower()
    page_host = (page.hostname or "").lower()
    if parsed.scheme != "https" or not host or parsed.username or parsed.port:
        return ""
    if not page_host or host != f"api.{page_host}":
        return ""
    return f"https://{host}"


def _page_props(html):
    match = _NEXT_DATA_RE.search(html or "")
    if not match or len(match.group(1)) > 2_000_000:
        return {}
    try:
        payload = json.loads(match.group(1))
    except Exception:
        return {}
    if not isinstance(payload, dict):
        return {}
    props = (payload.get("props") or {}).get("pageProps")
    return props if isinstance(props, dict) else {}
