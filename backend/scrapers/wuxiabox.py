"""English light-novel source. Chapter payload is text."""

from ._ln_html import HtmlLightNovelScraper


class Wuxiabox(HtmlLightNovelScraper):
    SITE_TAG = "wuxiabox"
    BASE_URL = "https://www.wuxiabox.com"
    ADULT = False


SCRAPER_CLASS = Wuxiabox
