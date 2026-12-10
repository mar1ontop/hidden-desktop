
import json
import re
import requests
from urllib.parse import parse_qs, unquote, urlparse
from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import NON_CONTENT_IMAGE_SKIP, make_soup, response_text
from ._genres import append_marker, first_nonempty, from_api_items, from_labeled_rows, from_ld_json
from ._time_utils import append_release_label


_NEXT_DATA_RE = re.compile(r'<script id="__NEXT_DATA__"[^>]*>(.*?)</script>', re.DOTALL)
_OG_DESC_RE = re.compile(r'<meta[^>]+property=["\']og:description["\'][^>]+content=["\']([^"\']+)["\']', re.IGNORECASE)
_OG_DESC_ALT_RE = re.compile(r'<meta[^>]+content=["\']([^"\']+)["\'][^>]+property=["\']og:description["\']', re.IGNORECASE)
_OG_IMAGE_RE = re.compile(r'<meta[^>]+property=["\']og:image["\'][^>]+content=["\']([^"\']+)["\']', re.IGNORECASE)
_OG_IMAGE_ALT_RE = re.compile(r'<meta[^>]+content=["\']([^"\']+)["\'][^>]+property=["\']og:image["\']', re.IGNORECASE)
_OG_TITLE_RE = re.compile(r'<meta[^>]+property=["\']og:title["\'][^>]+content=["\']([^"\']+)["\']', re.IGNORECASE)
_IMG_URL_RE = re.compile(r'https://[^"\'<>\s]+\.(?:webp|png|jpg|jpeg)', re.IGNORECASE)
_NONALNUM_RE = re.compile(r"[^a-z0-9]+")
_DIGITS_RE = re.compile(r"(\d+)")
_CHAPTER_NUM_RE = re.compile(r"\bchapter\s+\d", re.IGNORECASE)
_ALL_CHAPTERS_SUFFIX_RE = re.compile(r"\s*-\s*all\s+chapters.*$", re.IGNORECASE)
_SEARCH_COVER_LOOKUP_CAP = 12


class FlameComics:
    SITE_TAG = "flamecomics"

    def __init__(self):
        self.domain = "https://flamecomics.xyz"
        self.cdn = "https://cdn.flamecomics.xyz"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            "flamecomics",
            f"{self.domain}/",
            use_cloudscraper=True,
        )

    def _request(self, path, **kwargs):
        if path.startswith("http://"):
            url = "https://" + path[7:]
        elif path.startswith("https://"):
            url = path
        else:
            url = f"{self.domain}{path}"
        if self.cf_session and self.cf_session != self.session:
            sessions = [self.cf_session, self.session]
        else:
            sessions = [self.session]
        return request_with_fallback(sessions, "GET", url, timeout=self.timeout, **kwargs)

    def _extract_page_props(self, data):
        if not isinstance(data, dict):
            return {}
        props = data.get("props")
        if not isinstance(props, dict):
            return {}
        page_props = props.get("pageProps")
        return page_props if isinstance(page_props, dict) else {}

    def _get_next_data(self, url):
        try:
            resp = self._request(url)
            match = _NEXT_DATA_RE.search(resp.text)
            if match:
                return json.loads(match.group(1))
        except (requests.RequestException, json.JSONDecodeError, ValueError, TypeError):
            pass
        return None

    def _cover_url(self, manga_id, cover):
        if not cover:
            return ""
        cover = str(cover).strip()
        if cover.startswith("http://"):
            return "https://" + cover[7:]
        if cover.startswith("https://"):
            return cover
        if cover.startswith("//"):
            return f"https:{cover}"
        if cover.startswith("/"):
            return f"{self.domain}{cover}"
        return f"{self.cdn}/uploads/images/series/{manga_id}/{cover}"

    def _resolve_series_cover(self, manga_id):
        try:
            details = self.get_manga_details(manga_id)
            image = (details.get("image") or "").strip()
            if image:
                return image
        except Exception:
            pass
        return ""

    def _normalize_image_url(self, manga_id, image, allow_cover_lookup=False):
        value = str(image or "").strip()
        if not value:
            if allow_cover_lookup:
                return self._resolve_series_cover(manga_id)
            return ""

        if value.startswith("/_next/image") and "url=" in value:
            try:
                proxied = parse_qs(urlparse(value).query).get("url")
                if proxied and proxied[0]:
                    value = unquote(proxied[0])
            except Exception:
                pass

        if value.startswith("//"):
            value = f"https:{value}"
        elif value.startswith("/"):
            value = f"{self.domain}{value}"

        if value.startswith("http://"):
            value = "https://" + value[7:]

        if allow_cover_lookup and (not value or value.endswith("/thumbnail.jpg")):
            resolved = self._resolve_series_cover(manga_id)
            if resolved:
                return resolved
        return value

    def _dedupe_cards(self, rows):
        by_id = {}
        order = []

        for row in rows or []:
            if not isinstance(row, dict):
                continue
            manga_id = str(row.get("id", "")).strip()
            if not manga_id:
                continue

            image = self._normalize_image_url(manga_id, row.get("image"), allow_cover_lookup=False)
            if not image:
                image = self._cover_url(manga_id, "thumbnail.jpg")
            candidate = {
                "id": manga_id,
                "mangaId": manga_id,
                "title": str(row.get("title", "") or manga_id).strip() or manga_id,
                "image": image,
            }

            existing = by_id.get(manga_id)
            if existing is None:
                by_id[manga_id] = candidate
                order.append(manga_id)
                continue

            if not existing.get("image") and candidate.get("image"):
                existing["image"] = candidate["image"]
            if len(candidate["title"]) > len(existing.get("title", "")):
                existing["title"] = candidate["title"]

        return [by_id[manga_id] for manga_id in order]

    def _append_series_entry(self, series_out, seen, entry):
        if not isinstance(entry, dict):
            return
        manga_id = entry.get("series_id") or entry.get("id")
        if manga_id is None:
            return
        manga_id = str(manga_id)
        if manga_id in seen:
            return
        seen.add(manga_id)
        series_out.append({
            "id": manga_id,
            "mangaId": manga_id,
            "title": entry.get("title", manga_id),
            "image": self._cover_url(manga_id, entry.get("cover") or entry.get("thumbnail")),
        })

    def _rows_from_entry_list(self, value):
        rows = []
        if not isinstance(value, list):
            return rows
        seen = set()
        for entry in value:
            self._append_series_entry(rows, seen, entry)
        return rows

    def _collect_series(self, page_props):
        series_out = []
        seen = set()
        if not isinstance(page_props, dict):
            return series_out

        candidate_roots = [
            page_props.get("latestEntries"),
            page_props.get("popularEntries"),
            page_props.get("staffPicks"),
            page_props.get("carousel"),
        ]

        for root in candidate_roots:
            if isinstance(root, dict):
                blocks = root.get("blocks")
                if isinstance(blocks, list):
                    for block in blocks:
                        if not isinstance(block, dict):
                            continue
                        entries = block.get("series") or block.get("entries") or []
                        if not isinstance(entries, list):
                            continue
                        for s in entries:
                            self._append_series_entry(series_out, seen, s)
            elif isinstance(root, list):
                for s in root:
                    self._append_series_entry(series_out, seen, s)
        return series_out

    @staticmethod
    def _anchor_series_card(a, *, skip_chapters=False):
        href = (a.get("href") or "").strip()
        if not href:
            return None
        if skip_chapters and "/chapter/" in href.lower():
            return None
        manga_id = href.rstrip("/").split("/")[-1]
        if not manga_id:
            return None
        title = (a.get("title") or a.get_text(" ", strip=True) or manga_id).strip()
        img = a.select_one("img")
        image = ""
        if img:
            image = img.get("src") or img.get("data-src") or ""
        return {
            "id": str(manga_id),
            "mangaId": str(manga_id),
            "title": title,
            "image": image,
        }

    def _extract_series_links_from_html(self, html_text):
        soup = make_soup(html_text)
        rows = []
        for a in soup.select('a[href^="/series/"]'):
            href = (a.get("href") or "").strip().rstrip("/")
            if "/chapter/" in href.lower():
                continue
            if not href:
                continue
            manga_id = href.split("/")[-1]
            if not manga_id:
                continue
            img = a.select_one("img")
            image = ""
            if img:
                image = (img.get("src") or img.get("data-src") or img.get("data-lazy-src") or "").strip()
            title = (a.get("title") or a.get_text(" ", strip=True) or manga_id).strip()
            rows.append({
                "id": str(manga_id),
                "mangaId": str(manga_id),
                "title": title,
                "image": image,
            })
        return rows

    @cached("flamecomics_home_v2", ttl_seconds=14400)
    def get_home_page_sections(self):
        sections = {"updated": [], "popular": []}
        data = self._get_next_data(f"{self.domain}/")

        try:
            if data:
                page_props = self._extract_page_props(data)
                
                if "latestEntries" in page_props:
                    sections["updated"].extend(self._collect_series({"latestEntries": page_props["latestEntries"]}))
                if "popularEntries" in page_props:
                    sections["popular"].extend(self._collect_series({"popularEntries": page_props["popularEntries"]}))
                if "carousel" in page_props:
                    sections["popular"].extend(self._collect_series({"carousel": page_props["carousel"]}))

                if not sections["updated"]:
                    sections["updated"] = self._collect_series(page_props)

            if not sections["updated"]:
                resp = self._request("/")
                soup = make_soup(response_text(resp))
                seen = set()
                
                for h2 in soup.select('h2'):
                    title_text = h2.text.strip().lower()
                    parent = h2.parent.parent if h2.parent is not None else None
                    if parent is None:
                        continue
                    cards = []
                    for a in parent.select('a[href^="/series/"]'):
                        card = self._anchor_series_card(a)
                        if card is None:
                            continue
                        if card["id"] in seen:
                            continue
                        seen.add(card["id"])
                        cards.append(card)
                    if 'popular' in title_text or 'trending' in title_text:
                        sections['popular'].extend(cards)
                    elif 'latest' in title_text or 'update' in title_text:
                        sections['updated'].extend(cards)
                
                if not sections['updated']:
                    for a in soup.select('a[href^="/series/"]'):
                        card = self._anchor_series_card(a, skip_chapters=True)
                        if card is None:
                            continue
                        if card["id"] in seen:
                            continue
                        seen.add(card["id"])
                        sections["updated"].append(card)
        except (requests.RequestException, ValueError, TypeError, AttributeError, KeyError):
            pass
        if not sections.get("popular") and sections.get("updated"):
            sections["popular"] = sections["updated"][:10]

        sections["updated"] = self._dedupe_cards(sections.get("updated", []))
        sections["popular"] = self._dedupe_cards(sections.get("popular", []))
        return sections

    @cached("flamecomics_latest_pool_v1", ttl_seconds=900)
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
            home = self.get_home_page_sections()
            _add(home.get("updated", []))

            stale_pages = 0
            target_count = 220
            for page in range(1, 3):
                if len(latest) >= target_count:
                    break

                path = "/browse" if page == 1 else f"/browse?page={page}"
                before = len(latest)

                try:
                    data = self._get_next_data(f"{self.domain}{path}")
                    if data:
                        page_props = self._extract_page_props(data)
                        _add(self._collect_series(page_props))

                        for key in ["entries", "series", "results", "latestEntries", "popularEntries"]:
                            _add(self._rows_from_entry_list(page_props.get(key)))
                except Exception:
                    pass

                try:
                    resp = self._request(path)
                    _add(self._extract_series_links_from_html(resp.text))
                except Exception:
                    pass

                if len(latest) == before:
                    stale_pages += 1
                    if stale_pages >= 3:
                        break
                else:
                    stale_pages = 0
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

    @cached("get_series_catalog", ttl_seconds=43200)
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
            home = self.get_home_page_sections()
            _add(home.get("updated", []))

            stale_pages = 0
            for page in range(1, 12):
                path = "/browse" if page == 1 else f"/browse?page={page}"
                before = len(catalog)
                try:
                    data = self._get_next_data(f"{self.domain}{path}")
                    if data:
                        page_props = self._extract_page_props(data)
                        _add(self._collect_series(page_props))

                        for key in ["entries", "series", "results", "latestEntries", "popularEntries"]:
                            _add(self._rows_from_entry_list(page_props.get(key)))

                    resp = self._request(path)
                    _add(self._extract_series_links_from_html(resp.text))
                except Exception:
                    pass

                if len(catalog) == before:
                    stale_pages += 1
                    if stale_pages >= 4:
                        break
                else:
                    stale_pages = 0
        except Exception:
            pass

        return catalog

    @cached("get_manga_details", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        details = {"id": str(manga_id), "title": str(manga_id), "image": "", "description": ""}
        html = ""
        series_tags: list = []
        try:
            resp = self._request(f"/series/{manga_id}")
            html = resp.text or ""
            match = _NEXT_DATA_RE.search(html)
            if match:
                data = json.loads(match.group(1))
                page_props = self._extract_page_props(data)
                series = page_props.get("series", {}) if isinstance(page_props.get("series"), dict) else {}
                if series:
                    details["title"] = series.get("title") or manga_id
                    desc_html = series.get("description") or ""
                    if desc_html:
                        if "<" in desc_html:
                            try:
                                from ._http import strip_html_fast
                                details["description"] = strip_html_fast(desc_html)
                            except Exception:
                                details["description"] = make_soup(desc_html).get_text(" ", strip=True)
                        else:
                            details["description"] = str(desc_html).strip()
                    cover = series.get("cover")
                    if cover:
                        details["image"] = self._cover_url(manga_id, cover)
                    for key in ("genres", "tags", "categories", "genre_list"):
                        found = from_api_items(series.get(key))
                        if found:
                            series_tags = found
                            break
        except Exception:
            html = html or ""

        if html and (not details["description"] or not details["image"] or details["title"] == str(manga_id)):
            try:
                if not details["description"]:
                    m = _OG_DESC_RE.search(html) or _OG_DESC_ALT_RE.search(html)
                    if m:
                        details["description"] = m.group(1).strip()
                if not details["image"]:
                    m = _OG_IMAGE_RE.search(html) or _OG_IMAGE_ALT_RE.search(html)
                    if m:
                        details["image"] = m.group(1).strip()
                if details["title"] == str(manga_id):
                    m = _OG_TITLE_RE.search(html)
                    if m:
                        details["title"] = m.group(1).strip() or details["title"]
            except Exception:
                pass

        if html and "genres:" not in (details.get("description") or "").lower():
            try:
                page_soup = make_soup(html)
                tags = series_tags or first_nonempty(
                    from_labeled_rows(page_soup), from_ld_json(page_soup)
                )
                details["description"] = append_marker(
                    details.get("description") or "", tags, max_chars=0
                )
            except Exception:
                pass

        return details

    @cached("flamecomics_get_chapters_v2", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        chapters = []
        url = f"{self.domain}/series/{manga_id}"
        data = self._get_next_data(url)
        if data:
            try:
                page_props = self._extract_page_props(data)
                chaps = page_props.get("chapters", []) if isinstance(page_props.get("chapters"), list) else []
                for ch in chaps:
                    token = ch.get("token")
                    ch_num = ch.get("chapter", "")
                    title = ch.get("title", "")
                    release_hint = (
                        ch.get("createdAt")
                        or ch.get("created_at")
                        or ch.get("updatedAt")
                        or ch.get("updated_at")
                        or ch.get("publishedAt")
                        or ch.get("published_at")
                        or ch.get("releaseDate")
                        or ch.get("release_date")
                    )
                    base_name = f"Chapter {ch_num}" + (f" - {title}" if title else "")
                    name = append_release_label(base_name, release_hint, title)
                    if token:
                        chapters.append({"id": token, "name": name})
            except (requests.RequestException, ValueError, TypeError, AttributeError, KeyError, json.JSONDecodeError):
                pass

        if not chapters:
            try:
                resp = self._request(f"/series/{manga_id}")
                soup = make_soup(response_text(resp))
                seen = set()
                for a in soup.select('a[href*="/series/"]'):
                    href = (a.get("href") or "").strip().rstrip("/")
                    parts = [p for p in href.split("/") if p]
                    if len(parts) < 3:
                        continue
                    if parts[-2] != str(manga_id):
                        continue
                    token = parts[-1]
                    if not token or token in seen:
                        continue
                    seen.add(token)
                    text = a.get_text(" ", strip=True)
                    parent = a.find_parent(["li", "tr", "div", "article"])
                    row_text = " ".join(parent.stripped_strings) if parent else text
                    chapters.append({"id": token, "name": append_release_label(text or token, row_text)})
            except Exception:
                pass
        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        pages = []
        url = f"{self.domain}/series/{manga_id}/{chapter_id}"
        data = self._get_next_data(url)
        if data:
            try:
                page_props = self._extract_page_props(data)
                chapter_obj = page_props.get("chapter", {}) if isinstance(page_props.get("chapter"), dict) else {}
                images_dict = chapter_obj.get("images", {}) if isinstance(chapter_obj.get("images"), dict) else {}
                def _chapter_image_sort_key(item):
                    key = item[0]
                    try:
                        return (0, int(key))
                    except (TypeError, ValueError):
                        match = _DIGITS_RE.search(str(key))
                        return (1, int(match.group(1)) if match else 0)

                for k, v in sorted(images_dict.items(), key=_chapter_image_sort_key):
                    name = v.get("name")
                    if name:
                        pages.append(f"{self.cdn}/uploads/images/series/{manga_id}/{chapter_id}/{name}")
            except (requests.RequestException, ValueError, TypeError, AttributeError, KeyError):
                pass

        if not pages:
            try:
                resp = self._request(f"/series/{manga_id}/{chapter_id}")
                html = resp.text
                found = _IMG_URL_RE.findall(html)
                seen = set()
                chapter_dir = f"/{manga_id}/{chapter_id}/"
                for url in found:
                    low = url.lower()
                    is_chapter_asset = chapter_dir in url or chapter_dir in low
                    if not is_chapter_asset and any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                        continue
                    if url in seen:
                        continue
                    seen.add(url)
                    clean = url.split("?", 1)[0]
                    pages.append(clean)
            except Exception:
                pass

        return {"id": chapter_id, "chapterId": chapter_id, "mangaId": manga_id, "pages": pages}

    @cached("flamecomics_search_manga_v3", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = (query or "").strip()
        if not q_raw:
            return []

        def _norm(value):
            return _NONALNUM_RE.sub(" ", (value or "").lower()).strip()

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

            title = str(row.get("title", "") or "").strip() or manga_id
            title = _ALL_CHAPTERS_SUFFIX_RE.sub("", title).strip() or title

            if _CHAPTER_NUM_RE.search(title):
                return
            if not manga_id.isdigit() and "chapter" in title.lower():
                return

            score = _score(title, manga_id)
            if score <= 0:
                return

            image = self._normalize_image_url(manga_id, row.get("image"), allow_cover_lookup=False)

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
            search_requests = [
                ("/search", {"query": q_raw}),
                ("/search", {"q": q_raw}),
            ]

            for path, params in search_requests:
                try:
                    resp = self._request(path, params=params)
                    soup = make_soup(response_text(resp))
                    for a in soup.select('a[href^="/series/"]'):
                        href = (a.get("href") or "").strip().rstrip("/")
                        if "/series/" not in href or "/chapter/" in href.lower():
                            continue
                        manga_id = href.split("/")[-1]
                        if not manga_id:
                            continue
                        title = (a.get("title") or a.get_text(" ", strip=True) or manga_id).strip()
                        if _CHAPTER_NUM_RE.search(title):
                            continue
                        image = ""
                        img = a.select_one("img")
                        if img:
                            image = (img.get("src") or img.get("data-src") or "").strip()
                        _upsert({"id": manga_id, "mangaId": manga_id, "title": title, "image": image}, source_bias=120)
                except CloudflareBlockedError:
                    raise
                except Exception:
                    continue

                max_direct_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
                if ranked and max_direct_score >= 700:
                    break
                if len(ranked) >= 6:
                    break

            pre_section_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
            if not ranked or pre_section_score < 400:
                secs = self.get_home_page_sections()
                for r in secs.get("updated", []):
                    _upsert(r, source_bias=30)
                for r in secs.get("popular", []):
                    _upsert(r, source_bias=24)

            good_results = sum(1 for entry in ranked.values() if entry.get("score", 0) > 900)
            if good_results < 10 and len(ranked) < 4:
                try:
                    data = self._get_next_data(f"{self.domain}/browse")
                    if data:
                        page_props = self._extract_page_props(data)
                        for r in self._collect_series(page_props):
                            _upsert(r, source_bias=12)
                except CloudflareBlockedError:
                    raise
                except Exception:
                    pass
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

        ordered = sorted(ranked.values(), key=lambda entry: entry.get("score", 0), reverse=True)
        rows = [entry["row"] for entry in ordered[:200]]
        for index, row in enumerate(rows):
            image = row.get("image") or ""
            if not image or image.endswith("/thumbnail.jpg"):
                if index < _SEARCH_COVER_LOOKUP_CAP:
                    row["image"] = self._normalize_image_url(
                        row["id"], image, allow_cover_lookup=True
                    )
                else:
                    row["image"] = self._cover_url(row["id"], "thumbnail.jpg")
        return rows


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._errors import CloudflareBlockedError

        slug = str(manga_id or "").strip().strip("/")
        if not slug or not re.fullmatch(r"[A-Za-z0-9_-]{1,80}", slug):
            return {"supported": False, "comments": [], "has_more": False}
        path = f"/series/{slug}"
        try:
            payload = self._flame_comment_page(path)
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        if not isinstance(payload, dict) or not isinstance(payload.get("comments"), list):
            return {"supported": False, "comments": [], "has_more": False}
        rows = [row for row in payload["comments"] if isinstance(row, dict)]
        seen = {str(row.get("post_id") or "") for row in rows}
        more = bool(payload.get("more"))
        guard = 0
        while more and guard < 3 and len(rows) < 40:
            guard += 1
            current = ",".join(str(row.get("post_id") or "") for row in rows if row.get("post_id"))
            try:
                nxt = self._flame_comment_page(path, current)
            except CloudflareBlockedError:
                raise
            except Exception:
                break
            if not isinstance(nxt, dict) or not isinstance(nxt.get("comments"), list):
                break
            added = 0
            for row in nxt["comments"]:
                if not isinstance(row, dict):
                    continue
                key = str(row.get("post_id") or "")
                if not key or key in seen:
                    continue
                seen.add(key)
                rows.append(row)
                added += 1
            more = bool(nxt.get("more")) and added > 0
        replies = []
        for row in list(rows):
            parent = str(row.get("parent_id") or "")
            if parent not in {"", "None", "null", "0"}:
                continue
            try:
                kids = int(row.get("children_count") or 0)
            except (TypeError, ValueError):
                kids = 0
            post_id = str(row.get("post_id") or "")
            if kids <= 0 or not re.fullmatch(r"[A-Za-z0-9_-]{1,80}", post_id):
                continue
            try:
                child = self._flame_comment_children(post_id)
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
            if not isinstance(child, dict):
                continue
            for item in child.get("comments") or []:
                if isinstance(item, dict):
                    replies.append(item)
        return parse_flame_comments(rows + replies, offset=offset, limit=limit, more=more)

    def _flame_comment_page(self, path, current=""):
        from ._comments import _raise_if_cloudflare

        params = {"path": path, "sort": "best"}
        if current:
            params["currentChildren"] = current
        response = self._request(
            "/api/comments/get",
            params=params,
            headers={"Accept": "application/json"},
        )
        _raise_if_cloudflare(response)
        if getattr(response, "status_code", 0) >= 400:
            return None
        try:
            payload = response.json()
        except Exception:
            return None
        return payload if isinstance(payload, dict) else None

    def _flame_comment_children(self, post_id):
        from ._comments import _raise_if_cloudflare

        response = self._request(
            f"/api/comments/{post_id}/get",
            params={"sort": "best"},
            headers={"Accept": "application/json"},
        )
        _raise_if_cloudflare(response)
        if getattr(response, "status_code", 0) >= 400:
            return None
        try:
            payload = response.json()
        except Exception:
            return None
        return payload if isinstance(payload, dict) else None


_FLAME_KEY_RE = re.compile(r"^[A-Za-z0-9_-]{1,80}$")
_FLAME_EMPTY_PARENTS = {"", "none", "null", "0"}


def _flame_key(value) -> str:
    key = str(value or "").strip()
    if key.lower() in _FLAME_EMPTY_PARENTS:
        return ""
    return key if _FLAME_KEY_RE.fullmatch(key) else ""


def _flame_deleted(row) -> bool:
    flag = row.get("deleted")
    return flag in {1, True, "1", "true", "True"}


def _flame_likes(row) -> int:
    from ._comments import _clamp_likes

    if row.get("likes") is not None:
        return _clamp_likes(row.get("likes"))
    reactions = row.get("reactions") or []
    if isinstance(reactions, dict):
        return _clamp_likes(reactions.get("like"))
    total = 0
    if isinstance(reactions, list):
        for reaction in reactions:
            if isinstance(reaction, dict):
                total += _clamp_likes(reaction.get("like"))
    return min(1_000_000, total)


def parse_flame_comments(rows, offset: int = 0, limit: int = 30, more: bool = False) -> dict:
    """Map Flame ``/api/comments/get`` rows. ``content`` is HTML."""
    from ._comments import _plain, pack_comment_threads

    if not isinstance(rows, list):
        return {"supported": False, "comments": [], "has_more": False}
    items = {}
    order = []
    for row in rows:
        if not isinstance(row, dict) or _flame_deleted(row):
            continue
        key = _flame_key(row.get("post_id"))
        if not key or key in items:
            continue
        author = _plain(str(row.get("author") or ""))[:80] or "Reader"
        items[key] = {
            "key": key,
            "author": author,
            "text": _plain(str(row.get("content") or "")),
            "likes": _flame_likes(row),
            "replies": [],
            "_parent": _flame_key(row.get("parent_id")),
        }
        order.append(key)
    parents = []
    for key in order:
        item = items[key]
        parent = item.pop("_parent", "")
        if parent and parent in items and parent != key:
            items[parent]["replies"].append(item)
        else:
            parents.append(item)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    if more:
        result["has_more"] = True
    return result

