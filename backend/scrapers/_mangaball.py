import json
import re
from urllib.parse import urlparse

from .cache import cached
from ._cf import build_sessions, download_image_with_sessions, request_with_fallback
from ._comments import guarded_page_comments
from ._http import NON_CONTENT_IMAGE_SKIP, make_soup

_CHAPTER_IMAGES_RE = re.compile(r"const\s+chapterImages\s*=\s*JSON\.parse\(`([^`]+)`\)")


class Mangaball:

    SITE_TAG = "mangaball"

    def __init__(self):
        self.domain = "https://mangaball.net"
        self.timeout = 6
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            use_cloudscraper=False,
        )
        self._sessions = [s for s in (self.session, self.cf_session) if s is not None]
        self._csrf = ""
        for sess in self._sessions:
            if sess is not None:
                sess.cookies.set("show18PlusContent", "true", domain="mangaball.net")

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    # --- Site-specific hooks provided by the concrete subclass ---
    def _search_api(self, sort="updated_chapters_desc", page=1, query=""):
        raise NotImplementedError

    def _smart_search(self, query):
        raise NotImplementedError

    def _update_csrf(self, html_text=""):
        raise NotImplementedError

    def _api_headers(self):
        raise NotImplementedError

    def _title_id_from_slug(self, slug):
        value = str(slug or "").strip().strip("/")
        if not value:
            return ""
        if "-" in value:
            return value.rsplit("-", 1)[-1]
        return value

    @cached("mangaball_home_v2", ttl_seconds=7200)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}
        try:
            sections["updated"], _ = self._search_api(sort="updated_chapters_desc", page=1)
            if len(sections["updated"]) >= 15:
                sections["popular"] = sections["updated"][:20]
            else:
                sections["popular"], _ = self._search_api(sort="views_desc", page=1)
        except Exception:
            pass
        if not sections["popular"] and sections["updated"]:
            sections["popular"] = sections["updated"][:15]
        sections["featured"] = (sections["popular"] or sections["updated"])[:15]
        return sections

    def get_latest_batch(self, offset=0, limit=30):
        rows = self.get_home_page_sections().get("updated", [])
        safe_offset = max(0, int(offset or 0))
        safe_limit = max(1, min(int(limit or 30), 80))
        cards = rows[safe_offset: safe_offset + safe_limit]
        next_offset = safe_offset + len(cards)
        return {"cards": cards, "hasMore": next_offset < len(rows), "nextOffset": next_offset}

    def get_series_catalog(self):
        catalog = []
        seen = set()
        for page in range(1, 3):
            try:
                rows, has_more = self._search_api(sort="updated_chapters_desc", page=page)
                for row in rows:
                    manga_id = str(row.get("id", "")).strip()
                    if manga_id and manga_id not in seen:
                        seen.add(manga_id)
                        catalog.append(row)
                if not has_more:
                    break
            except Exception:
                break
        return catalog

    @cached("mangaball_search_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = (query or "").strip()
        if not q_raw:
            return []
        try:
            rows = self._smart_search(q_raw)
            if rows:
                return rows[:80]
            rows, _ = self._search_api(sort="updated_chapters_desc", page=1, query=q_raw)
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
            resp = self._request("GET", f"{self.domain}/title-detail/{slug}/")
            self._update_csrf(resp.text)
            soup = make_soup(resp.text)
            title_node = soup.select_one("#comicDetail h6")
            if title_node:
                details["title"] = title_node.get_text(" ", strip=True)
            cover = soup.select_one("img.featured-cover")
            if cover is not None:
                details["image"] = cover.get("src") or cover.get("data-src") or ""
            desc = soup.select_one("#descriptionContent p")
            if desc is not None:
                details["description"] = desc.get_text(" ", strip=True)[:600]
            if not details["image"]:
                og = soup.select_one('meta[property="og:image"]')
                if og and og.get("content"):
                    details["image"] = og["content"]
        except Exception:
            pass
        return details

    @cached("mangaball_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = str(manga_id or "").strip().strip("/")
        chapters = []
        if not slug:
            return chapters

        title_id = self._title_id_from_slug(slug)
        if not title_id:
            return chapters

        try:
            self._update_csrf()
            resp = self._request(
                "POST",
                f"{self.domain}/api/v1/chapter/chapter-listing-by-title-id/",
                data={"title_id": title_id},
                headers=self._api_headers(),
            )
            payload = json.loads(resp.text or "{}")
            chapter_rows = payload.get("ALL_CHAPTERS") or payload.get("chapters") or []
            for chapter in chapter_rows:
                if not isinstance(chapter, dict):
                    continue
                number = chapter.get("number_float", chapter.get("number", ""))
                for translation in chapter.get("translations", []) or []:
                    if not isinstance(translation, dict):
                        continue
                    lang = str(translation.get("language") or "").lower()
                    if lang and lang not in ("en", "en-us", "en-gb"):
                        continue
                    chapter_key = str(translation.get("id") or "").strip()
                    if not chapter_key:
                        continue
                    name = str(translation.get("name") or "").strip()
                    if isinstance(number, float):
                        # 10.0 -> "10" but 10.5 keeps its fraction.
                        number_text = str(number).rstrip("0").rstrip(".")
                    elif number in (None, ""):
                        number_text = ""
                    else:
                        number_text = str(number).strip()
                    if name and number_text and number_text not in name:
                        label = f"Ch. {number_text} {name}".strip()
                    elif name:
                        label = name
                    elif number_text:
                        label = f"Ch. {number_text}"
                    else:
                        label = chapter_key
                    chapters.append({"id": chapter_key, "name": label})
        except Exception:
            pass
        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        slug = str(manga_id or "").strip().strip("/")
        chapter_key = str(chapter_id or "").strip()
        pages = []
        if not chapter_key:
            return {"id": chapter_key, "mangaId": slug, "pages": pages}

        try:
            resp = self._request("GET", f"{self.domain}/chapter-detail/{chapter_key}/")
            self._update_csrf(resp.text)
            seen = set()
            match = _CHAPTER_IMAGES_RE.search(resp.text or "")
            if match:
                images = json.loads(match.group(1))
                for url in images:
                    value = str(url or "").strip()
                    if value and value not in seen:
                        seen.add(value)
                        pages.append(value)

            if not pages:
                soup = make_soup(resp.text)
                for img in soup.select(".chapter-image img, .reading-content img, img"):
                    src = (img.get("data-src") or img.get("src") or "").strip()
                    if not src or src.startswith("data:"):
                        continue
                    low = src.lower()
                    if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                        continue
                    if src in seen:
                        continue
                    seen.add(src)
                    pages.append(src)
        except Exception:
            pass

        return {"id": chapter_key, "mangaId": slug, "pages": pages}

    def download_image(self, url):
        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{self.domain}/",
            origin=self.domain,
            timeout=self.timeout,
            site_hint=self.SITE_TAG,
        )


    def get_series_comments(self, manga_id, offset=0, limit=30):
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._request("GET", f"{self.domain}/title-detail/{slug}/"), offset=offset, limit=limit)
