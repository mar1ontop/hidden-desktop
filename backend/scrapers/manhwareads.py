from ._madara import MadaraScraper


class Manhwareads(MadaraScraper):
    SITE_TAG = "manhwareads"

    def __init__(self):
        super().__init__(base_url="https://manhwareads.com", chapter_endpoint=2, site_tag="manhwareads")


SCRAPER_CLASS = Manhwareads
