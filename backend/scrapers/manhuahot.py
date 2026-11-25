from ._madara_site import MadaraSiteScraper


class Manhuahot(MadaraSiteScraper):
    SITE_TAG = "manhuahot"
    DOMAIN = "https://manhuahot.com"


SCRAPER_CLASS = Manhuahot
