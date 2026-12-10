import gzip
import re
from html import unescape
from urllib.parse import urljoin, urlparse

from .cache import cached
from ._cf import build_sessions, is_cloudflare_block, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import manga_slug_from_href, normalize_asset_url, make_soup
from ._time_utils import append_release_label, relative_time_label
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors


_WS_RE = re.compile(r"\s+")
_CLASS_ATTR_TAIL_RE = re.compile(r"\s*class\s*=\s*['\"]?[^'\"]*$", flags=re.IGNORECASE)
_DASH_RE = re.compile(r"[-_]+")
_SERIES_SLUG_RE = re.compile(r"[a-z0-9-]+")
_CHAPTER_WORD_RE = re.compile(r"\bchapter\b", flags=re.IGNORECASE)
_NORM_RE = re.compile(r"[^a-z0-9]+")
_SLASH_COLLAPSE_RE = re.compile(r"(?<!:)//+")
_IMG_EXT_RE = re.compile(r"\.(?:webp|png|jpe?g)(?:\?|$)", flags=re.IGNORECASE)
_SEARCH_QUERY_RE = re.compile(r"!|@|%|\^|\*|\(|\)|\+|=|<|>|\?|/|,|\.|:|;|'| |\"|&|#|\[|]|~|-|\$|_")
_SEARCH_DIACRITICS = (
    (re.compile(r"[àáạảãâầấậẩẫăằắặẳẵ]"), "a"),
    (re.compile(r"[èéẹẻẽêềếệểễ]"), "e"),
    (re.compile(r"[ìíịỉĩ]"), "i"),
    (re.compile(r"[òóọỏõôồốộổỗơờớợởỡ]"), "o"),
    (re.compile(r"[ùúụủũưừứựửữ]"), "u"),
    (re.compile(r"[ỳýỵỷỹ]"), "y"),
    (re.compile(r"đ"), "d"),
)


class MangaNato:

    SITE_TAG = "manganato"

    _CHAPTER_LIST_LIMIT = 500
    _THUMB_CDN = "https://img-r2.2xstorage.com/thumb"

    _PLACEHOLDER_TOKENS = (
        "x.gif",
        "placeholder",
        "blank.gif",
        "spacer.gif",
        "loading",
        "data:image",
        "logo-kkl",
        "svg",
        "default_nato",
    )

    _BLOCKED_SLUGS = {
        "",
        "search",
        "genre",
        "manga-list",
        "contact",
        "privacy",
        "terms",
        "dmca",
        "official",
        "others",
    }

    def __init__(self):
        self.domain = "https://www.natomanga.com"
        self.reader_domain = "https://www.mangakakalove.com"
        self._working_domain = None
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            extra_cookie_names=("cf_cookies_manganato.com.json",),
            use_cloudscraper=True,
        )
        self._sessions = [s for s in (self.cf_session, self.session) if s is not None]

    @staticmethod
    def _clean_text(value):
        text = unescape(str(value or ""))
        text = _WS_RE.sub(" ", text).strip()
        text = _CLASS_ATTR_TAIL_RE.sub("", text).strip()
        return text

    @staticmethod
    def _humanize_slug(value):
        text = _DASH_RE.sub(" ", str(value or "")).strip()
        if not text:
            return "Untitled"
        return " ".join(part.capitalize() for part in text.split())

    def _get_html(self, resp):
        try:
            raw = getattr(resp, "content", None) or b""
            if isinstance(raw, (bytes, bytearray)) and raw:
                if raw[:2] == b"\x1f\x8b":
                    raw = gzip.decompress(raw)
                return raw.decode("utf-8", errors="replace")
            return getattr(resp, "text", "") or ""
        except Exception:
            return getattr(resp, "text", "") or ""

    def _full_url(self, path, *, base=None):
        value = self._clean_text(path)
        if not value:
            return ""
        root = (base or self.domain).rstrip("/")
        if value.startswith("http://"):
            return "https://" + value[7:]
        if value.startswith("https://"):
            return value
        if value.startswith("//"):
            return f"https:{value}"
        return urljoin(f"{root}/", value)

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        resp = request_with_fallback(self._sessions, method, url, **kwargs)
        try:
            final = getattr(resp, "url", "") or ""
            if "natomanga" in final or "manganato" in final:
                self._working_domain = self.domain
            elif "mangakakalove" in final or "kakalot" in final.lower():
                self._working_domain = self.reader_domain
        except Exception:
            pass
        return resp

    def _request_html(self, path, *, referer=None, bases=None):
        default_bases = (self.reader_domain, self.domain)
        base_candidates = bases or default_bases
        working = getattr(self, "_working_domain", None)
        if working and working in base_candidates:
            candidates = [working] + [b for b in base_candidates if b != working]
        else:
            candidates = base_candidates

        headers = {}
        if referer:
            headers["Referer"] = referer

        last_resp = None
        for base in candidates:
            url = self._full_url(path, base=base)
            try:
                resp = self._request("GET", url, headers=headers or None)
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
            last_resp = resp
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            if resp.status_code == 200:
                self._working_domain = base
                return resp, base
            if resp.status_code in (403, 503):
                continue
            if resp.status_code < 400:
                self._working_domain = base
                return resp, base
        if last_resp is not None:
            return last_resp, candidates[-1]
        raise RuntimeError(f"request failed for {path}")

    def _is_series_slug(self, slug):
        value = self._clean_text(slug).lower().strip("/")
        if not value or value in self._BLOCKED_SLUGS:
            return False
        if not _SERIES_SLUG_RE.fullmatch(value):
            return False
        return True

    def _normalize_series_slug(self, manga_id):
        value = self._clean_text(manga_id)
        if not value:
            return ""

        if value.startswith("http://") or value.startswith("https://"):
            value = (urlparse(value).path or "").strip("/")

        parts = [part for part in value.strip("/").split("/") if part]
        if not parts:
            return ""

        if parts[0] == "manga" and len(parts) >= 2:
            return parts[1].lower()

        return parts[0].lower()

    def _normalize_chapter_slug(self, series_slug, chapter_id):
        value = self._clean_text(chapter_id)
        if not value:
            return ""

        if value.startswith("http://") or value.startswith("https://"):
            value = (urlparse(value).path or "").strip("/")

        value = value.strip("/").lower()
        if not value:
            return ""

        parts = [part for part in value.split("/") if part]
        if parts and parts[0] == "manga":
            parts = parts[1:]

        if len(parts) >= 2 and parts[0] == series_slug:
            return parts[1]

        if len(parts) == 1 and parts[0].startswith("chapter-"):
            return parts[0]

        if len(parts) >= 2 and parts[1].startswith("chapter-"):
            return parts[1]

        return parts[-1] if parts else ""

    def _thumb_url(self, slug):
        value = self._clean_text(slug).strip("/").lower()
        if not value:
            return ""
        return f"{self._THUMB_CDN}/{value}.webp"

    def _best_image_url(self, img):
        if img is None:
            return ""

        candidates = [img.get("data-src"), img.get("data-original"), img.get("src")]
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
            if low.startswith("data:image"):
                continue
            if any(skip in low for skip in self._PLACEHOLDER_TOKENS):
                continue
            return normalize_asset_url(value, self.domain)

        return ""

    def _card_from_element(self, element):
        anchor = element.select_one("h3 a, h2 a, .item-title a, a[href*='/manga/']")
        if anchor is None:
            return None

        href = self._full_url(anchor.get("href"))
        slug = manga_slug_from_href(href)
        if not slug and "/manga/" in href:
            path_parts = [part for part in (urlparse(href).path or "").split("/") if part]
            if len(path_parts) >= 2 and path_parts[0] == "manga":
                slug = path_parts[1].lower()

        if not self._is_series_slug(slug):
            return None

        img = element.select_one("img")
        title = self._clean_text(
            anchor.get("title")
            or (img.get("alt") if img else "")
            or anchor.get_text(" ", strip=True)
            or slug
        )
        if _CHAPTER_WORD_RE.search(title):
            title = self._humanize_slug(slug)

        image = self._best_image_url(img) or self._thumb_url(slug)

        return {
            "id": slug,
            "mangaId": slug,
            "title": title or self._humanize_slug(slug),
            "image": image,
        }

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
            if not _CHAPTER_WORD_RE.search(value):
                score += 2
            return score

        selectors = (
            "div.itemupdate",
            "div.owl-carousel div.item",
            "div.slide div.item",
            "div.truyen-list > div.list-truyen-item-wrap",
            "div.comic-list > .list-comic-item-wrap",
            ".panel_story_list .story_item",
            "div.list-truyen-item-wrap",
            "div.list-comic-item-wrap",
            "div.item",
        )

        elements = []
        seen_nodes = set()
        for selector in selectors:
            for node in soup.select(selector):
                node_id = id(node)
                if node_id in seen_nodes:
                    continue
                seen_nodes.add(node_id)
                elements.append(node)

        if not elements:
            for anchor in soup.select('a[href*="/manga/"]'):
                href = self._full_url(anchor.get("href"))
                if "/chapter" in href.lower():
                    continue
                slug = manga_slug_from_href(href)
                if not self._is_series_slug(slug):
                    continue
                parent = anchor.find_parent(["div", "li", "article"])
                elements.append(parent or anchor)

        seen = set()
        for element in elements:
            if element is None:
                continue

            card = self._card_from_element(element)
            if card is None:
                if element.name != "a":
                    continue
                href = element.get("href") or ""
                slug = manga_slug_from_href(self._full_url(href))
                if not self._is_series_slug(slug):
                    continue
                img = element.select_one("img")
                card = {
                    "id": slug,
                    "mangaId": slug,
                    "title": self._clean_text(element.get("title") or element.get_text(" ", strip=True) or slug),
                    "image": self._best_image_url(img) or self._thumb_url(slug),
                }

            slug = card["id"]
            if slug in seen:
                continue
            seen.add(slug)

            existing = cards_by_id.get(slug)
            if existing is None:
                cards_by_id[slug] = card
                order.append(slug)
                continue

            if not existing.get("image") and card.get("image"):
                existing["image"] = card["image"]
            if title_quality(card.get("title")) > title_quality(existing.get("title")):
                existing["title"] = card["title"]

        return [cards_by_id[slug] for slug in order]

    def _extract_home_sections_from_primary(self, soup):
        updated = []
        popular = []

        for element in soup.select("div.itemupdate"):
            card = self._card_from_element(element)
            if card:
                updated.append(card)

        for element in soup.select("div.owl-carousel div.item, div.slide div.item"):
            card = self._card_from_element(element)
            if card:
                popular.append(card)

        if not popular:
            all_cards = self._extract_cards_from_soup(soup)
            if updated:
                updated_ids = {row["id"] for row in updated}
                popular = [row for row in all_cards if row["id"] not in updated_ids]
            else:
                updated = all_cards[:160]
                popular = all_cards[160:320]

        return updated[:220], popular[:220]

    @staticmethod
    def _normalize_search_query(query):
        text = str(query or "").lower()
        for pattern, repl in _SEARCH_DIACRITICS:
            text = pattern.sub(repl, text)

        text = _SEARCH_QUERY_RE.sub("_", text)
        text = re.sub(r"_+_", "_", text)
        text = re.sub(r"^_+|_+$", "", text)
        return text

    @staticmethod
    def _extract_js_array(html_text, array_name):
        match = re.search(
            rf"{re.escape(array_name)}\s*=\s*\[([^\]]+)\]",
            str(html_text or ""),
            flags=re.IGNORECASE | re.DOTALL,
        )
        if not match:
            return []

        values = []
        for token in match.group(1).split(","):
            value = unescape(token.strip().strip("\"'"))
            value = value.replace("\\/", "/").strip("/")
            if value:
                values.append(value)
        return values

    def _build_page_urls(self, cdn_base, image_paths):
        if not image_paths:
            return []

        base = self._clean_text(cdn_base).rstrip("/") + "/"
        pages = []
        seen = set()
        for raw_path in image_paths:
            path = self._clean_text(raw_path).lstrip("/")
            if not path:
                continue
            url = f"{base}{path}"
            url = _SLASH_COLLAPSE_RE.sub("/", url)
            if url in seen:
                continue
            seen.add(url)
            pages.append(url)
        return pages

    def _append_chapter_page(self, raw, pages, seen):
        full = self._full_url(raw)
        if not full:
            return

        low = full.lower()
        if any(skip in low for skip in self._PLACEHOLDER_TOKENS):
            return
        if "/thumb/" in low and "/manga/" not in low:
            return
        if not _IMG_EXT_RE.search(low):
            return

        if full in seen:
            return
        seen.add(full)
        pages.append(full)

    def _fetch_chapters_from_api(self, slug):
        chapters = []
        seen = set()

        try:
            resp = self._request(
                "GET",
                f"{self.domain}/api/manga/{slug}/chapters",
                params={"limit": -1, "offset": 0},
            )
            payload = resp.json()
            rows = ((payload.get("data") or {}).get("chapters") or []) if isinstance(payload, dict) else []
        except CloudflareBlockedError:
            raise
        except Exception:
            rows = []
            offset = 0
            while True:
                resp = self._request(
                    "GET",
                    f"{self.domain}/api/manga/{slug}/chapters",
                    params={"limit": self._CHAPTER_LIST_LIMIT, "offset": offset},
                )
                payload = resp.json()
                data = payload.get("data") if isinstance(payload, dict) else {}
                batch = (data or {}).get("chapters") or []
                pagination = (data or {}).get("pagination") or {}
                rows.extend(batch)
                if not pagination.get("has_more"):
                    break
                offset += self._CHAPTER_LIST_LIMIT
                if offset > 5000:
                    break

        for row in rows:
            if not isinstance(row, dict):
                continue
            chapter_slug = self._clean_text(row.get("chapter_slug") or row.get("slug")).lower()
            if not chapter_slug or chapter_slug in seen:
                continue
            seen.add(chapter_slug)

            name = self._clean_text(row.get("chapter_name") or row.get("name")) or self._humanize_slug(chapter_slug)
            label = relative_time_label(row.get("updated_at"))
            if label:
                name = append_release_label(name, label)

            chapters.append({"id": chapter_slug, "name": name})

        return chapters

    @cached("manganato_get_home_sections_v1", ttl_seconds=900)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}

        try:
            resp = self._request("GET", f"{self.domain}/")
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            if resp.status_code == 200:
                soup = make_soup(resp.text)
                updated, popular = self._extract_home_sections_from_primary(soup)
                sections["updated"] = updated
                sections["popular"] = popular
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        for path, key in (
            ("manga-list/latest-manga", "updated"),
            ("manga-list/hot-manga", "popular"),
        ):
            if sections[key]:
                continue
            for base in (self.domain, self.reader_domain):
                try:
                    resp = self._request("GET", f"{base}/{path}", params={"page": 1})
                    if is_cloudflare_block(resp):
                        raise CloudflareBlockedError("Cloudflare blocked request")
                    if resp.status_code != 200:
                        continue
                    soup = make_soup(self._get_html(resp))
                    cards = self._extract_cards_from_soup(soup)[:220]
                    if cards:
                        sections[key] = cards
                        break
                except CloudflareBlockedError:
                    raise
                except Exception:
                    continue

        if not sections["updated"] and not sections["popular"]:
            for base in (self.domain, self.reader_domain):
                try:
                    resp = self._request("GET", f"{base}/")
                    if is_cloudflare_block(resp):
                        raise CloudflareBlockedError("Cloudflare blocked request")
                    if resp.status_code != 200:
                        continue
                    soup = make_soup(self._get_html(resp))
                    fallback = self._extract_cards_from_soup(soup)
                    sections["updated"] = fallback[:160]
                    sections["popular"] = fallback[160:320]
                    if fallback:
                        break
                except CloudflareBlockedError:
                    raise
                except Exception:
                    continue

        if sections["updated"]:
            seen = {str(row.get("id", "")) for row in sections["updated"]}
            sections["popular"] = [row for row in sections["popular"] if str(row.get("id", "")) not in seen]

        if not sections["popular"] and sections["updated"]:
            sections["popular"] = sections["updated"][:80]

        sections["featured"] = (sections["popular"] or sections["updated"])[:15]
        return sections

    @cached("manganato_latest_batch_v1", ttl_seconds=180)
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

    @cached("manganato_series_catalog_v1", ttl_seconds=21600)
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

            for page in (2, 3):
                for path in ("manga-list/latest-manga", "manga-list/hot-manga"):
                    for base in (self.domain, self.reader_domain):
                        try:
                            resp = self._request("GET", f"{base}/{path}", params={"page": page})
                            if is_cloudflare_block(resp):
                                raise CloudflareBlockedError("Cloudflare blocked request")
                            if resp.status_code != 200:
                                continue
                            soup = make_soup(self._get_html(resp))
                            add_rows(self._extract_cards_from_soup(soup))
                        except CloudflareBlockedError:
                            raise
                        except Exception:
                            continue
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return catalog

    @cached("manganato_manga_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        slug = self._normalize_series_slug(manga_id)
        details = {
            "id": slug,
            "title": self._humanize_slug(slug),
            "image": self._thumb_url(slug),
            "description": "",
        }

        if not slug:
            return details

        try:
            resp, _base = self._request_html(
                f"/manga/{slug}",
                referer=f"{self.domain}/",
            )
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            if resp.status_code != 200:
                return details

            soup = make_soup(self._get_html(resp))

            info = soup.select_one("div.manga-info-top, div.panel-story-info")
            title_node = (info.select_one("h1, h2") if info else None) or soup.select_one("h1, h2")
            if title_node:
                details["title"] = self._clean_text(title_node.get_text(" ", strip=True)) or details["title"]

            for img in soup.select("div.manga-info-pic img, span.info-image img, .manga-info-pic img"):
                image = self._best_image_url(img)
                if image:
                    details["image"] = image
                    break

            desc_node = soup.select_one("div#noidungm, div#panel-story-info-description, div#contentBox")
            if desc_node:
                details["description"] = self._clean_text(desc_node.get_text(" ", strip=True))

            if not details["description"]:
                meta = soup.select_one('meta[name="description"]')
                if meta and meta.get("content"):
                    details["description"] = self._clean_text(
                        make_soup(meta.get("content")).get_text(" ", strip=True)
                    )

            tags = first_nonempty(
                from_link_selectors(
                    soup,
                    [
                        "div.manga-info-text a[href*='genre']",
                        "ul.manga-info-text a[href*='genre']",
                        "div.panel-story-info a[href*='genre']",
                    ],
                ),
                from_labeled_rows(soup),
                from_ld_json(soup),
            )
            details["description"] = append_marker(details["description"], tags, max_chars=0)
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return details

    @cached("manganato_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = self._normalize_series_slug(manga_id)
        if not slug:
            return []

        try:
            return self._fetch_chapters_from_api(slug)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        series_slug = self._normalize_series_slug(manga_id)
        chapter_slug = self._normalize_chapter_slug(series_slug, chapter_id)
        pages = []
        seen = set()

        if not series_slug or not chapter_slug:
            return {
                "id": self._clean_text(chapter_id),
                "mangaId": series_slug,
                "pages": pages,
            }

        try:
            resp, _base = self._request_html(
                f"/manga/{series_slug}/{chapter_slug}",
                referer=f"{self.domain}/manga/{series_slug}",
            )
            html = ""
            if is_cloudflare_block(resp):
                raise CloudflareBlockedError("Cloudflare blocked request")
            if resp.status_code == 200:
                html = self._get_html(resp)

            if html:
                soup = make_soup(html)

                cdns = self._extract_js_array(html, "cdns")
                backup = self._extract_js_array(html, "backupImage")
                image_paths = self._extract_js_array(html, "chapterImages")

                for cdn in cdns + backup:
                    for url in self._build_page_urls(cdn, image_paths):
                        self._append_chapter_page(url, pages, seen)

                if not pages:
                    for img in soup.select("div.container-chapter-reader > img, #chapter-images img"):
                        raw = self._clean_text(img.get("data-src") or img.get("src"))
                        if raw:
                            self._append_chapter_page(raw, pages, seen)

                if not pages:
                    found = re.findall(
                        rf"https://[^\"'\s>]+/{re.escape(series_slug)}/\d+/[^\"'\s>]+\.(?:webp|png|jpe?g)",
                        html,
                        flags=re.IGNORECASE,
                    )
                    for raw in found:
                        self._append_chapter_page(raw, pages, seen)

                if not pages:
                    found = re.findall(
                        r"https://img-r[0-9]\.2xstorage\.com/[^\"'\s>]+\.(?:webp|png|jpe?g)",
                        html,
                        flags=re.IGNORECASE,
                    )
                    for raw in found:
                        self._append_chapter_page(raw, pages, seen)
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return {
            "id": chapter_slug,
            "mangaId": series_slug,
            "pages": pages,
        }

    @cached("manganato_search_manga_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = self._clean_text(query)
        if not q_raw:
            return []

        def norm(value):
            return _NORM_RE.sub(" ", self._clean_text(value).lower()).strip()

        q_norm = norm(q_raw)
        q_compact = q_norm.replace(" ", "")
        tokens = [token for token in q_norm.split(" ") if token]
        if not tokens:
            return []

        ranked = {}

        def score_row(title, manga_id):
            best = 0
            for candidate in (norm(title), norm(manga_id)):
                if not candidate:
                    continue

                if candidate == q_norm:
                    best = max(best, 1200)
                elif candidate.startswith(q_norm):
                    best = max(best, 950)
                elif q_norm in candidate:
                    best = max(best, 760)

                compact_candidate = candidate.replace(" ", "")
                if q_compact and q_compact in compact_candidate:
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
            image = self._clean_text(row.get("image")) or self._thumb_url(manga_id)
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
            normalized = self._normalize_search_query(q_raw)
            if normalized:
                for base in (self.domain, self.reader_domain):
                    try:
                        resp = self._request(
                            "GET",
                            f"{base}/search/story/{normalized}",
                            params={"page": 1},
                        )
                        if is_cloudflare_block(resp):
                            raise CloudflareBlockedError("Cloudflare blocked request")
                        if resp.status_code != 200:
                            continue
                        soup = make_soup(self._get_html(resp))
                        rows = self._extract_cards_from_soup(soup)
                        if rows:
                            for row in rows:
                                upsert(row, source_bias=150)
                            break
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        if not ranked or max((e.get("score", 0) for e in ranked.values()), default=0) < 400:
            try:
                sections = self.get_home_page_sections()
                for row in sections.get("updated", []):
                    upsert(row, source_bias=40)
                for row in sections.get("popular", []):
                    upsert(row, source_bias=30)
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        if not ranked:
            try:
                for row in self.get_series_catalog()[:260]:
                    upsert(row, source_bias=10)
            except CloudflareBlockedError:
                raise
            except Exception:
                pass


        if not ranked:
            return []

        ordered = sorted(ranked.values(), key=lambda item: item.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:220]]

    def download_image(self, url):
        from ._cf import download_image_with_sessions

        referer = getattr(self, "_working_domain", None) or self.domain
        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{referer}/",
            origin=referer,
            site_hint=self.SITE_TAG,
            timeout=self.timeout,
            extra_referers=[f"{self.reader_domain}/"],
        )

    def close(self):
        for sess in self._sessions:
            try:
                sess.close()
            except Exception:
                pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import series_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            loaded = self._request_html(f"/manga/{slug}", referer=f"{self.domain}/")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        origin = loaded[1] if isinstance(loaded, tuple) and len(loaded) > 1 else self.domain
        return series_page_comments(self._request, loaded, origin, offset=offset, limit=limit)
