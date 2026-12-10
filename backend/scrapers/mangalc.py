from urllib.parse import unquote, urlparse

from ._http import make_soup
from ._madara_site import MadaraSiteScraper


class Mangalc(MadaraSiteScraper):
    SITE_TAG = "mangalc"
    DOMAIN = "https://manga-lc.net"

    def __init__(self):
        super().__init__()
        self._chapter_url_cache = {}

    def _chapter_href_map(self, manga_id):
        """Map chapter_id -> absolute chapter URL from the series page.

        manga-lc.net nests some chapters under season segments
        (/manga/<slug>/<season>/<chapter>/), which the default
        {series}/{chapter} join cannot reproduce (it 404s and the
        404 page's images get returned as junk pages).
        """
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {}
        if slug in self._chapter_url_cache:
            return self._chapter_url_cache[slug]
        mapping = {}
        try:
            resp = self._request("GET", self._series_page_url(slug))
            soup = make_soup(self._body(resp))
            for anchor in soup.select(
                ".wp-manga-chapter a[href], ul.main.version-chap a[href]"
            ):
                href = (anchor.get("href") or "").strip()
                if not href:
                    continue
                full = href if href.startswith("http") else self._full_url(href)
                last = (urlparse(full).path or "").strip("/").split("/")[-1]
                if last and last not in mapping:
                    mapping[last] = full
                    try:
                        decoded = unquote(last)
                    except Exception:
                        decoded = ""
                    if decoded and decoded != last and decoded not in mapping:
                        mapping[decoded] = full
        except Exception:
            pass
        self._chapter_url_cache[slug] = mapping
        return mapping

    def _chapter_page_url(self, manga_id, chapter_id):
        chapter = str(chapter_id or "").strip().strip("/")
        if chapter:
            mapping = self._chapter_href_map(manga_id)
            if chapter in mapping:
                return mapping[chapter]
            try:
                decoded = unquote(chapter)
            except Exception:
                decoded = ""
            if decoded and decoded in mapping:
                return mapping[decoded]
        return super()._chapter_page_url(manga_id, chapter_id)


SCRAPER_CLASS = Mangalc