import argparse
import atexit
import ipaddress
import json
import re
import os
import socket
import sys
import threading
import time
from collections import OrderedDict
from datetime import datetime, timezone
from urllib.parse import urljoin, urlparse

try:
    import orjson as _orjson
except ImportError:
    _orjson = None

_BACKEND_DIR = os.path.dirname(os.path.abspath(__file__))
if _BACKEND_DIR not in sys.path:
    sys.path.insert(0, _BACKEND_DIR)

import scrapers
from scrapers._cf import blocked_empty_result, clear_cloudflare_block_seen
from scrapers._errors import CloudflareBlockedError, SsrfBlockedError


_SCRAPER_CACHE = OrderedDict()
_SCRAPER_CACHE_MAX_ENTRIES = 20
_SCRAPER_REGISTRY_SIGNATURE = None
_SCRAPER_REGISTRY_LAST_CHECK = 0.0
_SCRAPER_REGISTRY_CHECK_INTERVAL_SECONDS = 8.0
_SCRAPER_USE_LOCKS = {}
_SCRAPER_USE_LOCKS_GUARD = threading.Lock()
_SEARCH_CACHE = OrderedDict()
_SEARCH_CACHE_TTL_SECONDS = 100
_SEARCH_CACHE_MAX_ENTRIES = 1024
_HOME_CACHE = OrderedDict()
_HOME_CACHE_TTL_SECONDS = 90
_HOME_CACHE_MAX_ENTRIES = 256
_DETAILS_CACHE = OrderedDict()
_DETAILS_CACHE_TTL_SECONDS = 180
_DETAILS_CACHE_MAX_ENTRIES = 512
_CHAPTERS_CACHE = OrderedDict()
_CHAPTERS_CACHE_TTL_SECONDS = 120
_CHAPTERS_CACHE_MAX_ENTRIES = 512
_EPISODE_VARIANTS_CACHE = OrderedDict()
_EPISODE_VARIANTS_CACHE_TTL_SECONDS = 120
_EPISODE_VARIANTS_CACHE_MAX_ENTRIES = 512
_CACHE_LOCK = threading.RLock()
_MAX_INTERACTIVE_LINE_CHARS = 4_194_304
_MAX_IMAGE_DOWNLOAD_BYTES = 12 * 1024 * 1024
_MAX_SITE_TAG_CHARS = 128
_MAX_QUERY_CHARS = 512
_MAX_SOURCE_IDENTIFIER_CHARS = 2_048
_MAX_SOURCE_URL_CHARS = 8_192
_MAX_LATEST_LABEL_IDS = 80
_MAX_SOURCES_PER_PAYLOAD = 256
_MAX_CARDS_PER_PAYLOAD = 500
_MAX_CHAPTERS_PER_PAYLOAD = 20_000
_MAX_EPISODE_VARIANTS_PER_PAYLOAD = 3
_MAX_EPISODES_PER_VARIANT = 10_000
_MAX_CHAPTER_PAGES_PER_PAYLOAD = 1_000
_MAX_CARD_IDENTIFIER_CHARS = 1_024
_MAX_CARD_TITLE_CHARS = 512
_MAX_CARD_LATEST_HINT_CHARS = 256
_MAX_DETAILS_DESCRIPTION_CHARS = 32_768

_LOG_DIR = os.path.join(os.environ.get("LOCALAPPDATA", os.getcwd()), "NF10", "logs")
_PYTHON_LOG_PATH = os.path.join(_LOG_DIR, "python_bridge.log")
_LOG_FILE_HANDLE = None
_LOG_LOCK = threading.Lock()
_LOG_MAX_BYTES = 8 * 1024 * 1024

_SENSITIVE_LOG_COOKIE_RE = re.compile(
    r"(?im)\b(set-cookie|cookie)\s*:\s*[^\r\n]*"
)
_SENSITIVE_LOG_BEARER_RE = re.compile(r"(?i)(bearer\s+)[^\s\"']+")
_SENSITIVE_LOG_JWT_RE = re.compile(
    r"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b"
)
_SENSITIVE_LOG_KEY_VALUE_RE = re.compile(
    r"(?i)(api[_-]?key|client[_-]?secret|access[_-]?token|refresh[_-]?token|"
    r"remember[_-]?token|password|authorization|auth|cookie|session|"
    r"cf_clearance|__cf_bm)\s*([=:])\s*[^\s\"';,]+"
)
_SENSITIVE_LOG_URL_PARAMETER_RE = re.compile(
    r"(?i)([?&](?:access[_-]?token|refresh[_-]?token|remember[_-]?token|"
    r"token|api[_-]?key|key|auth(?:orization)?|session|cf_clearance|__cf_bm|"
    r"sig(?:nature)?|expires?|policy|hdnts|x-amz-[^=&\s]+|x-goog-[^=&\s]+)=)"
    r"[^&\s\"']+"
)
_SENSITIVE_LOG_LONG_TOKEN_RE = re.compile(r"\b[A-Za-z0-9_-]{32,}\b")
_SENSITIVE_LOG_QUOTED_SECRET_RE = re.compile(
    r"(?i)([\"']?(?:authorization|proxy-authorization|set-cookie|cookie|"
    r"cf_clearance|__cf_bm)[\"']?\s*[:=]\s*)[\"'][^\"']*[\"']"
)
_SENSITIVE_EXACT_LOG_KEYS = frozenset((
    "authorization",
    "cookie",
    "cf_clearance",
    "proxy-authorization",
    "set-cookie",
    "__cf_bm",
))
_CHAPTER_NUM_RE = re.compile(r"(\d+(?:\.\d+)?)")
_MULTI_WHITESPACE_RE = re.compile(r"\s+")
_REPEATED_CHAPTER_PREFIX_RE = re.compile(
    r"^(?:chapter|ch\.?)\s+(?:chapter|ch\.?)\s+", re.IGNORECASE
)


def _redact_sensitive_text(value) -> str:

    text = str(value or "")
    if not text:
        return text
    redacted = _SENSITIVE_LOG_COOKIE_RE.sub(r"\1: [redacted]", text)
    redacted = _SENSITIVE_LOG_BEARER_RE.sub(r"\1[redacted]", redacted)
    redacted = _SENSITIVE_LOG_JWT_RE.sub("[token redacted]", redacted)
    redacted = _SENSITIVE_LOG_QUOTED_SECRET_RE.sub(r'\1"[redacted]"', redacted)
    redacted = _SENSITIVE_LOG_KEY_VALUE_RE.sub(r"\1\2[redacted]", redacted)
    redacted = _SENSITIVE_LOG_URL_PARAMETER_RE.sub(r"\1[redacted]", redacted)
    return _SENSITIVE_LOG_LONG_TOKEN_RE.sub("[token redacted]", redacted)


def _redact_log_value(value, parent_key=None):
    if parent_key is not None and str(parent_key).strip().lower() in _SENSITIVE_EXACT_LOG_KEYS:
        return "[redacted]"
    if isinstance(value, str):
        return _redact_sensitive_text(value)
    if isinstance(value, dict):
        return {str(key): _redact_log_value(item, key) for key, item in value.items()}
    if isinstance(value, (list, tuple, set)):
        return [_redact_log_value(item) for item in value]
    return value


def _close_log_file():
    global _LOG_FILE_HANDLE
    if _LOG_FILE_HANDLE is None:
        return

    try:
        _LOG_FILE_HANDLE.flush()
    except Exception:
        pass

    try:
        _LOG_FILE_HANDLE.close()
    except Exception:
        pass

    _LOG_FILE_HANDLE = None


def _get_log_file_handle():
    global _LOG_FILE_HANDLE
    if _LOG_FILE_HANDLE is not None and not _LOG_FILE_HANDLE.closed:
        return _LOG_FILE_HANDLE

    try:
        os.makedirs(_LOG_DIR, exist_ok=True)
        _LOG_FILE_HANDLE = open(_PYTHON_LOG_PATH, "a", encoding="utf-8", buffering=1)
    except Exception as e:
        sys.stderr.write(f"[scraper_bridge] Failed to open log file: {e}\n")
        _LOG_FILE_HANDLE = None
    return _LOG_FILE_HANDLE


def _rotate_log_if_needed(path: str) -> bool:
    try:
        if not os.path.isfile(path):
            return False
        if os.path.getsize(path) < _LOG_MAX_BYTES:
            return False
        rotated = path + ".1"
        try:
            if os.path.isfile(rotated):
                os.remove(rotated)
        except OSError:
            pass
        os.replace(path, rotated)
        return True
    except OSError:
        return False


def _append_log_line(payload: dict):
    try:
        with _LOG_LOCK:
            global _LOG_FILE_HANDLE
            if _LOG_FILE_HANDLE is not None:
                try:
                    size_ok = (
                        os.path.isfile(_PYTHON_LOG_PATH)
                        and os.path.getsize(_PYTHON_LOG_PATH) >= _LOG_MAX_BYTES
                    )
                except OSError:
                    size_ok = False
                if size_ok:
                    _close_log_file()
            if _rotate_log_if_needed(_PYTHON_LOG_PATH):
                _close_log_file()
            fp = _get_log_file_handle()
            if fp is None:
                return
            fp.write(json.dumps(payload, ensure_ascii=False) + "\n")
    except (AttributeError, OSError, ValueError, TypeError):
        pass


def _log_event(level: str, source: str, message: str, **fields):
    payload = {
        "ts": datetime.now(timezone.utc).isoformat(),
        "level": level,
        "source": _redact_sensitive_text(source),
        "message": _redact_sensitive_text(message),
    }
    if fields:
        payload.update({str(key): _redact_log_value(value, key) for key, value in fields.items()})
    _append_log_line(payload)


_TIMEOUT_TYPE_NAMES = frozenset({"Timeout", "ConnectTimeout", "ReadTimeout"})
_NETWORK_TYPE_NAMES = frozenset({
    "ConnectionError", "ProxyError", "SSLError", "NewConnectionError", "MaxRetryError",
})


def _error_code_for_name(name) -> str:
    if not name:
        return "unknown"
    if name == "SsrfBlockedError":
        return "ssrf_blocked"
    if name == "CloudflareBlockedError":
        return "cloudflare_blocked"
    if name == "RateLimitedError":
        return "rate_limited"
    if name == "TooManyRedirects":
        return "too_many_redirects"
    if name == "ScraperNullResult":
        return "empty_result"
    if name == "ScraperError":
        return "scraper_error"
    if name in _TIMEOUT_TYPE_NAMES or "Timeout" in name:
        return "timeout"
    if name in _NETWORK_TYPE_NAMES:
        return "network"
    return "unknown"


def _error_code_for_message(message) -> str:
    text = str(message or "").lower()
    if ("cloudflare" in text or "captcha" in text
            or "cf-browser-verification" in text or "just a moment" in text):
        return "cloudflare_blocked"
    if ("429" in text or "rate limit" in text or "ratelimit" in text
            or "too many requests" in text):
        return "rate_limited"
    if "timeout" in text or "timed out" in text:
        return "timeout"
    return "unknown"


def _error_code_for_raw_error(raw_error) -> str:
    if isinstance(raw_error, dict):
        error_type = raw_error.get("type") or raw_error.get("errorType")
        if error_type:
            code = _error_code_for_name(error_type)
            if code != "unknown":
                return code
    return _error_code_for_message(raw_error)


def _error_code_for_exception(exc: Exception) -> str:
    code = getattr(exc, "error_code", None)
    if isinstance(code, str) and code:
        return code
    name_code = _error_code_for_name(type(exc).__name__)
    if name_code != "unknown":
        return name_code
    return _error_code_for_message(str(exc))


def _error_payload(exc: Exception, command: str | None = None, site: str | None = None):
    payload = {
        "error": _redact_sensitive_text(exc),
        "errorType": type(exc).__name__,
        "errorCode": _error_code_for_exception(exc),
    }
    retry_after = getattr(exc, "retry_after_seconds", None)
    if retry_after is not None:
        payload["retryAfterSeconds"] = retry_after
    if command:
        payload["command"] = command
    if site:
        payload["site"] = site
    return payload


def _extract_error_message(error_value):
    if error_value is None:
        return "scraper error"
    if isinstance(error_value, str):
        return _redact_sensitive_text(error_value)
    if isinstance(error_value, dict):
        message = error_value.get("message") or error_value.get("error")
        if message is not None:
            error_type = error_value.get("type") or error_value.get("errorType")
            if error_type:
                return _redact_sensitive_text(f"{error_type}: {message}")
            return _redact_sensitive_text(message)
        return _redact_sensitive_text(json.dumps(error_value, ensure_ascii=False))
    return _redact_sensitive_text(error_value)


def _normalize_bridge_result(result, command: str | None = None, site: str | None = None):
    if result is None:
        payload = {
            "ok": False,
            "error": "Scraper returned None (no data). The site may be down or the selector has changed.",
            "errorType": "ScraperNullResult",
            "errorCode": "empty_result",
        }
        if command:
            payload["command"] = command
        if site:
            payload["site"] = site
        return payload

    if not isinstance(result, dict):
        return result

    if result.get("ok") is False:
        cleaned = dict(result)
        if "error" in cleaned:
            cleaned["error"] = _extract_error_message(cleaned.get("error"))
        if "errorCode" not in cleaned:
            code = _error_code_for_name(cleaned.get("errorType"))
            if code == "unknown":
                code = _error_code_for_message(cleaned.get("error"))
            cleaned["errorCode"] = code
        return cleaned

    if "_error" not in result:
        return result

    if command == "download_image" or result.get("ok") is False:
        cleaned = dict(result)
        cleaned.pop("_error", None)
        if "error" not in cleaned:
            cleaned["error"] = _extract_error_message(result.get("_error"))
        if "errorCode" not in cleaned:
            cleaned["errorCode"] = _error_code_for_raw_error(result.get("_error"))
        cleaned["ok"] = False
        return cleaned

    mapped = _error_code_for_raw_error(result.get("_error"))
    payload = {
        "error": _extract_error_message(result.get("_error")),
        "errorType": "ScraperError",
        "errorCode": mapped if mapped != "unknown" else "scraper_error",
    }
    if command:
        payload["command"] = command
    if site:
        payload["site"] = site
    return payload


def _has_series_id(row: dict) -> bool:
    return bool(str(row.get("id") or row.get("mangaId") or "").strip())


def _coerce_catalog_rows(catalog):
    if catalog is None:
        return []
    if isinstance(catalog, list):
        return catalog
    if isinstance(catalog, dict) and not _is_error_result(catalog):
        for key in ("updated", "cards", "items", "catalog"):
            rows = catalog.get(key)
            if isinstance(rows, list):
                return rows
    return []


def _normalize_card_ids(row: dict) -> dict:
    if not isinstance(row, dict):
        return {}

    def first_text(keys, maximum: int) -> str:
        for key in keys:
            value = row.get(key)
            if value is None:
                continue
            text = str(value).strip()
            if text:
                return text[:maximum]
        return ""

    series_id = ""
    for key in ("id", "mangaId", "manga_id", "Id", "MangaId"):
        value = row.get(key)
        if value is None:
            continue
        candidate = str(value).strip()
        if candidate:
            series_id = candidate
            break
    if not series_id or len(series_id) > _MAX_CARD_IDENTIFIER_CHARS:
        return {}

    out = {"id": series_id, "mangaId": series_id}
    title = first_text(("title", "Title"), _MAX_CARD_TITLE_CHARS)
    image = first_text(("image", "imageUrl", "cover", "thumbnail"), _MAX_SOURCE_URL_CHARS)
    latest = first_text(("latestChapter", "latest_chapter", "chapter"), _MAX_CARD_LATEST_HINT_CHARS)
    if title:
        out["title"] = title
    if image:
        out["image"] = image
    if latest:
        out["latestChapter"] = latest
    return out


def _coerce_search_result(result, command: str, site: str):
    if isinstance(result, list):
        rows = []
        for row in result:
            if not isinstance(row, dict) or "_error" in row or not _has_series_id(row):
                continue
            normalized = _normalize_card_ids(row)
            if not normalized:
                continue
            rows.append(normalized)
            if len(rows) >= _MAX_CARDS_PER_PAYLOAD:
                break
        return rows
    if isinstance(result, dict):
        if "_error" in result or "error" in result:
            return _normalize_bridge_result(result, command=command, site=site)
        rows = _coerce_catalog_rows(result)
        if rows:
            return _coerce_search_result(rows, command, site)
        if _has_series_id(result):
            normalized = _normalize_card_ids(result)
            return [normalized] if normalized else []
        return []
    return []


def _clone_records(rows):
    """Shallow-copy flat card/chapter dictionaries without recursive deepcopy overhead."""
    return [dict(item) if isinstance(item, dict) else item for item in rows]


def _emit_bridge_json(result):
    try:
        if _orjson is not None:
            sys.stdout.write(_orjson.dumps(result, default=str).decode("utf-8") + "\n")
        else:
            print(json.dumps(result, ensure_ascii=False, default=str))
    except (TypeError, ValueError) as ex:
        fallback = _error_payload(ex, command="serialize")
        print(json.dumps(fallback, ensure_ascii=False))
    sys.stdout.flush()


def _is_error_result(result):
    if not isinstance(result, dict):
        return False
    if result.get("ok") is True:
        return False
    if result.get("ok") is False:
        return True
    err = result.get("error")
    if err is not None and str(err).strip():
        return True
    nested = result.get("_error")
    if nested is not None and nested != "" and nested != {}:
        return True
    return False


def _is_empty_result(result):
    if result is None:
        return True
    if isinstance(result, (list, tuple, set, str, bytes)):
        return len(result) == 0
    if isinstance(result, dict):
        if not result:
            return True
        if "error" in result or result.get("ok") is False:
            return False
        if "updated" in result or "popular" in result:
            return len(result.get("updated") or []) + len(result.get("popular") or []) == 0
        if "cards" in result:
            return len(result.get("cards") or []) == 0
        if "_error" in result and len(result) == 1:
            return True
    return False


def _close_scraper_instance(scraper):
    if scraper is None:
        return

    for attr in ("session", "cf_session"):
        session_obj = getattr(scraper, attr, None)
        close_fn = getattr(session_obj, "close", None)
        if callable(close_fn):
            try:
                close_fn()
            except Exception:
                pass

    close_fn = getattr(scraper, "close", None)
    if callable(close_fn):
        try:
            close_fn()
        except Exception:
            pass


def _close_all_scrapers():
    with _CACHE_LOCK:
        instances = list(_SCRAPER_CACHE.values())
        _SCRAPER_CACHE.clear()
    for scraper in instances:
        _close_scraper_instance(scraper)


atexit.register(_close_all_scrapers)
atexit.register(_close_log_file)


def _refresh_scraper_registry():
    refresh = getattr(scrapers, "refresh_registry", None)
    if callable(refresh):
        return refresh()
    return scrapers.get_available_scrapers()


def _sync_scraper_cache_with_registry(force: bool = False):
    global _SCRAPER_REGISTRY_SIGNATURE, _SCRAPER_REGISTRY_LAST_CHECK

    build_signature = getattr(scrapers, "_build_registry_signature", None)
    if not callable(build_signature):
        return

    now = time.monotonic()
    if (
        not force
        and _SCRAPER_REGISTRY_LAST_CHECK > 0
        and (now - _SCRAPER_REGISTRY_LAST_CHECK) < _SCRAPER_REGISTRY_CHECK_INTERVAL_SECONDS
    ):
        return

    _SCRAPER_REGISTRY_LAST_CHECK = now
    signature = build_signature()
    with _CACHE_LOCK:
        if _SCRAPER_REGISTRY_SIGNATURE is not None and signature != _SCRAPER_REGISTRY_SIGNATURE:
            instances = list(_SCRAPER_CACHE.values())
            _SCRAPER_CACHE.clear()
            _SCRAPER_REGISTRY_SIGNATURE = signature
        else:
            _SCRAPER_REGISTRY_SIGNATURE = signature
            instances = []
    for scraper in instances:
        _close_scraper_instance(scraper)


def _touch_scraper_cache_key(site_key: str):
    with _CACHE_LOCK:
        scraper = _SCRAPER_CACHE.pop(site_key, None)
        if scraper is not None:
            _SCRAPER_CACHE[site_key] = scraper


def _evict_scraper_cache_if_needed():
    to_close = []
    with _CACHE_LOCK:
        while len(_SCRAPER_CACHE) > _SCRAPER_CACHE_MAX_ENTRIES:
            try:
                _, scraper = _SCRAPER_CACHE.popitem(last=False)
            except KeyError:
                break
            to_close.append(scraper)
    for scraper in to_close:
        _close_scraper_instance(scraper)


def _get_scraper_use_lock(site_key: str):
    with _SCRAPER_USE_LOCKS_GUARD:
        lock = _SCRAPER_USE_LOCKS.get(site_key)
        if lock is None:
            lock = threading.RLock()
            _SCRAPER_USE_LOCKS[site_key] = lock
        return lock


def _clearance_referer(scraper) -> str:
    base = str(
        getattr(scraper, "base_url", "")
        or getattr(scraper, "domain", "")
        or getattr(scraper, "BASE_URL", "")
        or ""
    ).strip()
    if not base.startswith(("http://", "https://")):
        return ""
    return base if base.endswith("/") else base + "/"


def _install_clearance_hook(session) -> None:
    if getattr(session, "_nf10_cf_hook", False):
        return

    def _reject_cloudflare_response(response, *_args, **_kwargs):
        from scrapers._cf import is_cloudflare_block
        from scrapers._errors import CloudflareBlockedError

        if is_cloudflare_block(response):
            raise CloudflareBlockedError("Cloudflare blocked request")
        return response

    session.hooks.setdefault("response", []).append(_reject_cloudflare_response)
    session._nf10_cf_hook = True


def _refresh_scraper_clearance(scraper) -> None:
    """Cached scrapers keep the session created at startup. Reload clearance before use."""
    import requests

    session = getattr(scraper, "session", None)
    if not isinstance(session, requests.Session):
        return
    site_tag = str(getattr(scraper, "site_tag", "") or getattr(scraper, "SITE_TAG", "") or "").strip().lower()
    referer = _clearance_referer(scraper)
    if not site_tag or not referer:
        return
    try:
        from scrapers._cf import refresh_saved_cookies

        refresh_saved_cookies(session, site_tag, referer)
        _install_clearance_hook(session)
    except Exception as exc:
        _log_event(
            "WARN",
            "bridge.clearance",
            "Could not reload saved Cloudflare clearance",
            site=site_tag,
            error=type(exc).__name__,
        )


def _raise_for_blocked_empty(result):
    if blocked_empty_result(result):
        raise CloudflareBlockedError("Cloudflare blocked request")
    return result


def _get_scraper(site: str):
    clear_cloudflare_block_seen()
    _sync_scraper_cache_with_registry(force=False)
    site_key = str(site or "").strip().lower()
    with _CACHE_LOCK:
        scraper = _SCRAPER_CACHE.get(site_key)
    if scraper is not None:
        _touch_scraper_cache_key(site_key)
        _refresh_scraper_clearance(scraper)
        return scraper
    try:
        scraper_class_or_instance = scrapers.get_scraper(site_key)
    except ValueError as exc:
        if "Unknown scraper adapter" not in str(exc):
            raise
        _refresh_scraper_registry()
        _close_all_scrapers()
        _sync_scraper_cache_with_registry(force=True)
        scraper_class_or_instance = scrapers.get_scraper(site_key)
    scraper = scraper_class_or_instance
    duplicate = None
    with _CACHE_LOCK:
        existing = _SCRAPER_CACHE.get(site_key)
        if existing is not None:
            if existing is not scraper:
                duplicate = scraper
            scraper = existing
            _SCRAPER_CACHE.pop(site_key, None)
            _SCRAPER_CACHE[site_key] = scraper
        else:
            _SCRAPER_CACHE[site_key] = scraper
    if duplicate is not None:
        _close_scraper_instance(duplicate)
    _evict_scraper_cache_if_needed()
    _refresh_scraper_clearance(scraper)
    return scraper


def _normalize_search_query(query: str | None):
    value = " ".join(str(query or "").strip().lower().split())
    if not value:
        return ""

    compact = "".join(ch if ch.isalnum() else " " for ch in value)
    return " ".join(compact.split())


_CGNAT_NETWORK = ipaddress.ip_network("100.64.0.0/10")


def _is_blocked_ip(address: ipaddress.IPv4Address | ipaddress.IPv6Address) -> bool:
    mapped = getattr(address, "ipv4_mapped", None)
    if mapped is not None:
        address = mapped
    if (
        address.is_loopback
        or address.is_link_local
        or address.is_multicast
        or address.is_private
        or address.is_reserved
    ):
        return True
    if isinstance(address, ipaddress.IPv4Address) and address in _CGNAT_NETWORK:
        return True
    return False


def _resolve_host_ips(hostname: str):
    try:
        infos = socket.getaddrinfo(hostname, None, type=socket.SOCK_STREAM)
    except OSError:
        return []

    addresses = []
    for info in infos:
        try:
            addresses.append(ipaddress.ip_address(info[4][0]))
        except ValueError:
            continue
    return addresses


def _is_refresh_requested(args) -> bool:
    return bool(getattr(args, "refresh", False))


def _get_ttl_cache(cache: dict, key: str, ttl: float):
    with _CACHE_LOCK:
        cached = cache.get(key)
        if cached is None:
            return None
        now = time.monotonic()
        ts, payload = cached
        if now - ts > ttl:
            cache.pop(key, None)
            return None
        move_to_end = getattr(cache, "move_to_end", None)
        if callable(move_to_end):
            move_to_end(key)
        return payload


def _set_ttl_cache(cache: dict, key: str, payload, ttl: float, max_entries: int):
    with _CACHE_LOCK:
        now = time.monotonic()
        cache[key] = (now, payload)
        move_to_end = getattr(cache, "move_to_end", None)
        popitem = getattr(cache, "popitem", None)
        if callable(move_to_end) and callable(popitem):
            move_to_end(key)
            if len(cache) > max_entries:
                for old_key, (ts, _) in list(cache.items()):
                    if now - ts > ttl:
                        cache.pop(old_key, None)
            while len(cache) > max_entries:
                popitem(last=False)
            return

        stale_keys = [k for k, (ts, _) in cache.items() if now - ts > ttl]
        for stale in stale_keys:
            cache.pop(stale, None)
        overflow = len(cache) - max_entries
        if overflow > 0:
            for old_key, _ in sorted(cache.items(), key=lambda item: item[1][0])[:overflow]:
                cache.pop(old_key, None)


def _get_cached_search(search_key: str):
    cached = _get_ttl_cache(_SEARCH_CACHE, search_key, _SEARCH_CACHE_TTL_SECONDS)
    if cached is None:
        return None
    if isinstance(cached, list):
        return _clone_records(cached)
    return cached


def _set_cached_search(search_key: str, payload):
    _set_ttl_cache(
        _SEARCH_CACHE,
        search_key,
        payload,
        _SEARCH_CACHE_TTL_SECONDS,
        _SEARCH_CACHE_MAX_ENTRIES,
    )


def cmd_search_manga(args):
    site = str(args.site or "").strip().lower()
    query = str(args.query or "")
    normalized_query = _normalize_search_query(query)
    if not normalized_query:
        return []

    search_key = f"{site}|{normalized_query}"
    cached = None if _is_refresh_requested(args) else _get_cached_search(search_key)
    if cached is not None:
        return cached

    s = _get_scraper(site)
    result = _coerce_search_result(
        _raise_for_blocked_empty(s.search_manga(query.strip())),
        "search_manga",
        site,
    )
    if isinstance(result, dict) and _is_error_result(result):
        return result

    if not _is_empty_result(result):
        _set_cached_search(
            search_key,
            _clone_records(result) if isinstance(result, list) else result,
        )
    return result


def _home_payload_has_cards(result) -> bool:
    if not isinstance(result, dict):
        return False
    for key in ("updated", "popular", "featured"):
        rows = result.get(key)
        if not isinstance(rows, list):
            continue
        for item in rows:
            if isinstance(item, dict) and str(item.get("id") or item.get("mangaId") or "").strip():
                return True
    return False


def _finish_home_page_sections(site: str, result):
    result = _normalize_bridge_result(
        result,
        command="get_home_page_sections",
        site=site,
    )
    if isinstance(result, dict) and not _is_error_result(result):
        safe = {
            key: [normalized for item in rows[:_MAX_CARDS_PER_PAYLOAD] if isinstance(item, dict)
                  if (normalized := _normalize_card_ids(item))][:_MAX_CARDS_PER_PAYLOAD]
            for key in ("updated", "popular", "featured")
            if isinstance((rows := result.get(key)), list)
        }
        if safe.get("updated") or safe.get("popular") or safe.get("featured"):
            _set_ttl_cache(
                _HOME_CACHE,
                site,
                {k: _clone_records(v) for k, v in safe.items()},
                _HOME_CACHE_TTL_SECONDS,
                _HOME_CACHE_MAX_ENTRIES,
            )
        return safe
    return result


def _captured_home_sections(scraper):
    parser = getattr(scraper, "parse_captured_home", None)
    if not callable(parser):
        return None
    try:
        parsed = parser()
    except Exception:
        return None
    if not _home_payload_has_cards(parsed):
        return None
    return parsed


def cmd_get_home_page_sections(args):
    site = str(args.site or "").strip().lower()
    s = _get_scraper(site)
    captured = _captured_home_sections(s)
    if captured is not None:
        return _finish_home_page_sections(site, captured)

    cache_key = site
    cached = None if _is_refresh_requested(args) else _get_ttl_cache(_HOME_CACHE, cache_key, _HOME_CACHE_TTL_SECONDS)
    if cached is not None:
        if isinstance(cached, dict):
            return {
                k: ([dict(item) if isinstance(item, dict) else item for item in v] if isinstance(v, list) else v)
                for k, v in cached.items()
            }
        return cached

    return _finish_home_page_sections(site, _raise_for_blocked_empty(s.get_home_page_sections()))


def cmd_get_series_catalog(args):
    site = str(args.site or "").strip().lower()
    s = _get_scraper(site)
    if hasattr(s, "get_series_catalog"):
        catalog = _raise_for_blocked_empty(s.get_series_catalog())
        if isinstance(catalog, dict) and _is_error_result(catalog):
            return _normalize_bridge_result(catalog, command="get_series_catalog", site=site)
        return _coerce_search_result(_coerce_catalog_rows(catalog), "get_series_catalog", site)

    home = _raise_for_blocked_empty(s.get_home_page_sections())
    normalized = _normalize_bridge_result(home, command="get_home_page_sections", site=site)
    if isinstance(normalized, dict) and _is_error_result(normalized):
        return normalized
    if isinstance(normalized, dict):
        return _coerce_search_result(normalized.get("updated", []), "get_series_catalog", site)
    return []


def cmd_get_latest_batch(args):
    site = str(args.site or "").strip().lower()
    s = _get_scraper(site)
    offset = max(0, int(args.offset or 0))
    limit = max(1, min(int(args.limit or 30), 200))

    if hasattr(s, "get_latest_batch"):
        result = _normalize_bridge_result(
            _raise_for_blocked_empty(s.get_latest_batch(offset, limit)),
            command="get_latest_batch",
            site=site,
        )
        if isinstance(result, dict) and _is_error_result(result):
            return result
        if not isinstance(result, dict):
            return {"cards": [], "hasMore": False, "nextOffset": offset}
        raw_cards = result.get("cards")
        cards = (
            [normalized for item in raw_cards[:limit] if isinstance(item, dict)
             if (normalized := _normalize_card_ids(item))]
            if isinstance(raw_cards, list)
            else []
        )
        try:
            next_offset = int(result.get("nextOffset", result.get("next_offset", offset + len(cards))))
        except (TypeError, ValueError):
            next_offset = offset + len(cards)
        if next_offset < offset or next_offset > 100_000:
            next_offset = offset + len(cards)
        return {
            "cards": cards,
            "hasMore": bool(result.get("hasMore", result.get("has_more", False))) and next_offset > offset,
            "nextOffset": next_offset,
        }

    if hasattr(s, "get_series_catalog"):
        catalog = _raise_for_blocked_empty(s.get_series_catalog()) or []
        if isinstance(catalog, dict) and _is_error_result(catalog):
            return _normalize_bridge_result(catalog, command="get_series_catalog", site=site)
        catalog = _coerce_catalog_rows(catalog)
    else:
        home = _raise_for_blocked_empty(s.get_home_page_sections())
        normalized = _normalize_bridge_result(home, command="get_home_page_sections", site=site)
        if isinstance(normalized, dict) and _is_error_result(normalized):
            return normalized
        catalog = (normalized or {}).get("updated", []) if isinstance(normalized, dict) else []

    safe_catalog = [
        normalized
        for item in catalog[:200]
        if isinstance(item, dict)
        if (normalized := _normalize_card_ids(item))
    ][:200]
    cards = safe_catalog[offset:offset + limit]
    next_offset = offset + len(cards)
    return {
        "cards": cards,
        "hasMore": next_offset < len(safe_catalog),
        "nextOffset": next_offset,
    }


def cmd_get_series_comments(args):
    site = str(args.site or "").strip().lower()
    manga_id = str(args.manga_id or "").strip()
    _reject_blocked_url_identifier(manga_id, "manga_id")
    offset = max(0, int(getattr(args, "offset", 0) or 0))
    limit = min(30, max(1, int(getattr(args, "limit", 30) or 30)))
    scraper = _get_scraper(site)
    reader = getattr(scraper, "get_series_comments", None)
    if not callable(reader):
        return {"supported": False, "comments": [], "has_more": False}
    result = _normalize_bridge_result(
        _raise_for_blocked_empty(reader(manga_id, offset=offset, limit=limit)),
        command="get_series_comments",
        site=site,
    )
    if not isinstance(result, dict) or _is_error_result(result):
        return result
    comments = []
    for item in (result.get("comments") or [])[:120]:
        if not isinstance(item, dict):
            continue
        key = str(item.get("key") or "").strip()[:80]
        text = str(item.get("text") or "").strip()[:500]
        if not key or not text:
            continue
        try:
            likes = min(1_000_000, max(0, int(item.get("likes") or 0)))
        except (TypeError, ValueError):
            likes = 0
        comments.append({
            "key": key,
            "parent_key": str(item.get("parent_key") or "").strip()[:80],
            "author": str(item.get("author") or "Reader").strip()[:80] or "Reader",
            "text": text,
            "likes": likes,
        })
    return {
        "supported": bool(result.get("supported")),
        "has_more": bool(result.get("has_more")),
        "comments": comments,
    }


def cmd_get_manga_details(args):
    site = str(args.site or "").strip().lower()
    manga_id = str(args.manga_id or "").strip()
    _reject_blocked_url_identifier(manga_id, "manga_id")
    cache_key = f"{site}|{manga_id}"
    cached = None if _is_refresh_requested(args) else _get_ttl_cache(
        _DETAILS_CACHE, cache_key, _DETAILS_CACHE_TTL_SECONDS)
    if cached is not None:
        return dict(cached) if isinstance(cached, dict) else cached

    s = _get_scraper(site)
    result = _normalize_bridge_result(
        s.get_manga_details(manga_id),
        command="get_manga_details",
        site=site,
    )
    if isinstance(result, dict) and not _is_error_result(result):
        image = result.get("image") or result.get("imageUrl") or result.get("cover")
        origin = getattr(s, "domain", None) or getattr(s, "BASE_URL", None)
        if image and origin and not str(image).lower().startswith(("http://", "https://", "data:")):
            result["image"] = urljoin(str(origin).rstrip("/") + "/", str(image).strip())
        normalized_id = next(
            (
                str(result.get(key) or "").strip()[:_MAX_CARD_IDENTIFIER_CHARS]
                for key in ("id", "mangaId", "manga_id")
                if str(result.get(key) or "").strip()
            ),
            manga_id[:_MAX_CARD_IDENTIFIER_CHARS],
        )
        result = {
            "id": normalized_id,
            "title": str(result.get("title") or "").strip()[:_MAX_CARD_TITLE_CHARS],
            "description": str(result.get("description") or "").strip()[:_MAX_DETAILS_DESCRIPTION_CHARS],
            "image": str(
                result.get("image")
                or result.get("imageUrl")
                or result.get("cover")
                or result.get("thumbnail")
                or ""
            ).strip()[:_MAX_SOURCE_URL_CHARS],
        }
    if isinstance(result, dict) and not _is_error_result(result) and (result.get("title") or result.get("image")):
        _set_ttl_cache(
            _DETAILS_CACHE,
            cache_key,
            dict(result),
            _DETAILS_CACHE_TTL_SECONDS,
            _DETAILS_CACHE_MAX_ENTRIES,
        )
    return result


def cmd_get_chapters(args):
    site = str(args.site or "").strip().lower()
    manga_id = str(args.manga_id or "").strip()
    _reject_blocked_url_identifier(manga_id, "manga_id")
    cache_key = f"{site}|{manga_id}"
    cached = None if _is_refresh_requested(args) else _get_ttl_cache(
        _CHAPTERS_CACHE, cache_key, _CHAPTERS_CACHE_TTL_SECONDS)
    if cached is not None and isinstance(cached, list):
        return _clone_records(cached)

    s = _get_scraper(site)
    chapters = s.get_chapters(manga_id)
    normalized = _normalize_bridge_result(chapters, command="get_chapters", site=site)
    if isinstance(normalized, dict) and _is_error_result(normalized):
        return normalized
    if not isinstance(normalized, list):
        return []
    cleaned = []
    for item in normalized[:_MAX_CHAPTERS_PER_PAYLOAD * 2]:
        if not isinstance(item, dict):
            continue
        cid = item.get("id")
        if cid is None or str(cid).strip() == "":
            continue
        name = item.get("name")
        if name is None:
            name = item.get("title")
        chapter_id = str(cid).strip()[:_MAX_CARD_IDENTIFIER_CHARS]
        if not chapter_id:
            continue
        cleaned.append({
            "id": chapter_id,
            "name": (str(name).strip() if name is not None else f"Chapter {chapter_id}")[:_MAX_CARD_TITLE_CHARS],
        })
        if len(cleaned) >= _MAX_CHAPTERS_PER_PAYLOAD:
            break
    if cleaned:
        _set_ttl_cache(
            _CHAPTERS_CACHE,
            cache_key,
            _clone_records(cleaned),
            _CHAPTERS_CACHE_TTL_SECONDS,
            _CHAPTERS_CACHE_MAX_ENTRIES,
        )
    return cleaned


_EPISODE_VARIANT_ID_RE = re.compile(r"^[a-z][a-z0-9_-]{0,31}$")


def _clean_chapter_rows(rows, maximum: int = _MAX_CHAPTERS_PER_PAYLOAD):
    if not isinstance(rows, list):
        return []
    cleaned = []
    seen = set()
    for item in rows[:maximum * 2]:
        if not isinstance(item, dict):
            continue
        cid = item.get("id")
        if cid is None:
            cid = item.get("chapterId") or item.get("chapter_id")
        cid = str(cid or "").strip()[:_MAX_CARD_IDENTIFIER_CHARS]
        if not cid or cid in seen:
            continue
        seen.add(cid)
        name = item.get("name")
        if name is None:
            name = item.get("title")
        cleaned.append({
            "id": cid,
            "name": (
                str(name).strip()
                if name is not None and str(name).strip()
                else f"Chapter {cid}"
            )[:_MAX_CARD_TITLE_CHARS],
        })
        if len(cleaned) >= maximum:
            break
    return cleaned


def _episode_variant_label(variant_id: str, raw_label=None) -> str:
    label = str(raw_label or "").strip()
    if label:
        return label[:48]
    if variant_id == "sub":
        return "Sub"
    if variant_id == "dub":
        return "Dub"
    if variant_id == "default":
        return "Default"
    return variant_id.title()


def _clone_episode_variant_payload(payload):
    return {
        "defaultVariant": str(payload.get("defaultVariant") or "default"),
        "servers": [dict(server) for server in payload.get("servers") or [] if isinstance(server, dict)],
        "variants": [
            {
                "id": str(variant.get("id") or ""),
                "label": str(variant.get("label") or ""),
                "episodes": [dict(episode) for episode in variant.get("episodes") or [] if isinstance(episode, dict)],
            }
            for variant in payload.get("variants") or []
            if isinstance(variant, dict)
        ],
    }


def _normalize_episode_variant_payload(payload):
    if not isinstance(payload, dict):
        return None
    raw_variants = payload.get("variants")
    if not isinstance(raw_variants, list):
        return None

    variants = []
    seen_ids = set()
    for raw_variant in raw_variants[:_MAX_EPISODE_VARIANTS_PER_PAYLOAD]:
        if not isinstance(raw_variant, dict):
            continue
        variant_id = str(raw_variant.get("id") or "").strip().lower()
        if not _EPISODE_VARIANT_ID_RE.fullmatch(variant_id) or variant_id in seen_ids:
            continue
        episodes = _clean_chapter_rows(
            raw_variant.get("episodes")
            if "episodes" in raw_variant
            else raw_variant.get("chapters"),
            _MAX_EPISODES_PER_VARIANT,
        )
        if not episodes:
            continue
        seen_ids.add(variant_id)
        variants.append({
            "id": variant_id,
            "label": _episode_variant_label(variant_id, raw_variant.get("label")),
            "episodes": episodes,
        })

    if not variants:
        return None
    servers = []
    seen_server_ids = set()
    for raw_server in payload.get("servers") or []:
        if not isinstance(raw_server, dict) or len(servers) >= 8:
            continue
        server_id = str(raw_server.get("id") or "").strip().lower()
        label = str(raw_server.get("label") or "").strip()
        host = str(raw_server.get("host") or "").strip().lower().rstrip(".")
        if (not _EPISODE_VARIANT_ID_RE.fullmatch(server_id)
                or server_id in seen_server_ids
                or not label or len(label) > 64
                or not re.fullmatch(r"[a-z0-9.-]{1,253}", host)):
            continue
        seen_server_ids.add(server_id)
        servers.append({"id": server_id, "label": label, "host": host})
    default_variant = str(
        payload.get("defaultVariant") or payload.get("default_variant") or ""
    ).strip().lower()
    known_ids = {variant["id"] for variant in variants}
    if default_variant not in known_ids:
        default_variant = variants[0]["id"]
    return {"defaultVariant": default_variant, "variants": variants, "servers": servers}


def _default_episode_variant_payload(chapters):
    rows = _clean_chapter_rows(chapters)
    return {
        "defaultVariant": "default",
        "variants": (
            [{"id": "default", "label": "Default", "episodes": rows}]
            if rows
            else []
        ),
    }


def cmd_get_episode_variants(args):
    site = str(args.site or "").strip().lower()
    manga_id = str(args.manga_id or "").strip()
    _reject_blocked_url_identifier(manga_id, "manga_id")
    cache_key = f"{site}|{manga_id}"
    cached = _get_ttl_cache(
        _EPISODE_VARIANTS_CACHE,
        cache_key,
        _EPISODE_VARIANTS_CACHE_TTL_SECONDS,
    )
    if isinstance(cached, dict):
        if _is_refresh_requested(args):
            cached = None
        else:
            return _clone_episode_variant_payload(cached)

    scraper = _get_scraper(site)
    capability = getattr(scraper, "get_episode_variants", None)
    if callable(capability):
        raw = _normalize_bridge_result(
            capability(manga_id),
            command="get_episode_variants",
            site=site,
        )
        if isinstance(raw, dict) and _is_error_result(raw):
            return raw
        normalized = _normalize_episode_variant_payload(raw)
        if normalized is not None:
            _set_ttl_cache(
                _EPISODE_VARIANTS_CACHE,
                cache_key,
                normalized,
                _EPISODE_VARIANTS_CACHE_TTL_SECONDS,
                _EPISODE_VARIANTS_CACHE_MAX_ENTRIES,
            )
            return _clone_episode_variant_payload(normalized)

    chapters = cmd_get_chapters(argparse.Namespace(site=site, manga_id=manga_id, refresh=_is_refresh_requested(args)))
    if isinstance(chapters, dict) and _is_error_result(chapters):
        return chapters
    normalized = _default_episode_variant_payload(chapters)
    if not normalized.get("variants"):
        return _clone_episode_variant_payload(normalized)
    _set_ttl_cache(
        _EPISODE_VARIANTS_CACHE,
        cache_key,
        normalized,
        _EPISODE_VARIANTS_CACHE_TTL_SECONDS,
        _EPISODE_VARIANTS_CACHE_MAX_ENTRIES,
    )
    return _clone_episode_variant_payload(normalized)


def _chapter_sort_score(chapter_id, chapter_name):
    if chapter_id is not None:
        try:
            return float(str(chapter_id).strip())
        except (TypeError, ValueError):
            pass

    name = str(chapter_name or "")
    match = _CHAPTER_NUM_RE.search(name)
    if match:
        try:
            return float(match.group(1))
        except ValueError:
            pass
    return -1.0


def _normalize_chapter_label(label):
    text = str(label or "").strip()
    if not text:
        return "No chapters"
    lowered = text.lower()
    if lowered in {"no chapters", "chapter data unavailable"}:
        return text
    text = _MULTI_WHITESPACE_RE.sub(" ", text)
    text = _REPEATED_CHAPTER_PREFIX_RE.sub("Chapter ", text)
    if len(text) > 96:
        text = text[:93].rstrip() + "..."
    return text


def _pick_latest_chapter_label(chapters):
    if not chapters:
        return "No chapters"
    if isinstance(chapters, dict):
        if _is_error_result(chapters):
            return "Chapter data unavailable"
        return "No chapters"

    best_name = None
    best_score = float("-inf")
    for chapter in chapters:
        if not isinstance(chapter, dict):
            continue
        chapter_id = chapter.get("id")
        chapter_name = chapter.get("name") or f"Chapter {chapter_id or ''}"
        score = _chapter_sort_score(chapter_id, chapter_name)
        if best_name is None or score > best_score:
            best_name = str(chapter_name).strip() or "No chapters"
            best_score = score
    return _normalize_chapter_label(best_name or "No chapters")


def _resolve_latest_chapter_label(scraper, manga_id, *, scraper_lock=None):
    if scraper_lock is not None:
        with scraper_lock:
            return _resolve_latest_chapter_label_impl(scraper, manga_id)
    return _resolve_latest_chapter_label_impl(scraper, manga_id)


def _resolve_latest_chapter_label_impl(scraper, manga_id):
    if hasattr(scraper, "get_latest_chapter_label"):
        result = scraper.get_latest_chapter_label(manga_id)
        if isinstance(result, str) and result.strip():
            return result.strip()

    for attr in ("get_latest_chapter", "get_newest_chapter"):
        if hasattr(scraper, attr):
            try:
                latest = getattr(scraper, attr)(manga_id)
                if isinstance(latest, dict):
                    name = latest.get("name") or latest.get("title")
                    if isinstance(name, str) and name.strip():
                        return name.strip()
                elif isinstance(latest, str) and latest.strip():
                    return latest.strip()
            except Exception:
                pass

    chapters = scraper.get_chapters(manga_id)
    normalized = _normalize_bridge_result(
        chapters,
        command="get_chapters",
        site=getattr(scraper, "site", None),
    )
    if isinstance(normalized, dict) and _is_error_result(normalized):
        return "Chapter data unavailable"
    if isinstance(normalized, list):
        return _pick_latest_chapter_label(normalized)
    return "Chapter data unavailable"


def cmd_get_latest_chapter_labels(args):
    site = str(args.site or "").strip().lower()
    s = _get_scraper(site)
    scraper_lock = _get_scraper_use_lock(site)
    raw_ids = getattr(args, "manga_ids", None) or []
    if isinstance(raw_ids, str):
        raw_ids = [raw_ids]
    if len(raw_ids) > _MAX_LATEST_LABEL_IDS:
        raise ValueError("manga_ids exceeds item limit")

    manga_keys = []
    for manga_id in raw_ids[:_MAX_LATEST_LABEL_IDS]:
        manga_key = str(manga_id or "").strip()
        if manga_key:
            manga_keys.append(manga_key)

    labels = {}
    if not manga_keys:
        return {"labels": labels}

    for manga_key in manga_keys:
        try:
            _reject_blocked_url_identifier(manga_key, "manga_id")
            labels[manga_key] = _normalize_chapter_label(
                _resolve_latest_chapter_label(s, manga_key, scraper_lock=scraper_lock)
            )
        except Exception:
            labels[manga_key] = "Chapter data unavailable"
    return {"labels": labels}


def _clean_chapter_details_payload(payload: dict) -> dict:
    from scrapers._http import normalize_chapter_page_urls

    cleaned = {}
    for output_key, source_keys, maximum in (
        ("id", ("id", "chapterId", "chapter_id"), _MAX_CARD_IDENTIFIER_CHARS),
        ("mangaId", ("mangaId", "manga_id"), _MAX_CARD_IDENTIFIER_CHARS),
        ("mediaKind", ("mediaKind", "media_kind"), 32),
        ("streamPageUrl", ("streamPageUrl", "stream_page_url"), _MAX_SOURCE_URL_CHARS),
        ("embedUrl", ("embedUrl", "embed_url"), _MAX_SOURCE_URL_CHARS),
        ("streamUrl", ("streamUrl", "stream_url"), _MAX_SOURCE_URL_CHARS),
        ("streamReferer", ("streamReferer", "stream_referer"), _MAX_SOURCE_URL_CHARS),
        ("subtitleLanguage", ("subtitleLanguage", "subtitle_language"), 64),
    ):
        for source_key in source_keys:
            value = payload.get(source_key)
            if value is None:
                continue
            text = str(value).strip()
            if text:
                cleaned[output_key] = text[:maximum]
                break

    pages = payload.get("pages") or []
    if isinstance(pages, list):
        bounded_pages = []
        for page in pages[:_MAX_CHAPTER_PAGES_PER_PAYLOAD * 2]:
            value = str(page or "").strip()
            if not value or len(value) > _MAX_SOURCE_URL_CHARS:
                continue
            bounded_pages.append(value)
            if len(bounded_pages) >= _MAX_CHAPTER_PAGES_PER_PAYLOAD:
                break
        cleaned["pages"] = normalize_chapter_page_urls(bounded_pages)
    else:
        cleaned["pages"] = []

    prose = payload.get("text", payload.get("body"))
    if isinstance(prose, str):
        prose = prose.strip()
        if prose:
            cleaned["text"] = prose[:500_000]

    has_subtitles = payload.get("hasSubtitles", payload.get("has_subtitles"))
    if isinstance(has_subtitles, bool):
        cleaned["hasSubtitles"] = has_subtitles
    if cleaned.get("hasSubtitles") and not cleaned.get("subtitleLanguage"):
        cleaned["subtitleLanguage"] = "en"

    raw_subtitles = payload.get("subtitles")
    if not isinstance(raw_subtitles, list) or not raw_subtitles:
        for fallback_key in ("subtitleTracks", "subtitle_tracks"):
            candidate = payload.get(fallback_key)
            if isinstance(candidate, list) and candidate:
                raw_subtitles = candidate
                break
    if isinstance(raw_subtitles, list):
        subtitles = []
        for track in raw_subtitles:
            if not isinstance(track, dict):
                continue
            url = ""
            for source_key in ("url", "file", "src"):
                value = str(track.get(source_key) or "").strip()
                if value:
                    url = value[:_MAX_SOURCE_URL_CHARS]
                    break
            if not url:
                continue
            subtitles.append({
                "url": url,
                "language": str(track.get("lang") or track.get("language") or "").strip()[:128],
                "label": str(track.get("label") or track.get("name") or "").strip()[:128],
                "default": track.get("default") is True,
            })
            if len(subtitles) >= 16:
                break
        if subtitles:
            cleaned["subtitles"] = subtitles
    return cleaned


def cmd_get_chapter_details(args):
    site = str(args.site or "").strip().lower()
    _reject_blocked_url_identifier(args.manga_id, "manga_id")
    _reject_blocked_url_identifier(args.chapter_id, "chapter_id")
    s = _get_scraper(site)
    payload = _normalize_bridge_result(
        s.get_chapter_details(args.manga_id, args.chapter_id) or {},
        command="get_chapter_details",
        site=site,
    )
    if isinstance(payload, dict) and _is_error_result(payload):
        return payload
    if not isinstance(payload, dict):
        return {}
    cleaned = _clean_chapter_details_payload(payload)
    if (
        cleaned.get("mediaKind") == "video"
        and not str(cleaned.get("streamUrl") or "").strip()
        and not str(cleaned.get("embedUrl") or "").strip()
        and not cleaned.get("pages")
    ):
        return {
            "error": f"PlaybackUnavailable: {site} did not provide a playable source for this episode.",
            "errorType": "ScraperError",
            "errorCode": "scraper_error",
            "command": "get_chapter_details",
            "site": site,
        }
    return cleaned


def list_sources():
    sources = _refresh_scraper_registry()
    with _CACHE_LOCK:
        _SEARCH_CACHE.clear()
        _HOME_CACHE.clear()
        _DETAILS_CACHE.clear()
        _CHAPTERS_CACHE.clear()
        _EPISODE_VARIANTS_CACHE.clear()
    return sources[:_MAX_SOURCES_PER_PAYLOAD]


def cmd_list_sources(args):
    return {"sources": list_sources()}


_BLOCKED_HOSTNAMES = frozenset({
    "localhost", "0.0.0.0", "[::1]", "::1",
    "0", "127.0.0.1",
})

_SSRF_VALIDATION_MSG = "internal or invalid host blocked"


def _parse_literal_ip(hostname: str):
    try:
        return ipaddress.ip_address(hostname)
    except ValueError:
        pass

    lowered = hostname.lower()
    if lowered.startswith("0x"):
        try:
            value = int(lowered, 16)
            if 0 <= value <= 0xFFFFFFFF:
                return ipaddress.IPv4Address(value)
        except ValueError:
            pass
        return None

    if hostname.isdigit():
        try:
            value = int(hostname)
            if 0 <= value <= 0xFFFFFFFF:
                return ipaddress.IPv4Address(value)
        except ValueError:
            pass
    return None


def _validate_download_url(url: str):
    if not url:
        return _SSRF_VALIDATION_MSG
    parsed = urlparse(url)
    if parsed.scheme not in ("http", "https"):
        return _SSRF_VALIDATION_MSG
    hostname = (parsed.hostname or "").lower()
    if not hostname:
        return _SSRF_VALIDATION_MSG
    if hostname in _BLOCKED_HOSTNAMES:
        return _SSRF_VALIDATION_MSG
    if (
        hostname.endswith(".local")
        or hostname.endswith(".internal")
        or hostname.endswith(".localhost")
    ):
        return _SSRF_VALIDATION_MSG

    literal = _parse_literal_ip(hostname)
    if literal is not None:
        if _is_blocked_ip(literal):
            return _SSRF_VALIDATION_MSG
        return None

    resolved = _resolve_host_ips(hostname)
    if not resolved:
        return _SSRF_VALIDATION_MSG

    for address in resolved:
        if _is_blocked_ip(address):
            return _SSRF_VALIDATION_MSG
    return None


def _reject_blocked_url_identifier(value, field_name: str) -> str:
    text = str(value or "").strip()
    if not text:
        return text
    lowered = text.lower()
    if lowered.startswith(("http://", "https://")):
        candidate = text
    elif text.startswith("//"):
        candidate = "https:" + text
    else:
        return text
    if _validate_download_url(candidate) is not None:
        raise SsrfBlockedError(f"{field_name} points at a blocked host")
    return text

def _close_quietly(resp):
    try:
        resp.close()
    except Exception:
        pass


def _read_response_body_capped(resp, max_bytes=_MAX_IMAGE_DOWNLOAD_BYTES):
    try:
        content_length = resp.headers.get("Content-Length") or resp.headers.get("content-length")
        if content_length is not None and str(content_length).isdigit():
            if int(content_length) > max_bytes:
                _close_quietly(resp)
                return None
    except Exception:
        pass

    try:
        if hasattr(resp, "iter_content"):
            buf = bytearray()
            deadline = time.monotonic() + 30.0
            for chunk in resp.iter_content(64 * 1024):
                if time.monotonic() > deadline:
                    _close_quietly(resp)
                    return None
                if not chunk:
                    continue
                buf.extend(chunk)
                if len(buf) > max_bytes:
                    _close_quietly(resp)
                    return None
            return bytes(buf)

        data = resp.content
        if data is None:
            return None
        if len(data) > max_bytes:
            return None
        return data
    except Exception:
        return None


def _has_supported_image_signature(body: bytes, content_type: str = "") -> bool:
    from scrapers._http import is_supported_image_payload

    return is_supported_image_payload(body, content_type)


def _safe_get_image(url, session, timeout=8, headers=None, max_redirects=8):
    import base64
    from scrapers._http import get_pinned_public_response

    current = str(url or "").strip()
    extra_headers = headers or {}
    for _ in range(max_redirects + 1):
        block_reason = _validate_download_url(current)
        if block_reason is not None:
            return {"ok": False, "error": block_reason}
        resp = get_pinned_public_response(
            session,
            current,
            timeout=timeout,
            headers=extra_headers,
            stream=True,
        )
        if resp is None:
            return {"ok": False, "error": "request failed"}

        if resp.status_code in (301, 302, 303, 307, 308):
            location = resp.headers.get("Location") or resp.headers.get("location")
            _close_quietly(resp)
            if not location:
                return {"ok": False, "error": "redirect without location"}
            current = urljoin(current, location)
            continue

        if resp.status_code != 200:
            _close_quietly(resp)
            return {"ok": False, "error": f"status {resp.status_code}"}

        content_type = str(resp.headers.get("Content-Type") or resp.headers.get("content-type") or "")
        body = _read_response_body_capped(resp, _MAX_IMAGE_DOWNLOAD_BYTES)
        _close_quietly(resp)
        if body is None:
            return {"ok": False, "error": "image exceeds size limit"}
        if len(body) <= 200:
            return {"ok": False, "error": "image too small"}
        if not _has_supported_image_signature(body, content_type):
            return {"ok": False, "error": "response is not a supported image"}
        return {"ok": True, "data": base64.b64encode(body).decode("ascii")}

    return {"ok": False, "error": "too many redirects"}


def _clamp_image_download_result(result):
    if not isinstance(result, dict):
        return {"ok": False, "error": "invalid image response"}
    if not result.get("ok"):
        return result
    data = result.get("data") or ""
    if not isinstance(data, str):
        return {"ok": False, "error": "invalid image response"}
    max_b64 = int(_MAX_IMAGE_DOWNLOAD_BYTES * 4 / 3) + 64
    if len(data) > max_b64:
        return {"ok": False, "error": "image exceeds size limit"}
    try:
        import base64

        body = base64.b64decode(data, validate=True)
    except (TypeError, ValueError):
        return {"ok": False, "error": "invalid image response"}
    if len(body) > _MAX_IMAGE_DOWNLOAD_BYTES:
        return {"ok": False, "error": "image exceeds size limit"}
    content_type = str(result.get("content_type") or result.get("contentType") or "")
    if not _has_supported_image_signature(body, content_type):
        return {"ok": False, "error": "response is not a supported image"}
    return result


def cmd_download_image(args):
    url = str(args.url or "").strip()
    block_reason = _validate_download_url(url)
    if block_reason is not None:
        return {"ok": False, "error": block_reason}
    s = _get_scraper(args.site)
    download_fn = getattr(s, "download_image", None)
    if callable(download_fn):
        try:
            return _clamp_image_download_result(download_fn(url))
        except Exception as ex:
            return {"ok": False, "error": _redact_sensitive_text(ex)[:100]}

    session = getattr(s, "cf_session", None) or getattr(s, "session", None)
    if session is None:
        return {"ok": False, "error": "unsupported"}

    headers = {}
    domain = getattr(s, "domain", None) or getattr(s, "BASE_URL", None)
    if domain:
        headers["referer"] = str(domain).rstrip("/") + "/"
    timeout = min(int(getattr(s, "timeout", 8) or 8), 8)
    return _safe_get_image(url, session, timeout=timeout, headers=headers)


_INTERACTIVE_COMMAND_SPECS = {
    "list_sources": {
        "handler": cmd_list_sources,
        "required": (),
        "defaults": {},
    },
    "search_manga": {
        "handler": cmd_search_manga,
        "required": ("site",),
        "defaults": {"query": ""},
    },
    "get_home_page_sections": {
        "handler": cmd_get_home_page_sections,
        "required": ("site",),
        "defaults": {},
    },
    "get_series_catalog": {
        "handler": cmd_get_series_catalog,
        "required": ("site",),
        "defaults": {},
    },
    "get_latest_batch": {
        "handler": cmd_get_latest_batch,
        "required": ("site",),
        "defaults": {"offset": 0, "limit": 30},
    },
    "get_manga_details": {
        "handler": cmd_get_manga_details,
        "required": ("site", "manga_id"),
        "defaults": {},
    },
    "get_series_comments": {
        "handler": cmd_get_series_comments,
        "required": ("site", "manga_id"),
        "defaults": {"offset": 0, "limit": 30},
    },
    "get_chapters": {
        "handler": cmd_get_chapters,
        "required": ("site", "manga_id"),
        "defaults": {},
    },
    "get_episode_variants": {
        "handler": cmd_get_episode_variants,
        "required": ("site", "manga_id"),
        "defaults": {},
    },
    "get_latest_chapter_labels": {
        "handler": cmd_get_latest_chapter_labels,
        "required": ("site",),
        "defaults": {"manga_ids": []},
    },
    "get_chapter_details": {
        "handler": cmd_get_chapter_details,
        "required": ("site", "manga_id", "chapter_id"),
        "defaults": {},
    },
    "download_image": {
        "handler": cmd_download_image,
        "required": ("site", "url"),
        "defaults": {},
    },
}


def _is_missing_required_field(req: dict, field_name: str) -> bool:
    value = req.get(field_name)
    if value is None:
        return True
    if isinstance(value, str):
        return not value.strip()
    return False


def _require_bounded_text(value, field_name: str, maximum: int, *, allow_empty: bool = False) -> str:
    if not isinstance(value, str):
        raise ValueError(f"{field_name} must be text")
    text = value.strip()
    if not text and not allow_empty:
        raise ValueError(f"{field_name} is required")
    if len(text) > maximum:
        raise ValueError(f"{field_name} exceeds size limit")
    return text


def _validate_interactive_request_fields(command: str, req: dict) -> None:
    if "site" in req:
        _require_bounded_text(req["site"], "site", _MAX_SITE_TAG_CHARS)
    if "query" in req:
        _require_bounded_text(req["query"], "query", _MAX_QUERY_CHARS, allow_empty=True)
    for field_name in ("manga_id", "chapter_id"):
        if field_name in req:
            _require_bounded_text(req[field_name], field_name, _MAX_SOURCE_IDENTIFIER_CHARS)
    if "url" in req:
        _require_bounded_text(req["url"], "url", _MAX_SOURCE_URL_CHARS)

    if command == "get_latest_chapter_labels" and "manga_ids" in req:
        raw_ids = req["manga_ids"]
        if isinstance(raw_ids, str):
            raw_ids = [raw_ids]
        if not isinstance(raw_ids, list):
            raise ValueError("manga_ids must be a list")
        if len(raw_ids) > _MAX_LATEST_LABEL_IDS:
            raise ValueError("manga_ids exceeds item limit")
        for manga_id in raw_ids:
            _require_bounded_text(manga_id, "manga_ids item", _MAX_SOURCE_IDENTIFIER_CHARS)

    if command in ("get_latest_batch", "get_series_comments"):
        maximums = (("offset", 100_000), ("limit", 200)) if command == "get_latest_batch" else (("offset", 10_000), ("limit", 30))
        for field_name, maximum in maximums:
            if field_name not in req:
                continue
            value = req[field_name]
            if isinstance(value, bool):
                raise ValueError(f"{field_name} must be a number")
            try:
                numeric = int(value)
            except (TypeError, ValueError):
                raise ValueError(f"{field_name} must be a number") from None
            if numeric < 0 or numeric > maximum:
                raise ValueError(f"{field_name} is outside allowed range")


def _interactive_invoke(command: str, req: dict):
    spec = _INTERACTIVE_COMMAND_SPECS.get(command)
    if spec is None:
        raise ValueError(f"unknown command: {command}")

    for field_name in spec["required"]:
        if _is_missing_required_field(req, field_name):
            raise ValueError(f"{field_name} is required")

    _validate_interactive_request_fields(command, req)

    args_payload = dict(spec["defaults"])

    for field_name in spec["defaults"]:
        if field_name in req and req.get(field_name) is not None:
            args_payload[field_name] = req.get(field_name)

    for field_name in spec["required"]:
        args_payload[field_name] = req.get(field_name)

    if req.get("refresh") is not None:
        args_payload["refresh"] = req.get("refresh")
    return spec["handler"](argparse.Namespace(**args_payload))


def _stdin_line_is_oversized(line: str) -> bool:
    content_len = len(line) - (1 if line.endswith("\n") else 0)
    return content_len > _MAX_INTERACTIVE_LINE_CHARS


def _drain_stdin_line_remainder(max_chunks: int = 256):
    for _ in range(max_chunks):
        chunk = sys.stdin.readline(_MAX_INTERACTIVE_LINE_CHARS + 1)
        if not chunk or chunk.endswith("\n"):
            return


def cmd_interactive(args):
    while True:
        line = sys.stdin.readline(_MAX_INTERACTIVE_LINE_CHARS + 1)
        if not line:
            break

        if _stdin_line_is_oversized(line):
            _drain_stdin_line_remainder()
            result = _error_payload(
                ValueError("interactive request line exceeds size limit"),
                command="interactive",
            )
            _emit_bridge_json(result)
            continue

        line = line.strip()
        if not line:
            continue

        command = "unknown"
        site = "n/a"
        started = time.perf_counter()

        try:
            req = json.loads(line)
            if not isinstance(req, dict):
                raise ValueError("request must be a JSON object")

            command = req.get("command")
            if not isinstance(command, str) or not command.strip():
                raise ValueError("command is required")
            command = command.strip()
            site = str(req.get("site", "n/a") or "n/a")

            result = _normalize_bridge_result(
                _interactive_invoke(command, req),
                command=command,
                site=site if site != "n/a" else None,
            )
            duration_ms = int((time.perf_counter() - started) * 1000)
            if _is_error_result(result):
                _log_event(
                    "ERROR",
                    "bridge.telemetry",
                    "Interactive command returned scraper error payload",
                    command=command,
                    site=site,
                    durationMs=duration_ms,
                    status="failed",
                    error=str(result.get("error", "")),
                )
            elif command != "download_image":
                _log_event(
                    "INFO",
                    "bridge.telemetry",
                    "Interactive command completed",
                    command=command,
                    site=site,
                    durationMs=duration_ms,
                    status="ok",
                )
            if _is_empty_result(result):
                _log_event(
                    "WARN",
                    "bridge.telemetry",
                    "Interactive command returned empty payload",
                    command=command,
                    site=site,
                    durationMs=duration_ms,
                    status="empty",
                )
        except Exception as e:
            duration_ms = int((time.perf_counter() - started) * 1000)
            result = _error_payload(e, command=command, site=site)
            _log_event(
                "ERROR",
                "bridge.telemetry",
                "Interactive command failed",
                command=command,
                site=site,
                durationMs=duration_ms,
                status="failed",
                errorType=type(e).__name__,
                error=str(e),
            )

        _emit_bridge_json(result)

    return None


def build_parser():
    p = argparse.ArgumentParser(description="NF10 Python scraper bridge")
    sub = p.add_subparsers(dest="command", required=True)

    search = sub.add_parser("search_manga")
    search.add_argument("--site", required=True)
    search.add_argument("--query", required=True)

    home = sub.add_parser("get_home_page_sections")
    home.add_argument("--site", required=True)

    catalog = sub.add_parser("get_series_catalog")
    catalog.add_argument("--site", required=True)

    latest_batch = sub.add_parser("get_latest_batch")
    latest_batch.add_argument("--site", required=True)
    latest_batch.add_argument("--offset", type=int, default=0)
    latest_batch.add_argument("--limit", type=int, default=30)

    series_comments = sub.add_parser("get_series_comments")
    series_comments.add_argument("--site", required=True)
    series_comments.add_argument("--manga-id", required=True)
    series_comments.add_argument("--offset", type=int, default=0)
    series_comments.add_argument("--limit", type=int, default=30)

    details = sub.add_parser("get_manga_details")
    details.add_argument("--site", required=True)
    details.add_argument("--manga-id", required=True)

    chapters = sub.add_parser("get_chapters")
    chapters.add_argument("--site", required=True)
    chapters.add_argument("--manga-id", required=True)

    episode_variants = sub.add_parser("get_episode_variants")
    episode_variants.add_argument("--site", required=True)
    episode_variants.add_argument("--manga-id", required=True)

    latest_labels = sub.add_parser("get_latest_chapter_labels")
    latest_labels.add_argument("--site", required=True)
    latest_labels.add_argument("--manga-ids", nargs="*", default=[])

    chapter_details = sub.add_parser("get_chapter_details")
    chapter_details.add_argument("--site", required=True)
    chapter_details.add_argument("--manga-id", required=True)
    chapter_details.add_argument("--chapter-id", required=True)

    sub.add_parser("list_sources")

    image = sub.add_parser("download_image")
    image.add_argument("--site", required=True)
    image.add_argument("--url", required=True)

    sub.add_parser("interactive")

    return p


def main():
    try:
        sys.stdin.reconfigure(encoding="utf-8", errors="replace")
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

    parser = build_parser()
    args = parser.parse_args()

    handlers = {
        "search_manga": cmd_search_manga,
        "get_home_page_sections": cmd_get_home_page_sections,
        "get_series_catalog": cmd_get_series_catalog,
        "get_latest_batch": cmd_get_latest_batch,
        "get_manga_details": cmd_get_manga_details,
        "get_series_comments": cmd_get_series_comments,
        "get_chapters": cmd_get_chapters,
        "get_episode_variants": cmd_get_episode_variants,
        "get_latest_chapter_labels": cmd_get_latest_chapter_labels,
        "get_chapter_details": cmd_get_chapter_details,
        "list_sources": cmd_list_sources,
        "download_image": cmd_download_image,
        "interactive": cmd_interactive,
    }

    handler = handlers.get(args.command)
    if handler is None:
        _emit_bridge_json(_error_payload(ValueError(f"Unknown command: {args.command}"), command=args.command))
        return 2

    try:
        started = time.perf_counter()
        site = getattr(args, "site", "n/a")
        data = _normalize_bridge_result(
            handler(args),
            command=args.command,
            site=site if site != "n/a" else None,
        )
        duration_ms = int((time.perf_counter() - started) * 1000)
        if _is_error_result(data):
            _log_event(
                "ERROR",
                "bridge.telemetry",
                "One-shot command returned scraper error payload",
                command=args.command,
                site=site,
                durationMs=duration_ms,
                status="failed",
                error=str(data.get("error", "")),
            )
        elif args.command != "download_image":
            _log_event(
                "INFO",
                "bridge.telemetry",
                "One-shot command completed",
                command=args.command,
                site=site,
                durationMs=duration_ms,
                status="ok",
            )
        if _is_empty_result(data):
            _log_event(
                "WARN",
                "bridge.telemetry",
                "One-shot command returned empty payload",
                command=args.command,
                site=site,
                durationMs=duration_ms,
                status="empty",
            )
        if data is not None:
            _emit_bridge_json(data)
            if _is_error_result(data):
                print(json.dumps(_redact_log_value(data), ensure_ascii=False), file=sys.stderr)
                return 1
        return 0
    except Exception as ex:
        error_obj = _error_payload(ex, command=args.command, site=getattr(args, "site", "n/a"))
        _log_event(
            "ERROR",
            "bridge.telemetry",
            "One-shot command failed",
            command=args.command,
            site=getattr(args, "site", "n/a"),
            status="failed",
            errorType=type(ex).__name__,
            error=str(ex),
        )
        _emit_bridge_json(error_obj)
        print(
            json.dumps(
                {
                    "error": _redact_sensitive_text(ex),
                    "errorType": type(ex).__name__,
                    "errorCode": error_obj["errorCode"],
                },
                ensure_ascii=False,
            ),
            file=sys.stderr,
        )
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
