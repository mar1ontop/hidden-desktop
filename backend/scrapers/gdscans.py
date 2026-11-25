from ._madara_site import MadaraSiteScraper


class Gdscans(MadaraSiteScraper):
    SITE_TAG = "gdscans"
    DOMAIN = "https://gdscans.com"


SCRAPER_CLASS = Gdscans
