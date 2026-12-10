import re
from urllib.parse import quote_plus, urlparse

from .cache import cached
from ._base import BaseHttpScraper
from ._errors import CloudflareBlockedError


class Elftoon(BaseHttpScraper):
    SITE_TAG = "elftoon"
    BASE_URL = "https://elftoon.net"
    _SERIES_RE = re.compile(r"^/series/comic/([a-z0-9-]+)/?$")
    _WS_RE = re.compile(r"\s+")
    _IMG_EXT_RE = re.compile(r"\.(?:jpg|jpeg|png|webp)(?:\?|$)")
    _SLUG_FALLBACK_RE = re.compile(r"/series/comic/([a-z0-9-]{3,})")
    _SEARCH_NORM_RE = re.compile(r"[^a-z0-9]+")
    _GENERIC_TITLES = frozenset({"manhua", "manhwa", "manga", "comic", "comics", "hot", "new", "series"})

    def _title_from_slug(self, slug):
        return self._WS_RE.sub(" ", slug.replace("-", " ")).strip().title()

    def _cards(self, soup):
        cards = []
        seen = set()
        for anchor in soup.select("a[href]"):
            path = urlparse(anchor.get("href") or "").path or ""
            match = self._SERIES_RE.match(path)
            if not match:
                continue
            slug = match.group(1)
            if slug in seen:
                continue
            title = self._WS_RE.sub(" ", anchor.get_text(" ", strip=True) or "").strip()
            if not title or len(title) < 4 or title.lower() in self._GENERIC_TITLES:
                title = self._title_from_slug(slug)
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

    @cached("elftoon_home_v1", ttl_seconds=7200)
    def get_home_page_sections(self):
        try:
            cards = self._cards(self._get_soup("/"))
        except Exception:
            cards = []
        return {
            "updated": cards,
            "popular": cards[:15],
            "featured": cards[:12],
        }

    def _cards_from_html(self, html):
        cards = []
        seen = set()
        try:
            from ._http import make_soup
            cards = self._cards(make_soup(html or ""))
            seen = {card["id"] for card in cards}
        except Exception:
            cards = []
            seen = set()
        for slug in self._SLUG_FALLBACK_RE.findall(html or ""):
            if slug in seen:
                continue
            seen.add(slug)
            cards.append({
                "id": slug,
                "mangaId": slug,
                "title": self._title_from_slug(slug),
                "image": "",
            })
            if len(cards) >= 40:
                break
        return cards

    def search_manga(self, query):
        q = (query or "").strip()
        if len(q) < 2:
            return []
        html = ""
        for path in (f"/series?search={quote_plus(q)}", f"/search?q={quote_plus(q)}"):
            try:
                resp = self._get(path)
                if self._looks_like_cloudflare(resp):
                    raise CloudflareBlockedError("Cloudflare blocked request")
                if resp.status_code != 200:
                    continue
                html = resp.text or ""
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
            cards = self._cards_from_html(html)
            if cards:
                break
        else:
            cards = []
        tokens = [part for part in self._SEARCH_NORM_RE.sub(" ", q.lower()).split() if part]
        haystacks = [f"{card['title']} {card['id']}".lower() for card in cards]
        matched = [
            card for card, hay in zip(cards, haystacks)
            if any(token in hay for token in tokens)
        ]
        return (matched or cards)[:30]

    def get_manga_details(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        details = {"id": slug, "title": self._title_from_slug(slug), "image": "", "description": ""}
        try:
            soup = self._get_soup(f"/series/comic/{slug}")
            for heading in soup.select("h1"):
                text = heading.get_text(" ", strip=True) or ""
                if not text:
                    continue
                classes = " ".join(heading.get("class") or []).lower()
                if "noscript" in classes or text.lower() == "javascript required":
                    continue
                details["title"] = text
                break
            else:
                og_title = soup.select_one('meta[property="og:title"]')
                if og_title is not None and (og_title.get("content") or "").strip():
                    details["title"] = og_title["content"].strip()
            meta = soup.select_one('meta[property="og:image"]')
            if meta is not None and meta.get("content"):
                details["image"] = self._absolutize(meta["content"])
            desc = soup.select_one('meta[name="description"]')
            if desc is not None and desc.get("content"):
                details["description"] = desc["content"].strip()[:600]
        except Exception:
            pass
        return details

    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        chapters = []
        seen = set()
        try:
            soup = self._get_soup(f"/series/comic/{slug}")
            prefix = f"/series/comic/{slug}/chapter/"
            for anchor in soup.select("a[href]"):
                path = urlparse(anchor.get("href") or "").path or ""
                if not path.startswith(prefix):
                    continue
                chapter_id = path[len(prefix):].strip("/")
                if not chapter_id or chapter_id in seen:
                    continue
                seen.add(chapter_id)
                chapters.append({
                    "id": chapter_id,
                    "name": anchor.get_text(" ", strip=True) or f"Chapter {chapter_id}",
                })
        except Exception:
            return []
        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        slug = (manga_id or "").strip().strip("/")
        chapter = (chapter_id or "").strip().strip("/")
        pages = []
        try:
            soup = self._get_soup(f"/series/comic/{slug}/chapter/{chapter}")
            for img in soup.select("img"):
                src = (img.get("data-src") or img.get("src") or "").strip()
                low = src.lower()
                if not src or "logo" in low or low.endswith(".svg") or "favicon" in low:
                    continue
                if not self._IMG_EXT_RE.search(low):
                    continue
                full = self._absolutize(src)
                if full and full not in pages:
                    pages.append(full)
        except Exception:
            pass
        return {"id": chapter, "mangaId": slug, "pages": pages}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._get_soup(f"/series/comic/{slug}"), offset=offset, limit=limit)


SCRAPER_CLASS = Elftoon
