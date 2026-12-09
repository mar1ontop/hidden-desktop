import atexit
import hashlib
import json
import math
import os
import queue
import threading
import time
import tempfile
from collections import OrderedDict
from functools import wraps
from pathlib import Path

try:
    import orjson
except ImportError:
    orjson = None


_DEFAULT_TTL_SECONDS = 86400
_DEFAULT_MEMORY_CACHE_LIMIT = 2048
_DISK_WRITE_QUEUE: queue.Queue | None = None
_DISK_WRITE_THREAD: threading.Thread | None = None
_DISK_WRITE_GUARD = threading.Lock()
_DISK_SWEEP_COUNTER = 0
_DISK_SWEEP_EVERY = 64
_MAX_PERSISTED_CACHE_BYTES = 4 * 1024 * 1024
_BENCHMARK_CACHE_ROOT_ENV = "NF10_SCRAPER_BENCHMARK_CACHE_ROOT"


def _fits_memory_cache_budget(value, budget: int = _MAX_PERSISTED_CACHE_BYTES) -> bool:
    remaining = max(0, int(budget))
    pending = [value]
    seen: set[int] = set()
    while pending:
        current = pending.pop()
        if current is None or isinstance(current, (bool, int, float)):
            remaining -= 32
        elif isinstance(current, str):
            remaining -= len(current) * 4
        elif isinstance(current, (bytes, bytearray)):
            remaining -= len(current)
        elif isinstance(current, dict):
            identity = id(current)
            if identity in seen:
                continue
            seen.add(identity)
            remaining -= len(current) * 32
            pending.extend(current.keys())
            pending.extend(current.values())
        elif isinstance(current, (list, tuple, set)):
            identity = id(current)
            if identity in seen:
                continue
            seen.add(identity)
            remaining -= len(current) * 16
            pending.extend(current)
        else:
            return False
        if remaining < 0:
            return False
    return True


def _ensure_disk_write_worker():
    global _DISK_WRITE_QUEUE, _DISK_WRITE_THREAD
    with _DISK_WRITE_GUARD:
        if _DISK_WRITE_QUEUE is not None and _DISK_WRITE_THREAD is not None and _DISK_WRITE_THREAD.is_alive():
            return _DISK_WRITE_QUEUE
        q: queue.Queue = queue.Queue(maxsize=256)
        _DISK_WRITE_QUEUE = q

        def _worker():
            while True:
                try:
                    item = q.get()
                    if item is None:
                        break
                    fn = item
                    try:
                        fn()
                    except Exception:
                        pass
                    finally:
                        try:
                            q.task_done()
                        except Exception:
                            pass
                except Exception:
                    pass

        t = threading.Thread(target=_worker, name="nf10-cache-disk", daemon=True)
        _DISK_WRITE_THREAD = t
        t.start()
        return q


def _enqueue_disk_write(fn):
    try:
        q = _ensure_disk_write_worker()
        q.put_nowait(fn)
        return True
    except queue.Full:
        return False
    except Exception:
        return False


def _flush_disk_writes():
    global _DISK_WRITE_QUEUE
    with _DISK_WRITE_GUARD:
        q = _DISK_WRITE_QUEUE
    if q is not None:
        try:
            q.join()
        except Exception:
            pass


atexit.register(_flush_disk_writes)


def _normal_cache_dir() -> str:
    local_app_data = os.environ.get("LOCALAPPDATA", "").strip()
    if local_app_data:
        return os.path.join(local_app_data, "NF10", "scraper_cache")
    return "image_cache"


def _default_cache_dir() -> str:
    benchmark_root = os.environ.get(_BENCHMARK_CACHE_ROOT_ENV, "").strip()
    return benchmark_root or _normal_cache_dir()


class CacheManager:
    def __init__(self, cache_dir=None, ttl_seconds=_DEFAULT_TTL_SECONDS, memory_limit=_DEFAULT_MEMORY_CACHE_LIMIT):
        self.cache_dir, self.metadata_dir = self._initialize_cache_directories(
            cache_dir or _default_cache_dir()
        )
        self.ttl = ttl_seconds
        self._memory_limit = max(256, int(memory_limit))
        self._memory_cache = OrderedDict()
        self._memory_lock = threading.RLock()

    @staticmethod
    def _initialize_cache_directories(cache_dir):
        def prepare(candidate):
            root = Path(candidate)
            metadata = root / "metadata"
            root.mkdir(parents=True, exist_ok=True)
            metadata.mkdir(parents=True, exist_ok=True)
            return root, metadata

        try:
            return prepare(cache_dir)
        except OSError:
            pass

        try:
            fallback = Path(tempfile.gettempdir()) / "NF10" / f"scraper-cache-{os.getpid()}"
            return prepare(fallback)
        except OSError:
            return None, None

    def _generate_key(self, method_name, scraper_name, *args, **kwargs):
        parts = [str(scraper_name), str(method_name)]
        parts.extend(str(arg) for arg in args)
        parts.extend(f"{key}={kwargs[key]}" for key in sorted(kwargs))
        framed = ":".join(
            f"{len(segment)}:{segment}" for segment in (part[:4096] for part in parts)
        )
        return hashlib.md5(framed.encode("utf-8", errors="replace")).hexdigest()

    def _get_cache_file(self, cache_key):
        if self.metadata_dir is None:
            return None
        return self.metadata_dir / f"{cache_key}.json"

    @staticmethod
    def _read_cache_blob(cache_file):
        too_large = False
        try:
            with open(cache_file, "rb") as f:
                if os.fstat(f.fileno()).st_size > _MAX_PERSISTED_CACHE_BYTES:
                    too_large = True
                else:
                    blob = f.read(_MAX_PERSISTED_CACHE_BYTES + 1)
                    if len(blob) > _MAX_PERSISTED_CACHE_BYTES:
                        too_large = True
                    else:
                        return blob
        except FileNotFoundError:
            return None
        except Exception:
            return None
        if too_large:
            try:
                cache_file.unlink(missing_ok=True)
            except Exception:
                pass
        return None

    @staticmethod
    def _deserialize_cache_blob(blob):
        if not blob:
            return None
        if orjson is not None:
            return orjson.loads(blob)
        return json.loads(blob.decode("utf-8"))

    @staticmethod
    def _load_entry_dict(cache_file, *, unlink_on_corrupt=False):
        """Read and parse one cache file. None when missing, oversized, or corrupt."""
        try:
            blob = CacheManager._read_cache_blob(cache_file)
            if blob is None:
                return None
            data = CacheManager._deserialize_cache_blob(blob)
            if not isinstance(data, dict):
                raise ValueError("cache entry is not an object")
            return data
        except Exception:
            if unlink_on_corrupt:
                try:
                    cache_file.unlink(missing_ok=True)
                except Exception:
                    pass
            return None

    def _memory_get(self, cache_key, now):
        with self._memory_lock:
            entry = self._memory_cache.get(cache_key)
            if entry is None:
                return None

            expires_at, value = entry
            if now >= expires_at:
                self._memory_cache.pop(cache_key, None)
                return None

            self._memory_cache.move_to_end(cache_key)
            return value

    def _memory_set(self, cache_key, expires_at, value):
        with self._memory_lock:
            self._memory_cache[cache_key] = (expires_at, value)
            self._memory_cache.move_to_end(cache_key)
            while len(self._memory_cache) > self._memory_limit:
                self._memory_cache.popitem(last=False)

    def _memory_delete(self, cache_key):
        with self._memory_lock:
            self._memory_cache.pop(cache_key, None)

    def _memory_has_newer_value(self, cache_key, value, expires_at):
        with self._memory_lock:
            current = self._memory_cache.get(cache_key)
        if current is None:
            return False
        current_expiry, current_value = current
        return current_value is not value and current_expiry > expires_at

    def _policy_ttl(self, candidate, method_name):
        try:
            ttl = float(candidate)
            ceiling = float(self.ttl)
        except (TypeError, ValueError):
            return None
        if not math.isfinite(ttl) or not math.isfinite(ceiling) or ttl < 0 or ceiling < 0:
            return None
        ttl = min(ttl, ceiling)
        key = str(method_name or "").lower()
        if "home" in key:
            ttl = min(ttl, 600.0)
        elif "search" in key:
            ttl = min(ttl, 900.0)
        elif "detail" in key:
            ttl = min(ttl, 3600.0)
        return ttl

    @staticmethod
    def _entry_is_expired(now, timestamp, ttl):
        try:
            now_value = float(now)
            stamp = float(timestamp)
            lifetime = float(ttl)
        except (TypeError, ValueError):
            return True
        if not math.isfinite(now_value) or not math.isfinite(stamp) or not math.isfinite(lifetime) or lifetime < 0:
            return True
        # A future stamp never becomes due under `age > ttl`, so treat it as expired.
        age = now_value - stamp
        return age < 0 or age >= lifetime

    def get(self, method_name, scraper_name, *args, _cache_key=None, **kwargs):
        cache_key = _cache_key or self._generate_key(method_name, scraper_name, *args, **kwargs)
        now = time.time()

        memory_value = self._memory_get(cache_key, now)
        if memory_value is not None:
            return memory_value

        cache_file = self._get_cache_file(cache_key)
        if cache_file is None:
            return None

        data = self._load_entry_dict(cache_file, unlink_on_corrupt=True)
        if data is None:
            return None
        try:
            stored_ttl = self._policy_ttl(data.get("ttl", self.ttl), method_name)
            timestamp = data.get("timestamp", 0)
            if stored_ttl is None or self._entry_is_expired(now, timestamp, stored_ttl):
                cache_file.unlink()
                self._memory_delete(cache_key)
                return None

            value = data.get("value")
            self._memory_set(cache_key, float(timestamp) + stored_ttl, value)
            return value
        except Exception:
            try:
                cache_file.unlink(missing_ok=True)
            except Exception:
                pass
            return None

    def delete(self, method_name, scraper_name, *args, _cache_key=None, **kwargs):
        cache_key = _cache_key or self._generate_key(method_name, scraper_name, *args, **kwargs)
        self._memory_delete(cache_key)
        cache_file = self._get_cache_file(cache_key)
        if cache_file is None:
            return
        try:
            if cache_file.exists():
                cache_file.unlink()
        except Exception:
            pass

    def _maybe_sweep_expired_disk(self):
        global _DISK_SWEEP_COUNTER
        try:
            with _DISK_WRITE_GUARD:
                _DISK_SWEEP_COUNTER += 1
                should_sweep = (_DISK_SWEEP_COUNTER % _DISK_SWEEP_EVERY == 0)
            if not should_sweep:
                return
            if self.metadata_dir is None:
                return
            now = time.time()
            min_possible_ttl = min(float(self.ttl), 600.0)
            removed = 0
            with os.scandir(self.metadata_dir) as entries:
                for entry in entries:
                    if removed >= 48:
                        break
                    if not entry.name.endswith(".json"):
                        continue
                    try:
                        # Skip reading/parsing files whose mtime cannot yet have expired.
                        if (now - entry.stat().st_mtime) < min_possible_ttl:
                            continue
                        path = Path(entry.path)
                        data = self._load_entry_dict(path)
                        if data is None:
                            continue
                        stored_ttl = self._policy_ttl(data.get("ttl", self.ttl), data.get("method", ""))
                        if stored_ttl is None or self._entry_is_expired(now, data.get("timestamp", 0), stored_ttl):
                            path.unlink(missing_ok=True)
                            removed += 1
                    except Exception:
                        continue
        except Exception:
            pass

    def set(self, method_name, scraper_name, value, *args, **kwargs):
        if not _fits_memory_cache_budget(value):
            return
        self._set_checked(method_name, scraper_name, value, *args, **kwargs)

    def _set_checked(
        self,
        method_name,
        scraper_name,
        value,
        *args,
        _cache_key=None,
        _timestamp=None,
        _ttl=None,
        _update_memory=True,
        **kwargs,
    ):
        cache_key = _cache_key or self._generate_key(method_name, scraper_name, *args, **kwargs)
        cache_file = self._get_cache_file(cache_key)
        now = time.time() if _timestamp is None else float(_timestamp)
        actual_ttl = self._policy_ttl(self.ttl if _ttl is None else _ttl, method_name)
        if actual_ttl is None or not math.isfinite(now):
            return
        if cache_file is None:
            if _update_memory:
                self._memory_set(cache_key, now + actual_ttl, value)
            return
        if not _update_memory and self._memory_has_newer_value(cache_key, value, now + actual_ttl):
            return
        temp_file = cache_file.with_name(
            f"{cache_file.stem}.{os.getpid()}.{threading.get_ident()}.tmp"
        )

        try:
            cache_data = {
                "timestamp": now,
                "ttl": actual_ttl,
                "value": value,
                "method": method_name,
                "scraper": scraper_name,
            }
            if _update_memory:
                self._memory_set(cache_key, now + actual_ttl, value)
            if orjson is not None:
                encoded = orjson.dumps(cache_data)
            else:
                encoded = json.dumps(
                    cache_data,
                    separators=(",", ":"),
                    ensure_ascii=False,
                ).encode("utf-8")
            if len(encoded) > _MAX_PERSISTED_CACHE_BYTES:
                return
            with open(temp_file, "wb") as f:
                f.write(encoded)
            os.replace(temp_file, cache_file)
            self._maybe_sweep_expired_disk()
        except Exception:
            try:
                if temp_file.exists():
                    temp_file.unlink()
            except Exception:
                pass


_cache_manager = CacheManager(ttl_seconds=_DEFAULT_TTL_SECONDS)
_manager_lock = threading.Lock()
_manager_by_ttl = {_DEFAULT_TTL_SECONDS: _cache_manager}


def configure_benchmark_cache_root(cache_dir: str | os.PathLike[str]) -> Path:
    candidate = Path(cache_dir).expanduser().resolve()
    production_root = Path(_normal_cache_dir()).expanduser().resolve()
    if candidate == production_root or production_root in candidate.parents:
        raise ValueError("benchmark cache root must not be inside the NF10 production scraper cache")

    os.environ[_BENCHMARK_CACHE_ROOT_ENV] = str(candidate)
    manager = CacheManager(cache_dir=candidate, ttl_seconds=_DEFAULT_TTL_SECONDS)
    with _manager_lock:
        global _cache_manager, _manager_by_ttl
        _cache_manager = manager
        _manager_by_ttl = {_DEFAULT_TTL_SECONDS: manager}
    return manager.cache_dir


def _get_cache_manager(ttl_seconds):
    ttl = int(ttl_seconds or _cache_manager.ttl)
    manager = _manager_by_ttl.get(ttl)
    if manager is not None:
        return manager

    with _manager_lock:
        manager = _manager_by_ttl.get(ttl)
        if manager is None:
            manager = CacheManager(ttl_seconds=ttl)
            _manager_by_ttl[ttl] = manager
        return manager


def _contains_bridge_error(value) -> bool:
    if isinstance(value, dict):
        if value.get("ok") is True:
            return False
        return "_error" in value or "error" in value
    if isinstance(value, list):
        return any(isinstance(item, dict) and _contains_bridge_error(item) for item in value)
    return False


def _is_effectively_empty(value):
    if value is None:
        return True
    if _contains_bridge_error(value):
        return True
    if isinstance(value, (list, tuple, set, str, bytes)):
        return len(value) == 0
    if isinstance(value, dict):
        if not value:
            return True
        for v in value.values():
            if not _is_effectively_empty(v):
                return False
        return True
    return False


def cached(method_name=None, ttl_seconds=None, cache_empty=False):
    def decorator(func):
        @wraps(func)
        def wrapper(self, *args, **kwargs):
            cache_key_name = method_name or func.__name__
            scraper_name = self.__class__.__name__.lower()
            actual_ttl = ttl_seconds
            key_lower = cache_key_name.lower()
            if "home" in key_lower:
                actual_ttl = min(actual_ttl or 600, 600)
            elif "search" in key_lower:
                actual_ttl = min(actual_ttl or 600, 900)
            elif "detail" in key_lower:
                actual_ttl = min(actual_ttl or 3600, 3600)
            cache_manager = _get_cache_manager(actual_ttl or _cache_manager.ttl)
            cache_key = cache_manager._generate_key(
                cache_key_name, scraper_name, *args, **kwargs
            )

            cached_value = cache_manager.get(
                cache_key_name, scraper_name, *args, _cache_key=cache_key, **kwargs
            )
            if cached_value is not None:
                if cache_empty or not _is_effectively_empty(cached_value):
                    return cached_value
                cache_manager.delete(
                    cache_key_name, scraper_name, *args, _cache_key=cache_key, **kwargs
                )

            result = func(self, *args, **kwargs)
            if (
                result is not None
                and not _contains_bridge_error(result)
                and (cache_empty or not _is_effectively_empty(result))
                and _fits_memory_cache_budget(result)
            ):
                try:
                    now = time.time()
                    actual = float(actual_ttl or cache_manager.ttl)
                    if "home" in key_lower:
                        actual = min(actual, 600.0)
                    cache_manager._memory_set(cache_key, now + actual, result)
                except Exception:
                    pass

                def _persist(_key=cache_key, _fetched_at=now, _fetched_ttl=actual):
                    try:
                        cache_manager._set_checked(
                            cache_key_name,
                            scraper_name,
                            result,
                            *args,
                            _cache_key=_key,
                            _timestamp=_fetched_at,
                            _ttl=_fetched_ttl,
                            _update_memory=False,
                            **kwargs,
                        )
                    except Exception:
                        pass

                _enqueue_disk_write(_persist)
            return result

        return wrapper

    return decorator
