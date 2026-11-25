from ._madara_site import MadaraSiteScraper


class Mangamaniacs(MadaraSiteScraper):

    SITE_TAG = "mangamaniacs"
    DOMAIN = "https://mangamaniacs.org"


SCRAPER_CLASS = Mangamaniacs
