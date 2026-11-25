from ._madara_site import MadaraSiteScraper


class Mangalivreto(MadaraSiteScraper):

    SITE_TAG = "mangalivreto"
    DOMAIN = "https://mangalivre.to"


SCRAPER_CLASS = Mangalivreto
