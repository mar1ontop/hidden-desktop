from ._madara_site import MadaraSiteScraper


class Zazamanga(MadaraSiteScraper):
    SITE_TAG = "zazamanga"
    DOMAIN = "https://www.zazamanga.com"


SCRAPER_CLASS = Zazamanga
