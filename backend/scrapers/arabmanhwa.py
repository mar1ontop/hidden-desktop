import re

from ._madara_site import MadaraSiteScraper


_COMMENT_ID_RE = re.compile(r"comment-([A-Za-z0-9_-]{1,80})")


def _arab_owned(node, selector):
    found = node.select_one(selector)
    if found is None:
        return None
    owner = found.find_parent("li")
    if owner is not None and owner is not node:
        return None
    return found


def _arab_item(node) -> dict | None:
    from ._comments import _KEY_OK_RE, _plain

    match = _COMMENT_ID_RE.search(str(node.get("id") or ""))
    key = match.group(1) if match else ""
    if not key or not _KEY_OK_RE.fullmatch(key):
        return None
    body = _arab_owned(node, ".cmt__body")
    text = _plain(body.get_text(" ", strip=True) if body is not None else "")
    if not text:
        return None
    name = _arab_owned(node, ".cmt__name")
    author = _plain(name.get_text(" ", strip=True) if name is not None else "") or "Reader"
    replies = []
    nested = None
    for child in node.find_all("ol", class_="cmt__replies"):
        owner = child.find_parent("li")
        if owner is node:
            nested = child
            break
    if nested is not None:
        for child in nested.find_all("li", recursive=False):
            parsed = _arab_item(child)
            if parsed:
                replies.append(parsed)
    return {
        "key": key,
        "author": author[:80],
        "text": text,
        "likes": 0,
        "replies": replies,
    }


def _arab_comments(listing, offset: int = 0, limit: int = 30) -> dict:
    from ._comments import pack_comment_threads

    parents = []
    for node in listing.find_all("li", recursive=False):
        if node.has_attr("data-comment-empty"):
            continue
        parsed = _arab_item(node)
        if parsed:
            parents.append(parsed)
    if not parents:
        return {"supported": True, "comments": [], "has_more": False}
    return pack_comment_threads(parents, offset=offset, limit=limit)


class ArabManhwa(MadaraSiteScraper):

    SITE_TAG = "arabmanhwa"
    DOMAIN = "https://arabmanhwa.com"

    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare, series_page_comments
        from ._errors import CloudflareBlockedError
        from ._http import make_soup, response_text

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            resp = self._request(
                "GET",
                f"{self.domain}/manga/{slug}/",
                timeout=min(getattr(self, "timeout", 8) or 8, 8),
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(resp)
        try:
            body = response_text(resp)
        except Exception:
            body = getattr(resp, "text", "") or ""
        soup = make_soup(body)
        listing = soup.select_one("[data-comment-list]") if hasattr(soup, "select_one") else None
        if listing is None:
            return series_page_comments(self._request, resp, self.domain, offset=offset, limit=limit)
        return _arab_comments(listing, offset=offset, limit=limit)


SCRAPER_CLASS = ArabManhwa
