from ._madara import MadaraScraper


class Jinmangas(MadaraScraper):
    SITE_TAG = "jinmangas"

    def __init__(self):
        super().__init__(base_url="https://mangafree.info", chapter_endpoint=2, site_tag="jinmangas")


SCRAPER_CLASS = Jinmangas
