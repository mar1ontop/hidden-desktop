import re
from html import unescape
from urllib.parse import quote_plus, urlparse

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._http import make_soup, response_text

_WS_RE = re.compile(r"\s+")
_CHAPTER_PATH_RE = re.compile(r"/chapter/[^\"'<>?#]+/(\d+)", re.IGNORECASE)


def parse_novelcool_comments(html, offset=0, limit=30):
    from ._comments import pack_comment_threads

    if not isinstance(html, str) or not html.strip():
        return {"supported": False, "comments": [], "has_more": False}
    soup = make_soup(html)
    items = _novelcool_items(soup)
    if not items and soup.select_one(".comment-list, [cmt_target_id]") is None:
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    for item in items:
        if item.find_parent(class_="comment-item") is not None:
            continue
        parsed = _novelcool_item(item)
        if parsed:
            parents.append(parsed)
    return pack_comment_threads(parents, offset=offset, limit=limit, supported=True)


def _novelcool_items(soup):
    items = []
    for node in soup.select(".comment-item"):
        classes = node.get("class") or []
        if "demo" in classes:
            continue
        if not str(node.get("cmt_id") or "").strip():
            continue
        items.append(node)
    return items


def _novelcool_item(node):
    key = re.sub(r"[^A-Za-z0-9_-]", "", str(node.get("cmt_id") or ""))[:80]
    body = _novelcool_owned(node, ".cmt-content")
    text = re.sub(r"<[^>]+>", " ", body.get_text(" ", strip=True) if body else "")
    text = re.sub(r"\s+", " ", text).strip()[:500]
    author_node = _novelcool_owned(node, ".cmt-user-name")
    author = re.sub(r"\s+", " ", author_node.get_text(" ", strip=True) if author_node else "").strip()
    likes = 0
    like_node = _novelcool_owned(node, ".count-num")
    if like_node is not None:
        match = re.search(r"\d+", like_node.get_text(" ", strip=True) or "")
        if match:
            likes = min(1_000_000, int(match.group(0)))
    if not key or not text:
        return None
    replies = []
    for child in node.select(".comment-item"):
        if "demo" in (child.get("class") or []):
            continue
        if child.find_parent(class_="comment-item") is not node:
            continue
        parsed = _novelcool_item(child)
        if parsed:
            replies.append(parsed)
    return {
        "key": key,
        "author": (author or "Reader")[:80],
        "text": text,
        "likes": likes,
        "replies": replies,
    }


def _novelcool_owned(node, selector):
    for candidate in node.select(selector):
        owner = candidate.find_parent(class_="comment-item")
        if owner is not None and owner is not node:
            continue
        return candidate
    return None


def _novelcool_book_id(html):
    soup = make_soup(html or "")
    for node in soup.select("[cmt_target_id]"):
        book_id = str(node.get("cmt_target_id") or "").strip()
        if re.fullmatch(r"\d{1,20}", book_id):
            return book_id
    return ""


class NovelCool:
    SITE_TAG = "novelcool"
    BASE_URL = "http://www.novelcool.com"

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
        return _WS_RE.sub(" ", unescape(str(value or ""))).strip()

    @staticmethod
    def _img_src(img):
        return img.get("src") or img.get("data-src") or img.get("data-original") or ""

    def _is_book_cover(self, src):
        low = (src or "").lower()
        if "img.novelcool.com" not in low:
            return False
        if any(token in low for token in ("/files/images/logo/", "avatar", "transparent.png", "default_pic")):
            return False
        return low.endswith((".jpg", ".jpeg", ".png", ".webp"))

    def _cover_from_soup(self, soup):
        for img in soup.select("img"):
            src = self._img_src(img)
            if self._is_book_cover(src):
                return src if src.startswith("http") else f"https:{src}" if src.startswith("//") else src
        return ""

    def _nearby_cover(self, anchor):
        parent = getattr(anchor, "parent", None)
        for _ in range(4):
            if parent is None:
                break
            for img in parent.select("img"):
                src = self._img_src(img)
                if self._is_book_cover(src):
                    return src
            parent = getattr(parent, "parent", None)
        return ""

    def _cards(self, soup, limit=24):
        cards = []
        seen = set()
        for anchor in soup.select("a[href*='/novel/']"):
            href = anchor.get("href") or ""
            path = urlparse(href).path
            if "/novel/" not in path:
                continue
            slug = path.rstrip("/").split("/")[-1]
            slug = slug[:-5] if slug.lower().endswith(".html") else slug
            if not slug or slug in seen or slug.lower() in {"novel"}:
                continue
            title = self._clean(anchor.get("title"))
            if len(title) < 2 or len(title) > 140 or "summary" in title.lower():
                continue
            seen.add(slug)
            cards.append({"id": slug, "mangaId": slug, "title": title, "image": self._nearby_cover(anchor)})
            if len(cards) >= limit:
                break
        return cards

    @cached("novelcool_search_v1", ttl_seconds=600)
    def search_manga(self, query):
        query = self._clean(query)
        if len(query) < 2:
            return []
        try:
            return self._cards(self._soup(f"/search.html?name={quote_plus(query)}"), limit=20)
        except Exception:
            return []

    @cached("novelcool_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        try:
            cards = self._cards(self._soup("/"), limit=24)
        except Exception:
            cards = []
        return {"updated": cards, "popular": cards[:15], "featured": cards[:12]}

    @cached("novelcool_details_v2", ttl_seconds=43200)
    def get_manga_details(self, manga_id):
        slug = self._clean(manga_id).strip("/")
        title, desc, image = slug, "", ""
        try:
            soup = self._soup(f"/novel/{slug}.html")
            heading = soup.select_one("h1")
            title = self._clean(heading.get_text(" ", strip=True) if heading else "") or slug
            desc_node = soup.select_one(".desc, .description, meta[name='description']")
            if desc_node is not None and desc_node.name == "meta":
                desc = self._clean(desc_node.get("content"))
            else:
                desc = self._clean(desc_node.get_text(" ", strip=True) if desc_node else "")
            image = self._cover_from_soup(soup)
        except Exception:
            title, desc, image = slug, "", ""
        return {"id": slug, "title": title, "description": desc[:800], "image": image}

    def _chapter_rows_from_soup(self, soup, slug):
        rows = []
        seen = set()
        for item in soup.select(".chapter-item"):
            if getattr(item, "name", "") == "a":
                anchor = item
            else:
                anchor = item.select_one("a[href]") or item.find_parent("a")
            if anchor is None:
                continue
            name_node = item.select_one(".chapter-item-headtitle, .chapter-item-title")
            name = self._clean(name_node.get_text(" ", strip=True) if name_node else "")
            href = anchor.get("href") or ""
            host = urlparse(href).netloc.lower()
            chapter_id = ""
            if "novelcool.com" in host:
                chapter_id = urlparse(href).path.rstrip("/").split("/")[-1]
                chapter_id = chapter_id[:-5] if chapter_id.lower().endswith(".html") else chapter_id
            if not chapter_id:
                chapter_id = _WS_RE.sub("-", name)
            if not chapter_id or chapter_id == slug or chapter_id in seen:
                continue
            seen.add(chapter_id)
            rows.append({"id": chapter_id, "name": name or chapter_id})
            if len(rows) >= 80:
                break
        return rows

    def _catalogue_rows(self, chapter_url):
        """Newer books ad-hijack novel-page chapter links; the chapter page
        itself embeds a full catalogue (chp-catalogue-m-list) with real URLs."""
        try:
            soup = self._soup(chapter_url)
        except Exception:
            return []
        catalogue = soup.select_one(".chp-catalogue-m-list")
        if catalogue is None:
            return []
        rows = []
        seen = set()
        for anchor in catalogue.select("a[href]"):
            match = _CHAPTER_PATH_RE.search(anchor.get("href") or "")
            if not match:
                continue
            chapter_id = match.group(1)
            if chapter_id in seen:
                continue
            seen.add(chapter_id)
            title = self._clean(anchor.get("title"))
            name_node = anchor.select_one(".chapter-item-title")
            name = self._clean(name_node.get_text(" ", strip=True) if name_node else "") or title
            rows.append({"id": chapter_id, "name": name or chapter_id})
            if len(rows) >= 80:
                break
        return rows

    @cached("novelcool_chapters_v4", ttl_seconds=3600)
    def get_chapters(self, manga_id):
        slug = self._clean(manga_id).strip("/")
        try:
            soup = self._soup(f"/novel/{slug}.html")
        except Exception:
            return []
        rows = self._chapter_rows_from_soup(soup, slug)
        real = [row for row in rows if row["id"].isdigit()]
        if len(real) < 2:
            # Chapter links ad-hijacked: resolve via the latest chapter's catalogue.
            latest = ""
            for anchor in soup.select("a[href]"):
                href = anchor.get("href") or ""
                if "novelcool.com" in urlparse(href).netloc.lower() and _CHAPTER_PATH_RE.search(href):
                    latest = href
                    break
            if latest:
                catalogue_rows = self._catalogue_rows(latest)
                if len(catalogue_rows) >= 2:
                    return catalogue_rows
        return rows

    @staticmethod
    def _chapter_text(soup):
        collecting = False
        paras = []
        for node in soup.find_all("p"):
            classes = node.get("class") or []
            if "chapter-start-mark" in classes:
                collecting = True
                continue
            if "chapter-end-mark" in classes:
                break
            if collecting:
                text = _WS_RE.sub(" ", node.get_text(" ", strip=True)).strip()
                if text:
                    paras.append(text)
        return "\n\n".join(paras)

    def get_chapter_details(self, manga_id, chapter_id):
        slug = self._clean(manga_id).strip("/")
        key = self._clean(chapter_id)
        # Only pure numeric ids (or real /chapter/ URLs) resolve to a chapter
        # page. Name-derived fallback ids such as "Daily-Chaldea-2779" must NOT
        # resolve: their digit runs would fetch an unrelated chapter's text.
        numeric_id = ""
        if key.isdigit():
            numeric_id = key
        else:
            path_match = _CHAPTER_PATH_RE.search(key)
            if path_match:
                numeric_id = path_match.group(1)
        text = ""
        if numeric_id:
            try:
                soup = self._soup(f"https://www.novelcool.com/chapter/x/{numeric_id}/")
                text = self._chapter_text(soup)
            except Exception:
                text = ""
        return {"id": key, "mangaId": slug, "pages": [], "text": text}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare
        from ._errors import CloudflareBlockedError

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            response = self._request("GET", f"{self.domain}/novel/{slug}.html")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(response)
        try:
            html = response_text(response)
        except Exception:
            html = getattr(response, "text", "") or ""
        if _novelcool_items(make_soup(html)):
            return parse_novelcool_comments(html, offset=offset, limit=limit)
        book_id = _novelcool_book_id(html)
        if not book_id:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            comments = self._request("GET", f"{self.domain}/novel/comments/book_id-{book_id}.html")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(comments)
        try:
            body = response_text(comments)
        except Exception:
            body = getattr(comments, "text", "") or ""
        return parse_novelcool_comments(body, offset=offset, limit=limit)


SCRAPER_CLASS = NovelCool
