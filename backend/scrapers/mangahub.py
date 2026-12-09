import re
from urllib.parse import urlparse

from .cache import cached
from ._base import BaseHttpScraper
from ._http import is_non_content_image


class Mangahub(BaseHttpScraper):
    SITE_TAG = "mangahub"
    BASE_URL = "https://mangahub.io"
    _ID_RE = re.compile(r"/manga/([^/?#]+)")
    _MEDIA_CLASS_RE = re.compile("media")
    _IMG_EXT_RE = re.compile(r"\.(?:jpe?g|png|webp)(?:\?|$)", flags=re.IGNORECASE)

    def _cards(self, soup, limit=30):
        cards = []
        seen = set()
        for link in soup.select("a[href*='/manga/']"):
            href = (link.get("href") or "").strip()
            match = self._ID_RE.search(href)
            if not match:
                continue
            mid = match.group(1)
            if not mid or mid in seen:
                continue
            img = link.select_one("img")
            title = ""
            if img is not None:
                title = img.get("alt") or ""
            if not title:
                heading = link.find_parent("div", class_=self._MEDIA_CLASS_RE)
                if heading is not None:
                    title = heading.get_text(" ", strip=True)
            title = self._clean_text(title)
            if len(title) < 2 or title.lower() in {"manga", "search"}:
                continue
            seen.add(mid)
            image = ""
            if img is not None:
                image = self._absolutize(img.get("data-src") or img.get("src") or "")
            cards.append({"id": mid, "mangaId": mid, "title": title, "image": image})
            if len(cards) >= limit:
                break
        return cards

    def search_manga(self, query):
        query = (query or "").strip()
        if len(query) < 2:
            return []
        try:
            soup = self._get_soup("/search", params={"q": query})
            return self._cards(soup, limit=20)
        except Exception:
            return []

    @cached("mangahub_home_v1", ttl_seconds=7200)
    def get_home_page_sections(self):
        try:
            cards = self._cards(self._get_soup("/"), limit=30)
        except Exception:
            cards = []
        return {
            "updated": cards,
            "popular": cards[:15],
            "featured": cards[:12],
        }

    def get_manga_details(self, manga_id):
        manga_id = str(manga_id or "").strip().strip("/")
        details = {"id": manga_id, "title": manga_id, "image": "", "description": ""}
        if not manga_id:
            return details
        try:
            soup = self._get_soup(f"/manga/{manga_id}")
            heading = soup.select_one("h1")
            title = self._clean_text(heading.get_text(" ", strip=True) if heading is not None else "")
            if title:
                details["title"] = title
            og = soup.select_one('meta[property="og:image"]')
            image = self._absolutize(og.get("content") or "") if og is not None else ""
            if not image or is_non_content_image(image):
                for img in soup.select("img.manga-thumb, .media-left img, img"):
                    candidate = self._absolutize(img.get("data-src") or img.get("src") or "")
                    if candidate and not is_non_content_image(candidate):
                        image = candidate
                        break
            if image and not is_non_content_image(image):
                details["image"] = image
            desc = soup.select_one(".manga-summary, .content-text, p")
            if desc is not None:
                details["description"] = self._clean_text(desc.get_text(" ", strip=True))[:600]
        except Exception:
            pass
        return details

    def get_chapters(self, manga_id):
        manga_id = str(manga_id or "").strip().strip("/")
        if not manga_id:
            return []
        try:
            soup = self._get_soup(f"/manga/{manga_id}")
            chapters = []
            seen = set()
            for link in soup.select(f"a[href*='/chapter/{manga_id}/']"):
                href = (link.get("href") or "").rstrip("/")
                chapter_id = href.split("/")[-1]
                if not chapter_id or chapter_id in seen:
                    continue
                seen.add(chapter_id)
                chapters.append({
                    "id": chapter_id,
                    "name": self._clean_text(link.get_text(" ", strip=True)) or chapter_id,
                    "date": "",
                })
            return chapters
        except Exception:
            return []

    def _chapter_page_urls(self, soup):
        pages = []
        seen = set()
        for img in soup.select("img"):
            src = self._absolutize((img.get("src") or img.get("data-src") or "").strip())
            if not src.startswith(("http://", "https://")) or src in seen:
                continue
            lowered = src.lower()
            if not self._IMG_EXT_RE.search(lowered):
                continue
            if any(token in lowered for token in ("logo", "favicon", "avatar")):
                continue
            host = urlparse(src).netloc.lower()
            if "mghcdn.com" not in host:
                continue
            seen.add(src)
            pages.append(src)
            if len(pages) >= 300:
                break
        return pages

    def get_chapter_details(self, manga_id, chapter_id):
        series_id = str(manga_id or "").strip().strip("/")
        chapter_key = str(chapter_id or "").strip().strip("/")
        pages = []
        if series_id and chapter_key:
            try:
                soup = self._get_soup(f"/chapter/{series_id}/{chapter_key}")
                pages = self._chapter_page_urls(soup)
            except Exception:
                pages = []
        return {"id": chapter_key, "mangaId": series_id, "pages": pages}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare, _with_disqus, comments_from_html
        from ._errors import CloudflareBlockedError

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            response = self._get(f"/manga/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(response)
        try:
            from ._http import response_text
            html = response_text(response)
        except Exception:
            html = getattr(response, "text", "") or ""
        if not _remark_embed(html):
            parsed = comments_from_html(html, offset=offset, limit=limit)
            return _with_disqus(
                lambda method, url, **kwargs: self._get(url, **kwargs),
                response,
                parsed,
                offset,
                limit,
            )
        page_url = f"{self.BASE_URL.rstrip('/')}/manga/{slug}"
        try:
            listing = self._get(
                "https://comment.mangahub.io/api/v1/find",
                params={"site": _remark_site(html), "url": page_url, "sort": "-time", "format": "tree"},
                headers={"Accept": "application/json"},
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(listing)
        try:
            payload = listing.json()
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        return parse_remark42_find(payload, offset=offset, limit=limit)


def _remark_embed(html: str) -> bool:
    if not isinstance(html, str):
        return False
    return "comment.mangahub.io" in html or "remark_config" in html


def _remark_site(html: str) -> str:
    match = re.search(r"""site_id\s*:\s*["']([A-Za-z0-9_-]+)["']""", html or "")
    return match.group(1) if match else "mangahub"


def parse_remark42_find(payload, offset: int = 0, limit: int = 30) -> dict:
    """Map a Remark42 ``/api/v1/find?format=tree`` body."""
    from ._comments import pack_comment_threads

    if not isinstance(payload, dict) or not isinstance(payload.get("comments"), list):
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    for node in payload["comments"]:
        parsed = _remark_node(node)
        if parsed:
            parents.append(parsed)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    info = payload.get("info") if isinstance(payload.get("info"), dict) else {}
    try:
        left = int(info.get("count_left") or 0)
    except (TypeError, ValueError):
        left = 0
    if left > 0:
        result["has_more"] = True
    return result


def _remark_node(node) -> dict | None:
    from ._comments import _KEY_OK_RE, _clean, _plain

    if not isinstance(node, dict):
        return None
    comment = node.get("comment") if isinstance(node.get("comment"), dict) else node
    if not isinstance(comment, dict):
        return None
    key = str(comment.get("id") or "")
    if not _KEY_OK_RE.fullmatch(key):
        return None
    text = _plain(str(comment.get("text") or ""))
    if not text:
        return None
    user = comment.get("user") if isinstance(comment.get("user"), dict) else {}
    author = _clean(str(user.get("name") or ""))[:80] or "Reader"
    replies = []
    for child in node.get("replies") or []:
        parsed = _remark_node(child)
        if parsed:
            replies.append(parsed)
    return {
        "key": key,
        "author": author,
        "text": text,
        "likes": _remark_score(comment.get("score")),
        "replies": replies,
    }


def _remark_score(value) -> int:
    try:
        number = int(value)
    except (TypeError, ValueError):
        return 0
    if number < 0:
        return 0
    return min(1_000_000, number)


SCRAPER_CLASS = Mangahub
