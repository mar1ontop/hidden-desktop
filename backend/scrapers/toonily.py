import re

from ._madara import MadaraScraper
from .cache import cached
from ._errors import CloudflareBlockedError
from ._http import make_soup

_SD_COVER_RE = re.compile(r"-[0-9]+x[0-9]+(\.\w+)$")
_SEARCH_CLEAN_RE = re.compile(r"[^a-z0-9]+", re.IGNORECASE)
_COMMENT_KEY_CLEAN_RE = re.compile(r"[^A-Za-z0-9_-]")
_NON_DIGIT_RE = re.compile(r"\D")


def parse_toonily_comments(payload, offset=0, limit=30):
    from ._comments import _plain, pack_comment_threads

    if not isinstance(payload, dict) or "comments" not in payload:
        return {"supported": False, "comments": [], "has_more": False}
    rows = payload.get("comments")
    if not isinstance(rows, list):
        return {"supported": False, "comments": [], "has_more": False}
    built = []
    by_key = {}
    for row in rows:
        item = _toonily_row(row, _plain)
        if item is None:
            continue
        built.append((item, _COMMENT_KEY_CLEAN_RE.sub("", str(row.get("parent_id") or ""))[:80]))
        by_key[item["key"]] = item
    parents = []
    for item, parent_id in built:
        parent = by_key.get(parent_id) if parent_id and parent_id != item["key"] else None
        if parent is None:
            parents.append(item)
        else:
            parent["replies"].append(item)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    if payload.get("hasMore"):
        result["has_more"] = True
    return result


def _toonily_row(row, plain):
    if not isinstance(row, dict) or row.get("is_deleted"):
        return None
    key = _COMMENT_KEY_CLEAN_RE.sub("", str(row.get("id") or ""))[:80]
    text = plain(str(row.get("content") or ""))
    if not key or not text:
        return None
    author = str(row.get("display_name") or row.get("username") or "").strip()
    try:
        likes = max(0, min(1_000_000, int(row.get("upvotes") or 0)))
    except (TypeError, ValueError):
        likes = 0
    return {
        "key": key,
        "author": (author or "Reader")[:80],
        "text": text,
        "likes": likes,
        "replies": [],
    }


class Toonily(MadaraScraper):

    SITE_TAG = "toonily"

    def __init__(self):
        super().__init__(
            base_url="https://toonily.com",
            chapter_endpoint=1,
            directory_path="serie",
            site_tag="toonily",
        )
        self._set_mature_cookie()

    def _set_mature_cookie(self):
        for sess in self._sessions:
            if sess is None:
                continue
            try:
                sess.cookies.set("toonily-mature", "1", domain="toonily.com")
            except Exception:
                pass

    @staticmethod
    def _normalize_manga_id(manga_id):
        value = (manga_id or "").strip().strip("/")
        if not value:
            return ""
        value = value.replace("/webtoon/", "/serie/")
        if value.startswith("http://") or value.startswith("https://"):
            value = value.rstrip("/").split("/")[-1]
        return value

    def _hd_cover_url(self, src):
        src = (src or "").strip()
        if not src:
            return ""
        if "static" in src.lower() and _SD_COVER_RE.search(src):
            return _SD_COVER_RE.sub(r"\1", src)
        return src

    def _get_image(self, img_tag):
        return self._hd_cover_url(super()._get_image(img_tag))

    def _extract_cards_from_soup(self, soup, limit=24):
        cards = super()._extract_cards_from_soup(soup, limit=limit)
        for card in cards:
            card["image"] = self._hd_cover_url(card.get("image", ""))
        return cards

    @cached("toonily_home_v1", ttl_seconds=7200)
    def get_home_page_sections(self):
        sections = super().get_home_page_sections()

        try:
            for path in (
                "/webtoons/?m_orderby=new-manga",
                "/webtoons/?m_orderby=trending",
                "/webtoons/",
            ):
                soup = self._get_soup(f"{self.base_url}{path}")
                cards = self._extract_cards_from_soup(soup, limit=48)
                if len(cards) > len(sections.get("updated", [])):
                    sections["updated"] = cards
                    sections["popular"] = cards[: min(15, len(cards))]
                if len(sections.get("updated", [])) >= 36:
                    break
        except CloudflareBlockedError:
            if not sections.get("updated"):
                raise
        except Exception:
            pass

        if not sections.get("featured"):
            featured_source = sections.get("popular") or sections.get("updated") or []
            sections["featured"] = featured_source[:8]

        return sections

    def search_manga(self, query):
        cleaned = _SEARCH_CLEAN_RE.sub(" ", (query or "")).strip()
        if len(cleaned) < 2:
            return []
        return super().search_manga(cleaned)

    def get_manga_details(self, manga_id):
        return super().get_manga_details(self._normalize_manga_id(manga_id))

    def get_chapters(self, manga_id):
        return super().get_chapters(self._normalize_manga_id(manga_id))

    def get_chapter_details(self, manga_id, chapter_id):
        slug = self._normalize_manga_id(manga_id)
        chapter_key = str(chapter_id or "").strip().strip("/")
        if not slug or not chapter_key:
            return {
                "id": chapter_key,
                "mangaId": slug,
                "chapterId": chapter_key,
                "pages": [],
            }
        try:
            referer = f"{self.base_url}/{self.directory_path}/{slug}/"
            url = f"{self.base_url}/{self.directory_path}/{slug}/{chapter_key}/"
            resp = self._request("GET", url, headers={"Referer": referer})
            if resp.status_code >= 400:
                raise RuntimeError(f"chapter fetch failed: {resp.status_code}")
            soup = make_soup(resp.text)
            pages = []
            seen = set()
            for img in soup.select(
                "div.page-break img, .reading-content img, img.wp-manga-chapter-img, #readerarea img"
            ):
                src = self._get_image(img)
                if not src or src in seen:
                    continue
                seen.add(src)
                pages.append(src)
            if pages:
                return {
                    "id": chapter_key,
                    "mangaId": slug,
                    "chapterId": chapter_key,
                    "pages": pages,
                }
        except Exception:
            pass
        return super().get_chapter_details(slug, chapter_key)

    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare
        from ._errors import CloudflareBlockedError

        slug = self._normalize_manga_id(str(manga_id or ""))
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            soup = self._get_soup(f"{self.base_url}/{self.directory_path}/{slug}/")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        node = soup.select_one("[data-post-id]") if hasattr(soup, "select_one") else None
        post_id = _NON_DIGIT_RE.sub("", str(node.get("data-post-id") if node is not None else ""))
        if not post_id:
            return {"supported": False, "comments": [], "has_more": False}
        chapter = str(node.get("data-chapter") or "0")
        api_root = str(node.get("data-api-url") or "https://comments.tnlycdn.com").rstrip("/")
        try:
            response = self._request(
                "GET",
                f"{api_root}/api/comments/{post_id}",
                params={"chapterId": chapter or "0", "sort": "newest", "limit": "30", "offset": "0"},
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(response)
        try:
            payload = response.json()
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        return parse_toonily_comments(payload, offset=offset, limit=limit)


SCRAPER_CLASS = Toonily
