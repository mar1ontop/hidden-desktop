from ._madara_site import MadaraSiteScraper


class Mangazure(MadaraSiteScraper):

    SITE_TAG = "mangazure"
    DOMAIN = "https://mangazure.com"


SCRAPER_CLASS = Mangazure
