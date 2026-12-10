import html as html_lib
import json
import re

import requests

from .cache import cached
from ._cf import request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import optimize_session, make_soup
from ._genres import append_marker, first_nonempty, from_api_items, from_labeled_rows, from_ld_json, from_link_selectors

_SERIES_ID_RE = re.compile(r"^\d+$")
_SERIES_HREF_RE = re.compile(r"/series/([^/?#]+)", re.I)
_WS_RE = re.compile(r"\s+")
_EPISODE_IMG_RE = re.compile(
    r'<img[^>]+class="[^"]*content__img[^"]*"[^>]+(?:data-src|src)="([^"]+)"',
    re.I,
)
_TAPAS_CDN_IMG_RE = re.compile(
    r'https://us-[a-z]\.tapas\.io/[^\s"\'<>\\]+\.(?:png|jpe?g|webp)',
    re.I,
)
_TAPAS_COMMENT_KEY_RE = re.compile(r"^top-comment-(\d{1,20})$")
_LIKES_DIGITS_RE = re.compile(r"\d+")


class Tapas:

    SITE_TAG = "tapas"
    BASE_URL = "https://tapas.io"

    def __init__(self):
        self.session = requests.Session()
        optimize_session(self.session)
        self.session.headers.update({
            "User-Agent": (
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
                "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36"
            ),
            "Accept-Language": "en-US,en;q=0.9",
        })
        self.timeout = 10

    def _get_json(self, path, params=None, headers=None):
        url = path if path.startswith("http") else f"{self.BASE_URL}{path}"
        req_headers = {"Accept": "application/json"}
        if headers:
            req_headers.update(headers)
        r = request_with_fallback(
            [self.session], "GET", url,
            params=params or {},
            timeout=self.timeout,
            headers=req_headers,
            _site_hint=self.SITE_TAG,
        )
        r.raise_for_status()
        payload = r.json()
        if not isinstance(payload, dict) or payload.get("code") != 200:
            detail = str(payload)[:300]
            raise RuntimeError(f"Tapas API error for {path}: {detail}")
        return payload

    def _get_html(self, path, params=None):
        url = path if path.startswith("http") else f"{self.BASE_URL}{path}"
        r = request_with_fallback(
            [self.session], "GET", url,
            params=params or {},
            timeout=self.timeout,
            _site_hint=self.SITE_TAG,
        )
        r.raise_for_status()
        return r.text

    def _series_record(self, manga_id):
        data = self._get_json(f"/series/{manga_id}").get("data") or {}
        if not isinstance(data, dict) or not data.get("id"):
            return {}
        return data

    def _resolve_series_id(self, manga_id):
        mid = str(manga_id or "").strip().strip("/")
        if not mid:
            return ""
        if _SERIES_ID_RE.match(mid):
            return mid
        record = self._series_record(mid)
        resolved = record.get("id")
        return str(resolved).strip() if resolved else mid

    def _series_slug(self, manga_id, record=None):
        record = record or self._series_record(manga_id)
        return (record.get("url") or str(manga_id or "")).strip().strip("/")

    def _card_from_series_item(self, item):
        if not isinstance(item, dict):
            return None
        if "seriesId" not in item:
            return None
        sid = item.get("seriesId")
        title = (item.get("title") or "").strip()
        if not sid or not title:
            return None

        image = ""
        asset = item.get("assetProperty") or {}
        for key in ("thumbnailImage", "bookCoverImage", "characterImage"):
            path = ((asset.get(key) or {}).get("path") or "").strip()
            if path:
                image = path
                break
        if not image:
            image = (item.get("thumb_url") or item.get("thumbUrl") or "").strip()

        sid_str = str(sid).strip()
        return {
            "id": sid_str,
            "mangaId": sid_str,
            "title": title,
            "image": image,
        }

    def _walk_series_items(self, obj, cards, seen, limit):
        if len(cards) >= limit:
            return True
        if isinstance(obj, dict):
            card = self._card_from_series_item(obj)
            if card and card["id"] not in seen:
                seen.add(card["id"])
                cards.append(card)
                if len(cards) >= limit:
                    return True
            for value in obj.values():
                if self._walk_series_items(value, cards, seen, limit):
                    return True
        elif isinstance(obj, list):
            for value in obj:
                if self._walk_series_items(value, cards, seen, limit):
                    return True
        return False

    def _cards_from_dehydrated_state(self, page_html, limit=30):
        soup = make_soup(page_html)
        script = soup.find("script", id="__NEXT_DATA__")
        if not script or not script.string:
            return []

        try:
            props = json.loads(script.string).get("props", {}).get("pageProps", {})
            state = props.get("dehydratedState") or {}
        except Exception:
            return []

        cards = []
        seen = set()
        self._walk_series_items(state, cards, seen, limit)
        return cards

    def _cards_from_search_html(self, query, limit=20):
        page = self._get_html("/search", params={"q": query.strip()})
        soup = make_soup(page)
        cards = []
        seen = set()

        for anchor in soup.select("a[href*='/series/']"):
            href = (anchor.get("href") or "").strip()
            match = _SERIES_HREF_RE.search(href)
            if not match:
                continue
            sid = match.group(1).strip()
            if not sid or sid.lower() in {"info", "search"} or sid in seen:
                continue
            seen.add(sid)

            title = (
                (anchor.get("title") or "").strip()
                or (anchor.get("aria-label") or "").strip()
                or anchor.get_text(" ", strip=True)
                or sid
            )
            title = _WS_RE.sub(" ", title).strip()
            if not title or len(title) > 160:
                continue

            image = ""
            img = anchor.select_one("img")
            if img is not None:
                image = (img.get("src") or img.get("data-src") or "").strip()

            cards.append({
                "id": sid,
                "mangaId": sid,
                "title": title,
                "image": image,
            })
            if len(cards) >= limit:
                break

        return cards

    def _info_description_and_genres(self, series_ref):
        ref = str(series_ref or "").strip().strip("/")
        if not ref:
            return "", []
        try:
            soup = make_soup(self._get_html(f"/series/{ref}/info"))
        except Exception:
            return "", []
        description = ""
        node = soup.select_one(".description__body")
        if node is not None:
            description = _WS_RE.sub(" ", node.get_text(" ", strip=True)).strip()
        if not description:
            meta = soup.find("meta", attrs={"property": "og:description"})
            if meta and meta.get("content"):
                description = meta["content"].strip()
        genres = first_nonempty(
            from_labeled_rows(soup),
            from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
            from_ld_json(soup),
        )
        return description, genres

    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            return self._cards_from_search_html(query.strip(), limit=20)
        except Exception:
            return []

    @cached("tapas_home_v2", ttl_seconds=10800)
    def get_home_page_sections(self):
        try:
            updated = self._cards_from_dehydrated_state(
                self._get_html("/landing-list/1"),
                limit=12,
            )
            popular = self._cards_from_dehydrated_state(
                self._get_html("/landing-list/592"),
                limit=12,
            )
            if not updated:
                updated = self._cards_from_dehydrated_state(self._get_html("/"), limit=12)
            return {"updated": updated[:12], "popular": popular[:12]}
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"updated": [], "popular": []}

    def get_manga_details(self, manga_id):
        try:
            record = self._series_record(manga_id)
            if not record:
                return {"id": manga_id, "title": manga_id, "description": "", "image": ""}

            sid = str(record.get("id") or manga_id).strip()
            title = (record.get("title") or record.get("escape_title") or sid).strip()
            image = (record.get("thumb_url") or "").strip()
            slug = self._series_slug(manga_id, record)
            description, info_tags = self._info_description_and_genres(slug or sid)
            tags: list = []
            for key in ("genres", "genre", "tags", "categories"):
                found = from_api_items(record.get(key))
                if found:
                    tags = found
                    break
            if not tags:
                tags = info_tags
            description = append_marker(description, tags, max_chars=600)

            return {
                "id": sid,
                "title": title,
                "description": description[:600],
                "image": image,
            }
        except Exception:
            return {"id": manga_id, "title": manga_id, "description": "", "image": ""}

    def get_chapters(self, manga_id):
        try:
            series_id = self._resolve_series_id(manga_id)
            if not series_id or not _SERIES_ID_RE.match(series_id):
                return []

            episodes = []
            page = 1
            while page <= 4:
                payload = self._get_json(
                    f"/series/{series_id}/episodes",
                    {
                        "page": page,
                        "sort": "NEWEST",
                        "limit": 100,
                    },
                )
                data = payload.get("data") or {}
                batch = data.get("episodes") or []
                if not isinstance(batch, list) or not batch:
                    break

                for ep in batch:
                    if not isinstance(ep, dict):
                        continue
                    eid = ep.get("id")
                    if not eid:
                        continue
                    title = (ep.get("title") or ep.get("escape_title") or f"Episode {eid}").strip()
                    name = title
                    if ep.get("free") is False:
                        name = f"{title} [Locked]"
                    episodes.append({"id": str(eid), "name": name})

                pagination = data.get("pagination") or {}
                if not pagination.get("has_next"):
                    break
                page += 1

            def _episode_key(item):
                try:
                    number = int(str(item.get("id") or ""))
                except (TypeError, ValueError):
                    number = 0
                locked = 1 if "[Locked]" in str(item.get("name") or "") else 0
                return (locked, number)

            episodes.sort(key=_episode_key)
            return episodes[:400]
        except Exception:
            return []

    @staticmethod
    def _collect_page_url(item, pages):
        if isinstance(item, dict):
            src = (item.get("url") or item.get("image") or "").strip()
        else:
            src = str(item or "").strip()
        if src and src not in pages:
            pages.append(src)

    def _episode_pages_from_api(self, chapter_id):
        pages = []
        try:
            resp = request_with_fallback(
                [self.session],
                "GET",
                f"{self.BASE_URL}/api/episode/images",
                params={"episode_id": chapter_id},
                timeout=self.timeout,
                headers={
                    "Accept": "application/json",
                    "Referer": f"{self.BASE_URL}/",
                },
                _site_hint=self.SITE_TAG,
            )
            if resp.status_code != 200:
                return pages
            payload = resp.json()
            data = payload.get("data") if isinstance(payload, dict) else None
            if isinstance(data, list):
                for item in data:
                    self._collect_page_url(item, pages)
            elif isinstance(data, dict):
                for key in ("images", "urls", "items"):
                    batch = data.get(key)
                    if not isinstance(batch, list):
                        continue
                    for item in batch:
                        self._collect_page_url(item, pages)
        except Exception:
            pass
        return pages

    def _episode_pages_from_html(self, episode_html):
        pages = []
        if not episode_html:
            return pages

        for match in _EPISODE_IMG_RE.finditer(episode_html):
            src = html_lib.unescape((match.group(1) or "").strip())
            if src and not src.startswith("data:image") and src not in pages:
                pages.append(src)

        for match in _TAPAS_CDN_IMG_RE.finditer(episode_html):
            src = html_lib.unescape(match.group(0).strip())
            if src and src not in pages:
                pages.append(src)

        if pages:
            return pages

        soup = make_soup(episode_html)
        for img in soup.select("img.content__img, img.js-lazy, img[data-src]"):
            src = html_lib.unescape((img.get("data-src") or img.get("src") or "").strip())
            if not src or src.startswith("data:image"):
                continue
            if src not in pages:
                pages.append(src)
        return pages

    @staticmethod
    def _pages_from_data_keys(data):
        pages = []
        for key in ("images", "imageList", "pages"):
            rows = data.get(key)
            if not isinstance(rows, list):
                continue
            for row in rows:
                if isinstance(row, dict):
                    src = (row.get("url") or row.get("image_url") or row.get("image") or "").strip()
                else:
                    src = str(row or "").strip()
                if src and src not in pages:
                    pages.append(src)
        return pages

    def get_chapter_details(self, manga_id, chapter_id):
        series_id = self._resolve_series_id(manga_id)
        chapter_id = str(chapter_id or "").strip()
        empty = {
            "mangaId": series_id or manga_id,
            "chapterId": chapter_id,
            "pages": [],
        }
        if not chapter_id:
            return empty

        try:
            payload = self._get_json(
                f"/episode/{chapter_id}",
                {"type": "scroll"},
                headers={"Referer": f"{self.BASE_URL}/"},
            )
            data = payload.get("data") or {}
            pages = self._episode_pages_from_html(data.get("html") or "")
            if not pages:
                pages = self._pages_from_data_keys(data)
            if not pages:
                pages = self._episode_pages_from_api(chapter_id)
            if not pages:
                html = self._get_html(f"/episode/{chapter_id}", {"type": "scroll"})
                pages = self._episode_pages_from_html(html)
            return {
                "mangaId": series_id or manga_id,
                "chapterId": chapter_id,
                "pages": pages[:120],
            }
        except Exception:
            pages = self._episode_pages_from_api(chapter_id)
            if not pages:
                try:
                    html = self._get_html(f"/episode/{chapter_id}", {"type": "scroll"})
                    pages = self._episode_pages_from_html(html)
                except Exception:
                    pages = []
            if pages:
                return {
                    "mangaId": series_id or manga_id,
                    "chapterId": chapter_id,
                    "pages": pages[:120],
                }
            return empty

    def download_image(self, url):
        from ._cf import download_image_with_sessions

        return download_image_with_sessions(
            [self.session],
            (url or "").split("#", 1)[0],
            referer=f"{self.BASE_URL}/",
            origin=self.BASE_URL,
            timeout=self.timeout,
            site_hint=self.SITE_TAG,
        )

    def close(self):
        try:
            self.session.close()
        except Exception:
            pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import _raise_if_cloudflare

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            html = self._get_html(f"/series/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        _raise_if_cloudflare(html)
        return parse_tapas_comments(html, offset=offset, limit=limit)


def parse_tapas_comments(html, offset=0, limit=30):
    """Map the top comment the series page already renders. Ignore comment templates."""
    from ._comments import _plain, pack_comment_threads
    from ._http import make_soup

    if not isinstance(html, str) or not html.strip():
        return {"supported": False, "comments": [], "has_more": False}
    soup = make_soup(html)
    section = soup.select_one(".viewer-section--comment")
    if section is None:
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    for node in section.select("[id^=top-comment-]"):
        match = _TAPAS_COMMENT_KEY_RE.fullmatch(str(node.get("id") or ""))
        if not match:
            continue
        body = node.select_one("p.text")
        text = _plain(body.get_text(" ", strip=True) if body is not None else "")
        if not text:
            continue
        author_node = node.select_one(".name")
        author = _plain(author_node.get_text(" ", strip=True) if author_node is not None else "")
        like_node = node.select_one(".js-like-cnt")
        parents.append({
            "key": match.group(1),
            "author": (author or "Reader")[:80],
            "text": text,
            "likes": _tapas_likes(like_node.get_text(" ", strip=True) if like_node is not None else ""),
            "replies": [],
        })
    return pack_comment_threads(parents, offset=offset, limit=limit, supported=True)


def _tapas_likes(value) -> int:
    raw = str(value or "").strip()
    if raw.startswith("-"):
        return 0
    match = _LIKES_DIGITS_RE.search(raw)
    if not match:
        return 0
    return min(1_000_000, int(match.group(0)))


SCRAPER_CLASS = Tapas
