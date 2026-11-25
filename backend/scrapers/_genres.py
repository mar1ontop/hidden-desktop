"""Shared genre extraction for series details pages.

The desktop client renders genre chips from a ``Genres: a, b, c`` marker
embedded in the details description. These helpers extract that tag list
from common markup shapes (JSON-LD, labeled rows, genre links, site APIs)
with bounded output and no network access.
"""

from __future__ import annotations

import json
import re

_NAV_WORDS = frozenset(
    {
        "all",
        "manga",
        "manhua",
        "manhwa",
        "anime",
        "comic",
        "comics",
        "home",
        "latest",
        "popular",
        "completed",
        "ongoing",
        "genre",
        "genres",
        "tags",
        "more",
        "less",
        "show all",
    }
)

_LABELS = ("genres", "genre", "tags(s)", "tags", "categories")

_WS_RE = re.compile(r"\s+")


def clean_tags(raw, *, limit=24, max_len=40):
    """Dedupe and sanitize a raw tag sequence. Returns a list of str."""
    tags: list[str] = []
    seen: set[str] = set()
    for item in raw or []:
        text = _WS_RE.sub(" ", str(item or "")).strip(" \t\r\n-,;|")
        if not text or len(text) > max_len:
            continue
        lowered = text.lower()
        if lowered in _NAV_WORDS or lowered in seen:
            continue
        seen.add(lowered)
        tags.append(text)
        if len(tags) >= max(1, limit):
            break
    return tags


def _iter_ld_json(soup):
    try:
        scripts = soup.find_all("script", type="application/ld+json")
    except Exception:
        return
    for script in scripts[:8]:
        try:
            data = json.loads(script.get_text() or "")
        except Exception:
            continue
        items = data if isinstance(data, list) else [data]
        for item in items[:8]:
            if isinstance(item, dict):
                yield item


def from_ld_json(soup, *, limit=24):
    """Tags from ``<script type="application/ld+json">`` genre fields."""
    found: list[str] = []
    try:
        for item in _iter_ld_json(soup):
            genre = item.get("genre")
            if isinstance(genre, str):
                found.append(genre)
            elif isinstance(genre, list):
                found.extend(str(g) for g in genre if g)
            if len(found) >= limit:
                break
    except Exception:
        return []
    return clean_tags(found, limit=limit)


def from_labeled_rows(soup, *, labels=_LABELS, limit=24):
    """Tags from rows like ``Genres : Action, Adventure`` (li/div/p/td/tr)."""
    found: list[str] = []
    try:
        rows = soup.select("li, div, p, td, tr")[:400]
    except Exception:
        return []
    for row in rows:
        try:
            links = row.select("a")[:32]
            if not links and "," not in row.get_text(" ", strip=True):
                continue
            head = (row.get_text(" ", strip=True) or "")[:64].lower()
            if not any(head.startswith(label) for label in labels):
                continue
            for link in links:
                text = link.get_text(strip=True)
                if text:
                    found.append(text)
            if not links:
                tail = re.split(r":", row.get_text(" ", strip=True), maxsplit=1)
                if len(tail) == 2:
                    found.extend(part.strip() for part in tail[1].split(","))
            if found:
                break
        except Exception:
            continue
    return clean_tags(found, limit=limit)


def from_link_selectors(soup, selectors, *, limit=24):
    """Tags from the first selector that yields link texts."""
    try:
        for selector in selectors:
            nodes = soup.select(selector)[:32]
            texts = [node.get_text(strip=True) for node in nodes]
            cleaned = clean_tags(texts, limit=limit)
            if cleaned:
                return cleaned
    except Exception:
        return []
    return []


def from_api_items(items, *, limit=24):
    """Tag names from API lists of ``str`` or ``{"name": ...}`` dicts."""
    found: list[str] = []
    try:
        for item in (items or [])[:64]:
            if isinstance(item, str):
                found.append(item)
            elif isinstance(item, dict):
                for key in ("name", "title", "label", "slug"):
                    value = item.get(key)
                    if value:
                        found.append(str(value).replace("-", " ").replace("_", " ").title())
                        break
    except Exception:
        return []
    return clean_tags(found, limit=limit)


def first_nonempty(*candidates):
    """First non-empty tag list, or ``[]``."""
    for tags in candidates:
        if tags:
            return list(tags)
    return []


def append_marker(description, tags, *, max_chars=600):
    """Append ``Genres: ...`` to a description, reserving marker space.

    Returns the description unchanged when tags are empty or a marker is
    already present. ``max_chars`` <= 0 means no cap.
    """
    tags = clean_tags(tags)
    if not tags:
        return description or ""
    text = str(description or "")
    if "genres:" in text.lower():
        return text
    marker = "Genres: " + ", ".join(tags)
    if max_chars and max_chars > 0:
        budget = max(0, max_chars - len(marker) - 2)
        text = text[:budget].rstrip()
    if not text:
        return marker
    return f"{text}\n\n{marker}"
