import re
from html import unescape
from urllib.parse import urljoin, urlparse

from ._cf import build_sessions, download_image_with_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._time_utils import append_release_label
from .cache import cached
from ._http import make_soup, response_text
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors

_WS_RE = re.compile(r"\s+")
_SEARCH_NORM_RE = re.compile(r"[^a-z0-9]+")
_CHAPTER_PREFIX_RE = re.compile(r"^chapter\s+", re.IGNORECASE)
_IMG_EXT_RE = re.compile(r"\.(?:jpg|jpeg|png|webp)(?:\?|$)")


def parse_mgeko_comments(payload, offset=0, limit=30):
    from ._comments import _plain, pack_comment_threads

    if not isinstance(payload, dict) or "comments" not in payload:
        return {"supported": False, "comments": [], "has_more": False}
    rows = payload.get("comments")
    if not isinstance(rows, list):
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    for row in rows:
        item = _mgeko_row(row, _plain)
        if item:
            parents.append(item)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    try:
        current = int(payload.get("current_page") or 1)
        last = int(payload.get("last_page") or 1)
    except (TypeError, ValueError):
        current, last = 1, 1
    if current < last:
        result["has_more"] = True
    return result


def _mgeko_row(row, plain):
    if not isinstance(row, dict):
        return None
    key = re.sub(r"[^A-Za-z0-9_-]", "", str(row.get("id") or ""))[:80]
    text = plain(str(row.get("data") or ""))
    if not key or not text:
        return None
    author = re.sub(r"\s+", " ", str(row.get("author") or "")).strip()
    try:
        likes = max(0, min(1_000_000, int(row.get("likes") or 0)))
    except (TypeError, ValueError):
        likes = 0
    replies = []
    for child in row.get("replies") or []:
        parsed = _mgeko_row(child, plain)
        if parsed:
            replies.append(parsed)
    return {
        "key": key,
        "author": (author or "Reader")[:80],
        "text": text,
        "likes": likes,
        "replies": replies,
    }


class Mgeko:
    SITE_TAG = "mgeko"

    _PLACEHOLDER_TOKENS = (
        "placeholder",
        "loading_api_transparent",
        "default-placeholder",
        "data:image",
    )

    _CHAPTER_IMAGE_SKIP_TOKENS = (
        "credits-mgeko",
        "/sponsor/",
        "loading_api_transparent",
        "default-placeholder",
        "data:image",
        "/static/",
    )

    def __init__(self):
        self.domain = "https://www.mgeko.cc"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            "mgeko",
            f"{self.domain}/",
            use_cloudscraper=True,
        )
        self.session.headers.setdefault("Origin", self.domain)
        self._sessions = [s for s in (self.cf_session, self.session) if s is not None]

    @staticmethod
    def _clean_text(value):
        text = unescape(str(value or ""))
        return _WS_RE.sub(" ", text).strip()

    @staticmethod
    def _humanize_slug(value):
        text = re.sub(r"[-_]+", " ", str(value or "")).strip()
        if not text:
            return "Untitled"
        return " ".join(part.capitalize() for part in text.split())

    def _full_url(self, path):
        value = self._clean_text(path)
        if not value:
            return ""
        if value.startswith("http://"):
            return "https://" + value[7:]
        if value.startswith("https://"):
            return value
        if value.startswith("//"):
            return f"https:{value}"
        return urljoin(f"{self.domain}/", value)

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _slug_from_href(self, href):
        path = (urlparse(self._full_url(href)).path or "").strip("/")
        if not path:
            return ""

        parts = [part for part in path.split("/") if part]
        if len(parts) < 2 or parts[0] != "manga":
            return ""

        slug = self._clean_text(parts[1]).lower()
        if not slug:
            return ""

        return slug

    @staticmethod
    def _normalize_reader_parts(path):
        parts = [part for part in str(path or "").strip("/").split("/") if part]
        if len(parts) >= 3 and parts[0] == "reader":
            return "/".join(parts[:3]).lower()
        if len(parts) >= 2 and parts[0] in {"en", "raw"}:
            return f"reader/{parts[0]}/{parts[1]}".lower()
        return ""

    def _best_image_url(self, img):
        if img is None:
            return ""

        candidates = [img.get("data-src"), img.get("src")]

        srcset = self._clean_text(img.get("srcset"))
        if srcset:
            for token in srcset.split(","):
                maybe = self._clean_text(token).split(" ")[0].strip()
                if maybe:
                    candidates.append(maybe)

        for raw in candidates:
            value = self._clean_text(raw)
            if not value:
                continue

            low = value.lower()
            if any(token in low for token in self._PLACEHOLDER_TOKENS):
                continue

            return self._full_url(value)

        return ""

    def _extract_cards_from_soup(self, soup):
        cards_by_id = {}
        order = []

        def title_quality(title):
            value = self._clean_text(title)
            if not value:
                return 0
            score = 1
            if len(value) > 4:
                score += 1
            if "chapter" not in value.lower():
                score += 2
            return score

        anchors = soup.select('a[href^="/manga/"], a[href*="mgeko.cc/manga/"]')
        for anchor in anchors:
            slug = self._slug_from_href(anchor.get("href"))
            if not slug:
                continue

            img = anchor.select_one("img")
            title_node = anchor.select_one("h4.novel-title, .novel-title")
            title = self._clean_text(
                anchor.get("title")
                or (title_node.get_text(" ", strip=True) if title_node else "")
                or (img.get("alt") if img else "")
                or anchor.get_text(" ", strip=True)
                or slug
            )
            image = self._best_image_url(img)

            candidate = {
                "id": slug,
                "mangaId": slug,
                "title": title or self._humanize_slug(slug),
                "image": image,
            }

            existing = cards_by_id.get(slug)
            if existing is None:
                cards_by_id[slug] = candidate
                order.append(slug)
                continue

            if not existing.get("image") and candidate.get("image"):
                existing["image"] = candidate["image"]

            if title_quality(candidate.get("title")) > title_quality(existing.get("title")):
                existing["title"] = candidate["title"]

        return [cards_by_id[slug] for slug in order]

    def _normalize_series_slug(self, manga_id):
        value = self._clean_text(manga_id)
        if not value:
            return ""

        if value.startswith("http://") or value.startswith("https://"):
            value = (urlparse(value).path or "").strip("/")

        parts = [part for part in value.strip("/").split("/") if part]
        if not parts:
            return ""

        if parts[0] == "manga" and len(parts) > 1:
            return parts[1].lower()

        return parts[0].lower()

    def _normalize_chapter_path(self, series_slug, chapter_id):
        value = self._clean_text(chapter_id)
        if not value:
            return ""

        if value.startswith("http://") or value.startswith("https://"):
            value = (urlparse(value).path or "").strip("/")

        normalized_reader = self._normalize_reader_parts(value)
        if normalized_reader:
            return normalized_reader

        value = value.strip("/").lower()
        if not value:
            return ""

        if value.startswith(f"{series_slug}-chapter-"):
            return f"reader/en/{value}"

        if value.startswith("chapter-"):
            return f"reader/en/{series_slug}-{value}"

        if "chapter-" in value:
            tail = value.split("/")[-1]
            return f"reader/en/{tail}"

        return ""

    @cached("mgeko_get_home_sections_v2", ttl_seconds=900)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}

        try:
            from concurrent.futures import ThreadPoolExecutor

            with ThreadPoolExecutor(max_workers=2) as pool:
                fut_u = pool.submit(self._request, "GET", f"{self.domain}/jumbo/manga/")
                fut_h = pool.submit(self._request, "GET", f"{self.domain}/")
                try:
                    updated_resp = fut_u.result(timeout=25)
                    sections["updated"] = self._extract_cards_from_soup(
                        make_soup(response_text(updated_resp))
                    )[:180]
                except CloudflareBlockedError:
                    raise
                except Exception:
                    sections["updated"] = []
                try:
                    home_resp = fut_h.result(timeout=25)
                    sections["popular"] = self._extract_cards_from_soup(
                        make_soup(response_text(home_resp))
                    )[:160]
                except CloudflareBlockedError:
                    raise
                except Exception:
                    sections["popular"] = []
        except CloudflareBlockedError:
            raise
        except Exception:
            sections["updated"] = []
            sections["popular"] = []

        if not sections["updated"]:
            sections["updated"] = sections["popular"][:180]

        if sections["updated"]:
            seen = {str(row.get("id", "")) for row in sections["updated"]}
            sections["popular"] = [row for row in sections["popular"] if str(row.get("id", "")) not in seen]

        if not sections["popular"] and sections["updated"]:
            sections["popular"] = sections["updated"][:10]

        sections["featured"] = (sections["popular"] or sections["updated"])[:15]
        return sections

    @cached("mgeko_latest_batch_v1", ttl_seconds=180)
    def get_latest_batch(self, offset=0, limit=30):
        safe_offset = max(0, int(offset or 0))
        safe_limit = max(1, min(int(limit or 30), 90))

        latest_rows = self.get_home_page_sections().get("updated", [])
        cards = latest_rows[safe_offset: safe_offset + safe_limit]
        next_offset = safe_offset + len(cards)
        has_more = next_offset < len(latest_rows)

        return {
            "cards": cards,
            "hasMore": has_more,
            "nextOffset": next_offset,
        }

    @cached("mgeko_series_catalog_v1", ttl_seconds=21600)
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
            add_rows(sections.get("featured", []))

            browse_resp = self._request("GET", f"{self.domain}/browse-comics/")
            browse_soup = make_soup(response_text(browse_resp))
            add_rows(self._extract_cards_from_soup(browse_soup))
        except Exception:
            pass

        return catalog

    @cached("mgeko_manga_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        slug = self._normalize_series_slug(manga_id)
        details = {
            "id": slug,
            "title": self._humanize_slug(slug),
            "image": "",
            "description": "",
        }

        if not slug:
            return details

        try:
            resp = self._request("GET", f"{self.domain}/manga/{slug}/")
            soup = make_soup(response_text(resp))

            title_node = soup.select_one("h1.novel-title, h1[itemprop='name'], h1")
            if title_node:
                details["title"] = self._clean_text(title_node.get_text(" ", strip=True)) or details["title"]

            image_meta = soup.select_one('meta[property="og:image"]')
            if image_meta and image_meta.get("content"):
                details["image"] = self._full_url(image_meta.get("content"))

            if not details["image"]:
                cover_img = soup.select_one("figure.cover img, img[data-src*='manga_covers'], img[src*='manga_covers']")
                details["image"] = self._best_image_url(cover_img)

            desc_node = soup.select_one("p.description")
            if desc_node:
                details["description"] = self._clean_text(desc_node.get_text(" ", strip=True))

            if not details["description"]:
                meta_desc = soup.select_one('meta[name="description"]')
                if meta_desc and meta_desc.get("content"):
                    details["description"] = self._clean_text(
                        make_soup(meta_desc.get("content")).get_text(" ", strip=True)
                    )

            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
                from_ld_json(soup),
            )
            details["description"] = append_marker(details["description"], tags, max_chars=0)
        except Exception:
            pass

        return details

    @staticmethod
    def _chapter_name_from_anchor(anchor, chapter_path):
        text = ""
        title_node = anchor.select_one("strong.chapter-title, .chapter-number")
        if title_node:
            text = title_node.get_text(" ", strip=True)
        if not text:
            text = anchor.get("title") or ""
        if not text:
            text = anchor.get_text(" ", strip=True)
        if not text:
            text = chapter_path.split("/")[-1]

        text = _CHAPTER_PREFIX_RE.sub("", str(text or "").strip())
        text = _CHAPTER_PREFIX_RE.sub("", text)
        return f"Chapter {text}".strip()

    @cached("mgeko_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        chapters = []
        seen = set()
        slug = self._normalize_series_slug(manga_id)

        if not slug:
            return chapters

        for url in (
            f"{self.domain}/manga/{slug}/all-chapters/",
            f"{self.domain}/manga/{slug}/",
        ):
            try:
                resp = self._request("GET", url)
                soup = make_soup(response_text(resp))

                anchors = soup.select('ul.chapter-list a[href*="/reader/"], a[href*="/reader/"]')
                for anchor in anchors:
                    chapter_path = self._normalize_chapter_path(slug, anchor.get("href"))
                    if not chapter_path or chapter_path in seen:
                        continue

                    seen.add(chapter_path)

                    name = self._chapter_name_from_anchor(anchor, chapter_path)
                    parent = anchor.find_parent(["li", "tr", "article", "div"])
                    release_node = parent.select_one("time.chapter-update, time") if parent else None
                    release_text = self._clean_text(release_node.get_text(" ", strip=True) if release_node else "")
                    release_dt = self._clean_text(release_node.get("datetime") if release_node else "")
                    hint = release_dt or release_text
                    if not hint and parent:
                        hint = " ".join(parent.stripped_strings)
                    name = append_release_label(name, hint)

                    chapters.append(
                        {
                            "id": chapter_path,
                            "name": name,
                        }
                    )
            except Exception:
                continue

            if chapters:
                break

        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        pages = []
        seen = set()
        series_slug = self._normalize_series_slug(manga_id)
        chapter_path = self._normalize_chapter_path(series_slug, chapter_id)

        if not chapter_path:
            return {
                "id": self._clean_text(chapter_id),
                "mangaId": series_slug,
                "pages": pages,
            }

        try:
            resp = self._request("GET", self._full_url(chapter_path))
            soup = make_soup(response_text(resp))

            for node in soup.select("#chapter-reader img, #chapter-reader source, img[id^='image-']"):
                raw = self._clean_text(node.get("data-src") or node.get("src"))
                if not raw and node.name == "source":
                    srcset = self._clean_text(node.get("srcset"))
                    if srcset:
                        raw = srcset.split(" ")[0].strip()
                if not raw:
                    continue

                full = self._full_url(raw)
                if not full:
                    continue

                low = full.lower()
                if any(token in low for token in self._CHAPTER_IMAGE_SKIP_TOKENS):
                    continue
                if full in seen:
                    continue

                if not _IMG_EXT_RE.search(low):
                    continue

                seen.add(full)
                pages.append(full)

            if not pages:
                found = re.findall(
                    r"https://[^\"'\s>]+\.(?:webp|png|jpg|jpeg)",
                    resp.text,
                    flags=re.IGNORECASE,
                )
                for raw in found:
                    full = self._full_url(raw)
                    low = full.lower()
                    if any(token in low for token in self._CHAPTER_IMAGE_SKIP_TOKENS):
                        continue
                    if full in seen:
                        continue
                    seen.add(full)
                    pages.append(full)
        except Exception:
            pass

        return {
            "id": chapter_path,
            "mangaId": series_slug,
            "pages": pages,
        }

    @cached("mgeko_search_manga_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        raw_query = self._clean_text(query)
        if not raw_query:
            return []

        def norm(value):
            return _SEARCH_NORM_RE.sub(" ", self._clean_text(value).lower()).strip()

        query_norm = norm(raw_query)
        query_compact = query_norm.replace(" ", "")
        tokens = [token for token in query_norm.split(" ") if token]
        if not tokens:
            return []

        ranked = {}

        def score_row(title, manga_id):
            best = 0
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
                if query_compact and query_compact in compact_candidate:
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
            candidate = {
                "id": manga_id,
                "mangaId": manga_id,
                "title": title,
                "image": image,
            }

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
            resp = self._request(
                "GET",
                f"{self.domain}/autocomplete",
                params={"term": raw_query},
                headers={
                    "X-Requested-With": "XMLHttpRequest",
                    "Referer": f"{self.domain}/",
                    "Accept": "text/html,*/*;q=0.8",
                },
            )
            soup = make_soup(response_text(resp))
            for row in self._extract_cards_from_soup(soup):
                upsert(row, source_bias=200)
        except Exception:
            pass

        if not ranked:
            try:
                sections = self.get_home_page_sections()
                for row in sections.get("updated", []):
                    upsert(row, source_bias=35)
                for row in sections.get("popular", []):
                    upsert(row, source_bias=25)
            except Exception:
                pass

        if not ranked:
            try:
                for row in self.get_series_catalog()[:260]:
                    upsert(row, source_bias=10)
            except Exception:
                pass

        ordered = sorted(ranked.values(), key=lambda item: item.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:220]]

    def download_image(self, url):
        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{self.domain}/",
            origin=self.domain,
            timeout=self.timeout,
            site_hint=self.SITE_TAG,
        )


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare
        from ._errors import CloudflareBlockedError

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            response = self._request(
                "GET",
                f"{self.domain}/cmt/get/comments/",
                params={"mode": "preview", "page": "1", "slug": slug, "sort": "top"},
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
        if isinstance(payload, dict):
            self._attach_mgeko_replies(payload, slug)
        return parse_mgeko_comments(payload, offset=offset, limit=limit)

    def _attach_mgeko_replies(self, payload, slug):
        from ._errors import CloudflareBlockedError

        for row in payload.get("comments") or []:
            if not isinstance(row, dict):
                continue
            if row.get("replies"):
                continue
            try:
                count = int(row.get("reply_count") or 0)
            except (TypeError, ValueError):
                count = 0
            if count <= 0 and not row.get("replies_deferred"):
                continue
            if count <= 0:
                continue
            try:
                response = self._request(
                    "GET",
                    f"{self.domain}/cmt/get/comments/",
                    params={
                        "mode": "replies",
                        "slug": slug,
                        "root_id": str(row.get("id") or ""),
                        "page": "1",
                    },
                )
                body = response.json()
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
            if isinstance(body, dict) and isinstance(body.get("replies"), list):
                row["replies"] = body["replies"]


SCRAPER_CLASS = Mgeko
