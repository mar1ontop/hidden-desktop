from __future__ import annotations

import re
from html import unescape
from urllib.parse import urlparse

import requests

from ._cf import is_cloudflare_block
from ._errors import CloudflareBlockedError, reraise_cloudflare
from ._http import make_soup, response_text


_COMMENT_LIST_RE = re.compile(r"(?:^|\s)(?:comment-list|children)(?:\s|$)")
_LIKE_RE = re.compile(r"\d+")
_KEY_RE = re.compile(r"(\d{1,40})")
_KEY_OK_RE = re.compile(r"^[A-Za-z0-9_-]{1,80}$")
_TAG_STRIP_RE = re.compile(r"<[^>]+>")
_WS_RE = re.compile(r"\s+")
_SAYS_SUFFIX_RE = re.compile(r"\s+says:?$", re.I)
_REPLY_SUFFIX_RE = re.compile(r"\s+Reply$", re.I)
_KEY_SANITIZE_RE = re.compile(r"[^A-Za-z0-9_-]")
_COMMENT_ID_RE = re.compile(r"\d{1,20}\Z")
_MAX_TEXT = 500
_MAX_AUTHOR = 80
_MAX_REPLIES = 5

_AUTHOR_SELECTORS = (
    ".fn", ".wpd-comment-author", ".tuhaf-author-guest", ".mnc-meta strong",
    ".comment-author", "cite",
)
_TEXT_SELECTORS = (
    ".comment-content", ".comment-text", ".mnc-content",
    ".tuhaf-comment-text", ".wpd-comment-text",
)
_LIKE_SELECTORS = (
    ".comment-like-count", ".like-count", ".vote-count",
    ".wpd-vote-result", "[data-likes]",
)


def comments_from_soup(soup, offset: int = 0, limit: int = 30) -> dict:
    if soup is None:
        return {"supported": False, "comments": [], "has_more": False}
    _raise_if_cloudflare(soup)
    return parse_series_comments(soup, offset=offset, limit=limit)


def comments_from_html(html: str, offset: int = 0, limit: int = 30) -> dict:
    if not isinstance(html, str) or not html.strip():
        return {"supported": False, "comments": [], "has_more": False}
    _raise_if_cloudflare(html)
    return parse_series_comments(make_soup(html), offset=offset, limit=limit)


def comments_from_loaded(loaded, offset: int = 0, limit: int = 30) -> dict:
    if isinstance(loaded, tuple):
        soup = next((item for item in loaded if hasattr(item, "select")), None)
        if soup is not None:
            return comments_from_soup(soup, offset=offset, limit=limit)
        response = next(
            (item for item in loaded if hasattr(item, "content") or hasattr(item, "text")),
            None,
        )
        return comments_from_response(response, offset=offset, limit=limit)
    if isinstance(loaded, str):
        return comments_from_html(loaded, offset=offset, limit=limit)
    if hasattr(loaded, "select"):
        return comments_from_soup(loaded, offset=offset, limit=limit)
    if hasattr(loaded, "content") or hasattr(loaded, "text"):
        return comments_from_response(loaded, offset=offset, limit=limit)
    return {"supported": False, "comments": [], "has_more": False}


_CHALLENGE_HEAD_MARKERS = (
    "just a moment",
    "cf-browser-verification",
    "attention required",
    "challenge running",
    "cf-mitigated",
    "turnstile",
    "security check to access",
)


def guarded_page_comments(load, offset: int = 0, limit: int = 30, request=None) -> dict:
    try:
        loaded = load()
    except Exception as exc:
        reraise_cloudflare(exc)
        return {"supported": False, "comments": [], "has_more": False}
    _raise_if_cloudflare(loaded)
    return _with_disqus(request, loaded, comments_from_loaded(loaded, offset=offset, limit=limit), offset, limit)


def _markup_is_challenge(markup: str) -> bool:
    head = markup[:400].lower()
    return any(marker in head for marker in _CHALLENGE_HEAD_MARKERS)


def _raise_if_cloudflare(loaded) -> None:
    candidates = loaded if isinstance(loaded, tuple) else (loaded,)
    for item in candidates:
        if isinstance(item, str):
            if _markup_is_challenge(item):
                raise CloudflareBlockedError("Cloudflare blocked request")
            continue
        if isinstance(item, (bytes, bytearray)):
            if _markup_is_challenge(bytes(item[:400]).decode("utf-8", "ignore")):
                raise CloudflareBlockedError("Cloudflare blocked request")
            continue
        if not hasattr(item, "status_code"):
            continue
        try:
            blocked = is_cloudflare_block(item)
        except Exception:
            blocked = False
        if blocked:
            raise CloudflareBlockedError("Cloudflare blocked request")


def comments_from_response(response, offset: int = 0, limit: int = 30) -> dict:
    try:
        html = response_text(response)
    except Exception:
        html = getattr(response, "text", "") or ""
    return comments_from_html(html, offset=offset, limit=limit)


def parse_series_comments(soup, offset: int = 0, limit: int = 30) -> dict:
    if soup is None:
        return {"supported": False, "comments": [], "has_more": False}

    parents = []
    for node in _top_level_comments(soup):
        parsed = _comment(node)
        if parsed:
            parents.append(parsed)
    if not parents:
        parents = _wpdiscuz_parents(soup)
    if not parents and not _rendered_comment_feed(soup):
        return {"supported": False, "comments": [], "has_more": False}
    return pack_comment_threads(parents, offset=offset, limit=limit, supported=True)


def _rendered_comment_feed(soup) -> bool:
    """An actual thread list, including one that rendered with zero comments.

    A bare ``#comments`` form is not a list. wpDiscuz's ``0 Comments`` header is.
    A positive count with no comment nodes is still waiting on a later read.
    """
    if soup.select_one("ol.comment-list, ul.comment-list, #wpdcom .wpd-comment") is not None:
        return True
    head = soup.select_one("#wpdcom [data-comments-count]")
    if head is None:
        return False
    match = _LIKE_RE.search(str(head.get("data-comments-count") or ""))
    return bool(match) and int(match.group(0)) == 0


def pack_comment_threads(parents, offset: int = 0, limit: int = 30, supported: bool = True) -> dict:
    offset = max(0, int(offset or 0))
    limit = min(30, max(1, int(limit or 30)))
    if not supported:
        return {"supported": False, "comments": [], "has_more": False}
    clean = []
    for item in parents or []:
        if not item or not item.get("key") or not item.get("text"):
            continue
        if not _KEY_OK_RE.fullmatch(item["key"]):
            continue
        clean.append(item)
    clean.sort(key=lambda item: (-int(item["likes"]), item["key"]))
    page = clean[offset:offset + limit]
    flat = []
    for parent in page:
        flat.append(_public_row(parent, ""))
        replies = sorted(parent.get("replies") or [], key=lambda item: (-int(item["likes"]), item["key"]))
        for reply in replies[:_MAX_REPLIES]:
            if not reply.get("key") or not reply.get("text") or not _KEY_OK_RE.fullmatch(reply["key"]):
                continue
            flat.append(_public_row(reply, parent["key"]))
    return {
        "supported": True,
        "comments": flat,
        "has_more": offset + limit < len(clean),
    }


def _top_level_comments(soup):
    nodes = []
    for listing in soup.select("ol.comment-list, ul.comment-list"):
        if listing.find_parent(class_="comment") is not None:
            continue
        nodes.extend(listing.find_all("li", recursive=False))
    return nodes


def _comment(node) -> dict | None:
    key = _key(node)
    text = _text(node)
    if not key or not text:
        return None
    replies = []
    for listing in node.find_all(["ol", "ul"], recursive=False):
        classes = " ".join(listing.get("class") or [])
        if not _COMMENT_LIST_RE.search(classes):
            continue
        for child in listing.find_all("li", recursive=False):
            parsed = _comment(child)
            if parsed:
                replies.append(parsed)
    return {
        "key": key,
        "author": _author(node),
        "text": text,
        "likes": _likes(node),
        "replies": replies,
    }


def _public_row(item: dict, parent_key: str) -> dict:
    return {
        "key": item["key"],
        "parent_key": parent_key,
        "author": item["author"],
        "text": item["text"],
        "likes": item["likes"],
    }


def _key(node) -> str:
    match = _KEY_RE.search(str(node.get("id") or ""))
    return match.group(1) if match else ""


def _author(node) -> str:
    author = _owned(node, _AUTHOR_SELECTORS)
    text = _clean(author.get_text(" ", strip=True) if author else "")
    text = _SAYS_SUFFIX_RE.sub("", text)
    text = _REPLY_SUFFIX_RE.sub("", text).strip()
    return (text or "Reader")[:_MAX_AUTHOR]


def _text(node) -> str:
    body = _owned(node, _TEXT_SELECTORS)
    if body is not None:
        return _plain(body.get_text(" ", strip=True))
    for paragraph in node.find_all("p"):
        owner = paragraph.find_parent(class_="comment")
        if owner is not None and owner is not node:
            continue
        if paragraph.find_parent(class_="reply") is not None:
            continue
        if paragraph.find_parent(class_="comment-meta") is not None:
            continue
        text = _plain(paragraph.get_text(" ", strip=True))
        if text:
            return text
    return ""


def _likes(node) -> int:
    raw_score = node.get("data-score") if hasattr(node, "get") else None
    like = _owned(node, _LIKE_SELECTORS)
    raw = raw_score or ""
    if like is not None:
        raw = like.get("data-likes") or like.get("title") or like.get_text(" ", strip=True)
    match = _LIKE_RE.search(str(raw or ""))
    if not match:
        return 0
    return min(1_000_000, int(match.group(0)))


def _owned(node, selector):
    parts = selector if isinstance(selector, (tuple, list)) else selector.split(",")
    for part in parts:
        part = part.strip()
        if not part:
            continue
        for candidate in node.select(part):
            owner = candidate.find_parent(class_="comment")
            if owner is not None and owner is not node:
                continue
            wpd_owner = candidate.find_parent(class_="wpd-comment")
            if wpd_owner is not None and "wpd-comment" in (node.get("class") or []) and wpd_owner is not node:
                continue
            return candidate
    return None


def _wpdiscuz_parents(soup) -> list:
    root = soup.select_one("#wpdcom")
    if root is None:
        return []
    parents = []
    for node in root.select(".wpd-comment"):
        if node.find_parent(class_="wpd-comment") is not None:
            continue
        parsed = _wpdiscuz_comment(node)
        if parsed:
            parents.append(parsed)
    return parents


def _wpdiscuz_comment(node) -> dict | None:
    key = _key(node)
    text = _text(node)
    if not key or not text:
        return None
    replies = []
    for child in node.find_all(class_="wpd-comment"):
        if child.find_parent(class_="wpd-comment") is not node:
            continue
        parsed = _wpdiscuz_comment(child)
        if parsed:
            replies.append(parsed)
    return {
        "key": key,
        "author": _author(node),
        "text": text,
        "likes": _likes(node),
        "replies": replies,
    }


_ZERO_WIDTH_RE = re.compile(r"[\u200b\u200c\u200d\ufeff]")


def _plain(value: str) -> str:
    """Plain text. Decode entities before stripping so ``&lt;script&gt;`` does not survive."""
    text = str(value or "")
    for _ in range(3):
        text = unescape(text)
        text = _TAG_STRIP_RE.sub(" ", text)
    text = _ZERO_WIDTH_RE.sub("", text)
    return _WS_RE.sub(" ", text).strip()[:_MAX_TEXT]


def _clean(value: str) -> str:
    return _WS_RE.sub(" ", unescape(value or "")).strip()


def commentable_target_from_soup(soup):
    """Return (model, id) for the shared ``/api/comments/list`` widget."""
    if soup is None or not hasattr(soup, "select_one"):
        return None
    node = soup.select_one("#comment-wrapper[data-model][data-id]")
    if node is None:
        return None
    model = str(node.get("data-model") or "").strip()
    comment_id = str(node.get("data-id") or "").strip()
    if not model or not _COMMENT_ID_RE.match(comment_id):
        return None
    return model, comment_id


def parse_commentable_payload(payload, offset: int = 0, limit: int = 30) -> dict:
    """Map a MangaBat-family ``/api/comments/list`` JSON body."""
    if not isinstance(payload, dict) or "comments" not in payload:
        return {"supported": False, "comments": [], "has_more": False}
    rows = payload.get("comments")
    if isinstance(rows, dict):
        rows = rows.get("data") or rows.get("items") or []
    if not isinstance(rows, list):
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    loose_replies = []
    for row in rows:
        item, parent_id = _commentable_row(row)
        if item is None:
            continue
        if parent_id:
            loose_replies.append((parent_id, item))
        else:
            parents.append(item)
    if loose_replies:
        by_key = {item["key"]: item for item in parents}
        for parent_id, item in loose_replies:
            parent = by_key.get(parent_id)
            if parent is None:
                parents.append(item)
            else:
                parent["replies"].append(item)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    pagination = payload.get("pagination") or {}
    if isinstance(pagination, dict) and pagination.get("has_more_pages"):
        result["has_more"] = True
    return result


def _commentable_row(row):
    if not isinstance(row, dict) or row.get("is_hidden") or row.get("deleted_at"):
        return None, ""
    key = _KEY_SANITIZE_RE.sub("", str(row.get("id") or ""))[:80]
    text = _plain(str(row.get("content") or ""))
    if not key or not text:
        return None, ""
    commenter = row.get("commenter") if isinstance(row.get("commenter"), dict) else {}
    author = _clean(str(commenter.get("name") or commenter.get("username") or ""))
    likes = _clamp_likes(row.get("like_count"))
    replies = []
    for child in row.get("children") or []:
        parsed, _parent = _commentable_row(child)
        if parsed:
            replies.append(parsed)
    parent_id = _KEY_SANITIZE_RE.sub("", str(row.get("parent_id") or ""))[:80]
    return {
        "key": key,
        "author": (author or "Reader")[:_MAX_AUTHOR],
        "text": text,
        "likes": likes,
        "replies": replies,
    }, parent_id


def fetch_commentable_comments(request, origin, model, comment_id, offset: int = 0, limit: int = 30) -> dict:
    """GET the comment list the series page already requests. Never POST."""
    root = _http_origin(origin)
    list_payload = _comment_json(request, root, "/api/comments/list", model, comment_id)
    if isinstance(list_payload, dict) and "comments" in list_payload:
        return parse_commentable_payload(list_payload, offset=offset, limit=limit)
    html_payload = _comment_json(
        request,
        root,
        "/api/comments",
        model,
        comment_id,
        headers={
            "Accept": "application/json, text/javascript, */*; q=0.01",
            "X-Requested-With": "XMLHttpRequest",
        },
    )
    if isinstance(html_payload, dict) and "html" in html_payload:
        return parse_qq_comment_payload(html_payload, offset=offset, limit=limit)
    return {"supported": False, "comments": [], "has_more": False}


def parse_qq_comment_payload(payload, offset: int = 0, limit: int = 30) -> dict:
    """Map the HTML fragment from GET /api/comments used by the QQ comment widget."""
    if not isinstance(payload, dict) or "html" not in payload:
        return {"supported": False, "comments": [], "has_more": False}

    html = payload.get("html") if isinstance(payload.get("html"), str) else ""
    soup = make_soup(html)
    parents = []
    for node in soup.select(".comment-item"):
        if node.find_parent(class_="comment-replies") is not None:
            continue
        item = _qq_row(node)
        if item is None:
            continue
        sibling = _next_tag(node)
        if sibling is not None and "comment-replies" in (sibling.get("class") or []):
            for child in sibling.find_all("div", class_="comment-item"):
                reply = _qq_row(child)
                if reply:
                    item["replies"].append(reply)
        parents.append(item)
    if not parents:
        return {"supported": True, "comments": [], "has_more": False}
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    pagination = payload.get("pagination") or {}
    if isinstance(pagination, dict):
        try:
            current = int(pagination.get("current_page") or 0)
            last = int(pagination.get("last_page") or 0)
        except (TypeError, ValueError):
            current = last = 0
        if current and last and current < last:
            result["has_more"] = True
    return result


def _qq_row(node):
    key = _KEY_SANITIZE_RE.sub("", str(node.get("data-comment-id") or ""))[:80]
    body = node.select_one(".comment-des")
    text = _plain(body.decode_contents() if body is not None else "")
    if not key or not text:
        return None
    author_node = node.select_one("h4.name")
    author = _clean(author_node.get_text(" ", strip=True) if author_node is not None else "")
    like_node = None
    for candidate in node.select("[data-type='like'] .react-count, [data-type=like] .react-count"):
        owner = candidate.find_parent(class_="comment-item")
        if owner is not None and owner is not node:
            continue
        like_node = candidate
        break
    return {
        "key": key,
        "author": (author or "Reader")[:_MAX_AUTHOR],
        "text": text,
        "likes": _clamp_likes(like_node.get_text(" ", strip=True) if like_node is not None else 0),
        "replies": [],
    }


def _next_tag(node):
    sibling = node.next_sibling
    while sibling is not None and not getattr(sibling, "name", None):
        sibling = sibling.next_sibling
    return sibling


def _http_origin(origin) -> str:
    root = str(origin or "").strip().rstrip("/")
    if root and not root.startswith("http"):
        root = "https://" + root.lstrip("/")
    return root


def _comment_json(request, root, path, model, comment_id, headers=None):
    kwargs = {
        "params": {
            "commentable_type": model,
            "commentable_id": str(comment_id),
            "page": "1",
            "direction": "desc",
        },
    }
    if headers:
        kwargs["headers"] = headers
    try:
        response = request("GET", f"{root}{path}", **kwargs)
    except Exception as exc:
        reraise_cloudflare(exc)
        raise
    _raise_if_cloudflare(response)
    try:
        payload = response.json()
    except Exception:
        return None
    return payload if isinstance(payload, dict) else None


def series_page_comments(request, loaded, origin, offset: int = 0, limit: int = 30) -> dict:
    """Read a series page, then its public comment JSON when that page embeds one."""
    _raise_if_cloudflare(loaded)
    loaded = _second_wpdiscuz_get(request, loaded)
    soup = _soup_from_loaded(loaded)
    if soup is None:
        return {"supported": False, "comments": [], "has_more": False}
    target = commentable_target_from_soup(soup)
    if target is None:
        parsed = parse_series_comments(soup, offset=offset, limit=limit)
        if parsed.get("comments") or _rendered_comment_feed(soup):
            return parsed
        return _with_disqus(request, loaded, parsed, offset, limit)
    page_origin = _origin_of(loaded) or str(origin or "")
    try:
        return fetch_commentable_comments(request, page_origin, target[0], target[1], offset, limit)
    except Exception as exc:
        reraise_cloudflare(exc)
        return {"supported": False, "comments": [], "has_more": False}


def _wpdiscuz_declared_count(soup) -> int:
    if soup is None or not hasattr(soup, "select_one"):
        return 0
    head = soup.select_one("#wpdcom [data-comments-count]")
    if head is None:
        return 0
    match = _LIKE_RE.search(str(head.get("data-comments-count") or ""))
    return int(match.group(0)) if match else 0


def _second_wpdiscuz_get(request, loaded):
    """LiteSpeed's first response can omit wpDiscuz bodies. The next GET includes them."""
    soup = _soup_from_loaded(loaded)
    if request is None or soup is None or not hasattr(soup, "select_one"):
        return loaded
    if soup.select_one("#wpdcom .wpd-comment") is not None or _wpdiscuz_declared_count(soup) <= 0:
        return loaded
    page_url = str(getattr(loaded, "url", "") or "")
    if not page_url.startswith("http"):
        return loaded
    try:
        again = request("GET", page_url)
    except Exception as exc:
        reraise_cloudflare(exc)
        return loaded
    _raise_if_cloudflare(again)
    return again


def _soup_from_loaded(loaded):
    if isinstance(loaded, tuple):
        soup = next((item for item in loaded if hasattr(item, "select")), None)
        if soup is not None:
            return soup
        response = next((item for item in loaded if hasattr(item, "text") or hasattr(item, "content")), None)
        loaded = response
    if loaded is None:
        return None
    if hasattr(loaded, "select"):
        return loaded
    if isinstance(loaded, str):
        return make_soup(loaded) if loaded.strip() else None
    if hasattr(loaded, "content") or hasattr(loaded, "text"):
        try:
            html = response_text(loaded)
        except Exception:
            html = getattr(loaded, "text", "") or ""
        return make_soup(html) if html.strip() else None
    return None


def _origin_of(loaded) -> str:
    candidates = loaded if isinstance(loaded, tuple) else (loaded,)
    for item in candidates:
        if not isinstance(item, str):
            item = getattr(item, "url", "") or ""
        parsed = urlparse(str(item or ""))
        if parsed.scheme and parsed.netloc:
            return f"{parsed.scheme}://{parsed.netloc}"
    return ""


def _clamp_likes(value) -> int:
    match = _LIKE_RE.search(str(value if value is not None else ""))
    if not match:
        return 0
    return min(1_000_000, int(match.group(0)))


def non_negative_likes(value) -> int:
    """Like counts are never negative. A minus sign is a score, not a magnitude."""
    text = str(value if value is not None else "").strip()
    if text.startswith("-"):
        return 0
    return _clamp_likes(text)


def parse_post_ratings(payload, offset: int = 0, limit: int = 30) -> dict:
    """Map the ratings list the series Reviews tab loads from GET /api/posts/ratings."""
    if not isinstance(payload, dict) or "ratings" not in payload:
        return {"supported": False, "comments": [], "has_more": False}
    rows = payload.get("ratings")
    if not isinstance(rows, list):
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    for row in rows:
        if not isinstance(row, dict) or row.get("isHidden"):
            continue
        key = _KEY_SANITIZE_RE.sub("", str(row.get("id") or ""))[:80]
        text = _plain(str(row.get("content") or ""))
        if not key or not text:
            continue
        user = row.get("user") if isinstance(row.get("user"), dict) else {}
        author = _clean(str(user.get("name") or ""))
        parents.append({
            "key": key,
            "author": (author or "Reader")[:_MAX_AUTHOR],
            "text": text,
            "likes": non_negative_likes(row.get("votes")),
            "replies": [],
        })
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    try:
        total = int(payload.get("totalRatings") or 0)
        page = int(payload.get("page") or 1)
        size = int(payload.get("limit") or 0)
    except (TypeError, ValueError):
        total = page = size = 0
    if size > 0 and page * size < total:
        result["has_more"] = True
    return result


# Public key shipped in Disqus embed.js. It only reads threads the page already embeds.
_DISQUS_KEY = "E8Uh5l5fHZ6gD8U3KycjAIAk46f68Zw7C6eW8WSjZvCLXebZ7p0r1yrYDrLilk2F"
_DISQUS_FORUM_RE = tuple(
    re.compile(pattern, re.I)
    for pattern in (
        r'disqusShortname\\?"\s*:\s*\\?"([A-Za-z0-9_.-]+)',
        r"disqusShortname['\"]?\s*[:=]\s*['\"]([A-Za-z0-9_.-]+)",
        r"load_disqus\(\s*['\"]([A-Za-z0-9_.-]+)['\"]",
        r"https?:(?:\\?/\\?/|//)([A-Za-z0-9_.-]+)\.disqus\.com/(?:embed|count)\.js",
        r"NEXT_PUBLIC_DISQUS_SHORTNAME\\?\"\s*:\s*\\?\"([A-Za-z0-9_.-]+)",
    )
)


def _disqus_js_pattern(key: str):
    return re.compile(
        rf"""{re.escape(key)}\\?["']?\s*[:=]\s*\\?["']((?:\\.|[^"'\\])*)["']"""
    )


_DISQUS_JS_RES = {
    key: _disqus_js_pattern(key)
    for key in ("disqusIdentifier", "disqus_identifier", "disqusUrl", "disqus_url")
}


def _with_disqus(request, loaded, parsed, offset: int, limit: int) -> dict:
    """Read a Disqus thread when the series page embeds one and no first-party rows were found."""
    if parsed.get("comments"):
        return parsed
    target = disqus_target_from_html(_loaded_text(loaded))
    if target and not target.get("identifier") and not target.get("url"):
        page_url = str(getattr(loaded, "url", "") or "")
        if page_url.startswith("http"):
            target = dict(target)
            target["url"] = page_url.split("#")[0]
    if not target or not (target.get("identifier") or target.get("url")):
        return parsed
    try:
        fetched = fetch_disqus_comments(request, target, offset=offset, limit=limit)
    except Exception as exc:
        reraise_cloudflare(exc)
        return parsed
    if fetched.get("supported"):
        return fetched
    return parsed


def _disqus_js_string(html: str, key: str) -> str:
    """Read a JS string that may contain escaped slashes."""
    pattern = _DISQUS_JS_RES.get(key)
    if pattern is None:
        pattern = _disqus_js_pattern(key)
    match = pattern.search(html)
    if not match:
        return ""
    return match.group(1).replace("\\/", "/").replace('\\"', '"')


def disqus_target_from_html(html: str):
    """Return forum, identifier, and thread URL when the page shows a Disqus thread."""
    if not isinstance(html, str) or "disqus" not in html.lower():
        return None
    shows = any(marker in html for marker in (
        "disqus_thread",
        "disqus.com/embed.js",
        ".disqus.com/embed.js",
        "disqusIdentifier",
        "load_disqus(",
    ))
    if not shows:
        return None
    forum = ""
    for pattern in _DISQUS_FORUM_RE:
        match = pattern.search(html)
        if match:
            forum = match.group(1)
            break
    if not forum:
        return None
    identifier = _disqus_js_string(html, "disqusIdentifier") or _disqus_js_string(html, "disqus_identifier")
    page_url = _disqus_js_string(html, "disqusUrl") or _disqus_js_string(html, "disqus_url")
    if not page_url:
        quoted = re.search(r"""this\.page\.url\s*=\s*["']([^"']+)["']""", html)
        if quoted:
            page_url = quoted.group(1).strip()
    if not identifier:
        quoted = re.search(r"""this\.page\.identifier\s*=\s*["']([^"']+)["']""", html)
        if quoted:
            identifier = quoted.group(1).strip()
    if not page_url:
        url_match = re.search(r'data-disqus-url=["\']([^"\']+)', html)
        if url_match:
            page_url = url_match.group(1).replace("\\/", "/")
    if not identifier and not page_url:
        return {"forum": forum, "identifier": "", "url": ""}
    return {"forum": forum, "identifier": identifier, "url": page_url.split("#")[0]}


def fetch_disqus_comments(request, target, offset: int = 0, limit: int = 30) -> dict:
    """GET the public listPosts feed the Disqus widget already requests."""
    threads = []
    if target.get("identifier"):
        threads.append("ident:" + target["identifier"])
    if target.get("url"):
        threads.append("link:" + target["url"])
    last = None
    for thread in threads:
        payload = _disqus_json(request, target["forum"], thread)
        if not isinstance(payload, dict) or not isinstance(payload.get("response"), list):
            continue
        last = payload
        if payload["response"]:
            return parse_disqus_payload(payload, offset=offset, limit=limit)
    if isinstance(last, dict):
        return parse_disqus_payload(last, offset=offset, limit=limit)
    return {"supported": False, "comments": [], "has_more": False}


def parse_disqus_payload(payload, offset: int = 0, limit: int = 30) -> dict:
    """Map a Disqus threads/listPosts JSON body."""
    if not isinstance(payload, dict) or not isinstance(payload.get("response"), list):
        return {"supported": False, "comments": [], "has_more": False}
    if payload.get("code") not in (0, None):
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    loose = []
    by_key = {}
    for post in payload["response"]:
        if not isinstance(post, dict) or post.get("isDeleted") or post.get("isSpam"):
            continue
        key = _KEY_SANITIZE_RE.sub("", str(post.get("id") or ""))[:80]
        text = _plain(str(post.get("message") or post.get("raw_message") or ""))
        if not key or not text:
            continue
        author = post.get("author") if isinstance(post.get("author"), dict) else {}
        item = {
            "key": key,
            "author": (_clean(str(author.get("name") or author.get("username") or "")) or "Reader")[:_MAX_AUTHOR],
            "text": text,
            "likes": _clamp_likes(post.get("likes")),
            "replies": [],
        }
        parent = _KEY_SANITIZE_RE.sub("", str(post.get("parent") or ""))[:80]
        if parent and parent != key:
            loose.append((parent, item))
        else:
            parents.append(item)
            by_key[key] = item
    for parent_key, item in loose:
        parent = by_key.get(parent_key)
        if parent is None:
            parents.append(item)
            by_key[item["key"]] = item
        else:
            parent["replies"].append(item)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    cursor = payload.get("cursor") if isinstance(payload.get("cursor"), dict) else {}
    if cursor.get("hasNext"):
        result["has_more"] = True
    return result


def _disqus_json(request, forum, thread):
    url = "https://disqus.com/api/3.0/threads/listPosts.json"
    params = {
        "api_key": _DISQUS_KEY,
        "forum": forum,
        "thread": thread,
        "limit": "100",
    }
    headers = {"Referer": f"https://disqus.com/embed/comments/?base=default&f={forum}"}
    try:
        if request is None:
            response = requests.get(url, params=params, headers=headers, timeout=8)
        else:
            response = request("GET", url, params=params, headers=headers, timeout=8)
    except Exception as exc:
        reraise_cloudflare(exc)
        raise
    _raise_if_cloudflare(response)
    try:
        payload = response.json()
    except Exception:
        return None
    return payload if isinstance(payload, dict) else None


def _loaded_text(loaded) -> str:
    if loaded is None:
        return ""
    if isinstance(loaded, tuple):
        for item in loaded:
            text = _loaded_text(item)
            if text:
                return text
        return ""
    if isinstance(loaded, str):
        return loaded
    if hasattr(loaded, "select"):
        return str(loaded)
    if hasattr(loaded, "content") or hasattr(loaded, "text"):
        try:
            return response_text(loaded) or ""
        except Exception:
            return getattr(loaded, "text", "") or ""
    return ""
