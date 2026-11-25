from ._madara_site import MadaraSiteScraper


class Rawdex(MadaraSiteScraper):

    SITE_TAG = "rawdex"
    DOMAIN = "https://rawdex.net"


SCRAPER_CLASS = Rawdex
