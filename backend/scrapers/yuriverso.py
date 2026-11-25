from ._madara_site import MadaraSiteScraper


class Yuriverso(MadaraSiteScraper):
    SITE_TAG = "yuriverso"
    DOMAIN = "https://yurionair.top"


SCRAPER_CLASS = Yuriverso