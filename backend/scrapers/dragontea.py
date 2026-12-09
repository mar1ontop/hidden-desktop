import re

from .cache import cached
from ._errors import CloudflareBlockedError, reraise_cloudflare
from ._madara_site import MadaraSiteScraper
from ._http import make_soup

# DragonTea serves Madara content under /novel/ (series, chapters, listing).
# Chapters are prose, read from .reading-content paragraphs like other novel
# tools do; images are only a fallback for non-prose chapters.
_PROSE_MIN_CHARS = 200
_CHROME_LINE = re.compile(
    r"^(previous chapter|next chapter|prev chapter|table of contents|"
    r"read more|comments?|advertisement)$",
    re.IGNORECASE,
)
_WS_RE = re.compile(r"\s+")


class DragonTea(MadaraSiteScraper):

    SITE_TAG = "dragontea"
    DOMAIN = "https://dragontea.ink"
    MANGA_SLUG = "novel"
    EXTRA_COOKIE_FILES = ("cf_cookies_dragontea.ink.json", "cf_cookies_dragontea.json")
    HOME_LATEST_PATHS = (
        "/novel/?m_orderby=latest",
        "/novel/?m_orderby=new-manga",
        "/novel/",
    )
    HOME_TRENDING_PATHS = (
        "/novel/?m_orderby=trending",
        "/novel/?m_orderby=views",
    )
    HOME_LATEST_FALLBACK_PATHS = (
        "/novel/?m_orderby=latest",
        "/novel/?m_orderby=new-manga",
        "/novel/",
    )

    def _prose_from_chapter_html(self, html):
        try:
            soup = make_soup(html or "")
        except Exception:
            return ""
        host = soup.select_one(".reading-content") or soup.select_one("#readerarea")
        if host is None:
            return ""
        for bad in host.select("script, style, noscript, iframe, .code-block, .ads, .sharedaddy"):
            try:
                bad.decompose()
            except Exception:
                pass
        paras = []
        for node in host.select("p"):
            text = _WS_RE.sub(" ", node.get_text(" ", strip=True) or "").strip()
            if not text or len(text) < 2 or _CHROME_LINE.match(text):
                continue
            paras.append(text)
        if not paras:
            fallback = _WS_RE.sub(" ", host.get_text(" ", strip=True) or "").strip()
            if len(fallback) >= _PROSE_MIN_CHARS:
                paras.append(fallback)
        return "\n\n".join(paras).strip()

    def get_chapter_details(self, manga_id, chapter_id):
        page_url = self._chapter_page_url(manga_id, chapter_id)
        captured = self._captured_page_html(page_url) if page_url else ""
        html = ""
        if captured:
            html = captured
        else:
            try:
                resp = self._request("GET", page_url or f"{self.domain}/novel/{manga_id}/{chapter_id}/")
                html = self._body(resp)
            except Exception as exc:
                reraise_cloudflare(exc)
                if self._is_protection_error(exc):
                    raise
        text = self._prose_from_chapter_html(html)
        if len(text) >= _PROSE_MIN_CHARS:
            return {"id": chapter_id, "mangaId": manga_id, "pages": [], "text": text}
        pages = self._pages_from_chapter_html(html) if html else []
        if pages:
            return {"id": chapter_id, "mangaId": manga_id, "pages": pages}
        if text:
            return {"id": chapter_id, "mangaId": manga_id, "pages": [], "text": text}
        return {"id": chapter_id, "mangaId": manga_id, "pages": []}

    @cached("dragontea_home_v2", ttl_seconds=7200)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}
        seen = set()
        for path in ("/", "/novel/?m_orderby=latest", "/novel/", "/page/1/?post_type=wp-manga"):
            try:
                resp = self._request("GET", self._full_url(path), timeout=min(self.timeout, 10))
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


SCRAPER_CLASS = DragonTea
