
from __future__ import annotations

import base64
import hashlib
import json
import os
import re
import sys
import threading
import time
from dataclasses import dataclass
from datetime import datetime, timezone
from typing import Iterable
from urllib.parse import urljoin, urlparse

import requests
from ._errors import CloudflareBlockedError, SsrfBlockedError
from ._http import (
    TimeoutPolicy,
    _read_image_body_capped,
    get_pinned_public_response,
    is_ssrf_blocked_url,
    is_supported_image_payload,
    optimize_session,
)


DEFAULT_UA = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
    "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)

_MAX_COOKIE_STATE_FILE_BYTES = 256 * 1024
_MAX_COOKIE_RECORDS = 128
_MAX_COOKIE_NAME_CHARS = 256
_MAX_COOKIE_VALUE_CHARS = 8192
_MAX_COOKIE_PATH_CHARS = 1024
_LEGACY_COOKIE_STATE_MAX_AGE_SECONDS = 30 * 24 * 60 * 60
_COOKIE_FILE_NAME_RE = re.compile(r"^cf_cookies_[a-z0-9][a-z0-9_.-]{0,127}\.json$", re.IGNORECASE)


@dataclass(frozen=True)
class _CookieRecord:
    name: str
    value: str
    domain: str
    path: str
    secure: bool
    expires_unix_seconds: int | None


@dataclass(frozen=True)
class _CookieStateSnapshot:
    user_agent: str | None
    records: tuple[_CookieRecord, ...]
    saved_at: datetime | None
    origin_host: str
    is_legacy: bool
    file_name: str


def _get_nf10_dir() -> str:
    base = os.environ.get("LOCALAPPDATA") or os.getcwd()
    d = os.path.join(base, "NF10")
    try:
        os.makedirs(d, exist_ok=True)
    except Exception:
        pass
    return d


def _candidate_cookie_filenames(site_tag: str, extra: Iterable[str] | None) -> list[str]:
    site = (site_tag or "").strip().lower()
    if not site:
        return []
    names: list[str] = [f"cf_cookies_{site}.json"]
    if extra:
        for e in extra:
            if not e:
                continue
            e = str(e).strip()
            if not e.endswith(".json"):
                e = f"cf_cookies_{e}.json"
            names.append(e)
    seen: set[str] = set()
    out: list[str] = []
    for n in names:
        if os.path.basename(n) != n or not _COOKIE_FILE_NAME_RE.fullmatch(n):
            continue
        if n not in seen:
            seen.add(n)
            out.append(n)
    return out


def _parse_saved_at(data: dict) -> datetime | None:
    sa = data.get("savedAt")
    if not sa or not isinstance(sa, str):
        return None
    try:
        s = sa.replace("Z", "+00:00")
        dt = datetime.fromisoformat(s)
        if dt.tzinfo is None:
            return dt.replace(tzinfo=timezone.utc)
        return dt.astimezone(timezone.utc)
    except Exception:
        return None


def _safe_user_agent(value: object) -> str | None:
    if value is None:
        return None
    text = str(value)
    if not text or len(text) > 1024:
        return None
    try:
        text.encode("latin-1")
    except (UnicodeEncodeError, UnicodeDecodeError):
        return None
    return text if not any(ord(ch) < 0x20 or ch in "\r\n" for ch in text) else None


def _safe_cookie_text(value: object, max_chars: int, *, allow_empty: bool = False) -> str | None:
    if value is None:
        return None
    text = str(value)
    if (not text and not allow_empty) or len(text) > max_chars:
        return None
    try:
        text.encode("latin-1")
    except (UnicodeEncodeError, UnicodeDecodeError):
        return None
    if any(ord(ch) < 0x20 or ch in ";\r\n" for ch in text):
        return None
    return text


def _safe_cookie_name(value: object) -> str | None:
    name = _safe_cookie_text(value, _MAX_COOKIE_NAME_CHARS)
    if name is None or any(ch in "=," for ch in name):
        return None
    return name


def _normalize_cookie_domain(value: object) -> str:
    domain = str(value or "").strip().lstrip(".").rstrip(".").lower()
    if not domain or len(domain) > 253 or "/" in domain or ":" in domain:
        return ""
    try:
        domain.encode("idna")
    except UnicodeError:
        return ""
    if any(not (part and all(ch.isalnum() or ch == "-" for ch in part)) for part in domain.split(".")):
        return ""
    return domain


def _domain_covers_host(normalized_domain: str, normalized_host: str) -> bool:
    return bool(normalized_domain and normalized_host and (
        normalized_host == normalized_domain
        or normalized_host.endswith("." + normalized_domain)
    ))


def _cookie_domain_matches_host(domain: str, host: str) -> bool:
    return _domain_covers_host(
        _normalize_cookie_domain(domain), _normalize_cookie_domain(host)
    )


def _parse_cookie_expiry(value: object) -> int | None:
    if value is None or isinstance(value, bool):
        return None
    try:
        parsed = int(float(value))
    except (TypeError, ValueError, OverflowError):
        return None
    return parsed if parsed > 0 else None


def _parse_cookie_records(data: dict, origin_host: str) -> tuple[_CookieRecord, ...] | None:
    raw_records = data.get("cookieRecords")
    if raw_records is None:
        return None
    if not isinstance(raw_records, list):
        return ()

    valid_origin = _normalize_cookie_domain(origin_host)
    records: list[_CookieRecord] = []
    seen: set[tuple[str, str, str]] = set()
    for raw in raw_records[:_MAX_COOKIE_RECORDS]:
        if not isinstance(raw, dict):
            continue
        name = _safe_cookie_name(raw.get("name"))
        value = _safe_cookie_text(raw.get("value"), _MAX_COOKIE_VALUE_CHARS, allow_empty=True)
        domain = _normalize_cookie_domain(raw.get("domain"))
        path = str(raw.get("path") or "/").strip()
        if not path.startswith("/") or len(path) > _MAX_COOKIE_PATH_CHARS:
            path = "/"
        if not name or value is None or not domain:
            continue
        if valid_origin and not _cookie_domain_matches_host(domain, valid_origin):
            continue
        if not valid_origin:
            continue
        key = (name, domain, path)
        if key in seen:
            continue
        seen.add(key)
        records.append(_CookieRecord(
            name=name,
            value=value,
            domain=domain,
            path=path,
            secure=bool(raw.get("secure")),
            expires_unix_seconds=_parse_cookie_expiry(raw.get("expiresUnixSeconds")),
        ))
    return tuple(records)


def _parse_legacy_cookie_records(data: dict, origin_host: str) -> tuple[_CookieRecord, ...]:
    domain = _normalize_cookie_domain(origin_host)
    raw_cookies = data.get("cookies") or {}
    if not domain or not isinstance(raw_cookies, dict):
        return ()

    records: list[_CookieRecord] = []
    for key, value in list(raw_cookies.items())[:_MAX_COOKIE_RECORDS]:
        name = _safe_cookie_name(key)
        text = _safe_cookie_text(value, _MAX_COOKIE_VALUE_CHARS, allow_empty=True)
        if not name or text is None:
            continue
        records.append(_CookieRecord(name, text, domain, "/", True, None))
    return tuple(records)


_DPAPI_ENTROPY = b"NF10.Session.v1"
_CRYPTPROTECT_LOCAL_MACHINE = 0x4


def _dpapi_unprotect(blob: bytes, entropy: bytes | None, local_machine: bool) -> bytes | None:
    if os.name != "nt" or not blob:
        return None
    try:
        import ctypes
        from ctypes import wintypes

        crypt32 = ctypes.windll.crypt32
        kernel32 = ctypes.windll.kernel32
        crypt32.CryptUnprotectData.argtypes = [
            ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p,
            ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD, ctypes.c_void_p,
        ]
        crypt32.CryptUnprotectData.restype = wintypes.BOOL
        kernel32.LocalFree.argtypes = [wintypes.HLOCAL]

        class _Blob(ctypes.Structure):
            _fields_ = [("cbData", wintypes.DWORD), ("pbData", ctypes.POINTER(ctypes.c_byte))]

        in_buf = ctypes.create_string_buffer(blob)
        in_blob = _Blob(len(blob), ctypes.cast(in_buf, ctypes.POINTER(ctypes.c_byte)))
        ent_buf = ent_blob = ent_ptr = None
        if entropy:
            ent_buf = ctypes.create_string_buffer(entropy)
            ent_blob = _Blob(len(entropy), ctypes.cast(ent_buf, ctypes.POINTER(ctypes.c_byte)))
            ent_ptr = ctypes.byref(ent_blob)
        out_blob = _Blob()
        flags = _CRYPTPROTECT_LOCAL_MACHINE if local_machine else 0
        ok = crypt32.CryptUnprotectData(
            ctypes.byref(in_blob), None, ent_ptr, None, None, flags, ctypes.byref(out_blob)
        )
        if not ok or not out_blob.cbData:
            return None
        try:
            return bytes(ctypes.string_at(out_blob.pbData, out_blob.cbData))
        finally:
            try:
                kernel32.LocalFree(out_blob.pbData)
            except Exception:
                pass
    except Exception:
        return None


def _decrypt_protected_cookie_payload(data: dict) -> dict | None:
    raw = data.get("protected")
    if not isinstance(raw, str) or not raw or len(raw) > _MAX_COOKIE_STATE_FILE_BYTES * 2:
        return None
    try:
        blob = base64.b64decode(raw, validate=True)
    except Exception:
        return None
    if not blob or len(blob) > _MAX_COOKIE_STATE_FILE_BYTES:
        return None
    for entropy, local_machine in (
        (_DPAPI_ENTROPY, False),
        (None, False),
        (_DPAPI_ENTROPY, True),
        (None, True),
    ):
        clear = _dpapi_unprotect(blob, entropy, local_machine)
        if not clear or len(clear) > _MAX_COOKIE_STATE_FILE_BYTES:
            continue
        try:
            inner = json.loads(clear.decode("utf-8"))
        except Exception:
            continue
        if isinstance(inner, dict):
            return inner
    return None


def _load_one_cookie_file(path: str, target_host: str = "") -> _CookieStateSnapshot | None:
    try:
        file_size = os.path.getsize(path)
        if file_size <= 0 or file_size > _MAX_COOKIE_STATE_FILE_BYTES:
            return None
        with open(path, "r", encoding="utf-8") as handle:
            data = json.load(handle)
    except Exception:
        return None

    if not isinstance(data, dict):
        return None

    if data.get("schemaVersion") == 3:
        data = _decrypt_protected_cookie_payload(data)
        if data is None:
            return None

    ua = _safe_user_agent(data.get("userAgent"))
    origin_host = _normalize_cookie_domain(data.get("originHost"))
    records = _parse_cookie_records(data, origin_host)
    is_legacy = records is None
    if records is None:
        origin_host = origin_host or _normalize_cookie_domain(target_host)
        records = _parse_legacy_cookie_records(data, origin_host)

    return _CookieStateSnapshot(
        user_agent=ua,
        records=records,
        saved_at=_parse_saved_at(data),
        origin_host=origin_host,
        is_legacy=is_legacy,
        file_name=os.path.basename(path),
    )


_LOG_SECRET_KEYS = frozenset((
    "authorization",
    "cookie",
    "cf_clearance",
    "proxy-authorization",
    "set-cookie",
    "__cf_bm",
))
_LOG_QUOTED_SECRET_RE = re.compile(
    r"(?i)([\"']?(?:authorization|proxy-authorization|set-cookie|cookie|"
    r"cf_clearance|__cf_bm)[\"']?\s*[:=]\s*)[\"'][^\"']*[\"']"
)
_LOG_SECRET_RE = re.compile(
    r"(?i)((?:authorization|proxy-authorization|set-cookie|cookie|"
    r"cf_clearance|__cf_bm)\s*[:=]\s*)[^\s\"';,]+"
)


def _redact_log_text(value: object) -> str:
    text = _LOG_QUOTED_SECRET_RE.sub(r'\1"[redacted]"', str(value))
    return _LOG_SECRET_RE.sub(r"\1[redacted]", text)


def _log(level: str, site: str, msg: str, **fields: object) -> None:
    try:
        ts = datetime.now(timezone.utc).isoformat(timespec="seconds")
        parts = []
        for key, value in fields.items():
            if str(key).strip().lower() in _LOG_SECRET_KEYS:
                shown = "[redacted]"
            else:
                shown = _redact_log_text(value)
            parts.append(f"{key}={shown!r}")
        extra = " ".join(parts)
        prefix = f"[cf.{level.lower()}]"
        line = f"{prefix} {ts} site={_redact_log_text(site)} {_redact_log_text(msg)} {extra}".strip()
        print(line, file=sys.stderr, flush=True)
    except Exception:
        pass


def _select_cf_state(
    site_tag: str,
    extra_cookie_names: Iterable[str] | None = None,
    *,
    target_host: str = "",
) -> _CookieStateSnapshot | None:
    site = (site_tag or "").strip().lower()
    if not site:
        return None

    dir_ = _get_nf10_dir()
    candidates = _candidate_cookie_filenames(site, extra_cookie_names)

    normalized_target = _normalize_cookie_domain(target_host)
    snapshots: list[tuple[int, _CookieStateSnapshot]] = []
    for index, fname in enumerate(candidates):
        path = os.path.join(dir_, fname)
        if not os.path.isfile(path):
            continue
        snapshot = _load_one_cookie_file(path, normalized_target)
        if snapshot is None:
            continue
        if normalized_target and not _cookie_domain_matches_host(snapshot.origin_host, normalized_target):
            continue
        snapshots.append((index, snapshot))

    if not snapshots:
        return None

    minimum = datetime.min.replace(tzinfo=timezone.utc)
    index, selected = max(
        snapshots,
        key=lambda item: (item[1].saved_at or minimum, -item[0]),
    )
    _log(
        "info",
        site,
        "loaded_cf_state",
        file=selected.file_name,
        candidates=len(snapshots),
        cookies=len(selected.records),
    )
    return selected


def _is_snapshot_usable(snapshot: _CookieStateSnapshot, now: datetime) -> bool:
    if not snapshot.records:
        return False
    if not snapshot.is_legacy:
        return True
    if snapshot.saved_at is None:
        return False
    return (now - snapshot.saved_at).total_seconds() <= _LEGACY_COOKIE_STATE_MAX_AGE_SECONDS


def _active_cookie_records(snapshot: _CookieStateSnapshot | None, target_host: str) -> tuple[_CookieRecord, ...]:
    if snapshot is None:
        return ()
    now = datetime.now(timezone.utc)
    if not _is_snapshot_usable(snapshot, now):
        return ()
    # Records and the snapshot origin are already normalized at parse time,
    # so prepare the target once instead of re-normalizing it per record.
    prepared_target = _normalize_cookie_domain(target_host)
    if not _domain_covers_host(snapshot.origin_host, prepared_target):
        return ()

    now_seconds = int(now.timestamp())
    return tuple(
        record
        for record in snapshot.records
        if _domain_covers_host(record.domain, prepared_target)
        and (record.expires_unix_seconds is None or record.expires_unix_seconds > now_seconds)
    )


def _apply_cookie_records(session: requests.Session, records: Iterable[_CookieRecord]) -> None:
    for record in records:
        try:
            session.cookies.set(
                record.name,
                record.value,
                domain=record.domain,
                path=record.path,
                secure=record.secure,
                expires=record.expires_unix_seconds,
            )
        except Exception:
            continue


def refresh_saved_cookies(session: requests.Session, site_tag: str, referer: str, extra_cookie_names: Iterable[str] | None = None) -> None:
    """Reload a clearance saved after this process started."""
    target_host = urlparse(referer).hostname or ""
    directory = _get_nf10_dir()
    newest = 0
    for file_name in _candidate_cookie_filenames(site_tag, extra_cookie_names):
        path = os.path.join(directory, file_name)
        try:
            newest = max(newest, int(os.path.getmtime(path)))
        except OSError:
            continue
    if getattr(session, "_nf10_cf_mtime", None) == newest:
        return
    snapshot = _select_cf_state(site_tag, extra_cookie_names, target_host=target_host)
    records = _active_cookie_records(snapshot, target_host)
    try:
        session.cookies.clear()
    except Exception:
        pass
    _apply_cookie_records(session, records)
    if snapshot and snapshot.user_agent:
        session.headers["User-Agent"] = snapshot.user_agent
    session._nf10_cf_mtime = newest


def build_sessions(
    site_tag: str,
    referer: str,
    *,
    extra_cookie_names: Iterable[str] | None = None,
    **_ignored_legacy_kwargs,
) -> tuple[requests.Session, requests.Session | None, str]:
    target_host = urlparse(referer).hostname or ""
    snapshot = _select_cf_state(site_tag, extra_cookie_names, target_host=target_host)
    cookie_records = _active_cookie_records(snapshot, target_host)
    user_agent = snapshot.user_agent if snapshot and snapshot.user_agent else DEFAULT_UA

    base_headers = {
        "User-Agent": user_agent,
        "Referer": referer,
        "Accept-Language": "en-US,en;q=0.9",
        "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
    }

    session = requests.Session()
    optimize_session(session)
    session.headers.update(base_headers)
    _apply_cookie_records(session, cookie_records)

    return session, None, user_agent


_cf_block_seen = threading.local()


def note_cloudflare_block() -> None:
    _cf_block_seen.seen = True


def cloudflare_block_seen() -> bool:
    return bool(getattr(_cf_block_seen, "seen", False))


def clear_cloudflare_block_seen() -> None:
    _cf_block_seen.seen = False


def consume_cloudflare_block() -> bool:
    seen = cloudflare_block_seen()
    clear_cloudflare_block_seen()
    return seen


_CF_BLOCK_MARKERS = (
    "just a moment",
    "cloudflare",
    "attention required",
    "cf-browser-verification",
    "challenge running",
    "ray id",
    "cf-ray",
    "account suspended",
    "security check to access",
    "turnstile",
)


def _looks_like_cloudflare_block(
    status_code: int, head: str, headers=None
) -> bool:
    lowered = (head or "")[:320].lower()
    blocked = False

    if any(
        m in lowered
        for m in ("just a moment", "cf-browser-verification", "attention required", "challenge running")
    ):
        blocked = True
    elif status_code in (403, 503) and any(m in lowered for m in _CF_BLOCK_MARKERS):
        blocked = True
    elif headers:
        # Single pass for the three headers that matter; no full dict rebuild.
        mitigated = False
        server = ""
        ray = ""
        for key, value in headers.items():
            name = str(key).lower()
            if name == "cf-mitigated":
                mitigated = True
                break
            elif name == "server":
                server = str(value)
            elif name == "cf-ray":
                ray = str(value)
        if mitigated:
            blocked = True
        elif "cloudflare" in (server + " " + ray).lower() and status_code in (403, 429, 503):
            blocked = True

    if not blocked and "cloudflare" in lowered and status_code in (403, 503):
        blocked = True
    if blocked:
        # Swallowed challenges still have to skip the day-long empty catalog cache.
        note_cloudflare_block()
    return blocked


def _response_head_snippet(response: requests.Response, limit: int = 400) -> str:
    try:
        raw = getattr(response, "content", None) or b""
        if isinstance(raw, (bytes, bytearray)) and raw:
            return bytes(raw[:limit]).decode("utf-8", errors="ignore")
    except Exception:
        pass
    try:
        text = getattr(response, "text", None) or ""
        return text[:limit] if isinstance(text, str) else ""
    except Exception:
        return ""


def _diagnostic_url_host(value: object) -> str:
    try:
        parsed = urlparse(str(value or "").strip())
        if parsed.scheme in {"http", "https"} and parsed.hostname:
            return parsed.hostname.lower()
    except Exception:
        pass
    return "?"


_REDIRECT_STATUS_CODES = frozenset((301, 302, 303, 307, 308))
_SENSITIVE_REDIRECT_HEADERS = frozenset(("authorization", "cookie", "proxy-authorization"))


def _request_with_validated_redirects(
    session: requests.Session,
    method: str,
    url: str,
    *,
    deadline: float,
    timeout: float,
    request_kwargs: dict,
    max_redirects: int = 8,
    follow_redirects: bool = True,
) -> requests.Response:
    current_url = str(url or "").strip()
    current_method = str(method or "GET").upper()
    current_kwargs = dict(request_kwargs)
    current_kwargs.pop("allow_redirects", None)
    previous_host = (urlparse(current_url).hostname or "").lower()
    sender = getattr(session, "_nf10_original_request", None)
    if not callable(sender):
        sender = session.request

    for _ in range(max_redirects + 1):
        if not current_url or is_ssrf_blocked_url(current_url):
            raise SsrfBlockedError("internal or invalid host blocked")

        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise requests.Timeout("request deadline exceeded")
        response = sender(
            current_method,
            current_url,
            timeout=min(timeout, max(0.5, remaining)),
            allow_redirects=False,
            **current_kwargs,
        )
        if not follow_redirects:
            return response
        status = int(getattr(response, "status_code", 0) or 0)
        if status not in _REDIRECT_STATUS_CODES:
            return response

        location = response.headers.get("Location") or response.headers.get("location")
        if not location:
            return response
        try:
            response.close()
        except Exception:
            pass

        next_url = urljoin(current_url, location)
        next_host = (urlparse(next_url).hostname or "").lower()
        if next_host != previous_host:
            # None removes session Cookie and Authorization. The jar still sends
            # cookies whose domain matches the next host.
            incoming = current_kwargs.get("headers")
            try:
                items = list(incoming.items()) if incoming is not None else []
            except Exception:
                items = []
            cleaned = {
                key: value
                for key, value in items
                if str(key).lower() not in _SENSITIVE_REDIRECT_HEADERS
            }
            for name in ("Cookie", "Authorization", "Proxy-Authorization"):
                cleaned[name] = None
            current_kwargs["headers"] = cleaned
            current_kwargs.pop("cookies", None)
            current_kwargs.pop("auth", None)
        if current_method == "POST" and status in (301, 302, 303):
            current_method = "GET"
            for key in ("data", "json", "files"):
                current_kwargs.pop(key, None)
        elif status == 303:
            current_method = "GET"
            for key in ("data", "json", "files"):
                current_kwargs.pop(key, None)

        current_url = next_url
        previous_host = next_host

    raise requests.TooManyRedirects("too many redirects")


def _log_transient_retry(site_hint: str, url: str, exc: Exception) -> None:
    _log(
        "info",
        site_hint or "?",
        "transient_retry",
        err=type(exc).__name__,
        host=_diagnostic_url_host(url),
    )


def request_with_fallback(
    sessions: list[requests.Session],
    method: str,
    url: str,
    *,
    timeout: float | int = 8,
    **kwargs,
) -> requests.Response:
    last_exc: Exception | None = None
    site_hint = kwargs.pop("_site_hint", None) or ""
    started = time.monotonic()
    try:
        total_deadline = max(1.0, min(float(timeout) * 2.5, 20.0))
    except (TypeError, ValueError):
        total_deadline = 8.0

    for sess in sessions:
        if sess is None:
            continue

        saw_cloudflare_block = False
        for attempt in range(TimeoutPolicy.FETCH_ATTEMPTS):
            remaining = total_deadline - (time.monotonic() - started)
            if remaining <= 0:
                break
            try:
                request_kwargs = dict(kwargs)
                request_kwargs.pop("stream", None)
                follow_redirects = request_kwargs.pop("allow_redirects", True)
                if follow_redirects is None:
                    follow_redirects = True

                resp = _request_with_validated_redirects(
                    sess,
                    method,
                    url,
                    deadline=started + total_deadline,
                    timeout=min(float(timeout), max(0.5, remaining)),
                    request_kwargs=request_kwargs,
                    follow_redirects=bool(follow_redirects),
                )
                status = int(getattr(resp, "status_code", 0) or 0)
                head = _response_head_snippet(resp)
                if _looks_like_cloudflare_block(status, head, resp.headers):
                    try:
                        resp.close()
                    except Exception:
                        pass
                    _log(
                        "warn",
                        site_hint or "?",
                        "cf_block_detected",
                        status=status,
                        host=_diagnostic_url_host(url),
                    )
                    saw_cloudflare_block = True
                    break

                return resp

            except (requests.Timeout, requests.ConnectionError, requests.ReadTimeout, OSError) as ex:
                last_exc = ex
                if attempt == 0:
                    _log_transient_retry(site_hint, url, ex)
                    time.sleep(TimeoutPolicy.TRANSIENT_RETRY_SLEEP_SECONDS)
                    continue
            except Exception as ex:
                last_exc = ex
                name = type(ex).__name__.lower()
                if attempt == 0 and ("timeout" in name or "connection" in name):
                    _log_transient_retry(site_hint, url, ex)
                    time.sleep(TimeoutPolicy.TRANSIENT_RETRY_SLEEP_SECONDS)
                    continue
                break

        if saw_cloudflare_block:
            raise CloudflareBlockedError("Cloudflare blocked request")

    if last_exc:
        raise last_exc
    raise RuntimeError("request failed")


def is_cloudflare_block(response: requests.Response) -> bool:
    head = _response_head_snippet(response)
    try:
        status = int(getattr(response, "status_code", 0) or 0)
    except Exception:
        status = 0
    try:
        headers = getattr(response, "headers", {}) or {}
        if not hasattr(headers, "items"):
            headers = {}
    except Exception:
        headers = {}
    return _looks_like_cloudflare_block(status, head, headers)


def _image_referer_candidates(
    url: str,
    referer: str,
    origin: str | None = None,
    extra_referers: Iterable[str] | None = None,
) -> list[str]:
    candidates: list[str] = []
    seen: set[str] = set()

    def _add(value: str | None) -> None:
        value = (value or "").strip()
        if not value:
            return
        if not value.endswith("/"):
            value = value + "/"
        if value not in seen:
            seen.add(value)
            candidates.append(value)

    _add(referer)
    if origin:
        _add(origin)
    if extra_referers:
        for value in extra_referers:
            _add(value)

    host = (urlparse(url).hostname or "").lower()
    low_url = (url or "").lower()
    if "merrypsycho" in host or "sags2mobile" in host:
        _add("https://bbato.com")
    elif "youtube-anime.com" in host:
        _add("https://allmanga.to")
        _add("https://api.allanime.day")
    elif "imglib.info" in host or "imgslib.link" in host or "cdnlibs.org" in host:
        _add("https://mangalib.org")
    elif "uploads.mangadex.org" in host:
        _add("https://mangadex.org")
    elif "fanfox.net" in host or "mangafox" in host or "mhcdn" in host:
        _add("https://fanfox.net")
    elif "webtoons.com" in host or "webtoon" in host or "pstatic.net" in host:
        _add("https://www.webtoons.com")
    elif "mangahere" in host:
        _add("https://www.mangahere.cc")
    elif "mangapill.com" in host or "/file/mangap" in low_url:
        _add("https://mangapill.com")
    elif "manhuascans" in host:
        _add("https://manhuascans.org")
    elif "2xstorage.com" in host:
        _add("https://img-r2.2xstorage.com")
        for site in (
            "https://www.mangabats.com",
            "https://www.mangakakalot.gg",
            "https://www.mangakakalove.com",
            "https://www.natomanga.com",
            "https://www.kunmanga.co.uk",
        ):
            _add(site)
    elif "hamreus.com" in host:
        _add("https://www.manhuagui.com")
    elif "hivetoon.com" in host or "storage.hivetoon" in host:
        _add("https://hivetoons.org")
    elif "mangapicgallery" in host or "cspiclink" in low_url:
        _add("https://www.mangago.me")
    elif "omegascans" in host:
        _add("https://omegascans.org")
    elif "cdnxyz" in host:
        _add("https://vymanga.net")
    elif "tapas.io" in host:
        _add("https://tapas.io")
    elif "mangakatana" in host:
        _add("https://mangakatana.com")

    return candidates


def _session_user_agent(session: requests.Session | None) -> str:
    if session is None:
        return DEFAULT_UA
    try:
        ua = session.headers.get("User-Agent")
        if ua:
            return str(ua)
    except Exception:
        pass
    return DEFAULT_UA


def _blocked_image_host(hostname: str) -> bool:
    host = (hostname or "").lower().strip("[]")
    if not host or host in ("localhost", "0.0.0.0", "127.0.0.1", "::1", "0"):
        return True
    if host.startswith(("10.", "192.168.", "169.254.", "0.")):
        return True
    if host.startswith("127."):
        return True
    if host.startswith("172."):
        parts = host.split(".")
        if len(parts) >= 2 and parts[1].isdigit() and 16 <= int(parts[1]) <= 31:
            return True
    return False


_MAX_IMAGE_BODY_BYTES = 12 * 1024 * 1024


def _read_response_body_capped(resp, max_bytes: int = _MAX_IMAGE_BODY_BYTES):
    return _read_image_body_capped(resp, max_bytes=max_bytes)


def _safe_session_get(sess, url: str, *, timeout, headers, max_redirects: int = 8, stream: bool = False):
    current = str(url or "").strip()
    for _ in range(max_redirects + 1):
        if not current:
            return None
        resp = get_pinned_public_response(
            sess,
            current,
            timeout=timeout,
            headers=headers,
            stream=stream,
        )
        if resp is None:
            return None
        if resp.status_code in (301, 302, 303, 307, 308):
            location = resp.headers.get("Location") or resp.headers.get("location")
            try:
                resp.close()
            except Exception:
                pass
            if not location:
                return None
            current = urljoin(current, location)
            continue
        return resp
    return None


def download_image_with_sessions(
    sessions: list[requests.Session | None],
    url: str,
    *,
    referer: str,
    origin: str | None = None,
    timeout: float | int = 8,
    site_hint: str = "",
    extra_referers: Iterable[str] | None = None,
) -> dict:
    payload: dict = {
        "ok": False,
        "status_code": 0,
        "content_type": "",
        "data": "",
    }

    if not url or str(url).startswith("data:"):
        return payload

    parsed = urlparse(str(url))
    if parsed.scheme not in ("http", "https"):
        return payload
    if _blocked_image_host(parsed.hostname or "") or is_ssrf_blocked_url(url):
        return payload

    active_sessions = [s for s in sessions if s is not None]
    if not active_sessions:
        return payload

    referers = _image_referer_candidates(url, referer, origin, extra_referers)
    if referers:
        referers = [referers[0]] + [r for r in referers[1:] if r != referers[0]]
    user_agent = _session_user_agent(active_sessions[0])
    base_headers = {
        "User-Agent": user_agent,
        "Accept": "image/webp,image/apng,image/png,image/jpeg,image/*,*/*;q=0.8",
        "Accept-Language": "en-US,en;q=0.9",
        "Sec-Fetch-Dest": "image",
        "Sec-Fetch-Mode": "no-cors",
    }

    attempts: list[tuple[requests.Session, str]] = []
    if referers:
        attempts.append((active_sessions[0], referers[0]))
        for ref in referers:
            for sess in active_sessions:
                if sess is active_sessions[0] and ref == referers[0]:
                    continue
                attempts.append((sess, ref))
    else:
        attempts.append((active_sessions[0], referer or ""))

    last_status = 0
    for sess, ref in attempts:
        headers = dict(base_headers)
        if ref:
            headers["Referer"] = ref
        if origin:
            headers["Origin"] = origin.rstrip("/")
        try:
            resp = _safe_session_get(
                sess, url, timeout=timeout, headers=headers, max_redirects=4, stream=True
            )
            if resp is None:
                continue
            last_status = int(resp.status_code)
            content_type = (resp.headers.get("Content-Type") or "").strip()
            if last_status in (403, 429, 503):
                try:
                    blocked = is_cloudflare_block(resp)
                except Exception:
                    blocked = False
                if blocked:
                    try:
                        resp.close()
                    except Exception:
                        pass
                    payload["status_code"] = last_status
                    payload["error"] = "Cloudflare blocked request"
                    return payload
            body = _read_response_body_capped(resp) if last_status < 400 else None
            try:
                resp.close()
            except Exception:
                pass
            if (
                body is None
                or last_status >= 400
                or not is_supported_image_payload(body, content_type)
            ):
                if body is None and last_status < 400:
                    payload["status_code"] = last_status
                    payload["error"] = "image exceeds size limit"
                continue
            payload["ok"] = True
            payload["status_code"] = last_status
            payload["content_type"] = content_type
            payload["data"] = base64.b64encode(body).decode("ascii")
            return payload
        except Exception:
            continue

    payload["status_code"] = last_status
    return payload


def get_cf_state_info(site_tag: str, extra_cookie_names: Iterable[str] | None = None) -> dict:
    info: dict = {
        "site": site_tag,
        "files": [],
        "cookie_count": 0,
        "has_clearance": False,
        "age_seconds": None,
    }
    snapshot = _select_cf_state(site_tag, extra_cookie_names)
    if snapshot is None:
        return info

    now = datetime.now(timezone.utc)
    info["files"] = [snapshot.file_name]
    active_records = _active_cookie_records(snapshot, snapshot.origin_host)
    info["cookie_count"] = len(active_records)
    info["has_clearance"] = any(record.name.lower() == "cf_clearance" for record in active_records)
    if snapshot.saved_at:
        info["age_seconds"] = max(0, int((now - snapshot.saved_at).total_seconds()))
    return info


def _cloudflare_error_payload(value: dict) -> bool:
    code = str(value.get("errorCode") or value.get("error_code") or "").strip().lower()
    kind = str(
        value.get("errorType") or value.get("error_type") or value.get("type") or ""
    ).strip().lower()
    return code == "cloudflare_blocked" or kind in {"cloudflareblockederror", "cloudflare_blocked"}


def _false_empty_catalog(value) -> bool:
    if value is None:
        return True
    if isinstance(value, (list, tuple, set, str, bytes, bytearray)):
        return len(value) == 0
    if not isinstance(value, dict):
        return False
    if _cloudflare_error_payload(value):
        return True
    if value.get("ok") is False:
        return False
    error = value.get("error")
    if error is not None and str(error).strip():
        return False
    nested = value.get("_error")
    if nested not in (None, "", {}):
        return False
    if not value:
        return True
    if "supported" in value and not bool(value.get("supported")):
        comments = value.get("comments") or []
        return not isinstance(comments, list) or len(comments) == 0
    row_keys = ("updated", "popular", "featured", "cards", "comments", "catalog", "items")
    present = [key for key in row_keys if key in value]
    if not present:
        return False
    for key in present:
        rows = value.get(key)
        if isinstance(rows, list) and rows:
            return False
    return True


def blocked_empty_result(result) -> bool:
    """True when a challenge was swallowed and the catalog is a false empty."""
    seen = consume_cloudflare_block()
    return bool(seen and _false_empty_catalog(result))


_DROPPED_CACHE_IDS: dict[int, None] = {}
_DROPPED_CACHE_LOCK = threading.Lock()
_DROPPED_CACHE_LIMIT = 256


def _mark_dropped_cache_value(value) -> None:
    ident = id(value)
    with _DROPPED_CACHE_LOCK:
        _DROPPED_CACHE_IDS[ident] = None
        while len(_DROPPED_CACHE_IDS) > _DROPPED_CACHE_LIMIT:
            _DROPPED_CACHE_IDS.pop(next(iter(_DROPPED_CACHE_IDS)), None)


def _dropped_cache_value(value) -> bool:
    with _DROPPED_CACHE_LOCK:
        return id(value) in _DROPPED_CACHE_IDS


def _unmark_dropped_cache_value(value) -> None:
    with _DROPPED_CACHE_LOCK:
        _DROPPED_CACHE_IDS.pop(id(value), None)


def _cloudflare_cache_drop(value) -> bool:
    if not _false_empty_catalog(value):
        return False
    if _dropped_cache_value(value) or cloudflare_block_seen():
        _mark_dropped_cache_value(value)
        return True
    return False


def _install_cache_block_guard() -> None:
    try:
        from . import cache as cache_mod
    except Exception:
        return
    memory_set = cache_mod.CacheManager._memory_set
    if getattr(memory_set, "_nf10_cf_guard", False):
        return
    set_checked = cache_mod.CacheManager._set_checked

    def guarded_memory_set(self, cache_key, expires_at, value):
        if _cloudflare_cache_drop(value):
            return None
        return memory_set(self, cache_key, expires_at, value)

    def guarded_set_checked(self, method_name, scraper_name, value, *args, _cache_key=None, **kwargs):
        if _cloudflare_cache_drop(value):
            _unmark_dropped_cache_value(value)
            return None
        return set_checked(
            self,
            method_name,
            scraper_name,
            value,
            *args,
            _cache_key=_cache_key,
            **kwargs,
        )

    guarded_memory_set._nf10_cf_guard = True
    guarded_set_checked._nf10_cf_guard = True
    cache_mod.CacheManager._memory_set = guarded_memory_set
    cache_mod.CacheManager._set_checked = guarded_set_checked


_install_cache_block_guard()


_HOME_CAPTURE_MAX_AGE_SECONDS = 15 * 60
_HOME_CAPTURE_MAX_BYTES = 2_500_000
_HOME_CAPTURE_MAX_PAGES = 3
_HOME_CAPTURE_MAX_HTML_CHARS = 700_000
_HOME_FILE_NAME_RE = re.compile(r"^cf_home_[a-z0-9][a-z0-9_.-]{0,127}\.json$", re.IGNORECASE)
_SITE_TAG_RE = re.compile(r"^[a-z0-9][a-z0-9_.-]{0,127}$")
_CAPTURE_CHALLENGE_MARKERS = (
    "just a moment",
    "cf-browser-verification",
    "challenge-platform",
    "cf-challenge",
    "attention required",
    "checking your browser",
)


def _comparable_host(host: str) -> str:
    text = (host or "").strip().lower().rstrip(".")
    if text.startswith("www."):
        return text[4:]
    return text


def _capture_html_is_challenge(html: str) -> bool:
    sample = html[:16000].lower()
    return any(marker in sample for marker in _CAPTURE_CHALLENGE_MARKERS)


def load_cleared_home_pages(site: str, expected_host: str) -> list[dict]:
    """Read listing HTML saved by the cleared WebView. Empty when missing or untrusted."""
    tag = (site or "").strip().lower()
    expected = _comparable_host(expected_host)
    if not _SITE_TAG_RE.fullmatch(tag) or not expected:
        return []
    file_name = f"cf_home_{tag}.json"
    if not _HOME_FILE_NAME_RE.fullmatch(file_name):
        return []
    path = os.path.join(_get_nf10_dir(), file_name)
    if os.path.basename(path) != file_name:
        return []
    try:
        if os.path.getsize(path) > _HOME_CAPTURE_MAX_BYTES:
            return []
        with open(path, "rb") as handle:
            blob = handle.read(_HOME_CAPTURE_MAX_BYTES + 1)
    except OSError:
        return []
    if len(blob) > _HOME_CAPTURE_MAX_BYTES:
        return []
    try:
        raw = blob.decode("utf-8")
    except UnicodeDecodeError:
        return []
    try:
        data = json.loads(raw)
    except json.JSONDecodeError:
        return []
    if not isinstance(data, dict):
        return []
    if str(data.get("site") or "").strip().lower() != tag:
        return []
    saved_at = _parse_saved_at(data)
    if saved_at is None:
        return []
    age = (datetime.now(timezone.utc) - saved_at).total_seconds()
    if age < -120 or age > _HOME_CAPTURE_MAX_AGE_SECONDS:
        return []
    pages = data.get("pages")
    if not isinstance(pages, list):
        return []
    kept: list[dict] = []
    for page in pages[:_HOME_CAPTURE_MAX_PAGES]:
        if not isinstance(page, dict):
            continue
        url = str(page.get("url") or "").strip()
        html = page.get("html")
        if not isinstance(html, str) or not html or len(html) > _HOME_CAPTURE_MAX_HTML_CHARS:
            continue
        parsed = urlparse(url)
        if parsed.scheme not in {"http", "https"}:
            continue
        if _comparable_host(parsed.hostname or "") != expected:
            continue
        if _capture_html_is_challenge(html):
            continue
        kept.append({"url": url, "html": html})
    return kept


def home_sections_from_rows(updated, popular=None) -> dict | None:
    def _rows(value) -> list:
        if not isinstance(value, list):
            return []
        out = []
        for row in value:
            if isinstance(row, dict) and str(row.get("id") or "").strip():
                out.append(row)
        return out

    updated_rows = _rows(updated)
    popular_rows = _rows(popular) if popular is not None else updated_rows[:15]
    if not updated_rows and not popular_rows:
        return None
    featured = (popular_rows or updated_rows)[:12]
    return {
        "updated": updated_rows,
        "popular": popular_rows or updated_rows[:15],
        "featured": featured,
    }


_PAGE_FILE_NAME_RE = re.compile(
    r"^cf_page_[a-z0-9][a-z0-9_.-]{0,127}_[0-9a-f]{20}\.json$",
    re.IGNORECASE,
)
_PAGE_CAPTURE_MAX_HTML_CHARS = 1_500_000


def canonical_cleared_page_url(url: str) -> str:
    parsed = urlparse((url or "").strip())
    host = _comparable_host(parsed.hostname or "")
    if parsed.scheme not in {"http", "https"} or not host:
        return ""
    path = parsed.path or "/"
    if not path.startswith("/"):
        path = "/" + path
    if not path.endswith("/"):
        path += "/"
    return f"https://{host}{path}"


def cleared_page_filename(site: str, url: str) -> str:
    tag = (site or "").strip().lower()
    canonical = canonical_cleared_page_url(url)
    if not _SITE_TAG_RE.fullmatch(tag) or not canonical:
        return ""
    digest = hashlib.sha256(canonical.encode("utf-8")).hexdigest()[:20]
    name = f"cf_page_{tag}_{digest}.json"
    if not _PAGE_FILE_NAME_RE.fullmatch(name):
        return ""
    return name


def load_cleared_page(site: str, expected_host: str, url: str) -> str:
    """Return HTML saved from the cleared WebView for one page, or an empty string."""
    file_name = cleared_page_filename(site, url)
    expected = _comparable_host(expected_host)
    canonical = canonical_cleared_page_url(url)
    if not file_name or not expected or not canonical:
        return ""
    if _comparable_host(urlparse(canonical).hostname or "") != expected:
        return ""
    path = os.path.join(_get_nf10_dir(), file_name)
    if os.path.basename(path) != file_name:
        return ""
    try:
        if os.path.getsize(path) > _HOME_CAPTURE_MAX_BYTES:
            return ""
        with open(path, "rb") as handle:
            blob = handle.read(_HOME_CAPTURE_MAX_BYTES + 1)
    except OSError:
        return ""
    if len(blob) > _HOME_CAPTURE_MAX_BYTES:
        return ""
    try:
        raw = blob.decode("utf-8")
    except UnicodeDecodeError:
        return ""
    try:
        data = json.loads(raw)
    except json.JSONDecodeError:
        return ""
    if not isinstance(data, dict):
        return ""
    if str(data.get("site") or "").strip().lower() != (site or "").strip().lower():
        return ""
    if canonical_cleared_page_url(str(data.get("url") or "")) != canonical:
        return ""
    saved_at = _parse_saved_at(data)
    if saved_at is None:
        return ""
    age = (datetime.now(timezone.utc) - saved_at).total_seconds()
    if age < -120 or age > _HOME_CAPTURE_MAX_AGE_SECONDS:
        return ""
    html = data.get("html")
    if not isinstance(html, str) or not html or len(html) > _PAGE_CAPTURE_MAX_HTML_CHARS:
        return ""
    if _capture_html_is_challenge(html):
        return ""
    return html
