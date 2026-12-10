import re
from html import unescape
from urllib.parse import quote_plus, urlparse

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import make_soup, response_text

_WS_RE = re.compile(r"\s+")
_NON_DIGIT_RE = re.compile(r"\D")
_SKIP_CARD_TITLES = frozenset({"read preview", "order now", "add to cart", "see more"})


class VizMedia:
    SITE_TAG = "vizmedia"
    BASE_URL = "https://www.viz.com"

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

    def _cards(self, soup, limit=24):
        cards = []
        seen = set()
        for anchor in soup.select("a[href*='/manga-books/manga/']"):
            path = urlparse(anchor.get("href") or "").path
            if "/manga-books/manga/" not in path:
                continue
            manga_id = path.strip("/")
            if not manga_id or manga_id in seen:
                continue
            img = anchor.select_one("img")
            title = self._clean(anchor.get_text(" ", strip=True))
            if len(title) < 2 and img is not None:
                title = self._clean(img.get("alt") or img.get("title"))
            if len(title) < 2 or title.lower() in _SKIP_CARD_TITLES:
                continue
            seen.add(manga_id)
            image = ""
            if img is not None:
                image = self._clean(img.get("data-src") or img.get("src"))
            cards.append({"id": manga_id, "mangaId": manga_id, "title": title, "image": image})
            if len(cards) >= limit:
                break
        return cards

    @cached("vizmedia_search_v1", ttl_seconds=600)
    def search_manga(self, query):
        query = self._clean(query)
        if len(query) < 2:
            return []
        try:
            return self._cards(self._soup(f"/search?search={quote_plus(query)}"), limit=20)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    @cached("vizmedia_home_v2", ttl_seconds=1800)
    def get_home_page_sections(self):
        try:
            cards = self._cards(self._soup("/manga-books"), limit=24)
        except CloudflareBlockedError:
            raise
        except Exception:
            cards = []
        return {"updated": cards, "popular": cards[:15], "featured": cards[:12]}

    @cached("vizmedia_details_v1", ttl_seconds=43200)
    def get_manga_details(self, manga_id):
        path = "/" + self._clean(manga_id).strip("/")
        try:
            soup = self._soup(path)
            heading = soup.select_one("h1")
            title = self._clean(heading.get_text(" ", strip=True) if heading else "") or manga_id
            desc_node = soup.select_one("meta[name='description']")
            desc = self._clean(desc_node.get("content") if desc_node else "")[:800]
            img = soup.select_one("img")
            image = self._clean(img.get("src") if img else "")
        except Exception:
            title, desc, image = str(manga_id), "", ""
        return {"id": str(manga_id), "title": title, "description": desc, "image": image}

    def get_chapters(self, manga_id):
        return []

    def get_chapter_details(self, manga_id, chapter_id):
        return {"id": str(chapter_id or ""), "pages": []}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare
        from ._errors import CloudflareBlockedError

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        page_url = f"{self.domain}/{slug}"
        try:
            response = self._request("GET", page_url)
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(response)
        try:
            soup = make_soup(response_text(response))
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        product = soup.select_one("#product_row[site_product_id]") if hasattr(soup, "select_one") else None
        product_id = _NON_DIGIT_RE.sub("", str(product.get("site_product_id") if product is not None else ""))
        if not product_id:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            listed = self._request(
                "GET",
                f"{self.domain}/g1/load_dynamic_info",
                params={"type": "sp", "id": product_id},
                headers={
                    "Accept": "application/xml, text/xml, */*",
                    "X-Requested-With": "XMLHttpRequest",
                    "Referer": page_url,
                },
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(listed)
        try:
            xml = response_text(listed)
        except Exception:
            xml = getattr(listed, "text", "") or ""
        html = _viz_comments_html(xml)
        if html is None:
            return {"supported": False, "comments": [], "has_more": False}
        parts = [html]
        more = _viz_has_more(html)
        topic = _viz_topic_id(html)
        anchor = _viz_last_comment_id(html)
        guard = 0
        while more and topic and anchor and guard < 3:
            guard += 1
            try:
                page = self._request(
                    "GET",
                    f"{self.domain}/g1/comments/fetch",
                    params={"topic_id": topic, "anchor_id": anchor},
                    headers={
                        "Accept": "application/json",
                        "X-Requested-With": "XMLHttpRequest",
                        "Referer": page_url,
                    },
                )
            except CloudflareBlockedError:
                raise
            except Exception:
                break
            _raise_if_cloudflare(page)
            try:
                payload = page.json()
            except Exception:
                break
            if not isinstance(payload, dict) or not isinstance(payload.get("new_comments"), list):
                break
            chunk = []
            next_anchor = ""
            for item in payload["new_comments"]:
                if not isinstance(item, dict):
                    continue
                chunk.append(str(item.get("comment") or ""))
                comment_id = _NON_DIGIT_RE.sub("", str(item.get("comment_id") or ""))
                if comment_id:
                    next_anchor = comment_id
            if not chunk:
                break
            parts.append("".join(chunk))
            anchor = next_anchor
            more = bool(payload.get("has_more"))
        return parse_viz_comments("".join(parts), offset=offset, limit=limit, more=more)


def _viz_comments_html(xml: str):
    if not isinstance(xml, str) or "comments_html" not in xml.lower():
        return None
    match = re.search(
        r"<comments_html>\s*(?:<!\[CDATA\[)?(.*?)(?:\]\]>\s*)?</comments_html>",
        xml,
        flags=re.I | re.S,
    )
    if not match:
        return None
    return match.group(1)


def _viz_has_more(html: str) -> bool:
    return 'id="load_more_comments"' in (html or "")


def _viz_topic_id(html: str) -> str:
    match = re.search(r'id="comment_topic_id"[^>]*value="(\d+)"', html or "")
    if not match:
        match = re.search(r'value="(\d+)"[^>]*id="comment_topic_id"', html or "")
    return match.group(1) if match else ""


def _viz_last_comment_id(html: str) -> str:
    soup = make_soup(html or "")
    nodes = soup.select("li.comment") if hasattr(soup, "select") else []
    if not nodes:
        return ""
    return _NON_DIGIT_RE.sub("", str(nodes[-1].get("id") or ""))


def parse_viz_comments(html, offset: int = 0, limit: int = 30, more: bool = False) -> dict:
    """Map VIZ ``comments_html`` plus later ``new_comments`` fragments."""
    from ._comments import _plain, pack_comment_threads

    if not isinstance(html, str) or not html.strip():
        return {"supported": False, "comments": [], "has_more": False}
    soup = make_soup(html)
    if not hasattr(soup, "select_one") or soup.select_one("#comments_list, #comments") is None:
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    seen = set()
    for node in soup.select("li.comment"):
        key = _NON_DIGIT_RE.sub("", str(node.get("id") or ""))
        if not key or key in seen or not re.fullmatch(r"[A-Za-z0-9_-]{1,80}", key):
            continue
        body = node.select_one(".o_comment-content")
        text = _plain(body.decode_contents() if body is not None else "")
        author_node = node.select_one("span.color-red")
        author = _plain(author_node.get_text(" ", strip=True) if author_node is not None else "")[:80] or "Reader"
        seen.add(key)
        parents.append({"key": key, "author": author, "text": text, "likes": 0, "replies": []})
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    if more:
        result["has_more"] = True
    return result


SCRAPER_CLASS = VizMedia
