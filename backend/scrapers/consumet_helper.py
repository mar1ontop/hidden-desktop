import os
import json
import subprocess
import hashlib
import hmac
import ipaddress
from collections import OrderedDict
from copy import deepcopy
from threading import RLock
from time import monotonic
from urllib.parse import urlsplit

class ConsumetHelper:

    _node_path_cache = None
    _node_verified_stat = None
    _NODE_SHA256 = "06c1dec1b428927d6ff01c8f5882f119ec13b61ac77483760aa7fba215c72cf5"
    _MIN_NODE_BYTES = 5_000_000
    _MAX_NODE_BYTES = 100 * 1024 * 1024
    _RESOLUTION_CACHE_TTL_SECONDS = 30.0
    _RESOLUTION_CACHE_MAX_ENTRIES = 48
    _MAX_INPUT_CHARS = 8 * 1024
    _MAX_OUTPUT_CHARS = 512 * 1024
    _ALLOWED_HEADERS = frozenset({"referer", "origin", "user-agent", "accept", "accept-language"})
    _URL_HEADERS = frozenset({"referer", "origin"})
    _resolution_cache: "OrderedDict[str, tuple[float, dict]]" = OrderedDict()
    _resolution_cache_lock = RLock()

    @classmethod
    def _is_verified_node_binary(cls, path: str) -> bool:

        try:
            if not path or not os.path.isfile(path):
                return False
            size = os.path.getsize(path)
            if size < cls._MIN_NODE_BYTES or size > cls._MAX_NODE_BYTES:
                return False
            hasher = hashlib.sha256()
            with open(path, "rb") as handle:
                while True:
                    chunk = handle.read(128 * 1024)
                    if not chunk:
                        break
                    hasher.update(chunk)
            return hmac.compare_digest(hasher.hexdigest(), cls._NODE_SHA256)
        except OSError:
            return False

    @staticmethod
    def _restricted_node_environment() -> dict[str, str]:

        allowed = (
            "COMSPEC",
            "NUMBER_OF_PROCESSORS",
            "OS",
            "PATHEXT",
            "PROCESSOR_ARCHITECTURE",
            "PROCESSOR_ARCHITEW6432",
            "SYSTEMROOT",
            "TEMP",
            "TMP",
            "WINDIR",
        )
        return {
            key: value
            for key, value in os.environ.items()
            if key.upper() in allowed and isinstance(value, str)
        }

    @classmethod
    def get_node_binary(cls) -> str:
        if cls._node_path_cache:
            try:
                st = os.stat(cls._node_path_cache)
                current_stat = (st.st_mtime_ns, st.st_size)
                if cls._node_verified_stat == current_stat:
                    return cls._node_path_cache
                if cls._is_verified_node_binary(cls._node_path_cache):
                    cls._node_verified_stat = current_stat
                    return cls._node_path_cache
            except OSError:
                pass
            cls._node_path_cache = None
            cls._node_verified_stat = None

        base_dir = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        app_root = os.path.dirname(base_dir)

        localappdata = os.environ.get("LOCALAPPDATA", "")
        bundled_candidates = [
            os.path.join(base_dir, "consumet", "node.exe"),
            os.path.join(app_root, "tools", "node", "node.exe"),
            os.path.join(app_root, "node.exe"),
            os.path.join(localappdata, "NF10", "node", "node.exe"),
        ]
        for cand in bundled_candidates:
            if cls._is_verified_node_binary(cand):
                try:
                    st = os.stat(cand)
                    cls._node_verified_stat = (st.st_mtime_ns, st.st_size)
                except OSError:
                    cls._node_verified_stat = None
                cls._node_path_cache = cand
                return cand

        return ""

    @classmethod
    def get_service_script(cls) -> str:
        base_dir = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        return os.path.join(base_dir, "consumet", "service.js")

    @classmethod
    def _normalize_public_http_url(cls, value: object) -> str:

        raw = str(value or "").strip()
        if not raw or len(raw) > cls._MAX_INPUT_CHARS:
            return ""
        try:
            parsed = urlsplit(raw)
            if parsed.scheme.lower() not in {"http", "https"} or not parsed.hostname:
                return ""
            if parsed.username or parsed.password:
                return ""

            host = parsed.hostname.strip().lower().rstrip(".")
            if host == "localhost" or host.endswith(".localhost") or host.endswith(".local"):
                return ""
            try:
                address = ipaddress.ip_address(host)
            except ValueError:
                from scrapers._http import is_ssrf_blocked_url
                if is_ssrf_blocked_url(raw):
                    return ""
                return raw

            if (
                address.is_private
                or address.is_loopback
                or address.is_link_local
                or address.is_multicast
                or address.is_reserved
                or address.is_unspecified
            ):
                return ""
            return raw
        except (TypeError, ValueError):
            return ""

    @classmethod
    def _get_cached_resolution(cls, key: str) -> dict:
        now = monotonic()
        with cls._resolution_cache_lock:
            entry = cls._resolution_cache.get(key)
            if entry is None:
                return {}
            expires_at, result = entry
            if expires_at <= now:
                cls._resolution_cache.pop(key, None)
                return {}
            cls._resolution_cache.move_to_end(key)
            return deepcopy(result)

    @classmethod
    def _cache_resolution(cls, key: str, result: dict) -> None:
        if not result.get("stream_url"):
            return
        with cls._resolution_cache_lock:
            cls._resolution_cache[key] = (
                monotonic() + cls._RESOLUTION_CACHE_TTL_SECONDS,
                deepcopy(result),
            )
            cls._resolution_cache.move_to_end(key)
            while len(cls._resolution_cache) > cls._RESOLUTION_CACHE_MAX_ENTRIES:
                cls._resolution_cache.popitem(last=False)

    @classmethod
    def _normalize_result(cls, payload: object) -> dict:
        if not isinstance(payload, dict) or payload.get("status") != "ok":
            return {}
        stream_url = cls._normalize_public_http_url(payload.get("stream_url"))
        if not stream_url:
            return {}

        subtitles: list[dict] = []
        raw_subtitles = payload.get("subtitles")
        if isinstance(raw_subtitles, list):
            for item in raw_subtitles[:32]:
                if not isinstance(item, dict):
                    continue
                url = cls._normalize_public_http_url(item.get("url"))
                if not url:
                    continue
                language = str(item.get("lang") or item.get("language") or "English").strip()
                subtitles.append({"url": url, "lang": language[:96] or "English"})

        headers: dict[str, str] = {}
        raw_headers = payload.get("headers")
        if isinstance(raw_headers, dict):
            for raw_key, raw_value in raw_headers.items():
                key = str(raw_key or "").strip()
                value = str(raw_value or "").strip()
                lowered = key.lower()
                if lowered not in cls._ALLOWED_HEADERS or not value or len(value) > 1024:
                    continue
                if lowered in cls._URL_HEADERS:
                    value = cls._normalize_public_http_url(value)
                    if not value:
                        continue
                headers[key] = value

        return {"stream_url": stream_url, "subtitles": subtitles, "headers": headers}

    @classmethod
    def _run_sidecar(cls, request: dict, timeout: int) -> dict:
        node_bin = cls.get_node_binary()
        script_path = cls.get_service_script()
        if not node_bin or not os.path.exists(script_path):
            return {}

        payload = json.dumps(request, ensure_ascii=False, separators=(",", ":"))
        if len(payload) > cls._MAX_INPUT_CHARS:
            return {}

        proc = None
        try:
            proc = subprocess.Popen(
                [node_bin, script_path],
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                cwd=os.path.dirname(script_path),
                env=cls._restricted_node_environment(),
            )
            stdout, _stderr = proc.communicate(
                input=payload.encode("utf-8"),
                timeout=max(1, min(int(timeout or 6), 15)),
            )
            if proc.returncode != 0 or not stdout:
                return {}
            if isinstance(stdout, bytes):
                if len(stdout) > cls._MAX_OUTPUT_CHARS:
                    return {}
                text = stdout.decode("utf-8", errors="strict")
            else:
                text = str(stdout)
                if len(text) > cls._MAX_OUTPUT_CHARS:
                    return {}
            return cls._normalize_result(json.loads(text.strip()))
        except subprocess.TimeoutExpired:
            if proc is not None:
                try:
                    proc.kill()
                    proc.communicate(timeout=5)
                except Exception:
                    pass
            return {}
        except (OSError, ValueError, UnicodeDecodeError, json.JSONDecodeError):
            return {}

    @classmethod
    def _resolve(cls, cache_key: str, request: dict, timeout: int) -> dict:
        cached = cls._get_cached_resolution(cache_key)
        if cached:
            return cached
        resolved = cls._run_sidecar(request, timeout)
        if resolved:
            cls._cache_resolution(cache_key, resolved)
        return resolved

    def resolve_embed(self, embed_url: str, timeout: int = 6) -> dict:

        url = self._normalize_public_http_url(embed_url)
        if not url:
            return {}
        return self._resolve(f"embed:{url}", {"action": "extract_embed", "url": url}, timeout)

    def resolve_provider(self, provider: str, episode_id: str, timeout: int = 6) -> dict:

        normalized_provider = str(provider or "").strip().lower()
        normalized_episode_id = str(episode_id or "").strip()
        if (
            not normalized_provider
            or not normalized_episode_id
            or len(normalized_provider) > 64
            or len(normalized_episode_id) > 2048
        ):
            return {}
        if not all(ch.isalnum() or ch in "_-" for ch in normalized_provider):
            return {}
        return self._resolve(
            f"provider:{normalized_provider}:{normalized_episode_id}",
            {
                "action": "fetch_provider",
                "provider": normalized_provider,
                "episode_id": normalized_episode_id,
            },
            timeout,
        )
