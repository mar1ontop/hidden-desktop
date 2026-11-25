from urllib.parse import urlparse

from .cache import cached
from ._madara_site import MadaraSiteScraper
from ._time_utils import append_release_label


class Likemangain(MadaraSiteScraper):
    SITE_TAG = "likemangain"
    DOMAIN = "https://mgread.io"

    @cached("get_chapters_v2", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/").lower()
        chapters = []
        if slug:
            try:
                resp = self._request("GET", f"{self.domain}/manga/{slug}/")
                soup = self._soup(self._body(resp))
                seen = set()
                for anchor in soup.select(".chapter-item a[href], .chapter-list a[href]"):
                    href = (anchor.get("href") or "").strip()
                    if not href:
                        continue
                    path = (urlparse(href).path or "").strip("/")
                    parts = [part for part in path.split("/") if part]
                    if len(parts) < 3 or parts[0] != "manga" or parts[1].lower() != slug:
                        continue
                    chapter_id = parts[2]
                    if not chapter_id or chapter_id in seen:
                        continue
                    seen.add(chapter_id)
                    title = anchor.select_one("h3, h4, .chapter-name")
                    name = ""
                    if title is not None:
                        name = title.get_text(" ", strip=True)
                    if not name:
                        name = anchor.get_text(" ", strip=True) or chapter_id
                    row = anchor.find_parent(["li", "div"])
                    hint = " ".join(row.stripped_strings) if row else ""
                    chapters.append(
                        {"id": chapter_id, "name": append_release_label(name, hint)}
                    )
            except Exception as ex:
                if self._is_protection_error(ex):
                    raise
        if chapters:
            return chapters
        return super().get_chapters(manga_id)


SCRAPER_CLASS = Likemangain
