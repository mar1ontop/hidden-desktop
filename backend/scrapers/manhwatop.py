import base64
import re
from urllib.parse import urljoin, urlparse

from .cache import cached
from ._cf import (
    DEFAULT_UA,
    _blocked_image_host,
    _read_response_body_capped,
    _safe_session_get,
    build_sessions,
    download_image_with_sessions,
    request_with_fallback,
)
from ._errors import CloudflareBlockedError
from ._http import NON_CONTENT_IMAGE_SKIP, is_ssrf_blocked_url, is_supported_image_payload, make_soup, response_text
from ._time_utils import append_release_label
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors

_SRCSET_WIDTH_RE = re.compile(r"(\d+)w")
_SRCSET_DENSITY_RE = re.compile(r"([\d.]+)x")
_SEARCH_NORM_RE = re.compile(r"[^a-z0-9]+")
_SCAN_SUFFIX_RE = re.compile(r"\s+scan\s+\d+$", re.IGNORECASE)
_TRAILING_DIGIT_RE = re.compile(r"\d$")
_BAD_TITLE_SELECTOR = ".chapter, .vol, .font-meta, .latest-chap"


class ManhwaTop:
    SITE_TAG = "manhwatop"
    DOMAIN = "https://manhwatop.com"
    EXTRA_COOKIE_FILES = ("cf_cookies_manhwaraw.json",)

    def __init__(self):
        self.domain = self.DOMAIN
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            extra_cookie_names=self.EXTRA_COOKIE_FILES,
            use_cloudscraper=True,
        )
        self._sessions = [s for s in (self.cf_session, self.session) if s is not None]

    def _full_url(self, path):
        if path.startswith("http://"):
            return "https://" + path[7:]
        if path.startswith("https://"):
            return path
        if path.startswith("//"):
            return f"https:{path}"
        return f"{self.domain}{path}"

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _clean_title(self, raw_title, manga_id):
        title = (raw_title or "").strip()
        if not title:
            title = str(manga_id).replace("-", " ").replace("_", " ").strip().title()
        title = _SCAN_SUFFIX_RE.sub("", title).strip()
        return title or str(manga_id)

    def _best_image_url(self, img):
        if img is None:
            return ""

        def _is_placeholder(candidate):
            low = candidate.lower()
            return (
                low.startswith("data:image/")
                or "placeholder" in low
                or "blank.gif" in low
                or "spacer.gif" in low
                or "loading6.svg" in low
            )

        candidates = []
        for attr in ("data-src", "data-lazy-src", "data-original"):
            candidates.append(img.get(attr))

        srcset = img.get("data-srcset") or img.get("srcset")
        if srcset:
            try:
                parts = []
                for item in str(srcset).split(","):
                    token = item.strip()
                    if not token:
                        continue
                    values = token.split()
                    url_token = values[0]
                    desc = values[1] if len(values) > 1 else ""
                    width = 0
                    density = 0.0

                    width_match = _SRCSET_WIDTH_RE.search(desc)
                    if width_match:
                        width = int(width_match.group(1))
                    else:
                        density_match = _SRCSET_DENSITY_RE.search(desc)
                        if density_match:
                            density = float(density_match.group(1))

                    parts.append((url_token, width, density))

                if parts:
                    parts.sort(key=lambda t: (t[1], t[2]), reverse=True)
                    candidates.append(parts[0][0])
            except Exception:
                pass

        candidates.append(img.get("src"))

        for value in candidates:
            if not value:
                continue
            out = str(value).strip()
            if not out or _is_placeholder(out):
                continue
            if out.startswith("/") or out.startswith("//"):
                out = self._full_url(out)
            return out

        return ""

    def _extract_title_text(self, node):
        if node is None:
            return ""
        if node.select_one(_BAD_TITLE_SELECTOR) is None:
            return node.get_text(" ", strip=True)
        snapshot = make_soup(str(node))
        for bad in snapshot.select(_BAD_TITLE_SELECTOR):
            bad.decompose()
        return snapshot.get_text(" ", strip=True)

    def _extract_manga_cards(self, soup):
        cards_by_id = {}
        order = []

        def _title_quality(value):
            title = (value or "").strip()
            if not title:
                return 0
            score = 1
            if "chapter" not in title.lower():
                score += 2
            if not _TRAILING_DIGIT_RE.search(title):
                score += 1
            return score

        selectors = [
            ".page-item-detail",
            ".manga-item",
            ".c-tabs-item__content",
            ".tab-thumb",
            "a[href*='/manga/']",
        ]

        for item in soup.select(", ".join(selectors)):
            link = item if getattr(item, "name", "") == "a" else item.select_one("a[href*='/manga/']")
            if not link:
                continue

            href = (link.get("href") or "").strip().rstrip("/")
            if "/manga/" not in href or "/chapter/" in href.lower():
                continue

            manga_id = href.split("/manga/")[-1].split("/")[0].strip()
            if not manga_id or manga_id.startswith("?"):
                continue

            title_node = (
                item.select_one(".post-title a")
                or item.select_one(".post-title")
                or item.select_one("h3 a")
                or item.select_one("h3")
                or item.select_one("h4 a")
                or item.select_one("h4")
                or item.select_one(".manga-title")
            )
            if title_node is None and item.parent is not None:
                title_node = (
                    item.parent.select_one(".post-title a")
                    or item.parent.select_one(".post-title")
                    or item.parent.select_one("h3 a")
                    or item.parent.select_one("h3")
                )

            img = item.select_one("img")
            if img is None and item.parent is not None:
                img = item.parent.select_one("img")

            title = self._clean_title(
                self._extract_title_text(title_node)
                or link.get("title")
                or (img.get("alt") if img else "")
                or link.get_text(" ", strip=True),
                manga_id,
            )

            image = self._best_image_url(img)
            if image.startswith("/") or image.startswith("//"):
                image = self._full_url(image)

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

            if (not existing.get("image")) and candidate.get("image"):
                existing["image"] = candidate["image"]
            if _title_quality(candidate.get("title")) > _title_quality(existing.get("title")):
                existing["title"] = candidate["title"]

        return [cards_by_id[manga_id] for manga_id in order]

    @cached("manhwatop_get_home_page_sections_v3", ttl_seconds=14400)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}
        seen_updated = set()
        seen_popular = set()

        def _append(target, seen, rows):
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id.startswith("?") or manga_id in seen:
                    continue
                seen.add(manga_id)
                target.append(row)

        def _fetch_cards(path):
            feed = self._request("GET", self._full_url(path), timeout=min(self.timeout, 8))
            feed_soup = make_soup(response_text(feed))
            rows = self._extract_manga_cards(feed_soup)
            _append(sections["updated"], seen_updated, rows)
            return len(rows) > 0

        try:
            resp = self._request("GET", f"{self.domain}/")
            soup = make_soup(response_text(resp))

            main = soup.select_one(".page-content-listing") or soup
            _append(sections["updated"], seen_updated, self._extract_manga_cards(main))

            pop_widget = soup.select_one(".c-popular.manga-widget")
            if pop_widget is not None:
                _append(sections["popular"], seen_popular, self._extract_manga_cards(pop_widget))

            if len(sections["updated"]) < 20:
                latest_paths = [
                    "/manga/?m_orderby=latest",
                    "/manga/?m_orderby=new-manga",
                    "/manga-tag/myreadingmanga/?m_orderby=latest",
                ]
                working_paths = []
                stale_rounds = 0
                for page in range(1, 3):
                    before = len(sections["updated"])
                    bases = working_paths or latest_paths
                    next_working = []
                    for base in bases:
                        connector = "&" if "?" in base else "?"
                        page_paths = [base] if page == 1 else [
                            f"{base}{connector}page={page}",
                            f"{base}{connector}paged={page}",
                        ]
                        base_worked = False
                        for path in page_paths:
                            try:
                                if _fetch_cards(path):
                                    base_worked = True
                                    break
                            except CloudflareBlockedError:
                                raise
                            except Exception:
                                continue

                        if base_worked:
                            next_working.append(base)
                            if page == 1 and len(sections["updated"]) >= 30:
                                break

                    if next_working:
                        working_paths = next_working

                    if page == 1:
                        try:
                            _fetch_cards("/manga/page/1/")
                        except CloudflareBlockedError:
                            raise
                        except Exception:
                            pass

                    if len(sections["updated"]) >= 36:
                        break

                    if len(sections["updated"]) == before:
                        stale_rounds += 1
                        if stale_rounds >= 1:
                            break
                    else:
                        stale_rounds = 0

            if len(sections["popular"]) == 0:
                for trending_path in (
                    "/manga-tag/myreadingmanga/?m_orderby=trending",
                    "/manga/?m_orderby=trending",
                ):
                    try:
                        tr = self._request("GET", self._full_url(trending_path))
                        tr_soup = make_soup(response_text(tr))
                        _append(sections["popular"], seen_popular, self._extract_manga_cards(tr_soup))
                        if len(sections["popular"]) > 0:
                            break
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue

            if len(sections["updated"]) == 0:
                for latest_path in (
                    "/manga-tag/myreadingmanga/?m_orderby=latest",
                    "/manga-tag/myreadingmanga/?m_orderby=new-manga",
                    "/manga/?m_orderby=latest",
                ):
                    try:
                        lr = self._request("GET", self._full_url(latest_path))
                        lr_soup = make_soup(response_text(lr))
                        _append(sections["updated"], seen_updated, self._extract_manga_cards(lr_soup))
                        if len(sections["updated"]) > 0:
                            break
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        if not sections.get("popular") and sections.get("updated"):
            sections["popular"] = sections["updated"][:10]

        return sections

    @cached("manhwatop_latest_pool_v1", ttl_seconds=900)
    def _get_latest_pool(self):
        latest = []
        seen = set()

        def _add(rows):
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id.startswith("?") or manga_id in seen:
                    continue
                seen.add(manga_id)
                latest.append(row)

        def _fetch_rows(path):
            resp = self._request("GET", self._full_url(path), timeout=min(self.timeout, 8))
            soup = make_soup(response_text(resp))
            rows = self._extract_manga_cards(soup)
            before_count = len(latest)
            _add(rows)
            return len(rows) > 0, len(latest) > before_count

        try:
            sections = self.get_home_page_sections()
            _add(sections.get("updated", []))

            listing_paths = [
                "/manga-tag/myreadingmanga/?m_orderby=latest",
                "/manga/?m_orderby=latest",
                "/manga/?m_orderby=new-manga",
            ]

            working_paths = []
            stale_pages = 0
            target_count = 120
            for page in range(1, 3):
                if len(latest) >= target_count:
                    break

                before_page = len(latest)
                bases = working_paths or listing_paths
                next_working = []

                for base in bases:
                    connector = "&" if "?" in base else "?"
                    page_paths = [base] if page == 1 else [
                        f"{base}{connector}page={page}",
                        f"{base}{connector}paged={page}",
                    ]
                    base_worked = False
                    for path in page_paths:
                        try:
                            had_rows, _ = _fetch_rows(path)
                            if had_rows:
                                base_worked = True
                                break
                        except CloudflareBlockedError:
                            raise
                        except Exception:
                            continue

                    if base_worked:
                        next_working.append(base)
                        if page == 1 and len(latest) >= 30:
                            break

                if page == 1 or (not next_working and len(latest) < target_count // 2):
                    try:
                        _fetch_rows(f"/manga/page/{page}/")
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        pass

                if next_working:
                    working_paths = next_working

                if len(latest) == before_page:
                    stale_pages += 1
                    if stale_pages >= 2:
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

    @cached("manhwatop_get_series_catalog_v1", ttl_seconds=43200)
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

            listing_paths = [
                "/manga-tag/myreadingmanga/?m_orderby=latest",
                "/manga/?m_orderby=latest",
                "/manga/?m_orderby=new-manga",
            ]

            stale_pages = 0
            for page in range(1, 12):
                before = len(catalog)

                page_paths = []
                for base in listing_paths:
                    if page == 1:
                        page_paths.append(base)
                    else:
                        connector = "&" if "?" in base else "?"
                        page_paths.append(f"{base}{connector}page={page}")
                        page_paths.append(f"{base}{connector}paged={page}")

                page_paths.append(f"/manga/page/{page}/")

                for path in page_paths:
                    try:
                        before_path = len(catalog)
                        resp = self._request("GET", self._full_url(path))
                        soup = make_soup(response_text(resp))
                        _add(self._extract_manga_cards(soup))
                        if len(catalog) > before_path:
                            break
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue

                if len(catalog) == before:
                    stale_pages += 1
                    if stale_pages >= 4:
                        break
                else:
                    stale_pages = 0
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return catalog

    @cached("manhwatop_get_manga_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        details = {"id": manga_id, "title": manga_id, "image": "", "description": ""}
        try:
            resp = self._request("GET", f"{self.domain}/manga/{manga_id}/")
            soup = make_soup(response_text(resp))

            title_elem = soup.select_one(
                "h1.manga-title, h1.post-title, h1.entry-title, .post-title h1, .summary__content h1, h1"
            )
            if title_elem:
                details["title"] = title_elem.get_text(" ", strip=True)

            img_elem = soup.select_one(
                ".summary_image img, .summary__image img, .manga-image-container img, .thumb img, .tab-summary img"
            )
            if img_elem:
                details["image"] = self._best_image_url(img_elem)
                if details["image"].startswith("/"):
                    details["image"] = self._full_url(details["image"])

            desc_elem = soup.select_one(
                ".description, .summary__content, .summary_content_wrap, .post-content, .entry-content"
            )
            if desc_elem:
                details["description"] = desc_elem.get_text(" ", strip=True)

            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(
                    soup,
                    [
                        ".genres-content a",
                        ".manga-genres a",
                        ".post-content_item a[href*='/genre']",
                    ],
                ),
                from_ld_json(soup),
            )
            details["description"] = append_marker(details["description"], tags, max_chars=0)
        except Exception:
            pass

        return details

    @cached("manhwatop_get_chapters_v2", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        chapters = []
        normalized_manga_id = (manga_id or "").strip().strip("/").lower()

        def _is_target_chapter_url(url):
            if not url:
                return False

            candidate = url.strip()
            if candidate.startswith("/"):
                candidate = self._full_url(candidate)

            try:
                path = (urlparse(candidate).path or "").lower()
            except Exception:
                path = candidate.lower()

            prefix = f"/manga/{normalized_manga_id}/"
            if prefix in path:
                return True

            alt_prefix = f"/{normalized_manga_id}/"
            return alt_prefix in path and "chapter" in path

        def _chapter_id_from_url(url):
            candidate = url.strip()
            if candidate.startswith("/"):
                candidate = self._full_url(candidate)
            path = (urlparse(candidate).path or "").strip("/")
            if not path:
                return ""
            return path.split("/")[-1]

        def _parse_chapter_nodes(soup_obj):
            parsed = []
            selectors = [
                "#manga-chapters-holder .wp-manga-chapter a",
                ".listing-chapters_wrap ul.main.version-chap .wp-manga-chapter a",
                "ul.main.version-chap .wp-manga-chapter a",
                "#chapterlist .eph-num a",
                ".page-content-listing .wp-manga-chapter a",
                ".wp-manga-chapter a",
                ".chapter a",
            ]

            seen_urls = set()
            for selector in selectors:
                for ch in soup_obj.select(selector):
                    url = (ch.get("href") or "").strip()
                    if not url or not _is_target_chapter_url(url):
                        continue

                    full_url = url if not url.startswith("/") else self._full_url(url)
                    canonical = full_url.rstrip("/")
                    if canonical in seen_urls:
                        continue
                    seen_urls.add(canonical)

                    chapter_id = _chapter_id_from_url(full_url)
                    if not chapter_id:
                        continue

                    name_elem = ch.select_one(".chapter-link") or ch.select_one(".chapternum")
                    name = name_elem.get_text(" ", strip=True) if name_elem else ch.get_text(" ", strip=True)
                    if not name:
                        name = chapter_id

                    parent = ch.find_parent(["li", "tr", "article", "div"])
                    release_node = parent.select_one(".chapter-release-date, .post-on, time") if parent else None
                    release_text = release_node.get_text(" ", strip=True) if release_node else ""
                    row_text = " ".join(parent.stripped_strings) if parent else ""
                    parsed.append({"id": chapter_id, "name": append_release_label(name, release_text or row_text)})

                if parsed:
                    break

            return parsed

        try:
            resp = self._request("GET", f"{self.domain}/manga/{manga_id}/")
            soup = make_soup(response_text(resp))
            series_url = (resp.url or f"{self.domain}/manga/{manga_id}/").split("#", 1)[0]
            if "?" in series_url:
                series_url = series_url.split("?", 1)[0]
            if not series_url.endswith("/"):
                series_url += "/"

            chapters = _parse_chapter_nodes(soup)

            if not chapters:
                try:
                    headers = {
                        "X-Requested-With": "XMLHttpRequest",
                        "Referer": series_url,
                        "Origin": self.domain,
                    }
                    ajax_resp = self._request("POST", f"{series_url}ajax/chapters/", data={}, headers=headers)
                    if ajax_resp.ok and ajax_resp.text:
                        ajax_soup = make_soup(ajax_resp.text)
                        chapters = _parse_chapter_nodes(ajax_soup)
                except Exception:
                    pass

            if not chapters:
                body = resp.text
                post_id = None
                nonce = None

                for selector in ("[data-post-id]", "[data-id]", ".wp-manga", "#manga-chapters-holder"):
                    host = soup.select_one(selector)
                    if host:
                        post_id = host.get("data-post-id") or host.get("data-id")
                        if post_id:
                            break

                post_match = re.search(r'"manga_id"\s*:\s*"?(\d+)"?', body)
                if not post_id and post_match:
                    post_id = post_match.group(1)

                nonce_patterns = [
                    r'"ajax_nonce"\s*:\s*"([^"]+)"',
                    r'"nonce"\s*:\s*"([^"]+)"',
                    r'"madara_load_nonce"\s*:\s*"([^"]+)"',
                    r"data-nonce=['\"]([^'\"]+)['\"]",
                ]
                for pattern in nonce_patterns:
                    match = re.search(pattern, body)
                    if match:
                        nonce = match.group(1)
                        break

                if post_id:
                    payload_attempts = [
                        {"action": "manga_get_chapters", "manga": str(post_id), "manga_id": str(post_id)},
                        {"action": "manga_get_chapters", "manga": str(post_id)},
                        {"action": "manga_get_chapters", "manga_id": str(post_id)},
                    ]

                    headers = {
                        "X-Requested-With": "XMLHttpRequest",
                        "Referer": series_url,
                        "Origin": self.domain,
                    }

                    for payload in payload_attempts:
                        if nonce:
                            payload["nonce"] = nonce
                            payload["_wpnonce"] = nonce

                        ajax_resp = self._request(
                            "POST",
                            f"{self.domain}/wp-admin/admin-ajax.php",
                            data=payload,
                            headers=headers,
                        )
                        if not (ajax_resp.ok and ajax_resp.text):
                            continue

                        ajax_text = ajax_resp.text
                        try:
                            ajax_json = ajax_resp.json()
                            if isinstance(ajax_json, dict):
                                ajax_text = ajax_json.get("data") or ajax_json.get("html") or ajax_text
                            elif isinstance(ajax_json, str):
                                ajax_text = ajax_json
                        except Exception:
                            pass

                        ajax_soup = make_soup(ajax_text)
                        chapters = _parse_chapter_nodes(ajax_soup)
                        if chapters:
                            break

            seen_ids = set()
            deduped = []
            for chapter in chapters:
                chapter_id = str(chapter.get("id", "")).strip()
                if not chapter_id or chapter_id in seen_ids:
                    continue
                seen_ids.add(chapter_id)
                deduped.append({"id": chapter_id, "name": chapter.get("name", chapter_id)})

            chapters = deduped
        except Exception:
            pass

        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        pages = []
        try:
            resp = self._request("GET", f"{self.domain}/manga/{manga_id}/{chapter_id}/")
            soup = make_soup(response_text(resp))

            seen_pages = set()
            for img in soup.select("#readerarea img, .reading-content img, .wp-manga-chapter-img"):
                url = self._best_image_url(img)
                if not url and img.get("srcset"):
                    try:
                        src_parts = []
                        for item in str(img.get("srcset")).split(","):
                            token = item.strip()
                            if not token:
                                continue
                            pieces = token.split()
                            src_parts.append(pieces[0])
                        if src_parts:
                            url = src_parts[-1]
                    except Exception:
                        pass

                if not url:
                    continue

                clean = url.strip()
                if clean.startswith("/"):
                    clean = self._full_url(clean)
                if clean not in seen_pages:
                    seen_pages.add(clean)
                    pages.append(clean)

            if not pages:
                found = re.findall(
                    r'https://[^"\'< >\s]+\.(?:webp|png|jpg|jpeg)',
                    resp.text,
                    flags=re.IGNORECASE,
                )
                seen = set()
                for url in found:
                    low = url.lower()
                    if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                        continue
                    if url in seen:
                        continue
                    seen.add(url)
                    pages.append(url)
        except Exception:
            pass

        return {"id": chapter_id, "mangaId": manga_id, "pages": pages}

    def _download_image_direct(self, url):
        """Direct-session image fetch for CDN hosts that reject the pinned transport.

        s3.manhwatop.com answers the pinned http.client transport with a 403
        page while serving the same bytes to a normal session GET, so retry
        failed downloads here with the SSRF guards kept in place.
        """
        payload = {"ok": False, "status_code": 0, "content_type": "", "data": ""}
        target = str(url or "").strip()
        if not target or target.startswith("data:"):
            return payload
        try:
            parsed = urlparse(target)
        except Exception:
            return payload
        if parsed.scheme not in ("http", "https"):
            return payload
        if _blocked_image_host(parsed.hostname or "") or is_ssrf_blocked_url(target):
            return payload
        for session in self._sessions:
            if session is None:
                continue
            try:
                user_agent = session.headers.get("User-Agent") or DEFAULT_UA
            except Exception:
                user_agent = DEFAULT_UA
            headers = {
                "User-Agent": user_agent,
                "Accept": "image/webp,image/apng,image/png,image/jpeg,image/*,*/*;q=0.8",
                "Accept-Language": "en-US,en;q=0.9",
                "Referer": f"{self.domain}/",
                "Origin": self.domain,
            }
            current = target
            for _ in range(5):
                try:
                    resp = session.get(
                        current,
                        headers=headers,
                        timeout=self.timeout,
                        stream=True,
                        allow_redirects=False,
                    )
                except Exception:
                    break
                location = (resp.headers.get("Location") or "").strip()
                if resp.status_code in (301, 302, 303, 307, 308) and location:
                    try:
                        resp.close()
                    except Exception:
                        pass
                    current = urljoin(current, location)
                    try:
                        redirect_host = urlparse(current).hostname or ""
                    except Exception:
                        break
                    if _blocked_image_host(redirect_host) or is_ssrf_blocked_url(current):
                        break
                    continue
                try:
                    payload["status_code"] = int(resp.status_code or 0)
                except (TypeError, ValueError):
                    payload["status_code"] = 0
                payload["content_type"] = (resp.headers.get("Content-Type") or "").strip()
                if resp.status_code != 200:
                    try:
                        resp.close()
                    except Exception:
                        pass
                    break
                body = _read_response_body_capped(resp)
                try:
                    resp.close()
                except Exception:
                    pass
                if body is None or not is_supported_image_payload(body, payload["content_type"]):
                    break
                payload["ok"] = True
                payload["data"] = base64.b64encode(body).decode("ascii")
                return payload
        return payload

    def download_image(self, url):
        if "/api/common/resource/sync" not in (url or ""):
            first = download_image_with_sessions(
                self._sessions,
                url,
                referer=f"{self.domain}/",
                origin=self.domain,
                timeout=self.timeout,
                site_hint=self.SITE_TAG,
            )
            if first.get("ok"):
                return first
            direct = self._download_image_direct(url)
            return direct if direct.get("ok") else first

        payload = {
            "ok": False,
            "status_code": 0,
            "content_type": "",
            "data": "",
        }

        if not url:
            return payload

        headers = {
            "Referer": f"{self.domain}/",
            "Origin": self.domain,
            "Accept": "image/webp,image/apng,image/png,image/jpeg,image/*,*/*;q=0.8",
            "Accept-Language": "en-US,en;q=0.9",
            "Cache-Control": "no-cache",
            "Pragma": "no-cache",
            "Sec-Fetch-Dest": "image",
            "Sec-Fetch-Mode": "no-cors",
            "Sec-Fetch-Site": "same-origin",
        }

        for session in self._sessions:
            response = _safe_session_get(
                session,
                url,
                timeout=self.timeout,
                headers=headers,
                max_redirects=4,
                stream=True,
            )
            if response is None:
                continue

            payload["status_code"] = int(response.status_code)
            payload["content_type"] = (response.headers.get("Content-Type") or "").strip()
            body = _read_response_body_capped(response) if response.status_code < 400 else None
            try:
                response.close()
            except Exception:
                pass
            if response.status_code != 200 or body is None:
                continue
            if not is_supported_image_payload(body, payload["content_type"]):
                continue

            payload["ok"] = True
            payload["data"] = base64.b64encode(body).decode("ascii")
            return payload
        return payload

    @cached("manhwatop_search_manga_v1", ttl_seconds=600, cache_empty=True)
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
            search_paths = [
                ("/", {"s": q_raw, "post_type": "wp-manga"}),
                ("/", {"s": q_raw}),
                ("/", {"s": q_raw, "post_type": "wp-manga", "m_orderby": "latest"}),
            ]

            for path, params in search_paths:
                try:
                    resp = self._request("GET", self._full_url(path), params=params)
                    soup = make_soup(response_text(resp))
                    for card in self._extract_manga_cards(soup):
                        _upsert(card, source_bias=120)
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
                sections = self.get_home_page_sections()
                for row in sections.get("updated", []):
                    _upsert(row, source_bias=30)
                for row in sections.get("popular", []):
                    _upsert(row, source_bias=24)

            good_results = sum(1 for entry in ranked.values() if entry.get("score", 0) > 900)
            best_ranked = max((entry.get("score", 0) for entry in ranked.values()), default=0)
            if good_results < 10 and (len(ranked) < 4 or best_ranked < 700):
                fallback_paths = [
                    "/manga/?m_orderby=latest",
                    "/manga/?m_orderby=latest&paged=2",
                    "/manga/?m_orderby=new-manga",
                ]

                for path in fallback_paths[:4]:
                    try:
                        resp = self._request("GET", self._full_url(path))
                        soup = make_soup(response_text(resp))
                        for row in self._extract_manga_cards(soup):
                            _upsert(row, source_bias=12)
                        good_now = sum(1 for entry in ranked.values() if entry.get("score", 0) > 900)
                        if good_now >= 10:
                            break
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

        ordered = sorted(ranked.values(), key=lambda entry: entry.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:200]]


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._request("GET", f"{self.domain}/manga/{slug}/"), offset=offset, limit=limit)
