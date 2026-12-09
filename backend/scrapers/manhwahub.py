import re
from urllib.parse import urlparse

from .cache import cached
from ._cf import build_sessions, download_image_with_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import NON_CONTENT_IMAGE_SKIP, make_soup, response_text
from ._time_utils import append_release_label

_NORM_RE = re.compile(r"[^a-z0-9]+")
_CHAPTER_NUM_RE = re.compile(r"chapter-([0-9]+(?:\.[0-9]+)?)", re.IGNORECASE)
_CHAPTER_TAIL_RE = re.compile(r"/(chapter-[0-9]+(?:\.[0-9]+)?)/?$", re.IGNORECASE)
_PLACEHOLDER_TOKENS = ("data:image/", "blank.gif", "spacer.gif", "placeholder", "loading")
_CARD_CONTAINER_PARTS = ("item", "post", "entry", "page-item-detail", "manga", "card")


def _is_placeholder_url(url):
    low = (url or "").lower()
    if low.startswith("data:image/"):
        return True
    return any(token in low for token in _PLACEHOLDER_TOKENS[1:])


def _is_card_container(tag):
    if tag.name not in {"div", "article", "li"}:
        return False
    classes = " ".join(tag.get("class") or []).lower()
    return any(part in classes for part in _CARD_CONTAINER_PARTS)


class ManhwaHub:
    SITE_TAG = "manhwahub"
    BASE_URL = "https://manhwahub.to"
    SERIES_PREFIX = "manhwa"
    TIMEOUT = 8

    def __init__(self):
        self.domain = self.BASE_URL
        self.search_timeout = 5
        self.timeout = self.TIMEOUT
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            extra_cookie_names=("cf_cookies_manhwahub.to.json",),
            use_cloudscraper=True,
        )
        self._sessions = [s for s in (self.cf_session, self.session) if s is not None]
        for sess in self._sessions:
            if sess is not None:
                sess.headers.setdefault("Referer", f"{self.domain}/")

    def _full_url(self, path):
        value = (path or "").strip()
        if value.startswith("http://"):
            return "https://" + value[7:]
        if value.startswith("https://"):
            return value
        if value.startswith("//"):
            return f"https:{value}"
        if value.startswith("/"):
            return f"{self.domain}{value}"
        return f"{self.domain}/{value}"

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _normalize_series_id(self, manga_id):
        value = (manga_id or "").strip().strip("/")
        if not value:
            return ""
        if value.startswith("http://") or value.startswith("https://"):
            value = self._slug_from_url(value) or value
        prefix = f"{self.SERIES_PREFIX}/"
        if value.startswith(prefix):
            value = value.split(prefix, 1)[-1]
        return value.split("/", 1)[0].strip().lower()

    def _normalize_chapter_id(self, chapter_id):
        value = (chapter_id or "").strip().strip("/")
        if not value:
            return ""
        if value.startswith("http://") or value.startswith("https://"):
            parsed = self._chapter_id_from_url(value)
            if parsed:
                return parsed
        if value.lower().startswith("chapter-"):
            return value.lower()
        return f"chapter-{value}".lower()

    def _slug_from_url(self, href):
        try:
            path = (urlparse(href).path or "").strip("/")
        except Exception:
            path = str(href).strip().strip("/")
        parts = [p for p in path.split("/") if p]
        if not parts:
            return ""
        if self.SERIES_PREFIX in parts:
            idx = parts.index(self.SERIES_PREFIX)
            if idx + 1 < len(parts):
                return parts[idx + 1].strip().lower()
            return ""
        if parts[0] == self.SERIES_PREFIX and len(parts) > 1:
            return parts[1].strip().lower()
        return ""

    def _chapter_id_from_url(self, href):
        try:
            path = (urlparse(href).path or "").strip("/")
        except Exception:
            path = str(href).strip().strip("/")

        match = _CHAPTER_TAIL_RE.search(f"/{path}")
        if match:
            return match.group(1).lower()

        parts = [p for p in path.split("/") if p]
        if parts:
            last = parts[-1].lower()
            if last.startswith("chapter-"):
                return last
        return ""

    def _best_image_url(self, img):
        if img is None:
            return ""

        candidates = [
            img.get("data-src"),
            img.get("data-lazy-src"),
            img.get("data-original"),
            img.get("src"),
        ]

        srcset = img.get("srcset") or img.get("data-srcset")
        if srcset:
            for token in str(srcset).split(","):
                part = token.strip().split(" ")[0].strip()
                if part:
                    candidates.append(part)

        for candidate in candidates:
            value = str(candidate or "").strip()
            if not value or _is_placeholder_url(value):
                continue
            return self._full_url(value)
        return ""

    def _clean_title(self, title, manga_id):
        value = str(title or "").strip()
        if value.lower().startswith("chapter ") or value.lower() in {"read first", "read last"}:
            value = ""
        if not value:
            value = str(manga_id or "").replace("-", " ").replace("_", " ").strip().title()
        return value or str(manga_id)

    def _extract_title_from_container(self, container, fallback_id):
        if container is None:
            return self._clean_title("", fallback_id)

        selectors = [
            ".info-item .line-2 a",
            ".info-item .line-2",
            ".post-title a",
            ".post-title",
            "h1",
            "h2",
            "h3",
            "h4",
            "a[title]",
        ]

        for selector in selectors:
            node = container.select_one(selector)
            if not node:
                continue
            text = node.get_text(" ", strip=True)
            clean = self._clean_title(text, fallback_id)
            if clean and clean.lower() != fallback_id.lower():
                return clean

        return self._clean_title("", fallback_id)

    def _extract_cards(self, soup):
        cards_by_id = {}
        order = []

        for anchor in soup.select(f'a[href*="/{self.SERIES_PREFIX}/"]'):
            href = self._full_url(anchor.get("href") or "")
            if "/chapter-" in href.lower():
                continue

            manga_id = self._slug_from_url(href)
            if not manga_id:
                continue

            container = anchor.find_parent(_is_card_container)

            image_node = anchor.select_one("img")
            if image_node is None and container is not None:
                image_node = container.select_one("img")

            title = ""
            anchor_title = anchor.get("title")
            if anchor_title:
                title = self._clean_title(anchor_title, manga_id)

            if not title:
                text = anchor.get_text(" ", strip=True)
                title = self._clean_title(text, manga_id)

            if (not title or title.lower() == manga_id.lower()) and image_node is not None:
                title = self._clean_title(image_node.get("alt"), manga_id)

            if (not title or title.lower() == manga_id.lower()) and container is not None:
                title = self._extract_title_from_container(container, manga_id)

            image = self._best_image_url(image_node)

            candidate = {
                "id": manga_id,
                "mangaId": manga_id,
                "title": self._clean_title(title, manga_id),
                "image": image,
            }

            existing = cards_by_id.get(manga_id)
            if existing is None:
                cards_by_id[manga_id] = candidate
                order.append(manga_id)
                continue

            if not existing.get("image") and candidate.get("image"):
                existing["image"] = candidate["image"]

            if len(candidate.get("title", "")) > len(existing.get("title", "")):
                existing["title"] = candidate["title"]

        return [cards_by_id[manga_id] for manga_id in order]

    def _heading_matches_section(self, text, heading_keywords, exclude_keywords=()):
        if not text:
            return False
        lowered = text.lower()
        if exclude_keywords and any(token in lowered for token in exclude_keywords):
            return False
        return any(keyword in lowered for keyword in heading_keywords)

    def _extract_section_by_heading(self, soup, heading_keywords, exclude_keywords=()):
        keywords = [k.lower() for k in heading_keywords]
        excludes = tuple(k.lower() for k in exclude_keywords)

        headings = list(soup.select("h1, h2"))
        headings.extend(
            h for h in soup.select("h3, h4")
            if len(h.get_text(" ", strip=True)) <= 48
        )

        for heading in headings:
            text = heading.get_text(" ", strip=True)
            if not self._heading_matches_section(text, keywords, excludes):
                continue

            node = heading
            for _ in range(5):
                node = node.parent
                if node is None:
                    break
                cards = self._extract_cards(node)
                if len(cards) >= 4:
                    return cards
        return []

    def _chapter_sort_value(self, chapter_id):
        match = _CHAPTER_NUM_RE.search(str(chapter_id or ""))
        if match:
            try:
                return float(match.group(1))
            except Exception:
                return -1.0
        return -1.0

    @cached("manhwahub_get_home_page_sections_v5", ttl_seconds=14400)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}
        seen_updated = set()
        seen_popular = set()

        def _append(target, seen, rows, limit=60):
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                target.append(row)
                if len(target) >= limit:
                    break

        try:
            response = self._request("GET", f"{self.domain}/")
            soup = make_soup(response_text(response))
            all_cards = self._extract_cards(soup)
            _append(sections["updated"], seen_updated, all_cards, limit=60)

            updated = self._extract_section_by_heading(
                soup,
                ["latest", "new", "update"],
                exclude_keywords=("popular", "trending", "hot"),
            )
            popular = self._extract_section_by_heading(
                soup,
                ["popular", "trending", "hot"],
                exclude_keywords=("latest",),
            )
            if updated:
                _append(sections["updated"], seen_updated, updated, limit=60)
            if popular:
                _append(sections["popular"], seen_popular, popular, limit=24)

            if len(sections["popular"]) < 12 and all_cards:
                popular_fallback = [c for c in all_cards if c.get("id") not in seen_popular]
                _append(sections["popular"], seen_popular, popular_fallback, limit=24)

            if not sections["popular"] and sections["updated"]:
                sections["popular"] = sections["updated"][:12]

            sections["featured"] = (
                sections["popular"][:8]
                if sections["popular"]
                else sections["updated"][:8]
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return sections

    @cached("manhwahub_latest_pool_v1", ttl_seconds=900)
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
                for path in (f"/?page={page}", f"/completed?page={page}"):
                    try:
                        response = self._request("GET", self._full_url(path))
                        soup = make_soup(response_text(response))
                        _add(self._extract_cards(soup))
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

    @cached("manhwahub_get_series_catalog_v1", ttl_seconds=43200)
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

            stale_pages = 0
            for page in range(2, 6):
                before = len(catalog)
                candidates = [
                    f"/?page={page}",
                    f"/completed?page={page}",
                ]
                for path in candidates:
                    try:
                        response = self._request("GET", self._full_url(path))
                        soup = make_soup(response_text(response))
                        _add(self._extract_cards(soup))
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue

                if len(catalog) == before:
                    stale_pages += 1
                    if stale_pages >= 1:
                        break
                else:
                    stale_pages = 0
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return catalog

    @cached("manhwahub_get_manga_details_v2", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        slug = self._normalize_series_id(manga_id)
        details = {"id": slug or manga_id, "title": slug or manga_id, "image": "", "description": ""}
        if not slug:
            return details

        try:
            response = self._request("GET", f"{self.domain}/{self.SERIES_PREFIX}/{slug}")
            soup = make_soup(response_text(response))

            title_node = soup.select_one("h1.post-title, h1.entry-title, h1")
            if title_node:
                details["title"] = title_node.get_text(" ", strip=True)

            image_node = soup.select_one(".summary_image img, .summary__image img, .thumb img, img.wp-post-image")
            if image_node:
                details["image"] = self._best_image_url(image_node)

            if not details["image"]:
                og_image = soup.select_one('meta[property="og:image"]')
                if og_image is not None:
                    details["image"] = self._full_url((og_image.get("content") or "").strip())

            desc_node = soup.select_one(".summary__content, .description, .entry-content, .post-content")
            desc = ""
            if desc_node:
                desc = desc_node.get_text(" ", strip=True)
            if not desc:
                meta_desc = soup.select_one('meta[name="description"]')
                if meta_desc is not None:
                    desc = (meta_desc.get("content") or "").strip()

            genre_nodes = soup.select(
                ".genres-content a, .manga-genres a, .genres-content .post-content_item a, "
                "a[href*='/genre/'], a[href*='/genres/'], a[href*='/manga-genre/']"
            )
            tags = []
            for a in genre_nodes:
                t = a.get_text(strip=True)
                if t and t.lower() not in {"all", "manga", "manhua", "manhwa"} and t not in tags:
                    tags.append(t)
            if tags:
                tag_text = ", ".join(tags)
                if desc:
                    desc = f"{desc}\n\nGenres: {tag_text}"
                else:
                    desc = f"Genres: {tag_text}"

            details["description"] = desc[:600]
        except Exception:
            pass

        return details

    @cached("manhwahub_get_chapters_v3", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = self._normalize_series_id(manga_id)
        if not slug:
            return []

        chapters_by_id = {}
        order = []

        try:
            response = self._request("GET", f"{self.domain}/{self.SERIES_PREFIX}/{slug}")
            soup = make_soup(response_text(response))

            for anchor in soup.select(f'a[href*="/{self.SERIES_PREFIX}/{slug}/chapter-"]'):
                href = self._full_url(anchor.get("href") or "")
                chapter_id = self._chapter_id_from_url(href)
                if not chapter_id:
                    continue

                text = anchor.get_text(" ", strip=True)
                if text and text.lower() not in {"read first", "read last"}:
                    name = text
                else:
                    name = chapter_id.replace("-", " ").title()
                parent = anchor.find_parent(["li", "tr", "article", "div"])
                row_text = " ".join(parent.stripped_strings) if parent else text
                name = append_release_label(name, row_text)

                if chapter_id not in chapters_by_id:
                    chapters_by_id[chapter_id] = {"id": chapter_id, "name": name}
                    order.append(chapter_id)
                else:
                    old_name = chapters_by_id[chapter_id].get("name", "")
                    if old_name.lower().startswith("chapter") and len(name) > len(old_name):
                        chapters_by_id[chapter_id]["name"] = name

            if not chapters_by_id:
                for href in re.findall(
                    rf"https?://[^\"'<>\s]+/{re.escape(self.SERIES_PREFIX)}/{re.escape(slug)}/chapter-[0-9]+(?:\.[0-9]+)?",
                    response.text,
                    flags=re.IGNORECASE,
                ):
                    chapter_id = self._chapter_id_from_url(href)
                    if not chapter_id or chapter_id in chapters_by_id:
                        continue
                    chapters_by_id[chapter_id] = {"id": chapter_id, "name": chapter_id.replace("-", " ").title()}
                    order.append(chapter_id)
        except Exception:
            pass

        chapters = [chapters_by_id[ch_id] for ch_id in order]
        chapters.sort(key=lambda item: self._chapter_sort_value(item.get("id")), reverse=True)
        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        slug = self._normalize_series_id(manga_id)
        chapter = self._normalize_chapter_id(chapter_id)
        pages = []

        if not slug or not chapter:
            return {"id": chapter_id, "mangaId": manga_id, "pages": []}

        try:
            response = self._request("GET", f"{self.domain}/{self.SERIES_PREFIX}/{slug}/{chapter}")
            soup = make_soup(response_text(response))

            selectors = [
                ".reading-content img",
                ".entry-content img",
                ".chapter-content img",
                ".post-content img",
                "#readerarea img",
            ]

            seen = set()
            for selector in selectors:
                for img in soup.select(selector):
                    url = self._best_image_url(img)
                    if not url:
                        continue
                    low = url.lower()
                    if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                        continue
                    if url in seen:
                        continue
                    seen.add(url)
                    pages.append(url)

            if not pages:
                found = re.findall(
                    r'https://[^"\'<>\s]+\.(?:jpg|jpeg|png|webp)',
                    response.text,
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

        return {"id": chapter, "mangaId": slug, "pages": pages}

    def download_image(self, url):
        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{self.domain}/",
            origin=self.domain,
            timeout=self.timeout,
            site_hint=self.SITE_TAG,
        )

    @cached("manhwahub_search_manga_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = (query or "").strip()
        if not q_raw:
            return []

        def _norm(value):
            return _NORM_RE.sub(" ", (value or "").lower()).strip()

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

            title = str(row.get("title", "") or "").strip() or manga_id.replace("-", " ").title()
            image = str(row.get("image", "") or "").strip()
            score = _score(title, manga_id)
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
            if len(title) > len(existing["row"].get("title", "")):
                existing["row"]["title"] = title

        try:
            search_attempts = [
                (f"{self.domain}/", {"s": q_raw, "post_type": "wp-manga"}, self.timeout),
                (f"{self.domain}/search", {"q": q_raw}, self.search_timeout),
            ]
            for url, params, timeout in search_attempts:
                try:
                    response = self._request("GET", url, params=params, timeout=timeout)
                    if response.status_code >= 500:
                        continue
                    soup = make_soup(response_text(response))
                    for row in self._extract_cards(soup):
                        _upsert(row, source_bias=120)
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
                    _upsert(row, source_bias=40)
                for row in sections.get("popular", []):
                    _upsert(row, source_bias=34)

            max_score = max((entry.get("score", 0) for entry in ranked.values()), default=0)

            good_results = sum(1 for entry in ranked.values() if entry.get("score", 0) > 900)
            needs_scan = (len(ranked) < 4 or max_score < 700) and good_results < 10

            if needs_scan:
                paths = ["/", "/?page=2", "/completed", "/completed?page=2"]
                for path in paths[:4]:
                    try:
                        response = self._request("GET", self._full_url(path))
                        soup = make_soup(response_text(response))
                        for row in self._extract_cards(soup):
                            _upsert(row, source_bias=18)
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue

            if not ranked:
                for row in self.get_series_catalog()[:120]:
                    _upsert(row, source_bias=8)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

        ordered = sorted(ranked.values(), key=lambda entry: entry.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:200]]


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare, guarded_page_comments

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            response = self._request("GET", f"{self.domain}/{self.SERIES_PREFIX}/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(response)
        html = response_text(response)
        numeric, chapter_id = discussion_target(html)
        if not numeric:
            return guarded_page_comments(
                lambda: response,
                offset=offset,
                limit=limit,
                request=self._request,
            )
        return fetch_manhwahub_comments(
            self._request,
            self.domain,
            numeric,
            chapter_id,
            offset=offset,
            limit=limit,
        )


def discussion_target(html: str) -> tuple[str, str]:
    """Read the discussion widget id. Chapter-readmore uses the same attribute for paging."""
    if not isinstance(html, str) or "mc-discussion-wrapper" not in html:
        return "", "0"
    node = make_soup(html).select_one("#mc-discussion-wrapper[data-manga-id]")
    if node is None:
        return "", "0"
    numeric = str(node.get("data-manga-id") or "").strip()
    chapter_id = str(node.get("data-chapter-id") or "0").strip() or "0"
    if not re.fullmatch(r"\d{1,12}", numeric):
        return "", "0"
    if not re.fullmatch(r"\d{1,12}", chapter_id):
        chapter_id = "0"
    return numeric, chapter_id


def parse_manhwahub_comments(payload, offset: int = 0, limit: int = 30) -> dict:
    """Map one ``/wp-json/mc/v1/comments`` JSON body, including an empty thread."""
    from ._comments import pack_comment_threads

    if not isinstance(payload, dict) or not isinstance(payload.get("comments"), list):
        return {"supported": False, "comments": [], "has_more": False}
    result = pack_comment_threads(
        _manhwahub_threads(payload["comments"]),
        offset=offset,
        limit=limit,
        supported=True,
    )
    if _manhwahub_has_more(payload):
        result["has_more"] = True
    return result


def fetch_manhwahub_comments(request, domain, numeric, chapter_id, offset: int = 0, limit: int = 30) -> dict:
    """GET the comment list the series discussion widget already requests."""
    from ._comments import _raise_if_cloudflare
    from ._errors import CloudflareBlockedError

    offset = max(0, int(offset or 0))
    limit = min(30, max(1, int(limit or 30)))
    wanted = offset + limit
    combined = []
    seen = set()
    saw_feed = False
    api_more = False
    for page_no in range(1, 5):
        try:
            response = request(
                "GET",
                f"{str(domain).rstrip('/')}/wp-json/mc/v1/comments",
                params={
                    "manga_id": numeric,
                    "chapter_id": chapter_id or "0",
                    "sort": "top",
                    "page": str(page_no),
                    "per_page": "20",
                },
                headers={"Accept": "application/json"},
                timeout=8,
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            if not saw_feed:
                return {"supported": False, "comments": [], "has_more": False}
            break
        _raise_if_cloudflare(response)
        try:
            payload = response.json()
        except Exception:
            if not saw_feed:
                return {"supported": False, "comments": [], "has_more": False}
            break
        if not isinstance(payload, dict) or not isinstance(payload.get("comments"), list):
            if not saw_feed:
                return {"supported": False, "comments": [], "has_more": False}
            break
        saw_feed = True
        fresh = []
        for row in payload["comments"]:
            if not isinstance(row, dict):
                continue
            key = str(row.get("id") or "")
            if not key or key in seen:
                continue
            seen.add(key)
            fresh.append(row)
        api_more = _manhwahub_has_more(payload)
        combined.extend(fresh)
        if not fresh or not api_more or len(combined) >= wanted:
            break
    _attach_missing_replies(request, domain, combined, offset, limit)
    parsed = parse_manhwahub_comments(
        {"comments": combined, "page": 1, "total_pages": 1},
        offset=offset,
        limit=limit,
    )
    if api_more:
        parsed["has_more"] = True
    return parsed


def _attach_missing_replies(request, domain, rows, offset: int, limit: int) -> None:
    """The widget GETs ``comments/{id}/replies`` only after the list leaves them empty."""
    from ._comments import _raise_if_cloudflare
    from ._errors import CloudflareBlockedError

    ranked = sorted(
        [row for row in rows if isinstance(row, dict)],
        key=lambda row: (-_like_value(row.get("likes")), str(row.get("id") or "")),
    )
    for row in ranked[offset:offset + limit]:
        try:
            reply_count = int(row.get("reply_count") or 0)
        except (TypeError, ValueError):
            reply_count = 0
        existing = row.get("replies") if isinstance(row.get("replies"), list) else []
        if reply_count <= len(existing):
            continue
        comment_id = str(row.get("id") or "").strip()
        if not re.fullmatch(r"\d{1,12}", comment_id):
            continue
        try:
            response = request(
                "GET",
                f"{str(domain).rstrip('/')}/wp-json/mc/v1/comments/{comment_id}/replies",
                headers={"Accept": "application/json"},
                timeout=8,
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            continue
        _raise_if_cloudflare(response)
        try:
            payload = response.json()
        except Exception:
            continue
        replies = payload.get("replies") if isinstance(payload, dict) else None
        if isinstance(replies, list):
            row["replies"] = replies


def _manhwahub_threads(rows) -> list:
    parents = []
    by_key = {}
    ordered = []
    for row in rows or []:
        item = _manhwahub_row(row)
        if item is None:
            continue
        parent_key = item.pop("parent_key")
        item["replies"] = _manhwahub_reply_rows(row)
        ordered.append((parent_key, item))
        by_key[item["key"]] = item
    for parent_key, item in ordered:
        parent = by_key.get(parent_key) if parent_key and parent_key != item["key"] else None
        if parent is None:
            parents.append(item)
            continue
        extra = item.pop("replies", [])
        parent["replies"].append(item)
        parent["replies"].extend(extra)
    for parent in parents:
        seen = {parent["key"]}
        unique = []
        for reply in parent["replies"]:
            if not reply or reply.get("key") in seen:
                continue
            seen.add(reply["key"])
            unique.append(reply)
        parent["replies"] = unique
    return parents


def _manhwahub_reply_rows(row) -> list:
    replies = []
    seen = set()
    pending = list(row.get("replies") or []) if isinstance(row, dict) else []
    cursor = 0
    while cursor < len(pending) and len(replies) < 40:
        child = pending[cursor]
        cursor += 1
        if not isinstance(child, dict):
            continue
        child_id = str(child.get("id") or "")
        if child_id and child_id in seen:
            continue
        if child_id:
            seen.add(child_id)
        item = _manhwahub_row(child)
        if item is not None:
            item.pop("parent_key", None)
            replies.append(item)
        nested = child.get("replies") if isinstance(child.get("replies"), list) else []
        pending.extend(nested)
    return replies


def _manhwahub_row(row) -> dict | None:
    from ._comments import _KEY_OK_RE, _clamp_likes, _clean, _plain

    if not isinstance(row, dict):
        return None
    status = str(row.get("status") or "approved").strip().lower()
    if status not in {"", "approved", "publish"}:
        return None
    key = re.sub(r"[^A-Za-z0-9_-]", "", str(row.get("id") or ""))[:80]
    if not key or not _KEY_OK_RE.fullmatch(key):
        return None
    text = _plain(str(row.get("content") or ""))
    if not text:
        return None
    parent_raw = str(row.get("parent_id") or "").strip()
    parent_key = ""
    if parent_raw and parent_raw not in {"0", "None"}:
        parent_key = re.sub(r"[^A-Za-z0-9_-]", "", parent_raw)[:80]
        if parent_key == key:
            parent_key = ""
    author = _clean(str(row.get("author_name") or "")) or "Reader"
    return {
        "key": key,
        "parent_key": parent_key,
        "author": author[:80],
        "text": text,
        "likes": _clamp_likes(row.get("likes")),
    }


def _manhwahub_has_more(payload) -> bool:
    if not isinstance(payload, dict):
        return False
    try:
        page_no = int(payload.get("page") or 1)
        total_pages = int(payload.get("total_pages") or 0)
    except (TypeError, ValueError):
        return False
    return total_pages > page_no


def _like_value(value) -> int:
    from ._comments import _clamp_likes

    return _clamp_likes(value)


SCRAPER_CLASS = ManhwaHub
