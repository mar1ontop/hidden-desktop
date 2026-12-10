import json
import re
from urllib.parse import quote, urljoin, urlparse

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import make_soup
from ._genres import append_marker, first_nonempty, from_ld_json


_BBATO_EMPTY = "There are no comments yet. Be the first to comment!"
_WS_RE = re.compile(r"\s+")
_COMMENT_ID_RE = re.compile(r"comment-([A-Za-z0-9_-]{1,80})")
_COMMENT_KEY_CLEAN_RE = re.compile(r"[^A-Za-z0-9_-]")
_MANGA_SLUG_RE = re.compile(r"/manga/([^/?#]+)", re.I)
_READ_CHAPTER_RE = re.compile(r"/read/[^/]+/(chapter-[^/?#]+)", re.I)
_PAGE_NUM_RE = re.compile(r"/(\d+)\.(?:webp|jpg|jpeg|png)(?:\?|$)", re.I)
_GENERIC_CARD_TITLES = frozenset({
    "manga", "manhua", "manhwa", "webtoon", "comic", "comics", "adult", "raw",
})
_NAV_CLASS_RE = re.compile(r"nav|menu|dropdown|header|footer", re.I)


def parse_bbato_comments(payload, offset=0, limit=30):
    from ._comments import _clamp_likes, _plain, pack_comment_threads

    html, status = _bbato_parts(payload)
    unsupported = {"supported": False, "comments": [], "has_more": False}
    if html is None or status not in (None, "", "success"):
        return unsupported
    soup = make_soup(html)
    items = []
    for li in soup.select("li[id^=comment-]"):
        if li.find_parent("li", id=re.compile(r"^comment-")) is not None:
            continue
        items.append(li)
    if not items:
        muted = soup.find("p", class_="text-muted")
        empty_text = _WS_RE.sub(" ", muted.get_text(" ", strip=True) if muted is not None else "").strip()
        has_rows = soup.select_one("#main-comments-list li, ul.comments-list li, [id^=comment-]") is not None
        if empty_text == _BBATO_EMPTY and not has_rows:
            return {"supported": True, "comments": [], "has_more": False}
        return unsupported
    parents = []
    for li in items:
        parsed = _bbato_item(li, _plain, _clamp_likes)
        if parsed:
            parents.append(parsed)
    if not parents:
        return unsupported
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    if soup.select_one("#load-more-comments-btn") is not None:
        result["has_more"] = True
    count_node = soup.select_one(".comments-count")
    if count_node is not None:
        count_match = re.search(r"\d+", count_node.get_text(" ", strip=True) or "")
        if count_match:
            total = int(count_match.group(0))
            returned = sum(1 for row in result["comments"] if not row.get("parent_key"))
            if total > len(items) or total > returned:
                result["has_more"] = True
    return result


def _bbato_parts(payload):
    if isinstance(payload, dict):
        status = str(payload.get("status") or "")
        html = payload.get("html") if isinstance(payload.get("html"), str) else ""
        return html, status
    if isinstance(payload, str):
        text = payload.strip()
        if text.startswith("{"):
            try:
                data = json.loads(text)
            except Exception:
                return None, None
            if isinstance(data, dict):
                return _bbato_parts(data)
        if any(token in text for token in ("comment-", "text-muted", "comments-list")):
            return text, None
    return None, None


def _bbato_item(li, plain, clamp_likes):
    match = _COMMENT_ID_RE.search(str(li.get("id") or ""))
    if not match:
        return None
    key = _COMMENT_KEY_CLEAN_RE.sub("", match.group(1))[:80]
    content = None
    for node in li.select("[class*='comment-content-']"):
        if node.find_parent("li") is not li:
            continue
        content = node
        break
    text = plain(content.decode_contents() if content is not None else "")
    if not key or not text:
        return None
    author = "Reader"
    for heading in li.select("h5"):
        if heading.find_parent("li") is not li:
            continue
        for small in list(heading.find_all("small")):
            small.extract()
        author = plain(heading.get_text(" ", strip=True)) or "Reader"
        break
    likes = 0
    for actions in li.select("[class*='comment-actions']"):
        if actions.find_parent("li") is not li:
            continue
        raw = actions.get_text(" ", strip=True)
        if raw and re.search(r"-\d", raw) and not re.search(r"(?<!-)\d", raw):
            likes = 0
        else:
            likes = clamp_likes(raw)
        break
    replies = []
    for child in li.select("li[id^=comment-]"):
        if child.find_parent("li") is not li:
            continue
        parsed = _bbato_item(child, plain, clamp_likes)
        if parsed:
            replies.append(parsed)
    return {
        "key": key,
        "author": author[:80],
        "text": text,
        "likes": likes,
        "replies": replies,
    }


class Bbato:

    SITE_TAG = "bbato"
    COVER_CDN = "https://cdn5.sags2mobile.com/thumb"

    def __init__(self):
        self.base_url = "https://bato1.co.uk"
        self.domain = self.base_url
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.base_url}/",
        )
        self._sessions = [self.session]

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _get_soup(self, url):
        resp = self._request("GET", url)
        resp.raise_for_status()
        return make_soup(resp.text)

    def _normalize_image(self, src: str) -> str:
        src = (src or "").strip()
        if not src or src.startswith("data:image"):
            return ""
        if src.startswith("//"):
            src = "https:" + src
        elif src.startswith("/"):
            src = urljoin(self.base_url + "/", src.lstrip("/"))
        return src

    def _cover_url(self, slug: str) -> str:
        slug = (slug or "").strip().strip("/")
        if not slug:
            return ""
        return f"{self.COVER_CDN}/{slug}.webp"

    def _slug_from_href(self, href: str) -> str:
        href = (href or "").strip()
        match = _MANGA_SLUG_RE.search(href)
        return match.group(1) if match else ""

    def _chapter_id_from_href(self, href: str) -> str:
        href = (href or "").strip()
        match = _READ_CHAPTER_RE.search(href)
        return match.group(1) if match else ""

    def _clean_chapter_name(self, text: str, chapter_id: str) -> str:
        name = _WS_RE.sub(" ", (text or "").strip())
        if ":" in name:
            name = name.split(":", 1)[0].strip()
        if not name:
            name = chapter_id.replace("-", " ").title()
        return name

    def _card_from_link(self, anchor, seen: set):
        href = (anchor.get("href") or "").strip()
        slug = self._slug_from_href(href)
        if not slug or slug in seen:
            return None
        seen.add(slug)

        img = anchor.select_one("img")
        alt = (img.get("alt") or "").strip() if img is not None else ""

        def _usable(value):
            text = _WS_RE.sub(" ", (value or "").strip())
            if not text or text.lower() in _GENERIC_CARD_TITLES:
                return ""
            return text

        title = (
            _usable(anchor.get("title"))
            or _usable(anchor.get_text(strip=True))
            or _usable(alt)
            or slug.replace("-", " ").title()
        )
        image = self._cover_url(slug)
        if img is not None:
            image = self._normalize_image(
                img.get("data-src") or img.get("src") or image
            ) or image

        return {"id": slug, "mangaId": slug, "title": title, "image": image}

    def _extract_cards(self, soup, limit=40):
        cards = []
        seen = set()
        for anchor in soup.select("a[href*='/manga/']"):
            card = self._card_from_link(anchor, seen)
            if card:
                cards.append(card)
            if len(cards) >= limit:
                break
        return cards

    def _fetch_cards_from_paths(self, paths, limit, root_soup=None):
        for path in paths:
            if path == "/":
                if root_soup is None:
                    try:
                        root_soup = self._get_soup(f"{self.base_url}/")
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue
                cards = self._extract_cards(root_soup, limit=limit)
                if cards:
                    return cards, root_soup
                continue

            try:
                soup = self._get_soup(f"{self.base_url}{path}")
                cards = self._extract_cards(soup, limit=limit)
                soup.decompose()
                if cards:
                    return cards, root_soup
            except CloudflareBlockedError:
                raise
            except Exception:
                continue

        return [], root_soup

    @cached("bbato_search_manga_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q = (query or "").strip()
        if len(q) < 2:
            return []
        try:
            url = f"{self.base_url}/filter?keyword={quote(q)}"
            soup = self._get_soup(url)
            cards = self._extract_cards(soup, limit=30)
            soup.decompose()
            return cards
        except Exception:
            return []

    def _series_genres(self, soup):
        """Series genre line. The nav dropdown also starts with 'Genres' and lists the whole catalog."""
        for row in soup.select("li, p, div, span"):
            classes = " ".join(row.get("class") or [])
            if _NAV_CLASS_RE.search(classes):
                continue
            text = row.get_text(" ", strip=True)
            if not text.lower().startswith("genres:"):
                continue
            if len(text) > 200:
                continue
            links = [anchor.get_text(strip=True) for anchor in row.select("a")]
            links = [item for item in links if item]
            if links:
                return links[:12]
            tail = text.split(":", 1)[1]
            return [part.strip() for part in tail.split(",") if part.strip()][:12]
        return []

    @cached("bbato_home_v3", ttl_seconds=7200)
    def get_home_page_sections(self):
        root_soup = None
        updated, root_soup = self._fetch_cards_from_paths(("/updated", "/"), 40, root_soup)
        popular, root_soup = self._fetch_cards_from_paths(("/newest", "/"), 24, root_soup)

        if root_soup:
            root_soup.decompose()

        if not popular and updated:
            popular = updated[:20]

        return {"updated": updated, "popular": popular}

    def get_manga_details(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        if not slug:
            return {"id": manga_id, "title": manga_id or "", "description": "", "image": ""}
        try:
            soup = self._get_soup(f"{self.base_url}/manga/{slug}")
            title_el = soup.select_one("h1")
            title = title_el.get_text(strip=True) if title_el else slug.replace("-", " ").title()

            desc = ""
            desc_el = soup.select_one(".description")
            if desc_el:
                desc = desc_el.get_text(" ", strip=True)[:600]

            image = self._cover_url(slug)
            for img in soup.select("img"):
                src = self._normalize_image(img.get("src") or img.get("data-src") or "")
                if "/thumb/" not in src or not src.startswith(("http://", "https://")):
                    continue
                if f"/{slug}." in src:
                    image = src
                    break

            tags = first_nonempty(
                self._series_genres(soup),
                from_ld_json(soup),
            )
            desc = append_marker(desc, tags, max_chars=0)
            soup.decompose()
            return {"id": slug, "title": title, "description": desc, "image": image}
        except Exception:
            return {
                "id": slug,
                "title": slug.replace("-", " ").title(),
                "description": "",
                "image": self._cover_url(slug),
            }

    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        if not slug:
            return []
        try:
            soup = self._get_soup(f"{self.base_url}/manga/{slug}")
            chapters = []
            seen = set()
            pattern = re.compile(
                rf"/read/{re.escape(slug)}/(chapter-[^/?#]+)",
                re.I,
            )
            for anchor in soup.select("a[href*='/read/']"):
                href = (anchor.get("href") or "").strip()
                match = pattern.search(href)
                if not match:
                    continue
                chapter_id = match.group(1)
                if chapter_id in seen:
                    continue
                seen.add(chapter_id)
                name = self._clean_chapter_name(anchor.get_text(strip=True), chapter_id)
                chapters.append({"id": chapter_id, "name": name})
            soup.decompose()
            return chapters[:300]
        except Exception:
            return []

    def _append_page_image(self, img, seen: set, pages: list) -> None:
        if str(img.get("data-number") or "").strip().lower() == "notice":
            return
        src = self._normalize_image(
            img.get("data-src")
            or img.get("data-original")
            or img.get("src")
            or img.get("data-fallback")
            or ""
        )
        if not src or "/thumb/" in src or src in seen:
            return
        if not src.startswith(("http://", "https://")):
            return
        seen.add(src)
        pages.append(src)

    def _extract_chapter_pages(self, soup, slug: str):
        pages = []
        seen = set()

        for block in soup.select(".page.fit-w, .page"):
            classes = block.get("class") or []
            if "notice-page" in classes:
                continue
            for img in block.select("img"):
                self._append_page_image(img, seen, pages)

        if pages:
            return pages

        for img in soup.select("img.image-thumb"):
            if img.find_parent(class_="notice-page") is not None:
                continue
            self._append_page_image(img, seen, pages)

        if pages:
            return pages

        pattern = re.compile(
            rf"https://cdn\d*\.sags2mobile\.com/{re.escape(slug)}/[^\"'\s>]+",
            re.I,
        )
        for src in pattern.findall(str(soup)):
            src = src.strip()
            if "/thumb/" in src or src in seen:
                continue
            seen.add(src)
            pages.append(src)

        def _page_index(url: str):
            match = _PAGE_NUM_RE.search(url)
            if match:
                try:
                    return int(match.group(1))
                except ValueError:
                    pass
            return 0

        pages.sort(key=_page_index)
        return pages

    def get_chapter_details(self, manga_id, chapter_id):
        slug = (manga_id or "").strip().strip("/")
        chapter = (chapter_id or "").strip().strip("/")
        if not slug or not chapter:
            return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}
        if not chapter.lower().startswith("chapter-"):
            chapter = f"chapter-{chapter}"

        try:
            soup = self._get_soup(f"{self.base_url}/read/{slug}/{chapter}")
            pages = self._extract_chapter_pages(soup, slug)
            soup.decompose()
            return {"mangaId": slug, "chapterId": chapter, "pages": pages}
        except Exception:
            return {"mangaId": slug, "chapterId": chapter, "pages": []}

    def download_image(self, url):
        from ._cf import download_image_with_sessions

        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{self.base_url}/",
            origin=self.base_url,
            site_hint=self.SITE_TAG,
            timeout=self.timeout,
        )

    def close(self):
        for sess in self._sessions:
            try:
                sess.close()
            except Exception:
                pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare
        from ._errors import CloudflareBlockedError

        slug = str(manga_id or "").strip().strip("/")
        unsupported = {"supported": False, "comments": [], "has_more": False}
        if not slug:
            return unsupported
        try:
            response = self._request("GET", f"{self.base_url}/manga/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return unsupported
        _raise_if_cloudflare(response)
        html = getattr(response, "text", "") or ""
        if "load-comments-btn" not in html:
            return unsupported
        button = make_soup(html).select_one("#load-comments-btn")
        comic_id = str(button.get("data-comic-id") or "").strip() if button is not None else ""
        if not re.fullmatch(r"\d{1,20}", comic_id):
            return unsupported
        parsed_url = urlparse(str(getattr(response, "url", "") or ""))
        if parsed_url.scheme and parsed_url.netloc:
            origin = f"{parsed_url.scheme}://{parsed_url.netloc}"
        else:
            origin = self.base_url
        referer = str(getattr(response, "url", "") or f"{origin}/manga/{slug}")
        try:
            listed = self._request(
                "GET",
                f"{origin}/api/load-comments",
                params={"comic_id": comic_id},
                headers={
                    "X-Requested-With": "XMLHttpRequest",
                    "Accept": "application/json",
                    "Referer": referer,
                },
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            return unsupported
        _raise_if_cloudflare(listed)
        try:
            payload = listed.json()
        except Exception:
            payload = getattr(listed, "text", "") or ""
        return parse_bbato_comments(payload, offset=offset, limit=limit)
