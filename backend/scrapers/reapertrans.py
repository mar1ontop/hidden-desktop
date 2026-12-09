import json
import re
from urllib.parse import quote_plus, urlparse

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import NON_CONTENT_IMAGE_SKIP, manga_slug_from_href, normalize_asset_url, make_soup, response_text
from ._time_utils import append_release_label
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors

_CHAPTER_SKIP = NON_CONTENT_IMAGE_SKIP + (
    "close_button",
    "jackpot",
    "cdend.com",
    "728x200",
    "cropped-r-",
    "finnbet",
    "ufa",
    "365bet",
    "sexy",
    "gool",
)
_WS_RE = re.compile(r"\s+")
_SCAN_SUFFIX_RE = re.compile(r"\s+scan\s+\d+$", re.IGNORECASE)
_CHAPTER_NUM_RE = re.compile(r"(chapter\s*[\d.]+)", re.IGNORECASE)
_TRAILING_NUM_RE = re.compile(r"(\d+(?:\.\d+)?)\s*$")
_CHAPTER_IMG_RE = re.compile(r"https://[^\"'\s>]+\.(?:webp|png|jpe?g)", re.IGNORECASE)


class ReaperTrans:

    SITE_TAG = "reapertrans"

    def __init__(self):
        self.base_url = "https://reapertrans.com"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.base_url}/",
        )
        self._sessions = [self.session]

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _get_soup(self, url):
        resp = self._request("GET", url)
        resp.raise_for_status()
        return make_soup(response_text(resp))

    def _full_url(self, path):
        path = (path or "").strip()
        if not path:
            return self.base_url
        if path.startswith("http://") or path.startswith("https://"):
            return path
        if path.startswith("//"):
            return "https:" + path
        if not path.startswith("/"):
            path = "/" + path
        return self.base_url + path

    def _best_image_url(self, img):
        if img is None:
            return ""
        candidates = []
        for attr in ("data-src", "data-lazy-src", "data-original", "src"):
            value = (img.get(attr) or "").strip()
            if value and not value.startswith("data:image"):
                candidates.append(value)
        srcset = (img.get("srcset") or "").strip()
        if srcset:
            entries = [entry.strip().split(" ")[0].strip() for entry in srcset.split(",")]
            largest = next((entry for entry in reversed(entries) if entry), "")
            if largest:
                candidates.append(largest)
        for value in candidates:
            low = value.lower()
            if any(skip in low for skip in ("placeholder", "blank.gif", "spacer.gif")):
                continue
            return normalize_asset_url(value, self.base_url)
        return ""

    def _clean_title(self, raw_title, manga_id):
        title = (raw_title or "").strip()
        if not title:
            title = str(manga_id).replace("-", " ").replace("_", " ").strip().title()
        title = _SCAN_SUFFIX_RE.sub("", title).strip()
        return title or str(manga_id)

    def _chapter_name_from_text(self, text):
        name = _WS_RE.sub(" ", (text or "").strip())
        match = _CHAPTER_NUM_RE.search(name)
        if match:
            return match.group(1).strip()
        match = _TRAILING_NUM_RE.search(name)
        if match:
            return f"Chapter {match.group(1)}"
        return name or "Chapter"

    @staticmethod
    def _series_slug_from_href(href):
        slug = manga_slug_from_href(href)
        if slug and slug != "list-mode":
            return slug
        return ""

    _CARD_SELECTOR_GROUP = ", ".join((
        ".series",
        ".bsx",
        ".listupd .bs",
        ".listupd .utao",
        "div.page-item-detail",
        "div.item-summary",
    ))

    def _extract_cards_from_soup(self, soup, limit=40):
        cards = []
        seen = set()
        seen_items = set()

        for item in soup.select(self._CARD_SELECTOR_GROUP):
            item_id = id(item)
            if item_id in seen_items:
                continue
            seen_items.add(item_id)
            link = item if item.name == "a" else item.select_one("a[href*='/manga/']")
            if not link:
                continue
            href = (link.get("href") or "").strip()
            slug = self._series_slug_from_href(href)
            if not slug or slug in seen:
                continue
            seen.add(slug)

            title_node = (
                item.select_one(".post-title a")
                or item.select_one(".post-title")
                or item.select_one("h2 a")
                or item.select_one("h2")
                or item.select_one("h3 a")
                or item.select_one("h3")
            )
            img = item.select_one("img") or link.select_one("img")
            title = self._clean_title(
                (title_node.get_text(" ", strip=True) if title_node else "")
                or link.get("title")
                or (img.get("alt") if img else "")
                or link.get_text(" ", strip=True),
                slug,
            )
            image = self._best_image_url(img)
            cards.append({"id": slug, "mangaId": slug, "title": title, "image": image})
            if len(cards) >= limit:
                return cards

        if len(cards) < limit:
            for link in soup.select("a[href*='/manga/']"):
                href = (link.get("href") or "").strip()
                slug = self._series_slug_from_href(href)
                if not slug or slug in seen:
                    continue
                seen.add(slug)
                img = link.select_one("img")
                title = self._clean_title(
                    link.get("title") or (img.get("alt") if img else "") or link.get_text(" ", strip=True),
                    slug,
                )
                cards.append(
                    {
                        "id": slug,
                        "mangaId": slug,
                        "title": title,
                        "image": self._best_image_url(img),
                    }
                )
                if len(cards) >= limit:
                    break

        return cards

    def _extract_ts_reader_json(self, html):
        marker = "ts_reader.run("
        text = html or ""
        start_idx = text.find(marker)
        if start_idx < 0:
            return ""

        cursor = start_idx + len(marker)
        while cursor < len(text) and text[cursor].isspace():
            cursor += 1
        if cursor >= len(text) or text[cursor] != "{":
            return ""

        depth = 0
        in_string = False
        escaped = False
        for pos in range(cursor, len(text)):
            ch = text[pos]
            if escaped:
                escaped = False
                continue
            if in_string:
                if ch == "\\":
                    escaped = True
                elif ch == '"':
                    in_string = False
                continue
            if ch == '"':
                in_string = True
                continue
            if ch == "{":
                depth += 1
            elif ch == "}":
                depth -= 1
                if depth == 0:
                    return text[cursor : pos + 1]
        return ""

    def _parse_ts_reader_pages(self, html):
        blob = self._extract_ts_reader_json(html)
        if not blob:
            return []
        try:
            payload = json.loads(blob)
        except json.JSONDecodeError:
            return []

        pages = []
        seen = set()
        for source in payload.get("sources") or []:
            if not isinstance(source, dict):
                continue
            for image in source.get("images") or []:
                url = normalize_asset_url(str(image).strip(), "")
                if not url or url in seen:
                    continue
                seen.add(url)
                pages.append(url)
        return pages

    def _is_content_image(self, url):
        low = (url or "").lower()
        if not low or low.startswith("data:image"):
            return False
        return not any(skip in low for skip in _CHAPTER_SKIP)

    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            soup = self._get_soup(f"{self.base_url}/?s={quote_plus(query.strip())}")
            return self._extract_cards_from_soup(soup, limit=30)
        except Exception:
            return []

    @cached("reapertrans_home_v1", ttl_seconds=7200)
    def get_home_page_sections(self):
        cards = []
        home_soup = None
        for path in ("/", "/manga/", "/manga/list-mode/"):
            try:
                soup = self._get_soup(f"{self.base_url}{path}")
                if path == "/":
                    home_soup = soup
                cards = self._extract_cards_from_soup(soup, limit=48)
                if cards:
                    break
            except CloudflareBlockedError:
                raise
            except Exception:
                continue

        if not cards:
            return {"updated": [], "popular": []}

        popular = cards[: min(20, len(cards))]
        slider = []
        try:
            soup = home_soup if home_soup is not None else self._get_soup(self.base_url)
            slider = self._extract_cards_from_soup(soup.select_one(".slider") or soup, limit=15)
        except Exception:
            slider = []

        if slider:
            popular = slider

        return {"updated": cards, "popular": popular}

    def get_manga_details(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        details = {"id": slug, "title": slug, "description": "", "image": ""}
        if not slug:
            return details
        try:
            soup = self._get_soup(f"{self.base_url}/manga/{slug}/")
            title_el = soup.select_one("h1")
            if title_el:
                details["title"] = title_el.get_text(" ", strip=True)

            for node in soup.select(".serie-desc, .dsct, .entry-content p, .post-content p"):
                text = node.get_text(" ", strip=True)
                if len(text) > 40:
                    details["description"] = text[:600]
                    break

            img = soup.select_one(".thumb img, .series-thumb img, .bigcover img, .info-right img")
            image = self._best_image_url(img)
            if not image:
                og = soup.select_one('meta[property="og:image"]')
                if og and og.get("content"):
                    image = normalize_asset_url(og.get("content").strip(), self.base_url)
            details["image"] = image

            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(
                    soup,
                    [
                        ".genres-content a",
                        ".manga-genres a",
                        ".seriestugenre a",
                        "a[href*='/genre/']",
                    ],
                ),
                from_ld_json(soup),
            )
            details["description"] = append_marker(details["description"], tags, max_chars=0)
        except Exception:
            pass
        return details

    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/").lower()
        if not slug:
            return []
        try:
            soup = self._get_soup(f"{self.base_url}/manga/{slug}/")
            chapters = []
            seen = set()

            for link in soup.select(".eplister a[href], .eplister li a[href], #chapterlist .eph-num a[href]"):
                href = (link.get("href") or "").strip()
                if not href:
                    continue
                full_url = self._full_url(href)
                chapter_id = (urlparse(full_url).path or "").strip("/")
                path = chapter_id.lower()
                if not path or f"/manga/{slug}/" in path:
                    continue
                if not path.startswith(slug):
                    continue

                canonical = chapter_id.lower()
                if not chapter_id or canonical in seen:
                    continue
                seen.add(canonical)

                parent = link.find_parent(["li", "div"])
                release_node = parent.select_one("span.date, .chapter-date, time") if parent else None
                release_text = release_node.get_text(" ", strip=True) if release_node else ""
                row_text = " ".join(parent.stripped_strings) if parent else link.get_text(" ", strip=True)
                name = self._chapter_name_from_text(link.get_text(" ", strip=True) or row_text)
                chapters.append(
                    {
                        "id": chapter_id,
                        "name": append_release_label(name, release_text or row_text),
                    }
                )

            if not chapters:
                prefix = f"{slug}-"
                for link in soup.select("a[href]"):
                    href = (link.get("href") or "").strip()
                    chapter_id = (urlparse(self._full_url(href)).path or "").strip("/")
                    if not chapter_id.lower().startswith(prefix):
                        continue
                    if chapter_id.lower() in seen:
                        continue
                    seen.add(chapter_id.lower())
                    name = self._chapter_name_from_text(link.get_text(" ", strip=True))
                    chapters.append({"id": chapter_id, "name": name})

            chapters.reverse()
            return chapters[:200]
        except Exception:
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        slug = (manga_id or "").strip().strip("/")
        chapter = (chapter_id or "").strip().strip("/")
        empty = {"mangaId": slug, "chapterId": chapter, "pages": []}
        if not chapter:
            return empty

        try:
            if chapter.startswith("http://") or chapter.startswith("https://"):
                url = chapter
            elif chapter.startswith("/"):
                url = self._full_url(chapter)
            else:
                url = self._full_url(f"/{chapter}/")

            resp = self._request("GET", url)
            resp.raise_for_status()
            html = resp.text or ""
            soup = make_soup(html)

            pages = self._parse_ts_reader_pages(html)
            if not pages:
                seen = set()
                for img in soup.select("#readerarea img, .chapterbody img, .entry-content img"):
                    src = self._best_image_url(img)
                    if not src or not self._is_content_image(src) or src in seen:
                        continue
                    seen.add(src)
                    pages.append(src)

            if not pages:
                seen = set()
                for found in _CHAPTER_IMG_RE.findall(html):
                    if not self._is_content_image(found) or found in seen:
                        continue
                    seen.add(found)
                    pages.append(found)

            return {"mangaId": slug, "chapterId": chapter, "pages": pages}
        except Exception:
            return empty

    def close(self):
        for sess in self._sessions:
            try:
                sess.close()
            except Exception:
                pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._get_soup(f"{self.base_url}/manga/{slug}/"), offset=offset, limit=limit)


SCRAPER_CLASS = ReaperTrans
