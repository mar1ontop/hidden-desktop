"""English light-novel source. Chapter payload is text."""

from ._ln_html import HtmlLightNovelScraper


class Babelnovel(HtmlLightNovelScraper):
    SITE_TAG = "babelnovel"
    BASE_URL = "https://babelnovel.com"
    ADULT = False


SCRAPER_CLASS = Babelnovel
