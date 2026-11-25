import re
from html import unescape
from urllib.parse import quote_plus

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError


class Kitsu:
    SITE_TAG = "kitsu"
    BASE_URL = "https://kitsu.io"
    API = "https://kitsu.io/api/edge/manga"

    def __init__(self):
        self.domain = self.BASE_URL
        self.timeout = 12
        self.session, self.cf_session, _ua = build_sessions(self.SITE_TAG, f"{self.domain}/")
        self._sessions = [self.session]

    def _request(self, method, url, **kwargs):
        headers = {"Accept": "application/vnd.api+json"}
        headers.update(kwargs.pop("headers", {}) or {})
        kwargs["headers"] = headers
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    @staticmethod
    def _clean(value):
        return re.sub(r"\s+", " ", unescape(str(value or ""))).strip()

    def _cards(self, payload, limit=24):
        cards = []
        seen = set()
        for row in (payload or {}).get("data") or []:
            if not isinstance(row, dict):
                continue
            attr = row.get("attributes") or {}
            titles = attr.get("titles") or {}
            title = self._clean(titles.get("en") or attr.get("canonicalTitle"))
            if not titles.get("en"):
                continue
            manga_id = str(row.get("id") or "").strip()
            if not title or not manga_id or manga_id in seen:
                continue
            poster = attr.get("posterImage") or {}
            image = self._clean(poster.get("small") or poster.get("original"))
            seen.add(manga_id)
            cards.append({"id": manga_id, "mangaId": manga_id, "title": title, "image": image})
            if len(cards) >= limit:
                break
        return cards

    def _get(self, params):
        response = self._request("GET", self.API, params=params)
        if not response.ok:
            return {}
        try:
            payload = response.json()
        except Exception:
            return {}
        return payload if isinstance(payload, dict) else {}

    @cached("kitsu_search_v1", ttl_seconds=600)
    def search_manga(self, query):
        query = self._clean(query)
        if len(query) < 2:
            return []
        try:
            payload = self._get({"filter[text]": query, "page[limit]": 20})
            return self._cards(payload, limit=20)
        except Exception:
            return []

    @cached("kitsu_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        try:
            cards = self._cards(self._get({"sort": "-userCount", "page[limit]": 20}), limit=20)
        except CloudflareBlockedError:
            raise
        except Exception:
            cards = []
        return {"updated": cards, "popular": cards[:15], "featured": cards[:12]}

    @cached("kitsu_details_v1", ttl_seconds=43200)
    def get_manga_details(self, manga_id):
        manga_key = self._clean(manga_id)
        title, desc, image = manga_key, "", ""
        try:
            response = self._request("GET", f"{self.API}/{quote_plus(manga_key)}")
            if response.ok:
                row = (response.json() or {}).get("data") or {}
                attr = row.get("attributes") or {}
                titles = attr.get("titles") or {}
                title = self._clean(titles.get("en") or attr.get("canonicalTitle")) or manga_key
                desc = self._clean(attr.get("synopsis"))[:800]
                poster = attr.get("posterImage") or {}
                image = self._clean(poster.get("small") or poster.get("original"))
        except Exception:
            pass
        return {"id": manga_key, "title": title, "description": desc, "image": image}

    def get_chapters(self, manga_id):
        return []

    def get_chapter_details(self, manga_id, chapter_id):
        return {"id": str(chapter_id or ""), "pages": []}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from urllib.parse import quote_plus
        from ._errors import CloudflareBlockedError
        slug = self._clean(manga_id).strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            response = self._request(
                "GET",
                f"{self.API}/{quote_plus(slug)}/reviews",
                params={
                    "page[limit]": "20",
                    "page[offset]": str(max(0, int(offset or 0))),
                    "include": "user",
                },
            )
            if not response.ok:
                return {"supported": False, "comments": [], "has_more": False}
            payload = response.json()
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        names = {}
        for row in payload.get("included") or []:
            if isinstance(row, dict) and row.get("type") == "users":
                names[str(row.get("id") or "")] = self._clean((row.get("attributes") or {}).get("name"))
        rows = [row for row in (payload.get("data") or []) if isinstance(row, dict)]
        overflow = len(rows) > 30
        comments = []
        for row in rows[:30]:
            attr = row.get("attributes") or {}
            raw_text = re.sub(r"<[^>]+>", " ", str(attr.get("content") or attr.get("reaction") or ""))
            text = self._clean(raw_text)[:500]
            key = str(row.get("id") or "").strip()
            if not text or not key:
                continue
            user_id = str((((row.get("relationships") or {}).get("user") or {}).get("data") or {}).get("id") or "")
            likes = attr.get("likesCount") or 0
            try:
                likes = max(0, min(1_000_000, int(likes)))
            except (TypeError, ValueError):
                likes = 0
            comments.append({
                "key": key[:80],
                "parent_key": "",
                "author": (names.get(user_id) or "Reader")[:80],
                "text": text,
                "likes": likes,
            })
        comments.sort(key=lambda row: (-row["likes"], row["key"]))
        return {
            "supported": True,
            "comments": comments,
            "has_more": overflow or bool((payload.get("links") or {}).get("next")),
        }


SCRAPER_CLASS = Kitsu
