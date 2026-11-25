"""English light-novel source. Chapter payload is text."""

from ._ln_html import HtmlLightNovelScraper


class Wuxiaspot(HtmlLightNovelScraper):
    SITE_TAG = "wuxiaspot"
    BASE_URL = "https://www.wuxiaspot.com"
    ADULT = False


SCRAPER_CLASS = Wuxiaspot
