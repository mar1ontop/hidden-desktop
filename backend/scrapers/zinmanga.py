import json
import re

from .cache import cached
from ._madara_site import MadaraSiteScraper


_SLUG_RE = re.compile(r"^[a-z0-9]+(?:-[a-z0-9]+)*$")
# The series page loads chapters from this JSON API, 100 at a time.
# Twenty pages covers the longest catalog this host currently publishes.
_MAX_CHAPTER_PAGES = 20


class Zinmanga(MadaraSiteScraper):

    SITE_TAG = "zinmanga"
    DOMAIN = "https://www.zinmanga.net"

    @cached("zinmanga_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/").lower()
        if not _SLUG_RE.fullmatch(slug or ""):
            return []
        chapters = []
        seen = set()
        try:
            for page in range(1, _MAX_CHAPTER_PAGES + 1):
                resp = self._request(
                    "GET",
                    f"{self.domain}/api/comics/{slug}/chapters",
                    params={"page": page, "per_page": 100},
                )
                payload = json.loads(self._body(resp) or "{}")
                data = payload.get("data") if isinstance(payload, dict) else None
                rows = data.get("chapters") if isinstance(data, dict) else None
                if not isinstance(rows, list) or not rows:
                    break
                for row in rows:
                    if not isinstance(row, dict):
                        continue
                    chapter_id = str(row.get("chapter_slug") or "").strip().lower()
                    if not _SLUG_RE.fullmatch(chapter_id) or chapter_id in seen:
                        continue
                    seen.add(chapter_id)
                    name = str(row.get("chapter_name") or "").strip() or chapter_id
                    chapters.append({"id": chapter_id, "name": name})
                try:
                    last_page = int(data.get("last_page") or page)
                except (TypeError, ValueError):
                    last_page = page
                if page >= max(1, last_page):
                    break
        except Exception as exc:
            if self._is_protection_error(exc):
                raise
            chapters = []
        if chapters:
            return chapters
        return super().get_chapters(manga_id)


SCRAPER_CLASS = Zinmanga
