from ._madara_site import MadaraSiteScraper


class Mangalc(MadaraSiteScraper):
    SITE_TAG = "mangalc"
    DOMAIN = "https://manga-lc.net"


SCRAPER_CLASS = Mangalc