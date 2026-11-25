"""English light-novel source. Chapter payload is text."""

from ._ln_html import HtmlLightNovelScraper


class Gravitytales(HtmlLightNovelScraper):
    SITE_TAG = "gravitytales"
    BASE_URL = "https://gravitytales.com"
    ADULT = False


SCRAPER_CLASS = Gravitytales
