import json
import re
from html import unescape
from urllib.parse import quote_plus

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import response_text

_SKIP_PREFIXES = ("genres/", "search", "latest", "home", "about", "dmca", "contact", "terms")
_WS_RE = re.compile(r"\s+")
_OG_IMAGE_RE = re.compile(r'property="og:image" content="(https://[^"]+)"')
_RX_COVER_RE = re.compile(r"https://rx\.comizy\.io/covers/[A-Za-z0-9._-]+")
_NEXT_DATA_RE = re.compile(r'<script id="__NEXT_DATA__"[^>]*>(.*?)</script>', re.S)
_DIGIT_RE = re.compile(r"\d")
_NAME_URL_RE = re.compile(r'"name":"([^"]+)","url":"(/[^"]+)"')


class Comizy:
    SITE_TAG = "comizy"
    BASE_URL = "https://comizy.io"

    def __init__(self):
        self.domain = self.BASE_URL
        self.timeout = 12
        self.session, self.cf_session, _ua = build_sessions(self.SITE_TAG, f"{self.domain}/")
        self._sessions = [self.session]

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _html(self, path):
        url = path if path.startswith("http") else f"{self.domain}{path}"
        response = self._request("GET", url)
        response.raise_for_status()
        return response_text(response)

    @staticmethod
    def _clean(value):
        return _WS_RE.sub(" ", unescape(str(value or ""))).strip()

    def _cover_from_html(self, html):
        match = _OG_IMAGE_RE.search(html or "")
        if match:
            return match.group(1)
        match = _RX_COVER_RE.search(html or "")
        return match.group(0) if match else ""

    def _image_from_node(self, node):
        for key in ("image", "cover", "thumbnail", "poster"):
            value = node.get(key)
            if isinstance(value, str) and value.startswith("http"):
                return value
            if isinstance(value, dict):
                url = value.get("url") or value.get("src")
                if isinstance(url, str) and url.startswith("http"):
                    return url
        return ""

    def _next_payload(self, html):
        match = _NEXT_DATA_RE.search(html or "")
        if not match or len(match.group(1)) > 2_000_000:
            return {}
        try:
            payload = json.loads(match.group(1))
        except Exception:
            return {}
        return payload if isinstance(payload, dict) else {}

    def _page_props(self, html):
        props = ((self._next_payload(html).get("props") or {}).get("pageProps") or {})
        return props if isinstance(props, dict) else {}

    def _cards_from_html(self, html, limit=24):
        found = []

        def walk(node):
            if len(found) >= limit * 4:
                return
            if isinstance(node, dict):
                name = node.get("name")
                url = node.get("url")
                cover = node.get("cover")
                if (
                    isinstance(name, str)
                    and isinstance(url, str)
                    and isinstance(cover, str)
                    and cover.startswith(("http://", "https://"))
                ):
                    found.append(node)
                for value in node.values():
                    if isinstance(value, (dict, list)):
                        walk(value)
            elif isinstance(node, list):
                for value in node:
                    walk(value)

        walk(self._next_payload(html))
        cards = []
        seen = set()
        for node in found:
            path = str(node.get("url") or "").split("?", 1)[0].strip("/")
            if not path or "/" in path or path.startswith(_SKIP_PREFIXES):
                continue
            if re.fullmatch(r"chapter[- ]?\d+", path, re.I):
                continue
            title = self._clean(node.get("name"))
            if not title or re.fullmatch(r"chapter\s*\d+", title, re.I):
                continue
            if path in seen:
                continue
            seen.add(path)
            cards.append({
                "id": path,
                "mangaId": path,
                "title": title,
                "image": self._image_from_node(node),
            })
            if len(cards) >= limit:
                break
        return cards

    @cached("comizy_search_v1", ttl_seconds=600)
    def search_manga(self, query):
        query = self._clean(query)
        if len(query) < 2:
            return []
        try:
            return self._cards_from_html(self._html(f"/search?q={quote_plus(query)}"), limit=20)
        except Exception:
            return []

    @cached("comizy_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        cards = []
        for path in ("/latest", "/trending/manga", "/"):
            try:
                cards = self._cards_from_html(self._html(path), limit=24)
            except CloudflareBlockedError:
                raise
            except Exception:
                cards = []
            if cards:
                break
        return {"updated": cards, "popular": cards[:15], "featured": cards[:12]}

    @cached("comizy_details_v2", ttl_seconds=43200)
    def get_manga_details(self, manga_id):
        series_id = self._clean(manga_id).strip("/")
        title = series_id.replace("-", " ").title()
        image = ""
        try:
            html = self._html(f"/{series_id}")
        except Exception:
            return {"id": series_id, "title": title, "description": "", "image": image}
        try:
            for card in self._cards_from_html(html, limit=5):
                if card["id"] == series_id:
                    title = card["title"]
                    break
        except Exception:
            pass
        try:
            image = self._cover_from_html(html)
        except Exception:
            image = ""
        return {"id": series_id, "title": title, "description": "", "image": image}

    def _append_chapter(self, item, series_id, rows, seen):
        if not isinstance(item, dict) or len(rows) >= 200:
            return
        slug = self._clean(item.get("slug")).strip("/")
        url = str(item.get("url") or "").split("?", 1)[0].strip("/")
        prefix = series_id + "/"
        if not slug and url.startswith(prefix):
            slug = url[len(prefix):]
        if not slug or "/" in slug or slug in seen:
            return
        if not _DIGIT_RE.search(slug):
            return
        seen.add(slug)
        rows.append({"id": slug, "name": self._clean(item.get("name")) or slug})

    def get_chapters(self, manga_id):
        series_id = self._clean(manga_id).strip("/")
        if not series_id:
            return []
        try:
            html = self._html(f"/{series_id}")
        except Exception:
            return []
        manga = self._page_props(html).get("initialManga") or {}
        rows = []
        seen = set()
        if isinstance(manga, dict):
            for key in ("chapters", "latestChapters"):
                batch = manga.get(key)
                if isinstance(batch, list):
                    for item in batch:
                        self._append_chapter(item, series_id, rows, seen)
            self._append_chapter(manga.get("firstChapter"), series_id, rows, seen)
        if rows:
            return rows
        for name, url in _NAME_URL_RE.findall(html)[:200]:
            self._append_chapter({"name": name, "url": url}, series_id, rows, seen)
        return rows

    def _chapter_image_urls(self, chapter):
        pages = []
        if not isinstance(chapter, dict):
            return pages

        def append(raw):
            value = str(raw or "").strip()
            if not value.startswith(("http://", "https://")) or value in pages:
                return
            if len(value) > 2000:
                return
            pages.append(value)

        images = chapter.get("images")
        if isinstance(images, list):
            for item in images:
                if isinstance(item, str):
                    append(item)
                elif isinstance(item, dict):
                    append(item.get("url"))
        if not pages:
            batch = chapter.get("pages")
            if isinstance(batch, list):
                for item in batch:
                    if isinstance(item, str):
                        append(item)
                    elif isinstance(item, dict):
                        append(item.get("url"))
        return pages[:300]

    def get_chapter_details(self, manga_id, chapter_id):
        series_id = self._clean(manga_id).strip("/")
        chapter_key = self._clean(chapter_id).strip("/")
        pages = []
        if series_id and chapter_key and "/" not in chapter_key:
            try:
                html = self._html(f"/{series_id}/{chapter_key}")
                pages = self._chapter_image_urls(self._page_props(html).get("initialChapter"))
            except Exception:
                pages = []
        return {"id": chapter_key, "mangaId": series_id, "pages": pages}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from .boxmanhwa import fetch_title_comments
        return fetch_title_comments(self, manga_id, offset=offset, limit=limit)


SCRAPER_CLASS = Comizy
