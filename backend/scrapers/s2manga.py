from ._madara_site import MadaraSiteScraper


class S2manga(MadaraSiteScraper):

    SITE_TAG = "s2manga"
    DOMAIN = "https://s2read.com"


SCRAPER_CLASS = S2manga
