"""English light-novel source. Chapter payload is text."""

from ._ln_html import HtmlLightNovelScraper


class Storiesonlinenet(HtmlLightNovelScraper):
    SITE_TAG = "storiesonlinenet"
    BASE_URL = "https://storiesonline.net"
    ADULT = True


SCRAPER_CLASS = Storiesonlinenet
