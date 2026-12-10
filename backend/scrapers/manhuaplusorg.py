import re
from urllib.parse import quote_plus, urlparse

from .cache import cached
from ._base import BaseHttpScraper
from ._http import is_non_content_image, make_soup, response_text


_IMG_EXT_RE = re.compile(r"\.(?:jpg|jpeg|png|webp)(?:\?|$)", flags=re.IGNORECASE)
_CHAPTER_ID_RE = re.compile(r"CHAPTER_ID\s*=\s*['\"]?(\d+)")
_MANGA_ID_RE = re.compile(r"MANGA_ID\s*=\s*['\"]?(\d+)")
_COMMENT_ID_RE = re.compile(r"(\d{1,40})")
_WS_RE = re.compile(r"\s+")
_TITLE_NOISE = frozenset({"manga", "manhua", "home"})
_CHAPTER_CTA_TEXTS = frozenset({"read now", "start reading", "read newest", "continue reading"})
_READER_SKIP_TOKENS = frozenset({
    "/uploads/covers/",
    "/themes/",
    "logo",
    "emoji",
    "loading",
    "favicon",
    "quantserve",
})


class ManhuaplusOrg(BaseHttpScraper):
    SITE_TAG = "manhuaplusorg"
    BASE_URL = "https://www.manhuaplus.org"
    _SERIES_RE = re.compile(r"^/manga/([a-z0-9-]+)/?$")
    _CHAPTER_RE = re.compile(r"^/manga/([a-z0-9-]+)/(chapter-[^/]+)/?$")

    def _cards(self, soup):
        cards = []
        seen = set()
        for anchor in soup.select("a[href*='/manga/']"):
            match = self._SERIES_RE.match(urlparse(anchor.get("href") or "").path or "")
            if not match:
                continue
            slug = match.group(1)
            if slug in seen:
                continue
            img = anchor.select_one("img")
            title = ""
            if img is not None:
                title = (img.get("alt") or "").strip()
            if not title:
                title = anchor.get_text(" ", strip=True)
            title = _WS_RE.sub(" ", title or "").strip()
            if not title or title.lower() in _TITLE_NOISE:
                title = slug.replace("-", " ").title()
            seen.add(slug)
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

    @cached("manhuaplusorg_home_v1", ttl_seconds=7200)
    def get_home_page_sections(self):
        try:
            cards = self._cards(self._get_soup("/home"))
        except Exception:
            cards = []
        return {
            "updated": cards,
            "popular": cards[:15],
            "featured": cards[:12],
        }

    def search_manga(self, query):
        q = (query or "").strip()
        if len(q) < 2:
            return []
        try:
            return self._cards(self._get_soup(f"/search?q={quote_plus(q)}"))[:30]
        except Exception:
            return []

    @staticmethod
    def _page_matches_slug(soup, slug):
        """Reject soft-404 pages: unknown slugs serve a generic page whose
        og:url/canonical points at /home instead of /manga/{slug}."""
        expected = f"/manga/{(slug or '').lower()}"
        urls = []
        og = soup.select_one('meta[property="og:url"]')
        if og is not None:
            urls.append(og.get("content") or "")
        canon = soup.select_one('link[rel="canonical"]')
        if canon is not None:
            urls.append(canon.get("href") or "")
        if not any(urls):
            return True
        return any(expected in (u or "").lower() for u in urls)

    @cached("manhuaplusorg_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        details = {"id": slug, "title": slug.replace("-", " ").title(), "image": "", "description": ""}
        try:
            soup = self._get_soup(f"/manga/{slug}")
            if not self._page_matches_slug(soup, slug):
                return details
            heading = soup.select_one("h1")
            if heading is not None:
                details["title"] = heading.get_text(" ", strip=True) or details["title"]
            og = soup.select_one('meta[property="og:image"]')
            image = self._absolutize(og.get("content") or "") if og is not None else ""
            if not image or is_non_content_image(image) or "quantserve" in image.lower():
                image = ""
                for img in soup.select("img"):
                    candidate = self._absolutize(img.get("data-src") or img.get("src") or "")
                    lowered = candidate.lower()
                    if "/uploads/covers/" not in lowered or is_non_content_image(candidate):
                        continue
                    if slug and slug not in lowered:
                        continue
                    image = candidate
                    break
            if image:
                details["image"] = image
            if not details["description"]:
                meta = soup.select_one('meta[property="og:description"], meta[name="description"]')
                description = self._clean_text(meta.get("content") if meta is not None else "")
                if len(description) >= 20:
                    details["description"] = description[:600]
        except Exception:
            pass
        return details

    @cached("manhuaplusorg_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        chapters = []
        seen = set()
        cta_only = set()
        try:
            soup = self._get_soup(f"/manga/{slug}")
            for anchor in soup.select("a[href*='/manga/']"):
                match = self._CHAPTER_RE.match(urlparse(anchor.get("href") or "").path or "")
                if not match or match.group(1) != slug:
                    continue
                chapter_id = match.group(2)
                if chapter_id in seen:
                    continue
                text = _WS_RE.sub(" ", anchor.get_text(" ", strip=True) or "").strip()
                if text.lower() in _CHAPTER_CTA_TEXTS:
                    # Hero buttons ("Read Now", "Read newest") shadow the real
                    # chapter names; skip them so the genuine list anchors win.
                    cta_only.add(chapter_id)
                    continue
                seen.add(chapter_id)
                chapters.append({
                    "id": chapter_id,
                    "name": text or chapter_id.replace("-", " "),
                })
            for chapter_id in sorted(cta_only):
                if chapter_id in seen:
                    continue
                seen.add(chapter_id)
                chapters.append({
                    "id": chapter_id,
                    "name": chapter_id.replace("-", " ").title(),
                })
        except Exception:
            return []
        return chapters

    def _append_reader_image(self, src, pages):
        full = self._absolutize((src or "").strip())
        lowered = full.lower()
        if not full.startswith(("http://", "https://")) or full in pages:
            return
        if any(token in lowered for token in _READER_SKIP_TOKENS):
            return
        if not _IMG_EXT_RE.search(lowered):
            return
        if len(pages) < 300:
            pages.append(full)

    def _pages_from_reader_html(self, html):
        pages = []
        soup = self._soup_from_text(html)
        for anchor in soup.select("a.readImg[href]"):
            self._append_reader_image(anchor.get("href"), pages)
        if pages:
            return pages
        for img in soup.select("img"):
            data_src = (img.get("data-src") or "").strip()
            src = (img.get("src") or "").strip()
            data_low = data_src.lower()
            if "loading" in data_low or data_low.endswith(".gif"):
                candidate = src
            else:
                candidate = data_src or src
            self._append_reader_image(candidate, pages)
        return pages

    @staticmethod
    def _soup_from_text(html):
        return make_soup(html or "")

    def get_chapter_details(self, manga_id, chapter_id):
        slug = (manga_id or "").strip().strip("/")
        chapter = (chapter_id or "").strip().strip("/")
        pages = []
        try:
            response = self._get(f"/manga/{slug}/{chapter}")
            response.raise_for_status()
            html = response_text(response)
            match = _CHAPTER_ID_RE.search(html or "")
            if match:
                listing = self._get(f"/ajax/image/list/chap/{match.group(1)}")
                payload = {}
                if getattr(listing, "ok", False) or getattr(listing, "status_code", 0) == 200:
                    try:
                        payload = listing.json()
                    except Exception:
                        payload = {}
                fragment = ""
                if isinstance(payload, dict) and payload.get("status") is True:
                    fragment = payload.get("html") or ""
                if isinstance(fragment, str) and fragment:
                    pages = self._pages_from_reader_html(fragment)
            if not pages:
                pages = self._pages_from_reader_html(html)
        except Exception:
            pages = []
        return {"id": chapter, "mangaId": slug, "pages": pages}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _with_disqus, comments_from_html, _raise_if_cloudflare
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
        html = response_text(response)
        match = _MANGA_ID_RE.search(html or "")
        if not match:
            parsed = comments_from_html(html, offset=offset, limit=limit)
            return _with_disqus(
                lambda method, url, **kwargs: self._get(url, **kwargs),
                response,
                parsed,
                offset,
                limit,
            )
        return _manhuaplus_widget_comments(self._get, match.group(1), offset=offset, limit=limit)


def parse_manhuaplus_widget(payload, offset: int = 0, limit: int = 30) -> dict:
    """Map one ``/ajax/comment/widget/{id}`` JSON body. The ``sql`` field is ignored."""
    from ._comments import pack_comment_threads

    if not isinstance(payload, dict) or payload.get("status") is not True or "html" not in payload:
        return {"supported": False, "comments": [], "has_more": False}
    parents = _manhuaplus_parents(payload.get("html") or "")
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    if _widget_has_more(payload):
        result["has_more"] = True
    return result


def _manhuaplus_widget_comments(get, manga_num: str, offset: int = 0, limit: int = 30) -> dict:
    from ._comments import pack_comment_threads, _raise_if_cloudflare
    from ._errors import CloudflareBlockedError

    offset = max(0, int(offset or 0))
    limit = min(30, max(1, int(limit or 30)))
    wanted = offset + limit
    collected = []
    seen = set()
    saw_feed = False
    api_more = False
    for page_no in range(1, 9):
        try:
            response = get(
                f"/ajax/comment/widget/{manga_num}",
                params={"sort": "newest", "page": page_no},
                headers={"Accept": "application/json", "X-Requested-With": "XMLHttpRequest"},
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            if not saw_feed:
                return {"supported": False, "comments": [], "has_more": False}
            break
        _raise_if_cloudflare(response)
        try:
            payload = response.json()
        except Exception:
            if not saw_feed:
                return {"supported": False, "comments": [], "has_more": False}
            break
        if not isinstance(payload, dict) or payload.get("status") is not True or "html" not in payload:
            if not saw_feed:
                return {"supported": False, "comments": [], "has_more": False}
            break
        saw_feed = True
        fresh = [item for item in _manhuaplus_parents(payload.get("html") or "") if item["key"] not in seen]
        api_more = _widget_has_more(payload)
        if not fresh:
            break
        seen.update(item["key"] for item in fresh)
        collected.extend(fresh)
        if not api_more or len(collected) >= wanted:
            break
    result = pack_comment_threads(collected, offset=offset, limit=limit, supported=True)
    if api_more:
        result["has_more"] = True
    return result


def _widget_has_more(payload: dict) -> bool:
    try:
        current = int(payload.get("current_page") or 1)
        total = int(payload.get("total_page") or 1)
    except (TypeError, ValueError):
        return False
    return current < total


def _manhuaplus_parents(html: str) -> list:
    soup = make_soup(html or "")
    parents = []
    for node in soup.select("li.comment.comment-parent"):
        if node.find_parent("li", class_="comment") is not None:
            continue
        parsed = _manhuaplus_row(node)
        if not parsed:
            continue
        replies = []
        for box in node.select(".comment-replies"):
            if box.find_parent("li", class_="comment") is not node:
                continue
            for child in box.select("li.comment"):
                if child.find_parent("li", class_="comment") is not node:
                    continue
                reply = _manhuaplus_row(child)
                if reply:
                    replies.append(reply)
            break
        parsed["replies"] = replies
        parents.append(parsed)
    return parents


def _manhuaplus_row(node) -> dict | None:
    from ._comments import _KEY_OK_RE, _clean, _plain

    match = _COMMENT_ID_RE.search(str(node.get("id") or ""))
    key = match.group(1) if match else ""
    if not key or not _KEY_OK_RE.fullmatch(key):
        return None
    body = None
    for candidate in node.select(".comment-content"):
        if candidate.find_parent("li", class_="comment") is node:
            body = candidate
            break
    text = _plain(body.decode_contents() if body is not None else "")
    if not text:
        return None
    author_node = None
    for candidate in node.select("span.user"):
        if candidate.find_parent("li", class_="comment") is node:
            author_node = candidate
            break
    author = _clean(author_node.get_text(" ", strip=True) if author_node is not None else "")
    if not author:
        image = None
        for candidate in node.select("img[alt]"):
            if candidate.find_parent("li", class_="comment") is node:
                image = candidate
                break
        author = _clean(image.get("alt") if image is not None else "")
    return {
        "key": key,
        "author": (author or "Reader")[:80],
        "text": text,
        "likes": 0,
        "replies": [],
    }


SCRAPER_CLASS = ManhuaplusOrg
