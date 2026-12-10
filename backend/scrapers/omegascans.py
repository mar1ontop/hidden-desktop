import re
from urllib.parse import unquote, urlparse

import requests

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._http import NON_CONTENT_IMAGE_SKIP, node_text_or_meta_content, make_soup
from ._genres import append_marker, first_nonempty, from_api_items, from_labeled_rows, from_ld_json, from_link_selectors

_SEARCH_NORM_RE = re.compile(r"[^a-z0-9]+")
_THUMB_SIZE_RE = re.compile(r"-\d{2,4}x\d{2,4}\.(?:webp|png|jpg|jpeg)$")
_MEDIA_URL_RE = re.compile(r"https://media\.omegascans\.org/[^\s\"'<>\\,]+")


def _omega_series_comments(html: str, offset: int = 0, limit: int = 30):
    """The series page renders its own list inside section#disqus_thread.

    That id is local chrome. An empty ul.space-y-3 is a real empty feed.
    """
    soup = make_soup(html or "")
    section = soup.select_one("section#disqus_thread") if hasattr(soup, "select_one") else None
    if section is None:
        return None
    listing = section.select_one("ul.space-y-3")
    if listing is None:
        return None
    items = listing.find_all("li", recursive=False)
    if items:
        # Non-empty feed: not parsed by this fast path. Return None so the
        # caller falls through to the generic parser instead of crashing.
        return None
    return {"supported": True, "comments": [], "has_more": False}


class OmegaScans:
    SITE_TAG = "omegascans"
    API_BASE = "https://api.omegascans.org"

    def __init__(self):
        self.domain = "https://omegascans.org"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
        )
        self._sessions = [self.session]

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _get(self, path, **kwargs):
        url = path if path.startswith("http") else f"{self.domain}{path}"
        return self._request("GET", url, **kwargs)

    def _api_get(self, path, **kwargs):
        url = path if path.startswith("http") else f"{self.API_BASE}{path}"
        return self._request("GET", url, **kwargs)

    @staticmethod
    def _normalize_manga_id(manga_id):
        value = (manga_id or "").strip().rstrip("/")
        if not value:
            return ""
        if value.startswith("http://") or value.startswith("https://"):
            value = (urlparse(value).path or "").strip("/")
        parts = [part for part in value.split("/") if part]
        if not parts:
            return ""
        if parts[0] in {"series", "comics"} and len(parts) > 1:
            return parts[1]
        return parts[-1]

    def _absolutize_image(self, image):
        value = (image or "").strip()
        if not value:
            return ""

        if value.startswith("/_next/image?"):
            query = urlparse(value).query
            for token in query.split("&"):
                if token.startswith("url="):
                    value = unquote(token[4:])
                    break

        if value.startswith("//"):
            return f"https:{value}"
        if value.startswith("/"):
            return f"{self.domain}{value}"
        return value

    def _series_card(self, manga_id, title, image):
        slug = self._normalize_manga_id(manga_id)
        if not slug:
            return None

        clean_title = (title or "").strip() or slug.replace("-", " ").title()
        if clean_title.lower().startswith("chapter "):
            return None

        return {
            "id": slug,
            "mangaId": slug,
            "title": clean_title,
            "image": self._absolutize_image(image),
        }

    def _series_card_from_api_row(self, row):
        if not isinstance(row, dict):
            return None
        slug = self._normalize_manga_id(row.get("series_slug") or row.get("slug") or row.get("id"))
        if not slug:
            return None
        return self._series_card(
            slug,
            row.get("title") or slug.replace("-", " ").title(),
            row.get("thumbnail") or row.get("cover") or row.get("image") or "",
        )

    @cached("omegascans_series_catalog_api_v1", ttl_seconds=3600)
    def _fetch_series_catalog_api(self):
        catalog = []
        seen = set()

        try:
            response = self._api_get("/series/all")
            response.raise_for_status()
            rows = response.json()
            if not isinstance(rows, list):
                return catalog

            for row in rows:
                card = self._series_card_from_api_row(row)
                if not card:
                    continue
                manga_id = card["id"]
                if manga_id in seen:
                    continue
                seen.add(manga_id)
                catalog.append(card)
        except Exception:
            return []

        return catalog

    def _first_text(self, soup, selectors):
        for selector in selectors:
            node = soup.select_one(selector)
            text = node_text_or_meta_content(node)
            if text:
                return text
        return ""

    def _first_attr(self, soup, selectors, attr):
        for selector in selectors:
            node = soup.select_one(selector)
            if node:
                value = (node.get(attr) or "").strip()
                if value:
                    return value
        return ""

    def _card_from_anchor(self, anchor, seen, *, alt_first=False, require_img=False):
        img = anchor.select_one("img")
        if require_img and img is None:
            return None

        href = (anchor.get("href") or "").strip().rstrip("/")
        if "/series/" not in href and "/comics/" not in href:
            return None
        if "/chapter/" in href.lower():
            return None

        manga_id = self._normalize_manga_id(href)
        if not manga_id or manga_id in seen or manga_id.isdigit() or "chapter" in manga_id.lower():
            return None
        seen.add(manga_id)

        alt = (img.get("alt") if img else "") or ""
        text = anchor.get_text(" ", strip=True)
        if alt_first:
            title = alt or anchor.get("title") or text or manga_id.replace("-", " ").title()
        else:
            title = anchor.get("title") or alt or text or manga_id.replace("-", " ").title()

        image = ""
        if img is not None:
            image = img.get("src") or img.get("data-src") or img.get("data-lazy-src") or ""

        return self._series_card(manga_id, title, image)

    def _extract_series_cards(self, soup):
        cards = []
        seen = set()

        for anchor in soup.select('a[href*="/series/"], a[href*="/comics/"]'):
            card = self._card_from_anchor(anchor, seen)
            if card:
                cards.append(card)

        return cards

    def _soup_from_response(self, response):
        try:
            text = response.content.decode("utf-8")
        except Exception:
            response.encoding = response.apparent_encoding or response.encoding or "utf-8"
            text = response.text
        return make_soup(text)

    @cached('omegascans_home_v3', ttl_seconds=14400)
    def get_home_page_sections(self):
        try:
            response = self._get("/")
            soup = self._soup_from_response(response)
            res = {'popular': [], 'updated': []}

            for h2 in soup.select('h2'):
                title_text_lower = h2.text.strip().lower()
                links = h2.find_parent('section') or h2.find_parent('div', class_=lambda x: x and 'col-span-12' in x)
                if not links and h2.parent is not None:
                    links = h2.parent.parent
                if links is None:
                    continue
                a_tags = links.select('a[href*="/comics/"], a[href*="/series/"]')
                
                seen = set()
                cards = []
                for a in a_tags:
                    card = self._card_from_anchor(a, seen, alt_first=True)
                    if card:
                        cards.append(card)
                
                if 'trending' in title_text_lower or 'popular' in title_text_lower:
                    res['popular'].extend(cards)
                elif 'latest' in title_text_lower:
                    res['updated'].extend(cards)

            if len(res['updated']) == 0:
                seen = set()
                for b in soup.select('a[href*="/series/"], a[href*="/comics/"]'):
                    card = self._card_from_anchor(b, seen, alt_first=True, require_img=True)
                    if card:
                        res["updated"].append(card)

            if not res['popular'] and res['updated']:
                res['popular'] = res['updated'][:10]

            return res
        except (requests.RequestException, ValueError, TypeError, AttributeError, KeyError) as ex:
            return {
                "updated": [],
                "popular": [],
                "_error": {
                    "type": type(ex).__name__,
                    "message": str(ex),
                },
            }

    @cached('omegascans_latest_pool_v2', ttl_seconds=900)
    def _get_latest_pool(self):
        api_catalog = self._fetch_series_catalog_api()
        if api_catalog:
            return api_catalog[:180]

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

            response = self._get("/")
            soup = self._soup_from_response(response)
            _add(self._extract_series_cards(soup))
        except Exception:
            pass

        return latest

    def get_latest_batch(self, offset=0, limit=30):
        safe_offset = max(0, int(offset or 0))
        safe_limit = max(1, min(int(limit or 30), 80))

        latest = self._get_latest_pool()
        cards = latest[safe_offset:safe_offset + safe_limit]
        next_offset = safe_offset + len(cards)
        has_more = next_offset < len(latest)

        return {
            "cards": cards,
            "hasMore": has_more,
            "nextOffset": next_offset,
        }

    @cached('omegascans_get_series_catalog_v2', ttl_seconds=43200)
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

        api_catalog = self._fetch_series_catalog_api()
        if api_catalog:
            return api_catalog

        try:
            sections = self.get_home_page_sections()
            _add(sections.get("updated", []))
            _add(sections.get("popular", []))

            response = self._get("/")
            soup = self._soup_from_response(response)
            _add(self._extract_series_cards(soup))
        except Exception:
            pass

        return catalog

    @cached('omegascans_get_manga_details_v2', ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        series_id = self._normalize_manga_id(manga_id) or manga_id

        try:
            api_resp = self._api_get(f"/series/{series_id}")
            if api_resp.ok:
                row = api_resp.json()
                if isinstance(row, dict) and row.get("series_slug"):
                    description = (row.get("description") or row.get("summary") or "").strip()
                    api_tags: list = []
                    for key in ("genres", "tags", "categories", "genre_list"):
                        found = from_api_items(row.get(key))
                        if found:
                            api_tags = found
                            break
                    description = append_marker(description, api_tags, max_chars=0)
                    return {
                        "id": series_id,
                        "title": (row.get("title") or series_id.replace("-", " ").title()).strip(),
                        "image": self._absolutize_image(row.get("thumbnail") or row.get("cover") or ""),
                        "description": description,
                    }
        except Exception:
            pass

        try:
            response = self._get(f"/series/{series_id}")
            if response.status_code >= 400:
                response = self._get(f"/comics/{series_id}")
            soup = self._soup_from_response(response)

            title = self._first_text(soup, [
                "h1",
                'meta[property="og:title"]',
                "title",
            ])
            if not title:
                title = series_id.replace("-", " ").title()

            description = self._first_text(soup, [
                'meta[property="og:description"]',
                "div.entry-content",
                "div.text-sm",
                "p",
            ])

            image = self._first_attr(soup, [
                'meta[property="og:image"]',
                ".entry-content img",
                ".series-image img",
                "img",
            ], "content")
            if not image:
                image = self._first_attr(soup, [".entry-content img", ".series-image img", "img"], "src")

            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
                from_ld_json(soup),
            )
            description = append_marker(description, tags, max_chars=0)
            return {
                "id": series_id,
                "title": title,
                "image": self._absolutize_image(image),
                "description": description,
            }
        except (requests.RequestException, ValueError, TypeError, AttributeError, KeyError) as ex:
            return {
                "id": series_id,
                "title": series_id,
                "image": "",
                "description": "",
                "_error": {
                    "type": type(ex).__name__,
                    "message": str(ex),
                },
            }

    @cached('omegascans_get_chapters_v7', ttl_seconds=1800)
    def get_chapters(self, manga_id):
        series_id = self._normalize_manga_id(manga_id) or manga_id
        try:
            r = self._api_get(f"/chapter/all/{series_id}")
            r.raise_for_status()
            data = r.json()
            if isinstance(data, list):
                rows = data
            elif isinstance(data, dict):
                rows = data.get("chapters") or data.get("data") or []
            else:
                rows = []
            if not isinstance(rows, list):
                rows = []

            chs = []
            for item in rows:
                if not isinstance(item, dict):
                    continue
                slug = item.get("chapter_slug") or item.get("slug")
                name = item.get("chapter_name") or item.get("name") or slug
                if slug:
                    chs.append({"id": slug, "name": name})
            return chs
        except Exception:
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        series_id = self._normalize_manga_id(manga_id) or manga_id
        chapter_key = (chapter_id or "").strip().strip("/")
        pages = []

        try:
            api_resp = self._api_get(f"/chapter/{series_id}/{chapter_key}")
            if api_resp.ok:
                payload = api_resp.json()
                chapter = payload.get("chapter") if isinstance(payload, dict) else None
                if isinstance(chapter, dict):
                    chapter_data = chapter.get("chapter_data")
                    if isinstance(chapter_data, dict):
                        images = chapter_data.get("images") or []
                        if isinstance(images, list):
                            seen_api = set()
                            for raw in images:
                                full = self._absolutize_image(raw)
                                if full and full not in seen_api:
                                    seen_api.add(full)
                                    pages.append(full)
        except Exception:
            pass

        if pages:
            return {
                "id": chapter_key,
                "chapterId": chapter_key,
                "mangaId": series_id,
                "pages": pages,
            }

        try:
            referer = f"{self.domain}/series/{series_id}"
            headers = {"Referer": referer, "Origin": self.domain}
            url = f"{self.domain}/series/{series_id}/{chapter_key}"
            response = self._request("GET", url, headers=headers)
            if response.status_code >= 400:
                url = f"{self.domain}/comics/{series_id}/{chapter_key}"
                response = self._request("GET", url, headers=headers)

            html_text = response.text
            urls = _MEDIA_URL_RE.findall(html_text)
            seen_pages = set(pages)
            for raw in urls:
                full = self._absolutize_image(raw)
                low = full.lower()
                if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                    if "/uploads/series/" not in low:
                        continue
                if _THUMB_SIZE_RE.search(low):
                    continue
                if full not in seen_pages:
                    seen_pages.add(full)
                    pages.append(full)

            return {
                "id": chapter_key,
                "chapterId": chapter_key,
                "mangaId": series_id,
                "pages": pages,
            }
        except Exception:
            return {
                "id": chapter_key,
                "chapterId": chapter_key,
                "mangaId": series_id,
                "pages": [],
            }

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

    @cached('omegascans_search_manga_v2', ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = (query or "").strip()
        if not q_raw:
            return []

        def _norm(value):
            return _SEARCH_NORM_RE.sub(" ", (value or "").lower()).strip()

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

            title = str(row.get("title", "") or "").strip() or manga_id.replace("-", " ").title()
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
            best_score = 0
            for row in self._fetch_series_catalog_api():
                _upsert(row, source_bias=180)
                entry = ranked.get(str(row.get("id", "")).strip())
                if entry is not None:
                    best_score = max(best_score, entry.get("score", 0))
                if len(ranked) >= 24 and best_score >= 900:
                    break

            if not ranked:
                sections = self.get_home_page_sections()
                for item in sections.get("updated", []) or []:
                    _upsert(item, source_bias=30)
                for item in sections.get("popular", []) or []:
                    _upsert(item, source_bias=24)

            if not ranked:
                response = self._get("/")
                soup = self._soup_from_response(response)
                for item in self._extract_series_cards(soup):
                    _upsert(item, source_bias=12)
        except Exception:
            return []

        if not ranked:
            try:
                catalog_items = self._fetch_series_catalog_api()
                if catalog_items:
                    return catalog_items[:40]
            except Exception:
                pass

        ordered = sorted(ranked.values(), key=lambda entry: entry.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:200]]

    def close(self):
        for sess in getattr(self, "_sessions", None) or [self.session]:
            try:
                sess.close()
            except Exception:
                pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare, guarded_page_comments
        from ._errors import CloudflareBlockedError
        from ._http import response_text

        slug = self._normalize_manga_id(manga_id)
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            loaded = self._get(f"/series/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(loaded)
        try:
            html = response_text(loaded)
        except Exception:
            html = getattr(loaded, "text", "") or ""
        parsed = _omega_series_comments(html, offset=offset, limit=limit)
        if parsed is not None:
            return parsed
        return guarded_page_comments(
            lambda: loaded,
            offset=offset,
            limit=limit,
            request=lambda _method, url, **kwargs: self._get(url, **kwargs),
        )


SCRAPER_CLASS = OmegaScans
