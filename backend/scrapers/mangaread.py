from ._madara_site import MadaraSiteScraper


class MangaRead(MadaraSiteScraper):
    SITE_TAG = "mangaread"
    DOMAIN = "https://www.mangaread.org"


SCRAPER_CLASS = MangaRead