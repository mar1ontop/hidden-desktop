import re
from html import unescape

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import make_soup, response_text


_UP_RE = re.compile(r"Up reaction \((\d+)\)", re.I)
_WS_RE = re.compile(r"\s+")
_TAG_RE = re.compile(r"<[^>]+>")
_NON_ENGLISH_RE = re.compile(r"[̀-ӿ؀-ۿ一-鿿぀-ヿ가-힯]")


def parse_comick_reviews(html, offset=0, limit=30):
    from ._comments import pack_comment_threads

    if not isinstance(html, str) or not html.strip():
        return {"supported": False, "comments": [], "has_more": False}
    soup = make_soup(html)
    articles = soup.select("article[id^=review-]")
    if not articles and soup.select_one("#reviews") is None:
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    for article in articles:
        key = re.sub(r"[^A-Za-z0-9_-]", "", str(article.get("id") or "").split("review-", 1)[-1])[:80]
        body = article.select_one("p[class*=whitespace-pre-line]")
        if body is None:
            paragraphs = [node for node in article.find_all("p") if node.get_text(strip=True)]
            body = max(paragraphs, key=lambda node: len(node.get_text()), default=None)
        text = _TAG_RE.sub(" ", body.get_text(" ", strip=True) if body else "")
        text = _WS_RE.sub(" ", unescape(text)).strip()[:500]
        image = article.select_one("img[alt]")
        author = ""
        if image is not None:
            author = re.sub(r"\s+avatar$", "", str(image.get("alt") or ""), flags=re.I).strip()
        likes = 0
        for button in article.select("[aria-label]"):
            match = _UP_RE.search(str(button.get("aria-label") or ""))
            if match:
                likes = min(1_000_000, int(match.group(1)))
                break
        if not key or not text:
            continue
        parents.append({
            "key": key,
            "author": (author or "Reader")[:80],
            "text": text,
            "likes": likes,
            "replies": [],
        })
    return pack_comment_threads(parents, offset=offset, limit=limit, supported=True)


class Comick:
    SITE_TAG = "comick"
    BASE_URL = "https://comick.dev"
    API = "https://api.comick.dev"

    def __init__(self):
        self.domain = self.BASE_URL
        self.timeout = 12
        self.session, self.cf_session, _ua = build_sessions(self.SITE_TAG, f"{self.domain}/")
        self._sessions = [self.session]
        self.session.headers["Accept"] = "application/json,text/html,*/*"

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _get_json(self, path, params=None):
        url = path if path.startswith("http") else f"{self.API}{path}"
        response = self._request("GET", url, params=params or {})
        if not response.ok:
            return None
        try:
            return response.json()
        except Exception:
            return None

    @staticmethod
    def _clean(value):
        return _WS_RE.sub(" ", unescape(str(value or ""))).strip()

    def _card(self, item):
        if not isinstance(item, dict):
            return None
        if item.get("is_english_title") is False:
            return None
        title = self._clean(item.get("title"))
        slug = self._clean(item.get("slug") or item.get("hid"))
        if not title or not slug:
            return None
        if _NON_ENGLISH_RE.search(title):
            return None
        return {
            "id": slug,
            "mangaId": slug,
            "title": title,
            "image": self._clean(item.get("cover_url")),
        }

    def _cards_from_rows(self, rows):
        cards = []
        seen = set()
        for item in rows or []:
            card = self._card(item)
            if not card or card["id"] in seen:
                continue
            seen.add(card["id"])
            cards.append(card)
        return cards

    @cached("comick_search_v1", ttl_seconds=600)
    def search_manga(self, query):
        query = self._clean(query)
        if len(query) < 2:
            return []
        try:
            payload = self._get_json(
                "/v1.0/search",
                {"q": query, "limit": 20, "tachiyomi": "true", "type": "comic"},
            )
        except Exception:
            return []
        rows = payload if isinstance(payload, list) else []
        return self._cards_from_rows(rows)

    @cached("comick_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        try:
            payload = self._get_json(
                "/v1.0/search",
                {
                    "sort": "uploaded",
                    "limit": 24,
                    "page": 1,
                    "type": "comic",
                    "tachiyomi": "true",
                },
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            payload = None
        cards = self._cards_from_rows(payload)
        return {"updated": cards, "popular": cards[:15], "featured": cards[:12]}

    def _comic(self, manga_id):
        slug = self._clean(manga_id).strip("/")
        payload = self._get_json(f"/comic/{slug}") or {}
        comic = payload.get("comic") if isinstance(payload, dict) else None
        return comic if isinstance(comic, dict) else {}

    @cached("comick_details_v1", ttl_seconds=43200)
    def get_manga_details(self, manga_id):
        slug = self._clean(manga_id).strip("/")
        try:
            comic = self._comic(slug)
        except Exception:
            comic = {}
        title = self._clean(comic.get("title")) or slug
        if not comic.get("title"):
            for row in comic.get("md_titles") or []:
                if isinstance(row, dict) and row.get("title"):
                    title = self._clean(row.get("title"))
                    break
        desc = self._clean(comic.get("desc") or comic.get("description"))[:800]
        image = self._clean(comic.get("cover_url"))
        return {"id": slug, "title": title, "description": desc, "image": image}

    @cached("comick_chapters_v1", ttl_seconds=3600)
    def get_chapters(self, manga_id):
        try:
            comic = self._comic(manga_id)
            hid = self._clean(comic.get("hid")) or self._clean(manga_id)
            payload = self._get_json(
                f"/comic/{hid}/chapters",
                {"lang": "en", "limit": 80},
            ) or {}
        except Exception:
            return []
        rows = payload.get("chapters") if isinstance(payload, dict) else None
        chapters = []
        seen = set()
        for row in rows or []:
            if not isinstance(row, dict):
                continue
            chapter_id = self._clean(row.get("hid"))
            if not chapter_id or chapter_id in seen:
                continue
            if self._clean(row.get("lang") or "en") not in ("", "en"):
                continue
            groups = row.get("group_name") or []
            if isinstance(groups, str):
                groups = [groups]
            if any("official" in str(group).lower() for group in groups):
                continue
            seen.add(chapter_id)
            number = self._clean(row.get("chap"))
            name = self._clean(row.get("title"))
            label = f"Chapter {number}" if number else (name or chapter_id)
            if name and number and name.lower() not in label.lower():
                label = f"{label}: {name}"
            chapters.append({"id": chapter_id, "name": label})
        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        chapter_key = self._clean(chapter_id)
        pages = []
        seen = set()
        try:
            payload = self._get_json(f"/chapter/{chapter_key}") or {}
            chapter = payload.get("chapter") if isinstance(payload, dict) else {}
            for image in (chapter or {}).get("md_images") or []:
                url = self._image_url(image)
                if url and url not in seen:
                    seen.add(url)
                    pages.append(url)
        except Exception:
            pages = []
        return {"id": chapter_key, "pages": pages}

    @staticmethod
    def _image_url(image):
        if isinstance(image, str) and image.startswith("http"):
            return image
        if not isinstance(image, dict):
            return ""
        for key in ("url", "src"):
            value = str(image.get(key) or "").strip()
            if value.startswith("http"):
                return value
        key = str(image.get("b2key") or "").strip().lstrip("/")
        if key:
            return f"https://meo.comick.pictures/{key}"
        return ""


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._errors import CloudflareBlockedError
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            response = self._request("GET", f"{self.domain}/comic/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        from ._comments import _raise_if_cloudflare
        _raise_if_cloudflare(response)
        try:
            html = response_text(response)
        except Exception:
            html = getattr(response, "text", "") or ""
        return parse_comick_reviews(html, offset=offset, limit=limit)


SCRAPER_CLASS = Comick
