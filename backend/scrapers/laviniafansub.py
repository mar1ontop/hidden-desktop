from ._errors import reraise_cloudflare
from ._madara_site import MadaraSiteScraper


class Laviniafansub(MadaraSiteScraper):
    SITE_TAG = "laviniafansub"
    DOMAIN = "https://laviniafansub.my"

    def get_chapter_details(self, manga_id, chapter_id):
        # Chapter bodies are login-walled site-wide (wp-manga-chapter-permissions
        # renders `.content-blocked.login-required` with a placeholder image for
        # anonymous readers). Never return that placeholder as chapter pages.
        page_url = self._chapter_page_url(manga_id, chapter_id)
        if page_url:
            try:
                html = self._body(self._request("GET", page_url))
            except Exception as exc:
                reraise_cloudflare(exc)
                if self._is_protection_error(exc):
                    raise
                html = ""
            if html:
                if "content-blocked" in html or "login-required" in html:
                    return {"id": chapter_id, "mangaId": manga_id, "pages": []}
                return {
                    "id": chapter_id,
                    "mangaId": manga_id,
                    "pages": self._pages_from_chapter_html(html),
                }
        return super().get_chapter_details(manga_id, chapter_id)


SCRAPER_CLASS = Laviniafansub
