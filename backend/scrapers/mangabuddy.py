from .boxmanhwa import BoxManhwa


class MangaBuddy(BoxManhwa):

    SITE_TAG = "mangabuddy"
    DOMAIN = "https://mangak.io"
    EXTRA_COOKIE_FILES = (
        "cf_cookies_mangak.json",
        "cf_cookies_mangabuddy.json",
        "cf_cookies_mangabuddy.com.json",
    )


SCRAPER_CLASS = MangaBuddy
