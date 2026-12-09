import base64
import hashlib
import html
import json
import os
import re
from typing import Any

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import upgrade_cover_url

try:
    from Crypto.Cipher import AES as _AES
except ImportError:
    _AES = None

_AES_KEY = b"Xot36i3lK3:v1"
_AES_KEY_ENV = "HIDDEN_ALLMANGA_AES_KEY"
_AES_KEY_BYTES = hashlib.sha256(_AES_KEY).digest()

def _resolve_aes_key_bytes() -> bytes:
    try:
        override = os.environ.get(_AES_KEY_ENV, "").strip()
        if override:
            return hashlib.sha256(override.encode("utf-8")).digest()
    except Exception:
        pass
    return _AES_KEY_BYTES
_THUMBNAIL_CDN = "https://wp.youtube-anime.com/aln.youtube-anime.com/"
_URL_RE = re.compile(r"^https?://", re.I)
_BR_RE = re.compile(r"<br\s*/?>", re.I)
_TAG_RE = re.compile(r"<[^>]+>")
_WS_RE = re.compile(r"\s+")
_CHAPTER_REF_FULL_RE = re.compile(r"^chapter-(.+?)-(sub|raw)$", re.I)
_CHAPTER_REF_PREFIX_RE = re.compile(r"^chapter-(.+)$", re.I)
_CHAPTER_SORT_RE = re.compile(r"^chapter-(-?\d+(?:\.\d+)?)(?:-(?:sub|raw))?$", re.I)
_THUMB_NAME_RE = re.compile(r"^(.*?)([\w-]+)\.(jpg|png|jpeg|webp)$", re.I)
_EPISODE_INFO_QUERY = """
query($showId: String!, $episodeNumStart: Float!, $episodeNumEnd: Float!) {
  episodeInfos(showId: $showId, episodeNumStart: $episodeNumStart, episodeNumEnd: $episodeNumEnd) {
    thumbnails
    pictureUrlsProcessed
  }
}
""".strip()

_POPULAR_QUERY = """
query (
  $type: VaildPopularTypeEnumType!
  $size: Int!
  $page: Int
  $dateRange: Int
  $allowAdult: Boolean
  $allowUnknown: Boolean
) {
  queryPopular(
    type: $type
    size: $size
    dateRange: $dateRange
    page: $page
    allowAdult: $allowAdult
    allowUnknown: $allowUnknown
  ) {
    recommendations {
      anyCard {
        _id
        name
        thumbnail
        englishName
      }
    }
  }
}
""".strip()

_SEARCH_QUERY = """
query (
  $search: SearchInput
  $size: Int
  $page: Int
  $translationType: VaildTranslationTypeMangaEnumType
  $countryOrigin: VaildCountryOriginEnumType
) {
  mangas(
    search: $search
    limit: $size
    page: $page
    translationType: $translationType
    countryOrigin: $countryOrigin
  ) {
    edges {
      _id
      name
      thumbnail
      englishName
    }
  }
}
""".strip()

_DETAILS_QUERY = """
query ($id: String!) {
  manga(_id: $id) {
    _id
    name
    thumbnail
    description
    authors
    genres
    tags
    status
    altNames
    englishName
  }
}
""".strip()

_CHAPTERS_QUERY = """
query ($id: String!, $showId: String!) {
  manga(_id: $id) {
    _id
    name
    availableChaptersDetail
  }
  episodeInfos(
    showId: $showId
    episodeNumStart: 0
    episodeNumEnd: 9999
  ) {
    episodeIdNum
    notes
    uploadDates
  }
}
""".strip()

_ALLMANGA_API = "https://api.allanime.day/api"
_ALLMANGA_REVIEW_PAGE = 20
_ALLMANGA_REVIEWS_QUERY = """
query ($search: ReviewsSearch!) {
  queryReviews(search: $search) {
    edges {
      _id
      deleteFlag
      likesCount
      user { displayName }
      comment
    }
  }
}
""".strip()
_ALLMANGA_REPLIES_QUERY = """
query ($search: CommentsSearch!) {
  queryComments(search: $search) {
    edges {
      _id
      deleteFlag
      user { displayName }
      comment
    }
  }
}
""".strip()


def _allmanga_likes(value) -> int:
    from ._comments import _clamp_likes

    if isinstance(value, bool) or value is None:
        return 0
    if isinstance(value, (int, float)):
        return min(1_000_000, max(0, int(value)))
    text = str(value).strip()
    if text.startswith("-"):
        return 0
    return _clamp_likes(text)


def _allmanga_row(edge, reply=False):
    from ._comments import _KEY_OK_RE, _plain

    if not isinstance(edge, dict) or edge.get("deleteFlag"):
        return None
    raw = edge.get("comment")
    reply_count = 0
    likes_value = edge.get("likesCount")
    if isinstance(raw, dict):
        text = _plain(raw.get("content") or "")
        if likes_value is None:
            likes_value = raw.get("likesCount")
        try:
            reply_count = int(raw.get("commentCount") or 0)
        except (TypeError, ValueError):
            reply_count = 0
    else:
        text = _plain(str(raw or ""))
    key = str(edge.get("_id") or "").strip()
    if not text or not _KEY_OK_RE.fullmatch(key):
        return None
    user = edge.get("user") if isinstance(edge.get("user"), dict) else {}
    author = _plain(str(user.get("displayName") or ""))[:80] or "Reader"
    row = {
        "key": key,
        "author": author,
        "text": text,
        "likes": _allmanga_likes(likes_value),
        "replies": [],
    }
    if not reply:
        row["reply_count"] = max(0, reply_count)
    return row


_PAGE_QUERY = """
query (
  $id: String!
  $translationType: VaildTranslationTypeMangaEnumType!
  $chapterNum: String!
) {
  chapterPages(
    mangaId: $id
    translationType: $translationType
    chapterString: $chapterNum
  ) {
    edges {
      pictureUrls
      pictureUrlHead
    }
  }
}
""".strip()


def _decrypt_tobeparsed(encoded: str) -> dict[str, Any]:
    if not encoded or _AES is None:
        return {}
    try:
        raw = base64.b64decode(encoded)
        if len(raw) < 29:
            return {}
        nonce = raw[1:13]
        ciphertext = raw[13:]
        cipher = _AES.new(_resolve_aes_key_bytes(), _AES.MODE_GCM, nonce=nonce)
        plain = cipher.decrypt_and_verify(ciphertext[:-16], ciphertext[-16:])
        payload = json.loads(plain.decode("utf-8"))
    except Exception:
        return {}
    return payload if isinstance(payload, dict) else {}


class AllManga:

    SITE_TAG = "allmanga"

    def __init__(self):
        self.base_url = "https://allmanga.to"
        self.api_url = "https://api.allanime.day/api"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.base_url}/",
            use_cloudscraper=True,
        )
        self._sessions = [s for s in (self.cf_session, self.session) if s is not None]

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _gql(self, query: str, variables: dict[str, Any] | None = None) -> dict[str, Any]:
        payload: dict[str, Any] = {"query": query}
        if variables:
            payload["variables"] = variables

        resp = self._request(
            "POST",
            self.api_url,
            json=payload,
            headers={
                "Origin": self.base_url,
                "Referer": f"{self.base_url}/",
                "Accept": "application/json, text/plain, */*",
                "Content-Type": "application/json",
                "Accept-Encoding": "identity",
            },
        )
        resp.raise_for_status()
        data = resp.json()
        return data if isinstance(data, dict) else {}

    @staticmethod
    def _clean_text(value: str, limit: int = 600) -> str:
        text = html.unescape(str(value or ""))
        text = _BR_RE.sub("\n", text)
        text = _TAG_RE.sub(" ", text)
        text = _WS_RE.sub(" ", text).strip()
        return text[:limit] if text else ""

    def _normalize_thumbnail(self, src: str) -> str:
        src = (src or "").strip()
        if not src:
            return ""
        if src.startswith("//"):
            src = "https:" + src
        elif not _URL_RE.match(src):
            src = f"{_THUMBNAIL_CDN}{src.lstrip('/')}"
        return upgrade_cover_url(src)

    def _card_from_entry(self, entry: dict[str, Any] | None) -> dict[str, str] | None:
        if not isinstance(entry, dict):
            return None

        mid = (entry.get("_id") or "").strip()
        if not mid:
            return None

        title = (entry.get("englishName") or entry.get("name") or mid).strip()
        return {
            "id": mid,
            "mangaId": mid,
            "title": title,
            "image": self._normalize_thumbnail(entry.get("thumbnail") or ""),
        }

    def _cards_from_popular(self, data: dict[str, Any], limit: int = 24) -> list[dict[str, str]]:
        cards: list[dict[str, str]] = []
        seen: set[str] = set()
        recommendations = (
            ((data.get("data") or {}).get("queryPopular") or {}).get("recommendations") or []
        )
        for row in recommendations:
            card = self._card_from_entry((row or {}).get("anyCard"))
            if not card or card["id"] in seen:
                continue
            seen.add(card["id"])
            cards.append(card)
            if len(cards) >= limit:
                break
        return cards

    def _cards_from_search(self, data: dict[str, Any], limit: int = 24) -> list[dict[str, str]]:
        cards: list[dict[str, str]] = []
        seen: set[str] = set()
        edges = (((data.get("data") or {}).get("mangas") or {}).get("edges") or [])
        for row in edges:
            card = self._card_from_entry(row)
            if not card or card["id"] in seen:
                continue
            seen.add(card["id"])
            cards.append(card)
            if len(cards) >= limit:
                break
        return cards

    @staticmethod
    def _parse_chapter_ref(chapter_id: str) -> tuple[str, str]:
        raw = (chapter_id or "").strip().strip("/")
        translation = "sub"
        if not raw:
            return "", translation

        match = _CHAPTER_REF_FULL_RE.match(raw)
        if match:
            return match.group(1), match.group(2).lower()

        match = _CHAPTER_REF_PREFIX_RE.match(raw)
        if match:
            return match.group(1), translation

        return raw, translation

    @staticmethod
    def _chapter_sort_key(value: Any) -> float:
        raw = str(value or "").strip()
        match = _CHAPTER_SORT_RE.match(raw)
        if match:
            try:
                return float(match.group(1))
            except (TypeError, ValueError):
                return 0.0
        try:
            return float(raw)
        except (TypeError, ValueError):
            return 0.0

    def _normalize_page_head(self, server: str) -> str:
        server = (server or "").strip()
        if not server:
            return ""
        if _URL_RE.match(server):
            return server.rstrip("/")
        return f"https://{server.lstrip('/')}".rstrip("/")

    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            data = self._gql(
                _SEARCH_QUERY,
                {
                    "search": {
                        "query": query.strip(),
                        "sortBy": "Latest_Update",
                        "isManga": True,
                        "allowAdult": True,
                        "allowUnknown": False,
                    },
                    "size": 20,
                    "page": 1,
                    "translationType": "sub",
                    "countryOrigin": "ALL",
                },
            )
            return self._cards_from_search(data, limit=20)
        except Exception:
            return []

    @cached("allmanga_home_v1", ttl_seconds=7200)
    def get_home_page_sections(self):
        updated: list[dict[str, str]] = []
        popular: list[dict[str, str]] = []

        try:
            latest_data = self._gql(
                _SEARCH_QUERY,
                {
                    "search": {
                        "sortBy": "Latest_Update",
                        "isManga": True,
                        "allowAdult": True,
                        "allowUnknown": False,
                    },
                    "size": 24,
                    "page": 1,
                    "translationType": "sub",
                    "countryOrigin": "ALL",
                },
            )
            updated = self._cards_from_search(latest_data, limit=24)
        except CloudflareBlockedError:
            raise
        except Exception:
            updated = []

        try:
            popular_data = self._gql(
                _POPULAR_QUERY,
                {
                    "type": "manga",
                    "size": 24,
                    "page": 1,
                    "dateRange": 0,
                    "allowAdult": True,
                    "allowUnknown": False,
                },
            )
            popular = self._cards_from_popular(popular_data, limit=24)
        except CloudflareBlockedError:
            raise
        except Exception:
            popular = []

        if not updated and popular:
            updated = popular[: min(20, len(popular))]
        if not popular and updated:
            popular = updated[: min(20, len(updated))]

        return {"updated": updated, "popular": popular}

    def get_manga_details(self, manga_id):
        mid = (manga_id or "").strip().strip("/")
        if not mid:
            return {"id": manga_id or "", "title": "", "description": "", "image": ""}

        try:
            data = self._gql(_DETAILS_QUERY, {"id": mid})
            manga = (data.get("data") or {}).get("manga") or {}
            title = (manga.get("englishName") or manga.get("name") or mid).strip()
            desc = self._clean_text(manga.get("description") or "")

            alt_names = manga.get("altNames") or []
            if alt_names:
                alt_block = "\n".join(f"• {str(name).strip()}" for name in alt_names if str(name).strip())
                if alt_block:
                    desc = (desc + "\n\nAlternative Titles:\n" + alt_block).strip()

            genres = manga.get("genres") or []
            tags = manga.get("tags") or []
            genre_text = ", ".join(str(g).strip() for g in (genres + tags) if str(g).strip())
            if genre_text and desc:
                desc = f"{desc}\n\nGenres: {genre_text}"[:600]
            elif genre_text:
                desc = f"Genres: {genre_text}"[:600]

            return {
                "id": mid,
                "title": title,
                "description": desc,
                "image": self._normalize_thumbnail(manga.get("thumbnail") or ""),
            }
        except Exception:
            return {"id": mid, "title": mid, "description": "", "image": ""}

    def get_chapters(self, manga_id):
        mid = (manga_id or "").strip().strip("/")
        if not mid:
            return []

        try:
            data = self._gql(
                _CHAPTERS_QUERY,
                {
                    "id": mid,
                    "showId": f"manga@{mid}",
                },
            )
            data_root = data.get("data") or {}

            available = set()
            manga_data = data_root.get("manga") or {}
            avail_detail = manga_data.get("availableChaptersDetail") or {}
            for ch_num in (avail_detail.get("sub") or []):
                s = str(ch_num).strip()
                if s:
                    available.add(s)

            rows = data_root.get("episodeInfos") or []
            episode_map: dict[str, dict] = {}
            for row in rows:
                if not isinstance(row, dict):
                    continue
                num = row.get("episodeIdNum")
                if num is None:
                    continue
                num_str = str(num).strip()
                if num_str:
                    episode_map[num_str] = row

            chapter_nums = available if available else set(episode_map.keys())

            chapters: list[dict[str, str]] = []
            seen: set[str] = set()

            for num_str in chapter_nums:
                if not num_str or num_str in seen:
                    continue
                seen.add(num_str)

                name = f"Chapter {num_str}"
                row = episode_map.get(num_str)
                if row:
                    notes = (row.get("notes") or "").strip()
                    if notes and not re.search(r"\d", notes):
                        name = f"{name}: {notes}"

                chapters.append(
                    {
                        "id": f"chapter-{num_str}-sub",
                        "name": name,
                    }
                )

            chapters.sort(key=lambda item: self._chapter_sort_key(item["id"]), reverse=True)
            return chapters[:200]
        except Exception:
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        mid = (manga_id or "").strip().strip("/")
        chapter_num, translation = self._parse_chapter_ref(chapter_id)
        if not mid or not chapter_num:
            return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}

        try:
            ep_num = float(chapter_num)
            ep_data = self._gql(
                _EPISODE_INFO_QUERY,
                {
                    "showId": f"manga@{mid}",
                    "episodeNumStart": ep_num,
                    "episodeNumEnd": ep_num,
                }
            )
            infos = (ep_data.get("data") or {}).get("episodeInfos") or []
            if infos:
                info = infos[0]
                thumbnails = info.get("thumbnails") or []
                processed = info.get("pictureUrlsProcessed")
                if thumbnails and processed:
                    thumb_url = thumbnails[0]
                    match = _THUMB_NAME_RE.search(thumb_url)
                    if match:
                        base_path = match.group(1)
                        ext = match.group(3)
                        base_path = base_path.replace("https://img.youtube-anime.com", _THUMBNAIL_CDN.rstrip("/"))
                        if not _URL_RE.match(base_path):
                            if base_path.startswith("//"):
                                base_path = "https:" + base_path
                            else:
                                base_path = f"{_THUMBNAIL_CDN}{base_path.lstrip('/')}"
                        try:
                            count = int(processed)
                            pages = [f"{base_path}{i}.{ext}" for i in range(1, count + 1)]
                            if pages:
                                return {
                                    "mangaId": mid,
                                    "chapterId": chapter_id,
                                    "pages": pages,
                                }
                        except ValueError:
                            pass
        except Exception:
            pass

        try:
            data = self._gql(
                _PAGE_QUERY,
                {
                    "id": f"manga@{mid}",
                    "translationType": translation,
                    "chapterNum": chapter_num,
                },
            )

            page_data: dict[str, Any] = {}
            encrypted = (data.get("data") or {}).get("tobeparsed")
            if encrypted:
                page_data = _decrypt_tobeparsed(encrypted)
            elif isinstance((data.get("data") or {}).get("chapterPages"), dict):
                page_data = {"chapterPages": data["data"]["chapterPages"]}

            edges = (((page_data.get("chapterPages") or {}).get("edges") or []))
            if not edges:
                return {
                    "mangaId": mid,
                    "chapterId": chapter_id,
                    "pages": [],
                }

            server = self._normalize_page_head((edges[0] or {}).get("pictureUrlHead") or "")
            pages: list[str] = []
            seen: set[str] = set()

            for item in edges[0].get("pictureUrls") or []:
                if not isinstance(item, dict):
                    continue
                rel = (item.get("url") or "").strip()
                if not rel:
                    continue
                if _URL_RE.match(rel):
                    src = rel
                elif server:
                    src = f"{server}/{rel.lstrip('/')}"
                else:
                    src = f"{_THUMBNAIL_CDN}{rel.lstrip('/')}"

                if src in seen:
                    continue
                seen.add(src)
                pages.append(src)

            return {
                "mangaId": mid,
                "chapterId": chapter_id,
                "pages": pages,
            }
        except Exception:
            return {"mangaId": mid, "chapterId": chapter_id, "pages": []}

    def download_image(self, url):
        from ._cf import download_image_with_sessions

        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{self.base_url}/",
            origin=self.base_url,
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
        """Read the review list the manga page's CommentsBox already requests."""
        from ._comments import _KEY_OK_RE, pack_comment_threads

        unsupported = {"supported": False, "comments": [], "has_more": False}
        slug = str(manga_id or "").strip().strip("/")
        if not slug or not _KEY_OK_RE.fullmatch(slug):
            return unsupported
        offset = max(0, int(offset or 0))
        limit = min(30, max(1, int(limit or 30)))
        collected = []
        for page in (1, 2, 3):
            search = {"showId": slug, "format": "manga", "sortBy": "Popular"}
            if page > 1:
                search["page"] = page
            edges = self._allmanga_edges(_ALLMANGA_REVIEWS_QUERY, "queryReviews", search, slug)
            if edges is None:
                if page == 1:
                    return unsupported
                break
            for edge in edges:
                row = _allmanga_row(edge)
                if row:
                    collected.append(row)
            if len(edges) < _ALLMANGA_REVIEW_PAGE or len(collected) > offset + limit:
                break
        collected.sort(key=lambda item: (-int(item["likes"]), item["key"]))
        for row in collected[offset:offset + limit]:
            if row.pop("reply_count", 0) <= 0:
                continue
            replies = self._allmanga_edges(
                _ALLMANGA_REPLIES_QUERY,
                "queryComments",
                {"referenceId": row["key"], "format": "review", "sortBy": "Popular"},
                slug,
            )
            row["replies"] = [item for item in (_allmanga_row(edge, reply=True) for edge in replies or []) if item]
        for row in collected:
            row.pop("reply_count", None)
        return pack_comment_threads(collected, offset=offset, limit=limit)

    def _allmanga_edges(self, query, field, search, slug):
        from ._comments import _raise_if_cloudflare

        response = self._request(
            "POST",
            getattr(self, "api_url", None) or _ALLMANGA_API,
            json={"query": query, "variables": {"search": search}},
            headers={
                "Origin": getattr(self, "base_url", None) or "https://allmanga.to",
                "Referer": f"{getattr(self, 'base_url', None) or 'https://allmanga.to'}/manga/{slug}",
                "Accept": "application/json, text/plain, */*",
                "Content-Type": "application/json",
                "Accept-Encoding": "identity",
            },
            timeout=getattr(self, "timeout", 8),
        )
        _raise_if_cloudflare(response)
        if hasattr(response, "raise_for_status"):
            response.raise_for_status()
        payload = response.json()
        if not isinstance(payload, dict):
            return None
        block = (payload.get("data") or {}).get(field) if isinstance(payload.get("data"), dict) else None
        if not isinstance(block, dict) or not isinstance(block.get("edges"), list):
            return None
        return block["edges"]
