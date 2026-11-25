"""English light-novel source. Chapter payload is text."""

from ._ln_html import HtmlLightNovelScraper


class Fanmtl(HtmlLightNovelScraper):
    SITE_TAG = "fanmtl"
    BASE_URL = "https://www.fanmtl.com"
    ADULT = False


SCRAPER_CLASS = Fanmtl
