from ._madara import MadaraScraper


class Manhwanex(MadaraScraper):
    SITE_TAG = "manhwanex"

    def __init__(self):
        super().__init__(base_url="https://manhwanex.com", chapter_endpoint=2, site_tag="manhwanex")


SCRAPER_CLASS = Manhwanex
