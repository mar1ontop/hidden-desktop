from .cache import cached
from ._errors import CloudflareBlockedError
from ._madara_site import MadaraSiteScraper
from ._http import make_soup


class ManhuaUs(MadaraSiteScraper):
    SITE_TAG = "manhuaus"
    DOMAIN = "https://manhuaus.com"
    EXTRA_COOKIE_FILES = ("cf_cookies_manhua_us.json", "cf_cookies_manhuaus.com.json")
    HOME_LATEST_PATHS = (
        "/manga/?m_orderby=latest",
        "/manga/?m_orderby=new-manga",
        "/manga-tag/myreadingmanga/?m_orderby=latest",
    )
    HOME_TRENDING_PATHS = (
        "/manga-tag/myreadingmanga/?m_orderby=trending",
        "/manga/?m_orderby=trending",
    )
    HOME_LATEST_FALLBACK_PATHS = (
        "/manga-tag/myreadingmanga/?m_orderby=latest",
        "/manga-tag/myreadingmanga/?m_orderby=new-manga",
        "/manga/?m_orderby=latest",
    )

    @cached("manhuaus_home_v1", ttl_seconds=14400)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}
        seen = set()
        paths = list(self.HOME_LATEST_FALLBACK_PATHS) + ["/", "/manga/"]
        for path in paths:
            try:
                resp = self._request("GET", self._full_url(path), timeout=min(self.timeout, 10))
                soup = make_soup(resp.text)
                for row in self._extract_manga_cards(soup):
                    mid = str(row.get("id", "")).strip()
                    if not mid or mid in seen:
                        continue
                    seen.add(mid)
                    sections["updated"].append(row)
                if len(sections["updated"]) >= 24:
                    break
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
        if sections["updated"]:
            sections["popular"] = sections["updated"][: min(15, len(sections["updated"]))]
        return sections


SCRAPER_CLASS = ManhuaUs