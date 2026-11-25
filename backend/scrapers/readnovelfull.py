"""English light-novel source. Chapter payload is text."""

from ._ln_html import HtmlLightNovelScraper


class Readnovelfull(HtmlLightNovelScraper):
    SITE_TAG = "readnovelfull"
    BASE_URL = "https://readnovelfull.com"
    ADULT = False


SCRAPER_CLASS = Readnovelfull
