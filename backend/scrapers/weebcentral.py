import html
import re
from concurrent.futures import ThreadPoolExecutor
from urllib.parse import unquote

from .cache import cached
from ._cf import build_sessions, download_image_with_sessions, is_cloudflare_block, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import NON_CONTENT_IMAGE_SKIP, make_soup, response_text
from ._time_utils import append_release_label
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors

_FALLBACK_IMAGE_RE = re.compile(
    r'https://[^"\'< >\s]+\.(?:webp|png|jpg|jpeg)(?:\?[^"\'< >\s]*)?',
    re.IGNORECASE,
)
_WS_RE = re.compile(r"\s+")
_SERIES_ID_RE = re.compile(r"/series/([A-Za-z0-9]+)", re.IGNORECASE)
_CHAPTER_ID_RE = re.compile(r"/chapters/([A-Za-z0-9]+)", re.IGNORECASE)
_CHAPTER_ANCHOR_RE = re.compile(
    r"<a[^>]+href=[\"']([^\"']*/chapters/[^\"']+)[\"'][^>]*>(.*?)</a>",
    re.IGNORECASE | re.DOTALL,
)
_CHAPTER_DATETIME_RE = re.compile(r"datetime=[\"']([^\"']+)[\"']", re.IGNORECASE)
_STYLE_BLOCK_RE = re.compile(r"<style[^>]*>.*?</style>", re.IGNORECASE | re.DOTALL)
_SVG_BLOCK_RE = re.compile(r"<svg[^>]*>.*?</svg>", re.IGNORECASE | re.DOTALL)
_HTML_TAG_RE = re.compile(r"<[^>]+>")
_BRACE_BLOCK_RE = re.compile(r"\{[^}]*\}")
_ST_CLASS_RE = re.compile(r"\.st\d+[^;\s]*;?")
_LAST_READ_RE = re.compile(r"\bLast\s+Read\b.*$", re.IGNORECASE)
_ISO_TS_RE = re.compile(r"\b\d{4}-\d{2}-\d{2}T[0-9:.+-]+Z?\b")
_CHAPTER_LABEL_RE = re.compile(
    r"(Episode|Chapter)\s+\d+(?:\.\d+)?(?:\s*[-:]\s*[^|]+)?",
    re.IGNORECASE,
)
_COVER_SUFFIX_RE = re.compile(r"\s+cover$", re.IGNORECASE)
_SEARCH_NORM_RE = re.compile(r"[^a-z0-9]+")
_PROMO_DESC_RE = re.compile(
    r"read\s+.+\s+(manga|manhwa)\s+online\s+for\s+free\s+at\s+weeb\s+central",
    re.IGNORECASE,
)


_WEEB_LIKES_RE = re.compile(r"likes:\s*(\d+)")
_COMMENT_KEY_CLEAN_RE = re.compile(r"[^A-Za-z0-9_-]")


def parse_weebcentral_comments(html, offset=0, limit=30):
    from ._comments import pack_comment_threads

    if not isinstance(html, str) or not html.strip():
        return {"supported": False, "comments": [], "has_more": False}
    soup = make_soup(html)
    articles = [
        node for node in soup.select("article[id^=comment-]")
        if not str(node.get("id") or "").startswith("comment-view-more")
    ]
    if not articles and soup.select_one("[id^=comment-list-]") is None:
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    for article in articles:
        if article.find_parent("article") is not None:
            continue
        parsed = _weeb_article(article)
        if parsed:
            parents.append(parsed)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    if soup.select_one("[id^=comment-view-more]"):
        result["has_more"] = True
    return result


def _weeb_article(article):
    raw_id = str(article.get("id") or "")
    key = _COMMENT_KEY_CLEAN_RE.sub("", raw_id.split("comment-", 1)[-1])[:80]
    body = _weeb_owned(article, "p.whitespace-pre-wrap")
    text = _WS_RE.sub(" ", (body.get_text(" ", strip=True) if body else "")).strip()[:500]
    author_node = _weeb_owned(article, "span.font-semibold")
    author = _WS_RE.sub(" ", (author_node.get_text(" ", strip=True) if author_node else "")).strip()
    likes = 0
    for node in article.select("[x-data]"):
        if node.find_parent("article") not in (None, article):
            continue
        match = _WEEB_LIKES_RE.search(str(node.get("x-data") or ""))
        if match:
            likes = min(1_000_000, int(match.group(1)))
            break
    if not key or not text:
        return None
    replies = []
    for child in article.select("article[id^=comment-]"):
        if child.find_parent("article") is not article:
            continue
        parsed = _weeb_article(child)
        if parsed:
            replies.append(parsed)
    return {
        "key": key,
        "author": (author or "Reader")[:80],
        "text": text,
        "likes": likes,
        "replies": replies,
    }


def _weeb_owned(article, selector):
    for node in article.select(selector):
        if node.find_parent("article") in (None, article):
            return node
    return None


class WeebCentral:
    SITE_TAG = "weebcentral"

    def __init__(self):
        self.domain = "https://weebcentral.com"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            "weebcentral",
            f"{self.domain}/",
        )
        self.session.headers.setdefault(
            "Accept",
            "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        )
        if self.cf_session is not None:
            self.cf_session.headers.setdefault(
                "Accept",
                "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
            )

    def _full_url(self, path):
        value = (path or "").strip()
        if not value:
            return ""
        if value.startswith("http://") or value.startswith("https://"):
            return value
        if value.startswith("//"):
            return f"https:{value}"
        if value.startswith("/"):
            return f"{self.domain}{value}"
        return f"{self.domain}/{value}"

    def _request(self, method, path_or_url, **kwargs):
        url = path_or_url if str(path_or_url).startswith("http") else self._full_url(path_or_url)
        headers = kwargs.pop("headers", {}) or {}
        merged_headers = {
            "Referer": f"{self.domain}/",
            "Accept-Language": "en-US,en;q=0.9",
        }
        merged_headers.update(headers)
        kwargs["headers"] = merged_headers
        kwargs.setdefault("timeout", self.timeout)
        sessions = [self.session]
        if self.cf_session is not None and self.cf_session is not self.session:
            sessions.insert(0, self.cf_session)
        return request_with_fallback(sessions, method, url, **kwargs)

    @staticmethod
    def _extract_series_id(url):
        match = _SERIES_ID_RE.search(url or "")
        return match.group(1) if match else ""

    @staticmethod
    def _extract_chapter_id(url):
        match = _CHAPTER_ID_RE.search(url or "")
        return match.group(1) if match else ""

    @staticmethod
    def _slug_title_from_url(url):
        parts = [p for p in str(url or "").split("/") if p]
        if "series" not in parts:
            return ""
        idx = parts.index("series")
        if idx + 2 > len(parts):
            return ""
        slug = unquote(parts[idx + 2]).replace("-", " ").replace("_", " ").strip()
        return _WS_RE.sub(" ", slug)

    def _best_card_image(self, anchor, img=None):
        if img is None:
            img = anchor.select_one("img")
        if img is not None:
            for attr in ("src", "data-src", "data-lazy-src", "data-original"):
                value = (img.get(attr) or "").strip()
                if value:
                    return self._full_url(value)

        source = anchor.select_one("source[srcset]")
        if source is not None:
            srcset = (source.get("srcset") or "").strip()
            if srcset:
                return self._full_url(srcset.split(",")[0].strip().split(" ")[0])

        return ""

    @staticmethod
    def _title_quality(title):
        value = (title or "").strip()
        if not value:
            return 0
        score = 1
        if "chapter" not in value.lower():
            score += 2
        if len(value) > 8:
            score += 1
        return score

    @staticmethod
    def _clean_card_title(title, fallback):
        value = _COVER_SUFFIX_RE.sub("", (title or "").strip()).strip()
        if not value:
            value = (fallback or "").strip()
        return value or "Untitled"

    def _extract_series_cards(self, soup):
        cards_by_id = {}
        order = []

        for anchor in soup.select('a[href*="/series/"]'):
            href = self._full_url(anchor.get("href") or "")
            href_low = href.lower()
            if "/series/random" in href_low:
                continue
            if "/chapters/" in href_low:
                continue

            manga_id = self._extract_series_id(href)
            if not manga_id:
                continue

            img = anchor.select_one("img")
            alt_title = (img.get("alt") if img else "") or ""
            text_title = anchor.get_text(" ", strip=True)
            slug_title = self._slug_title_from_url(href)
            title = self._clean_card_title(alt_title or text_title or slug_title, manga_id)
            image = self._best_card_image(anchor, img)

            candidate = {
                "id": manga_id,
                "mangaId": manga_id,
                "title": title,
                "image": image,
            }

            existing = cards_by_id.get(manga_id)
            if existing is None:
                cards_by_id[manga_id] = candidate
                order.append(manga_id)
                continue

            if (not existing.get("image")) and image:
                existing["image"] = image
            if self._title_quality(title) > self._title_quality(existing.get("title")):
                existing["title"] = title

        return [cards_by_id[manga_id] for manga_id in order]

    @staticmethod
    def _clean_description(text):
        value = _WS_RE.sub(" ", (text or "").strip())
        if not value:
            return ""
        if _PROMO_DESC_RE.search(value):
            return ""
        return value

    @staticmethod
    def _clean_chapter_name(text, chapter_id):
        name = html.unescape(text or "")
        if "<" in name:
            name = _STYLE_BLOCK_RE.sub(" ", name)
            name = _SVG_BLOCK_RE.sub(" ", name)
            name = _HTML_TAG_RE.sub(" ", name)
        if "{" in name:
            name = _BRACE_BLOCK_RE.sub(" ", name)
        name = _ST_CLASS_RE.sub(" ", name)
        name = _LAST_READ_RE.sub("", name)
        name = _ISO_TS_RE.sub("", name)
        name = _WS_RE.sub(" ", name).strip(" -|\t\r\n")

        if not name:
            return chapter_id

        label_match = _CHAPTER_LABEL_RE.search(name)
        if label_match:
            return label_match.group(0).strip()

        return name

    def _extract_chapter_rows_from_html(self, html_text):
        rows = []
        seen = set()

        if not html_text:
            return rows

        label_budget = 120

        for match in _CHAPTER_ANCHOR_RE.finditer(html_text):
            href = self._full_url(match.group(1) or "")
            chapter_id = self._extract_chapter_id(href)
            if not chapter_id or chapter_id in seen:
                continue

            seen.add(chapter_id)
            raw_anchor_html = match.group(2)
            name = self._clean_chapter_name(raw_anchor_html, chapter_id)

            if label_budget > 0 and raw_anchor_html:
                lowered = raw_anchor_html.lower()
                if "datetime=" in lowered:
                    datetime_values = _CHAPTER_DATETIME_RE.findall(raw_anchor_html)
                    if datetime_values:
                        name = append_release_label(name or chapter_id, *datetime_values)
                        label_budget -= 1
                elif " ago" in lowered:
                    name = append_release_label(name or chapter_id, raw_anchor_html)
                    label_budget -= 1

            rows.append({"id": chapter_id, "name": name or chapter_id})

        return rows

    @cached("weebcentral_get_home_page_sections_v3", ttl_seconds=10800)
    def get_home_page_sections(self):
        sections = {"updated": [], "popular": [], "featured": []}
        seen_updated = set()
        seen_popular = set()

        def _append(target, seen, rows):
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                target.append(row)

        try:
            with ThreadPoolExecutor(max_workers=2) as pool:
                home_fut = pool.submit(self._request, "GET", "/")
                upd_fut = pool.submit(
                    self._request,
                    "GET",
                    "/hot-updates",
                    headers={"Referer": f"{self.domain}/"},
                )
                try:
                    home_resp = home_fut.result()
                except CloudflareBlockedError:
                    raise
                except Exception:
                    home_resp = None
                try:
                    updates_resp = upd_fut.result()
                except CloudflareBlockedError:
                    raise
                except Exception:
                    updates_resp = None

            if home_resp is not None and getattr(home_resp, "ok", False):
                home_cards = self._extract_series_cards(make_soup(response_text(home_resp)))
                _append(sections["popular"], seen_popular, home_cards)

            if updates_resp is not None and getattr(updates_resp, "ok", False):
                update_cards = self._extract_series_cards(make_soup(response_text(updates_resp)))
                _append(sections["updated"], seen_updated, update_cards)

            if len(sections["updated"]) < 18:
                _append(sections["updated"], seen_updated, sections["popular"])

            if len(sections["popular"]) == 0:
                _append(sections["popular"], seen_popular, sections["updated"])

            sections["featured"] = (sections["popular"] or sections["updated"])[:12]
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return sections

    @cached("weebcentral_latest_pool_v1", ttl_seconds=900)
    def _get_latest_pool(self):
        latest = []
        seen = set()

        def _add(rows):
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                latest.append(row)

        try:
            sections = self.get_home_page_sections()
            _add(sections.get("updated", []))
            _add(sections.get("popular", []))

            stale_pages = 0
            target_count = 80
            for page in range(2, 5):
                if len(latest) >= target_count:
                    break

                before = len(latest)
                page_paths = [
                    f"/hot-updates?page={page}",
                    f"/hot-updates?paged={page}",
                ]

                for path in page_paths:
                    try:
                        resp = self._request("GET", path, headers={"Referer": f"{self.domain}/hot-updates"})
                        if is_cloudflare_block(resp):
                            raise CloudflareBlockedError("Cloudflare blocked request")
                        if not resp.ok:
                            continue
                        _add(self._extract_series_cards(make_soup(response_text(resp))))
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue

                if len(latest) == before:
                    stale_pages += 1
                    if stale_pages >= 1:
                        break
                else:
                    stale_pages = 0
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return latest

    def get_latest_batch(self, offset=0, limit=30):
        safe_offset = max(0, int(offset or 0))
        safe_limit = max(1, min(int(limit or 30), 80))

        latest = self._get_latest_pool()
        cards = latest[safe_offset: safe_offset + safe_limit]
        next_offset = safe_offset + len(cards)
        has_more = next_offset < len(latest)

        return {
            "cards": cards,
            "hasMore": has_more,
            "nextOffset": next_offset,
        }

    @cached("weebcentral_get_series_catalog_v1", ttl_seconds=21600)
    def get_series_catalog(self):
        catalog = []
        seen = set()

        def _add(rows):
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                catalog.append(row)

        try:
            sections = self.get_home_page_sections()
            _add(sections.get("updated", []))
            _add(sections.get("popular", []))

            for path in ("/hot-updates", "/"):
                try:
                    resp = self._request("GET", path)
                    if is_cloudflare_block(resp):
                        raise CloudflareBlockedError("Cloudflare blocked request")
                    if not resp.ok:
                        continue
                    _add(self._extract_series_cards(make_soup(response_text(resp))))
                except CloudflareBlockedError:
                    raise
                except Exception:
                    continue
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return catalog

    @cached("weebcentral_get_manga_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        details = {"id": manga_id, "title": manga_id, "image": "", "description": ""}

        try:
            resp = self._request("GET", f"/series/{manga_id}")
            if not resp.ok:
                return details

            soup = make_soup(response_text(resp))

            title_node = soup.select_one("h1")
            if title_node is not None:
                details["title"] = title_node.get_text(" ", strip=True)

            if not details["title"]:
                og_title = soup.select_one('meta[property="og:title"]')
                if og_title is not None:
                    og_val = (og_title.get("content") or "").strip()
                    details["title"] = re.sub(r"\s*\|\s*weeb\s+central$", "", og_val, flags=re.IGNORECASE).strip()

            image_node = soup.select_one('meta[property="og:image"]')
            if image_node is not None:
                details["image"] = self._full_url(image_node.get("content") or "")

            if not details["image"]:
                img = soup.select_one("picture img, img")
                if img is not None:
                    details["image"] = self._full_url(img.get("src") or img.get("data-src") or "")

            desc_candidates = []
            for node in soup.select("section p, article p, .prose p"):
                text = self._clean_description(node.get_text(" ", strip=True))
                if text:
                    desc_candidates.append(text)

            if not desc_candidates:
                og_desc = soup.select_one('meta[property="og:description"]')
                if og_desc is not None:
                    og_text = self._clean_description(og_desc.get("content") or "")
                    if og_text:
                        desc_candidates.append(og_text)

            if desc_candidates:
                details["description"] = max(desc_candidates, key=len)

            tags = first_nonempty(
                from_link_selectors(soup, ["a[href*='included_tag']"]),
                from_labeled_rows(soup),
                from_ld_json(soup),
            )
            details["description"] = append_marker(details["description"], tags, max_chars=0)
        except Exception:
            pass

        return details

    @cached("weebcentral_get_chapters_v4", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        chapters = []
        series_id = str(manga_id or "").strip()
        if not series_id:
            return chapters

        try:
            series_url = f"{self.domain}/series/{series_id}"

            full_resp = self._request(
                "GET",
                f"/series/{series_id}/full-chapter-list",
                headers={"Referer": series_url},
            )
            if full_resp.ok and full_resp.text:
                full_rows = self._extract_chapter_rows_from_html(full_resp.text)
                if full_rows:
                    chapters = full_rows

            if not chapters:
                series_resp = self._request("GET", f"/series/{series_id}")
                if not series_resp.ok:
                    return chapters

                series_url = (series_resp.url or series_url).split("#", 1)[0]
                if "?" in series_url:
                    series_url = series_url.split("?", 1)[0]
                if series_url.endswith("/"):
                    series_url = series_url.rstrip("/")

                resolved_series_id = self._extract_series_id(series_url) or series_id

                chapters.extend(self._extract_chapter_rows_from_html(series_resp.text))

                if not chapters or resolved_series_id != series_id:
                    full_resp = self._request(
                        "GET",
                        f"/series/{resolved_series_id}/full-chapter-list",
                        headers={"Referer": series_url},
                    )
                    if full_resp.ok and full_resp.text:
                        full_rows = self._extract_chapter_rows_from_html(full_resp.text)
                        if full_rows:
                            chapters = full_rows

            deduped = []
            seen = set()
            for row in chapters:
                chapter_id = str(row.get("id", "")).strip()
                if not chapter_id or chapter_id in seen:
                    continue
                seen.add(chapter_id)
                deduped.append(
                    {
                        "id": chapter_id,
                        "name": str(row.get("name") or chapter_id).strip() or chapter_id,
                    }
                )

            chapters = deduped
        except Exception:
            pass

        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        pages = []
        seen_pages = set()
        chapter_url = f"{self.domain}/chapters/{chapter_id}"

        try:
            images_resp = self._request(
                "GET",
                f"/chapters/{chapter_id}/images",
                params={
                    "is_prev": "False",
                    "current_page": "1",
                    "reading_style": "long_strip",
                },
                headers={"Referer": chapter_url},
            )

            if images_resp.ok and "/400" not in (images_resp.url or ""):
                soup = make_soup(images_resp.text)
                for img in soup.select("img"):
                    src = (img.get("src") or img.get("data-src") or "").strip()
                    if not src:
                        continue
                    low = src.lower()
                    if "broken_image" in low or "/static/images/" in low:
                        continue
                    src = self._full_url(src)
                    if src not in seen_pages:
                        seen_pages.add(src)
                        pages.append(src)
        except Exception:
            return {
                "id": chapter_id,
                "mangaId": manga_id,
                "pages": pages,
            }

        if not pages:
            try:
                chapter_resp = self._request(
                    "GET",
                    chapter_url,
                    headers={"Referer": f"{self.domain}/series/{manga_id}"},
                )
                chapter_html = chapter_resp.text if chapter_resp.ok else ""
            except Exception:
                chapter_html = ""

            if chapter_html:
                found = _FALLBACK_IMAGE_RE.findall(chapter_html)
                for url in found:
                    low = url.lower()
                    if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                        continue
                    if url not in seen_pages:
                        seen_pages.add(url)
                        pages.append(url)

        payload = {
            "id": chapter_id,
            "mangaId": manga_id,
            "pages": pages,
        }

        return payload

    def download_image(self, url):
        sessions = (
            [self.cf_session, self.session]
            if self.cf_session and self.cf_session != self.session
            else [self.session]
        )
        return download_image_with_sessions(
            sessions,
            url,
            referer=f"{self.domain}/",
            origin=self.domain,
            timeout=self.timeout,
            site_hint=self.SITE_TAG,
        )

    @cached("weebcentral_search_manga_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = (query or "").strip()
        if not q_raw:
            return []

        def _norm(value):
            return _SEARCH_NORM_RE.sub(" ", (value or "").lower()).strip()

        q_norm = _norm(q_raw)
        q_compact = q_norm.replace(" ", "")
        tokens = [token for token in q_norm.split(" ") if token]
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

            title = str(row.get("title", "") or "").strip() or manga_id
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
            quick_resp = self._request(
                "POST",
                "/search/simple?location=main",
                data={"text": q_raw, "display_mode": "Full Display"},
                headers={"Referer": f"{self.domain}/search"},
            )
            if quick_resp.ok:
                quick_cards = self._extract_series_cards(make_soup(quick_resp.text))
                for card in quick_cards:
                    _upsert(card, source_bias=140)

            max_quick_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
            if not ranked or (len(ranked) < 4 and max_quick_score < 700):
                full_resp = self._request(
                    "GET",
                    "/search/data",
                    params={"text": q_raw, "display_mode": "Full Display"},
                    headers={"Referer": f"{self.domain}/search"},
                )
                if full_resp.ok and "/400" not in (full_resp.url or ""):
                    full_cards = self._extract_series_cards(make_soup(full_resp.text))
                    for card in full_cards:
                        _upsert(card, source_bias=120)

            pre_section_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
            if not ranked or pre_section_score < 400:
                sections = self.get_home_page_sections()
                for row in sections.get("updated", []):
                    _upsert(row, source_bias=22)
                for row in sections.get("popular", []):
                    _upsert(row, source_bias=18)

            good_results = sum(1 for entry in ranked.values() if entry.get("score", 0) > 900)
            if not ranked or good_results < 2:
                max_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
                needs_catalog_boost = len(ranked) < 2 or max_score < 400
                if needs_catalog_boost:
                    for row in self.get_series_catalog()[:320]:
                        _upsert(row, source_bias=8)
        except Exception:
            return []

        ordered = sorted(ranked.values(), key=lambda entry: entry.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:200]]


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare
        from ._errors import CloudflareBlockedError
        from ._http import response_text

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            response = self._request(
                "GET",
                f"/comments/contents/{slug}",
                params={"content_type": "series"},
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(response)
        try:
            html = response_text(response)
        except Exception:
            html = getattr(response, "text", "") or ""
        return parse_weebcentral_comments(html, offset=offset, limit=limit)
