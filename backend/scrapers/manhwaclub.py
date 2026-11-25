from ._madara_site import MadaraSiteScraper


class Manhwaclub(MadaraSiteScraper):

    SITE_TAG = "manhwaclub"
    DOMAIN = "https://manhwaclub.net"


SCRAPER_CLASS = Manhwaclub
