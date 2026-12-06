from ._madara_site import MadaraSiteScraper


class Kissmanga(MadaraSiteScraper):

    SITE_TAG = "kissmanga"
    DOMAIN = "https://kissmanga.in"
    MANGA_SLUG = "kissmanga"
    HOME_LATEST_PATHS = (
        "/kissmanga/?m_orderby=latest",
        "/mangalist/",
        "/kissmanga/",
    )
    HOME_TRENDING_PATHS = (
        "/kissmanga/?m_orderby=trending",
        "/kissmanga/?m_orderby=views",
    )
    HOME_LATEST_FALLBACK_PATHS = (
        "/kissmanga/?m_orderby=latest",
        "/mangalist/",
        "/kissmanga/",
    )


SCRAPER_CLASS = Kissmanga
