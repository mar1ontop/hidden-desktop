from .cache import cached
from ._madara_site import MadaraSiteScraper
from ._time_utils import append_release_label


class LunaScans(MadaraSiteScraper):
    SITE_TAG = "lunascans"
    DOMAIN = "https://tuhafscans.com"

    @cached("get_chapters_v2", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/").lower()
        chapters = []
        if slug:
            try:
                resp = self._request("GET", f"{self.domain}/manga/{slug}/")
                soup = self._soup(self._body(resp))
                seen = set()
                for anchor in soup.select("#tuhaf-chapter-grid a.tuhaf-ch-item[href]"):
                    href = (anchor.get("href") or "").strip().rstrip("/")
                    if not href:
                        continue
                    chapter_id = href.split("/")[-1]
                    if not chapter_id or chapter_id in seen:
                        continue
                    seen.add(chapter_id)
                    name_node = anchor.select_one(".tuhaf-ch-name")
                    date_node = anchor.select_one(".tuhaf-ch-date")
                    name = ""
                    if name_node is not None:
                        name = name_node.get_text(" ", strip=True)
                    if not name:
                        name = chapter_id
                    date_text = date_node.get_text(" ", strip=True) if date_node else ""
                    chapters.append(
                        {"id": chapter_id, "name": append_release_label(name, date_text)}
                    )
            except Exception as ex:
                if self._is_protection_error(ex):
                    raise
        if chapters:
            return chapters
        return super().get_chapters(manga_id)


SCRAPER_CLASS = LunaScans
