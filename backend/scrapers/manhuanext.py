from ._madara import MadaraScraper


class Manhuanext(MadaraScraper):
    SITE_TAG = "manhuanext"

    def __init__(self):
        super().__init__(base_url="https://manhuanext.com", chapter_endpoint=2, site_tag="manhuanext")


SCRAPER_CLASS = Manhuanext
