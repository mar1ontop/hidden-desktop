from ._madara_site import MadaraSiteScraper


class Apcomics(MadaraSiteScraper):

    SITE_TAG = "apcomics"
    DOMAIN = "https://apcomics.org"


SCRAPER_CLASS = Apcomics
