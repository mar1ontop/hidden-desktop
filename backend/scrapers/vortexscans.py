import re
from urllib.parse import quote_plus, urlparse

from .cache import cached
from ._base import BaseHttpScraper
from ._errors import CloudflareBlockedError
from ._http import make_soup, response_text

_WS_RE = re.compile(r"\s+")
_SEARCH_NORM_RE = re.compile(r"[^a-z0-9]+")
_SERIES_SLUG_RE = re.compile(r"/series/([a-z0-9][a-z0-9'-]{2,90})", re.I)
_IMG_EXT_RE = re.compile(r"\.(?:jpg|jpeg|png|webp)(?:\?|$)")


def _json_object(response):
    from ._comments import _raise_if_cloudflare

    if response is None:
        return None
    _raise_if_cloudflare(response)
    try:
        payload = response.json()
    except Exception:
        return None
    return payload if isinstance(payload, dict) else None


class VortexScans(BaseHttpScraper):
    SITE_TAG = "vortexscans"
    BASE_URL = "https://vortexscans.org"
    _SERIES_RE = re.compile(r"^/series/([^/]+)/?$")

    def _title_from_slug(self, slug):
        text = slug.replace("-", " ").replace("_", " ").strip()
        return _WS_RE.sub(" ", text).title()

    def _cards(self, soup):
        cards = []
        seen = set()
        for anchor in soup.select("a[href]"):
            path = urlparse(anchor.get("href") or "").path or ""
            match = self._SERIES_RE.match(path)
            if not match:
                continue
            slug = match.group(1).strip()
            if not slug or slug in seen or slug.lower() in {"series"}:
                continue
            title = _WS_RE.sub(" ", anchor.get_text(" ", strip=True) or "").strip()
            if (
                not title
                or len(title) < 4
                or title.lower() in {"series", "read", "manhwa", "manhua", "manga", "comic", "pinned", "manhwa pinned"}
            ):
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

    @cached("vortexscans_home_v2", ttl_seconds=7200)
    def get_home_page_sections(self):
        try:
            resp = self._get("/")
            if self._looks_like_cloudflare(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            resp.raise_for_status()
            cards = self._cards(make_soup(response_text(resp)))
        except CloudflareBlockedError:
            raise
        except Exception:
            cards = []
        return {
            "updated": cards,
            "popular": cards[:15],
            "featured": cards[:12],
        }

    _SKIP_SLUGS = {
        "featured", "latest", "popular", "manhwa", "pinned", "new", "hot",
        "genre", "genres", "series", "comic", "comics", "manga",
    }

    def _cards_from_html(self, html):
        cards = []
        seen = set()
        try:
            from ._http import make_soup
            for card in self._cards(make_soup(html or "")):
                if card["id"].lower() in self._SKIP_SLUGS:
                    continue
                seen.add(card["id"])
                cards.append(card)
        except Exception:
            pass
        for slug in _SERIES_SLUG_RE.findall(html or ""):
            if slug.lower() in self._SKIP_SLUGS or slug in seen:
                continue
            if slug.lower().startswith("chapter"):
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
        try:
            resp = self._get(f"/series?search={quote_plus(q)}")
            cards = self._cards_from_html(resp.text or "")
        except Exception:
            return []
        tokens = [part for part in _SEARCH_NORM_RE.sub(" ", q.lower()).split() if part]
        ranked = []
        for card in cards:
            haystack = f"{card['title']} {card['id']}".lower()
            if any(token in haystack for token in tokens):
                ranked.append(card)
        return (ranked or cards)[:30]

    def get_manga_details(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        details = {"id": slug, "title": self._title_from_slug(slug), "image": "", "description": ""}
        try:
            soup = self._get_soup(f"/series/{slug}")
            heading = soup.select_one("h1")
            if heading is not None:
                details["title"] = heading.get_text(" ", strip=True) or details["title"]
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
            soup = self._get_soup(f"/series/{slug}")
            for anchor in soup.select("a[href]"):
                path = (urlparse(anchor.get("href") or "").path or "").strip("/")
                prefix = f"series/{slug}/"
                if not path.startswith(prefix):
                    continue
                chapter_id = path[len(prefix):].strip("/")
                if not chapter_id or chapter_id in seen or "chapter" not in chapter_id.lower():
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
        seen_pages = set()
        try:
            soup = self._get_soup(f"/series/{slug}/{chapter}")
            for img in soup.select("img"):
                src = (img.get("data-src") or img.get("src") or "").strip()
                low = src.lower()
                if not src or "logo" in low or low.endswith(".svg") or low.endswith(".gif"):
                    continue
                if "/upload/series/featured/" in low:
                    continue
                if not _IMG_EXT_RE.search(low):
                    continue
                full = self._absolutize(src)
                if full and full not in seen_pages:
                    seen_pages.add(full)
                    pages.append(full)
        except Exception:
            pass
        return {"id": chapter, "mangaId": slug, "pages": pages}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments, parse_post_ratings

        slug = str(manga_id or "").strip().strip("/")
        if not slug or "/" in slug or ".." in slug:
            return {"supported": False, "comments": [], "has_more": False}
        fallback = lambda: guarded_page_comments(
            lambda: self._get_soup(f"/series/{slug}"),
            offset=offset,
            limit=limit,
        )
        post = _json_object(self._get(
            "https://api.vortexscans.org/api/post",
            params={"postSlug": slug},
            headers={"Accept": "application/json", "Referer": f"{self.BASE_URL}/"},
        ))
        series = post.get("post") if isinstance(post, dict) else None
        if not isinstance(series, dict) or series.get("reviewsEnabled") is False:
            return fallback()
        post_id = str(series.get("id") or "")
        if not re.fullmatch(r"\d{1,12}", post_id):
            return fallback()
        listed = _json_object(self._get(
            "https://api.vortexscans.org/api/posts/ratings",
            params={"postID": post_id, "page": 1, "limit": 30, "sort": "most_helpful"},
            headers={"Accept": "application/json", "Referer": f"{self.BASE_URL}/"},
        ))
        if not isinstance(listed, dict) or "ratings" not in listed:
            raise RuntimeError("vortex ratings failed")
        return parse_post_ratings(listed, offset=offset, limit=limit)


SCRAPER_CLASS = VortexScans
