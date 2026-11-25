from ._madara_site import MadaraSiteScraper


class Zinmanga(MadaraSiteScraper):

    SITE_TAG = "zinmanga"
    DOMAIN = "https://mangazin.org"


SCRAPER_CLASS = Zinmanga
