import re
from html import unescape
from urllib.parse import urljoin, urlparse

from .cache import cached
from ._cf import build_sessions, download_image_with_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import make_soup, response_text
from ._genres import append_marker, first_nonempty, from_api_items, from_labeled_rows, from_ld_json, from_link_selectors
from ._time_utils import relative_time_label

_WS_RE = re.compile(r"\s+")
_DASH_RE = re.compile(r"[-_]+")
_SEARCH_NORM_RE = re.compile(r"[^a-z0-9]+")
_CHAPTER_TITLE_RE = re.compile(r"^chapter\s+\d", flags=re.IGNORECASE)
_DATE_TITLE_RE = re.compile(r"\b20\d{2}-\d{2}-\d{2}\b")


def parse_qimanhwa_comments(payload, replies_by_parent=None, offset: int = 0, limit: int = 30) -> dict:
    """Map GET /api/v1/series/{slug}/comments. Replies come from GET /comments/{id}/replies."""
    from ._comments import non_negative_likes, pack_comment_threads, _plain

    if not isinstance(payload, dict) or not isinstance(payload.get("data"), list):
        return {"supported": False, "comments": [], "has_more": False}
    replies_by_parent = replies_by_parent or {}
    parents = []
    for row in payload["data"]:
        item = _qimanhwa_row(row, _plain, non_negative_likes)
        if item is None or item.get("parent_id"):
            continue
        item["replies"] = []
        for child in replies_by_parent.get(item["key"]) or []:
            reply = _qimanhwa_row(child, _plain, non_negative_likes)
            if reply is not None:
                item["replies"].append(reply)
        parents.append(item)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    try:
        current = int(payload.get("current") or 1)
        total_pages = int(payload.get("totalPages") or 1)
    except (TypeError, ValueError):
        current, total_pages = 1, 1
    if payload.get("next") or current < total_pages:
        result["has_more"] = True
    return result


def _qimanhwa_row(row, plain, likes_of):
    if not isinstance(row, dict) or row.get("deletedAt"):
        return None
    status = str(row.get("status") or "APPROVED").upper()
    if status != "APPROVED":
        return None
    key = re.sub(r"[^A-Za-z0-9_-]", "", str(row.get("id") or ""))[:80]
    text = plain(str(row.get("content") or ""))
    if not key or not text:
        return None
    author = row.get("author") if isinstance(row.get("author"), dict) else {}
    name = str(author.get("displayName") or author.get("username") or "")
    name = re.sub(r"\s+", " ", name).strip()
    parent_id = re.sub(r"[^A-Za-z0-9_-]", "", str(row.get("parentId") or ""))[:80]
    return {
        "key": key,
        "author": (name or "Reader")[:80],
        "text": text,
        "likes": likes_of(row.get("upvotes")),
        "replies": [],
        "parent_id": parent_id,
        "reply_count": row.get("replyCount") or 0,
    }


class QiManhwa:
    SITE_TAG = "qimanhwa"

    def __init__(self):
        self.domain = "https://qimanga.com"
        self.api_base = "https://api.qimanga.com/api/v1"
        self.timeout = 8

        self.session, self.cf_session, ua = build_sessions(
            "qimanhwa",
            f"{self.domain}/",
            extra_cookie_names=("cf_cookies_qimanhwa.json", "cf_cookies_qiscans.json"),
        )

        headers = {
            "User-Agent": ua,
            "Referer": f"{self.domain}/",
            "Origin": self.domain,
            "Accept": "application/json,text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        }

        for s in (self.session, self.cf_session):
            if s is not None:
                s.headers.update(headers)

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
        sessions = [self.session]
        if self.cf_session is not None:
            sessions.insert(0, self.cf_session)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(sessions, method, url, **kwargs)

    def _json_get(self, path_or_url, params=None):
        base = getattr(self, "api_base", "https://api.qimanga.com/api/v1")
        url = path_or_url if path_or_url.startswith("http") else f"{base}{path_or_url}"
        try:
            resp = self._request("GET", url, params=params)
        except CloudflareBlockedError:
            raise
        except Exception:
            return {}
        if not resp.ok:
            return {}
        try:
            return resp.json()
        except Exception:
            return {}

    @staticmethod
    def _dedupe_cards(cards):
        seen = set()
        deduped = []
        for row in cards:
            manga_id = str(row.get("id", "")).strip()
            if not manga_id or manga_id in seen:
                continue
            seen.add(manga_id)
            deduped.append(row)
        return deduped

    def _to_card(self, item):
        slug = self._clean_text(item.get("slug"))
        if not slug:
            return None

        title = self._clean_text(item.get("title")) or self._humanize_slug(slug)
        image = self._clean_text(item.get("cover"))

        return {
            "id": slug,
            "mangaId": slug,
            "title": title,
            "image": image,
        }

    @staticmethod
    def _relative_time_label(value):
        return relative_time_label(value) or ""

    def _normalize_series_slug(self, manga_id):
        value = self._clean_text(manga_id).strip("/")
        if "/series/" in value:
            value = value.split("/series/", 1)[1]
        if "/chapters/" in value:
            value = value.split("/chapters/", 1)[0]
        value = value.split("?", 1)[0].strip("/")
        return value

    @staticmethod
    def _is_series_search_row(slug, title):
        slug_value = str(slug or "").strip().lower()
        title_value = str(title or "").strip()
        if not slug_value:
            return False
        if "/chapters/" in slug_value or slug_value.startswith("chapter-"):
            return False
        if _CHAPTER_TITLE_RE.match(title_value):
            return False
        if _DATE_TITLE_RE.search(title_value):
            return False
        return True

    def _normalize_chapter_slug(self, chapter_id):
        value = self._clean_text(chapter_id).strip("/")
        if value.startswith("http://") or value.startswith("https://"):
            path = (urlparse(value).path or "").strip("/")
            value = path
        if "/chapters/" in value:
            value = value.split("/chapters/", 1)[1]
        value = value.split("/", 1)[0].strip("/")
        return value

    def _cards_from_items(self, items):
        cards = []
        if not isinstance(items, list):
            return cards
        for item in items:
            card = self._to_card(item)
            if card is not None:
                cards.append(card)
        return cards

    @cached("qimanhwa_get_home_sections_v2", ttl_seconds=300)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}

        try:
            home = self._json_get("/home")
            latest = self._json_get("/home/latest", params={"page": 1, "perPage": 36})

            updated_cards = []
            for item in latest.get("data", []) if isinstance(latest, dict) else []:
                card = self._to_card(item)
                if card is not None:
                    updated_cards.append(card)

            featured_cards = []
            for key in ("banners", "pinned", "editorsPick", "newSeries"):
                values = home.get(key, []) if isinstance(home, dict) else []
                featured_cards.extend(self._cards_from_items(values))

            values = home.get("popular", []) if isinstance(home, dict) else []
            popular_cards = self._cards_from_items(values)

            sections["updated"] = self._dedupe_cards(updated_cards)[:180]
            sections["featured"] = self._dedupe_cards(featured_cards)[:24]
            sections["popular"] = self._dedupe_cards(popular_cards)[:180]

            if not sections["popular"]:
                sections["popular"] = sections["updated"][:80]
            if not sections["featured"]:
                sections["featured"] = (sections["popular"] or sections["updated"])[:12]
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return sections

    @cached("qimanhwa_get_latest_batch_v2", ttl_seconds=180)
    def get_latest_batch(self, offset=0, limit=30):
        safe_offset = max(0, int(offset or 0))
        safe_limit = max(1, min(int(limit or 30), 60))

        page = (safe_offset // safe_limit) + 1
        payload = self._json_get("/home/latest", params={"page": page, "perPage": safe_limit})

        cards = []
        for item in payload.get("data", []) if isinstance(payload, dict) else []:
            card = self._to_card(item)
            if card is not None:
                cards.append(card)

        cards = self._dedupe_cards(cards)
        next_offset = safe_offset + len(cards)
        has_more = bool(payload.get("next")) if isinstance(payload, dict) else False

        return {
            "cards": cards,
            "hasMore": has_more,
            "nextOffset": next_offset,
        }

    @cached("qimanhwa_get_series_catalog_v2", ttl_seconds=21600)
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

            per_page = 60
            stale = 0
            for page in range(1, 3):
                payload = self._json_get("/series", params={"page": page, "perPage": per_page})
                rows = payload.get("data", []) if isinstance(payload, dict) else []
                if not isinstance(rows, list) or not rows:
                    stale += 1
                    if stale >= 2:
                        break
                    continue

                before = len(catalog)
                for item in rows:
                    card = self._to_card(item)
                    if card is not None:
                        add_rows([card])

                if len(catalog) == before:
                    stale += 1
                    if stale >= 2:
                        break
                else:
                    stale = 0

                next_page = payload.get("next") if isinstance(payload, dict) else None
                if not next_page:
                    break
        except Exception:
            pass

        return catalog

    @cached("qimanhwa_get_manga_details_v2", ttl_seconds=43200)
    def get_manga_details(self, manga_id):
        slug = self._normalize_series_slug(manga_id)
        details = {
            "id": slug,
            "title": self._humanize_slug(slug),
            "image": "",
            "description": "",
        }

        try:
            payload = self._json_get(f"/series/{slug}")
            payload_tags: list = []
            if isinstance(payload, dict) and payload:
                for key in ("genres", "tags", "categories", "genre_list"):
                    found = from_api_items(payload.get(key))
                    if found:
                        payload_tags = found
                        break
            if isinstance(payload, dict) and payload:
                details["id"] = self._clean_text(payload.get("slug")) or details["id"]
                details["title"] = self._clean_text(payload.get("title")) or details["title"]
                details["image"] = self._clean_text(payload.get("cover"))

                desc_html = self._clean_text(payload.get("description"))
                if desc_html:
                    details["description"] = self._clean_text(
                        make_soup(desc_html).get_text(" ", strip=True)
                    )

            page_soup = None
            if not details.get("description") or not details.get("image"):
                page = self._request("GET", f"{self.domain}/series/{details['id']}")
                page_soup = make_soup(response_text(page))

                if not details.get("title"):
                    h1 = page_soup.select_one("h1")
                    if h1:
                        details["title"] = self._clean_text(h1.get_text(" ", strip=True))

                if not details.get("description"):
                    meta = page_soup.select_one('meta[name="description"]')
                    if meta and meta.get("content"):
                        details["description"] = self._clean_text(meta.get("content"))

                if not details.get("image"):
                    img = page_soup.select_one('img[src*="/upload/"]')
                    if img:
                        details["image"] = self._clean_text(img.get("src") or img.get("data-src"))

            tags = list(payload_tags)
            if not tags and page_soup is not None:
                tags = first_nonempty(
                    from_labeled_rows(page_soup),
                    from_link_selectors(page_soup, ["a[href*='/genre/']", ".genres a"]),
                    from_ld_json(page_soup),
                )
            details["description"] = append_marker(details.get("description") or "", tags, max_chars=0)
        except Exception:
            pass

        return details

    @cached("qimanhwa_get_chapters_v3", ttl_seconds=900)
    def get_chapters(self, manga_id):
        slug = self._normalize_series_slug(manga_id)
        chapters = []

        try:
            rows = []
            page = 1
            per_page = 100

            while True:
                payload = self._json_get(
                    f"/series/{slug}/chapters",
                    params={"page": page, "perPage": per_page},
                )
                data = payload.get("data", []) if isinstance(payload, dict) else []
                if not isinstance(data, list) or not data:
                    break

                rows.extend(data)
                if not payload.get("next"):
                    break
                page += 1
                if page > 8:
                    break

            seen = set()
            for row in rows:
                chapter_slug = self._clean_text(row.get("slug"))
                if not chapter_slug or chapter_slug in seen:
                    continue

                seen.add(chapter_slug)
                chapter_number = row.get("number")
                chapter_title = self._clean_text(row.get("title"))
                created_at = row.get("createdAt")
                relative = self._relative_time_label(created_at)

                if chapter_number is None:
                    name = chapter_title or self._humanize_slug(chapter_slug)
                else:
                    if isinstance(chapter_number, float):
                        number_text = str(chapter_number).rstrip("0").rstrip(".")
                    else:
                        number_text = str(chapter_number)
                    name = f"Chapter {number_text}"
                    if chapter_title and "chapter" not in chapter_title.lower():
                        name = f"{name} - {chapter_title}"

                if relative:
                    name = f"{name}  [{relative}]"

                chapters.append(
                    {
                        "id": chapter_slug,
                        "name": name,
                    }
                )

            if chapters:
                return chapters

            page = self._request("GET", f"{self.domain}/series/{slug}")
            soup = make_soup(response_text(page))
            for anchor in soup.select('a[href*="/series/"][href*="/chapters/"]'):
                href = self._clean_text(anchor.get("href"))
                if "/chapters/" not in href:
                    continue
                ch_slug = href.rsplit("/chapters/", 1)[-1].strip("/")
                if not ch_slug or ch_slug in seen:
                    continue

                seen.add(ch_slug)
                text = self._clean_text(anchor.get_text(" ", strip=True)) or self._humanize_slug(ch_slug)
                if text.lower().startswith("read first"):
                    continue
                chapters.append({"id": ch_slug, "name": text})
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return chapters

    def download_image(self, url: str):
        sessions = [self.session]
        if getattr(self, "cf_session", None) is not None:
            sessions.insert(0, self.cf_session)
        return download_image_with_sessions(
            sessions,
            url,
            referer=f"{self.domain}/",
            origin=self.domain,
            timeout=self.timeout,
            site_hint=self.SITE_TAG,
        )

    def get_chapter_details(self, manga_id, chapter_id):
        series_slug = self._normalize_series_slug(manga_id)
        chapter_slug = self._normalize_chapter_slug(chapter_id)
        pages = []
        seen = set()

        try:
            detail = self._json_get(f"/series/{series_slug}/chapters/{chapter_slug}")
            images = detail.get("images") if isinstance(detail, dict) else None
            rows = []
            if isinstance(images, list):
                for image in images:
                    if not isinstance(image, dict):
                        continue
                    full = self._full_url(self._clean_text(image.get("url")))
                    if not full or full in seen:
                        continue
                    try:
                        order = int(image.get("order"))
                    except (TypeError, ValueError):
                        order = 10_000_000
                    seen.add(full)
                    rows.append((order, full))
            if rows:
                rows.sort(key=lambda item: item[0])
                return {
                    "id": chapter_slug,
                    "mangaId": series_slug,
                    "pages": [url for _, url in rows],
                }
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        try:
            chapter_url = f"{self.domain}/series/{series_slug}/chapters/{chapter_slug}"
            resp = self._request("GET", chapter_url)
            soup = make_soup(response_text(resp))

            for img in soup.select("img.r-page-img[src], img.r-page-img[data-src]"):
                raw = self._clean_text(img.get("src") or img.get("data-src"))
                if not raw:
                    continue
                full = self._full_url(raw)
                if not full or full in seen:
                    continue
                seen.add(full)
                pages.append(full)

            if not pages:
                pattern = rf"https://[^\"'\s>]+/upload/series/{re.escape(series_slug)}/[^\"'\s>]+\.(?:webp|png|jpg|jpeg)"
                found = re.findall(pattern, resp.text, flags=re.IGNORECASE)
                for raw in found:
                    full = self._full_url(raw)
                    if full in seen:
                        continue
                    seen.add(full)
                    pages.append(full)

        except Exception:
            pass

        return {
            "id": chapter_slug,
            "mangaId": series_slug,
            "pages": pages,
        }

    @cached("qimanhwa_search_manga_v3", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        raw_query = self._clean_text(query)
        if not raw_query:
            return []

        def norm(value):
            return _SEARCH_NORM_RE.sub(" ", self._clean_text(value).lower()).strip()

        query_norm = norm(raw_query)
        tokens = [token for token in query_norm.split(" ") if token]
        if not tokens:
            return []

        ranked = {}
        compact_query = query_norm.replace(" ", "")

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
            if not self._is_series_search_row(manga_id, title):
                return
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
            api_search = self._json_get("/series/search", params={"q": raw_query, "page": 1, "perPage": 30})
            api_rows = api_search.get("data", []) if isinstance(api_search, dict) else []
            if isinstance(api_rows, list):
                for item in api_rows:
                    card = self._to_card(item)
                    if card is not None:
                        upsert(card, source_bias=120)
        except CloudflareBlockedError:
            pass
        except Exception:
            pass

        try:
            wp_search_params = [
                {"s": raw_query, "post_type": "wp-manga"},
                {"s": raw_query},
            ]
            for params in wp_search_params:
                try:
                    resp = self._request("GET", f"{self.domain}/", params=params)
                    soup = make_soup(response_text(resp))
                    for anchor in soup.select('a[href*="/series/"]'):
                        href = self._clean_text(anchor.get("href"))
                        if "/series/" not in href or "/chapters/" in href:
                            continue
                        slug = href.rsplit("/series/", 1)[-1].split("/", 1)[0].strip("/")
                        if not slug:
                            continue
                        img = anchor.select_one("img")
                        title = self._clean_text(
                            anchor.get("title")
                            or (img.get("alt") if img else "")
                            or anchor.get_text(" ", strip=True)
                        ) or self._humanize_slug(slug)
                        image = self._clean_text(img.get("src") or img.get("data-src") or "") if img else ""
                        upsert({"id": slug, "mangaId": slug, "title": title, "image": image}, source_bias=120)
                except CloudflareBlockedError:
                    raise
                except Exception:
                    continue

                max_direct_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
                if ranked and max_direct_score >= 700:
                    break
                if len(ranked) >= 6:
                    break
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        pre_section_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
        if not ranked or pre_section_score < 400:
            try:
                sections = self.get_home_page_sections()
                for row in sections.get("updated", []):
                    upsert(row, source_bias=45)
                for row in sections.get("popular", []):
                    upsert(row, source_bias=30)
                for row in sections.get("featured", []):
                    upsert(row, source_bias=25)
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        max_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
        if len(ranked) < 4 or max_score < 700:
            try:
                for row in self.get_series_catalog()[:260]:
                    upsert(row, source_bias=12)
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        ordered = sorted(ranked.values(), key=lambda item: item.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:220]]


    def get_series_comments(self, manga_id, offset=0, limit=30):
        slug = self._normalize_series_slug(manga_id)
        if not slug or "/" in slug or ".." in slug:
            return {"supported": False, "comments": [], "has_more": False}
        series = self._json_get(f"/series/{slug}")
        if not isinstance(series, dict) or series.get("commentsEnabled") is not True:
            return {"supported": False, "comments": [], "has_more": False}
        collected = []
        seen = set()
        last = None
        for page in range(1, 4):
            payload = self._json_get(
                f"/series/{slug}/comments",
                params={"page": page, "perPage": 30, "sort": "top"},
            )
            rows = payload.get("data") if isinstance(payload, dict) else None
            if not isinstance(rows, list):
                raise RuntimeError("qimanhwa comments failed")
            last = payload
            added = 0
            for row in rows:
                key = str(row.get("id") if isinstance(row, dict) else "")
                if not key or key in seen:
                    continue
                seen.add(key)
                collected.append(row)
                added += 1
            if added == 0 or len(collected) >= 30:
                break
            try:
                current = int(payload.get("current") or page)
                total_pages = int(payload.get("totalPages") or page)
            except (TypeError, ValueError):
                break
            if not payload.get("next") and current >= total_pages:
                break
        merged = dict(last or {})
        merged["data"] = collected
        replies = {}
        for row in collected:
            if not isinstance(row, dict) or row.get("deletedAt"):
                continue
            if str(row.get("status") or "APPROVED").upper() != "APPROVED":
                continue
            try:
                reply_count = int(row.get("replyCount") or 0)
            except (TypeError, ValueError):
                reply_count = 0
            if reply_count <= 0:
                continue
            key = re.sub(r"[^A-Za-z0-9_-]", "", str(row.get("id") or ""))[:80]
            if not key:
                continue
            child = self._json_get(f"/comments/{key}/replies", params={"sort": "oldest"})
            child_rows = child.get("data") if isinstance(child, dict) else None
            if isinstance(child_rows, list):
                replies[key] = child_rows
        return parse_qimanhwa_comments(merged, replies, offset=offset, limit=limit)
