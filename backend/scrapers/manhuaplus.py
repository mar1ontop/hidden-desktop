from ._madara_site import MadaraSiteScraper


class ManhuaPlus(MadaraSiteScraper):
    SITE_TAG = "manhuaplus"
    DOMAIN = "https://manhuaplus.com"


SCRAPER_CLASS = ManhuaPlus