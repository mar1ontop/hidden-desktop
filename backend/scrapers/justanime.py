from __future__ import annotations

import json
import re
from urllib.parse import urlparse

from ._anime import (
    episode_sort_key,
    safe_external_url,
    unavailable_episodes,
    unavailable_playback,
)
from ._base import BaseHttpScraper
from ._errors import CloudflareBlockedError
from ._http import response_text, upgrade_cover_url


_API = "https://core.justanime.to/api"
_PROVIDERS = ("momo", "onyx", "gigi", "nami", "calm", "revo")
_SERIES_RE = re.compile(r"^\d{1,12}$")
_EPISODE_RE = re.compile(
    r"^(?P<series>\d{1,12})__(?P<num>\d{1,5})"
    r"#(?P<audio>sub|dub)(?:\|(?P<server>[a-z][a-z0-9_-]{0,23}))?$",
    re.I,
)
_QUALITY_RE = re.compile(r"(\d{3,4})")
_TAG_RE = re.compile(r"<[^>]+>")
_WS_RE = re.compile(r"\s+")


def _title(value) -> str:
    if isinstance(value, dict):
        return str(value.get("english") or value.get("romaji") or value.get("native") or "").strip()
    return str(value or "").strip()


def _cover(row: dict) -> str:
    cover = row.get("cover") or row.get("coverImage") or row.get("bannerImage") or ""
    if isinstance(cover, dict):
        cover = cover.get("extraLarge") or cover.get("large") or cover.get("medium") or ""
    cover = str(cover or "").strip()
    return upgrade_cover_url(cover) if cover.startswith("http") else ""


def _plain(value: object) -> str:
    text = _TAG_RE.sub(" ", str(value or ""))
    return _WS_RE.sub(" ", text).strip()


def _best_url(sources) -> str:
    best = ""
    best_score = -1
    if not isinstance(sources, list):
        return ""
    for source in sources:
        if not isinstance(source, dict):
            continue
        url = safe_external_url(source.get("url"), check_literal=True)
        if not url:
            continue
        quality = str(source.get("quality") or "").lower()
        match = _QUALITY_RE.search(quality)
        if match:
            score = int(match.group(1))
        elif quality == "auto" or source.get("isM3U8") is True:
            score = 10000
        else:
            score = 1
        if score >= best_score:
            best = url
            best_score = score
    return best


class JustAnime(BaseHttpScraper):
    SITE_TAG = "justanime"
    BASE_URL = "https://justanime.to"

    def __init__(self):
        super().__init__()
        self._episodes: dict[str, list[dict]] = {}
        self._servers: dict[str, dict] = {}
        self._provider_payloads: dict[str, dict] = {}

    def _api(self, path: str, params: dict | None = None) -> dict:
        response = self._get(
            _API + path,
            params=params,
            headers={
                "Referer": f"{self.domain}/",
                "Origin": self.domain,
                "Accept": "application/json",
            },
        )
        response.raise_for_status()
        payload = json.loads(response_text(response))
        if not isinstance(payload, dict):
            raise ValueError("justanime payload was not usable")
        return payload

    @staticmethod
    def _series_id(manga_id: object) -> str:
        series_id = str(manga_id or "").strip().strip("/")
        return series_id if _SERIES_RE.fullmatch(series_id) else ""

    def _cards(self, rows, limit: int) -> list[dict]:
        cards = []
        seen = set()
        for row in rows or []:
            if not isinstance(row, dict):
                continue
            series_id = self._series_id(row.get("id"))
            title = _title(row.get("title"))
            if not series_id or not title or series_id in seen:
                continue
            seen.add(series_id)
            cards.append({
                "id": series_id,
                "title": title[:180],
                "image": _cover(row),
                "latestChapter": "",
            })
            if len(cards) >= limit:
                break
        return cards

    def get_home_page_sections(self):
        try:
            payload = self._api("/home")
            return {
                "updated": self._cards(payload.get("trending"), 36),
                "popular": self._cards(payload.get("popular"), 32),
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"updated": [], "popular": []}

    def search_manga(self, query: str):
        text = (query or "").strip()
        if not text:
            return []
        try:
            rows: list = []
            for page in (1, 2):
                try:
                    payload = self._api("/search", {"query": text[:80], "page": str(page)})
                except CloudflareBlockedError:
                    raise
                except Exception:
                    # A failed later page must not throw away rows already collected.
                    break
                batch = payload.get("results") if isinstance(payload.get("results"), list) else []
                rows.extend(batch)
                info = payload.get("pageInfo") if isinstance(payload.get("pageInfo"), dict) else {}
                if not info.get("hasNextPage"):
                    break
            if not rows:
                # Fallback to the suggestions endpoint (5 capped, paginated).
                for page in (1, 2):
                    try:
                        payload = self._api("/search/suggestions", {"query": text[:80], "page": str(page)})
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        break
                    batch = payload.get("data") if isinstance(payload.get("data"), list) else []
                    if not batch:
                        break
                    rows.extend(batch)
            return self._cards(rows, 40)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def get_manga_details(self, manga_id: str):
        series_id = self._series_id(manga_id)
        if not series_id:
            return {"id": "", "title": "", "description": "", "image": "", "source": self.SITE_TAG}
        try:
            payload = self._api(f"/anime/{series_id}")
            row = payload.get("data") if isinstance(payload.get("data"), dict) else payload
            title = _title(row.get("title")) or series_id
            return {
                "id": series_id,
                "title": title[:180],
                "description": _plain(row.get("description"))[:1200],
                "image": _cover(row),
                "source": self.SITE_TAG,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"id": series_id, "title": series_id, "description": "", "image": "", "source": self.SITE_TAG}

    def _episode_rows(self, series_id: str) -> list[dict]:
        cached = self._episodes.get(series_id)
        if cached is not None:
            return cached
        rows = []
        seen = set()
        complete = True
        for page in range(1, 21):
            try:
                payload = self._api(f"/anime/{series_id}/episodes", {"page": str(page)})
            except CloudflareBlockedError:
                raise
            except Exception:
                if not rows:
                    raise
                complete = False
                break
            batch = payload.get("episodes") if isinstance(payload.get("episodes"), list) else []
            if not batch:
                break
            for row in batch:
                if not isinstance(row, dict):
                    continue
                try:
                    number = int(row.get("number"))
                except (TypeError, ValueError):
                    continue
                if number < 1 or number > 10000 or number in seen:
                    continue
                seen.add(number)
                name = _plain(row.get("title")) or f"Episode {number}"
                rows.append({"num": str(number), "name": name[:180]})
            if not payload.get("hasNextPage"):
                break
        if not rows:
            raise ValueError("justanime episode list was empty")
        # A partial list is usable now, but a later request should try the missing pages again.
        if complete:
            self._episodes[series_id] = rows
        return rows

    def _server_map(self, series_id: str, number: str) -> dict:
        key = f"{series_id}:{number}"
        cached = self._servers.get(key)
        if cached is not None:
            return cached
        payload = self._api(f"/watch/{series_id}/episode/{number}/servers")
        servers = payload.get("servers") if isinstance(payload.get("servers"), dict) else {}
        self._servers[key] = servers
        return servers

    def _provider_payload(self, series_id: str, number: str, provider: str) -> dict:
        key = f"{series_id}:{number}:{provider}"
        cached = self._provider_payloads.get(key)
        if cached is not None:
            return cached
        payload = self._api(f"/watch/{series_id}/episode/{number}/{provider}")
        if not isinstance(payload, dict):
            return {}
        self._provider_payloads[key] = payload
        return payload

    def _provider_host(self, series_id: str, number: str, provider: str) -> str:
        payload = self._provider_payload(series_id, number, provider)
        for audio in ("sub", "dub"):
            block = payload.get(audio) if isinstance(payload.get(audio), dict) else {}
            url = _best_url(block.get("sources"))
            host = (urlparse(url).hostname or "").lower().rstrip(".")
            if host:
                return host
        return ""

    def get_episode_variants(self, manga_id: str):
        series_id = self._series_id(manga_id)
        if not series_id:
            return unavailable_episodes("JustAnime rejected an invalid series id.")
        try:
            rows = self._episode_rows(series_id)
            sample = min(rows, key=lambda row: int(row["num"]))
            server_map = self._server_map(series_id, sample["num"])
            has_dub = any(
                isinstance(server_map.get(provider), dict) and server_map[provider].get("dub")
                for provider in _PROVIDERS
            )
            variants = []
            for audio, label, enabled in (("sub", "Sub", True), ("dub", "Dub", has_dub)):
                if not enabled:
                    continue
                episodes = [
                    {"id": f"{series_id}__{row['num']}#{audio}", "name": row["name"]}
                    for row in rows
                ]
                episodes.sort(key=episode_sort_key, reverse=True)
                variants.append({"id": audio, "label": label, "episodes": episodes})
            servers = []
            for provider in _PROVIDERS:
                info = server_map.get(provider)
                if not isinstance(info, dict) or not (info.get("sub") or info.get("dub")):
                    continue
                if len(servers) >= 8:
                    break
                try:
                    host = self._provider_host(series_id, sample["num"], provider)
                except CloudflareBlockedError:
                    raise
                except Exception:
                    host = ""
                if not host:
                    continue
                servers.append({
                    "id": provider,
                    "label": provider[:1].upper() + provider[1:],
                    "host": host,
                })
            return {
                "defaultVariant": variants[0]["id"],
                "variants": variants,
                "servers": servers,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return unavailable_episodes("JustAnime episode data could not be loaded.")

    def get_chapters(self, manga_id: str):
        variants = self.get_episode_variants(manga_id)
        if isinstance(variants, dict) and variants.get("_error"):
            return variants
        for variant in variants.get("variants") or []:
            if variant.get("id") == "sub" and variant.get("episodes"):
                return [dict(episode) for episode in variant["episodes"]]
        for variant in variants.get("variants") or []:
            if variant.get("episodes"):
                return [dict(episode) for episode in variant["episodes"]]
        return unavailable_episodes("JustAnime did not provide playable episode metadata.")

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        series_id = self._series_id(manga_id)
        match = _EPISODE_RE.fullmatch(str(chapter_id or "").strip())
        if not series_id or not match or match.group("series") != series_id:
            return unavailable_playback("JustAnime rejected an invalid episode id.")
        number = str(int(match.group("num")))
        audio = match.group("audio").lower()
        preferred = (match.group("server") or "").lower()
        try:
            server_map = self._server_map(series_id, number)
            order = []
            if preferred in _PROVIDERS:
                order.append(preferred)
            order.extend(provider for provider in _PROVIDERS if provider not in order)
            chosen = ""
            block = {}
            for provider in order:
                info = server_map.get(provider)
                if not isinstance(info, dict) or not info.get(audio):
                    continue
                candidate = self._provider_payload(series_id, number, provider)
                audio_block = candidate.get(audio) if isinstance(candidate.get(audio), dict) else {}
                if not _best_url(audio_block.get("sources")):
                    continue
                chosen = provider
                block = audio_block
                break
            if not chosen:
                return unavailable_playback("JustAnime did not provide a playable server for this episode.")
            stream_url = _best_url(block.get("sources"))
            headers = block.get("headers") if isinstance(block.get("headers"), dict) else {}
            referer = safe_external_url(headers.get("Referer"), check_literal=True) or f"{self.domain}/"
            subtitles = []
            if audio == "sub":
                for track in block.get("subtitles") or []:
                    if not isinstance(track, dict):
                        continue
                    track_url = safe_external_url(track.get("file") or track.get("url"), check_literal=True)
                    if track_url:
                        subtitles.append({
                            "url": track_url,
                            "lang": str(track.get("label") or "English")[:32] or "English",
                        })
            clean_id = f"{series_id}__{number}#{audio}"
            return {
                "id": clean_id,
                "mangaId": series_id,
                "chapterId": clean_id,
                "pages": [],
                "mediaKind": "video",
                "streamPageUrl": f"{self.domain}/watch/{series_id}/episode/{number}",
                "embedUrl": "",
                "streamUrl": stream_url,
                "streamReferer": referer,
                "hasSubtitles": audio == "sub",
                "subtitleLanguage": "en" if audio == "sub" else "",
                "subtitles": subtitles,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return unavailable_playback("JustAnime playback data could not be loaded.")


SCRAPER_CLASS = JustAnime
