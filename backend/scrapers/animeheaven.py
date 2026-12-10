from __future__ import annotations

import re
from urllib.parse import quote_plus, urlparse

from ._anime import episode_sort_key, unavailable_episodes, unavailable_playback
from ._base import BaseHttpScraper
from ._comments import guarded_page_comments
from ._errors import CloudflareBlockedError
from ._http import is_blocked_literal_url, is_ssrf_blocked_url, make_soup, response_text, upgrade_cover_url
from .cache import cached


class AnimeHeaven(BaseHttpScraper):
    """AnimeHeaven (`animeheaven.me`) adapter serving direct MP4 streams and multi-CDN mirrors."""

    SITE_TAG = "animeheaven"
    BASE_URL = "https://animeheaven.me"
    TIMEOUT = 15

    _SERIES_ID_RE = re.compile(r"^[A-Za-z0-9_-]{2,40}$")
    _EP_REF_RE = re.compile(
        r"^(?P<series>[A-Za-z0-9_-]{2,40})__(?P<hash>[a-f0-9]{16,64})(?:#(?P<variant>sub|dub|default))?"
        r"(?:\|(?P<server>[a-z0-9_-]+))?$",
        re.I,
    )
    _GATEA_RE = re.compile(r'gatea\(\s*["\']([a-f0-9]{16,64})["\']\s*\)', re.I)
    _SERIES_HREF_RE = re.compile(r"anime\.php\?([A-Za-z0-9_-]{2,40})", re.I)
    _NUM_RE = re.compile(r"(\d+(?:\.\d+)?)")
    _SERVER_CLEAN_RE = re.compile(r"[^a-z0-9_-]")
    _HEX_HASH_RE = re.compile(r"[a-f0-9]{16,64}")

    def __init__(self):
        super().__init__()
        self.session.headers.update({"Referer": f"{self.domain}/"})

    @staticmethod
    def _unavailable_episodes(reason: str) -> dict:
        return unavailable_episodes(reason)

    @staticmethod
    def _unavailable_playback(reason: str) -> dict:
        return unavailable_playback(reason)

    def _safe_media_url(self, value: object) -> str:
        raw = str(value or "").strip()
        if not raw:
            return ""
        if raw.startswith("//"):
            raw = "https:" + raw
        parsed = urlparse(raw)
        if parsed.scheme not in {"http", "https"} or not parsed.hostname:
            return ""
        host = parsed.hostname.lower().rstrip(".")
        if not (host == "animeheaven.me" or host.endswith(".animeheaven.me")):
            return ""
        if is_blocked_literal_url(raw) or is_ssrf_blocked_url(raw):
            return ""
        return raw

    def _get_page_response(self, path_or_url: str, *, referer: str = "", cookies: dict | None = None):
        headers = {"Referer": referer} if referer else {"Referer": f"{self.domain}/"}
        resp = self._get(path_or_url, headers=headers, cookies=cookies, timeout=self.TIMEOUT)
        if self._looks_like_cloudflare(resp):
            raise CloudflareBlockedError("Cloudflare blocked request")
        if hasattr(resp, "raise_for_status"):
            resp.raise_for_status()
        elif getattr(resp, "status_code", 200) >= 400:
            raise RuntimeError(f"HTTP {resp.status_code}")
        return resp

    def _get_page_soup(self, path_or_url: str, *, referer: str = "", cookies: dict | None = None):
        return make_soup(response_text(self._get_page_response(path_or_url, referer=referer, cookies=cookies)))

    @classmethod
    def _series_id_from_href(cls, href: object) -> str:
        raw = str(href or "").strip()
        m = cls._SERIES_HREF_RE.search(raw)
        if m and cls._SERIES_ID_RE.fullmatch(m.group(1)):
            return m.group(1)
        return ""

    def _extract_cards(self, soup, limit: int = 48) -> list[dict]:
        cards: list[dict] = []
        seen: set[str] = set()
        for node in soup.select("div.chart, div.similarimg"):
            link = node.select_one("a[href*='anime.php?']")
            if link is None:
                continue
            sid = self._series_id_from_href(link.get("href"))
            if not sid or sid in seen:
                continue
            title_el = node.select_one(".charttitle a, .similarname a")
            img = node.select_one("img.coverimg, img")
            title = self._clean_text(
                (title_el.get_text(" ", strip=True) if title_el else "")
                or (img.get("alt") if img else "")
                or link.get_text(" ", strip=True)
            )
            if not title:
                continue
            img_url = self._absolutize(
                (img.get("src") or img.get("data-src") or "") if img is not None else ""
            )
            ep_el = node.select_one(".chartep, .chartepm")
            ep_text = self._clean_text(ep_el.get_text(" ", strip=True) if ep_el else "")
            latest = ""
            if ep_text:
                m = self._NUM_RE.match(ep_text)
                latest = f"Episode {m.group(1)}" if m else ep_text
            seen.add(sid)
            cards.append({
                "id": sid,
                "title": title,
                "image": upgrade_cover_url(img_url),
                "latestChapter": latest,
            })
            if len(cards) >= limit:
                break
        return cards

    @cached("animeheaven_home_v1", ttl_seconds=900)
    def get_home_page_sections(self):
        updated: list[dict] = []
        popular: list[dict] = []
        try:
            updated = self._extract_cards(self._get_page_soup("/new.php"), limit=48)
        except CloudflareBlockedError:
            raise
        except Exception:
            updated = []
        try:
            popular = self._extract_cards(self._get_page_soup("/popular.php"), limit=36)
        except CloudflareBlockedError:
            if not updated:
                raise
            popular = []
        except Exception:
            popular = []
        return {"updated": updated, "popular": popular}

    @cached("animeheaven_latest_batch_v1", ttl_seconds=180)
    def get_latest_batch(self, offset=0, limit=30):
        try:
            safe_offset = max(0, int(offset or 0))
        except (TypeError, ValueError):
            safe_offset = 0
        try:
            safe_limit = max(1, min(int(limit or 30), 60))
        except (TypeError, ValueError):
            safe_limit = 30
        try:
            cards = self._extract_cards(self._get_page_soup("/new.php"), limit=240)
        except CloudflareBlockedError:
            raise
        except Exception:
            cards = []
        batch = cards[safe_offset:safe_offset + safe_limit]
        next_offset = safe_offset + len(batch)
        return {"cards": batch, "hasMore": next_offset < len(cards), "nextOffset": next_offset}

    def search_manga(self, query: str):
        q = (query or "").strip()
        if not q:
            return []
        try:
            soup = self._get_page_soup(f"/search.php?s={quote_plus(q)}")
            return self._extract_cards(soup, limit=40)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def _normalise_series_id(self, manga_id: object) -> str:
        raw = str(manga_id or "").strip()
        sid = self._series_id_from_href(raw)
        if sid:
            return sid
        return raw if self._SERIES_ID_RE.fullmatch(raw) else ""

    def get_manga_details(self, manga_id: str):
        sid = self._normalise_series_id(manga_id)
        if not sid:
            return {"id": "", "title": "", "description": "", "image": "", "source": self.SITE_TAG}
        try:
            soup = self._get_page_soup(f"/anime.php?{sid}")
            title_el = soup.select_one(".infotitle")
            title = self._clean_text(title_el.get_text(" ", strip=True) if title_el else sid)
            poster = soup.select_one("img.posterimg")
            image = self._absolutize(
                (poster.get("src") or poster.get("data-src") or "") if poster is not None else ""
            )
            desc_el = soup.select_one(".infodes")
            description = self._clean_text(desc_el.get_text(" ", strip=True) if desc_el else "")
            tags = []
            for el in soup.select(".infotags a"):
                value = self._clean_text(el.get_text(" ", strip=True))
                if value:
                    tags.append(value)
            if tags:
                tag_line = f"Genres: {', '.join(dict.fromkeys(tags))}"
                description = f"{description}\n\n{tag_line}".strip() if description else tag_line
            return {
                "id": sid,
                "title": title,
                "description": description,
                "image": upgrade_cover_url(image),
                "source": self.SITE_TAG,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return {
                "id": sid,
                "title": sid,
                "description": "",
                "image": "",
                "source": self.SITE_TAG,
            }

    @staticmethod
    def _episode_sort_key(item: dict) -> float:
        return episode_sort_key(item)

    def _gate_sources(self, sid: str, ep_hash: str) -> list[tuple[str, str]]:
        soup = self._get_page_soup(
            "/gate.php",
            referer=f"{self.domain}/anime.php?{sid}",
            cookies={"key": ep_hash},
        )
        sources: list[tuple[str, str]] = []
        seen_urls: set[str] = set()
        for src_el in soup.select("video source[src], source[src]"):
            media_url = self._safe_media_url(src_el.get("src"))
            if not media_url or media_url in seen_urls:
                continue
            parsed = urlparse(media_url)
            if not (parsed.path or "").lower().endswith((".mp4", ".m3u8", ".webm")):
                continue
            seen_urls.add(media_url)
            host = (parsed.hostname or "").lower()
            prefix = self._SERVER_CLEAN_RE.sub("", host.split(".")[0])[:24] or "cdn"
            sources.append((prefix, media_url))
        return sources

    def get_episode_variants(self, manga_id: str):
        sid = self._normalise_series_id(manga_id)
        if not sid:
            return self._unavailable_episodes("AnimeHeaven rejected an invalid series id.")
        try:
            soup = self._get_page_soup(f"/anime.php?{sid}")
            episodes: list[dict] = []
            seen: set[str] = set()
            for anchor in soup.select("a[onclick*='gatea'], a[href*='gate.php']"):
                onclick = str(anchor.get("onclick") or "")
                match = self._GATEA_RE.search(onclick)
                ep_hash = (match.group(1) if match else str(anchor.get("id") or "")).strip().lower()
                if not self._HEX_HASH_RE.fullmatch(ep_hash):
                    continue
                ep_id = f"{sid}__{ep_hash}#sub"
                if ep_id in seen:
                    continue
                seen.add(ep_id)
                num_el = anchor.select_one(".watch2")
                num_text = self._clean_text(num_el.get_text(" ", strip=True) if num_el else "")
                if not num_text:
                    m = self._NUM_RE.search(self._clean_text(anchor.get_text(" ", strip=True)))
                    num_text = m.group(1) if m else ""
                name = f"Episode {num_text}" if num_text else f"Episode {len(episodes) + 1}"
                episodes.append({"id": ep_id, "name": name})

            if not episodes:
                return self._unavailable_episodes("AnimeHeaven did not provide playable episode metadata.")

            episodes.sort(key=self._episode_sort_key, reverse=True)

            servers: list[dict] = []
            try:
                first_hash = episodes[0]["id"].split("__", 1)[1].split("#", 1)[0]
                gate_sources = self._gate_sources(sid, first_hash)
                seen_srv: set[str] = set()
                for idx, (prefix, media_url) in enumerate(gate_sources):
                    host = (urlparse(media_url).hostname or "").lower()
                    if not host:
                        continue
                    # AnimeHeaven's first <source> rotates edge subdomains dynamically (e.g. sr/ci/cv);
                    # expose it as "primary" while preserving stable mirror prefixes (ct/ck).
                    if idx == 0 and prefix not in {"ct", "ck"}:
                        server_id, label, srv_host = "primary", "Primary Edge", "animeheaven.me"
                    else:
                        server_id, label, srv_host = prefix, f"CDN {prefix.upper()}", host
                    if server_id in seen_srv:
                        continue
                    seen_srv.add(server_id)
                    servers.append({
                        "id": server_id,
                        "label": label,
                        "host": srv_host,
                    })
            except CloudflareBlockedError:
                raise
            except Exception:
                servers = []

            return {
                "defaultVariant": "sub",
                "variants": [{"id": "sub", "label": "Sub", "episodes": episodes}],
                "servers": servers,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_episodes("AnimeHeaven episode data could not be loaded.")

    def get_chapters(self, manga_id: str):
        variants = self.get_episode_variants(manga_id)
        if isinstance(variants, dict) and "_error" in variants:
            return variants
        for variant in variants.get("variants") or []:
            episodes = variant.get("episodes")
            if isinstance(episodes, list) and episodes:
                return [dict(ep) for ep in episodes]
        return self._unavailable_episodes("AnimeHeaven did not provide playable episode metadata.")

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        sid = self._normalise_series_id(manga_id)
        parsed = self._EP_REF_RE.fullmatch(str(chapter_id or "").strip())
        if not sid or not parsed or parsed.group("series") != sid:
            return self._unavailable_playback("AnimeHeaven rejected an invalid episode id.")

        ep_hash = parsed.group("hash").lower()
        preferred_server = (parsed.group("server") or "").lower()
        page_url = f"{self.domain}/anime.php?{sid}"

        try:
            sources = self._gate_sources(sid, ep_hash)
            if not sources:
                return self._unavailable_playback("AnimeHeaven did not provide a playable video stream.")

            chosen_url = ""
            if preferred_server == "primary":
                chosen_url = sources[0][1]
            elif preferred_server:
                for prefix, media_url in sources:
                    if prefix == preferred_server:
                        chosen_url = media_url
                        break
            if not chosen_url:
                chosen_url = sources[0][1]

            clean_id = f"{sid}__{ep_hash}#sub"
            return {
                "id": clean_id,
                "mangaId": sid,
                "chapterId": clean_id,
                "pages": [],
                "mediaKind": "video",
                "streamPageUrl": page_url,
                "embedUrl": "",
                "streamUrl": chosen_url,
                "streamReferer": f"{self.domain}/",
                "hasSubtitles": True,
                "subtitleLanguage": "en",
                "subtitles": [],
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_playback("AnimeHeaven playback data could not be loaded.")

    def get_series_comments(self, manga_id, offset=0, limit=30):
        sid = self._normalise_series_id(manga_id)
        if not sid:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(
            lambda: self._get_page_response(f"/anime.php?{sid}"),
            offset=offset,
            limit=limit,
        )


SCRAPER_CLASS = AnimeHeaven
