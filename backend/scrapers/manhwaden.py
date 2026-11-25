from ._madara_site import MadaraSiteScraper


class Manhwaden(MadaraSiteScraper):

    SITE_TAG = "manhwaden"
    DOMAIN = "https://manhwaden.com"


SCRAPER_CLASS = Manhwaden
