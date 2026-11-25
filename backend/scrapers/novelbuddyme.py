"""English light-novel source. Chapter payload is text."""

from ._ln_html import HtmlLightNovelScraper


class Novelbuddyme(HtmlLightNovelScraper):
    SITE_TAG = "novelbuddyme"
    BASE_URL = "https://novelbuddy.me"
    ADULT = False


SCRAPER_CLASS = Novelbuddyme
