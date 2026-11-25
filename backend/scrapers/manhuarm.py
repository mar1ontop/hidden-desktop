from ._madara_site import MadaraSiteScraper
from ._http import make_soup


class Manhuarm(MadaraSiteScraper):

    SITE_TAG = "manhuarm"
    DOMAIN = "https://manhuarmtl.com"

    def get_chapter_details(self, manga_id, chapter_id):
        manga_key = str(manga_id or "").strip().strip("/")
        chapter_key = str(chapter_id or "").strip().strip("/")
        if not manga_key or not chapter_key:
            return super().get_chapter_details(manga_id, chapter_id)
        try:
            referer = f"{self.domain}/manga/{manga_key}/"
            resp = self._request(
                "GET",
                f"{self.domain}/manga/{manga_key}/{chapter_key}/",
                headers={"Referer": referer, "Origin": self.domain},
            )
            soup = make_soup(resp.text)
            pages = []
            seen = set()
            for img in soup.select("#readerarea img, .reading-content img, .wp-manga-chapter-img"):
                url = self._best_image_url(img)
                if not url or url in seen:
                    continue
                seen.add(url)
                pages.append(url)
            if pages:
                return {"id": chapter_key, "mangaId": manga_key, "pages": pages}
        except Exception:
            pass
        return super().get_chapter_details(manga_id, chapter_id)


SCRAPER_CLASS = Manhuarm
