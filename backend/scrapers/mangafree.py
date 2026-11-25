from ._madara import MadaraScraper


class Mangafree(MadaraScraper):
    SITE_TAG = "mangafree"

    def __init__(self):
        super().__init__(base_url="https://mangafree.info", chapter_endpoint=2, site_tag="mangafree")


SCRAPER_CLASS = Mangafree
