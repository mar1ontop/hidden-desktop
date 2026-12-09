import base64
import gzip
import http.client
import io
import ipaddress
import re
import socket
import ssl
import threading
import time
from collections import OrderedDict
from html import unescape
from urllib.parse import parse_qsl, urlencode, urljoin, urlparse, urlunparse

import requests
from requests.adapters import HTTPAdapter

from ._errors import CloudflareBlockedError

try:
    from urllib3.exceptions import MaxRetryError, ResponseError
    from urllib3.util.retry import Retry
except Exception:
    MaxRetryError = None
    ResponseError = None
    Retry = None


_PERF_HEADERS = {
    "Accept-Encoding": "gzip, deflate",
    "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
    "Connection": "keep-alive",
}

NON_CONTENT_IMAGE_SKIP = (
    "logo",
    "avatar",
    "icon",
    "favicon",
    "thumbnail",
    "banner",
    "ads",
    "/wp-content/themes/",
    "/wp-content/plugins/",
    "bg-search.",
    "loading6.svg",
    "loading_api_transparent",
    "gravatar.com",
    "/static/images/",
    "broken_image",
    "site-logo",
    "apple-touch-icon",
    "android-chrome",
    "mstile-",
)

_MANGA_ROOT_HREF_RE = re.compile(r"(?:https?://[^/]+)?/manga/([^/]+)/?$", re.I)
_SSRF_DNS_CACHE_TTL_SECONDS = 20.0
_SSRF_DNS_CACHE_MAX_ENTRIES = 256
# getaddrinfo ignores the socket timeout on Windows. A stalled nameserver must not
# outlive the call that is waiting to decide whether a URL is safe to request.
_SSRF_DNS_LOOKUP_SECONDS = 5.0
_SSRF_DNS_CACHE: OrderedDict[str, tuple[float, bool]] = OrderedDict()
_SSRF_DNS_CACHE_LOCK = threading.Lock()


_PINNED_SSL_CONTEXT: ssl.SSLContext | None = None
_PINNED_SSL_LOCK = threading.Lock()


def _pinned_ssl_context() -> ssl.SSLContext:
    """Share one CA-loaded context across pinned connections (thread-safe)."""
    global _PINNED_SSL_CONTEXT
    if _PINNED_SSL_CONTEXT is None:
        with _PINNED_SSL_LOCK:
            if _PINNED_SSL_CONTEXT is None:
                _PINNED_SSL_CONTEXT = ssl.create_default_context(
                    cafile=requests.certs.where()
                )
    return _PINNED_SSL_CONTEXT


class _PinnedHttpsConnection(http.client.HTTPSConnection):
    def __init__(self, address: str, port: int, server_hostname: str, timeout: float):
        super().__init__(
            address, port=port, timeout=timeout, context=_pinned_ssl_context()
        )
        self._server_hostname = server_hostname

    def connect(self):
        http.client.HTTPConnection.connect(self)
        if self._tunnel_host:
            self._tunnel()
        self.sock = self._context.wrap_socket(
            self.sock,
            server_hostname=self._server_hostname,
        )


_MAX_PINNED_RESPONSE_BYTES = 12 * 1024 * 1024


def _read_limited_bytes(read, max_bytes: int) -> bytes:
    chunks = []
    total = 0
    limit = max(0, int(max_bytes)) + 1
    while total < limit:
        chunk = read(min(65536, limit - total))
        if not chunk:
            break
        chunks.append(chunk)
        total += len(chunk)
    return b"".join(chunks)


class _PinnedHttpResponse:
    def __init__(self, connection, response, url: str):
        self._connection = connection
        self._response = response
        self.status_code = int(response.status)
        self.headers = requests.structures.CaseInsensitiveDict(response.getheaders())
        self.url = url
        self._content = None

    def _load_content(self) -> bytes:
        if self._content is None:
            self._content = _read_limited_bytes(self._response.read, _MAX_PINNED_RESPONSE_BYTES)
        return self._content

    @property
    def content(self):
        return self._load_content()

    def iter_content(self, chunk_size: int = 64 * 1024):
        body = self._load_content()
        step = max(1, int(chunk_size or 65536))
        for offset in range(0, len(body), step):
            yield body[offset:offset + step]

    def close(self):
        try:
            self._response.close()
        finally:
            self._connection.close()

class TimeoutPolicy:
    PAGE_FETCH_SECONDS = 12.0
    FETCH_ATTEMPTS = 2
    TRANSIENT_RETRY_SLEEP_SECONDS = 0.12
    MAX_RETRY_AFTER_SECONDS = 30.0


def parse_retry_after_seconds(headers, default=2.0, cap_seconds=None):
    cap = TimeoutPolicy.MAX_RETRY_AFTER_SECONDS if cap_seconds is None else cap_seconds
    try:
        raw = (headers or {}).get("Retry-After", "")
        value = float(str(raw).strip().split(",")[0])
        if 0 < value <= cap:
            return value
    except (TypeError, ValueError, AttributeError):
        pass
    return default


def node_text_or_meta_content(node) -> str:
    if node is None:
        return ""
    if getattr(node, "name", None) == "meta":
        return (node.get("content") or "").strip()
    get_text = getattr(node, "get_text", None)
    if callable(get_text):
        return get_text(" ", strip=True)
    return ""


def manga_slug_from_href(href: str) -> str | None:
    match = _MANGA_ROOT_HREF_RE.search((href or "").strip())
    if not match:
        return None
    slug = match.group(1).strip()
    if not slug or slug.endswith(".html"):
        return None
    return slug


def normalize_asset_url(url: str, base_url: str = "") -> str:
    value = (url or "").strip()
    if not value:
        return ""
    if value.startswith("//"):
        return "https:" + value
    if value.startswith(("http://", "https://")):
        return value
    if base_url:
        return urljoin(base_url.rstrip("/") + "/", value.lstrip("/"))
    return value


_NON_CONTENT_IMAGE_RE = re.compile(
    "|".join(
        ("" if not tok[0].isalnum() else r"(?<![0-9a-z])")
        + re.escape(tok)
        + ("" if not tok[-1].isalnum() else r"(?![0-9a-z])")
        for tok in NON_CONTENT_IMAGE_SKIP
        if tok
    ),
    re.I,
)


def is_non_content_image(url: str) -> bool:
    return bool(_NON_CONTENT_IMAGE_RE.search(url or ""))


_WP_RESIZE_SUFFIX_RE = re.compile(r"-\d{2,4}x\d{2,4}(\.(?:webp|png|jpe?g))(?=\?|$)", re.I)
_LOW_RES_QUERY_KEYS = ("w", "width", "h", "height", "resize", "fit", "quality", "q")
_LOW_RES_PATH_TOKENS = ("/thumb/", "/thumbnail/", "/small/", "/preview/")


def _strip_wp_resize_suffix(url: str) -> str:
    return _WP_RESIZE_SUFFIX_RE.sub(r"\1", url)


def is_low_res_image_url(url: str) -> bool:
    lowered = (url or "").lower().strip()
    if not lowered:
        return True
    if is_non_content_image(lowered):
        return True
    if _WP_RESIZE_SUFFIX_RE.search(lowered):
        return True
    if any(token in lowered for token in _LOW_RES_PATH_TOKENS):
        return True
    return False


def _strip_low_res_query_params(url: str) -> str:
    parsed = urlparse(url)
    if not parsed.query:
        return url
    kept = []
    for key, value in parse_qsl(parsed.query, keep_blank_values=True):
        if key.lower() in _LOW_RES_QUERY_KEYS:
            continue
        kept.append((key, value))
    return urlunparse(parsed._replace(query=urlencode(kept)))


_THUMB_PATH_TOKEN_RE = re.compile(r"/(?:thumb|thumbnail|small|preview)/", re.I)


def upgrade_page_url_quality(url: str) -> str:
    value = normalize_asset_url((url or "").strip())
    if not value:
        return ""
    upgraded = _strip_low_res_query_params(value)
    upgraded = _strip_wp_resize_suffix(upgraded)
    return _THUMB_PATH_TOKEN_RE.sub("/", upgraded)


_TMDB_RESIZE_RE = re.compile(r"/t/p/(?:w\d+|w\d+_and_h\d+_[a-z]+)/", re.I)
_MAL_RESIZE_RE = re.compile(r"/r/\d+x\d+/", re.I)


_COVER_QUERY_STRIP_RE = re.compile(r"[?&](?:strip|ssl)=[^&]+", re.I)
_QUERY_AMP_FIX_RE = re.compile(r"\?&+")
_TRAILING_QUERY_RE = re.compile(r"[?&]$")


def upgrade_cover_url(url: str, base_url: str = "") -> str:
    value = normalize_asset_url((url or "").strip(), base_url=base_url)
    if not value:
        return ""

    lowered = value.lower()

    if "image.tmdb.org" in lowered:
        value = _TMDB_RESIZE_RE.sub("/t/p/w780/", value)

    if "cdn.myanimelist.net" in lowered:
        value = _MAL_RESIZE_RE.sub("/", value)

    value = _strip_low_res_query_params(value)
    value = _COVER_QUERY_STRIP_RE.sub("", value)
    value = _QUERY_AMP_FIX_RE.sub("?", value)
    value = _TRAILING_QUERY_RE.sub("", value)

    return _strip_wp_resize_suffix(value)


_CGNAT_NETWORK = ipaddress.ip_network("100.64.0.0/10")


def _is_blocked_ip_address(addr) -> bool:
    try:
        mapped = getattr(addr, "ipv4_mapped", None)
        if mapped is not None:
            addr = mapped
        return bool(
            addr.is_private
            or addr.is_loopback
            or addr.is_link_local
            or addr.is_reserved
            or addr.is_multicast
            or addr.is_unspecified
            or (isinstance(addr, ipaddress.IPv4Address)
                and addr in _CGNAT_NETWORK)
        )
    except Exception:
        return True


_NUMERIC_IPV4_WIDTHS = {1: (32,), 2: (8, 24), 3: (8, 8, 16), 4: (8, 8, 8, 8)}


def _normalize_numeric_ipv4(host: str) -> str | None:
    parts = (host or "").strip().rstrip(".").split(".")
    widths = _NUMERIC_IPV4_WIDTHS.get(len(parts))
    if widths is None:
        return None
    values = []
    for part in parts:
        text = part.strip().lower()
        if not text or "_" in text:
            return None
        try:
            if text.startswith("0x") and len(text) > 2:
                values.append(int(text, 16))
            elif len(text) > 1 and text.startswith("0") and text.isdigit():
                values.append(int(text, 8))
            elif text.isdigit():
                values.append(int(text, 10))
            else:
                return None
        except ValueError:
            return None
    if any(value < 0 or value >= (1 << width) for value, width in zip(values, widths)):
        return None
    packed = 0
    for value, width in zip(values, widths):
        packed = (packed << width) | value
    return str(ipaddress.IPv4Address(packed))


def is_blocked_literal_url(url: str) -> bool:
    try:
        parsed = urlparse(url or "")
        if parsed.scheme not in ("http", "https"):
            return False
        host = (parsed.hostname or "").strip().rstrip(".")
        if not host:
            return False
        lowered = host.lower()
        if lowered in ("localhost", "0") or lowered.endswith(
            (".local", ".internal", ".localhost")
        ):
            return True
        try:
            address = ipaddress.ip_address(lowered)
        except ValueError:
            if lowered.isdigit():
                try:
                    address = ipaddress.IPv4Address(int(lowered))
                except ValueError:
                    return False
            else:
                normalized = _normalize_numeric_ipv4(lowered)
                if normalized is None:
                    return False
                address = ipaddress.IPv4Address(normalized)
        return _is_blocked_ip_address(address)
    except Exception:
        return False


def _getaddrinfo_bounded(hostname: str, timeout: float = _SSRF_DNS_LOOKUP_SECONDS):
    outcome: dict = {}

    def resolve() -> None:
        try:
            outcome["infos"] = socket.getaddrinfo(hostname, None)
        except Exception as exc:
            outcome["error"] = exc

    worker = threading.Thread(target=resolve, name="nf10-ssrf-dns", daemon=True)
    worker.start()
    worker.join(max(0.1, float(timeout or _SSRF_DNS_LOOKUP_SECONDS)))
    if worker.is_alive():
        raise TimeoutError("dns lookup timed out")
    if "error" in outcome:
        raise outcome["error"]
    return outcome.get("infos") or []


def _resolve_public_host_ips(hostname: str) -> list[str]:
    host = (hostname or "").strip().strip("[]")
    if not host:
        return []

    try:
        address = ipaddress.ip_address(host)
        return [] if _is_blocked_ip_address(address) else [str(address)]
    except ValueError:
        pass

    try:
        infos = _getaddrinfo_bounded(host)
    except Exception:
        return []

    resolved: list[str] = []
    for info in infos:
        try:
            address = ipaddress.ip_address(info[4][0])
        except Exception:
            return []
        if _is_blocked_ip_address(address):
            return []
        normalized = str(address)
        if normalized not in resolved:
            resolved.append(normalized)
    return resolved


def _host_header(hostname: str, port: int, scheme: str) -> str:
    host = hostname if ":" not in hostname else f"[{hostname}]"
    if (scheme == "https" and port == 443) or (scheme == "http" and port == 80):
        return host
    return f"{host}:{port}"


def get_pinned_public_response(session, url: str, *, timeout, headers=None, stream: bool = False):
    parsed = urlparse(str(url or "").strip())
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        return None

    try:
        port = parsed.port or (443 if parsed.scheme == "https" else 80)
    except ValueError:
        return None

    addresses = _resolve_public_host_ips(parsed.hostname)
    if not addresses:
        return None

    prepare_request = getattr(session, "prepare_request", None)
    if not callable(prepare_request):
        try:
            return session.get(
                url,
                allow_redirects=False,
                timeout=timeout,
                headers=headers or {},
                stream=stream,
            )
        except Exception:
            return None

    try:
        prepared = prepare_request(requests.Request("GET", url, headers=headers or {}))
    except Exception:
        return None

    prepared.headers["Host"] = _host_header(parsed.hostname, port, parsed.scheme)
    prepared.headers["Accept-Encoding"] = "identity"
    request_path = parsed.path or "/"
    if parsed.params:
        request_path += ";" + parsed.params
    if parsed.query:
        request_path += "?" + parsed.query

    for address in addresses:
        connection = None
        try:
            if parsed.scheme == "https":
                connection = _PinnedHttpsConnection(
                    address,
                    port,
                    parsed.hostname,
                    timeout,
                )
            else:
                connection = http.client.HTTPConnection(address, port=port, timeout=timeout)

            connection.request("GET", request_path, headers=dict(prepared.headers))
            response = connection.getresponse()
            return _PinnedHttpResponse(connection, response, url)
        except Exception:
            if connection is not None:
                try:
                    connection.close()
                except Exception:
                    pass
    return None


def is_ssrf_blocked_url(url: str) -> bool:
    parsed = urlparse(url or "")
    if parsed.scheme not in ("http", "https"):
        return True
    hostname = (parsed.hostname or "").lower().strip("[]")
    if not hostname or hostname in ("localhost", "0.0.0.0", "::1", "0"):
        return True
    if hostname.endswith(".local") or hostname.endswith(".internal"):
        return True

    try:
        addr = ipaddress.ip_address(hostname)
        return _is_blocked_ip_address(addr)
    except ValueError:
        pass

    normalized = _normalize_numeric_ipv4(hostname)
    if normalized is not None:
        return _is_blocked_ip_address(ipaddress.IPv4Address(normalized))

    now = time.monotonic()
    cache_key = hostname
    with _SSRF_DNS_CACHE_LOCK:
        cached = _SSRF_DNS_CACHE.get(cache_key)
        if cached is not None and now < cached[0]:
            _SSRF_DNS_CACHE.move_to_end(cache_key)
            return cached[1]

    blocked = True
    try:
        infos = _getaddrinfo_bounded(hostname)
        if infos:
            blocked = False
            for info in infos:
                try:
                    addr = ipaddress.ip_address(info[4][0])
                except Exception:
                    blocked = True
                    break
                if _is_blocked_ip_address(addr):
                    blocked = True
                    break
    except Exception:
        # DNS failure stays blocked. Redirects must not pass on resolution failure.
        blocked = True

    with _SSRF_DNS_CACHE_LOCK:
        _SSRF_DNS_CACHE[cache_key] = (now + _SSRF_DNS_CACHE_TTL_SECONDS, blocked)
        _SSRF_DNS_CACHE.move_to_end(cache_key)
        while len(_SSRF_DNS_CACHE) > _SSRF_DNS_CACHE_MAX_ENTRIES:
            _SSRF_DNS_CACHE.popitem(last=False)
    return blocked


_SOUP_PARSER = "html.parser"
try:
    import lxml

    _SOUP_PARSER = "lxml"
except Exception:
    pass


def soup_parser() -> str:
    return _SOUP_PARSER


_MAX_PAGE_BODY_BYTES = 12 * 1024 * 1024


def make_soup(markup, features: str | None = None, parse_only=None):
    from bs4 import BeautifulSoup

    if isinstance(markup, (str, bytes, bytearray)) and len(markup) > _MAX_PAGE_BODY_BYTES:
        markup = ""
    return BeautifulSoup(markup or "", features or _SOUP_PARSER, parse_only=parse_only)


def _gzip_decompress_capped(raw: bytes, max_bytes: int):
    limit = max(0, int(max_bytes)) + 1
    try:
        with gzip.GzipFile(fileobj=io.BytesIO(raw)) as handle:
            chunks = []
            total = 0
            while total < limit:
                chunk = handle.read(min(65536, limit - total))
                if not chunk:
                    break
                chunks.append(chunk)
                total += len(chunk)
            if total > max_bytes:
                return None
            return b"".join(chunks)
    except Exception:
        return None


def response_text(resp) -> str:
    if resp is None:
        return ""
    try:
        raw = getattr(resp, "content", None) or b""
        if isinstance(raw, (bytes, bytearray)) and raw:
            if len(raw) > _MAX_PAGE_BODY_BYTES:
                return ""
            if raw[:2] == b"\x1f\x8b":
                inflated = _gzip_decompress_capped(bytes(raw), _MAX_PAGE_BODY_BYTES)
                if inflated is None:
                    return ""
                raw = inflated
            text = bytes(raw).decode("utf-8", errors="replace")
            if len(text) > _MAX_PAGE_BODY_BYTES:
                return ""
            return text
    except Exception:
        pass
    try:
        text = getattr(resp, "text", None) or ""
        if len(text) > _MAX_PAGE_BODY_BYTES:
            return ""
        return text
    except Exception:
        return ""


_TAG_RE = re.compile(r"<[^>]+>")
_WS_COLLAPSE_RE = re.compile(r"\s+")


def strip_html_fast(value: str | None) -> str:
    text = _TAG_RE.sub(" ", str(value or ""))
    text = unescape(text)
    return _WS_COLLAPSE_RE.sub(" ", text).strip()


def last_srcset_candidate(srcset) -> str:
    candidates: list[str] = []
    for item in str(srcset or "").split(","):
        token = item.strip()
        if not token:
            continue
        pieces = token.split()
        if pieces:
            candidates.append(pieces[0])
    return candidates[-1] if candidates else ""


def descramble_mangago_image(body: bytes, desckey: str, cols: int) -> bytes:
    try:
        from PIL import Image
        import io
    except ImportError:
        return body

    try:
        cols = int(cols)
        if cols < 1 or cols > 100:
            return body
        img = Image.open(io.BytesIO(body))
        fmt = (img.format or "JPEG").upper()
        mode = "RGBA" if fmt == "PNG" and img.mode in ("RGBA", "LA") else "RGB"
        img = img.convert(mode)
        w, h = img.size
        block_w = w // cols
        block_h = h // cols
        if block_w <= 0 or block_h <= 0:
            return body

        parts = [p for p in str(desckey or "").split("a") if p.isdigit()]
        matrix = [int(p) for p in parts]
        needed = cols * cols
        if len(matrix) < needed:
            matrix = list(range(needed))
        else:
            matrix = matrix[:needed]

        result = Image.new(mode, (w, h))
        for i in range(needed):
            src_row, src_col = divmod(i, cols)
            dst_idx = matrix[i]
            if not isinstance(dst_idx, int) or dst_idx < 0 or dst_idx >= needed:
                dst_idx = i
            dst_row, dst_col = divmod(dst_idx, cols)
            src_box = (
                src_col * block_w,
                src_row * block_h,
                (src_col + 1) * block_w,
                (src_row + 1) * block_h,
            )
            dst_box = (
                dst_col * block_w,
                dst_row * block_h,
                (dst_col + 1) * block_w,
                (dst_row + 1) * block_h,
            )
            result.paste(img.crop(src_box), dst_box)

        out = io.BytesIO()
        save_fmt = "PNG" if fmt == "PNG" else "JPEG"
        result.save(out, format=save_fmt, quality=95)
        return out.getvalue()
    except Exception:
        return body


_MAX_IMAGE_BODY_BYTES = 12 * 1024 * 1024


def is_supported_image_payload(body: bytes | bytearray, content_type: str = "") -> bool:
    if not isinstance(body, (bytes, bytearray)) or len(body) < 12:
        return False

    raw = bytes(body)
    mime = (content_type or "").split(";", 1)[0].strip().lower()
    if mime and not mime.startswith("image/"):
        return False

    head = raw[:16]
    return any((
        head.startswith(b"\x89PNG\r\n\x1a\n"),
        head.startswith(b"\xff\xd8\xff"),
        head.startswith((b"GIF87a", b"GIF89a")),
        head.startswith(b"RIFF") and head[8:12] == b"WEBP",
        head.startswith(b"BM"),
        len(raw) >= 12 and raw[4:8] == b"ftyp" and raw[8:12] in {b"avif", b"avis"},
    ))


def _read_image_body_capped(resp, max_bytes: int = _MAX_IMAGE_BODY_BYTES):
    try:
        content_length = resp.headers.get("Content-Length") or resp.headers.get("content-length")
        if content_length is not None and str(content_length).isdigit():
            if int(content_length) > max_bytes:
                try:
                    resp.close()
                except Exception:
                    pass
                return None
    except Exception:
        pass

    try:
        if hasattr(resp, "iter_content"):
            buf = bytearray()
            deadline = time.monotonic() + 30.0
            try:
                for chunk in resp.iter_content(64 * 1024):
                    if not chunk:
                        continue
                    buf.extend(chunk)
                    if len(buf) > max_bytes:
                        try:
                            resp.close()
                        except Exception:
                            pass
                        return None
                    if time.monotonic() > deadline:
                        try:
                            resp.close()
                        except Exception:
                            pass
                        return None
                return bytes(buf)
            except Exception:
                # The capped stream already failed. Falling through to resp.content
                # reads the rest of the body with no limit.
                try:
                    resp.close()
                except Exception:
                    pass
                return None

        data = getattr(resp, "content", None)
        if data is None:
            return None
        if len(data) > max_bytes:
            return None
        return data
    except Exception:
        return None


def normalize_chapter_page_urls(pages: list) -> list:
    ordered: list[str] = []
    seen: set[str] = set()
    for raw in pages or []:
        candidate = upgrade_page_url_quality(str(raw or "").strip())
        if not candidate or candidate in seen:
            continue
        if is_low_res_image_url(candidate):
            continue
        seen.add(candidate)
        ordered.append(candidate)
    return ordered


_CF_BLOCK_PREDICATE = None


def _cf_block_predicate():
    global _CF_BLOCK_PREDICATE
    if _CF_BLOCK_PREDICATE is None:
        from ._cf import _looks_like_cloudflare_block as _predicate
        _CF_BLOCK_PREDICATE = _predicate
    return _CF_BLOCK_PREDICATE


_CF_REDIRECT_REQUEST = None


def _cf_redirect_request():
    global _CF_REDIRECT_REQUEST
    if _CF_REDIRECT_REQUEST is None:
        from ._cf import _request_with_validated_redirects as _request
        _CF_REDIRECT_REQUEST = _request
    return _CF_REDIRECT_REQUEST


def _confirmed_cloudflare_status_response(response, error) -> bool:
    """Header-only check. The body stays unread so requests can still decode it."""
    if response is None or error is not None or Retry is None:
        return False
    getter = getattr(response, "get_redirect_location", None)
    if callable(getter):
        try:
            if getter():
                return False
        except Exception:
            return False
    try:
        predicate = _cf_block_predicate()
    except Exception:
        return False
    try:
        status = int(getattr(response, "status", None) or getattr(response, "status_code", 0) or 0)
    except (TypeError, ValueError):
        status = 0
    headers = getattr(response, "headers", None) or {}
    try:
        header_map = {str(key): str(value) for key, value in headers.items()}
    except Exception:
        header_map = {}
    return predicate(status, "", header_map)


if Retry is not None:

    class _CloudflareAwareRetry(Retry):
        def increment(
            self,
            method=None,
            url=None,
            response=None,
            error=None,
            _pool=None,
            _stacktrace=None,
        ):
            if _confirmed_cloudflare_status_response(response, error):
                # Call Retry.increment directly. The override would otherwise
                # see the same challenge and recurse. status=0 makes that call
                # raise MaxRetryError so urllib3 returns this response.
                try:
                    return Retry.increment(
                        self.new(status=0),
                        method,
                        url,
                        response,
                        error,
                        _pool,
                        _stacktrace,
                    )
                except MaxRetryError:
                    raise
                raise MaxRetryError(_pool, url, ResponseError("Cloudflare blocked request"))
            return super().increment(
                method,
                url,
                response,
                error,
                _pool,
                _stacktrace,
            )

else:
    _CloudflareAwareRetry = None


def optimize_session(session, pool_connections: int = 64, pool_maxsize: int = 64):
    if session is None:
        return None

    adapter_kwargs = {
        "pool_connections": max(8, int(pool_connections)),
        "pool_maxsize": max(8, int(pool_maxsize)),
    }

    if _CloudflareAwareRetry is not None:
        retry = _CloudflareAwareRetry(
            total=1,
            connect=1,
            read=1,
            status=1,
            backoff_factor=0.05,
            # 503 is omitted: Cloudflare challenge pages use it, and a status
            # retry would open another request before the body can be checked.
            status_forcelist=(429, 502, 504),
            allowed_methods=frozenset(["GET", "HEAD", "OPTIONS", "POST"]),
            raise_on_status=False,
            respect_retry_after_header=False,
        )
        adapter_kwargs["max_retries"] = retry

    adapter = HTTPAdapter(**adapter_kwargs)
    session.mount("https://", adapter)
    session.mount("http://", adapter)

    for key, value in _PERF_HEADERS.items():
        session.headers.setdefault(key, value)

    _install_redirect_guard(session)
    _install_cloudflare_hook(session)
    return session


def _timeout_budget(timeout):
    if isinstance(timeout, (tuple, list)):
        numbers = []
        for item in timeout:
            try:
                numbers.append(float(item))
            except (TypeError, ValueError):
                continue
        return max(numbers) if numbers else None
    if timeout is None:
        return None
    try:
        return float(timeout)
    except (TypeError, ValueError):
        return None


_CF_BLOCK_CHECK = None


def _cf_is_blocked(response) -> bool:
    """Challenge detector via cached lazy import (avoids a _cf import cycle)."""
    global _CF_BLOCK_CHECK
    if _CF_BLOCK_CHECK is None:
        from ._cf import is_cloudflare_block as _check
        _CF_BLOCK_CHECK = _check
    return bool(_CF_BLOCK_CHECK(response))


def _reject_cloudflare_response(response):
    if response is None:
        return response
    try:
        blocked = _cf_is_blocked(response)
    except Exception:
        return response
    if blocked:
        try:
            response.close()
        except Exception:
            pass
        raise CloudflareBlockedError("Cloudflare blocked request")
    return response


def _hook_reject_cloudflare_response(response, *_args, **_kwargs):
    if _cf_is_blocked(response):
        try:
            response.close()
        except Exception:
            pass
        raise CloudflareBlockedError("Cloudflare blocked request")
    return response


def _install_cloudflare_hook(session) -> None:
    if getattr(session, "_nf10_cf_hook", False):
        return
    hooks = getattr(session, "hooks", None)
    if not isinstance(hooks, dict):
        return
    hooks.setdefault("response", []).append(_hook_reject_cloudflare_response)
    session._nf10_cf_hook = True


def _install_redirect_guard(session) -> None:
    """Session.get follows redirects itself unless this wrapper owns that choice."""
    if getattr(session, "_nf10_original_request", None) is not None:
        return
    original_request = getattr(session, "request", None)
    if not callable(original_request):
        return

    def guarded_request(method, url, **kwargs):
        follow = kwargs.pop("allow_redirects", True)
        if follow is None:
            follow = True
        if not follow:
            return _reject_cloudflare_response(
                original_request(method, url, allow_redirects=False, **kwargs)
            )

        timeout = kwargs.pop("timeout", None)
        budget = _timeout_budget(timeout)
        if budget is None:
            deadline = time.monotonic() + 600.0
            hop_timeout = TimeoutPolicy.PAGE_FETCH_SECONDS
        else:
            hop_timeout = budget if budget > 0 else TimeoutPolicy.PAGE_FETCH_SECONDS
            deadline = time.monotonic() + max(hop_timeout, 1.0) * 9
        return _reject_cloudflare_response(
            _cf_redirect_request()(
                session,
                method,
                url,
                deadline=deadline,
                timeout=hop_timeout,
                request_kwargs=kwargs,
                follow_redirects=True,
            )
        )

    session._nf10_original_request = original_request
    session.request = guarded_request
