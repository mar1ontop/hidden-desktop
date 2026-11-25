"""English light-novel source. Chapter payload is text."""

from ._ln_html import HtmlLightNovelScraper


class Novelfull(HtmlLightNovelScraper):
    SITE_TAG = "novelfull"
    BASE_URL = "https://novelfull.com"
    ADULT = False


SCRAPER_CLASS = Novelfull
