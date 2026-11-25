import re
from html import unescape
from urllib.parse import quote_plus, urlparse

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import make_soup, response_text

_SERIES_RE = re.compile(r"^/manga/([a-z0-9_]+)/?$", re.I)
_CHAPTER_ID_RE = re.compile(r"^c\d+(?:\.\d+)?$", re.I)
_MANGATOWN_GETFIRST_RE = re.compile(
    r"""getfirst\(\s*["']manga["']\s*,\s*["']?(\d{1,20})["']?""",
    re.I,
)
_MANGATOWN_SERIES_ID_RE = re.compile(r"""\bseries_id\s*=\s*["']?(\d{1,20})["']?""")
_MANGATOWN_STORE_RE = re.compile(r"/store/manga/(\d{1,20})/")
_MANGATOWN_LIKE_RE = re.compile(r"likes\(\s*this\s*,\s*(\d{1,20})\s*,\s*(-?\d+)")
_MANGATOWN_PARENT_RE = re.compile(
    r"""post_comment\(\s*['"]manga['"]\s*,\s*\d+\s*,\s*(\d{1,20})"""
)
_MANGATOWN_TOTAL_RE = re.compile(r"Read All\s+([\d,]+)\s+Comments", re.I)


def _mangatown_series_id(html: str) -> str:
    if not isinstance(html, str) or not html:
        return ""
    match = _MANGATOWN_GETFIRST_RE.search(html)
    if match:
        return match.group(1)
    for meta in re.finditer(r"<meta\b[^>]*>", html, re.I):
        tag = meta.group(0)
        if not re.search(r"""property\s*=\s*["']og:image["']""", tag, re.I):
            continue
        content = re.search(r"""content\s*=\s*["']([^"']+)["']""", tag, re.I)
        if not content:
            continue
        store = _MANGATOWN_STORE_RE.search(content.group(1))
        if store:
            return store.group(1)
    for tag in re.finditer(r"<(?:a|button)\b[^>]*>", html, re.I):
        raw = tag.group(0)
        data = re.search(r"""\bdata-id\s*=\s*["'](\d{1,20})["']""", raw, re.I)
        if not data:
            continue
        classes = re.search(r"""\bclass\s*=\s*["']([^"']*)["']""", raw, re.I)
        id_attr = re.search(r"""\bid\s*=\s*["']([^"']*)["']""", raw, re.I)
        blob = ((classes.group(1) if classes else "") + " " + (id_attr.group(1) if id_attr else "")).lower()
        if "add" in blob.split() or "addbook" in blob.replace("_", ""):
            return data.group(1)
    match = _MANGATOWN_SERIES_ID_RE.search(html)
    return match.group(1) if match else ""


def _mangatown_row(node) -> dict | None:
    from ._comments import _clamp_likes, _clean, _plain

    link = None
    for candidate in node.select("a.mr10"):
        if candidate.find_parent("li") not in (None, node):
            continue
        if candidate.find_parent(class_="comment_quote") is not None:
            continue
        link = candidate
        break
    match = _MANGATOWN_LIKE_RE.search(str(link.get("onclick") if link else ""))
    if not match:
        return None
    key = match.group(1)
    raw_likes = int(match.group(2))
    likes = 0 if raw_likes < 0 else _clamp_likes(raw_likes)
    author_node = None
    for candidate in node.select("span.name"):
        if candidate.find_parent("li") not in (None, node):
            continue
        if candidate.find_parent(class_="comment_quote") is not None:
            continue
        author_node = candidate
        break
    author = _clean(author_node.get_text(" ", strip=True) if author_node else "") or "Reader"
    body = node.select_one(".comment_text")
    if body is None:
        return None
    quote = body.select_one(".comment_quote")
    parent_key = ""
    if quote is not None:
        parent_match = _MANGATOWN_PARENT_RE.search(str(quote))
        if parent_match and parent_match.group(1) != key:
            parent_key = parent_match.group(1)
        quote.extract()
    text = _plain(body.decode_contents())
    if not text:
        return None
    return {
        "key": key,
        "author": author[:80],
        "text": text,
        "likes": likes,
        "replies": [],
        "parent_key": parent_key,
    }


def parse_mangatown_comments(html, offset=0, limit=30) -> dict:
    """Map the HTML from GET /ajax/comment_list/."""
    from ._comments import pack_comment_threads
    from ._http import make_soup

    if not isinstance(html, str) or ("discus_comment" not in html and "post_comment" not in html):
        return {"supported": False, "comments": [], "has_more": False}
    soup = make_soup(html)
    listing = soup.select_one("ul.discus_comment")
    if listing is None and soup.select_one("a.post_comment, #top_comment_text") is None:
        return {"supported": False, "comments": [], "has_more": False}
    rows = []
    for node in soup.select("ul.discus_comment > li"):
        parsed = _mangatown_row(node)
        if parsed:
            rows.append(parsed)
    parents = []
    by_key = {}
    loose = []
    for row in rows:
        parent_key = row.pop("parent_key", "")
        if parent_key:
            loose.append((parent_key, row))
            continue
        parents.append(row)
        by_key[row["key"]] = row
    for parent_key, row in loose:
        parent = by_key.get(parent_key)
        if parent is None:
            parents.append(row)
            by_key[row["key"]] = row
        else:
            parent["replies"].append(row)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    total_match = _MANGATOWN_TOTAL_RE.search(html)
    if total_match:
        total = int(total_match.group(1).replace(",", ""))
        returned = sum(1 for row in result["comments"] if not row.get("parent_key"))
        if total > returned:
            result["has_more"] = True
    return result


class MangaTown:
    SITE_TAG = "mangatown"
    BASE_URL = "https://www.mangatown.com"

    def __init__(self):
        self.domain = self.BASE_URL
        self.timeout = 12
        self.session, self.cf_session, _ua = build_sessions(self.SITE_TAG, f"{self.domain}/")
        self._sessions = [self.session]

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _soup(self, path):
        url = path if path.startswith("http") else f"{self.domain}{path}"
        response = self._request("GET", url)
        response.raise_for_status()
        return make_soup(response_text(response))

    @staticmethod
    def _clean(value):
        return re.sub(r"\s+", " ", unescape(str(value or ""))).strip()

    def _cards(self, soup, limit=24):
        cards = []
        seen = set()
        for anchor in soup.select("a[href*='/manga/']"):
            href = anchor.get("href") or ""
            if href.startswith("//"):
                href = "https:" + href
            path = urlparse(href).path
            match = _SERIES_RE.match(path)
            if not match:
                continue
            series_id = match.group(1)
            if series_id.lower() in {"manga", "directory"} or series_id in seen:
                continue
            title = self._clean(anchor.get("title") or anchor.get_text(" ", strip=True))
            if len(title) < 2:
                title = series_id.replace("_", " ").title()
            seen.add(series_id)
            img = anchor.select_one("img")
            image = self._clean(img.get("src") if img else "")
            cards.append({"id": series_id, "mangaId": series_id, "title": title, "image": image})
            if len(cards) >= limit:
                break
        return cards

    @cached("mangatown_search_v1", ttl_seconds=600)
    def search_manga(self, query):
        query = self._clean(query)
        if len(query) < 2:
            return []
        try:
            return self._cards(self._soup(f"/search?name={quote_plus(query)}"), limit=20)
        except Exception:
            return []

    @cached("mangatown_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        cards = []
        for path in ("/directory/", "/"):
            try:
                cards = self._cards(self._soup(path), limit=24)
            except CloudflareBlockedError:
                raise
            except Exception:
                cards = []
            if cards:
                break
        return {"updated": cards, "popular": cards[:15], "featured": cards[:12]}

    @cached("mangatown_details_v1", ttl_seconds=43200)
    def get_manga_details(self, manga_id):
        series_id = self._clean(manga_id).strip("/")
        try:
            soup = self._soup(f"/manga/{series_id}/")
            heading = soup.select_one("h1")
            title = self._clean(heading.get_text(" ", strip=True) if heading else "") or series_id
            desc_node = soup.select_one("#show, .summary, meta[name='description']")
            if desc_node is not None and desc_node.name == "meta":
                desc = self._clean(desc_node.get("content"))
            else:
                desc = self._clean(desc_node.get_text(" ", strip=True) if desc_node else "")
            img = soup.select_one(".detail_info img, img")
            image = self._clean(img.get("src") if img else "")
        except Exception:
            title, desc, image = series_id, "", ""
        return {"id": series_id, "title": title, "description": desc[:800], "image": image}

    @cached("mangatown_chapters_v1", ttl_seconds=3600)
    def get_chapters(self, manga_id):
        series_id = self._clean(manga_id).strip("/")
        try:
            soup = self._soup(f"/manga/{series_id}/")
        except Exception:
            return []
        rows = []
        seen = set()
        for anchor in soup.select("a[href*='/manga/']"):
            path = urlparse(anchor.get("href") or "").path.strip("/")
            prefix = f"manga/{series_id}/"
            if not path.startswith(prefix):
                continue
            chapter_id = path[len(prefix):].strip("/")
            if not _CHAPTER_ID_RE.match(chapter_id) or chapter_id in seen:
                continue
            seen.add(chapter_id)
            name = self._clean(anchor.get_text(" ", strip=True)) or chapter_id
            rows.append({"id": chapter_id, "name": name})
            if len(rows) >= 80:
                break
        return rows

    _MAX_CHAPTER_PAGES = 80

    def _reader_image(self, soup):
        img = soup.select_one("#image")
        src = self._clean(img.get("src") if img is not None else "")
        if src.startswith("//"):
            src = "https:" + src
        lowered = src.lower()
        if not src.startswith(("http://", "https://")):
            return ""
        if any(token in lowered for token in ("static.mangatown.com", "fbshare", "/images/")):
            return ""
        if not re.search(r"\.(?:jpg|jpeg|png|webp)(?:\?|$)", lowered):
            return ""
        return src

    def get_chapter_details(self, manga_id, chapter_id):
        series_id = self._clean(manga_id).strip("/")
        chapter_key = self._clean(chapter_id).strip("/")
        pages = []
        if not series_id or not _CHAPTER_ID_RE.match(chapter_key):
            return {"id": chapter_key, "mangaId": series_id, "pages": pages}
        try:
            soup = self._soup(f"/manga/{series_id}/{chapter_key}/")
            first = self._reader_image(soup)
            if first:
                pages.append(first)
            total_match = re.search(r"total_pages\s*=\s*(\d+)", str(soup))
            total = int(total_match.group(1)) if total_match else 1
            total = max(1, min(total, self._MAX_CHAPTER_PAGES))
            for index in range(2, total + 1):
                try:
                    page_soup = self._soup(f"/manga/{series_id}/{chapter_key}/{index}.html")
                except Exception:
                    continue
                image = self._reader_image(page_soup)
                if image and image not in pages:
                    pages.append(image)
        except Exception:
            pages = pages or []
        return {"id": chapter_key, "mangaId": series_id, "pages": pages}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare, guarded_page_comments
        from ._errors import CloudflareBlockedError

        slug = str(manga_id or "").strip().strip("/")
        unsupported = {"supported": False, "comments": [], "has_more": False}
        if not slug:
            return unsupported
        page_url = f"{self.domain}/manga/{slug}/"
        try:
            response = self._request("GET", page_url)
        except CloudflareBlockedError:
            raise
        except Exception:
            return unsupported
        _raise_if_cloudflare(response)
        page_html = response_text(response) or getattr(response, "text", "") or ""
        series_id = _mangatown_series_id(page_html)
        if not re.fullmatch(r"\d{1,20}", series_id or ""):
            return guarded_page_comments(lambda: make_soup(page_html), offset=offset, limit=limit)
        try:
            listed = self._request(
                "GET",
                f"{self.domain}/ajax/comment_list/",
                params={"type": "first", "series_id": series_id},
                headers={
                    "X-Requested-With": "XMLHttpRequest",
                    "Accept": "text/html",
                    "Referer": page_url,
                },
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            return guarded_page_comments(lambda: make_soup(page_html), offset=offset, limit=limit)
        _raise_if_cloudflare(listed)
        body = response_text(listed) or getattr(listed, "text", "") or ""
        return parse_mangatown_comments(body, offset=offset, limit=limit)


SCRAPER_CLASS = MangaTown
