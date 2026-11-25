from ._madara_site import MadaraSiteScraper


class Barmanga(MadaraSiteScraper):

    SITE_TAG = "barmanga"
    DOMAIN = "https://archiviumbar.com"


SCRAPER_CLASS = Barmanga
