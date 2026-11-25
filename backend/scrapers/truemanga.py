from .boxmanhwa import BoxManhwa


class TrueManga(BoxManhwa):

    SITE_TAG = "truemanga"
    DOMAIN = "https://mangak.io"
    EXTRA_COOKIE_FILES = ("cf_cookies_truemanga.json", "cf_cookies_mangak.json")


SCRAPER_CLASS = TrueManga
