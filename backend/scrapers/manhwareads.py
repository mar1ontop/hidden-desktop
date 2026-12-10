from .cache import cached
from ._errors import CloudflareBlockedError
from ._http import make_soup, response_text
from ._madara import MadaraScraper

_NAV_CHAPTER_NAMES = frozenset({"read first", "read last", "first", "last"})


class Manhwareads(MadaraScraper):
    SITE_TAG = "manhwareads"

    def __init__(self):
        super().__init__(base_url="https://manhwareads.com", chapter_endpoint=2, site_tag="manhwareads")

    @cached("manhwareads_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        chapters = self._ajax_chapters(manga_id)
        if chapters:
            return chapters
        rows = super().get_chapters(manga_id)
        return [
            row for row in rows
            if str(row.get("name", "")).strip().lower() not in _NAV_CHAPTER_NAMES
        ]

    def _ajax_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        if not slug:
            return []
        try:
            resp = self._request(
                "POST",
                f"{self.base_url}/{self.directory_path}/{slug}/ajax/chapters/",
                data={},
                headers={
                    "X-Requested-With": "XMLHttpRequest",
                    "Referer": f"{self.base_url}/{self.directory_path}/{slug}/",
                    "Origin": self.base_url,
                },
            )
            soup = make_soup(response_text(resp))
        except CloudflareBlockedError:
            raise
        except Exception:
            return []
        chapters = []
        seen = set()
        slug_lower = slug.lower()
        for anchor in soup.select(
            "li.wp-manga-chapter a, .wp-manga-chapter a, ul.main.version-chap a"
        ):
            href = (anchor.get("href") or "").strip()
            if not href or "chapter" not in href.lower() or slug_lower not in href.lower():
                continue
            chapter_id = href.rstrip("/").split("/")[-1]
            if not chapter_id or chapter_id in seen:
                continue
            seen.add(chapter_id)
            name = anchor.get_text(" ", strip=True)
            if not name or name.lower() in _NAV_CHAPTER_NAMES:
                name = chapter_id.replace("-", " ").title()
            chapters.append({"id": chapter_id, "name": name})
        return chapters


SCRAPER_CLASS = Manhwareads
