from ._madara_site import MadaraSiteScraper


class Yaoiflix(MadaraSiteScraper):
    SITE_TAG = "yaoiflix"
    DOMAIN = "https://yaoiflix.fit"


SCRAPER_CLASS = Yaoiflix