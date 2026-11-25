from ._madara_site import MadaraSiteScraper


class Mangawow(MadaraSiteScraper):
    SITE_TAG = "mangawow"
    DOMAIN = "https://mangawow.org"


SCRAPER_CLASS = Mangawow
