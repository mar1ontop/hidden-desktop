from __future__ import annotations

import hashlib
import importlib
import importlib.util
import inspect
import json
import os
import pkgutil
import sys
import threading
import time
from pathlib import Path

_REQUIRED_METHODS = (
    "search_manga",
    "get_home_page_sections",
    "get_manga_details",
    "get_chapters",
    "get_chapter_details",
)

_SCRAPER_REGISTRY: dict[str, type] | None = None
_SCRAPER_REGISTRY_SIGNATURE: tuple[tuple[str, int], ...] | None = None
_SCRAPER_PACKAGE_DIR = Path(__file__).resolve().parent
_SCRAPER_REGISTRY_LOCK = threading.RLock()
_REGISTRY_SIGNATURE_CHECK_INTERVAL_SECONDS = 1.0
_SCRAPER_REGISTRY_NEXT_CHECK = 0.0

SCRAPER_TEMPLATE_CONTENT = '''"""
Hidden - Custom Scraper Template (Manga)
=========================================

Drop your custom .py scraper file into this folder:
%LOCALAPPDATA%\\\\NF10\\\\custom_scrapers\\\\

Hidden auto-discovers scrapers in this folder.
Click 'Refresh' in the source picker to load changes without restarting.

CONTRACT - Your scraper class MUST:
1. Define a unique SITE_TAG (lowercase alphanumeric / underscore).
2. Define BASE_URL (https://...).
3. Inherit from BaseHttpScraper (provides self._get, self._get_soup, self._absolutize).
4. Implement all 5 required methods below:
   - search_manga(query) -> list[dict]
   - get_home_page_sections() -> dict
   - get_manga_details(manga_id) -> dict
   - get_chapters(manga_id) -> list[dict]
   - get_chapter_details(manga_id, chapter_id) -> dict
5. Check the series page for a comment section and implement get_series_comments.
   Open one real series from get_home_page_sections or search_manga. Fetch the
   same series URL this scraper uses. If the page shows a comment list, or the
   page already calls a public JSON/GraphQL comment read, return those comments.
   Do not stop at ol/ul.comment-list. A rendered empty list is supported with
   comments []. Return supported false only when that page has no comment list.
   Do not post a comment, log in, bypass Cloudflare, or hardcode a nonce or key.
   CloudflareBlockedError must propagate. See AGENTS.md, "Adding a scraper".

SAFETY & BOUNDS:
- Never raise uncaught exceptions: wrap method bodies in try/except and return [] or {}.
- get_series_comments is the exception: do not catch CloudflareBlockedError.
- Always return absolute image URLs (use self._absolutize(url)).
- Only http:// and https:// URLs are allowed.
"""

from scrapers._base import BaseHttpScraper
from scrapers.cache import cached


class MyCustomMangaScraper(BaseHttpScraper):
    SITE_TAG = "mycustomsource"
    BASE_URL = "https://example.com"

    def search_manga(self, query):
        """Search manga by title. Return list of card dicts."""
        if not query or not query.strip():
            return []
        try:
            soup = self._get_soup(f"/search?q={query.strip()}")
            cards = []
            for item in soup.select(".manga-card"):
                title = self._clean_text(item.select_one(".title"))
                link = item.select_one("a[href]")
                img = item.select_one("img[src]")
                manga_id = (link["href"] if link else "").strip("/").split("/")[-1]
                if manga_id and title:
                    cards.append({
                        "id": manga_id,
                        "title": title,
                        "image": self._absolutize(img["src"]) if img else "",
                    })
            return cards
        except Exception:
            return []

    def get_home_page_sections(self):
        """Optional home feed sections. Return dict of card lists."""
        try:
            soup = self._get_soup("/")
            cards = []
            for item in soup.select(".latest-release-item"):
                title = self._clean_text(item.select_one(".title"))
                link = item.select_one("a[href]")
                img = item.select_one("img[src]")
                manga_id = (link["href"] if link else "").strip("/").split("/")[-1]
                if manga_id and title:
                    cards.append({
                        "id": manga_id,
                        "title": title,
                        "image": self._absolutize(img["src"]) if img else "",
                    })
            return {"updated": cards, "popular": [], "featured": []}
        except Exception:
            return {"updated": [], "popular": [], "featured": []}

    def get_manga_details(self, manga_id):
        """Full manga info: title, image, description."""
        try:
            soup = self._get_soup(f"/manga/{manga_id}")
            title = self._clean_text(soup.select_one("h1.manga-title"))
            img = soup.select_one(".manga-cover img")
            desc = self._clean_text(soup.select_one(".manga-description"))
            return {
                "id": manga_id,
                "title": title or manga_id,
                "image": self._absolutize(img["src"]) if img else "",
                "description": desc,
            }
        except Exception:
            return {}

    def get_chapters(self, manga_id):
        """List of chapters. Return newest chapter first."""
        try:
            soup = self._get_soup(f"/manga/{manga_id}")
            chapters = []
            for row in soup.select(".chapter-item"):
                link = row.select_one("a[href]")
                if not link:
                    continue
                ch_id = link["href"].strip("/").split("/")[-1]
                ch_title = self._clean_text(row.select_one(".chapter-title") or link)
                ch_date = self._clean_text(row.select_one(".chapter-date"))
                chapters.append({
                    "id": ch_id,
                    "title": ch_title or f"Chapter {ch_id}",
                    "date": ch_date,
                })
            return chapters
        except Exception:
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        """Page image URLs for reader. Pages must be ordered from first to last."""
        try:
            soup = self._get_soup(f"/manga/{manga_id}/{chapter_id}")
            pages = []
            for img in soup.select(".reader-page img[src]"):
                src = self._absolutize(img.get("data-src") or img.get("src"))
                if src and src.startswith(("http://", "https://")):
                    pages.append(src)
            return {"pages": pages}
        except Exception:
            return {"pages": []}

    def get_series_comments(self, manga_id, offset=0, limit=30):
        """Return the series comment list. Replace this if the list is not WordPress HTML.

        First open a real series page. If its comments come from another public
        request the page already makes, map that response instead of this call.
        """
        from scrapers._comments import guarded_page_comments
        from scrapers._errors import CloudflareBlockedError

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            return guarded_page_comments(
                lambda: self._get(f"/manga/{slug}"),
                offset=offset,
                limit=limit,
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
'''


def get_custom_scrapers_dir() -> Path:
    local_app_data = os.environ.get("LOCALAPPDATA", "").strip()
    if local_app_data:
        return Path(local_app_data) / "NF10" / "custom_scrapers"
    return Path.home() / ".nf10" / "custom_scrapers"


def ensure_custom_scrapers_dir() -> Path:
    custom_dir = get_custom_scrapers_dir()
    try:
        custom_dir.mkdir(parents=True, exist_ok=True)
        template_file = custom_dir / "SCRAPER_TEMPLATE.py"
        if not template_file.exists():
            template_file.write_text(SCRAPER_TEMPLATE_CONTENT, encoding="utf-8")
    except OSError:
        pass
    return custom_dir


_CUSTOM_HASHES_FILENAME = ".known_hashes.json"
_QUARANTINED_CUSTOM_SCRAPERS: dict[str, str] = {}


def get_quarantined_custom_scrapers() -> dict[str, str]:
    with _SCRAPER_REGISTRY_LOCK:
        return dict(_QUARANTINED_CUSTOM_SCRAPERS)


def _sha256_file(path: Path) -> str | None:
    try:
        h = hashlib.sha256()
        with open(path, "rb") as f:
            for chunk in iter(lambda: f.read(65536), b""):
                h.update(chunk)
        return h.hexdigest()
    except OSError:
        return None


def _load_known_custom_hashes(custom_dir: Path) -> dict[str, str] | None:
    try:
        raw = json.loads((custom_dir / _CUSTOM_HASHES_FILENAME).read_text(encoding="utf-8"))
    except FileNotFoundError:
        return {}
    except (OSError, ValueError):
        return None
    if not isinstance(raw, dict):
        return None
    return {str(k): str(v) for k, v in raw.items()}


def _save_known_custom_hashes(custom_dir: Path, known: dict[str, str]) -> None:
    target = custom_dir / _CUSTOM_HASHES_FILENAME
    temp = target.with_name(f"{target.name}.{os.getpid()}.{threading.get_ident()}.tmp")
    try:
        temp.write_text(json.dumps(known, indent=2, sort_keys=True), encoding="utf-8")
        os.replace(temp, target)
    except OSError:
        try:
            temp.unlink()
        except OSError:
            pass


class _NoScraperAdapterError(RuntimeError):
    pass


def _is_valid_scraper_class(candidate) -> bool:
    if not inspect.isclass(candidate):
        return False

    for method_name in _REQUIRED_METHODS:
        if not callable(getattr(candidate, method_name, None)):
            return False

    return True


def _resolve_scraper_class(module, module_name: str):
    explicit = getattr(module, "SCRAPER_CLASS", None)
    if _is_valid_scraper_class(explicit):
        return explicit

    if explicit is not None:
        raise RuntimeError(
            f"Module '{module_name}' defines SCRAPER_CLASS but it does not satisfy the scraper contract."
        )

    for _, candidate in inspect.getmembers(module, inspect.isclass):
        if candidate.__module__ != module.__name__:
            continue
        if _is_valid_scraper_class(candidate):
            return candidate

    raise _NoScraperAdapterError(f"No scraper adapter class found in module '{module_name}'.")


_BUILTIN_SKIPPED_MODULES = frozenset({"cache", "async_http"})
_CUSTOM_EXTRA_SKIPPED_MODULES = frozenset({"SCRAPER_TEMPLATE", "template"})


def _is_skipped_scraper_module(module_name: str, *, extra=frozenset()) -> bool:
    return (
        module_name.startswith(("_", "test_"))
        or module_name in _BUILTIN_SKIPPED_MODULES
        or module_name in extra
    )


def _stat_mtime_ns(path: Path) -> int:
    try:
        return path.stat().st_mtime_ns
    except OSError:
        return 0


def _resolve_site_tag(module, module_name: str) -> tuple[type, str]:
    scraper_class = _resolve_scraper_class(module, module_name)
    site_tag = str(getattr(scraper_class, "SITE_TAG", module_name)).strip().lower() or module_name
    return scraper_class, site_tag


def _build_registry_signature() -> tuple[tuple[str, int], ...]:
    files: list[tuple[str, int]] = []
    for module_file in _SCRAPER_PACKAGE_DIR.glob("*.py"):
        module_name = module_file.stem
        if _is_skipped_scraper_module(module_name):
            continue
        files.append((module_name, _stat_mtime_ns(module_file)))

    custom_dir = get_custom_scrapers_dir()
    if custom_dir.is_dir():
        for module_file in custom_dir.glob("*.py"):
            module_name = module_file.stem
            if _is_skipped_scraper_module(module_name, extra=_CUSTOM_EXTRA_SKIPPED_MODULES):
                continue
            files.append((f"custom:{module_name}", _stat_mtime_ns(module_file)))

    files.sort()
    return tuple(files)


def _build_registry() -> dict[str, type]:
    registry: dict[str, type] = {}

    importlib.invalidate_caches()

    for module_info in pkgutil.iter_modules(__path__):
        module_name = module_info.name
        if _is_skipped_scraper_module(module_name):
            continue

        try:
            module = importlib.import_module(f"{__name__}.{module_name}")
        except Exception as ex:
            print(f"[scrapers] Skipping module '{module_name}' due to import error: {ex}", file=sys.stderr)
            continue
        try:
            scraper_class, site_tag = _resolve_site_tag(module, module_name)
        except _NoScraperAdapterError:
            continue

        if site_tag in registry:
            print(
                f"[scrapers] WARNING: duplicate site tag '{site_tag}' in module "
                f"'{module_name}'; keeping first.",
                file=sys.stderr,
            )
            continue

        registry[site_tag] = scraper_class

    custom_dir = ensure_custom_scrapers_dir()
    if custom_dir.is_dir():
        backend_dir = str(_SCRAPER_PACKAGE_DIR.parent)
        if backend_dir not in sys.path:
            sys.path.insert(0, backend_dir)

        known_hashes = _load_known_custom_hashes(custom_dir)
        trust_broken = known_hashes is None
        if trust_broken:
            known_hashes = {}
            print(
                "[scrapers] WARNING: trust manifest unreadable; custom scrapers quarantined.",
                file=sys.stderr,
            )
        for custom_file in sorted(custom_dir.glob("*.py")):
            module_name = custom_file.stem
            if _is_skipped_scraper_module(module_name, extra=_CUSTOM_EXTRA_SKIPPED_MODULES):
                continue
            if trust_broken:
                _QUARANTINED_CUSTOM_SCRAPERS[module_name] = "trust manifest unreadable or corrupt"
                continue

            digest = _sha256_file(custom_file)
            if digest is None:
                print(
                    f"[scrapers] Skipping custom scraper '{module_name}' (unreadable file).",
                    file=sys.stderr,
                )
                continue
            known_digest = known_hashes.get(module_name)
            if known_digest is not None and known_digest != digest:
                print(
                    f"[scrapers] WARNING: custom scraper '{module_name}' changed on disk "
                    "since first load; quarantined until restored or re-approved.",
                    file=sys.stderr,
                )
                _QUARANTINED_CUSTOM_SCRAPERS[module_name] = (
                    "file hash changed since first load"
                )
                continue
            if known_digest is None:
                known_hashes[module_name] = digest
                _save_known_custom_hashes(custom_dir, known_hashes)
            _QUARANTINED_CUSTOM_SCRAPERS.pop(module_name, None)

            try:
                spec = importlib.util.spec_from_file_location(
                    f"custom_scraper_{module_name}", custom_file
                )
                if spec and spec.loader:
                    module = importlib.util.module_from_spec(spec)
                    sys.modules[spec.name] = module
                    spec.loader.exec_module(module)
                else:
                    continue
            except Exception as ex:
                print(
                    f"[scrapers] Skipping custom scraper '{module_name}' due to import error: {ex}",
                    file=sys.stderr,
                )
                continue

            try:
                scraper_class, site_tag = _resolve_site_tag(module, module_name)
            except _NoScraperAdapterError:
                continue
            except RuntimeError as ex:
                print(
                    f"[scrapers] WARNING: custom scraper '{module_name}' "
                    f"quarantined ({ex}).",
                    file=sys.stderr,
                )
                _QUARANTINED_CUSTOM_SCRAPERS[module_name] = str(ex)[:200]
                continue

            if site_tag in registry:
                print(
                    f"[scrapers] Warning: custom scraper tag '{site_tag}' collides "
                    "with built-in source; built-in source retained.",
                    file=sys.stderr,
                )
                continue

            registry[site_tag] = scraper_class

    if not registry:
        raise RuntimeError("No scraper adapters discovered in scrapers package.")

    return registry


def _get_registry() -> dict[str, type]:
    global _SCRAPER_REGISTRY, _SCRAPER_REGISTRY_SIGNATURE, _SCRAPER_REGISTRY_NEXT_CHECK

    with _SCRAPER_REGISTRY_LOCK:
        now = time.monotonic()
        needs_check = (
            _SCRAPER_REGISTRY is None
            or _SCRAPER_REGISTRY_SIGNATURE is None
            or now >= _SCRAPER_REGISTRY_NEXT_CHECK
        )
        if needs_check:
            signature = _build_registry_signature()
            if _SCRAPER_REGISTRY is None or _SCRAPER_REGISTRY_SIGNATURE != signature:
                _SCRAPER_REGISTRY = _build_registry()
                _SCRAPER_REGISTRY_SIGNATURE = signature
            _SCRAPER_REGISTRY_NEXT_CHECK = now + _REGISTRY_SIGNATURE_CHECK_INTERVAL_SECONDS

        return _SCRAPER_REGISTRY


def get_available_scrapers() -> list[str]:
    return sorted(_get_registry().keys())


def refresh_registry() -> list[str]:
    global _SCRAPER_REGISTRY, _SCRAPER_REGISTRY_SIGNATURE, _SCRAPER_REGISTRY_NEXT_CHECK, AVAILABLE_SCRAPERS

    with _SCRAPER_REGISTRY_LOCK:
        _SCRAPER_REGISTRY = None
        _SCRAPER_REGISTRY_SIGNATURE = None
        _SCRAPER_REGISTRY_NEXT_CHECK = 0.0
        AVAILABLE_SCRAPERS = get_available_scrapers()
        return AVAILABLE_SCRAPERS


def get_scraper(name):
    lower = (name or "").strip().lower()
    if lower == "all":
        raise ValueError(
            "The 'all' site tag is handled by the .NET aggregation layer. "
            "Call individual source adapters instead."
        )

    registry = _get_registry()
    scraper_class = registry.get(lower)

    if scraper_class is None:
        refresh_registry()
        scraper_class = _get_registry().get(lower)

    if scraper_class is None:
        known = ", ".join(get_available_scrapers())
        raise ValueError(
            f"Unknown scraper adapter '{lower}'. Available adapters: {known}"
        )

    return scraper_class()


AVAILABLE_SCRAPERS = get_available_scrapers()
