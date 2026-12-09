import re
from html import unescape
from urllib.parse import quote_plus, urlparse

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import make_soup, response_text


_PAD_RE = re.compile(r"padding-left:\s*(\d+)")
_WS_RE = re.compile(r"\s+")
_CHAPTER_PREFIX_RE = re.compile(r"^chapter\.?\s*\d+\s*", flags=re.IGNORECASE)
_IMG_EXT_RE = re.compile(r"\.(?:jpg|jpeg|png|webp)(?:\?|$)", flags=re.IGNORECASE)


def parse_manga18fx_comments(soup, offset=0, limit=30):
    from ._comments import _author, _key, _likes, _text, pack_comment_threads, parse_series_comments

    wordpress = parse_series_comments(soup, offset=offset, limit=limit)
    if wordpress.get("comments"):
        return wordpress
    articles = []
    if soup is not None and hasattr(soup, "select"):
        articles = soup.select("div.comment-list > article.comment-body, #comments > article.comment-body")
    parents = []
    current = None
    for article in articles:
        key = _key(article)
        text = _text(article)
        if not key or not text:
            continue
        pad = 0
        match = _PAD_RE.search(str(article.get("style") or ""))
        if match:
            pad = int(match.group(1))
        item = {
            "key": key,
            "author": _author(article),
            "text": text,
            "likes": _likes(article),
            "replies": [],
        }
        if pad <= 0 or current is None:
            parents.append(item)
            current = item
        else:
            current["replies"].append(item)
    if parents:
        return pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    if articles or wordpress.get("supported"):
        return pack_comment_threads([], offset=offset, limit=limit, supported=True)
    return {"supported": False, "comments": [], "has_more": False}


class Manga18fx:
    SITE_TAG = "manga18fx"
    BASE_URL = "https://manga18fx.com"

    def __init__(self):
        self.domain = self.BASE_URL
        self.timeout = 12
        self.session, self.cf_session, _ua = build_sessions(self.SITE_TAG, f"{self.domain}/")
        self._sessions = [self.session]

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _soup(self, path):
        url = path if path.startswith("http") else f"{self.domain}{path}"
        response = self._request("GET", url)
        response.raise_for_status()
        return make_soup(response_text(response))

    @staticmethod
    def _clean(value):
        return _WS_RE.sub(" ", unescape(str(value or ""))).strip()

    def _series_id(self, href):
        path = urlparse(self._abs(href)).path.strip("/")
        parts = [part for part in path.split("/") if part]
        if len(parts) != 2 or parts[0] != "manga":
            return ""
        if parts[1].lower() in {"page", "search", "genre"}:
            return ""
        return parts[1]

    def _abs(self, href):
        value = (href or "").strip()
        if value.startswith("//"):
            return "https:" + value
        if value.startswith("http"):
            return value
        if not value.startswith("/"):
            value = "/" + value
        return self.domain + value

    def _cards(self, soup, limit=24):
        cards = []
        seen = set()
        for anchor in soup.select("a[href*='/manga/']"):
            series_id = self._series_id(anchor.get("href") or "")
            if not series_id or series_id in seen:
                continue
            title = self._clean(anchor.get("title") or anchor.get_text(" ", strip=True))
            title = _CHAPTER_PREFIX_RE.sub("", title).strip()
            if len(title) < 2:
                title = series_id.replace("-", " ").title()
            seen.add(series_id)
            image = ""
            img = anchor.select_one("img")
            if img is not None:
                image = self._clean(img.get("data-src") or img.get("src"))
            cards.append({"id": series_id, "mangaId": series_id, "title": title, "image": image})
            if len(cards) >= limit:
                break
        return cards

    @cached("manga18fx_search_v1", ttl_seconds=600)
    def search_manga(self, query):
        query = self._clean(query)
        if len(query) < 2:
            return []
        try:
            soup = self._soup(f"/search?q={quote_plus(query)}")
            return self._cards(soup, limit=20)
        except Exception:
            return []

    @cached("manga18fx_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        try:
            cards = self._cards(self._soup("/"), limit=24)
        except CloudflareBlockedError:
            raise
        except Exception:
            cards = []
        return {"updated": cards, "popular": cards[:15], "featured": cards[:12]}

    @cached("manga18fx_details_v1", ttl_seconds=43200)
    def get_manga_details(self, manga_id):
        series_id = self._clean(manga_id).strip("/")
        try:
            soup = self._soup(f"/manga/{series_id}")
            heading = soup.select_one("h1")
            title = self._clean(heading.get_text(" ", strip=True) if heading else "") or series_id
            desc_node = soup.select_one(".summary__content, .description, #summary, .entry-content p")
            desc = self._clean(desc_node.get_text(" ", strip=True) if desc_node else "")[:800]
            img = soup.select_one(".summary_image img, .thumb img, img.wp-post-image")
            image = self._clean(img.get("data-src") or img.get("src")) if img else ""
        except Exception:
            title, desc, image = series_id, "", ""
        return {"id": series_id, "title": title, "description": desc, "image": image}

    @cached("manga18fx_chapters_v1", ttl_seconds=3600)
    def get_chapters(self, manga_id):
        series_id = self._clean(manga_id).strip("/")
        try:
            soup = self._soup(f"/manga/{series_id}")
        except Exception:
            return []
        rows = []
        seen = set()
        prefix = f"/manga/{series_id}/"
        for anchor in soup.select("a[href]"):
            href = anchor.get("href") or ""
            path = urlparse(self._abs(href)).path
            if not path.startswith(prefix):
                continue
            chapter_id = path[len(prefix):].strip("/")
            if not chapter_id or "/" in chapter_id or chapter_id in seen:
                continue
            seen.add(chapter_id)
            name = self._clean(anchor.get_text(" ", strip=True)) or chapter_id
            rows.append({"id": chapter_id, "name": name})
        return rows

    def _chapter_page_urls(self, soup):
        pages = []
        seen = set()
        for img in soup.select("img"):
            src = self._clean(img.get("data-src") or img.get("src"))
            if not src or src.startswith("data:"):
                continue
            full = self._abs(src)
            if full in seen:
                continue
            parsed = urlparse(full)
            host = parsed.netloc.lower()
            path = parsed.path.lower()
            if "manga18fx.com" not in host or "/uploads/" not in path:
                continue
            if not _IMG_EXT_RE.search(path):
                continue
            seen.add(full)
            pages.append(full)
            if len(pages) >= 80:
                break
        return pages

    def get_chapter_details(self, manga_id, chapter_id):
        series_id = self._clean(manga_id).strip("/")
        chapter_key = self._clean(chapter_id).strip("/")
        pages = []
        try:
            pages = self._chapter_page_urls(self._soup(f"/manga/{series_id}/{chapter_key}"))
        except Exception:
            pages = []
        return {"id": chapter_key, "mangaId": series_id, "pages": pages}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            soup = self._soup(f"/manga/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        return parse_manga18fx_comments(soup, offset=offset, limit=limit)


SCRAPER_CLASS = Manga18fx
