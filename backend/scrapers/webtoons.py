import re
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
from urllib.parse import parse_qs, urlparse

import requests
from bs4 import BeautifulSoup

from .cache import cached
from ._cf import request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import normalize_asset_url
from ._base import BaseHttpScraper

_TITLE_NO_RE = re.compile(r"(?:^|/)title[_-]?no=(\d+)", re.I)
_EPISODE_NO_RE = re.compile(r"(?:^|/)episode[_-]?no=(\d+)", re.I)
_VIEWER_PATH_RE = re.compile(r"/ep(?:isode)?-[^/]+/viewer$", re.I)
_MOTION_DOC_URL_RE = re.compile(r"documentURL:\s*'([^']+)'")
_MOTION_JPG_PATH_RE = re.compile(r"jpg:\s*'([^']+)\{")


class Webtoons(BaseHttpScraper):

    SITE_TAG = "webtoons"
    BASE_URL = "https://www.webtoons.com"
    MOBILE_URL = "https://m.webtoons.com"
    LANG = "en"
    TIMEOUT = 10
    EPISODE_PAGE_SIZE = 99999

    def __init__(self):
        super().__init__()
        self.session.headers.update({
            "User-Agent": (
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
                "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36"
            ),
            "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
            "Accept-Language": "en-US,en;q=0.9",
        })
        for cookie_name, cookie_value in (
            ("ageGatePass", "true"),
            ("locale", self.LANG),
            ("needGDPR", "false"),
        ):
            self.session.cookies.set(cookie_name, cookie_value, domain="webtoons.com")

    def _get_html(self, url, referer=None):
        headers = {}
        if referer:
            headers["Referer"] = referer
        response = request_with_fallback(
            [self.session], "GET", url, headers=headers, timeout=self.TIMEOUT,
            _site_hint=self.SITE_TAG,
        )
        if self._looks_like_cloudflare(response):
            raise RuntimeError(f"Cloudflare challenge detected for {url} (non-CF scraper)")
        response.raise_for_status()
        return response.text

    def _get_soup(self, url, referer=None):
        return BeautifulSoup(self._get_html(url, referer=referer), "html.parser")

    @staticmethod
    def _title_no_from_href(href):
        if not href:
            return ""
        match = _TITLE_NO_RE.search(href)
        if match:
            return match.group(1)
        query = parse_qs(urlparse(href).query)
        for key in ("title_no", "titleNo"):
            values = query.get(key) or []
            if values and str(values[0]).isdigit():
                return str(values[0])
        return ""

    @staticmethod
    def _kind_from_href(href):
        path = (urlparse(href).path or "").lower()
        return "canvas" if "/canvas/" in path else "webtoon"

    @staticmethod
    def _encode_manga_id(kind, title_no):
        title_no = str(title_no or "").strip()
        if not title_no.isdigit():
            return ""
        if kind == "canvas":
            return f"canvas:{title_no}"
        return title_no

    def _decode_manga_id(self, manga_id):
        value = self._clean_text(manga_id)
        if not value:
            return "", ""

        if value.startswith("http://") or value.startswith("https://"):
            parsed = urlparse(value)
            title_no = self._title_no_from_href(value)
            kind = self._kind_from_href(parsed.path)
            return kind, title_no

        if ":" in value:
            prefix, suffix = value.split(":", 1)
            prefix = prefix.strip().lower()
            suffix = suffix.strip()
            if prefix in ("canvas", "webtoon") and suffix.isdigit():
                return prefix, suffix

        if value.isdigit():
            return "webtoon", value

        if "/list" in value:
            full = self._full_url(value)
            return self._kind_from_href(full), self._title_no_from_href(full)

        return "", ""

    def _resolve_kind_and_title(self, manga_id):
        kind, title_no = self._decode_manga_id(manga_id)
        if title_no:
            if not kind:
                kind = "webtoon"
            return kind, title_no
        return "", ""

    def _fetch_episodes(self, kind, title_no, page_size=None):
        kind = (kind or "webtoon").strip().lower()
        title_no = str(title_no or "").strip()
        if not title_no.isdigit():
            return []

        url = (
            f"{self.MOBILE_URL}/api/v1/{kind}/{title_no}/episodes"
            f"?pageSize={page_size or self.EPISODE_PAGE_SIZE}"
        )
        try:
            response = request_with_fallback(
                [self.session],
                "GET",
                url,
                headers={"Referer": f"{self.MOBILE_URL}/"},
                timeout=self.TIMEOUT,
                _site_hint=self.SITE_TAG,
            )
            if not response.ok:
                return []
            payload = response.json()
        except Exception:
            return []

        if not isinstance(payload, dict) or not payload.get("success"):
            return []

        result = payload.get("result") or {}
        episodes = result.get("episodeList") or []
        return episodes if isinstance(episodes, list) else []

    def _episodes_for_manga(self, manga_id):
        kind, title_no = self._resolve_kind_and_title(manga_id)
        if not title_no:
            return "webtoon", []

        episodes = self._fetch_episodes(kind, title_no)
        if episodes:
            return kind, episodes

        alt_kind = "canvas" if kind == "webtoon" else "webtoon"
        episodes = self._fetch_episodes(alt_kind, title_no)
        if episodes:
            return alt_kind, episodes

        return kind, []

    @staticmethod
    def _list_path_from_viewer(viewer_link, title_no):
        path = (urlparse(viewer_link).path or "").strip()
        if not path:
            return ""
        list_path = _VIEWER_PATH_RE.sub("/list", path)
        if list_path == path:
            return ""
        return f"{list_path}?title_no={title_no}"

    def _card_from_anchor(self, anchor):
        href = (anchor.get("href") or "").strip()
        title_no = self._title_no_from_href(href)
        if not title_no:
            return None

        title_node = anchor.select_one(".title")
        title = self._clean_text(title_node.get_text(" ", strip=True) if title_node else "")
        if not title:
            title = self._clean_text(anchor.get("title") or anchor.get_text(" ", strip=True))
        if not title:
            title = f"WEBTOON {title_no}"

        image = ""
        img = anchor.select_one("img")
        if img:
            image = normalize_asset_url(img.get("src") or img.get("data-src") or "", self.BASE_URL)

        kind = self._kind_from_href(href)
        manga_id = self._encode_manga_id(kind, title_no)
        return {
            "id": manga_id,
            "mangaId": manga_id,
            "title": title,
            "image": image,
        }

    def _cards_from_document(self, soup):
        cards = []
        seen = set()
        for anchor in soup.select(".webtoon_list li a, a[href*='title_no=']"):
            card = self._card_from_anchor(anchor)
            if not card or card["id"] in seen:
                continue
            seen.add(card["id"])
            cards.append(card)
        return cards

    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            url = f"{self.BASE_URL}/{self.LANG}/search?keyword={requests.utils.quote(query.strip())}"
            soup = self._get_soup(url, referer=f"{self.BASE_URL}/{self.LANG}/")
            return self._cards_from_document(soup)[:40]
        except Exception:
            return []

    @cached("webtoons_home_v1", ttl_seconds=7200)
    def get_home_page_sections(self):
        updated = []
        popular = []
        day_names = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"]
        weekday = day_names[datetime.now().weekday()]
        referer = f"{self.BASE_URL}/{self.LANG}/"

        blocked = False
        try:
            latest_url = f"{self.BASE_URL}/{self.LANG}/originals/{weekday}?sortOrder=UPDATE"
            trending_url = f"{self.BASE_URL}/{self.LANG}/ranking/trending"
            with ThreadPoolExecutor(max_workers=2) as pool:
                latest_future = pool.submit(self._get_soup, latest_url, referer)
                trending_future = pool.submit(self._get_soup, trending_url, referer)
                try:
                    updated = self._cards_from_document(latest_future.result(timeout=25))[:40]
                except CloudflareBlockedError:
                    blocked = True
                except Exception:
                    updated = []
                try:
                    popular = self._cards_from_document(trending_future.result(timeout=25))[:40]
                except CloudflareBlockedError:
                    blocked = True
                except Exception:
                    popular = []
        except CloudflareBlockedError:
            blocked = True
        except Exception:
            updated = []
            popular = []

        if len(popular) < 8 and not blocked:
            try:
                popular_soup = self._get_soup(
                    f"{self.BASE_URL}/{self.LANG}/ranking/popular",
                    referer=f"{self.BASE_URL}/{self.LANG}/",
                )
                popular = self._cards_from_document(popular_soup)[:40]
            except CloudflareBlockedError:
                blocked = True
            except Exception:
                pass

        if len(updated) < 8 and not blocked:
            try:
                home_soup = self._get_soup(f"{self.BASE_URL}/{self.LANG}/", referer=self.BASE_URL)
                fallback = self._cards_from_document(home_soup)
                if not updated:
                    updated = fallback[:40]
                if len(popular) < 8:
                    popular = fallback[:40]
            except CloudflareBlockedError:
                blocked = True
            except Exception:
                pass

        if blocked and not updated and not popular:
            raise CloudflareBlockedError("Cloudflare blocked request")
        return {"updated": updated[:40], "popular": popular[:40]}

    def get_manga_details(self, manga_id):
        fallback_id = self._clean_text(manga_id) or "unknown"
        try:
            kind, episodes = self._episodes_for_manga(manga_id)
            _, title_no = self._resolve_kind_and_title(manga_id)
            if not title_no and episodes:
                title_no = self._title_no_from_href(episodes[0].get("viewerLink", ""))
            if not title_no:
                return {"id": fallback_id, "title": fallback_id, "description": "", "image": ""}

            encoded_id = self._encode_manga_id(kind, title_no)
            list_path = ""
            if episodes:
                list_path = self._list_path_from_viewer(episodes[0].get("viewerLink", ""), title_no)

            title = f"WEBTOON {title_no}"
            description = ""
            image = ""

            if list_path:
                list_url = self._full_url(list_path)
                soup = self._get_soup(list_url, referer=f"{self.BASE_URL}/{self.LANG}/")
                title_node = soup.select_one("h1.subj, h3.subj, h1")
                if title_node:
                    title = self._clean_text(title_node.get_text(" ", strip=True)) or title

                summary = soup.select_one("#_asideDetail p.summary, p.summary")
                if summary:
                    description = self._clean_text(summary.get_text(" ", strip=True))[:500]
                if not description:
                    meta = soup.select_one('meta[name="description"]')
                    if meta and meta.get("content"):
                        description = self._clean_text(meta["content"])[:500]

                genre_nodes = soup.select(".detail_header .genre, .genre, .genre2, meta[property='genre']")
                genres = []
                for node in genre_nodes:
                    if node.name == "meta":
                        t = node.get("content") or ""
                    else:
                        t = node.get_text(" ", strip=True)
                    t = self._clean_text(t)
                    if t and t not in genres:
                        genres.append(t)
                genre_text = ", ".join(genres)
                if genre_text:
                    if description:
                        description = f"{description}\n\nGenres: {genre_text}"[:600]
                    else:
                        description = f"Genres: {genre_text}"[:600]

                og_image = soup.select_one('meta[property="og:image"]')
                if og_image and og_image.get("content"):
                    image = normalize_asset_url(og_image["content"], self.BASE_URL)
                if not image:
                    thumb = soup.select_one(".detail_header .thmb img, img")
                    if thumb:
                        image = normalize_asset_url(thumb.get("src") or "", self.BASE_URL)

            if not image and episodes:
                thumb = episodes[-1].get("thumbnail") or episodes[0].get("thumbnail")
                if thumb:
                    image = normalize_asset_url(thumb, "https://webtoon-phinf.pstatic.net")

            return {
                "id": encoded_id,
                "title": title,
                "description": description,
                "image": image,
            }
        except Exception:
            return {"id": fallback_id, "title": fallback_id, "description": "", "image": ""}

    def get_chapters(self, manga_id):
        try:
            kind, episodes = self._episodes_for_manga(manga_id)
            if not episodes:
                return []

            chapters = []
            for episode in reversed(episodes):
                if not isinstance(episode, dict):
                    continue
                episode_no = str(episode.get("episodeNo") or "").strip()
                if not episode_no:
                    episode_no = self._episode_no_from_viewer(episode.get("viewerLink", ""))
                if not episode_no:
                    continue

                name = self._clean_text(episode.get("episodeTitle") or f"Episode {episode_no}")
                if episode.get("hasBgm"):
                    name = f"{name} [BGM]"
                chapters.append({"id": episode_no, "name": name})

            return chapters[:500]
        except Exception:
            return []

    @staticmethod
    def _episode_no_from_viewer(viewer_link):
        if not viewer_link:
            return ""
        match = _EPISODE_NO_RE.search(viewer_link)
        if match:
            return match.group(1)
        parsed = urlparse(viewer_link)
        query = parse_qs(parsed.query)
        values = query.get("episode_no") or query.get("episodeNo") or []
        if values and str(values[0]).isdigit():
            return str(values[0])
        return ""

    def _viewer_url_for_chapter(self, manga_id, chapter_id, episodes=None):
        chapter_id = str(chapter_id or "").strip()
        if not chapter_id:
            return ""

        if episodes is None:
            _, episodes = self._episodes_for_manga(manga_id)
        for episode in episodes:
            if not isinstance(episode, dict):
                continue
            episode_no = str(episode.get("episodeNo") or "").strip()
            if not episode_no:
                episode_no = self._episode_no_from_viewer(episode.get("viewerLink", ""))
            if episode_no == chapter_id:
                return self._full_url(episode.get("viewerLink", ""))

        kind, title_no = self._resolve_kind_and_title(manga_id)
        if not title_no:
            return ""

        list_path = ""
        if episodes:
            list_path = self._list_path_from_viewer(episodes[0].get("viewerLink", ""), title_no)
        if list_path:
            base = list_path.split("?")[0].replace("/list", "")
            return self._full_url(f"{base}/episode-{chapter_id}/viewer?title_no={title_no}&episode_no={chapter_id}")
        return ""

    def get_chapter_details(self, manga_id, chapter_id):
        fallback = {
            "id": str(chapter_id or ""),
            "mangaId": self._clean_text(manga_id),
            "chapterId": str(chapter_id or ""),
            "pages": [],
        }
        try:
            if not str(chapter_id or "").strip():
                return fallback
            _, episodes = self._episodes_for_manga(manga_id)
            viewer_url = self._viewer_url_for_chapter(manga_id, chapter_id, episodes=episodes)
            if not viewer_url:
                return fallback

            list_path = self._list_path_for_manga(manga_id, episodes=episodes)
            soup = self._get_soup(viewer_url, referer=self._full_url(list_path))
            pages = []
            seen = set()
            for img in soup.select("div#_imageList > img"):
                image_url = normalize_asset_url(img.get("data-url") or img.get("src") or "", self.BASE_URL)
                if not image_url or "bg_transparency" in image_url or image_url in seen:
                    continue
                seen.add(image_url)
                pages.append(image_url)

            if not pages:
                pages = self._motion_toon_pages(soup)

            kind, title_no = self._resolve_kind_and_title(manga_id)
            encoded_id = self._encode_manga_id(kind, title_no) if title_no else self._clean_text(manga_id)

            return {
                "id": str(chapter_id or ""),
                "mangaId": encoded_id or self._clean_text(manga_id),
                "chapterId": str(chapter_id or ""),
                "pages": pages,
            }
        except Exception:
            return fallback

    def _list_path_for_manga(self, manga_id, episodes=None):
        kind, title_no = self._resolve_kind_and_title(manga_id)
        if not title_no:
            return f"{self.BASE_URL}/{self.LANG}/"
        if episodes is None:
            _, episodes = self._episodes_for_manga(manga_id)
        if episodes:
            list_path = self._list_path_from_viewer(episodes[0].get("viewerLink", ""), title_no)
            if list_path:
                return self._full_url(list_path)
        return f"{self.BASE_URL}/{self.LANG}/"

    def _motion_toon_pages(self, soup):
        doc_text = str(soup)
        doc_url_match = _MOTION_DOC_URL_RE.search(doc_text)
        motion_path_match = _MOTION_JPG_PATH_RE.search(doc_text)
        if not doc_url_match or not motion_path_match:
            return []

        try:
            response = request_with_fallback(
                [self.session], "GET", doc_url_match.group(1),
                timeout=self.TIMEOUT, _site_hint=self.SITE_TAG,
            )
            if not response.ok:
                return []
            payload = response.json()
        except Exception:
            return []

        images = ((payload or {}).get("assets") or {}).get("images") or {}
        if not isinstance(images, dict):
            return []

        base = motion_path_match.group(1)
        pages = []
        for key, value in images.items():
            if "layer" not in str(key).lower():
                continue
            pages.append(normalize_asset_url(f"{base}{value}", self.BASE_URL))
        return pages

    def download_image(self, url):
        from ._cf import download_image_with_sessions

        return download_image_with_sessions(
            [self.session],
            url,
            referer=f"{self.BASE_URL}/",
            origin=self.BASE_URL,
            site_hint=self.SITE_TAG,
            timeout=self.TIMEOUT,
        )


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import comments_from_soup
        from ._errors import CloudflareBlockedError
        try:
            _kind, episodes = self._episodes_for_manga(manga_id)
            _resolved, title_no = self._resolve_kind_and_title(manga_id)
            if not title_no and episodes:
                title_no = self._title_no_from_href(episodes[0].get("viewerLink", ""))
            if not title_no or not episodes:
                return {"supported": False, "comments": [], "has_more": False}
            list_path = self._list_path_from_viewer(episodes[0].get("viewerLink", ""), title_no)
            if not list_path:
                return {"supported": False, "comments": [], "has_more": False}
            soup = self._get_soup(self._full_url(list_path), referer=f"{self.BASE_URL}/{self.LANG}/")
            return comments_from_soup(soup, offset=offset, limit=limit)
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
