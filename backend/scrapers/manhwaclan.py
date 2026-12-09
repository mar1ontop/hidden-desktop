from .cache import cached
from ._errors import CloudflareBlockedError
from ._madara_site import MadaraSiteScraper
from ._http import make_soup


class Manhwaclan(MadaraSiteScraper):

    SITE_TAG = "manhwaclan"
    DOMAIN = "https://manhwaclan.com"
    EXTRA_COOKIE_FILES = ("cf_cookies_manhwaclan.json", "cf_cookies_manhwaclan.com.json")

    @cached("manhwaclan_home_v1", ttl_seconds=14400)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}
        seen = set()
        request_timeout = min(self.timeout, 10)
        for path in ("/", "/manga/?m_orderby=latest", "/manga/", "/page/1/?post_type=wp-manga"):
            try:
                resp = self._request("GET", self._full_url(path), timeout=request_timeout)
                soup = make_soup(resp.text)
                for row in self._extract_manga_cards(soup):
                    mid = str(row.get("id", "")).strip()
                    if not mid or mid in seen:
                        continue
                    seen.add(mid)
                    sections["updated"].append(row)
                if len(sections["updated"]) >= 20:
                    break
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
        if sections["updated"]:
            sections["popular"] = sections["updated"][: min(15, len(sections["updated"]))]
        return sections


SCRAPER_CLASS = Manhwaclan
