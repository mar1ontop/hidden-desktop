import re
from urllib.parse import urlparse

from .cache import cached
from ._base import BaseHttpScraper
from ._errors import CloudflareBlockedError
from ._http import make_soup, response_text


_WS_RE = re.compile(r"\s+")
_CHAPTER_TITLE_RE = re.compile(r"chapter\s+\d+", flags=re.IGNORECASE)
_NORM_RE = re.compile(r"[^a-z0-9]+")
_IMG_EXT_RE = re.compile(r"\.(?:jpg|jpeg|png|webp)(?:\?|$)", flags=re.IGNORECASE)


class MangaKakaLove(BaseHttpScraper):
    SITE_TAG = "mangakakalove"
    BASE_URL = "https://www.mangakakalove.com"
    _SERIES_RE = re.compile(r"^/manga/([a-z0-9-]+)/?$")
    _SKIP = {"official", "search", "genre", "manga-list", "others"}

    def _cards(self, soup):
        cards = []
        seen = set()
        for anchor in soup.select("a[href]"):
            match = self._SERIES_RE.match(urlparse(anchor.get("href") or "").path or "")
            if not match:
                continue
            slug = match.group(1)
            if slug in seen or slug in self._SKIP:
                continue
            title = (anchor.get("title") or "").strip()
            if not title:
                title = _WS_RE.sub(" ", anchor.get_text(" ", strip=True) or "").strip()
            if not title or len(title) < 2 or title.lower() in self._SKIP:
                title = slug.replace("-", " ").title()
            if _CHAPTER_TITLE_RE.fullmatch(title):
                continue
            seen.add(slug)
            img = anchor.select_one("img")
            image = ""
            if img is not None:
                image = (img.get("data-src") or img.get("src") or "").strip()
            cards.append({
                "id": slug,
                "mangaId": slug,
                "title": title,
                "image": self._absolutize(image),
            })
            if len(cards) >= 40:
                break
        return cards

    def _load_cards(self, paths):
        cards = []
        seen = set()
        for path in paths:
            try:
                response = self._get(path)
                if self._looks_like_cloudflare(response):
                    raise CloudflareBlockedError("Cloudflare blocked request")
                response.raise_for_status()
                found = self._cards(make_soup(response_text(response)))
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
            for card in found:
                if card["id"] in seen:
                    continue
                seen.add(card["id"])
                cards.append(card)
            if len(cards) >= 24:
                break
        return cards

    @cached("mangakakalove_home_v1", ttl_seconds=7200)
    def get_home_page_sections(self):
        cards = self._load_cards(("/", "/manga-list/latest-manga"))
        return {
            "updated": cards,
            "popular": cards[:15],
            "featured": cards[:12],
        }

    def search_manga(self, query):
        q = (query or "").strip()
        if len(q) < 2:
            return []
        cards = self._load_cards((
            "/manga-list/hot-manga",
            "/manga-list/latest-manga",
            "/",
        ))
        tokens = [part for part in _NORM_RE.sub(" ", q.lower()).split() if part]
        matched = []
        for card in cards:
            haystack = f"{card['title']} {card['id']}".lower()
            if any(token in haystack for token in tokens):
                matched.append(card)
        return (matched or cards)[:30]

    def get_manga_details(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        details = {"id": slug, "title": slug.replace("-", " ").title(), "image": "", "description": ""}
        try:
            soup = self._get_soup(f"/manga/{slug}")
            heading = soup.select_one("h1")
            if heading is not None:
                details["title"] = heading.get_text(" ", strip=True) or details["title"]
            image = soup.select_one(".manga-info-pic img, img[src*='cover']")
            if image is not None:
                details["image"] = self._absolutize(image.get("src") or "")
            meta = soup.select_one('meta[name="description"]')
            if meta is not None and meta.get("content"):
                details["description"] = meta["content"].strip()[:600]
        except Exception:
            pass
        return details

    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        chapters = []
        seen = set()
        try:
            soup = self._get_soup(f"/manga/{slug}")
            for anchor in soup.select("a[href*='manga/']"):
                path = (urlparse(anchor.get("href") or "").path or "").strip("/")
                parts = [part for part in path.split("/") if part]
                if len(parts) < 3 or parts[0] != "manga" or parts[1] != slug:
                    continue
                chapter_id = parts[2]
                if not chapter_id.startswith("chapter-") or chapter_id in seen:
                    continue
                seen.add(chapter_id)
                chapters.append({
                    "id": chapter_id,
                    "name": anchor.get_text(" ", strip=True) or chapter_id.replace("-", " "),
                })
        except Exception:
            return []
        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        slug = (manga_id or "").strip().strip("/")
        chapter = (chapter_id or "").strip().strip("/")
        pages = []
        seen = set()
        try:
            soup = self._get_soup(f"/manga/{slug}/{chapter}")
            for img in soup.select("img"):
                src = (img.get("data-src") or img.get("src") or "").strip()
                low = src.lower()
                if not src or low.endswith(".gif") or "logo" in low or "avatar" in low:
                    continue
                if not _IMG_EXT_RE.search(low):
                    continue
                full = self._absolutize(src)
                if full and full not in seen:
                    seen.add(full)
                    pages.append(full)
        except Exception:
            pass
        return {"id": chapter, "mangaId": slug, "pages": pages}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import series_page_comments
        from ._errors import CloudflareBlockedError
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            soup = self._get_soup(f"/manga/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        return series_page_comments(self._comment_get, soup, self.BASE_URL, offset=offset, limit=limit)

    def _comment_get(self, _method, url, **kwargs):
        from urllib.parse import urlencode

        params = kwargs.pop("params", None) or {}
        if params:
            joiner = "&" if "?" in str(url) else "?"
            url = f"{url}{joiner}{urlencode(params)}"
        return self._get(url, **kwargs)


SCRAPER_CLASS = MangaKakaLove
