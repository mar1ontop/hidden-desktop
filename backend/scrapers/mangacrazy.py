from ._madara_site import MadaraSiteScraper


class Mangacrazy(MadaraSiteScraper):

    SITE_TAG = "mangacrazy"
    DOMAIN = "https://mangacrazy.net"


SCRAPER_CLASS = Mangacrazy
