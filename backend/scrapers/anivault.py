from __future__ import annotations

import json
import re
from urllib.parse import quote, urlparse

from ._anime import (
    safe_external_url,
    unavailable_episodes,
    unavailable_playback,
)
from ._base import BaseHttpScraper
from ._errors import CloudflareBlockedError
from ._http import is_blocked_literal_url, is_ssrf_blocked_url, response_text, upgrade_cover_url


_STREAM_REFERER = "https://strm.cx/"
_SERIES_RE = re.compile(r"^[a-z0-9]{5,12}$")
_TITLE_RE = re.compile(r'id:"([a-z0-9]{6,20})",watchCode:"([a-z0-9]{5,12})"')
_CODE_RE = re.compile(r'watchCode[=:]"([a-z0-9]{5,12})"')
_EPISODE_RE = re.compile(
    r"^(?P<series>[a-z0-9]{5,12})__(?P<num>\d{1,5})"
    r"#(?P<audio>sub|dub)(?:\|(?P<server>[a-z][a-z0-9_-]{0,23}))?$",
    re.I,
)
_SERVER_RE = re.compile(r"^[a-z][a-z0-9_-]{0,23}$")
_TAG_RE = re.compile(r"<[^>]+>")
_WS_RE = re.compile(r"\s+")
_EP_NUM_IN_ID_RE = re.compile(r"__(\d+)#")
_EP_TITLE_RE = re.compile(r'\{number:(\d+),title:"((?:\\.|[^"\\])*)"')
_NONALNUM_RE = re.compile(r"[^a-z0-9]+")
_PATTERN_CACHE: dict[str, re.Pattern] = {}


def _unquote(value: str) -> str:
    return value.replace("\\/", "/").replace('\\"', '"').replace("\\\\", "\\").strip()


def _plain(value: object) -> str:
    text = _TAG_RE.sub(" ", str(value or ""))
    return _WS_RE.sub(" ", text).strip()


def _last(window: str, pattern: str) -> str:
    rx = _PATTERN_CACHE.get(pattern)
    if rx is None:
        rx = re.compile(pattern)
        _PATTERN_CACHE[pattern] = rx
    found = ""
    for match in rx.finditer(window or ""):
        found = match.group(1)
    return found


def _server(url: str) -> tuple[str, str]:
    host = (urlparse(url).hostname or "").lower().rstrip(".")
    labels = [part for part in host.split(".") if part]
    name = _NONALNUM_RE.sub("", labels[-2] if len(labels) >= 2 else (labels[0] if labels else ""))[:24]
    if _SERVER_RE.fullmatch(name):
        return name, host
    return "", host


def _episode_number(item: dict) -> int:
    match = _EP_NUM_IN_ID_RE.search(str(item.get("id") or ""))
    try:
        return int(match.group(1)) if match else 0
    except (TypeError, ValueError):
        return 0


def _track_kind(name: str) -> str:
    lowered = str(name or "").lower()
    if lowered.endswith("dub"):
        return "dub"
    if lowered.endswith("sub"):
        return "sub"
    return ""


class AniVault(BaseHttpScraper):
    SITE_TAG = "anivault"
    BASE_URL = "https://anivault.bz"

    def __init__(self):
        super().__init__()
        self._pages: dict[str, str] = {}

    @staticmethod
    def _series_id(manga_id: object) -> str:
        series_id = str(manga_id or "").strip().strip("/").lower()
        return series_id if _SERIES_RE.fullmatch(series_id) else ""

    def _page(self, path: str, *, fresh: bool = False) -> str:
        if not fresh and path in self._pages:
            return self._pages[path]
        response = self._get(path, headers={"Referer": f"{self.domain}/"})
        response.raise_for_status()
        text = response_text(response)
        if not fresh:
            self._pages[path] = text
        return text

    def _post_playback(self, title_id: str, number: int, grant: str, referer: str) -> dict:
        if not _SERIES_RE.fullmatch(title_id) and not re.fullmatch(r"[a-z0-9]{6,20}", title_id):
            raise ValueError("anivault title id was not usable")
        if not grant or any(char in grant for char in "\r\n"):
            raise ValueError("anivault playback grant was not usable")
        url = f"{self.domain}/api/titles/{title_id}/episodes/{number}"
        if is_blocked_literal_url(url) or is_ssrf_blocked_url(url):
            raise ValueError("anivault playback host was blocked")
        response = self.session.post(
            url,
            data=b"{}",
            headers={
                "Content-Type": "application/json",
                "Accept": "application/json",
                "X-Playback-Grant": grant,
                "Origin": self.domain,
                "Referer": referer,
            },
            timeout=self.TIMEOUT,
            allow_redirects=False,
        )
        response.raise_for_status()
        payload = json.loads(response_text(response))
        if not isinstance(payload, dict):
            raise ValueError("anivault playback payload was not usable")
        return payload

    def _cards(self, html: str, limit: int) -> list[dict]:
        cards = []
        seen = set()
        for match in _CODE_RE.finditer(html or ""):
            code = match.group(1)
            if code in seen:
                continue
            window = html[max(0, match.start() - 4000):match.start()]
            title = _unquote(_last(window, r'(?:\.(?:name|title)=|(?:name|title):)"((?:\\.|[^"\\])*)"'))
            if not title:
                continue
            seen.add(code)
            cover = _unquote(_last(window, r'(?:\.cover=|cover:)"(https?://[^"\\]+)"'))
            count = _last(window, r"(?:\.(?:subCount|dubCount)=|(?:subCount|dubCount):)(\d+)")
            latest = f"Episode {int(count)}" if count and 0 < int(count) <= 10000 else ""
            cards.append({
                "id": code,
                "title": title[:180],
                "image": upgrade_cover_url(cover) if cover.startswith("http") else "",
                "latestChapter": latest,
            })
            if len(cards) >= limit:
                break
        return cards

    def _watch(self, series_id: str, number: int = 1, audio: str = "sub", *, fresh: bool = False) -> str:
        track = "dub" if audio == "dub" else "sub"
        return self._page(f"/watch/{series_id}/ep-{number}?track={track}", fresh=fresh)

    def _title_for(self, html: str, series_id: str) -> tuple[str, int, int]:
        title_id = ""
        for match in _TITLE_RE.finditer(html or ""):
            if match.group(2) == series_id:
                title_id = match.group(1)
                break
        marker = f'watchCode:"{series_id}"'
        at = html.find(marker)
        window = html[max(0, at - 2500):at + 1] if at >= 0 else ""
        sub_count = int(_last(window, r"(?:\.subCount=|subCount:)(\d+)") or "0")
        dub_count = int(_last(window, r"(?:\.dubCount=|dubCount:)(\d+)") or "0")
        return title_id, sub_count, dub_count

    def _episode_rows(self, html: str, sub_count: int, dub_count: int) -> list[dict]:
        at = html.find("list:[{number:")
        chunk = html[at:at + 200000] if at >= 0 else ""
        rows = []
        seen = set()
        for number, title in _EP_TITLE_RE.findall(chunk):
            episode = int(number)
            if episode < 1 or episode > 10000 or episode in seen:
                continue
            seen.add(episode)
            name = _plain(_unquote(title)) or f"Episode {episode}"
            rows.append({"num": str(episode), "name": name[:180]})
        if rows:
            return rows
        count = max(sub_count, dub_count)
        if not 0 < count <= 5000:
            raise ValueError("anivault episode list was empty")
        return [{"num": str(episode), "name": f"Episode {episode}"} for episode in range(1, count + 1)]

    def _streams(self, payload: dict, audio: str) -> list[dict]:
        tracks = payload.get("tracks") if isinstance(payload.get("tracks"), list) else []
        chosen = []
        fallback = []
        for track in tracks:
            if not isinstance(track, dict):
                continue
            streams = [
                stream for stream in (track.get("streams") or [])
                if isinstance(stream, dict) and safe_external_url(stream.get("url"), check_literal=True)
            ]
            if not streams:
                continue
            kind = _track_kind(track.get("track"))
            if kind == audio:
                chosen = streams
                break
            if audio == "sub" and not fallback:
                fallback = streams
        streams = chosen or (fallback if audio == "sub" else [])
        if audio == "dub" and not chosen:
            return []
        return streams

    def get_home_page_sections(self):
        try:
            html = self._page("/home")
            return {"updated": self._cards(html, 30), "popular": []}
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"updated": [], "popular": []}

    def search_manga(self, query: str):
        text = (query or "").strip()
        if not text:
            return []
        try:
            html = self._page("/filter?keyword=" + quote(text[:80]))
            return self._cards(html, 40)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def get_manga_details(self, manga_id: str):
        series_id = self._series_id(manga_id)
        if not series_id:
            return {"id": "", "title": "", "description": "", "image": "", "source": self.SITE_TAG}
        try:
            html = self._watch(series_id)
            window_end = html.find(f'watchCode:"{series_id}"')
            window = html[max(0, window_end - 4000):window_end if window_end >= 0 else 0]
            title = _unquote(_last(window, r'(?:\.(?:name|title)=|(?:name|title):)"((?:\\.|[^"\\])*)"')) or series_id
            description = _plain(_unquote(_last(window, r'(?:\.description=|description:)"((?:\\.|[^"\\])*)"')))
            cover = _unquote(_last(window, r'(?:\.cover=|cover:)"(https?://[^"\\]+)"'))
            return {
                "id": series_id,
                "title": title[:180],
                "description": description[:1200],
                "image": upgrade_cover_url(cover) if cover.startswith("http") else "",
                "source": self.SITE_TAG,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"id": series_id, "title": series_id, "description": "", "image": "", "source": self.SITE_TAG}

    def get_episode_variants(self, manga_id: str):
        series_id = self._series_id(manga_id)
        if not series_id:
            return unavailable_episodes("AniVault rejected an invalid series id.")
        try:
            html = self._watch(series_id)
            title_id, sub_count, dub_count = self._title_for(html, series_id)
            rows = self._episode_rows(html, sub_count, dub_count)
            grant = _last(html, r'playbackGrant:"([^"\r\n]+)"')
            sample = min(int(row["num"]) for row in rows)
            payload = {}
            if title_id and grant:
                try:
                    payload = self._post_playback(
                        title_id,
                        sample,
                        grant,
                        f"{self.domain}/watch/{series_id}/ep-{sample}?track=sub",
                    )
                except CloudflareBlockedError:
                    raise
                except Exception:
                    payload = {}
            kinds = {
                _track_kind(track.get("track"))
                for track in (payload.get("tracks") or [])
                if isinstance(track, dict)
            }
            audios = [("sub", "Sub")]
            if "dub" in kinds:
                audios.append(("dub", "Dub"))
            variants = []
            for audio, label in audios:
                episodes = [
                    {"id": f"{series_id}__{row['num']}#{audio}", "name": row["name"]}
                    for row in rows
                ]
                episodes.sort(key=_episode_number, reverse=True)
                variants.append({"id": audio, "label": label, "episodes": episodes})
            servers = []
            seen = set()
            for stream in self._streams(payload, "sub"):
                server_id, host = _server(stream.get("url") or "")
                if not server_id or not host or server_id in seen:
                    continue
                seen.add(server_id)
                servers.append({"id": server_id, "label": server_id, "host": host})
                if len(servers) >= 8:
                    break
            if not variants:
                return unavailable_episodes("AniVault did not provide episodes for this series.")
            return {"defaultVariant": "sub", "variants": variants, "servers": servers}
        except CloudflareBlockedError:
            raise
        except Exception:
            return unavailable_episodes("AniVault episode data could not be loaded.")

    def get_chapters(self, manga_id: str):
        variants = self.get_episode_variants(manga_id)
        if isinstance(variants, dict) and variants.get("_error"):
            return variants
        for variant in variants.get("variants") or []:
            if variant.get("episodes"):
                return [dict(episode) for episode in variant["episodes"]]
        return unavailable_episodes("AniVault did not provide playable episode metadata.")

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        series_id = self._series_id(manga_id)
        match = _EPISODE_RE.fullmatch(str(chapter_id or "").strip())
        if not series_id or not match or match.group("series").lower() != series_id:
            return unavailable_playback("AniVault rejected an invalid episode id.")
        number = int(match.group("num"))
        audio = match.group("audio").lower()
        preferred = (match.group("server") or "").lower()
        try:
            html = self._watch(series_id, number, audio, fresh=True)
            title_id, _, _ = self._title_for(html, series_id)
            grant = _last(html, r'playbackGrant:"([^"\r\n]+)"')
            if not title_id or not grant:
                return unavailable_playback("AniVault did not provide a playback grant for this episode.")
            payload = self._post_playback(
                title_id,
                number,
                grant,
                f"{self.domain}/watch/{series_id}/ep-{number}?track={audio}",
            )
            streams = self._streams(payload, audio)
            if preferred:
                preferred_streams = [
                    stream for stream in streams
                    if _server(stream.get("url") or "")[0] == preferred
                ]
                if preferred_streams:
                    streams = preferred_streams
            stream_url = ""
            chosen_stream: dict = {}
            for stream in streams:
                stream_url = safe_external_url(stream.get("url"), check_literal=True)
                if stream_url:
                    chosen_stream = stream if isinstance(stream, dict) else {}
                    break
            if not stream_url:
                return unavailable_playback("AniVault did not provide a playable stream for this episode.")
            subtitles: list[dict] = []
            if audio == "sub":
                captions = chosen_stream.get("captions") if isinstance(chosen_stream, dict) else None
                if isinstance(captions, list):
                    for cap in captions:
                        if not isinstance(cap, dict):
                            continue
                        if str(cap.get("kind") or "").lower() not in {"subtitles", "subtitle", "captions", "caption"}:
                            continue
                        cap_url = safe_external_url(cap.get("src") or cap.get("url"), check_literal=True)
                        if not cap_url:
                            continue
                        label = str(cap.get("label") or cap.get("language") or "English").strip() or "English"
                        subtitles.append({
                            "url": cap_url,
                            "lang": str(cap.get("language") or label)[:32],
                            "label": label[:64],
                            "default": bool(cap.get("default")),
                        })
            page = f"{self.domain}/watch/{series_id}/ep-{number}?track={audio}"
            return {
                "pages": [],
                "streamUrl": stream_url,
                "streamPageUrl": page,
                "streamReferer": _STREAM_REFERER,
                "embedUrl": "",
                "hasSubtitles": audio == "sub",
                "subtitleLanguage": "en" if audio == "sub" else "",
                "subtitles": subtitles,
                "selectedServer": preferred,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return unavailable_playback("AniVault playback could not be loaded.")
