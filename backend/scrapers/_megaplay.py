
from __future__ import annotations

import base64
import json
import os
import re
from typing import Any
from urllib.parse import urljoin, urlparse

import requests
from Crypto.Cipher import AES

from ._errors import CloudflareBlockedError
from ._http import _MAX_PAGE_BODY_BYTES, is_ssrf_blocked_url, optimize_session, response_text


_AES_KEY = b"i?LMTAx0Q6,:}50U".ljust(32, b"\x00")
_AES_IV = b"W0;27ToaUpl_P%'c"
_AES_KEY_ENV = "HIDDEN_MEGAPLAY_AES_KEY"
_AES_IV_ENV = "HIDDEN_MEGAPLAY_AES_IV"


def _resolve_aes_key_iv() -> tuple[bytes, bytes]:
    key = _AES_KEY
    iv = _AES_IV
    try:
        override_key = os.environ.get(_AES_KEY_ENV, "").strip()
        if override_key:
            candidate = override_key.encode("utf-8")
            if len(candidate) in (16, 24, 32):
                key = candidate
        override_iv = os.environ.get(_AES_IV_ENV, "").strip()
        if override_iv:
            candidate = override_iv.encode("utf-8")
            if len(candidate) == 16:
                iv = candidate
    except Exception:
        pass
    return key, iv
_USER_AGENT = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)


def _decrypt_enc_token(enc: str) -> str:
    clean = (enc or "").strip().replace(" ", "+").replace("-", "+").replace("_", "/")
    if not clean:
        return ""
    pad = len(clean) % 4
    if pad:
        clean += "=" * (4 - pad)
    try:
        raw = base64.b64decode(clean)
        key, iv = _resolve_aes_key_iv()
        cipher = AES.new(key, AES.MODE_CBC, iv)
        decrypted = cipher.decrypt(raw)
        if decrypted:
            pad_len = decrypted[-1]
            if 1 <= pad_len <= 16 and decrypted.endswith(bytes([pad_len]) * pad_len):
                decrypted = decrypted[:-pad_len]
        return decrypted.decode("utf-8", errors="ignore").strip()
    except Exception:
        return ""


_EPISODE_PATH_RE = re.compile(r"/(?:megaplay/)?(?:stream|embed|e|v)/(?:s-\d+/)?(\d+)", re.I)
_EPISODE_QUERY_RE = re.compile(r"[?&](?:id|realid|ep)=(\d+)", re.I)
_EPISODE_DATA_ATTR_RE = re.compile(r"data-(?:realid|id)=[\"'](\d+)[\"']", re.I)
_EPISODE_TRAILING_RE = re.compile(r"/(\d+)(?:/(?:sub|dub))?/?$", re.I)


def extract_megaplay_episode_id(candidate: str) -> str:
    value = (candidate or "").strip()
    if not value:
        return ""
    if value.isdigit():
        return value
    for pattern in (
        _EPISODE_PATH_RE,
        _EPISODE_QUERY_RE,
        _EPISODE_DATA_ATTR_RE,
        _EPISODE_TRAILING_RE,
    ):
        m = pattern.search(value)
        if m:
            return m.group(1)
    return ""


def _safe_span(marker) -> dict | None:
    if not isinstance(marker, dict) or "start" not in marker or "end" not in marker:
        return None
    try:
        return {"start": int(marker["start"]), "end": int(marker["end"])}
    except (TypeError, ValueError):
        return None


def is_sprite_caption_track(item: dict, file_url: str) -> bool:
    kind = str(item.get("kind") or "").strip().lower()
    label = str(item.get("label") or item.get("name") or "").strip().lower()
    url = (file_url or "").lower()
    if kind in {"thumbnails", "thumbnail", "sprite", "sprites", "images", "preview"}:
        return True
    blob = f"{label}\n{url}"
    return any(
        token in blob
        for token in ("/preview/", "thumbnail", "/sprites/", "sprite.jpg", "sprite.jpeg", "sprite.png", "sprite.webp", "#xywh=")
    )


def _content_length_exceeds_cap(resp) -> bool:
    try:
        declared = int((getattr(resp, "headers", {}) or {}).get("Content-Length") or 0)
    except (TypeError, ValueError):
        return False
    return declared > _MAX_PAGE_BODY_BYTES


def _capped_json(resp):
    if _content_length_exceeds_cap(resp):
        return {}
    if hasattr(resp, "content") or hasattr(resp, "text"):
        try:
            text = response_text(resp)
        except Exception:
            return {}
        if not text:
            return {}
        try:
            return json.loads(text)
        except Exception:
            return {}
    try:
        return resp.json()
    except Exception:
        return {}


_MEGAPLAY_BUZZ_REFERER = "https://megaplay.buzz/"
_PLAYER_REDIRECT_STATUSES = frozenset({301, 302, 303, 307, 308})
_MAX_PLAYER_REDIRECTS = 4
_PLAYER_SOURCE_ID_RE = re.compile(
    r"<[^>]*\bdata-id=[\"'](\d{1,12})[\"'][^>]*\bdata-realid=[\"']\d{1,12}[\"']"
    r"|<[^>]*\bdata-realid=[\"']\d{1,12}[\"'][^>]*\bdata-id=[\"'](\d{1,12})[\"']",
    re.I,
)


def _megaplay_player_page(embed_url: str, session: requests.Session, timeout: float):
    """Fetch the player document, re-checking every redirect hop."""
    current = (embed_url or "").strip()
    if not current.lower().startswith(("http://", "https://")) or is_ssrf_blocked_url(current):
        return None
    headers = {
        "User-Agent": _USER_AGENT,
        "Referer": _MEGAPLAY_BUZZ_REFERER,
        "Accept": "text/html,application/xhtml+xml",
    }
    response = None
    for _hop in range(_MAX_PLAYER_REDIRECTS + 1):
        response = session.get(current, headers=headers, timeout=timeout, allow_redirects=False)
        status = getattr(response, "status_code", 0)
        if status not in _PLAYER_REDIRECT_STATUSES:
            return response
        try:
            location = (response.headers.get("Location") or "").strip()
        except Exception:
            location = ""
        try:
            response.close()
        except Exception:
            pass
        if not location:
            return None
        current = urljoin(current, location)
        if is_ssrf_blocked_url(current):
            return None
    return None


def _megaplay_player_source_id(embed_url: str, session: requests.Session, timeout: float) -> str:
    """Read the numeric source id the MegaPlay player element already publishes."""
    response = _megaplay_player_page(embed_url, session, timeout)
    if response is None:
        return ""
    if getattr(response, "status_code", 0) != 200 or _content_length_exceeds_cap(response):
        return ""
    match = _PLAYER_SOURCE_ID_RE.search(response_text(response) or "")
    if not match:
        return ""
    return (match.group(1) or match.group(2) or "").strip()


def _megaplay_source_ids(
    embed_url_or_id: str,
    session: requests.Session,
    timeout: float,
) -> tuple[list[str], CloudflareBlockedError | None]:
    ids: list[str] = []
    page_block: CloudflareBlockedError | None = None
    page_id = ""
    try:
        page_id = _megaplay_player_source_id(embed_url_or_id, session, timeout)
    except CloudflareBlockedError as exc:
        # The page id is a hint. Keep the id already present in the embed URL.
        page_block = exc
        page_id = ""
    except Exception:
        page_id = ""
    if page_id:
        ids.append(page_id)
    path_id = extract_megaplay_episode_id(embed_url_or_id)
    if path_id and path_id not in ids:
        ids.append(path_id)
    return ids, page_block


def playback_referer_for(stream_url: str, embed_url: str) -> str:
    host = (urlparse(stream_url or "").hostname or "").lower()
    if host.endswith("kisskh.megaplay.su") and (embed_url or "").strip():
        return embed_url.strip()
    return _MEGAPLAY_BUZZ_REFERER


def resolve_megaplay_stream(
    embed_url_or_id: str,
    *,
    session: requests.Session | None = None,
    timeout: float = 8.0,
) -> dict[str, Any]:
    result: dict[str, Any] = {
        "stream_url": "",
        "subtitles": [],
        "intro": None,
        "outro": None,
        "stream_referer": "https://megaplay.buzz/",
    }

    close_session = False
    if session is None:
        session = requests.Session()
        optimize_session(session)
        close_session = True

    headers = {
        "User-Agent": _USER_AGENT,
        "Referer": _MEGAPLAY_BUZZ_REFERER,
        "X-Requested-With": "XMLHttpRequest",
        "Accept": "application/json, text/javascript, */*; q=0.01",
    }

    try:
        source_ids, page_block = _megaplay_source_ids(embed_url_or_id, session, timeout)
        if not source_ids:
            if page_block is not None:
                raise page_block
            return result

        data: dict[str, Any] | None = None
        for ep_id in source_ids:
            endpoints = [
                f"https://megaplay.buzz/stream/getSources?id={ep_id}",
                f"https://megaplay.buzz/stream/getSourcesNew?id={ep_id}",
            ]
            for endpoint in endpoints:
                try:
                    resp = session.get(endpoint, headers=headers, timeout=timeout)
                    if resp.status_code == 200:
                        if _content_length_exceeds_cap(resp):
                            continue
                        text = response_text(resp).strip()
                        if text.startswith("{") and text.endswith("}"):
                            parsed = json.loads(text)
                            if isinstance(parsed, dict) and (parsed.get("enc") or parsed.get("sources")):
                                data = parsed
                                break
                except CloudflareBlockedError:
                    raise
                except Exception:
                    continue
            if data:
                break

        if not data:
            if page_block is not None:
                raise page_block
            return result

        stream_url = ""
        tracks = data.get("tracks") or []
        intro = data.get("intro")
        outro = data.get("outro")

        enc = data.get("enc")
        if enc and isinstance(enc, str):
            decrypted_json = _decrypt_enc_token(enc)
            if decrypted_json:
                try:
                    payload = json.loads(decrypted_json)
                    if isinstance(payload, dict):
                        stream_url = str(payload.get("file") or "").strip()
                        if not stream_url and payload.get("sources"):
                            s_list = payload["sources"]
                            if isinstance(s_list, list) and s_list:
                                stream_url = str(s_list[0].get("file") or "").strip()
                        if not tracks and payload.get("tracks"):
                            tracks = payload["tracks"]
                        if not intro and payload.get("intro"):
                            intro = payload["intro"]
                        if not outro and payload.get("outro"):
                            outro = payload["outro"]
                    elif isinstance(payload, list) and payload:
                        if isinstance(payload[0], dict):
                            stream_url = str(payload[0].get("file") or "").strip()
                except Exception:
                    pass

        if not stream_url and data.get("sources"):
            sources = data["sources"]
            if isinstance(sources, list) and sources:
                stream_url = str(sources[0].get("file") or "").strip()
            elif isinstance(sources, dict):
                stream_url = str(sources.get("file") or "").strip()

        if stream_url and not is_ssrf_blocked_url(stream_url):
            result["stream_url"] = stream_url

        subtitles: list[dict[str, str]] = []
        if isinstance(tracks, list):
            for t in tracks:
                if not isinstance(t, dict):
                    continue
                file_url = str(t.get("file") or "").strip()
                if not file_url or is_ssrf_blocked_url(file_url) or is_sprite_caption_track(t, file_url):
                    continue
                label = str(t.get("label") or "English").strip() or "English"
                subtitles.append({"url": file_url, "lang": label})
        result["subtitles"] = subtitles

        for key, marker in (("intro", intro), ("outro", outro)):
            span = _safe_span(marker)
            if span is not None:
                result[key] = span

    except CloudflareBlockedError:
        raise
    except Exception:
        pass
    finally:
        if close_session:
            try:
                session.close()
            except Exception:
                pass

    result["stream_referer"] = playback_referer_for(result["stream_url"], embed_url_or_id)
    return result


def resolve_megavid_stream(
    embed_url: str,
    *,
    session: requests.Session | None = None,
    timeout: float = 8.0,
) -> dict[str, Any]:
    result: dict[str, Any] = {
        "stream_url": "",
        "subtitles": [],
        "intro": None,
        "outro": None,
        "stream_referer": "https://megavid.buzz/",
    }
    raw = (embed_url or "").strip()
    if "megavid" not in raw.lower():
        return result

    base = raw.split("?")[0].split("#")[0].rstrip("/")
    api_url = base if base.endswith("/source") else f"{base}/source"
    if is_ssrf_blocked_url(api_url):
        return result

    close_session = False
    if session is None:
        session = requests.Session()
        optimize_session(session)
        close_session = True

    try:
        headers = {
            "User-Agent": _USER_AGENT,
            "Referer": raw,
            "Accept": "application/json, text/plain, */*",
        }
        resp = session.get(api_url, headers=headers, timeout=timeout)
        if resp.status_code == 200:
            data = _capped_json(resp)
            if isinstance(data, dict):
                src = str(data.get("source") or "").strip()
                if src and not is_ssrf_blocked_url(src):
                    result["stream_url"] = src
                tracks = data.get("tracks") or []
                subtitles: list[dict[str, str]] = []
                if isinstance(tracks, list):
                    for t in tracks:
                        if isinstance(t, dict):
                            f = str(t.get("file") or "").strip()
                            if f and not is_ssrf_blocked_url(f) and not is_sprite_caption_track(t, f):
                                subtitles.append({"url": f, "lang": str(t.get("label") or "English")})
                result["subtitles"] = subtitles

                chapters = data.get("chapters") or []
                if isinstance(chapters, list):
                    for ch in chapters:
                        if isinstance(ch, dict):
                            title = str(ch.get("title") or "").lower()
                            if "intro" in title:
                                span = _safe_span({"start": ch.get("start", 0), "end": ch.get("end", 0)})
                                if span is not None:
                                    result["intro"] = span
                            elif "outro" in title:
                                span = _safe_span({"start": ch.get("start", 0), "end": ch.get("end", 0)})
                                if span is not None:
                                    result["outro"] = span
    except Exception:
        pass
    finally:
        if close_session:
            try:
                session.close()
            except Exception:
                pass

    return result

