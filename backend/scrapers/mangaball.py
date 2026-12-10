import json
import re

from .cache import cached
from ._http import NON_CONTENT_IMAGE_SKIP, make_soup
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors
from ._mangaball import Mangaball as _MangaballBase


class Mangaball(_MangaballBase):

    SITE_TAG = "mangaball"

    _STORAGE_IMG_RE = re.compile(
        r"https?://[^\"'<>\s]+/storage/[^\"'<>\s]+\.(?:webp|png|jpe?g)",
        re.IGNORECASE,
    )
    _TITLE_ID_RE = re.compile(r"/covers/([0-9a-f]{20,})/", re.IGNORECASE)
    _OBJECT_ID_RE = re.compile(r"[0-9a-f]{20,}\Z", re.IGNORECASE)
    _EN_LANGS = frozenset({"en", "en-us", "en-gb"})

    def __init__(self):
        super().__init__()
        self.domain = "https://mangaball.net"
        for sess in self._sessions:
            if sess is None:
                continue
            try:
                sess.cookies.set("show18PlusContent", "true", domain="mangaball.net")
            except Exception:
                pass
        self._slug_title_ids = {}

    def _update_csrf(self, html_text=""):
        self._csrf = ""

    def _api_headers(self):
        return {
            "Origin": self.domain,
            "Referer": f"{self.domain}/",
            "X-Requested-With": "XMLHttpRequest",
            "Accept": "application/json, text/plain, */*",
        }

    @staticmethod
    def _cover_from_item(item):
        image = item.get("image") or {}
        if isinstance(image, str):
            return image.strip()
        if not isinstance(image, dict):
            return ""
        for key in ("file", "cdn_mangadex", "cdn_mangaupdate", "cdn_mangaupdates"):
            value = str(image.get(key) or "").strip()
            if value.startswith("http"):
                return value
        return ""

    def _search_api(self, sort="updated_chapters_desc", page=1, query=""):
        data = {
            "search_input": (query or "").strip(),
            "filters[sort]": sort,
            "filters[page]": str(page),
            "filters[tag_included_mode]": "and",
            "filters[tag_excluded_mode]": "and",
            "filters[contentRating]": "any",
            "filters[demographic]": "any",
            "filters[person]": "any",
            "filters[publicationYear]": "",
            "filters[publicationStatus]": "any",
            "filters[translatedLanguage][]": "en",
        }
        resp = self._request(
            "POST",
            f"{self.domain}/api/v1/title/search-advanced",
            data=data,
            headers=self._api_headers(),
        )
        if resp.status_code != 200:
            return [], False
        payload = json.loads(resp.text or "{}")
        rows = []
        for item in payload.get("data", []) or []:
            if not isinstance(item, dict):
                continue
            slug = str(item.get("slug") or "").strip()
            if not slug:
                continue
            title_id = str(item.get("id") or item.get("_id") or "").strip()
            if title_id:
                self._slug_title_ids[slug] = title_id
            rows.append(
                {
                    "id": slug,
                    "mangaId": slug,
                    "title": str(item.get("name") or slug).strip(),
                    "image": self._cover_from_item(item),
                }
            )
        has_more = bool(payload.get("has_next_page") or payload.get("hasNextPage"))
        if not has_more:
            pg = payload.get("pagination") or {}
            if isinstance(pg, dict) and pg:
                try:
                    current = int(pg.get("current_page") or page or 1)
                    total_pages = int(pg.get("total_pages") or 0)
                    total = int(pg.get("total") or 0)
                except (TypeError, ValueError):
                    current, total_pages, total = 1, 0, 0
                if total_pages:
                    has_more = current < total_pages
                elif total and rows:
                    try:
                        has_more = int(page or 1) * len(rows) < total
                    except (TypeError, ValueError):
                        has_more = False
        return rows, has_more

    def _smart_search(self, query):
        return []

    def _resolve_title_id(self, slug):
        value = str(slug or "").strip().strip("/")
        if not value:
            return ""
        if self._OBJECT_ID_RE.match(value):
            return value
        if value in self._slug_title_ids:
            return self._slug_title_ids[value]
        legacy = self._title_id_from_slug(value)
        if legacy and self._OBJECT_ID_RE.match(legacy):
            return legacy
        try:
            rows, _ = self._search_api(
                sort="updated_chapters_desc", page=1, query=value
            )
            for row in rows:
                if str(row.get("id") or "") == value:
                    return self._slug_title_ids.get(value, "")
        except Exception:
            pass
        try:
            resp = self._request("GET", f"{self.domain}/title-detail/{value}")
            match = self._TITLE_ID_RE.search(resp.text or "")
            if match:
                return match.group(1)
        except Exception:
            pass
        return ""

    @cached("mangaball_search_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = (query or "").strip()
        if not q_raw:
            return []
        try:
            rows, _ = self._search_api(
                sort="updated_chapters_desc", page=1, query=q_raw
            )
            return rows[:80]
        except Exception:
            return []

    @cached("mangaball_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        slug = str(manga_id or "").strip().strip("/")
        details = {
            "id": slug,
            "title": slug.replace("-", " ").title(),
            "image": "",
            "description": "",
        }
        if not slug:
            return details
        try:
            resp = self._request("GET", f"{self.domain}/title-detail/{slug}")
            soup = make_soup(resp.text or "")
            title_node = soup.select_one("h1")
            if title_node is not None:
                title = title_node.get_text(" ", strip=True)
                if title:
                    details["title"] = title
            if details["title"] == slug.replace("-", " ").title():
                og_title = soup.select_one('meta[property="og:title"]')
                if og_title is not None and og_title.get("content"):
                    details["title"] = str(og_title["content"]).strip()
            og_image = soup.select_one('meta[property="og:image"]')
            if og_image is not None and og_image.get("content"):
                details["image"] = str(og_image["content"]).strip()
            desc_meta = soup.select_one(
                'meta[property="og:description"], meta[name="description"]'
            )
            if desc_meta is not None and desc_meta.get("content"):
                details["description"] = str(desc_meta["content"]).strip()[:600]
            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
                from_ld_json(soup),
            )
            details["description"] = append_marker(details["description"], tags, max_chars=0)
        except Exception:
            pass
        return details

    @cached("mangaball_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return []
        title_id = self._resolve_title_id(slug)
        if not title_id:
            return []
        try:
            resp = self._request(
                "POST",
                f"{self.domain}/api/v1/chapter/chapter-listing-by-title-id",
                json={"title_id": title_id},
                headers=self._api_headers(),
            )
            payload = json.loads(resp.text or "{}")
        except Exception:
            return []
        chapters = []
        for chapter in payload.get("data") or []:
            if not isinstance(chapter, dict):
                continue
            lang = str(chapter.get("lang") or chapter.get("language") or "").lower()
            if lang and lang not in self._EN_LANGS:
                continue
            chapter_key = str(chapter.get("id") or "").strip()
            if not chapter_key:
                continue
            number = chapter.get("number", chapter.get("chapter_number", ""))
            name = str(chapter.get("name") or "").strip()
            if isinstance(number, float):
                number_text = str(number).rstrip("0").rstrip(".")
            else:
                number_text = str(number or "").strip()
            if name and number_text and number_text not in name:
                label = f"Ch. {number_text} {name}".strip()
            elif name:
                label = name
            elif number_text:
                label = f"Ch. {number_text}"
            else:
                label = chapter_key
            chapters.append({"id": chapter_key, "name": label})
        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        slug = str(manga_id or "").strip().strip("/")
        chapter_key = str(chapter_id or "").strip()
        pages = []
        if not chapter_key:
            return {"id": chapter_key, "mangaId": slug, "pages": pages}
        try:
            resp = self._request(
                "GET", f"{self.domain}/chapter-detail/{chapter_key}"
            )
            text = resp.text or ""
            seen = set()
            for match in self._STORAGE_IMG_RE.finditer(text):
                url = match.group(0).rstrip("\\").strip()
                if not url or url.startswith("data:") or url in seen:
                    continue
                low = url.lower()
                if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                    continue
                seen.add(url)
                pages.append(url)
            if not pages:
                soup = make_soup(text)
                for img in soup.select("img"):
                    src = (img.get("data-src") or img.get("src") or "").strip()
                    if not src or src.startswith("data:") or src in seen:
                        continue
                    low = src.lower()
                    if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                        continue
                    seen.add(src)
                    pages.append(src)
        except Exception:
            pass
        return {"id": chapter_key, "mangaId": slug, "pages": pages}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._request("GET", f"{self.domain}/title-detail/{slug}"), offset=offset, limit=limit)


SCRAPER_CLASS = Mangaball
