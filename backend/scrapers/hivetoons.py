import json
import re
from html import unescape
from urllib.parse import urljoin

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import NON_CONTENT_IMAGE_SKIP, make_soup, response_text
from ._time_utils import append_release_label
from ._genres import append_marker, first_nonempty, from_api_items, from_labeled_rows, from_ld_json, from_link_selectors


def _json_object(response):
    from ._comments import _raise_if_cloudflare

    if response is None:
        return None
    _raise_if_cloudflare(response)
    try:
        payload = response.json()
    except Exception:
        return None
    return payload if isinstance(payload, dict) else None


class HiveToons:

    SITE_TAG = "hivetoons"
    DOMAIN = "https://hivetoons.org"
    API_BASE = "https://api.hivetoons.org"
    PER_PAGE = 18
    _FALLBACK_SCAN_MAX_CHAPTERS = 8

    def __init__(self):
        self.domain = self.DOMAIN
        self.api_base = self.API_BASE
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            use_cloudscraper=True,
        )
        self._sessions = [s for s in (self.cf_session, self.session) if s is not None]
        self._api_headers = {
            "Referer": f"{self.domain}/",
            "Accept": "application/json,text/plain,*/*",
            "Cache-Control": "max-age=60",
        }

    def _full_url(self, path):
        value = (path or "").strip()
        if not value:
            return ""
        if value.startswith("http://"):
            return "https://" + value[7:]
        if value.startswith("https://"):
            return value
        if value.startswith("//"):
            return f"https:{value}"
        if value.startswith("/"):
            return f"{self.domain}{value}"
        return urljoin(f"{self.domain}/", value)

    def _request(self, method, url, **kwargs):
        headers = dict(self._api_headers)
        headers.update(kwargs.pop("headers", {}) or {})
        kwargs["headers"] = headers
        kwargs.setdefault("timeout", self.timeout)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _api_get(self, path, params=None):
        url = path if str(path).startswith("http") else f"{self.api_base}{path}"
        try:
            resp = self._request("GET", url, params=params or {})
        except CloudflareBlockedError:
            raise
        except Exception:
            return {}
        if not resp.ok:
            return {}
        try:
            payload = resp.json()
        except Exception:
            return {}
        return payload if isinstance(payload, dict) else {}

    @cached("hivetoons_api_query_v1", ttl_seconds=1800)
    def _cached_api_query(self, page, per_page, search_term, order_by, order_direction):
        params = {
            "page": max(1, int(page or 1)),
            "perPage": max(1, min(int(per_page or self.PER_PAGE), 60)),
            "searchTerm": (search_term or "").strip(),
            "orderBy": order_by,
            "orderDirection": order_direction,
        }
        payload = self._api_get("/api/query", params=params)
        posts = payload.get("posts") if isinstance(payload.get("posts"), list) else []
        total_count = int(payload.get("totalCount") or 0)
        return posts, total_count

    @cached("hivetoons_api_post_v1", ttl_seconds=1800)
    def _fetch_post(self, manga_id):
        slug = self._normalize_manga_id(manga_id)
        if not slug:
            return {}
        payload = self._api_get("/api/post", params={"postSlug": slug})
        post = payload.get("post") if isinstance(payload.get("post"), dict) else {}
        return post if isinstance(post, dict) else {}

    @cached("hivetoons_api_chapter_v1", ttl_seconds=900)
    def _fetch_chapter_payload(self, chapter_id):
        value = self._clean_text(chapter_id).strip()
        if not value or not value.isdigit():
            return {}
        payload = self._api_get("/api/chapter", params={"chapterId": value})
        return payload if isinstance(payload, dict) else {}

    @staticmethod
    def _clean_text(value):
        text = unescape(str(value or ""))
        return re.sub(r"\s+", " ", text).strip()

    @staticmethod
    def _humanize_slug(value):
        text = re.sub(r"[-_]+", " ", str(value or "")).strip()
        if not text:
            return "Untitled"
        return " ".join(part.capitalize() for part in text.split())

    def _normalize_manga_id(self, manga_id):
        value = self._clean_text(manga_id).strip("/")
        if "/series/" in value:
            value = value.split("/series/", 1)[1]
        value = value.split("?", 1)[0].strip("/")
        if value.startswith("chapter-"):
            return ""
        return value.split("/")[0]

    def _normalize_chapter_id(self, chapter_id):
        value = self._clean_text(chapter_id).strip()
        if not value:
            return ""
        if value.isdigit():
            return value
        if "/series/" in value:
            value = value.rstrip("/").split("/")[-1]
        return value.strip("/")

    def _post_to_card(self, post):
        if not isinstance(post, dict):
            return None
        if post.get("isNovel"):
            return None

        slug = self._clean_text(post.get("slug"))
        if not slug or slug.startswith("chapter-"):
            return None

        title = self._clean_text(post.get("postTitle")) or self._humanize_slug(slug)
        image = self._clean_text(post.get("featuredImage"))
        if image.startswith("/"):
            image = self._full_url(image)

        return {
            "id": slug,
            "mangaId": slug,
            "title": title,
            "image": image,
        }

    def _query_posts(
        self,
        page=1,
        per_page=None,
        search_term="",
        order_by="lastChapterAddedAt",
        order_direction="desc",
    ):
        return self._cached_api_query(
            page,
            per_page or self.PER_PAGE,
            search_term,
            order_by,
            order_direction,
        )

    @staticmethod
    def _dedupe_cards(rows):
        seen = set()
        out = []
        for row in rows or []:
            manga_id = str(row.get("id", "")).strip()
            if not manga_id or manga_id in seen:
                continue
            seen.add(manga_id)
            out.append(row)
        return out

    def _description_from_post(self, post):
        if not isinstance(post, dict):
            return ""

        parts = []
        content = self._clean_text(post.get("postContent"))
        if content:
            parts.append(make_soup(content).get_text(" ", strip=True))

        alt_titles = self._clean_text(post.get("alternativeTitles"))
        if alt_titles:
            parts.append(f"Alternative Names: {alt_titles}")

        return "\n\n".join(part for part in parts if part).strip()

    def _chapter_name(self, chapter):
        number = chapter.get("number")
        title = self._clean_text(chapter.get("title"))
        slug = self._clean_text(chapter.get("slug"))

        if number is None:
            base = title or self._humanize_slug(slug)
        else:
            number_text = str(number).rstrip("0").rstrip(".") if isinstance(number, float) else str(number)
            base = f"Chapter {number_text}"
            if title and "chapter" not in title.lower():
                base = f"{base} - {title}"

        if chapter.get("isLocked") or chapter.get("isAccessible") is False:
            base = f"🔒 {base}"

        return append_release_label(base, chapter.get("createdAt"), title)

    def _resolve_chapter_numeric_id(self, manga_id, chapter_id):
        normalized = self._normalize_chapter_id(chapter_id)
        if normalized.isdigit():
            return normalized

        slug = self._normalize_manga_id(manga_id)
        if not slug or not normalized:
            return ""

        payload = self._api_get("/api/post", params={"postSlug": slug})
        post = payload.get("post") if isinstance(payload.get("post"), dict) else {}
        candidates = list(post.get("chapters") or [])
        if not candidates:
            candidates = self._fetch_flight_chapters(slug)
        for chapter in candidates:
            if not isinstance(chapter, dict):
                continue
            if self._clean_text(chapter.get("slug")) == normalized:
                cid = chapter.get("id")
                if cid is not None:
                    return str(cid).strip()
        return ""

    _FLIGHT_CHAPTER_RE = re.compile(
        r"\{id:(\d+),slug:\"([^\"]+)\",number:([^,}]+),"
        r"title:\"((?:[^\"\\]|\\.)*)\",chapterStatus:\"([A-Z]+)\""
    )
    _FLIGHT_CREATED_RE = re.compile(r"createdAt:\"([^\"]+)\"")
    _FLIGHT_FLAG_RES = {
        key: re.compile(rf"{key}:(!0|!1|true|false)")
        for key in ("isPermanentlyLocked", "isShortLinkLocked", "isLocked")
    }

    @classmethod
    def _extract_flight_chapters(cls, html_text):
        found = []
        text = html_text or ""
        for match in cls._FLIGHT_CHAPTER_RE.finditer(text):
            cid, slug, number_raw, title_raw, status = match.groups()
            window_end = text.find("{id:", match.end())
            if window_end < 0 or window_end - match.start() > 1500:
                window_end = match.start() + 1500
            window = text[match.start(): window_end]
            created = cls._FLIGHT_CREATED_RE.search(window)
            flags = {}
            for key, rx in cls._FLIGHT_FLAG_RES.items():
                hit = rx.search(window)
                flags[key] = hit.group(1) in ("!0", "true") if hit else False
            try:
                number = float(number_raw)
            except (TypeError, ValueError):
                number = number_raw
            title = title_raw.replace('\\"', '"').replace("\\\\", "\\")
            locked = bool(flags.get("isLocked"))
            found.append({
                "id": int(cid),
                "slug": slug,
                "number": number,
                "title": title,
                "chapterStatus": status,
                "createdAt": created.group(1) if created else "",
                "isPermanentlyLocked": flags.get("isPermanentlyLocked", False),
                "isShortLinkLocked": flags.get("isShortLinkLocked", False),
                "isLocked": locked,
                "isAccessible": not locked,
            })
        return found

    @cached("hivetoons_flight_chapters_v1", ttl_seconds=1800)
    def _fetch_flight_chapters(self, slug):
        slug = self._normalize_manga_id(slug)
        if not slug:
            return []
        try:
            resp = self._request("GET", f"{self.domain}/series/{slug}")
            return self._extract_flight_chapters(response_text(resp))
        except Exception:
            return []

    @staticmethod
    def _chapter_is_readable(chapter):
        if not isinstance(chapter, dict):
            return False
        if chapter.get("isPermanentlyLocked") or chapter.get("isShortLinkLocked"):
            return False
        if chapter.get("isLocked") or chapter.get("isAccessible") is False:
            return False
        return True

    def _pages_from_api(self, chapter_payload):
        chapter = chapter_payload.get("chapter") if isinstance(chapter_payload, dict) else {}
        if not isinstance(chapter, dict):
            return []

        if not self._chapter_is_readable(chapter):
            return []

        images = chapter.get("images") if isinstance(chapter.get("images"), list) else []
        rows = []
        for image in images:
            if not isinstance(image, dict):
                continue
            url = self._clean_text(
                image.get("url") or image.get("imageUrl") or image.get("src")
            ).replace(" ", "%20")
            if not url:
                continue
            order = image.get("order")
            try:
                order_val = int(order)
            except (TypeError, ValueError):
                order_val = 10_000_000
            rows.append((order_val, url))

        if not rows:
            return []

        rows.sort(key=lambda item: item[0])
        pages = []
        seen = set()
        for _, url in rows:
            if url in seen:
                continue
            seen.add(url)
            pages.append(url)
        return pages

    def _pages_from_html(self, manga_id, chapter_id):
        slug = self._normalize_manga_id(manga_id)
        chapter_slug = self._normalize_chapter_id(chapter_id)
        if not slug or not chapter_slug or chapter_slug.isdigit():
            return []

        url = f"{self.domain}/series/{slug}/{chapter_slug}"
        try:
            resp = self._request(
                "GET",
                url,
                headers={"Referer": f"{self.domain}/series/{slug}"},
            )
        except Exception:
            return []

        pages = []
        seen = set()
        pattern = re.compile(
            rf"https://storage\.hivetoon\.com/public/upload/series/{re.escape(slug)}/[^\"'<>\\s&;]+/page-[^\"'<>\\s&;]*\\.(?:webp|png|jpg|jpeg)",
            flags=re.IGNORECASE,
        )

        for match in pattern.findall(resp.text or ""):
            clean = match.replace("&quot;", "").strip()
            if not clean or clean in seen:
                continue
            low = clean.lower()
            if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                continue
            seen.add(clean)
            pages.append(clean)

        if pages:
            pages.sort(
                key=lambda value: int(m.group(1))
                if (m := re.search(r"page-(\d+)", value, flags=re.IGNORECASE))
                else 10_000_000,
            )
        return pages

    @cached("hivetoons_home_v1", ttl_seconds=14400)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}

        try:
            latest_posts, _ = self._query_posts(
                page=1,
                per_page=36,
                order_by="lastChapterAddedAt",
                order_direction="desc",
            )
            popular_posts, _ = self._query_posts(
                page=1,
                per_page=24,
                order_by="totalViews",
                order_direction="desc",
            )

            updated = []
            popular = []
            for post in latest_posts:
                card = self._post_to_card(post)
                if card:
                    updated.append(card)
            for post in popular_posts:
                card = self._post_to_card(post)
                if card:
                    popular.append(card)

            sections["updated"] = self._dedupe_cards(updated)
            sections["popular"] = self._dedupe_cards(popular)
            sections["featured"] = sections["popular"][:12]

            if not sections["popular"] and sections["updated"]:
                sections["popular"] = sections["updated"][:10]
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return sections

    def _collect_paged_cards(
        self,
        *,
        per_page,
        max_pages,
        stale_limit,
        order_by,
        order_direction,
        stop_count=None,
    ):
        cards = []
        seen = set()

        try:
            page = 1
            stale = 0
            while page <= max_pages:
                if stop_count is not None and len(cards) >= stop_count:
                    break
                posts, total_count = self._query_posts(
                    page=page,
                    per_page=per_page,
                    order_by=order_by,
                    order_direction=order_direction,
                )
                before = len(cards)
                for post in posts:
                    card = self._post_to_card(post)
                    if not card:
                        continue
                    manga_id = card["id"]
                    if manga_id in seen:
                        continue
                    seen.add(manga_id)
                    cards.append(card)

                if len(cards) == before:
                    stale += 1
                    if stale >= stale_limit:
                        break
                else:
                    stale = 0

                if not posts or page * per_page >= total_count:
                    break
                page += 1
        except Exception:
            pass

        return cards

    @cached("hivetoons_latest_pool_v1", ttl_seconds=900)
    def _get_latest_pool(self):
        return self._collect_paged_cards(
            per_page=36,
            max_pages=12,
            stale_limit=2,
            order_by="lastChapterAddedAt",
            order_direction="desc",
        )

    def get_latest_batch(self, offset=0, limit=30):
        safe_offset = max(0, int(offset or 0))
        safe_limit = max(1, min(int(limit or 30), 80))
        required_count = safe_offset + safe_limit + 1
        latest = self._collect_paged_cards(
            per_page=36,
            max_pages=12,
            stale_limit=2,
            order_by="lastChapterAddedAt",
            order_direction="desc",
            stop_count=required_count,
        )

        cards = latest[safe_offset: safe_offset + safe_limit]
        next_offset = safe_offset + len(cards)
        has_more = next_offset < len(latest)

        return {
            "cards": cards,
            "hasMore": has_more,
            "nextOffset": next_offset,
        }

    @cached("hivetoons_catalog_v1", ttl_seconds=43200)
    def get_series_catalog(self):
        return self._collect_paged_cards(
            per_page=60,
            max_pages=40,
            stale_limit=3,
            order_by="postTitle",
            order_direction="asc",
        )

    @cached("hivetoons_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        slug = self._normalize_manga_id(manga_id)
        details = {
            "id": slug,
            "title": self._humanize_slug(slug),
            "image": "",
            "description": "",
        }

        try:
            post = self._fetch_post(slug)
            if post:
                details["id"] = self._clean_text(post.get("slug")) or details["id"]
                details["title"] = self._clean_text(post.get("postTitle")) or details["title"]
                details["image"] = self._clean_text(post.get("featuredImage")) or details["image"]
                details["description"] = self._description_from_post(post)

            if not details["image"] or not details["description"]:
                resp = self._request("GET", f"{self.domain}/series/{details['id']}")
                soup = make_soup(response_text(resp))
                if not details["description"]:
                    for script in soup.select('script[type="application/ld+json"]'):
                        try:
                            data = json.loads(script.string or "")
                        except Exception:
                            continue
                        graph = data.get("@graph") if isinstance(data, dict) else None
                        nodes = graph if isinstance(graph, list) else [data]
                        for node in nodes:
                            if not isinstance(node, dict):
                                continue
                            desc = self._clean_text(node.get("description"))
                            if desc:
                                details["description"] = make_soup(desc).get_text(" ", strip=True)
                                break
                        if details["description"]:
                            break
                if not details["image"]:
                    og = soup.select_one('meta[property="og:image"]')
                    if og and og.get("content"):
                        details["image"] = self._clean_text(og.get("content"))

            tags: list = []
            if isinstance(post, dict) and post:
                for key in ("genres", "tags", "categories", "genre_list"):
                    found = from_api_items(post.get(key))
                    if found:
                        tags = found
                        break
            if not tags:
                try:
                    fallback_soup = soup
                except NameError:
                    fallback_soup = None
                if fallback_soup is not None:
                    tags = first_nonempty(
                        from_labeled_rows(fallback_soup),
                        from_link_selectors(fallback_soup, ["a[href*='/genre/']", ".genres a"]),
                        from_ld_json(fallback_soup),
                    )
            details["description"] = append_marker(details.get("description") or "", tags, max_chars=0)
        except Exception:
            pass

        if details["image"].startswith("/"):
            details["image"] = self._full_url(details["image"])
        return details

    @cached("hivetoons_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = self._normalize_manga_id(manga_id)
        chapters = []

        try:
            post = self._fetch_post(slug)
            rows = post.get("chapters") if isinstance(post.get("chapters"), list) else []
            if not rows:
                rows = self._fetch_flight_chapters(slug)

            seen = set()
            for chapter in rows:
                if not isinstance(chapter, dict):
                    continue
                if self._clean_text(chapter.get("chapterStatus")) != "PUBLIC":
                    continue
                if chapter.get("isLocked") or chapter.get("isAccessible") is False:
                    continue

                chapter_id = chapter.get("id")
                chapter_slug = self._clean_text(chapter.get("slug"))
                if chapter_id is None and not chapter_slug:
                    continue

                key = str(chapter_id) if chapter_id is not None else chapter_slug
                if key in seen:
                    continue
                seen.add(key)

                chapters.append(
                    {
                        "id": str(chapter_id) if chapter_id is not None else chapter_slug,
                        "name": self._chapter_name(chapter),
                    }
                )
        except Exception:
            pass

        return chapters

    def _chapter_slug_for_lookup(self, manga_id, chapter_id, numeric_id=""):
        chapter_slug = self._normalize_chapter_id(chapter_id)
        if chapter_slug and not chapter_slug.isdigit():
            return chapter_slug

        slug = self._normalize_manga_id(manga_id)
        lookup_id = numeric_id or chapter_slug
        if not slug or not lookup_id or not str(lookup_id).isdigit():
            return chapter_slug

        post = self._fetch_post(slug)
        for chapter in post.get("chapters") or []:
            if not isinstance(chapter, dict):
                continue
            if str(chapter.get("id")) == str(lookup_id):
                return self._clean_text(chapter.get("slug"))
        return chapter_slug

    def get_chapter_details(self, manga_id, chapter_id):
        slug = self._normalize_manga_id(manga_id)
        numeric_id = self._resolve_chapter_numeric_id(slug, chapter_id)
        pages = []

        if numeric_id:
            pages = self._pages_from_api(self._fetch_chapter_payload(numeric_id))

        if not pages:
            chapter_slug = self._chapter_slug_for_lookup(slug, chapter_id, numeric_id)
            if chapter_slug:
                pages = self._pages_from_html(slug, chapter_slug)

        if not pages:
            post = self._fetch_post(slug)
            candidates = list(post.get("chapters") or [])
            if not candidates:
                candidates = self._fetch_flight_chapters(slug)
            by_ref = {}
            for chapter in candidates:
                if not isinstance(chapter, dict):
                    continue
                cid = chapter.get("id")
                if cid is not None:
                    by_ref.setdefault(str(cid).strip(), chapter)
                cslug = self._clean_text(chapter.get("slug"))
                if cslug:
                    by_ref.setdefault(cslug, chapter)
            ordered = []
            for ref in (self._normalize_chapter_id(chapter_id), str(numeric_id or "").strip()):
                hit = by_ref.get(ref) if ref else None
                if hit is not None and hit not in ordered:
                    ordered.append(hit)
            for chapter in candidates:
                if len(ordered) >= self._FALLBACK_SCAN_MAX_CHAPTERS:
                    break
                if chapter not in ordered:
                    ordered.append(chapter)
            seen_ids = set()
            for chapter in ordered:
                if not isinstance(chapter, dict) or not self._chapter_is_readable(chapter):
                    continue
                cid = chapter.get("id")
                if cid is None or cid in seen_ids:
                    continue
                seen_ids.add(cid)
                pages = self._pages_from_api(self._fetch_chapter_payload(str(cid)))
                if pages:
                    break

        return {
            "id": chapter_id,
            "mangaId": slug,
            "pages": pages,
        }

    @cached("hivetoons_search_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = self._clean_text(query)
        if not q_raw:
            return []

        def _norm(value):
            return re.sub(r"[^a-z0-9]+", " ", (value or "").lower()).strip()

        q_norm = _norm(q_raw)
        q_compact = q_norm.replace(" ", "")
        tokens = [t for t in q_norm.split(" ") if t]
        if not q_norm:
            return []

        def _score(title, manga_id):
            best = 0
            for candidate in (_norm(title), _norm(manga_id)):
                if not candidate:
                    continue
                if candidate == q_norm:
                    best = max(best, 1200)
                elif candidate.startswith(q_norm):
                    best = max(best, 950)
                elif q_norm in candidate:
                    best = max(best, 760)
                compact = candidate.replace(" ", "")
                if q_compact and q_compact in compact:
                    best = max(best, 820)
                if tokens:
                    hits = sum(1 for token in tokens if token in candidate)
                    if hits:
                        token_score = hits * 120
                        if hits == len(tokens) and len(tokens) > 1:
                            token_score += 220
                        best = max(best, token_score)
            return best

        ranked = {}

        def _upsert(row, source_bias=0):
            manga_id = str(row.get("id", "")).strip()
            if not manga_id:
                return
            title = str(row.get("title", "") or "").strip() or self._humanize_slug(manga_id)
            image = str(row.get("image", "") or "").strip()
            score = _score(title, manga_id)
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
            if len(title) > len(str(existing["row"].get("title", ""))):
                existing["row"]["title"] = title

        try:
            posts, _total_count = self._query_posts(
                page=1,
                per_page=60,
                search_term=q_raw,
                order_by="lastChapterAddedAt",
                order_direction="desc",
            )
            for post in posts:
                card = self._post_to_card(post)
                if card:
                    _upsert(card, source_bias=140)

            pre_fallback_score = max(
                (entry.get("score", 0) for entry in ranked.values()),
                default=0,
            )
            if len(ranked) < 5 or pre_fallback_score < 820:
                page = 1
                stale_pages = 0
                while page <= 12:
                    posts, total_count = self._query_posts(
                        page=page,
                        per_page=self.PER_PAGE,
                        order_by="lastChapterAddedAt",
                        order_direction="desc",
                    )
                    before = len(ranked)
                    for post in posts:
                        card = self._post_to_card(post)
                        if card:
                            _upsert(card, source_bias=24)
                    best = max(
                        (entry.get("score", 0) for entry in ranked.values()),
                        default=0,
                    )
                    if len(ranked) >= 12 and best >= 820:
                        break
                    if len(ranked) == before:
                        stale_pages += 1
                        if stale_pages >= 2:
                            break
                    else:
                        stale_pages = 0
                    if not posts or page * self.PER_PAGE >= total_count:
                        break
                    page += 1
        except Exception:
            return []

        ordered = sorted(ranked.values(), key=lambda entry: entry.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:200]]

    def download_image(self, url):
        from ._cf import download_image_with_sessions

        return download_image_with_sessions(
            self._sessions,
            (url or "").split("#", 1)[0],
            referer=f"{self.domain}/",
            origin=self.domain,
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
        from ._comments import guarded_page_comments, parse_post_ratings

        slug = self._normalize_manga_id(manga_id)
        if not slug or "/" in slug or ".." in slug:
            return {"supported": False, "comments": [], "has_more": False}
        fallback = lambda: guarded_page_comments(
            lambda: self._request("GET", f"{self.domain}/series/{slug}"),
            offset=offset,
            limit=limit,
            request=self._request,
        )
        api_root = getattr(self, "api_base", None) or self.API_BASE
        post = _json_object(self._request(
            "GET",
            f"{api_root}/api/post",
            params={"postSlug": slug},
            headers={"Accept": "application/json", "Referer": f"{self.domain}/"},
        ))
        series = post.get("post") if isinstance(post, dict) else None
        if not isinstance(series, dict) or series.get("reviewsEnabled") is False:
            return fallback()
        post_id = str(series.get("id") or "")
        if not re.fullmatch(r"\d{1,12}", post_id):
            return fallback()
        listed = _json_object(self._request(
            "GET",
            f"{api_root}/api/posts/ratings",
            params={"postID": post_id, "page": 1, "limit": 30, "sort": "most_helpful"},
            headers={"Accept": "application/json", "Referer": f"{self.domain}/"},
        ))
        if not isinstance(listed, dict) or "ratings" not in listed:
            raise RuntimeError("hive ratings failed")
        return parse_post_ratings(listed, offset=offset, limit=limit)


SCRAPER_CLASS = HiveToons
