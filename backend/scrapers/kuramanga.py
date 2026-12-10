import json
import re
from urllib.parse import quote_plus, urlparse

from .cache import cached
from ._base import BaseHttpScraper


class KuraManga(BaseHttpScraper):
    SITE_TAG = "kuramanga"
    BASE_URL = "https://kuramanga.com"
    _SKIP = {
        "search", "login", "register", "about", "contact", "privacy", "dmca",
        "genres", "genre", "page", "assets", "favicon.ico",
    }
    _SLUG_RE = re.compile(r"[a-z0-9][a-z0-9-]{1,80}")
    _WS_RE = re.compile(r"\s+")
    _LD_JSON_RE = re.compile(r'<script type="application/ld\+json">(.*?)</script>', re.I | re.S)
    _DIGIT_RE = re.compile(r"\d")
    _IMG_EXT_RE = re.compile(r"\.(?:jpg|jpeg|png|webp)(?:\?|$)")

    def _slug(self, href):
        path = (urlparse(href or "").path or "").strip("/")
        if not path or "/" in path:
            return ""
        slug = path.split("?")[0].strip().lower()
        if not slug or slug in self._SKIP or slug.startswith("page"):
            return ""
        if not self._SLUG_RE.fullmatch(slug):
            return ""
        return slug

    def _cards_from_html(self, html):
        cards = []
        seen = set()

        def add(slug, title, image=""):
            slug = (slug or "").strip().strip("/").lower()
            if not slug or slug in seen or slug in self._SKIP:
                return
            title = self._WS_RE.sub(" ", title or "").strip()
            if not title:
                title = slug.replace("-", " ").title()
            if len(title) < 2:
                return
            seen.add(slug)
            cards.append({
                "id": slug,
                "mangaId": slug,
                "title": title,
                "image": self._absolutize(image),
            })

        for block in self._LD_JSON_RE.findall(html or ""):
            try:
                payload = json.loads(block)
            except Exception:
                continue
            nodes = payload if isinstance(payload, list) else [payload]
            for node in nodes:
                if not isinstance(node, dict):
                    continue
                elements = node.get("itemListElement") or []
                if isinstance(elements, dict):
                    elements = [elements]
                for element in elements:
                    if not isinstance(element, dict):
                        continue
                    slug = self._slug(str(element.get("url") or ""))
                    add(slug, str(element.get("name") or ""))

        soup_cards = []
        try:
            from ._http import make_soup
            soup = make_soup(html or "")
            for anchor in soup.select("a[href]"):
                slug = self._slug(anchor.get("href") or "")
                if not slug:
                    continue
                title = anchor.get_text(" ", strip=True)
                img = anchor.select_one("img")
                image = ""
                if img is not None:
                    image = img.get("src") or ""
                    if not title:
                        title = img.get("alt") or ""
                soup_cards.append((slug, title, image))
        except Exception:
            soup_cards = []
        for slug, title, image in soup_cards:
            add(slug, title, image)
        return cards[:40]

    def _get_html(self, path):
        resp = self._get(path)
        resp.raise_for_status()
        return resp.text or ""

    @cached("kuramanga_home_v1", ttl_seconds=7200)
    def get_home_page_sections(self):
        try:
            cards = self._cards_from_html(self._get_html("/"))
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
            cards = self._cards_from_html(self._get_html(f"/search?q={quote_plus(q)}"))
        except Exception:
            return []
        tokens = [part for part in re.sub(r"[^a-z0-9]+", " ", q.lower()).split() if part]
        haystacks = [f"{card['title']} {card['id']}".lower() for card in cards]
        matched = [
            card for card, hay in zip(cards, haystacks)
            if any(token in hay for token in tokens)
        ]
        return (matched or cards)[:30]

    def get_manga_details(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        details = {"id": slug, "title": slug.replace("-", " ").title(), "image": "", "description": ""}
        try:
            soup = self._get_soup(f"/{slug}")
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
            soup = self._get_soup(f"/{slug}")
            for anchor in soup.select("a[href]"):
                path = (urlparse(anchor.get("href") or "").path or "").strip("/")
                if not path.startswith(f"{slug}/"):
                    continue
                chapter_id = path.split("/", 1)[-1]
                if not chapter_id or chapter_id in seen:
                    continue
                if not self._DIGIT_RE.search(chapter_id):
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
        try:
            soup = self._get_soup(f"/{slug}/{chapter}")
            reader = soup.select_one("#chapterImages, .chapter-images")
            imgs = reader.select("img") if reader is not None else soup.select("img")
            seen = set()
            for img in imgs:
                src = (img.get("data-src") or img.get("src") or "").strip()
                low = src.lower()
                if not src or "logo" in low or "avatar" in low or "favicon" in low:
                    continue
                if not self._IMG_EXT_RE.search(low):
                    continue
                full = self._absolutize(src)
                if full and full not in seen:
                    seen.add(full)
                    pages.append(full)
        except Exception:
            pass
        return {"id": chapter, "mangaId": slug, "pages": pages}


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare, _with_disqus, comments_from_html
        from ._errors import CloudflareBlockedError
        from ._http import response_text

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            response = self._get(f"/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(response)
        html = response_text(response)
        manga_num = _kura_manga_num(html)
        if not manga_num:
            parsed = comments_from_html(html, offset=offset, limit=limit)
            return _with_disqus(
                lambda method, url, **kwargs: self._get(url, **kwargs),
                response,
                parsed,
                offset,
                limit,
            )
        try:
            script = self._get("/assets/js/supabase.js")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(script)
        host, key = _kura_supabase_client(response_text(script))
        if not host or not key:
            return {"supported": False, "comments": [], "has_more": False}
        return _kura_comment_feed(self._get, host, key, manga_num, offset=offset, limit=limit)


_KEY_CLEAN_RE = re.compile(r"[^A-Za-z0-9_-]")


_KURA_PARENT_SELECT = (
    "id,content,profiles!comments_user_profile_fkey(username),"
    "replies:comments(count),vote_summary:comment_vote_summary(upvotes,downvotes)"
)
_KURA_REPLY_SELECT = (
    "id,parent_id,content,profiles!comments_user_profile_fkey(username),"
    "vote_summary:comment_vote_summary(upvotes,downvotes)"
)


def _kura_manga_num(html: str) -> str:
    match = re.search(r"""data-manga-id=["'](\d+)""", html or "")
    return match.group(1) if match else ""


def _kura_supabase_client(script: str):
    """Read the public project URL and publishable key from the site script."""
    if not isinstance(script, str):
        return "", ""
    host_match = re.search(r"https://([a-z0-9]+)\.supabase\.co", script)
    key_match = re.search(r'"(sb_[A-Za-z0-9_\-]{20,}|eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+)"', script)
    if not host_match or not key_match:
        return "", ""
    return f"https://{host_match.group(1)}.supabase.co", key_match.group(1)


def _kura_comment_feed(get, host: str, key: str, manga_num: str, offset: int = 0, limit: int = 30) -> dict:
    from ._comments import pack_comment_threads, _raise_if_cloudflare
    from ._errors import CloudflareBlockedError

    headers = {"apikey": key, "Authorization": "Bearer " + key, "Accept": "application/json"}
    try:
        response = get(
            host + "/rest/v1/comments",
            params={
                "select": _KURA_PARENT_SELECT,
                "manga_id": "eq." + manga_num,
                "parent_id": "is.null",
                "chapter_id": "is.null",
                "order": "created_at.desc",
                "limit": "120",
            },
            headers=headers,
        )
    except CloudflareBlockedError:
        raise
    except Exception:
        return {"supported": False, "comments": [], "has_more": False}
    _raise_if_cloudflare(response)
    try:
        payload = response.json()
    except Exception:
        return {"supported": False, "comments": [], "has_more": False}
    if not isinstance(payload, list):
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    for row in payload:
        parsed = _kura_row(row)
        if parsed:
            parents.append(parsed)
    _kura_attach_replies(get, host, headers, manga_num, parents, offset=offset, limit=limit)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    if len(payload) >= 120:
        result["has_more"] = True
    return result


def _kura_attach_replies(get, host, headers, manga_num, parents, offset: int = 0, limit: int = 30) -> None:
    from ._comments import _raise_if_cloudflare
    from ._errors import CloudflareBlockedError

    offset = max(0, int(offset or 0))
    limit = min(30, max(1, int(limit or 30)))
    ranked = sorted(parents, key=lambda item: (-int(item["likes"]), item["key"]))
    wanted = [item["key"] for item in ranked[offset:offset + limit] if item.get("reply_count")]
    by_key = {item["key"]: item for item in parents}
    if not wanted:
        return
    try:
        response = get(
            host + "/rest/v1/comments",
            params={
                "select": _KURA_REPLY_SELECT,
                "manga_id": "eq." + manga_num,
                "parent_id": "in.(" + ",".join(wanted) + ")",
                "chapter_id": "is.null",
                "order": "created_at.asc",
                "limit": "300",
            },
            headers=headers,
        )
    except CloudflareBlockedError:
        raise
    except Exception:
        return
    _raise_if_cloudflare(response)
    try:
        payload = response.json()
    except Exception:
        return
    if not isinstance(payload, list):
        return
    for row in payload:
        if not isinstance(row, dict):
            continue
        parent_key = _KEY_CLEAN_RE.sub("", str(row.get("parent_id") or ""))[:80]
        parent = by_key.get(parent_key)
        reply = _kura_row(row)
        if parent is not None and reply:
            parent["replies"].append(reply)


def _kura_row(row) -> dict | None:
    from ._comments import _KEY_OK_RE, _clean, _plain

    if not isinstance(row, dict):
        return None
    key = _KEY_CLEAN_RE.sub("", str(row.get("id") or ""))[:80]
    text = _plain(str(row.get("content") or ""))
    if not key or not text or not _KEY_OK_RE.fullmatch(key):
        return None
    return {
        "key": key,
        "author": _kura_username(row),
        "text": text,
        "likes": _kura_upvotes(row),
        "replies": [],
        "reply_count": _kura_reply_count(row),
    }


def _kura_username(row) -> str:
    from ._comments import _clean

    profile = row.get("profiles")
    if isinstance(profile, list):
        profile = profile[0] if profile else {}
    if not isinstance(profile, dict):
        return "Reader"
    return (_clean(str(profile.get("username") or "")) or "Reader")[:80]


def _kura_upvotes(row) -> int:
    summary = row.get("vote_summary")
    if isinstance(summary, list):
        summary = summary[0] if summary else {}
    if not isinstance(summary, dict):
        return 0
    try:
        number = int(summary.get("upvotes") or 0)
    except (TypeError, ValueError):
        return 0
    if number < 0:
        return 0
    return min(1_000_000, number)


def _kura_reply_count(row) -> int:
    replies = row.get("replies")
    if isinstance(replies, list):
        replies = replies[0] if replies else {}
    if not isinstance(replies, dict):
        return 0
    try:
        return max(0, int(replies.get("count") or 0))
    except (TypeError, ValueError):
        return 0


SCRAPER_CLASS = KuraManga
