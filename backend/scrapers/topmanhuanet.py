from ._madara import MadaraScraper


class Topmanhuanet(MadaraScraper):
    SITE_TAG = "topmanhuanet"

    def __init__(self):
        super().__init__(base_url="https://topmanhua.net", chapter_endpoint=2, site_tag="topmanhuanet")


SCRAPER_CLASS = Topmanhuanet
