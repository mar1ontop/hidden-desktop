from urllib.parse import urlparse

from .cache import cached
from ._errors import reraise_cloudflare
from ._madara_site import MadaraSiteScraper


class Kingofshojo(MadaraSiteScraper):
    SITE_TAG = "kingofshojo"
    DOMAIN = "https://kingofshojo.com"

    def _flat_chapter_rows(self, manga_id):
        slug = str(manga_id or "").strip().strip("/").lower()
        if not slug:
            return []
        resp = self._request("GET", f"{self.domain}/manga/{slug}/")
        soup = self._soup(self._body(resp))
        rows = []
        seen = set()
        prefix = f"/{slug}-chapter-"
        for anchor in soup.select("#chapterlist a[href], a[href]"):
            path = (urlparse(anchor.get("href") or "").path or "").lower()
            if not path.startswith(prefix):
                continue
            chapter_id = path.strip("/").split("/")[-1]
            if not chapter_id or chapter_id in seen:
                continue
            seen.add(chapter_id)
            name = anchor.get_text(" ", strip=True) or chapter_id
            rows.append({"id": chapter_id, "name": name})
        return rows

    @cached("kingofshojo_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        try:
            rows = self._flat_chapter_rows(manga_id)
        except Exception as exc:
            reraise_cloudflare(exc)
            rows = []
        if rows:
            return rows
        return super().get_chapters(manga_id)

    def get_chapter_details(self, manga_id, chapter_id):
        chapter = str(chapter_id or "").strip().strip("/")
        slug = str(manga_id or "").strip().strip("/").lower()
        if chapter.lower().startswith(f"{slug}-chapter-"):
            try:
                resp = self._request("GET", f"{self.domain}/{chapter}/")
                pages = self._pages_from_chapter_html(self._body(resp))
                if pages:
                    return {"id": chapter_id, "mangaId": manga_id, "pages": pages}
            except Exception as exc:
                reraise_cloudflare(exc)
        return super().get_chapter_details(manga_id, chapter_id)


SCRAPER_CLASS = Kingofshojo
