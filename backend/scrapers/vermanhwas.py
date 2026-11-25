from ._madara_site import MadaraSiteScraper


class Vermanhwas(MadaraSiteScraper):
    SITE_TAG = "vermanhwas"
    DOMAIN = "https://vermanhwa.com"


SCRAPER_CLASS = Vermanhwas
