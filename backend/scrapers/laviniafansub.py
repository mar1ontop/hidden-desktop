from ._madara_site import MadaraSiteScraper


class Laviniafansub(MadaraSiteScraper):
    SITE_TAG = "laviniafansub"
    DOMAIN = "https://laviniafansub.shop"


SCRAPER_CLASS = Laviniafansub
