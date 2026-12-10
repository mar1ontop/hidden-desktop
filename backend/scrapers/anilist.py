import re
from html import unescape

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError


_QUERY = """
query ($search: String, $sort: [MediaSort]) {
  Page(page: 1, perPage: 20) {
    media(type: MANGA, search: $search, sort: $sort, isAdult: false) {
      id
      description
      title { english romaji }
      coverImage { large }
    }
  }
}
"""
_DETAILS_QUERY = """
query ($id: Int) {
  Media(id: $id, type: MANGA) {
    id
    description
    title { english romaji }
    coverImage { large }
  }
}
"""
_TAG_RE = re.compile(r"<[^>]+>")
_WS_RE = re.compile(r"\s+")
_REVIEWS_QUERY = """
query ($id: Int, $page: Int) {
  Media(id: $id, type: MANGA) {
    reviews(sort: RATING_DESC, page: $page, perPage: 30) {
      pageInfo { hasNextPage }
      nodes { id summary ratingAmount user { name } }
    }
  }
}
""".strip()


class Anilist:
    SITE_TAG = "anilist"
    BASE_URL = "https://anilist.co"
    API = "https://graphql.anilist.co"

    def __init__(self):
        self.domain = self.BASE_URL
        self.timeout = 12
        self.session, self.cf_session, _ua = build_sessions(self.SITE_TAG, f"{self.domain}/")
        self._sessions = [self.session]
        self.session.headers["Accept"] = "application/json"

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    @staticmethod
    def _clean(value):
        text = _TAG_RE.sub(" ", unescape(str(value or "")))
        return _WS_RE.sub(" ", text).strip()

    def _media(self, search=None, sort=None):
        variables = {"sort": sort or ["POPULARITY_DESC"]}
        if search:
            variables["search"] = search
        response = self._request(
            "POST",
            self.API,
            json={"query": _QUERY, "variables": variables},
        )
        if not response.ok:
            return []
        try:
            payload = response.json()
        except Exception:
            return []
        page = ((payload or {}).get("data") or {}).get("Page") or {}
        media = page.get("media")
        return media if isinstance(media, list) else []

    def _cards(self, media):
        cards = []
        seen = set()
        for item in media:
            if not isinstance(item, dict):
                continue
            titles = item.get("title") or {}
            title = self._clean(titles.get("english") or titles.get("romaji"))
            manga_id = str(item.get("id") or "").strip()
            if not title or not manga_id or manga_id in seen:
                continue
            seen.add(manga_id)
            cover = item.get("coverImage") or {}
            cards.append(
                {
                    "id": manga_id,
                    "mangaId": manga_id,
                    "title": title,
                    "image": self._clean(cover.get("large")),
                }
            )
        return cards

    @cached("anilist_search_v1", ttl_seconds=600)
    def search_manga(self, query):
        query = self._clean(query)
        if len(query) < 2:
            return []
        try:
            return self._cards(self._media(search=query, sort=["SEARCH_MATCH"]))
        except Exception:
            return []

    @cached("anilist_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        try:
            cards = self._cards(self._media(sort=["TRENDING_DESC"]))
        except CloudflareBlockedError:
            raise
        except Exception:
            cards = []
        return {"updated": cards, "popular": cards[:15], "featured": cards[:12]}

    def _media_by_id(self, media_id):
        try:
            media_id = int(str(media_id).strip())
        except (TypeError, ValueError):
            return {}
        try:
            response = self._request(
                "POST",
                self.API,
                json={"query": _DETAILS_QUERY, "variables": {"id": media_id}},
            )
        except Exception:
            return {}
        if not response.ok:
            return {}
        try:
            payload = response.json()
        except Exception:
            return {}
        media = ((payload or {}).get("data") or {}).get("Media")
        return media if isinstance(media, dict) else {}

    @cached("anilist_details_v2", ttl_seconds=43200)
    def get_manga_details(self, manga_id):
        manga_key = self._clean(manga_id)
        if manga_key.isdigit():
            media = self._media_by_id(manga_key)
            if media and str(media.get("id") or "") == manga_key:
                titles = media.get("title") or {}
                cover = media.get("coverImage") or {}
                return {
                    "id": manga_key,
                    "title": self._clean(titles.get("english") or titles.get("romaji")) or manga_key,
                    "description": self._clean(media.get("description"))[:800],
                    "image": self._clean(cover.get("large")),
                }
        try:
            rows = self._cards(self._media(search=manga_key, sort=["SEARCH_MATCH"]))
        except Exception:
            rows = []
        for card in rows:
            if card["id"] == manga_key:
                return {
                    "id": manga_key,
                    "title": card["title"],
                    "description": "",
                    "image": card.get("image") or "",
                }
        title = rows[0]["title"] if rows else manga_key
        return {"id": manga_key, "title": title, "description": "", "image": ""}

    def get_chapters(self, manga_id):
        return []

    def get_chapter_details(self, manga_id, chapter_id):
        return {"id": str(chapter_id or ""), "pages": []}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        key = self._clean(manga_id)
        if not key.isdigit():
            return {"supported": False, "comments": [], "has_more": False}
        page = (max(0, int(offset or 0)) // 30) + 1
        query = _REVIEWS_QUERY
        try:
            response = self._request(
                "POST",
                self.API,
                json={"query": query, "variables": {"id": int(key), "page": page}},
            )
            payload = response.json()
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        media = ((payload.get("data") or {}).get("Media") or {})
        if not media:
            return {"supported": False, "comments": [], "has_more": False}
        reviews = media.get("reviews") or {}
        nodes = [node for node in (reviews.get("nodes") or []) if isinstance(node, dict)]
        overflow = len(nodes) > 30
        nodes = nodes[:30]
        comments = []
        for node in nodes:
            text = self._clean(node.get("summary"))[:500]
            review_id = str(node.get("id") or "").strip()
            if not text or not review_id:
                continue
            user = node.get("user") or {}
            likes = node.get("ratingAmount") or 0
            try:
                likes = max(0, min(1_000_000, int(likes)))
            except (TypeError, ValueError):
                likes = 0
            comments.append({
                "key": review_id[:80],
                "parent_key": "",
                "author": self._clean(user.get("name"))[:80] or "Reader",
                "text": text,
                "likes": likes,
            })
        has_more = overflow or bool((reviews.get("pageInfo") or {}).get("hasNextPage"))
        return {"supported": True, "comments": comments, "has_more": has_more}


SCRAPER_CLASS = Anilist
