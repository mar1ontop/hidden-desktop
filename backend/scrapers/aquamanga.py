import json
import re

from ._madara import MadaraScraper


_NONDIGIT_RE = re.compile(r"\D")
_DIGITS_RE = re.compile(r"(\d{1,40})")


def _mcp_config(html: str):
    """Read the comment widget the series page already boots. The nonce stays on the page."""
    text = html or ""
    start = text.find("var MCP")
    widget = 'id="mcp-list"' in text or "id='mcp-list'" in text or 'id="mcp-wrapper"' in text
    if start < 0:
        if widget:
            raise RuntimeError("mcp widget has no config")
        return None
    brace = text.find("{", start)
    if brace < 0:
        raise RuntimeError("mcp widget has no config")
    try:
        cfg, _end = json.JSONDecoder().raw_decode(text[brace:])
    except json.JSONDecodeError as exc:
        raise RuntimeError("mcp config is not json") from exc
    if not isinstance(cfg, dict):
        raise RuntimeError("mcp config is not json")
    ajax = str(cfg.get("ajaxUrl") or "").strip()
    nonce = str(cfg.get("nonce") or "").strip()
    post_id = str(cfg.get("postId") or "").strip()
    chapter_id = str(cfg.get("chapterId") if cfg.get("chapterId") is not None else "0").strip() or "0"
    if not ajax.startswith("http") or not nonce or not post_id:
        raise RuntimeError("mcp config is incomplete")
    return {
        "ajaxUrl": ajax,
        "nonce": nonce,
        "postId": post_id,
        "chapterId": chapter_id,
    }


def _mcp_owned(card, selector):
    node = card.select_one(selector)
    if node is None:
        return None
    owner = node.find_parent("article", class_="mcp-card")
    if owner is not None and owner is not card:
        return None
    return node


def _mcp_likes(value) -> int:
    from ._comments import _clamp_likes

    raw = str(value or "").strip()
    if raw.startswith("-"):
        return 0
    return _clamp_likes(raw)


def _mcp_card(card) -> dict | None:
    from ._comments import _KEY_OK_RE, _plain

    key = _NONDIGIT_RE.sub("", str(card.get("data-comment-id") or ""))
    if not key:
        match = _DIGITS_RE.search(str(card.get("id") or ""))
        key = match.group(1) if match else ""
    if not key or not _KEY_OK_RE.fullmatch(key):
        return None
    content = _mcp_owned(card, ".mcp-content")
    text = _plain(content.get_text(" ", strip=True) if content is not None else "")
    if not text:
        return None
    author = _plain(str(card.get("data-author") or "")) or "Reader"
    likes = _mcp_owned(card, ".mcp-like-count")
    return {
        "key": key,
        "author": author[:80],
        "text": text,
        "likes": _mcp_likes(likes.get_text(" ", strip=True) if likes is not None else "0"),
    }


def _mcp_parents(html: str) -> list:
    from ._http import make_soup

    soup = make_soup(html or "")
    threads = soup.select(".mcp-thread") if hasattr(soup, "select") else []
    parents = []
    if threads:
        for thread in threads:
            root = _NONDIGIT_RE.sub("", str(thread.get("data-root-id") or ""))
            parent = None
            replies = []
            for card in thread.select("article.mcp-card"):
                row = _mcp_card(card)
                if not row:
                    continue
                depth = str(card.get("data-depth") or "0")
                if parent is None and (row["key"] == root or depth in {"0", ""}):
                    parent = row
                else:
                    replies.append(row)
            if parent is None and replies:
                parent = replies.pop(0)
            if parent:
                parent["replies"] = replies
                parents.append(parent)
        return parents
    for card in soup.select("article.mcp-card"):
        row = _mcp_card(card)
        if row:
            row["replies"] = []
            parents.append(row)
    return parents


def _mcp_page(payload) -> tuple:
    if not isinstance(payload, dict) or payload.get("success") is not True:
        raise RuntimeError("mcp_load_comments failed")
    data = payload.get("data")
    if not isinstance(data, dict):
        raise RuntimeError("mcp_load_comments failed")
    return data, str(data.get("html") or "")


class Aquamanga(MadaraScraper):
    SITE_TAG = "aquamanga"

    def __init__(self):
        super().__init__(base_url="https://aquamanga.io", chapter_endpoint=2, site_tag="aquamanga")

    def _extract_cards_from_soup(self, soup, limit=24):
        cards = super()._extract_cards_from_soup(soup, limit=limit)
        if len(cards) >= limit:
            return cards
        seen = {str(card.get("id") or "") for card in cards}
        for anchor in soup.select("a.aqua-search-modal__result[href*='/manga/']"):
            href = (anchor.get("href") or "").strip()
            if "/chapter" in href.lower():
                continue
            mid = href.split("?", 1)[0].rstrip("/").split("/")[-1]
            if not mid or mid in seen or mid.startswith("?"):
                continue
            title_node = anchor.select_one(".aqua-search-modal__title")
            title = (
                (title_node.get_text(" ", strip=True) if title_node is not None else "")
                or (anchor.get("title") or "").strip()
                or mid.replace("-", " ").title()
            )
            image = self._get_image(anchor.select_one("img"))
            seen.add(mid)
            cards.append({"id": mid, "mangaId": mid, "title": title, "image": image})
            if len(cards) >= limit:
                break
        return cards

    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare, pack_comment_threads, series_page_comments
        from ._http import response_text

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        url = f"{self.base_url}/{getattr(self, 'directory_path', 'manga')}/{slug}/"
        resp = self._request("GET", url)
        _raise_if_cloudflare(resp)
        try:
            body = response_text(resp)
        except Exception:
            body = getattr(resp, "text", "") or ""
        if "account suspended" in (body or "")[:400].lower():
            return {"supported": False, "comments": [], "has_more": False}
        cfg = _mcp_config(body)
        if cfg is None:
            if hasattr(resp, "raise_for_status"):
                resp.raise_for_status()
            if not str(getattr(resp, "url", "") or "").startswith("http"):
                try:
                    resp.url = url
                except Exception:
                    pass
            return series_page_comments(self._request, resp, self.base_url, offset=offset, limit=limit)

        collected = []
        api_more = False
        for page in range(1, 4):
            loaded = self._request(
                "POST",
                cfg["ajaxUrl"],
                data={
                    "action": "mcp_load_comments",
                    "nonce": cfg["nonce"],
                    "post_id": cfg["postId"],
                    "chapter_id": cfg["chapterId"],
                    "sort": "top",
                    "page": str(page),
                },
                headers={
                    "Accept": "application/json, text/javascript, */*; q=0.01",
                    "X-Requested-With": "XMLHttpRequest",
                    "Referer": url,
                },
            )
            _raise_if_cloudflare(loaded)
            data, html = _mcp_page(loaded.json())
            api_more = bool(data.get("hasMore"))
            found = _mcp_parents(html)
            if not found:
                total = str(data.get("total") if data.get("total") is not None else "0")
                if page == 1 and (data.get("empty") or not html.strip() or total in {"0", ""}):
                    return {"supported": True, "comments": [], "has_more": False}
                if html.strip() and not data.get("empty"):
                    raise RuntimeError("mcp_load_comments html had no comments")
                break
            collected.extend(found)
            if not api_more:
                break
        result = pack_comment_threads(collected, offset=offset, limit=limit)
        if api_more:
            result["has_more"] = True
        return result


SCRAPER_CLASS = Aquamanga
