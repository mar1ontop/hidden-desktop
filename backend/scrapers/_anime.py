from __future__ import annotations

import base64
import binascii
import html as html_lib
import re
from typing import Callable
from urllib.parse import urlparse

from ._http import is_blocked_literal_url, is_ssrf_blocked_url, make_soup

_EPISODE_NUMBER_RE = re.compile(r"(?:episode|ep)?\s*(\d+(?:\.\d+)?)", re.I)
_IFRAME_SRC_RE = re.compile(r"<iframe\b[^>]*?\bsrc\s*=\s*[\"']\s*([^\"']+?)\s*[\"']", re.I)
_WS_RE = re.compile(r"\s+")
_VARIANT_PREFIX_RE = re.compile(r"^(SUB|DUB|RAW)\s*-\s*(.+)$", re.I)


def clean_text(value: object) -> str:
    """Collapse whitespace and coerce arbitrary text values to a clean string."""
    return _WS_RE.sub(" ", str(value or "")).strip()


def unavailable_episodes(reason: str) -> dict:
    """Build the standard EpisodesUnavailable bridge error payload."""
    return {"_error": {"type": "EpisodesUnavailable", "message": reason}}


def unavailable_playback(reason: str) -> dict:
    """Build the standard PlaybackUnavailable bridge error payload."""
    return {"_error": {"type": "PlaybackUnavailable", "message": reason}}


def episode_sort_key(item: dict) -> float:
    """Extract numeric episode ordering key for descending episode sort."""
    match = _EPISODE_NUMBER_RE.search(str(item.get("name") or ""))
    try:
        return float(match.group(1)) if match else -1.0
    except (TypeError, ValueError):
        return -1.0


def safe_external_url(
    value: object,
    *,
    is_blocked: Callable[..., bool] | None = None,
    check_literal: bool = False,
) -> str:
    """Validate an external HTTP(S) URL against SSRF and literal IP blocks."""
    raw = str(value or "").strip()
    if not raw:
        return ""
    if raw.startswith("//"):
        raw = "https:" + raw
    parsed = urlparse(raw)
    if parsed.scheme not in {"http", "https"} or not parsed.hostname:
        return ""
    if check_literal and is_blocked_literal_url(raw):
        return ""
    checker = is_blocked or is_ssrf_blocked_url
    return "" if checker(raw) else raw


def decode_base64_html(encoded: object) -> str:
    """Decode standard or URL-safe base64 snippets used in anime embed tags."""
    raw = _WS_RE.sub("", html_lib.unescape(str(encoded or "")))
    if not raw:
        return ""
    raw += "=" * (-len(raw) % 4)
    try:
        decoded_bytes = base64.b64decode(raw, validate=True)
    except (binascii.Error, ValueError):
        try:
            decoded_bytes = base64.urlsafe_b64decode(raw)
        except (binascii.Error, ValueError):
            return ""
    return decoded_bytes.decode("utf-8", errors="ignore").strip()


def extract_iframe_src(markup: object) -> str:
    """Extract the first `<iframe src=...>` attribute from HTML markup."""
    match = _IFRAME_SRC_RE.search(str(markup or ""))
    return html_lib.unescape(match.group(1)).strip() if match else ""


def parse_mirror_select_options(
    soup,
    *,
    is_safe_url: Callable[[str], bool | str],
    strip_variant_prefix: bool = False,
    max_options: int = 8,
) -> list[dict]:
    """Parse base64-encoded `<select class='mirror'>` options with SSRF filtering."""
    selector = soup.select_one("select.mirror, select[name='mirror']")
    if selector is None:
        return []

    mirrors: list[dict] = []
    source_index = 0
    for option in selector.find_all("option"):
        value = str(option.get("value") or "").strip()
        label = clean_text(option.get_text(" ", strip=True))
        if not value or not label or len(mirrors) >= max_options:
            continue
        source_index += 1
        if source_index > max_options:
            break

        decoded = decode_base64_html(value) or value
        option_soup = make_soup(decoded)
        iframe = option_soup.select_one("iframe[src]")
        candidate = str(iframe.get("src") or "").strip() if iframe is not None else extract_iframe_src(decoded)
        if not candidate:
            continue
        safe = is_safe_url(candidate)
        if not safe:
            continue
        embed_url = safe if isinstance(safe, str) else candidate
        host = (urlparse(embed_url).hostname or "").rstrip(".").lower()
        if not host:
            continue

        variant = "default"
        server_name = label
        if strip_variant_prefix:
            pref = _VARIANT_PREFIX_RE.match(label)
            if pref:
                kind = pref.group(1).lower()
                if kind == "raw":
                    continue
                variant = kind
                server_name = clean_text(pref.group(2))

        mirrors.append({
            "variant": variant,
            "label": server_name[:64],
            "host": host,
            "embed_url": embed_url,
        })
    return mirrors


_ConsumetHelper = None


def _get_consumet_helper():
    """Resolve ConsumetHelper once; both package layouts stay supported."""
    global _ConsumetHelper
    if _ConsumetHelper is None:
        try:
            from scrapers.consumet_helper import ConsumetHelper
        except ImportError:
            from backend.scrapers.consumet_helper import ConsumetHelper
        _ConsumetHelper = ConsumetHelper
    return _ConsumetHelper


def resolve_with_consumet_fallback(
    embed_url: str,
    *,
    is_safe_url: Callable[[str], bool | str],
) -> tuple[str, list[dict]]:
    """Invoke ConsumetHelper as a last-resort embed resolver with SSRF validation."""
    try:
        result = _get_consumet_helper()().resolve_embed(embed_url)
        raw_stream = result.get("stream_url") or ""
        safe_stream = is_safe_url(raw_stream)
        if not safe_stream:
            return "", []
        stream_url = safe_stream if isinstance(safe_stream, str) else raw_stream
        subtitles = [
            sub
            for sub in (result.get("subtitles") or [])
            if isinstance(sub, dict) and is_safe_url(str(sub.get("url") or ""))
        ]
        return stream_url, subtitles
    except Exception:
        return "", []
