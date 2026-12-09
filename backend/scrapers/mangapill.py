import re
from html import unescape
from urllib.parse import urljoin, urlparse

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._time_utils import append_release_label, relative_time_label
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors
from ._http import make_soup, response_text


_WS_RE = re.compile(r"\s+")
_DASH_RE = re.compile(r"[-_]+")
_CHAPTER_WORD_RE = re.compile(r"\bchapter\b", flags=re.IGNORECASE)
_CHAPTER_SUFFIX_RE = re.compile(
    r"\s+chapter\s+\d+(?:\.\d+)?(?:\s*[-:]\s*.*)?$",
    flags=re.IGNORECASE,
)
_MANGA_PATH_RE = re.compile(r"/manga/(\d+)(?:/([^/?#]+))?")
_MANGA_ID_RE = re.compile(r"/manga/(\d+)")
_NORM_RE = re.compile(r"[^a-z0-9]+")
_PILL_FILE_RE = re.compile(
    r"https://[^\"'\s>]+/file/mangap/[^\"'\s>]+\.(?:webp|png|jpg|jpeg)",
    flags=re.IGNORECASE,
)


class MangaPill:
    SITE_TAG = "mangapill"

    def __init__(self):
        self.domain = "https://mangapill.com"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            "mangapill",
            f"{self.domain}/",
            use_cloudscraper=True,
        )

    def _full_url(self, path):
        if not path:
            return ""
        if path.startswith("http://"):
            return "https://" + path[7:]
        if path.startswith("https://"):
            return path
        if path.startswith("//"):
            return f"https:{path}"
        return urljoin(f"{self.domain}/", path)

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        if self.cf_session and self.cf_session != self.session:
            sessions = [self.cf_session, self.session]
        else:
            sessions = [self.session]
        return request_with_fallback(sessions, method, url, **kwargs)

    @staticmethod
    def _clean_text(value):
        text = unescape(str(value or ""))
        return _WS_RE.sub(" ", text).strip()

    @staticmethod
    def _humanize_slug(value):
        text = _DASH_RE.sub(" ", str(value or "")).strip()
        if not text:
            return "Untitled"
        return " ".join(part.capitalize() for part in text.split())

    def _find_image_node(self, anchor):
        if anchor is None:
            return None

        image_node = anchor.select_one("img")
        if image_node is not None:
            return image_node

        parent = anchor.parent
        for _ in range(5):
            if parent is None:
                break
            image_node = parent.select_one("img")
            if image_node is not None:
                return image_node
            parent = parent.parent

        return None

    @staticmethod
    def _title_from_image_alt(alt_text):
        text = _WS_RE.sub(" ", str(alt_text or "")).strip()
        if not text:
            return ""
        return _CHAPTER_SUFFIX_RE.sub("", text).strip()

    def _best_image_url(self, img):
        if img is None:
            return ""

        candidates = [img.get("data-src"), img.get("data-original"), img.get("src")]
        srcset = (img.get("srcset") or "").strip()
        if srcset:
            for part in srcset.split(","):
                tok = part.strip().split(" ")[0].strip()
                if tok:
                    candidates.append(tok)

        for raw in candidates:
            value = self._clean_text(raw)
            if not value:
                continue
            if value.startswith("data:image"):
                continue
            return self._full_url(value)

        return ""

    def _extract_manga_cards(self, soup):
        cards_by_id = {}
        order = []

        def title_quality(title):
            value = self._clean_text(title)
            if not value:
                return 0
            score = 1
            if len(value) > 5:
                score += 1
            if not _CHAPTER_WORD_RE.search(value):
                score += 1
            return score

        for anchor in soup.select('a[href*="/manga/"]'):
            href = self._clean_text(anchor.get("href"))
            if "/manga/" not in href or "/chapters/" in href:
                continue

            full = self._full_url(href)
            path = (urlparse(full).path or "").strip()
            match = _MANGA_PATH_RE.search(path)
            if not match:
                continue

            manga_id = match.group(1)
            slug = match.group(2) or ""

            title_node = anchor.select_one("div.font-black, div.font-bold, h3, h4")
            if title_node is None and anchor.parent is not None:
                title_node = anchor.parent.select_one("div.font-black, div.font-bold, h3, h4")

            image_node = self._find_image_node(anchor)
            alt_title = self._title_from_image_alt(image_node.get("alt") if image_node else "")

            title = self._clean_text(
                (title_node.get_text(" ", strip=True) if title_node else "")
                or anchor.get("title")
                or alt_title
                or anchor.get_text(" ", strip=True)
                or slug
                or manga_id
            )
            if _CHAPTER_WORD_RE.search(title) and alt_title:
                title = alt_title
            image = self._best_image_url(image_node)

            candidate = {
                "id": manga_id,
                "mangaId": manga_id,
                "title": title or self._humanize_slug(slug or manga_id),
                "image": image,
            }

            existing = cards_by_id.get(manga_id)
            if existing is None:
                cards_by_id[manga_id] = candidate
                order.append(manga_id)
                continue

            if not existing.get("image") and candidate.get("image"):
                existing["image"] = candidate["image"]

            if title_quality(candidate.get("title")) > title_quality(existing.get("title")):
                existing["title"] = candidate["title"]

        return [cards_by_id[manga_id] for manga_id in order]

    def _latest_release_labels_for_series(self, manga_id):
        labels = {}
        series_key = self._clean_text(manga_id).strip()
        if not series_key:
            return labels

        try:
            resp = self._request("GET", f"{self.domain}/chapters")
            soup = make_soup(response_text(resp))
            for anchor in soup.select('a[href*="/chapters/"]'):
                href = self._clean_text(anchor.get("href"))
                if "/chapters/" not in href:
                    continue

                full = self._full_url(href)
                path = (urlparse(full).path or "").strip()
                marker = "/chapters/"
                marker_index = path.find(marker)
                if marker_index < 0:
                    continue

                chapter_id = path[marker_index + len(marker):].strip("/")
                if not chapter_id or not chapter_id.startswith(f"{series_key}-"):
                    continue

                parent = anchor.find_parent(["li", "tr", "article", "div"])
                row_text = " ".join(parent.stripped_strings) if parent else anchor.get_text(" ", strip=True)
                label = relative_time_label(row_text)
                if label and chapter_id not in labels:
                    labels[chapter_id] = label
        except Exception:
            pass

        return labels

    @cached("mangapill_get_home_sections_v2", ttl_seconds=900)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}

        try:
            chapters_resp = self._request("GET", f"{self.domain}/chapters")
            chapters_soup = make_soup(response_text(chapters_resp))
            sections["updated"] = self._extract_manga_cards(chapters_soup)[:140]
        except CloudflareBlockedError:
            raise
        except Exception:
            sections["updated"] = []

        try:
            home_resp = self._request("GET", f"{self.domain}/")
            home_soup = make_soup(response_text(home_resp))
            popular_cards = self._extract_manga_cards(home_soup)

            if sections["updated"]:
                seen = {str(row.get("id", "")) for row in sections["updated"]}
                popular_cards = [row for row in popular_cards if str(row.get("id", "")) not in seen]

            sections["popular"] = popular_cards[:140]
        except CloudflareBlockedError:
            raise
        except Exception:
            sections["popular"] = []

        if not sections["popular"] and sections["updated"]:
            sections["popular"] = sections["updated"][:80]

        sections["featured"] = (sections["popular"] or sections["updated"])[:12]
        return sections

    @cached("mangapill_get_latest_batch_v1", ttl_seconds=180)
    def get_latest_batch(self, offset=0, limit=30):
        safe_offset = max(0, int(offset or 0))
        safe_limit = max(1, int(limit or 30))

        latest_cards = self.get_home_page_sections().get("updated", [])
        cards = latest_cards[safe_offset: safe_offset + safe_limit]
        next_offset = safe_offset + len(cards)
        has_more = next_offset < len(latest_cards)

        return {
            "cards": cards,
            "hasMore": has_more,
            "nextOffset": next_offset,
        }

    @cached("mangapill_get_series_catalog_v1", ttl_seconds=21600)
    def get_series_catalog(self):
        catalog = []
        seen = set()

        def add_rows(rows):
            for row in rows:
                manga_id = self._clean_text(row.get("id"))
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                catalog.append(row)

        try:
            sections = self.get_home_page_sections()
            add_rows(sections.get("updated", []))
            add_rows(sections.get("popular", []))

            new_resp = self._request("GET", f"{self.domain}/mangas/new")
            new_soup = make_soup(response_text(new_resp))
            add_rows(self._extract_manga_cards(new_soup))
        except Exception:
            pass

        return catalog

    @cached("mangapill_get_manga_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        slug = self._clean_text(manga_id).strip("/")
        details = {"id": slug, "title": self._humanize_slug(slug), "image": "", "description": ""}

        try:
            resp = self._request("GET", f"{self.domain}/manga/{slug}")
            soup = make_soup(response_text(resp))

            path = (urlparse(resp.url).path or "").strip()
            match = _MANGA_ID_RE.search(path)
            if match:
                details["id"] = match.group(1)

            title_node = soup.select_one("h1")
            if title_node:
                details["title"] = self._clean_text(title_node.get_text(" ", strip=True)) or details["title"]

            desc_meta = soup.select_one('meta[name="description"]')
            if desc_meta and desc_meta.get("content"):
                details["description"] = self._clean_text(
                    make_soup(desc_meta.get("content")).get_text(" ", strip=True)
                )

            image_node = soup.select_one(
                'img[data-src*="/file/mangapill/i/"], '
                'img[src*="/file/mangapill/i/"], '
                'img[data-src*="/file/mangap/"], '
                'img[src*="/file/mangap/"]'
            )
            details["image"] = self._best_image_url(image_node)

            tags = first_nonempty(
                from_link_selectors(soup, ["div.mb-3 a[href*='genre=']"]),
                from_labeled_rows(soup),
                from_ld_json(soup),
            )
            details["description"] = append_marker(details["description"], tags, max_chars=0)
        except Exception:
            pass

        return details

    @cached("mangapill_get_chapters_v4", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        chapters = []
        seen = set()
        slug = self._clean_text(manga_id).strip("/")

        try:
            resp = self._request("GET", f"{self.domain}/manga/{slug}")
            soup = make_soup(response_text(resp))

            for anchor in soup.select('a[href*="/chapters/"]'):
                href = self._clean_text(anchor.get("href"))
                if "/chapters/" not in href:
                    continue

                full = self._full_url(href)
                path = (urlparse(full).path or "").strip()
                prefix = "/chapters/"
                idx = path.find(prefix)
                if idx < 0:
                    continue

                chapter_id = path[idx + len(prefix):].strip("/")
                if not chapter_id or chapter_id in seen:
                    continue

                name = self._clean_text(anchor.get("title") or anchor.get_text(" ", strip=True))
                if not name:
                    name = self._humanize_slug(chapter_id.split("/")[-1])
                parent = anchor.find_parent(["li", "tr", "article", "div"])
                row_text = " ".join(parent.stripped_strings) if parent else name
                name = append_release_label(name, row_text)

                seen.add(chapter_id)
                chapters.append({"id": chapter_id, "name": name})
        except Exception:
            pass

        if chapters:
            latest_labels = self._latest_release_labels_for_series(slug)
            if latest_labels:
                for chapter in chapters:
                    chapter_id = self._clean_text(chapter.get("id"))
                    if chapter_id in latest_labels:
                        chapter["name"] = append_release_label(
                            chapter.get("name", chapter_id), latest_labels[chapter_id]
                        )

        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        pages = []
        seen = set()

        normalized = self._clean_text(chapter_id).strip("/")
        if normalized.startswith("http://") or normalized.startswith("https://"):
            parsed_path = (urlparse(normalized).path or "").strip()
            marker = "/chapters/"
            marker_index = parsed_path.find(marker)
            if marker_index >= 0:
                normalized = parsed_path[marker_index + len(marker):].strip("/")

        if normalized.startswith("chapters/"):
            normalized = normalized[len("chapters/"):].strip("/")

        try:
            resp = self._request("GET", f"{self.domain}/chapters/{normalized}")
            soup = make_soup(response_text(resp))

            selectors = [
                "img.js-page[data-src]",
                "img.js-page[src]",
                "chapter-page img[data-src]",
                "chapter-page img[src]",
            ]

            for selector in selectors:
                for img in soup.select(selector):
                    url = self._clean_text(img.get("data-src") or img.get("src"))
                    if not url:
                        continue
                    url = self._full_url(url)
                    if not url or url in seen:
                        continue
                    seen.add(url)
                    pages.append(url)

            if not pages:
                found = _PILL_FILE_RE.findall(resp.text)
                for url in found:
                    if url in seen:
                        continue
                    seen.add(url)
                    pages.append(url)
        except Exception:
            pass

        return {"id": normalized, "mangaId": self._clean_text(manga_id), "pages": pages}

    @cached("mangapill_search_manga_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        raw_query = self._clean_text(query)
        if not raw_query:
            return []

        def norm(value):
            return _NORM_RE.sub(" ", self._clean_text(value).lower()).strip()

        query_norm = norm(raw_query)
        tokens = [token for token in query_norm.split(" ") if token]
        if not tokens:
            return []

        ranked = {}

        def score_row(title, manga_id):
            best = 0
            compact_query = query_norm.replace(" ", "")
            for candidate in (norm(title), norm(manga_id)):
                if not candidate:
                    continue

                if candidate == query_norm:
                    best = max(best, 1200)
                elif candidate.startswith(query_norm):
                    best = max(best, 950)
                elif query_norm in candidate:
                    best = max(best, 760)

                compact_candidate = candidate.replace(" ", "")
                if compact_query and compact_query in compact_candidate:
                    best = max(best, 820)

                hits = sum(1 for token in tokens if token in candidate)
                if hits:
                    token_score = hits * 120
                    if hits == len(tokens) and len(tokens) > 1:
                        token_score += 220
                    best = max(best, token_score)

            return best

        def upsert(row, source_bias=0):
            manga_id = self._clean_text(row.get("id"))
            if not manga_id:
                return

            title = self._clean_text(row.get("title")) or self._humanize_slug(manga_id)
            image = self._clean_text(row.get("image"))
            score = score_row(title, manga_id)
            if score <= 0:
                return

            score += source_bias
            existing = ranked.get(manga_id)
            candidate = {"id": manga_id, "mangaId": manga_id, "title": title, "image": image}

            if existing is None:
                ranked[manga_id] = {"score": score, "row": candidate}
                return

            if score > existing["score"]:
                existing["score"] = score
            if not existing["row"].get("image") and image:
                existing["row"]["image"] = image
            if len(title) > len(self._clean_text(existing["row"].get("title"))):
                existing["row"]["title"] = title

        try:
            search_resp = self._request("GET", f"{self.domain}/search", params={"q": raw_query})
            search_soup = make_soup(response_text(search_resp))
            for row in self._extract_manga_cards(search_soup):
                upsert(row, source_bias=120)
        except Exception:
            pass

        if not ranked:
            try:
                sections = self.get_home_page_sections()
                for row in sections.get("updated", []) or []:
                    upsert(row, source_bias=40)
                for row in sections.get("popular", []) or []:
                    upsert(row, source_bias=30)
            except Exception:
                pass

        if not ranked:
            try:
                for row in self.get_series_catalog()[:80]:
                    upsert(row, source_bias=10)
            except Exception:
                pass

        ordered = sorted(ranked.values(), key=lambda item: item.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:200]]

    def download_image(self, url):
        from ._cf import download_image_with_sessions

        sessions = [s for s in (self.cf_session, self.session) if s is not None]
        return download_image_with_sessions(
            sessions,
            url,
            referer=f"{self.domain}/",
            origin=self.domain,
            site_hint=self.SITE_TAG,
            timeout=self.timeout,
        )

    def close(self):
        for sess in (self.cf_session, self.session):
            if sess is None:
                continue
            try:
                sess.close()
            except Exception:
                pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._request("GET", f"{self.domain}/manga/{slug}"), offset=offset, limit=limit)
