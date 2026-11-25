from .manhwatop import ManhwaTop


class ManhwaRaw(ManhwaTop):

    SITE_TAG = "manhwaraw"
    DOMAIN = ManhwaTop.DOMAIN
    EXTRA_COOKIE_FILES = ("cf_cookies_manhwatop.json",)


SCRAPER_CLASS = ManhwaRaw
