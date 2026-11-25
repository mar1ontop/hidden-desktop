import html
import json
import requests
import re
import threading
from concurrent.futures import ThreadPoolExecutor, as_completed
from urllib.parse import quote_plus
from .cache import cached
from ._http import (
    NON_CONTENT_IMAGE_SKIP,
    make_soup,
    parse_retry_after_seconds,
    node_text_or_meta_content,
    normalize_chapter_page_urls,
    optimize_session,
)
from ._time_utils import append_release_label
from ._cf import build_sessions, is_cloudflare_block, request_with_fallback
from ._errors import CloudflareBlockedError


class AsuraScans:
    SITE_TAG = "asurascans"
    API_BASE = "https://api.asurascans.com"
    _BATCH_SUFFIX_RE = re.compile(r"-[0-9a-f]{8}$", re.IGNORECASE)

    def __init__(self):
        self.domain = "https://asurascans.com"
        self.session, self.cf_session, ua = build_sessions(
            "asurascans", f"{self.domain}/", use_cloudscraper=False
        )
        self.timeout = 8
        if not self.cf_session:
            self.cf_session = self.session
        self._http_lock = threading.RLock()
        self._api_session = requests.Session()
        try:
            base_headers = dict(getattr(self.session, "headers", {}) or {})
            if base_headers:
                self._api_session.headers.update(base_headers)
            self._api_session.cookies.update(self.session.cookies)
        except Exception:
            pass
        self._api_session.headers.setdefault(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
        )
        self._api_session.headers.setdefault("Accept", "application/json")
        try:
            optimize_session(self._api_session, pool_connections=8, pool_maxsize=16)
        except TypeError:
            try:
                optimize_session(self._api_session)
            except Exception:
                pass
        except Exception:
            pass

        self._detached_session = requests.Session()
        try:
            base_headers = dict(getattr(self.session, "headers", {}) or {})
            if base_headers:
                self._detached_session.headers.update(base_headers)
            self._detached_session.cookies.update(self.session.cookies)
            optimize_session(self._detached_session, pool_connections=12, pool_maxsize=12)
        except Exception:
            pass

    def _get(self, path, **kwargs):
        url = path if path.startswith("http") else f"{self.domain}{path}"
        sessions = [self.cf_session, self.session] if self.cf_session != self.session else [self.session]
        kwargs.setdefault("timeout", self.timeout)
        with self._http_lock:
            return request_with_fallback(sessions, "GET", url, **kwargs)

    def _snapshot_request_state(self):
        with self._http_lock:
            sess = self.session or self.cf_session
            headers = dict(getattr(sess, "headers", {}) or {})
            try:
                cookies = requests.utils.dict_from_cookiejar(sess.cookies)
            except Exception:
                cookies = {}
        return headers, cookies

    def _get_detached(self, path, **kwargs):
        url = path if str(path).startswith("http") else f"{self.domain}{path}"
        headers, cookies = self._snapshot_request_state()
        extra_headers = kwargs.pop("headers", None) or {}
        headers.update(extra_headers)
        kwargs.setdefault("timeout", self.timeout)
        sess = getattr(self, "_detached_session", None)
        if sess is not None:
            try:
                sess.cookies.update(cookies)
                return request_with_fallback(
                    [sess], "GET", url, headers=headers,
                    _site_hint=self.SITE_TAG, **kwargs,
                )
            except CloudflareBlockedError:
                raise
            except Exception:
                pass
        fallback = requests.Session()
        try:
            return request_with_fallback(
                [fallback], "GET", url, headers=headers, cookies=cookies,
                _site_hint=self.SITE_TAG, **kwargs,
            )
        finally:
            try:
                fallback.close()
            except Exception:
                pass

    def _get_api(self, path, *, timeout=5, **kwargs):
        url = path if str(path).startswith("http") else f"{self.API_BASE}{path}"
        headers = dict(kwargs.pop("headers", None) or {})
        headers.setdefault("Accept", "application/json")
        return request_with_fallback(
            [self._api_session], "GET", url, timeout=timeout, headers=headers,
            _site_hint=self.SITE_TAG, **kwargs,
        )

    def _normalize_manga_id(self, manga_id):
        value = (manga_id or "").strip().rstrip("/")
        if not value:
            return ""
        return self._BATCH_SUFFIX_RE.sub("", value)

    def _absolutize_image(self, image):
        value = (image or "").strip()
        if not value:
            return ""
        if value.startswith("//"):
            return f"https:{value}"
        if value.startswith("/"):
            return f"{self.domain}{value}"
        return value

    def _series_card(self, manga_id, title, image):
        manga_id = self._normalize_manga_id(manga_id)
        if not manga_id:
            return None
        title = (title or "").strip() or manga_id.replace("-", " ").title()
        if str(title).strip().lower().startswith("chapter "):
            return None
        return {
            "id": manga_id,
            "mangaId": manga_id,
            "title": title,
            "image": self._absolutize_image(image),
        }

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

    def _extract_series_cards(self, soup):
        cards = []
        for a in soup.select('a[href*="/series/"], a[href*="/comics/"]'):
            href = (a.get('href') or '').strip().rstrip('/')
            if '/series/' not in href and '/comics/' not in href:
                continue
            if '/chapter/' in href.lower():
                continue
            manga_id = href.split('/')[-1]
            if not manga_id or 'chapter' in manga_id.lower() or manga_id.isdigit():
                continue
            img = a.select_one('img')
            title = (
                a.get('title') or
                (img.get('alt') if img else '') or
                a.get_text(' ', strip=True) or
                manga_id.replace('-', ' ').title()
            )
            image = ''
            if img:
                image = img.get('src') or img.get('data-src') or img.get('data-lazy-src') or ''
            card = self._series_card(manga_id, title, image)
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

    @cached('asurascans_popular_ranking_v3', ttl_seconds=7200)
    def _get_popular_ranking(self):
        popular = []
        try:
            response = self._get_detached("/series-ranking")
            soup = self._soup_from_response(response)
            seen = set()
            for a in soup.select('a[href*="/comics/"]'):
                href = (a.get('href') or '').strip().rstrip('/')
                if '/comics/' not in href or '/chapter/' in href.lower():
                    continue
                manga_id = href.split('/')[-1]
                if not manga_id or manga_id.isdigit() or 'chapter' in manga_id.lower():
                    continue
                canonical_id = self._normalize_manga_id(manga_id)
                if not canonical_id or canonical_id in seen:
                    continue
                seen.add(canonical_id)
                img = a.select_one('img')
                title = (
                    (img.get('alt') if img else '') or
                    a.get('title') or
                    a.get_text(' ', strip=True) or
                    canonical_id.replace('-', ' ').title()
                )
                title = re.sub(r'^\d+\s+', '', title.strip()).strip()
                title = re.sub(r'\s+\d+\.\d+$', '', title).strip()
                image = ''
                if img:
                    image = img.get('src') or img.get('data-src') or img.get('data-lazy-src') or ''
                card = self._series_card(canonical_id, title, image)
                if card:
                    popular.append(card)
        except CloudflareBlockedError:
            raise
        except Exception:
            pass
        return popular

    def _parse_home_updated_sections(self, soup):
        updated = []
        for h2 in soup.select('h2'):
            title_text_lower = h2.text.strip().lower()
            links = h2.find_parent('section') or h2.find_parent('div', class_=lambda x: x and 'col-span-12' in x)
            if not links and h2.parent is not None:
                links = h2.parent.parent
            if links is None:
                continue

            seen = set()
            cards = []

            containers = links.select('div.grid.grid-cols-12')
            if containers:
                for container in containers:
                    series_link = container.select_one('a[href*="/comics/"], a[href*="/series/"]')
                    if not series_link:
                        continue
                    href = series_link.get('href', '')
                    if '/chapter/' in href.lower():
                        continue
                    manga_id = href.rstrip('/').split('/')[-1]
                    if not manga_id or manga_id.isdigit() or 'chapter' in manga_id.lower():
                        continue
                    canonical_id = self._normalize_manga_id(manga_id)
                    if not canonical_id or canonical_id in seen:
                        continue
                    seen.add(canonical_id)

                    img = series_link.select_one('img')
                    title_link = container.select_one('a.font-bold') or series_link
                    title_text = (
                        (img.get('alt') if img else None)
                        or title_link.get('title')
                        or title_link.get_text(' ', strip=True)
                        or canonical_id.replace('-', ' ').title()
                    )
                    image = (img.get('src') or img.get('data-src') or img.get('data-lazy-src') or '') if img else ''

                    chapter_link = container.select_one('a[href*="/chapter/"]')
                    latest_chapter = ""
                    if chapter_link:
                        raw_text = chapter_link.get_text(' ', strip=True)
                        ch_match = re.search(r'(Chapter\s*\d+(?:\.\d+)?)', raw_text, re.IGNORECASE)
                        if ch_match:
                            latest_chapter = ch_match.group(1)
                        else:
                            latest_chapter = raw_text.split('day')[0].split('hour')[0].split('minute')[0].strip()

                    card = self._series_card(canonical_id, title_text.strip(), image)
                    if card:
                        if latest_chapter:
                            card["latest_chapter"] = latest_chapter
                        cards.append(card)
            else:
                a_tags = links.select('a[href*="/comics/"]') + links.select('a[href*="/series/"]')
                for a in a_tags:
                    href = a.get('href', '')
                    if '/series/' not in href and '/comics/' not in href:
                        continue
                    if '/chapter/' in href.lower():
                        continue
                    manga_id = href.rstrip('/').split('/')[-1]
                    if not manga_id or manga_id.isdigit() or 'chapter' in manga_id.lower():
                        continue
                    canonical_id = self._normalize_manga_id(manga_id)
                    if not canonical_id or canonical_id in seen:
                        continue
                    seen.add(canonical_id)
                    img = a.select_one('img')
                    title_text = (
                        (img.get('alt') if img else None)
                        or a.get('title')
                        or a.get_text(' ', strip=True)
                        or canonical_id.replace('-', ' ').title()
                    )
                    image = (img.get('src') or img.get('data-src') or img.get('data-lazy-src') or '') if img else ''
                    card = self._series_card(canonical_id, title_text, image)
                    if card:
                        cards.append(card)

            if 'latest' in title_text_lower:
                updated.extend(cards)
        return updated

    def _fetch_home_html(self):
        response = self._get_detached("/")
        return self._soup_from_response(response)

    @cached('asurascans_home_v6', ttl_seconds=14400)
    def get_home_page_sections(self):
        try:
            res = {'popular': [], 'updated': []}
            home_soup = None
            popular = []

            with ThreadPoolExecutor(max_workers=2) as pool:
                home_fut = pool.submit(self._fetch_home_html)
                rank_fut = pool.submit(self._get_popular_ranking)
                try:
                    home_soup = home_fut.result()
                except CloudflareBlockedError:
                    raise
                except Exception:
                    home_soup = None
                try:
                    popular = rank_fut.result() or []
                except CloudflareBlockedError:
                    raise
                except Exception:
                    popular = []

            if home_soup is not None:
                res['updated'] = self._parse_home_updated_sections(home_soup)

            res['popular'] = popular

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

    def _fetch_listing_cards(self, path):
        try:
            resp = self._get_detached(path)
            soup = self._soup_from_response(resp)
            return self._extract_series_cards(soup)
        except Exception:
            return []

    @cached('asurascans_latest_pool_v3', ttl_seconds=900)
    def _get_latest_pool(self, max_pages=2):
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

            listing_bases = ["/comics", "/series"]
            safe_pages = max(2, min(int(max_pages or 2), 20))
            target_count = max(80, safe_pages * 40)
            paths = []
            for base in listing_bases:
                for page in range(1, safe_pages + 1):
                    paths.append(base if page == 1 else f"{base}?page={page}")

            with ThreadPoolExecutor(max_workers=4) as pool:
                for cards in pool.map(self._fetch_listing_cards, paths):
                    if len(latest) >= target_count:
                        break
                    _add(cards)
        except Exception:
            pass

        return latest

    def get_latest_batch(self, offset=0, limit=30):
        safe_offset = max(0, int(offset or 0))
        safe_limit = max(1, min(int(limit or 30), 80))

        pages_needed = max(2, (safe_offset + safe_limit + 40) // 40)
        latest = self._get_latest_pool(pages_needed)
        cards = latest[safe_offset:safe_offset + safe_limit]
        next_offset = safe_offset + len(cards)
        has_more = next_offset < len(latest)

        return {
            "cards": cards,
            "hasMore": has_more,
            "nextOffset": next_offset,
        }

    @cached('get_series_catalog', ttl_seconds=43200)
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

            listing_bases = ["/comics", "/series"]
            for base in listing_bases:
                stale_pages = 0
                for page in range(1, 12):
                    path = base if page == 1 else f"{base}?page={page}"
                    try:
                        resp = self._get(path)
                        soup = self._soup_from_response(resp)
                        before = len(catalog)
                        _add(self._extract_series_cards(soup))
                        if len(catalog) == before:
                            stale_pages += 1
                            if stale_pages >= 3:
                                break
                        else:
                            stale_pages = 0
                    except Exception:
                        stale_pages += 1
                        if stale_pages >= 3:
                            break
        except Exception:
            pass

        return catalog

    @cached('get_manga_details_v2', ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        try:
            series_id = self._normalize_manga_id(manga_id) or manga_id
            
            try:
                response = self._get_api(f"/api/series/{series_id}", timeout=3.5)
                if response.status_code == 200:
                    data = response.json().get('series', {})
                    if data:
                        title = data.get('title') or series_id.replace('-', ' ').title()
                        desc_html = data.get('description') or ''
                        description = html.unescape(re.sub(r'<[^>]+>', '', desc_html or '')).strip()
                        if not description:
                            description = "AsuraScans description unavailable."
                        
                        tags = [
                            g.get('name')
                            for g in (data.get('genres') or [])
                            if isinstance(g, dict) and g.get('name')
                        ]
                        if tags:
                            tag_text = ", ".join(tags)
                            description = f"{description}\n\nGenres: {tag_text}"
                            
                        image = data.get('cover') or ""
                        image = self._absolutize_image(image)
                        
                        return {
                            "id": series_id,
                            "title": title,
                            "image": image,
                            "description": description[:3000]
                        }
            except Exception:
                pass
                
            response = self._get(f"/comics/{series_id}", timeout=min(self.timeout, 8))
            if response.status_code >= 400:
                response = self._get(f"/series/{series_id}", timeout=min(self.timeout, 8))
            soup = self._soup_from_response(response)

            title = self._first_text(soup, [
                'meta[property="og:title"]',
                'h1',
                'title',
            ])
            if not title:
                title = manga_id.replace('-', ' ').title()

            description = self._first_text(soup, [
                'meta[property="og:description"]',
                'meta[name="description"]',
            ])
            tags = []

            if not description:
                for script in soup.find_all('script', type='application/ld+json'):
                    try:
                        ld = json.loads(script.get_text())
                        if isinstance(ld, dict):
                            if not description and ld.get('description'):
                                description = ld.get('description')
                            if not tags and ld.get('genre'):
                                g = ld.get('genre')
                                if isinstance(g, list):
                                    tags = [str(x) for x in g]
                                elif isinstance(g, str):
                                    tags = [g]
                    except Exception:
                        pass

            if not description:
                description = self._first_text(soup, [
                    'div.entry-content',
                    'div.text-sm',
                    'p',
                ])
            if not description:
                description = "AsuraScans description unavailable."

            if not tags:
                genre_nodes = soup.select(
                    ".genres-content a, .manga-genres a, .gcon a, span.genres a"
                )[:24]
                for a in genre_nodes:
                    t = a.get_text(strip=True)
                    if t and t.lower() not in {"all", "manga", "manhua", "manhwa"} and t not in tags:
                        tags.append(t)

            if tags:
                tag_text = ", ".join(tags)
                if description:
                    description = f"{description}\n\nGenres: {tag_text}"
                else:
                    description = f"Genres: {tag_text}"

            image = self._first_attr(soup, [
                'meta[property="og:image"]',
                'meta[name="twitter:image"]',
                '.series-image img',
                '.entry-content img',
            ], 'content')
            if not image:
                image = self._first_attr(soup, ['.series-image img', '.entry-content img', 'img'], 'src')
            image = self._absolutize_image(image)

            return {
                "id": series_id,
                "title": title,
                "image": image,
                "description": description[:3000]
            }
        except (requests.RequestException, ValueError, TypeError, AttributeError, KeyError) as ex:
            return {
                "id": manga_id,
                "title": manga_id,
                "image": "",
                "description": "",
                "_error": {
                    "type": type(ex).__name__,
                    "message": str(ex),
                },
            }

    @staticmethod
    def _chapter_sort_key(item):
        try:
            return float(item.get("id", "0"))
        except Exception:
            return -1.0

    def _chapters_from_api(self, series_id):
        try:
            resp = self._get_api(f"/api/series/{series_id}/chapters", timeout=5)
            if resp.status_code >= 400:
                return []
            payload = resp.json()
            rows = payload.get("data") if isinstance(payload, dict) else None
            if not isinstance(rows, list) or not rows:
                return []

            chapters = []
            for row in rows:
                if not isinstance(row, dict):
                    continue
                if row.get("is_premium") or row.get("is_locked"):
                    continue
                page_count = row.get("page_count")
                if page_count is not None and int(page_count or 0) == 0:
                    continue

                number = row.get("number")
                if number is None:
                    continue
                ch_id = str(number).strip()
                if not ch_id:
                    continue

                title_suffix = (row.get("title") or "").strip()
                base_name = f"Chapter {ch_id}"
                if title_suffix and title_suffix.lower() not in {base_name.lower(), ch_id.lower()}:
                    if len(title_suffix) <= 40:
                        base_name = f"{base_name} {title_suffix}"

                published = row.get("published_at") or row.get("created_at") or ""
                chapters.append({
                    "id": ch_id,
                    "name": append_release_label(base_name, published),
                })

            chapters.sort(key=self._chapter_sort_key, reverse=True)
            return chapters
        except Exception:
            return []

    def _chapters_from_html(self, series_id):
        response = self._get(f"/comics/{series_id}")
        if response.status_code >= 400:
            response = self._get(f"/series/{series_id}")
        soup = self._soup_from_response(response)
        chapter_map = {}
        order = []

        for a in soup.select('a[href*="/chapter/"]'):
            href = (a.get('href', '') or '').strip()
            if '/chapter/' not in href:
                continue
            ch_match = re.search(r'/chapter/(\d+(?:\.\d+)?)', href)
            if not ch_match:
                continue
            ch_id = ch_match.group(1)

            row_text = " ".join(a.stripped_strings)
            parent = a.find_parent(['li', 'tr', 'article', 'div'])
            if parent:
                parent_text = " ".join(parent.stripped_strings)
                if len(parent_text) > len(row_text):
                    row_text = parent_text

            candidate = {
                "id": ch_id,
                "name": append_release_label(f"Chapter {ch_id}", row_text),
            }

            score = min(len(row_text), 80) / 100.0
            prev = chapter_map.get(ch_id)
            if prev is None:
                chapter_map[ch_id] = (candidate, score)
                order.append(ch_id)
            else:
                if score > prev[1]:
                    chapter_map[ch_id] = (candidate, score)

        chapters = [chapter_map[ch_id][0] for ch_id in order]

        chapters.sort(key=self._chapter_sort_key, reverse=True)

        if not chapters:
            return []

        to_check = chapters[:5]
        premium_ids = set()

        def _is_blocked(item):
            ch_id = item.get("id")
            ch_num = self._chapter_number_from_id(ch_id)
            if not ch_num:
                return None
            try:
                resp = self._get_api(
                    f"/api/series/{series_id}/chapters/{ch_num}",
                    timeout=3,
                )
                if resp.status_code != 200:
                    return None
                payload = resp.json()
                chapter = (payload.get("data") or {}).get("chapter") or {}
                if chapter.get("is_premium") or chapter.get("is_locked") or chapter.get("page_count") == 0:
                    return ch_id
            except Exception:
                return None
            return None

        with ThreadPoolExecutor(max_workers=min(5, len(to_check))) as pool:
            futures = [pool.submit(_is_blocked, item) for item in to_check]
            for fut in as_completed(futures):
                try:
                    blocked = fut.result()
                    if blocked:
                        premium_ids.add(str(blocked))
                except Exception:
                    pass

        if premium_ids:
            chapters = [c for c in chapters if str(c.get("id")) not in premium_ids]
        return chapters

    @cached('get_chapters_v6', ttl_seconds=1800)
    def get_chapters(self, manga_id):
        try:
            series_id = self._normalize_manga_id(manga_id) or manga_id
            api_chapters = self._chapters_from_api(series_id)
            if api_chapters:
                return api_chapters
            return self._chapters_from_html(series_id)
        except (requests.RequestException, ValueError, TypeError, AttributeError, KeyError):
            return []

    def _chapter_number_from_id(self, chapter_id):
        value = str(chapter_id or "").strip()
        if not value:
            return ""
        match = re.search(r"(?:chapter|ch)[-_]?(\d+(?:\.\d+)?)", value, re.IGNORECASE)
        if match:
            return match.group(1)
        match = re.search(r"(\d+(?:\.\d+)?)", value)
        return match.group(1) if match else value

    def _pages_from_asura_api(self, manga_id, chapter_id):
        chapter_number = self._chapter_number_from_id(chapter_id)
        if not chapter_number:
            return []

        try:
            resp = self._get_api(
                f"/api/series/{manga_id}/chapters/{chapter_number}",
                timeout=self.timeout,
            )
            if resp.status_code >= 400:
                return []
            payload = resp.json()
            chapter = (payload.get("data") or {}).get("chapter") or {}
            raw_pages = chapter.get("pages") or []
            pages = []
            for item in raw_pages:
                if isinstance(item, dict):
                    url = (item.get("url") or "").strip()
                else:
                    url = str(item or "").strip()
                if url and url not in pages:
                    pages.append(url)
            return pages
        except Exception:
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        series_id = self._normalize_manga_id(manga_id) or manga_id

        pages = normalize_chapter_page_urls(self._pages_from_asura_api(series_id, chapter_id))
        if pages:
            return {
                "id": chapter_id,
                "chapterId": chapter_id,
                "mangaId": series_id,
                "pages": pages,
            }

        try:
            response = self._get(f"/comics/{series_id}/chapter/{chapter_id}")
            if response.status_code >= 400:
                response = self._get(f"/series/{series_id}/chapter/{chapter_id}")

            html_text = response.text.replace("&quot;", '"').replace('\\"', '"')
            for u in re.findall(r'https://[^"\'<>\s]+\.(?:webp|png|jpg|jpeg)', html_text):
                low = u.lower()
                if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                    continue
                if re.search(r"-\d{2,4}x\d{2,4}\.(?:webp|png|jpg|jpeg)$", low):
                    continue
                if u not in pages:
                    pages.append(u)

            return {
                "id": chapter_id,
                "chapterId": chapter_id,
                "mangaId": series_id,
                "pages": pages,
            }
        except (requests.RequestException, ValueError, TypeError, AttributeError, KeyError):
            return {
                "id": chapter_id,
                "chapterId": chapter_id,
                "mangaId": series_id,
                "pages": [],
            }

    @cached('asurascans_search_manga_v2', ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = (query or "").strip()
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

        def _store_ranked(manga_id, title, image, score):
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

        def _upsert(row, source_bias=0):
            manga_id = self._normalize_manga_id(str(row.get("id", "")).strip())
            if not manga_id:
                return

            title = str(row.get("title", "") or "").strip() or manga_id.replace("-", " ").title()
            image = self._absolutize_image(str(row.get("image", "") or "").strip())
            score = _score(title, manga_id)
            if score <= 0:
                return

            score += source_bias
            _store_ranked(manga_id, title, image, score)

        def _ingest_api_rows(rows, source_bias=150, *, allow_unscored=False):
            if not isinstance(rows, list):
                return
            for item in rows:
                if not isinstance(item, dict):
                    continue
                slug = str(item.get("slug") or "").strip()
                if not slug:
                    continue
                title = (item.get("title") or "").strip()
                cover = item.get("cover") or item.get("thumbnail") or item.get("image") or ""
                card = self._series_card(slug, title, cover)
                if not card:
                    continue

                score = _score(card["title"], card["id"])
                alts = item.get("alt_titles") or []
                if isinstance(alts, list):
                    for alt in alts[:12]:
                        alt_s = str(alt or "").strip()
                        if alt_s:
                            score = max(score, _score(alt_s, card["id"]))
                if score <= 0:
                    if not allow_unscored:
                        continue
                    score = 40

                score += source_bias
                _store_ranked(card["id"], card["title"], card.get("image") or "", score)

        try:
            q_encoded = quote_plus(q_raw)

            for api_path in (
                f"/api/search?q={q_encoded}",
                f"/api/series?q={q_encoded}",
            ):
                try:
                    resp = self._get_api(api_path, timeout=4)
                    if resp.status_code != 200:
                        continue
                    payload = resp.json()
                    rows = payload.get("data") if isinstance(payload, dict) else None
                    if not rows:
                        continue
                    _ingest_api_rows(
                        rows,
                        source_bias=150,
                        allow_unscored=api_path.startswith("/api/search"),
                    )
                    if ranked:
                        break
                except Exception:
                    continue

            if not ranked:
                search_requests = [
                    (f"/series?q={q_encoded}", None),
                    ("/", {"s": q_raw}),
                    ("/search", {"q": q_raw}),
                ]
                for path, params in search_requests:
                    try:
                        response = self._get(path, params=params)
                        soup = self._soup_from_response(response)
                        for a in soup.select('a[href*="/series/"], a[href*="/comics/"]'):
                            href = (a.get('href') or '').strip()
                            if '/series/' not in href and '/comics/' not in href:
                                continue
                            if '/chapter/' in href.lower():
                                continue

                            manga_id = self._normalize_manga_id(href.rstrip('/').split('/')[-1])
                            if not manga_id:
                                continue

                            img = a.select_one('img')
                            title = (
                                a.get('title') or
                                (img.get('alt') if img else '') or
                                a.get_text(' ', strip=True) or
                                manga_id.replace('-', ' ').title()
                            )
                            image = ''
                            if img:
                                image = img.get('src') or img.get('data-src') or img.get('data-lazy-src') or ''

                            card = self._series_card(manga_id, title, image)
                            if card:
                                _upsert(card, source_bias=120)
                    except Exception:
                        continue

                    max_direct_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
                    if ranked and max_direct_score >= 700:
                        break
                    if len(ranked) >= 6:
                        break

                pre_section_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)
                if not ranked or pre_section_score < 400:
                    try:
                        sections = self.get_home_page_sections()
                        for item in sections.get('updated', []) or []:
                            _upsert(item, source_bias=30)
                        for item in sections.get('popular', []) or []:
                            _upsert(item, source_bias=24)
                    except Exception:
                        pass
        except Exception:
            return []

        ordered = sorted(ranked.values(), key=lambda entry: entry.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:200]]

    def download_image(self, url: str):
        try:
            import base64
            import time
            from ._cf import _safe_session_get, _read_response_body_capped, is_cloudflare_block
            from ._http import is_ssrf_blocked_url, is_supported_image_payload

            if is_ssrf_blocked_url(url):
                return {"ok": False, "error": "internal or invalid host blocked"}

            sessions = []
            for s in (
                getattr(self, "_api_session", None),
                getattr(self, "cf_session", None),
                getattr(self, "session", None),
            ):
                if s is not None and s not in sessions:
                    sessions.append(s)
            if not sessions:
                return {"ok": False, "error": "no session"}

            headers = {
                "Referer": f"{self.domain}/",
                "Accept": "image/webp,image/apng,image/png,image/jpeg,image/*,*/*;q=0.8",
            }

            last_status = 0
            for attempt in range(4):
                r = None
                for sess in sessions:
                    r = _safe_session_get(
                        sess, url, timeout=8, headers=headers, max_redirects=8, stream=True
                    )
                    if r is None:
                        continue
                    last_status = int(getattr(r, "status_code", 0) or 0)
                    if last_status != 200 and is_cloudflare_block(r):
                        try:
                            r.close()
                        except Exception:
                            pass
                        return {"ok": False, "error": "Cloudflare blocked request"}
                    if last_status == 200:
                        body = _read_response_body_capped(r)
                        try:
                            content_type = (r.headers.get("Content-Type") or "").strip()
                        except Exception:
                            content_type = ""
                        try:
                            r.close()
                        except Exception:
                            pass
                        if body is None:
                            return {"ok": False, "error": "image exceeds size limit"}
                        if not is_supported_image_payload(body, content_type):
                            return {"ok": False, "error": "unsupported image payload"}
                        return {"ok": True, "data": base64.b64encode(body).decode("ascii")}
                    else:
                        try:
                            r.close()
                        except Exception:
                            pass
                    if last_status in (429, 503):
                        break

                if last_status in (429, 503) and attempt < 3:
                    retry_after = parse_retry_after_seconds(
                        r.headers if r is not None else None, default=0.0)
                    delay = max(retry_after, 0.6 * (2 ** attempt))
                    time.sleep(min(delay, 8.0))
                    continue

                if last_status != 200:
                    if r is None:
                        return {"ok": False, "error": "blocked or unreachable host"}
                    return {"ok": False, "error": f"status {last_status}"}

            return {"ok": False, "error": f"status {last_status or 'unknown'}"}
        except Exception as e:
            return {"ok": False, "error": str(e)[:100]}

    def close(self):
        seen = set()
        for s in (
            getattr(self, "_api_session", None),
            getattr(self, "_detached_session", None),
            getattr(self, "cf_session", None),
            getattr(self, "session", None),
        ):
            if s is not None and id(s) not in seen and hasattr(s, "close"):
                seen.add(id(s))
                try:
                    s.close()
                except Exception:
                    pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        slug = self._normalize_manga_id(manga_id)
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        offset = max(0, int(offset or 0))
        limit = min(30, max(1, int(limit or 30)))
        series_id = self._comment_series_id(slug)
        if not series_id:
            return {"supported": False, "comments": [], "has_more": False}

        response = self._get_api(
            f"/api/series/{series_id}/comments?limit={limit}&offset={offset}&sort=top",
            timeout=8,
        )
        problem = self._comment_response_problem(response)
        if problem == "unsupported":
            return {"supported": False, "comments": [], "has_more": False}
        try:
            payload = response.json()
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        rows = payload.get("data") if isinstance(payload, dict) else None
        if not isinstance(rows, list):
            return {"supported": False, "comments": [], "has_more": False}

        parents = [row for row in rows if isinstance(row, dict) and str(row.get("id") or "").isdigit()]
        if len(parents) > limit:
            parents = parents[:limit]
        replies = self._comment_replies(parents)
        blocks = []
        for row in parents:
            parent = self._comment_row(row, "")
            if parent is None:
                continue
            block = [parent]
            nested = replies.get(parent["key"]) or []
            ranked = sorted(
                (item for item in nested if isinstance(item, dict)),
                key=lambda item: (-self._comment_likes(item), str(item.get("id") or "")),
            )
            kept = 0
            for item in ranked:
                if str(item.get("id") or "") == parent["key"]:
                    continue
                reply = self._comment_row(item, parent["key"])
                if reply is None:
                    continue
                block.append(reply)
                kept += 1
                if kept >= 5:
                    break
            blocks.append(block)
        blocks.sort(key=lambda block: (-block[0]["likes"], block[0]["key"]))
        comments = [item for block in blocks for item in block]

        meta = payload.get("meta") if isinstance(payload, dict) else {}
        has_more = bool(meta.get("has_more")) if isinstance(meta, dict) else False
        return {"supported": True, "comments": comments, "has_more": has_more}

    def _comment_series_id(self, slug):
        safe_slug = quote_plus(slug)
        response = self._get_api(f"/api/series/{safe_slug}", timeout=5)
        problem = self._comment_response_problem(response)
        if problem == "unsupported":
            return ""
        try:
            payload = response.json()
        except CloudflareBlockedError:
            raise
        except Exception:
            return ""
        series = payload.get("series") if isinstance(payload, dict) else None
        series_id = str((series or {}).get("id") or "").strip()
        if re.fullmatch(r"[0-9]{1,20}", series_id):
            return series_id
        return ""

    def _comment_replies(self, parents):
        needed = [
            row for row in parents
            if str(row.get("id") or "").isdigit() and int(row.get("reply_count") or 0) > 0
        ]
        if not needed:
            return {}
        found = {}

        def load(row):
            comment_id = str(row.get("id"))
            response = self._get_api(f"/api/comments/{comment_id}/replies", timeout=3)
            if is_cloudflare_block(response):
                raise CloudflareBlockedError("Cloudflare blocked request")
            if int(getattr(response, "status_code", 0) or 0) != 200:
                return comment_id, []
            payload = response.json()
            if isinstance(payload, dict):
                payload = payload.get("data") or []
            return comment_id, payload if isinstance(payload, list) else []

        with ThreadPoolExecutor(max_workers=min(8, len(needed))) as pool:
            futures = [pool.submit(load, row) for row in needed]
            for future in as_completed(futures):
                try:
                    comment_id, items = future.result()
                except CloudflareBlockedError:
                    raise
                except Exception:
                    continue
                found[comment_id] = items
        return found

    @staticmethod
    def _comment_response_problem(response):
        if is_cloudflare_block(response):
            raise CloudflareBlockedError("Cloudflare blocked request")
        status = int(getattr(response, "status_code", 0) or 0)
        if status == 200:
            return ""
        if status in (400, 404):
            return "unsupported"
        raise RuntimeError(f"asura comments status {status or 'unknown'}")

    @classmethod
    def _comment_row(cls, row, parent_key):
        key = str(row.get("id") or "").strip()
        if not re.fullmatch(r"[0-9]{1,20}", key):
            return None
        text = re.sub(r"<[^>]+>", " ", html.unescape(str(row.get("content") or "")))
        text = re.sub(r"\s+", " ", text).strip()[:500]
        if not text:
            return None
        user = row.get("user") if isinstance(row.get("user"), dict) else {}
        author = re.sub(r"\s+", " ", html.unescape(str(user.get("username") or ""))).strip()[:80]
        return {
            "key": key,
            "parent_key": parent_key,
            "author": author or "Reader",
            "text": text,
            "likes": cls._comment_likes(row),
        }

    @staticmethod
    def _comment_likes(row):
        try:
            return min(1_000_000, max(0, int(row.get("upvotes") or 0)))
        except (TypeError, ValueError):
            return 0
