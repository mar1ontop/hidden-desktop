import re
from html import unescape
from urllib.parse import urljoin, urlparse

from .async_http import parallel_map
from .cache import cached
from ._cf import build_sessions, download_image_with_sessions, is_cloudflare_block, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import make_soup, response_text
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors

_PAGE_SKIP_TOKENS = ("logo", "icon", "thumb", "cover", "avatar", "blank", "data:image", ".svg")
_WS_RE = re.compile(r"\s+")
_MAX_SEARCH_WORKERS = 4
_COMMENT_CHILD_ID_RE = re.compile(r"^comment-child-")
_COMMENT_ID_RE = re.compile(r"comment-(\d+)")
_ONCLICK_ID_RE = re.compile(r"['\"](\d+)['\"]")
_BOOKMARK_ID_RE = re.compile(r"btn-bookmark-(\d+)")
_SLUG_SUFFIX_RE = re.compile(r"-[a-z0-9]{2,8}$", re.IGNORECASE)
_TRAILING_ID_RE = re.compile(r"/(\d+)/?$")
_CDNXYZ_IMG_RE = re.compile(
    r"https?://[^\"'<> \s]+(?:cdnxyz\.xyz|content\.cdnxyz\.xyz)[^\"'<> \s]*\.(?:webp|png|jpg|jpeg)",
    re.IGNORECASE,
)
_COMMENTABLE_ID_RE = re.compile(r"commentable_id=(\d+)")


def parse_vyvy_comments(html: str, fetch_child=None, offset: int = 0, limit: int = 30) -> dict:
    """Map the HTML fragment from GET /api/comments. Replies come from GET /api/comments/{id}/child."""
    from ._comments import _clamp_likes, _plain, pack_comment_threads
    from ._errors import CloudflareBlockedError

    soup = make_soup(html or "")
    parents = []
    for node in soup.select("div.media[id^=comment-]"):
        if node.find_parent(id=_COMMENT_CHILD_ID_RE) is not None:
            continue
        item = _vyvy_row(node, _plain, _clamp_likes)
        if item is None:
            continue
        child_box = node.select_one(f"#comment-child-{item['key']}")
        if child_box is not None:
            for child in child_box.select("div.media[id^=comment-]"):
                reply = _vyvy_row(child, _plain, _clamp_likes)
                if reply:
                    item["replies"].append(reply)
        if node.select_one(".show-more") is not None and not item["replies"]:
            item["_fetch_replies"] = True
        parents.append(item)
    if not parents:
        if soup.select_one(".no-comment, .alert"):
            return {"supported": True, "comments": [], "has_more": False}
        return {"supported": False, "comments": [], "has_more": False}
    parents.sort(key=lambda item: (-int(item["likes"]), item["key"]))
    if fetch_child is not None:
        for item in parents[:30]:
            if not item.pop("_fetch_replies", False):
                continue
            try:
                extra = fetch_child(item["key"])
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
            extra_soup = make_soup(extra or "")
            for child in extra_soup.select("div.media[id^=comment-]"):
                reply = _vyvy_row(child, _plain, _clamp_likes)
                if reply and reply["key"] != item["key"]:
                    item["replies"].append(reply)
    for item in parents:
        item.pop("_fetch_replies", None)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    if soup.select_one(".view-more") is not None:
        result["has_more"] = True
    return result


def _vyvy_row(node, plain, clamp):
    match = _COMMENT_ID_RE.search(str(node.get("id") or ""))
    if not match:
        return None
    text_node = node.select_one(f"#comment-text-{match.group(1)}")
    text = plain(text_node.decode_contents() if text_node is not None else "")
    if not text:
        return None
    author_node = node.select_one("a.user-name")
    author = _WS_RE.sub(" ", author_node.get_text(" ", strip=True) if author_node is not None else "").strip()
    icon = node.select_one("i.fa-thumbs-up")
    likes = 0
    if icon is not None:
        span = icon.next_sibling
        while span is not None and not getattr(span, "name", None):
            span = span.next_sibling
        if span is not None and span.name == "span":
            likes = clamp(span.get_text(" ", strip=True))
    return {
        "key": match.group(1),
        "author": (author or "Reader")[:80],
        "text": text,
        "likes": likes,
        "replies": [],
    }


class VyvyManga:

    SITE_TAG = "vyvymanga"

    def __init__(self):
        self.base_url = "https://mangavyvy.com"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.base_url}/",
        )
        self._sessions = [s for s in (self.cf_session, self.session) if s is not None]
        self._slug_numeric_cache: dict[str, str] = {}
        self._api_search_cache: dict[str, list] = {}
        self._session_warmed = False

    def _request(self, method, url, **kwargs):
        self._warm_session()
        kwargs.setdefault("timeout", self.timeout)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _warm_session(self):
        if self._session_warmed:
            return
        self._session_warmed = True
        try:
            request_with_fallback(
                self._sessions,
                "GET",
                f"{self.base_url}/search",
                timeout=self.timeout,
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

    @staticmethod
    def _clean_text(value):
        text = unescape(str(value or ""))
        return _WS_RE.sub(" ", text).strip()

    def _full_url(self, path):
        value = self._clean_text(path)
        if not value:
            return ""
        if value.startswith("http://") or value.startswith("https://"):
            return value
        if value.startswith("//"):
            return f"https:{value}"
        return urljoin(f"{self.base_url}/", value.lstrip("/"))

    def _normalize_slug(self, manga_id):
        slug = self._clean_text(manga_id).strip().strip("/")
        if slug.startswith("manga/"):
            slug = slug[len("manga/") :]
        return slug.split("/")[0].strip()

    def _best_image_url(self, img):
        if img is None:
            return ""

        candidates = [
            img.get("data-src"),
            img.get("data-original"),
            img.get("src"),
        ]
        srcset = self._clean_text(img.get("srcset"))
        if srcset:
            for token in srcset.split(","):
                maybe = self._clean_text(token).split(" ")[0].strip()
                if maybe:
                    candidates.append(maybe)

        for raw in candidates:
            value = self._clean_text(raw)
            if not value or value.startswith("data:image"):
                continue
            if "blank.gif" in value.lower():
                continue
            return self._full_url(value)
        return ""

    @staticmethod
    def _numeric_id_from_element(element):
        if element is None:
            return ""

        manga_id = element.get("manga_id")
        if manga_id and str(manga_id).isdigit():
            return str(manga_id).strip()

        for node in element.select("[onclick*='Bookmark'], [onclick*='previewManga'], [class*='btn-bookmark-']"):
            onclick = node.get("onclick") or ""
            match = _ONCLICK_ID_RE.search(onclick)
            if match:
                return match.group(1)

            for class_name in node.get("class") or []:
                match = _BOOKMARK_ID_RE.search(class_name)
                if match:
                    return match.group(1)
        return ""

    def _card_from_comic_item(self, element):
        anchor = element.select_one("a[href*='/manga/']")
        if anchor is None:
            return None

        href = self._clean_text(anchor.get("href"))
        if "/manga/" not in href or "/chapter" in href.lower():
            return None

        full = self._full_url(href)
        path = (urlparse(full).path or "").strip("/")
        parts = [part for part in path.split("/") if part]
        if len(parts) < 2 or parts[0] != "manga":
            return None

        slug = parts[1]
        if not slug:
            return None

        title_node = element.select_one(".comic-title")
        title = self._clean_text(
            (title_node.get_text(" ", strip=True) if title_node else "")
            or anchor.get("title")
            or anchor.get_text(" ", strip=True)
            or slug.replace("-", " ").title()
        )

        image = self._best_image_url(element.select_one("img"))
        numeric_id = self._numeric_id_from_element(element)
        if numeric_id:
            self._slug_numeric_cache[slug] = numeric_id

        return {
            "id": slug,
            "mangaId": slug,
            "title": title,
            "image": image,
        }

    def _extract_cards(self, soup, limit=48):
        cards = []
        seen = set()
        for item in soup.select(".comic-item"):
            card = self._card_from_comic_item(item)
            if not card:
                continue
            slug = card["id"]
            if slug in seen:
                continue
            seen.add(slug)
            cards.append(card)
            if len(cards) >= limit:
                break
        return cards

    def _api_search(self, query):
        query = self._clean_text(query)
        if not query:
            return []
        cached = self._api_search_cache.get(query)
        if cached is not None:
            return cached

        try:
            resp = self._request(
                "GET",
                f"{self.base_url}/api/manga/search",
                params={"search": query},
            )
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            if resp.status_code != 200:
                return []
            payload = resp.json()
            rows = payload.get("result") if isinstance(payload, dict) else None
            if not isinstance(rows, list):
                return []
            self._api_search_cache[query] = rows
            return rows
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def _row_from_api_item(self, item):
        if not isinstance(item, dict):
            return None

        slug = self._clean_text(item.get("name_url"))
        if not slug:
            return None

        numeric_id = self._clean_text(item.get("id"))
        if numeric_id.isdigit():
            self._slug_numeric_cache[slug] = numeric_id

        title = self._clean_text(item.get("name")) or slug.replace("-", " ").title()
        image = self._clean_text(item.get("thumbnail"))
        if image:
            image = self._full_url(image)

        return {
            "id": slug,
            "mangaId": slug,
            "title": title,
            "image": image,
        }

    @classmethod
    def _candidate_queries(cls, slug):
        spaced = slug.replace("-", " ")
        titleish = spaced.title()
        hyphen_title = titleish.replace(" ", "-")
        queries = [titleish, hyphen_title, spaced, slug, spaced.replace(" ", "-")]
        queries.extend(cls._slug_prefix_variants(slug))
        return list(dict.fromkeys(queries))

    @staticmethod
    def _slug_prefix_variants(slug):
        variants = []
        base = _SLUG_SUFFIX_RE.sub("", slug)
        if base and base != slug:
            spaced = base.replace("-", " ")
            variants.extend([spaced.title(), spaced, base])
        tokens = slug.split("-")
        if len(tokens) > 2:
            head = " ".join(tokens[:-1])
            variants.extend([head.title(), head])
        return variants

    def _parallel_api_search(self, queries):
        queries = [q for q in (queries or []) if self._clean_text(q)]
        if not queries:
            return []

        def search_query(q):
            try:
                return self._api_search(q)
            except Exception:
                return []

        return parallel_map(
            search_query, queries, max_workers=max(1, min(len(queries), _MAX_SEARCH_WORKERS))
        )

    def _resolve_numeric_id(self, slug):
        slug = self._normalize_slug(slug)
        if not slug:
            return ""

        cached = self._slug_numeric_cache.get(slug)
        if cached:
            return cached

        results = self._parallel_api_search(self._candidate_queries(slug))
        for items in results:
            for item in items:
                if self._clean_text(item.get("name_url")) == slug:
                    numeric_id = self._clean_text(item.get("id"))
                    if numeric_id.isdigit():
                        self._slug_numeric_cache[slug] = numeric_id
                        return numeric_id
        return ""

    def _resolve_latest_chapter_id(self, slug):
        slug = self._normalize_slug(slug)
        if not slug:
            return ""

        results = self._parallel_api_search(self._candidate_queries(slug))
        fallback = ""
        for items in results:
            for item in items:
                if not isinstance(item, dict):
                    continue
                latest = self._clean_text(item.get("latest_chapter_id"))
                if not latest.isdigit():
                    continue
                if self._clean_text(item.get("name_url")) == slug:
                    return latest
                if not fallback:
                    fallback = latest
        return fallback

    def _details_from_preview_html(self, html, slug):
        details = {
            "id": slug,
            "title": slug.replace("-", " ").title(),
            "description": "",
            "image": "",
        }
        soup = make_soup(html or "")

        title_node = soup.select_one(".title")
        if title_node:
            details["title"] = self._clean_text(title_node.get_text(" ", strip=True)) or details["title"]

        image_node = soup.select_one("img[src], img[data-src]")
        if image_node:
            details["image"] = self._best_image_url(image_node)

        summary_parts = []
        for node in soup.select(".content p"):
            text = self._clean_text(node.get_text(" ", strip=True))
            if not text or text.lower() == "summary":
                continue
            summary_parts.append(text)
        if summary_parts:
            details["description"] = " ".join(summary_parts)[:1200]

        tags = first_nonempty(
            from_labeled_rows(soup),
            from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
            from_ld_json(soup),
        )
        details["description"] = append_marker(details["description"], tags, max_chars=0)

        return details

    def _details_from_api_item(self, item, slug):
        details = {
            "id": slug,
            "title": self._clean_text(item.get("name")) or slug.replace("-", " ").title(),
            "description": self._clean_text(item.get("description"))[:1200],
            "image": self._full_url(self._clean_text(item.get("thumbnail"))),
        }
        return details

    @staticmethod
    def _normalize_chapter_id(value):
        value = str(value or "").strip()
        if not value:
            return ""

        if value.isdigit():
            return value

        if value.startswith("http://") or value.startswith("https://"):
            path = urlparse(value).path or ""
        else:
            path = value

        path = path.strip("/")
        if path.startswith("read/"):
            parts = [part for part in path.split("/") if part]
            if len(parts) >= 3 and parts[-1].isdigit():
                return parts[-1]

        match = _TRAILING_ID_RE.search(f"/{path}")
        if match:
            return match.group(1)

        return path

    def _chapter_reader_url(self, slug, chapter_id):
        slug = self._normalize_slug(slug)
        normalized = self._normalize_chapter_id(chapter_id)
        if not slug or not normalized:
            return ""

        if normalized.isdigit():
            return f"{self.base_url}/read/{slug}/{normalized}"

        if normalized.startswith("read/"):
            return self._full_url(normalized)
        if normalized.startswith("manga/"):
            return self._full_url(normalized)
        return self._full_url(normalized)

    def _parse_chapters_from_reader(self, soup):
        chapters = []
        seen = set()
        for option in soup.select("select.select-chapter option"):
            value = self._clean_text(option.get("value"))
            name = self._clean_text(option.get_text(" ", strip=True))
            chapter_id = self._normalize_chapter_id(value)
            if not chapter_id or chapter_id in seen:
                continue
            seen.add(chapter_id)
            chapters.append({"id": chapter_id, "name": name or chapter_id})
        return chapters

    def _get_reader_soup(self, slug, chapter_id):
        url = self._chapter_reader_url(slug, chapter_id)
        if not url:
            return None
        resp = self._request("GET", url, headers={"Referer": f"{self.base_url}/search"})
        if is_cloudflare_block(resp):
            raise CloudflareBlockedError("Cloudflare blocked request")
        return make_soup(response_text(resp))

    @staticmethod
    def _reader_server_options(soup):
        options = []
        if soup is None:
            return options
        for node in soup.select(".btn-server"):
            if node.has_attr("disabled"):
                continue
            value = VyvyManga._clean_text(node.get_text(" ", strip=True))
            if value and value not in options:
                options.append(value)
        return options

    def _extract_reader_pages(self, soup):
        pages = []
        seen = set()
        if soup is None:
            return pages
        for img in soup.select(".carousel-inner img, img.d-block"):
            src = self._clean_text(img.get("data-src") or img.get("src"))
            if not src or src.startswith("data:image"):
                continue
            if "loading.gif" in src.lower():
                continue
            src = self._full_url(src)
            if not src or src in seen:
                continue
            seen.add(src)
            pages.append(src)
        return pages

    @cached("vyvymanga_search_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        raw_query = self._clean_text(query)
        if len(raw_query) < 2:
            return []

        cards = []
        seen = set()

        for item in self._api_search(raw_query):
            card = self._row_from_api_item(item)
            if not card or card["id"] in seen:
                continue
            seen.add(card["id"])
            cards.append(card)
            if len(cards) >= 40:
                return cards

        try:
            resp = self._request("GET", f"{self.base_url}/search", params={"q": raw_query})
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            soup = make_soup(response_text(resp))
            for card in self._extract_cards(soup, limit=40):
                if card["id"] in seen:
                    continue
                seen.add(card["id"])
                cards.append(card)
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return cards[:40]

    @cached("vyvymanga_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        sections = {"updated": [], "popular": []}

        try:
            resp = self._request(
                "GET",
                f"{self.base_url}/search",
                params={"sort": "updated_at"},
            )
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            soup = make_soup(response_text(resp))
            sections["updated"] = self._extract_cards(soup, limit=48)
        except CloudflareBlockedError:
            raise
        except Exception:
            sections["updated"] = []

        try:
            resp = self._request("GET", f"{self.base_url}/search")
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            soup = make_soup(response_text(resp))
            popular = self._extract_cards(soup, limit=48)
            if sections["updated"]:
                seen = {row["id"] for row in sections["updated"]}
                popular = [row for row in popular if row["id"] not in seen]
            sections["popular"] = popular[:36]
        except CloudflareBlockedError:
            raise
        except Exception:
            sections["popular"] = []

        if not sections["popular"] and sections["updated"]:
            sections["popular"] = sections["updated"][:20]

        return sections

    @cached("vyvymanga_details_v1", ttl_seconds=43200)
    def get_manga_details(self, manga_id):
        slug = self._normalize_slug(manga_id)
        details = {
            "id": slug,
            "title": slug.replace("-", " ").title(),
            "description": "",
            "image": "",
        }
        if not slug:
            return details

        try:
            resp = self._request("GET", f"{self.base_url}/manga/{slug}")
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            soup = make_soup(response_text(resp))
            title_node = soup.select_one("h1")
            if title_node:
                details["title"] = self._clean_text(title_node.get_text(" ", strip=True)) or details["title"]

            desc_node = soup.select_one(".summary > .content")
            if desc_node:
                details["description"] = self._clean_text(desc_node.get_text(" ", strip=True))[:1200]

            image_node = soup.select_one(".img-manga img")
            if image_node:
                details["image"] = self._best_image_url(image_node)
            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
                from_ld_json(soup),
            )
            details["description"] = append_marker(details["description"], tags, max_chars=0)
            if details["title"] and (details["description"] or details["image"]):
                return details
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        numeric_id = self._resolve_numeric_id(slug)
        if numeric_id:
            try:
                resp = self._request("GET", f"{self.base_url}/api/manga/{numeric_id}")
                if is_cloudflare_block(resp) or "just a moment" in (resp.text or "").lower():
                    raise CloudflareBlockedError("Cloudflare blocked request")
                if resp.status_code == 200:
                    preview = self._details_from_preview_html(resp.text, slug)
                    if preview.get("title") or preview.get("description") or preview.get("image"):
                        return preview
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        for query in self._candidate_queries(slug):
            for item in self._api_search(query):
                if self._clean_text(item.get("name_url")) != slug:
                    continue
                return self._details_from_api_item(item, slug)

        return details

    def _chapters_from_reader_html(self, html, slug):
        chapters = []
        seen = set()
        soup = make_soup(html or "")
        parsed = self._parse_chapters_from_reader(soup)
        if parsed:
            return parsed

        pattern = re.compile(
            rf"/read/{re.escape(slug)}/(\d+)",
            flags=re.IGNORECASE,
        )
        for chapter_id in pattern.findall(html or ""):
            if not chapter_id or chapter_id in seen:
                continue
            seen.add(chapter_id)
            chapters.append({"id": chapter_id, "name": chapter_id})
        return chapters

    @cached("vyvymanga_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = self._normalize_slug(manga_id)
        if not slug:
            return []

        chapters = []
        seen = set()

        latest_chapter_id = self._resolve_latest_chapter_id(slug)
        if latest_chapter_id:
            try:
                reader_url = self._chapter_reader_url(slug, latest_chapter_id)
                resp = self._request(
                    "GET",
                    reader_url,
                    headers={"Referer": f"{self.base_url}/search"},
                )
                if is_cloudflare_block(resp):
                    raise CloudflareBlockedError("Cloudflare blocked request")
                chapters = self._chapters_from_reader_html(resp.text, slug)
                if chapters:
                    return chapters
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        try:
            resp = self._request("GET", f"{self.base_url}/manga/{slug}")
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            soup = make_soup(response_text(resp))
            for anchor in soup.select(".list-group > a"):
                href = self._clean_text(anchor.get("href"))
                if not href:
                    continue
                chapter_id = href.lstrip("/")
                if not chapter_id or chapter_id in seen:
                    continue
                name_node = anchor.select_one("span")
                name = self._clean_text(
                    (name_node.get_text(" ", strip=True) if name_node else "")
                    or anchor.get_text(" ", strip=True)
                    or chapter_id
                )
                seen.add(chapter_id)
                chapters.append({"id": chapter_id, "name": name})
            if chapters:
                return chapters
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        if not latest_chapter_id:
            for q in self._candidate_queries(slug):
                for item in self._api_search(q):
                    if not isinstance(item, dict):
                        continue
                    cand = self._clean_text(item.get("latest_chapter_id"))
                    if cand.isdigit() and self._clean_text(item.get("name_url")) == slug:
                        latest_chapter_id = cand
                        break
                if latest_chapter_id:
                    break

        if latest_chapter_id:
            try:
                soup = self._get_reader_soup(slug, latest_chapter_id)
                if soup is not None:
                    return self._parse_chapters_from_reader(soup)
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        return []

    def get_chapter_details(self, manga_id, chapter_id):
        slug = self._normalize_slug(manga_id)
        pages = []
        seen = set()

        if not slug or not chapter_id:
            return {"mangaId": slug, "chapterId": chapter_id, "pages": pages}

        normalized = self._normalize_chapter_id(chapter_id)
        chapter_key = str(chapter_id).strip()
        candidate_urls = []

        reader_url = self._chapter_reader_url(slug, chapter_id)
        if reader_url:
            candidate_urls.insert(0, reader_url)

        if chapter_key.startswith(("http://", "https://", "/")):
            candidate_urls.append(self._full_url(chapter_id))
        elif "/" in chapter_key:
            candidate_urls.append(self._full_url(chapter_id))
        else:
            candidate_urls.append(self._full_url(f"manga/{slug}/{chapter_id}"))

        for url in dict.fromkeys(candidate_urls):
            if not url:
                continue
            try:
                resp = self._request(
                    "GET",
                    url,
                    headers={"Referer": f"{self.base_url}/manga/{slug}"},
                )
                if is_cloudflare_block(resp):
                    raise CloudflareBlockedError("Cloudflare blocked request")
                soup = make_soup(response_text(resp))
                for src in self._extract_reader_pages(soup):
                    if src in seen:
                        continue
                    seen.add(src)
                    pages.append(src)
                if not pages:
                    for server in self._reader_server_options(soup):
                        try:
                            retry = self._request(
                                "GET",
                                url,
                                headers={"Referer": f"{self.base_url}/manga/{slug}"},
                                cookies={"mgw_server": server},
                            )
                        except CloudflareBlockedError:
                            raise
                        except Exception:
                            continue
                        if is_cloudflare_block(retry):
                            raise CloudflareBlockedError("Cloudflare blocked request")
                        for src in self._extract_reader_pages(make_soup(response_text(retry))):
                            if src in seen:
                                continue
                            seen.add(src)
                            pages.append(src)
                        if pages:
                            break
                if not pages:
                    for m in _CDNXYZ_IMG_RE.findall(resp.text):
                        u = self._full_url(m)
                        if not u or u in seen:
                            continue
                        low = u.lower()
                        if any(token in low for token in _PAGE_SKIP_TOKENS):
                            continue
                        seen.add(u)
                        pages.append(u)
                if pages:
                    break
            except CloudflareBlockedError:
                raise
            except Exception:
                continue

        return {
            "mangaId": slug,
            "chapterId": normalized or self._clean_text(chapter_id),
            "pages": pages,
        }

    def download_image(self, url):
        return download_image_with_sessions(
            self._sessions,
            (url or "").split("#", 1)[0],
            referer=f"{self.base_url}/",
            origin=self.base_url,
            timeout=self.timeout,
            site_hint=self.SITE_TAG,
        )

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
        try:
            response = self._request("GET", f"{self.base_url}/manga/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        if is_cloudflare_block(response):
            raise CloudflareBlockedError("Cloudflare blocked request")
        html = response_text(response) or ""
        match = _COMMENTABLE_ID_RE.search(html)
        if not match:
            return guarded_page_comments(lambda: response, offset=offset, limit=limit)
        try:
            listed = self._request(
                "GET",
                f"{self.base_url}/api/comments",
                params={
                    "commentable_type": r"\App\Models\Manga",
                    "commentable_id": match.group(1),
                    "userid": "",
                    "page": "0",
                },
                headers={"X-Requested-With": "XMLHttpRequest", "Accept": "text/html, */*; q=0.01"},
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        if is_cloudflare_block(listed):
            raise CloudflareBlockedError("Cloudflare blocked request")

        def fetch_child(comment_id):
            child = self._request(
                "GET",
                f"{self.base_url}/api/comments/{comment_id}/child",
                params={"userid": ""},
                headers={"X-Requested-With": "XMLHttpRequest"},
            )
            if is_cloudflare_block(child):
                raise CloudflareBlockedError("Cloudflare blocked request")
            return response_text(child) or ""

        return parse_vyvy_comments(response_text(listed) or "", fetch_child, offset=offset, limit=limit)


SCRAPER_CLASS = VyvyManga
