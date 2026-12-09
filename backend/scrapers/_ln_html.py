"""Shared HTML light-novel parser.

Network access stays on BaseHttpScraper._get so SSRF checks are unchanged.
Chapter bodies are plain text. An empty comment list is a successful read.
A Cloudflare challenge raises and is not returned as an empty catalog.
"""

from __future__ import annotations

import re
from urllib.parse import parse_qsl, quote_plus, urlencode, urljoin, urlparse, urlunparse

from .cache import cached
from ._base import BaseHttpScraper
from ._cf import is_cloudflare_block
from ._comments import parse_series_comments
from ._errors import CloudflareBlockedError
from ._http import make_soup, response_text

_DENY_PARTS = frozenset({
    "genre", "genres", "tag", "tags", "category", "categories", "login", "register",
    "signup", "sign-in", "sign-up", "search", "contact", "dmca", "privacy", "terms",
    "about", "faq", "user", "users", "author", "authors", "bookmark", "bookmarks",
    "forum", "forums", "comment", "comments", "page", "cdn-cgi", "wp-content",
    "wp-admin", "wp-json", "feed", "rss", "sitemap", "ranking", "rank", "rankings",
    "disclaimer", "cookie", "cookies", "account", "settings", "api", "ajax",
    "contact-us", "about-us", "privacy-policy", "terms-of-service", "cookie-policy",
    "sitemap", "dmca", "browsetags", "browse-tags", "latest-updates",
    "javascript", "cdn", "static", "assets", "img", "images", "css", "js",
    "list", "lists", "tags", "updates", "sort", "browsetags",
    "status", "sort", "filter", "filters", "announcement", "announcements",
    "privacy-policy", "terms-of-service", "cookie-policy",
})

_LISTING_SLUGS = frozenset({
    "hot-novel", "latest-release-novel", "completed-novel", "most-popular",
    "latest", "popular", "hot", "completed", "ongoing", "ranking", "rankings",
    "genres", "genre", "novel", "novels", "books", "book", "stories", "story",
    "browse", "updates", "new", "top", "home", "index", "all", "list",
    "novel-list", "latest-novels", "hot-novels", "completed-novels",
    "most-popular-novels", "newest", "trending", "recommendations", "recommend",
    "latest-release", "most-viewed", "new-novels", "updated", "updates",
    "directory", "catalog", "catalogue", "library", "explore", "discover",
})

_PROSE_SELECTORS = (
    "#chr-content",
    "#chapter-content",
    "#chapter-container",
    "#chapter",
    ".chapter-content",
    ".chr-content",
    ".chr-c",
    ".chapter-c",
    ".chr-text",
    ".reading-content",
    ".reader-content",
    ".read-content",
    "#read-content",
    ".novel-content",
    "#novel-content",
    ".story-content",
    ".chapter-body",
    ".epcontent",
    ".entry-content",
    "article",
    "#content",
    ".text-left",
)

_JUNK_CLASS = re.compile(
    r"comment|breadcrumb|nav\b|footer|header|sidebar|share|social|related|"
    r"advert|adsby|recommend|pagination|chapter-nav|next-prev|login|signup",
    re.IGNORECASE,
)

_CHAPTER_TEXT = re.compile(r"chapter[-_/ ]?\d+", re.IGNORECASE)
_CHAPTER_LABEL = re.compile(r"^chapter\s+\d+\b", re.IGNORECASE)
_CHAPTER_FILE = re.compile(r"_\d{1,5}\.html?$", re.IGNORECASE)
_BAD_CARD = re.compile(
    r"privacy|cookie|terms of|contact us|about us|dmca|sitemap|log ?in|sign up|"
    r"premium|contest|quiz|top 100|trending|editor.?s picks|all rights reserved|"
    r"writing contest|monthly awards",
    re.IGNORECASE,
)
_CHROME_LINE = re.compile(
    r"^(next(?: chapter)?|previous(?: chapter)?|prev|home|login|sign in|"
    r"comments?|table of contents|read more|advertisement)$",
    re.IGNORECASE,
)
_PAGE_QUERY_KEYS = frozenset({"page", "paged", "pg", "p", "chapter_page", "list_page"})
_PAGE_PATH_PARTS = frozenset({"page", "pages", "catalog", "catalogue"})
_PAGE_EXT_RE = re.compile(r"\.(html?|php)$")
_CH_SHORT_RE = re.compile(r"/ch[-_]?\d+")
_C_NUM_RE = re.compile(r"/c\d{1,5}(?:/|$|\.)")
_TRAILING_NUM_RE = re.compile(r"/\d{1,5}(?:\.html?)?$")
_HAS_LETTER_RE = re.compile(r"[a-z]")
_CHAPTER_SUFFIX_RE = re.compile(r"\s+chapter\s+\d+.*$", re.IGNORECASE)
_FULL_SUFFIX_RE = re.compile(r"\s+full\s*[-:]\s*\d+\s+chapters?.*$", re.IGNORECASE)
_STAR_RATE_RE = re.compile(r"\bstar_rate\b", re.IGNORECASE)
_LEADING_STATUS_RE = re.compile(r"^(ongoing|completed|novel cover)\b[\s|:.-]*", re.IGNORECASE)
_WS_COLLAPSE_RE = re.compile(r"\s+")
_SLUG_SEP_RE = re.compile(r"[-_]+")
_TITLE_SPLIT_RE = re.compile(r"\s+[|\-–—]\s+")
_PAGE_DASH_RE = re.compile(r"page[-_](\d{1,5})")
_PAGE_DASH_ANY_RE = re.compile(r"page[-_]\d+")
_DIGITS_RE = re.compile(r"\d+")


def _junk(node) -> bool:
    if node is None:
        return False
    bits = " ".join([
        str(node.get("id") or ""),
        " ".join(node.get("class") or []),
        str(node.name or ""),
    ])
    return bool(_JUNK_CLASS.search(bits))


class HtmlLightNovelScraper(BaseHttpScraper):
    """One HTML light-novel site. Subclasses set SITE_TAG and BASE_URL."""

    SITE_TAG = ""
    BASE_URL = ""
    ADULT = False
    TIMEOUT = (4, 8)
    HOME_PATHS = (
        "/",
        "/latest",
        "/popular",
        "/browse",
        "/hot-novel",
        "/latest-release-novel",
    )
    MAX_HOME_FETCHES = 3
    SEARCH_TEMPLATES = (
        "/search?keyword={q}",
        "/search?q={q}",
        "/?s={q}",
        "/search/{q}",
    )
    MAX_SEARCH_FETCHES = 3
    # A series page usually lists the newest batch plus chapter 1. Later pages fill the middle.
    MAX_CHAPTER_LIST_PAGES = 60

    def _fetch(self, path: str):
        response = self._get(path)
        self._raise_if_cloudflare(response)
        if getattr(response, "status_code", 0) >= 400:
            response.raise_for_status()
        final = str(getattr(response, "url", "") or "")
        if final and not self._same_site(final):
            host = urlparse(final).hostname or final
            raise RuntimeError(f"redirected off site to {host}")
        return response

    def _soup(self, path: str):
        response = self._fetch(path)
        return make_soup(response_text(response))

    def _raise_if_cloudflare(self, response) -> None:
        try:
            blocked = is_cloudflare_block(response)
        except Exception:
            blocked = False
        if blocked:
            raise CloudflareBlockedError("Cloudflare blocked request")

    def _same_site(self, url: str) -> bool:
        host = (urlparse(url).hostname or "").lower().removeprefix("www.")
        base = (urlparse(self.domain or self.BASE_URL).hostname or "").lower().removeprefix("www.")
        if not host or not base:
            return False
        return host == base

    def _id_from_url(self, url: str) -> str:
        parsed = urlparse(url)
        path = parsed.path or "/"
        if len(path) > 1 and path.endswith("/"):
            path = path[:-1]
        ident = path.lstrip("/")
        if parsed.query:
            ident = f"{ident}?{parsed.query}"
        return ident[:1000]

    def _series_stem(self, series_id: str) -> str:
        path = (series_id or "").split("?", 1)[0].strip("/")
        parts = [part for part in path.split("/") if part]
        if not parts:
            return ""
        slug = parts[-1].lower()
        return _PAGE_EXT_RE.sub("", slug)

    def _is_chapter_path(self, path: str) -> bool:
        low = (path or "").lower()
        if any(token in low for token in ("/comment", "/review", "replytocom")):
            return False
        if _CHAPTER_TEXT.search(low):
            return True
        if _CH_SHORT_RE.search(low):
            return True
        if _C_NUM_RE.search(low):
            return True
        if _CHAPTER_FILE.search(low):
            return True
        return bool(_TRAILING_NUM_RE.search(low) and low.count("/") >= 2)

    def _is_series_path(self, path: str) -> bool:
        low = (path or "").lower()
        if not low or low == "/":
            return False
        if self._is_chapter_path(low):
            return False
        parts = [part for part in low.split("/") if part]
        if not parts or len(parts) > 3:
            return False
        for part in parts[:-1]:
            if part in _DENY_PARTS:
                return False
        slug = parts[-1]
        if slug.endswith((".jpg", ".jpeg", ".png", ".webp", ".gif", ".css", ".js", ".xml", ".json", ".ico")):
            return False
        stem = _PAGE_EXT_RE.sub("", slug)
        if stem in _LISTING_SLUGS or stem in _DENY_PARTS or stem.isdigit():
            return False
        if len(stem) < 3 or not _HAS_LETTER_RE.search(stem):
            return False
        return True

    def _link_title(self, anchor) -> str:
        title = self._clean_text(anchor.get_text(" "))
        if len(title) < 2:
            title = self._clean_text(anchor.get("title"))
        image = anchor.find("img")
        if len(title) < 2 and image is not None:
            title = self._clean_text(image.get("alt"))
        title = _CHAPTER_SUFFIX_RE.sub("", title).strip()
        title = _FULL_SUFFIX_RE.sub("", title).strip()
        title = _STAR_RATE_RE.sub(" ", title)
        title = _LEADING_STATUS_RE.sub("", title).strip(" |-")
        title = _WS_COLLAPSE_RE.sub(" ", title).strip()
        return title[:180]

    def _image_url(self, image) -> str:
        if image is None:
            return ""
        candidates = [
            image.get("data-src"),
            image.get("data-original"),
            image.get("data-lazy-src"),
            image.get("src"),
        ]
        srcset = (image.get("srcset") or image.get("data-srcset") or "").strip()
        if srcset:
            for part in srcset.split(","):
                token = part.strip().split(" ")[0].strip()
                if token:
                    candidates.append(token)
        for raw in candidates:
            value = self._clean_text(raw)
            if not value or value.startswith("data:"):
                continue
            return self._absolutize(value)
        return ""

    def _nearby_image(self, anchor) -> str:
        image = anchor.find("img")
        if image is not None:
            found = self._image_url(image)
            if found:
                return found
        parent = anchor.parent
        for _ in range(4):
            if parent is None:
                break
            image = parent.find("img")
            if image is not None:
                found = self._image_url(image)
                if found:
                    return found
            parent = parent.parent
        return ""

    def _iter_links(self, soup):
        for anchor in soup.select("a[href]"):
            href = (anchor.get("href") or "").strip()
            if not href or href.startswith(("javascript:", "mailto:", "#")):
                continue
            url = self._full_url(href)
            if not self._same_site(url):
                continue
            yield anchor, url
        for option in soup.select("option[value]"):
            href = (option.get("value") or "").strip()
            if not href or href.startswith(("javascript:", "#")):
                continue
            url = self._full_url(href)
            if not self._same_site(url):
                continue
            yield option, url

    def _cards_from_soup(self, soup) -> list[dict]:
        found = []
        seen = set()
        for node, url in self._iter_links(soup):
            path = urlparse(url).path or ""
            if not self._is_series_path(path):
                continue
            ident = self._id_from_url(url)
            if not ident or ident in seen:
                continue
            title = self._link_title(node)
            if len(title) < 2 or _CHAPTER_LABEL.match(title) or _BAD_CARD.search(title):
                continue
            if _BAD_CARD.search(ident):
                continue
            seen.add(ident)
            found.append({
                "id": ident,
                "title": title,
                "image": self._nearby_image(node) if getattr(node, "name", "") == "a" else "",
            })
        found.sort(key=lambda card: (
            0 if card.get("image") else 1,
            0 if "-" in card["id"] or "_" in card["id"] else 1,
            -len(card["title"]),
        ))
        return found[:24]

    def _meta_content(self, soup, **attrs) -> str:
        node = soup.find("meta", attrs=attrs)
        if node is None:
            return ""
        return self._clean_text(node.get("content"))

    def _synopsis(self, soup) -> str:
        candidates = [
            self._meta_content(soup, property="og:description"),
            self._meta_content(soup, name="description"),
            self._meta_content(soup, itemprop="description"),
        ]
        for selector in (
            ".desc-text",
            ".desc",
            ".description",
            ".summary",
            ".synopsis",
            "#tab-description",
            "[itemprop=description]",
        ):
            node = soup.select_one(selector)
            if node is not None and not _junk(node):
                candidates.append(self._clean_text(node.get_text(" ")))
        usable = [item for item in candidates if len(item) >= 40]
        if not usable:
            return ""
        usable.sort(key=lambda item: (0 if len(item) <= 2500 else 1, -len(item)))
        return usable[0][:4000]

    def _cover(self, soup) -> str:
        for content in (
            self._meta_content(soup, property="og:image"),
            self._meta_content(soup, name="twitter:image"),
            self._meta_content(soup, property="og:image:url"),
        ):
            if content and not content.startswith("data:"):
                return self._absolutize(content)
        for selector in (
            ".book img",
            ".cover img",
            ".series-cover img",
            ".novel-cover img",
            "img.cover",
            ".thumb img",
            ".poster img",
        ):
            image = soup.select_one(selector)
            found = self._image_url(image)
            if found:
                return found
        return ""

    def _title(self, soup, fallback: str) -> str:
        title = self._meta_content(soup, property="og:title")
        if len(title) < 2:
            heading = soup.find("h1")
            title = self._clean_text(heading.get_text(" ")) if heading is not None else ""
        if len(title) < 2:
            title = fallback
        title = _TITLE_SPLIT_RE.split(title, maxsplit=1)[0].strip()
        return title[:180] or fallback[:180]

    def _chapter_name(self, node, ident: str) -> str:
        name = self._clean_text(node.get_text(" "))
        if len(name) < 2:
            name = self._clean_text(node.get("title"))
        if len(name) < 2:
            slug = ident.split("/")[-1].split("?")[0]
            slug = _PAGE_EXT_RE.sub("", slug)
            name = _SLUG_SEP_RE.sub(" ", slug).strip().title()
        return (name or "Chapter")[:180]

    def _chapters_from_soup(self, soup, series_id: str) -> list[dict]:
        stem = self._series_stem(series_id)
        chapters = []
        seen = set()
        for node, url in self._iter_links(soup):
            path = urlparse(url).path or ""
            if not self._is_chapter_path(path):
                continue
            if stem and stem not in path.lower() and stem not in (urlparse(url).query or "").lower():
                continue
            ident = self._id_from_url(url)
            if not ident or ident in seen:
                continue
            seen.add(ident)
            chapters.append({"id": ident, "name": self._chapter_name(node, ident)})
        return chapters

    def _chapter_index_url(self, soup) -> str:
        for anchor, url in self._iter_links(soup):
            if getattr(anchor, "name", "") != "a":
                continue
            label = self._clean_text(anchor.get_text(" ")).lower()
            if label in {"chapter list", "table of contents", "all chapters", "chapters"}:
                return url
        return ""

    def _fetch_path(self, url: str) -> str:
        parsed = urlparse(url)
        path = parsed.path or "/"
        if not path.startswith("/"):
            path = "/" + path
        if parsed.query:
            return f"{path}?{parsed.query}"
        return path

    def _series_document_url(self, series_id: str) -> str:
        ident = (series_id or "").split("?", 1)[0].strip("/")
        return self._full_url("/" + ident)

    def _is_same_series_list(self, url: str, series_id: str) -> bool:
        """Chapter-list pagination for this series. Genre listings and chapter bodies are not pages."""
        if not self._same_site(url):
            return False
        parsed = urlparse(url)
        path = (parsed.path or "").lower()
        if self._is_chapter_path(path):
            return False
        stem = self._series_stem(series_id)
        if not stem:
            return False
        query = (parsed.query or "").lower()
        if stem not in path and stem not in query:
            return False
        parts = [_PAGE_EXT_RE.sub("", part) for part in path.split("/") if part]
        for part in parts:
            if part in _PAGE_PATH_PARTS:
                continue
            if part in _DENY_PARTS or part in _LISTING_SLUGS:
                return False
        return True

    def _list_page_number(self, url: str, label: str) -> int | None:
        parsed = urlparse(url)
        for key, value in parse_qsl(parsed.query, keep_blank_values=False):
            if key.lower() in _PAGE_QUERY_KEYS and str(value).isdigit():
                number = int(value)
                if 2 <= number <= 5000:
                    return number
        parts = [part for part in (parsed.path or "").split("/") if part]
        for index, part in enumerate(parts):
            bare = _PAGE_EXT_RE.sub("", part.lower())
            match = _PAGE_DASH_RE.fullmatch(bare)
            if match:
                number = int(match.group(1))
                if 2 <= number <= 5000:
                    return number
            if bare in _PAGE_PATH_PARTS and index + 1 < len(parts):
                nxt = _PAGE_EXT_RE.sub("", parts[index + 1].lower())
                if nxt.isdigit():
                    number = int(nxt)
                    if 2 <= number <= 5000:
                        return number
        text = (label or "").strip().lower()
        if text in {"next", "older", "more", "»", "›", ">>", "››", ">"}:
            return -1
        return None

    def _rewrite_list_page(self, url: str, page: int) -> str:
        parsed = urlparse(url)
        pairs = parse_qsl(parsed.query, keep_blank_values=True)
        replaced = False
        rewritten = []
        for key, value in pairs:
            if not replaced and key.lower() in _PAGE_QUERY_KEYS:
                rewritten.append((key, str(page)))
                replaced = True
            else:
                rewritten.append((key, value))
        path = parsed.path or ""
        if not replaced:
            parts = path.split("/")
            for index, part in enumerate(parts):
                bare = _PAGE_EXT_RE.sub("", part.lower())
                if _PAGE_DASH_ANY_RE.fullmatch(bare):
                    parts[index] = _DIGITS_RE.sub(str(page), part, count=1)
                    replaced = True
                    break
                if bare in _PAGE_PATH_PARTS and index + 1 < len(parts):
                    nxt = _PAGE_EXT_RE.sub("", parts[index + 1])
                    if nxt.isdigit():
                        suffix = ".html" if parts[index + 1].lower().endswith((".html", ".htm")) else ""
                        if parts[index + 1].lower().endswith(".php"):
                            suffix = ".php"
                        parts[index + 1] = f"{page}{suffix}"
                        replaced = True
                        break
            path = "/".join(parts)
        if not replaced:
            return ""
        return urlunparse(parsed._replace(path=path, query=urlencode(rewritten), fragment=""))

    def _chapter_page_targets(self, soup, series_id: str) -> list[str]:
        series_url = self._series_document_url(series_id)
        found = []
        seen = set()
        templates = []
        highest = 1
        extra_cap = max(1, int(self.MAX_CHAPTER_LIST_PAGES or 1))
        max_page = extra_cap + 1
        for node in list(soup.select("a[href]")) + list(soup.select("option[value]")):
            raw = (node.get("href") or node.get("value") or "").strip()
            if not raw or raw.startswith(("javascript:", "mailto:", "#")):
                continue
            url = urljoin(series_url, raw)
            if not self._is_same_series_list(url, series_id):
                continue
            number = self._list_page_number(url, self._clean_text(node.get_text(" ")))
            if number is None:
                continue
            fetch = self._fetch_path(url)
            if number > 1:
                templates.append(url)
                if number > highest:
                    highest = number
            # Page 1 is already loaded. A numbered link past the extra-fetch cap is only a template.
            if number > max_page:
                continue
            if fetch not in seen:
                seen.add(fetch)
                found.append(fetch)
        if templates and highest > 2:
            highest = min(highest, max_page)
            template = templates[-1]
            for page in range(2, highest + 1):
                rewritten = self._rewrite_list_page(template, page)
                if not rewritten or not self._is_same_series_list(rewritten, series_id):
                    continue
                fetch = self._fetch_path(rewritten)
                if fetch in seen:
                    continue
                seen.add(fetch)
                found.append(fetch)
        return found[:extra_cap]

    def _merge_chapters(self, chapters: list[dict], seen: set, soup, series_id: str) -> None:
        for chapter in self._chapters_from_soup(soup, series_id):
            ident = chapter.get("id") or ""
            if not ident or ident in seen:
                continue
            seen.add(ident)
            chapters.append(chapter)

    def _walk_chapter_pages(self, soup, series_id: str, chapters: list[dict]) -> list[dict]:
        seen_ids = {chapter["id"] for chapter in chapters if chapter.get("id")}
        seen_fetches = {self._fetch_path(self._series_document_url(series_id))}
        sources = soup if isinstance(soup, (list, tuple)) else [soup]
        queue = []
        for source in sources:
            for target in self._chapter_page_targets(source, series_id):
                if target not in queue:
                    queue.append(target)
        fetches = 0
        while queue and fetches < self.MAX_CHAPTER_LIST_PAGES:
            fetch = queue.pop(0)
            if not fetch or fetch in seen_fetches:
                continue
            seen_fetches.add(fetch)
            fetches += 1
            try:
                page = self._soup(fetch)
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
            self._merge_chapters(chapters, seen_ids, page, series_id)
            for nxt in self._chapter_page_targets(page, series_id):
                if nxt not in seen_fetches and nxt not in queue:
                    queue.append(nxt)
        return chapters

    def _node_prose(self, node) -> str:
        for br in node.find_all("br"):
            br.replace_with("\n")
        paragraphs = []
        for paragraph in node.find_all("p"):
            if _junk(paragraph):
                continue
            text = self._clean_text(paragraph.get_text(" "))
            if len(text) < 40 or _CHROME_LINE.match(text):
                continue
            paragraphs.append(text)
        if len(paragraphs) >= 2:
            return "\n\n".join(paragraphs)
        lines = []
        for line in node.get_text("\n").splitlines():
            text = self._clean_text(line)
            if len(text) < 40 or _CHROME_LINE.match(text):
                continue
            lines.append(text)
        return "\n\n".join(lines)

    def _prose(self, soup) -> str:
        for tag in soup.select("script, style, noscript, iframe, svg, form"):
            tag.decompose()
        best = ""
        seen = set()

        def consider(node) -> None:
            nonlocal best
            if node is None or _junk(node) or node.name in {"body", "html"}:
                return
            identity = id(node)
            if identity in seen:
                return
            seen.add(identity)
            text = self._node_prose(node)
            if len(text) > len(best):
                best = text

        for selector in _PROSE_SELECTORS:
            for node in soup.select(selector):
                consider(node)
                if len(best) >= 4000:
                    return best[:500_000]
        if len(best) < 700:
            for node in soup.find_all(["article", "div", "section"], limit=250):
                consider(node)
                if len(best) >= 4000:
                    break
        return best[:500_000]

    def _comments(self, soup, limit: int) -> list[dict]:
        # Reuse the shared parser for WordPress/wpDiscuz lists so top-level
        # comments and replies retain their ids, likes, and bounded ordering.
        parsed = parse_series_comments(soup, offset=0, limit=limit)
        if parsed.get("supported") and parsed.get("comments"):
            return parsed["comments"]

        comments = []
        for node in soup.select(
            ".comment-item, li.comment, .comment, .wpd-comment, .review-item, .cmt-item"
        ):
            if _junk(node) and "comment" not in " ".join(node.get("class") or []).lower():
                continue
            text_node = node.select_one(".comment-content, .comment-text, .cmt-content, p")
            text = self._clean_text((text_node or node).get_text(" "))
            if len(text) < 2:
                continue
            author_node = node.select_one(".author, .comment-author, .name, .user")
            author = self._clean_text(author_node.get_text(" ")) if author_node is not None else ""
            comments.append({
                "key": str(len(comments) + 1),
                "parent_key": "",
                "author": (author or "Reader")[:80],
                "text": text[:500],
                "likes": 0,
            })
            if len(comments) >= limit:
                break
        return comments

    @cached(ttl_seconds=600)
    def get_home_page_sections(self):
        cards = []
        fetches = 0
        for path in self.HOME_PATHS:
            fetches += 1
            try:
                soup = self._soup(path)
            except CloudflareBlockedError:
                raise
            except Exception:
                if fetches >= self.MAX_HOME_FETCHES:
                    break
                continue
            cards = self._cards_from_soup(soup)
            if len(cards) >= 4 or fetches >= self.MAX_HOME_FETCHES:
                break
        return {
            "updated": cards[:24],
            "popular": cards[:12],
            "featured": cards[:8],
        }

    @cached(ttl_seconds=600)
    def search_manga(self, query: str):
        text = self._clean_text(query)
        if len(text) < 2:
            return []
        encoded = quote_plus(text)
        cards = []
        fetches = 0
        for template in self.SEARCH_TEMPLATES:
            fetches += 1
            try:
                soup = self._soup(template.format(q=encoded))
            except CloudflareBlockedError:
                raise
            except Exception:
                if fetches >= self.MAX_SEARCH_FETCHES:
                    break
                continue
            cards = self._cards_from_soup(soup)
            if cards or fetches >= self.MAX_SEARCH_FETCHES:
                break
        return cards

    @cached(ttl_seconds=3600)
    def get_manga_details(self, manga_id: str):
        ident = (manga_id or "").strip().lstrip("/")
        soup = self._soup("/" + ident)
        title = self._title(soup, self._series_stem(ident).replace("-", " ").title())
        return {
            "id": ident,
            "title": title,
            "description": self._synopsis(soup),
            "image": self._cover(soup),
        }

    @cached(ttl_seconds=3600)
    def get_chapters(self, manga_id: str):
        ident = (manga_id or "").strip().lstrip("/")
        soup = self._soup("/" + ident)
        chapters = self._chapters_from_soup(soup, ident)
        lists = [soup]
        index_url = self._chapter_index_url(soup)
        if index_url and self._fetch_path(index_url) != self._fetch_path(self._series_document_url(ident)):
            try:
                extra = self._soup(index_url)
            except CloudflareBlockedError:
                raise
            except Exception:
                extra = None
            if extra is not None:
                if chapters:
                    seen = {chapter["id"] for chapter in chapters if chapter.get("id")}
                    self._merge_chapters(chapters, seen, extra, ident)
                else:
                    chapters = self._chapters_from_soup(extra, ident)
                lists.append(extra)
                soup = extra
        if chapters:
            chapters = self._walk_chapter_pages(lists, ident, chapters)
        if not chapters:
            prose = self._prose(soup)
            if len(prose) >= 700:
                chapters = [{"id": ident, "name": "Chapter 1"}]
        return chapters

    @cached(ttl_seconds=3600)
    def get_chapter_details(self, manga_id: str, chapter_id: str):
        chapter = (chapter_id or "").strip().lstrip("/")
        soup = self._soup("/" + chapter if not chapter.startswith("http") else chapter)
        prose = self._prose(soup)
        return {
            "id": chapter,
            "mangaId": (manga_id or "").strip().lstrip("/"),
            "pages": [],
            "text": prose,
        }

    def get_series_comments(self, manga_id, offset=0, limit=30):
        ident = (manga_id or "").strip().lstrip("/")
        soup = self._soup("/" + ident)
        try:
            keep = max(1, min(30, int(limit or 30)))
        except (TypeError, ValueError):
            keep = 30
        try:
            start = max(0, int(offset or 0))
        except (TypeError, ValueError):
            start = 0
        comments = self._comments(soup, start + keep)
        page = comments[start:start + keep]
        return {
            "supported": True,
            "comments": page,
            "has_more": len(comments) > start + keep,
        }
