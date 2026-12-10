
from __future__ import annotations

from collections import OrderedDict
import re
from threading import Event, RLock
from time import monotonic
from urllib.parse import quote_plus, urljoin, urlparse

from ._anime import clean_text, unavailable_episodes, unavailable_playback
from ._base import BaseHttpScraper
from ._errors import CloudflareBlockedError
from ._http import is_ssrf_blocked_url, make_soup, response_text, upgrade_cover_url
from .cache import cached


class AnimeGg(BaseHttpScraper):
    SITE_TAG = "animegg"
    BASE_URL = "https://www.animegg.org"
    TIMEOUT = 15

    _SLUG_RE = re.compile(r"^[a-z0-9][a-z0-9._-]{0,160}$", re.I)
    _QUALITY_RE = re.compile(r"(\d{3,4})p", re.I)
    _SERIES_PATH_RE = re.compile(r"/?series/([^/]+)/?", re.I)
    _EP_NUM_RE = re.compile(r"\b(?:Episode|Ep)\.?\s*(\d+)\b", re.I)
    _EP_WORD_NUM_RE = re.compile(r"\bEpisode\s*(\d+)\b", re.I)
    _JSON_BLOCK_RE = re.compile(r"\{[^{}]*\}", re.I | re.S)
    _FILE_ATTR_RE = re.compile(r"file\s*:\s*['\"]([^'\"]+)['\"]", re.I)
    _LABEL_ATTR_RE = re.compile(r"label\s*:\s*['\"]([^'\"]*)['\"]", re.I)
    _AUDIO_VARIANT_BY_FRAGMENT = {
        "sub": "sub",
        "subbed": "sub",
        "subtitle": "sub",
        "subtitles": "sub",
        "dub": "dub",
        "dubbed": "dub",
    }
    _AUDIO_FRAGMENT_BY_VARIANT = {
        "sub": "subbed",
        "dub": "dubbed",
    }
    _SERIES_DOCUMENT_TTL_SECONDS = 45.0
    _SERIES_DOCUMENT_CACHE_MAX_ENTRIES = 6

    def __init__(self):
        super().__init__()
        self._ensure_series_document_cache()

    @staticmethod
    def _clean(value: object) -> str:
        return clean_text(value)

    @staticmethod
    def _unavailable_episodes(reason: str) -> dict:
        return unavailable_episodes(reason)

    @staticmethod
    def _unavailable_playback(reason: str) -> dict:
        return unavailable_playback(reason)

    def _source_hosts(self) -> set[str]:
        cached = getattr(self, "_hosts", None)
        if cached is None:
            host = (urlparse(self.domain).hostname or "").lower().rstrip(".")
            canonical = host[4:] if host.startswith("www.") else host
            cached = {canonical, f"www.{canonical}"} if canonical else set()
            self._hosts = cached
        return cached

    def _same_source_url(self, value: object) -> str:
        raw = str(value or "").strip()
        if not raw:
            return ""
        if raw.startswith("//"):
            raw = "https:" + raw
        absolute = urljoin(self.domain.rstrip("/") + "/", raw)
        parsed = urlparse(absolute)
        if parsed.scheme not in {"http", "https"}:
            return ""
        host = (parsed.hostname or "").lower().rstrip(".")
        if host not in self._source_hosts():
            return ""
        return absolute

    def _safe_asset_url(self, value: object) -> str:
        raw = str(value or "").strip()
        if not raw or raw.startswith("data:"):
            return ""
        if raw.startswith("//"):
            raw = "https:" + raw
        absolute = urljoin(self.domain.rstrip("/") + "/", raw)
        parsed = urlparse(absolute)
        if parsed.scheme not in {"http", "https"} or not parsed.hostname:
            return ""
        return "" if is_ssrf_blocked_url(absolute) else absolute

    @classmethod
    def _slug_from_series_href(cls, href: object) -> str:
        raw = str(href or "").strip()
        path = urlparse(raw).path if "://" in raw else raw.split("?", 1)[0].split("#", 1)[0]
        match = cls._SERIES_PATH_RE.fullmatch(path or "")
        slug = match.group(1).strip() if match else ""
        return slug if cls._SLUG_RE.fullmatch(slug) else ""

    @classmethod
    def _episode_slug(cls, value: object) -> str:
        raw = str(value or "").strip()
        if "://" in raw:
            path = urlparse(raw).path
        else:
            path = raw.split("?", 1)[0].split("#", 1)[0]
        slug = path.strip("/")
        if "/" in slug or not cls._SLUG_RE.fullmatch(slug):
            return ""
        return slug if "episode" in slug.lower() else ""

    @classmethod
    def _audio_variant_from_episode_href(cls, value: object) -> str:
        try:
            fragment = urlparse(str(value or "").strip()).fragment.strip().lower()
        except ValueError:
            return ""
        return cls._AUDIO_VARIANT_BY_FRAGMENT.get(fragment, "")

    def _get_text(self, path_or_url: str, *, referer: str = "") -> str:
        headers = {"Referer": referer} if referer else None
        response = self._get(path_or_url, headers=headers, timeout=self.TIMEOUT)
        response.raise_for_status()
        return response_text(response)

    def _get_soup(self, path_or_url: str, *, referer: str = ""):
        return make_soup(self._get_text(path_or_url, referer=referer))

    def _ensure_series_document_cache(self) -> None:
        if not hasattr(self, "_series_document_lock"):
            self._series_document_lock = RLock()
            self._series_document_cache = OrderedDict()
            self._series_document_inflight = {}

    def _get_series_document(self, series_id: str) -> str:
        self._ensure_series_document_cache()
        cache = self._series_document_cache
        lock = self._series_document_lock

        waits = 0
        while waits < 3:
            now = monotonic()
            with lock:
                cached = cache.get(series_id)
                if cached is not None:
                    expires_at, document = cached
                    if now < expires_at:
                        cache.move_to_end(series_id)
                        return document
                    cache.pop(series_id, None)

                wait_for = self._series_document_inflight.get(series_id)
                if wait_for is None:
                    wait_for = Event()
                    self._series_document_inflight[series_id] = wait_for
                    owns_request = True
                else:
                    owns_request = False

            if not owns_request:
                waits += 1
                wait_for.wait(timeout=max(1.0, float(self.TIMEOUT) + 1.0))
                continue

            document = ""
            try:
                document = self._get_text(f"/series/{series_id}")
                return document
            finally:
                with lock:
                    if document:
                        cache[series_id] = (
                            monotonic() + self._SERIES_DOCUMENT_TTL_SECONDS,
                            document,
                        )
                        cache.move_to_end(series_id)
                        while len(cache) > self._SERIES_DOCUMENT_CACHE_MAX_ENTRIES:
                            cache.popitem(last=False)
                    signal = self._series_document_inflight.pop(series_id, None)
                    if signal is not None:
                        signal.set()

        raise TimeoutError("AnimeGG series page did not finish loading.")

    def _get_series_soup(self, series_id: str):
        return make_soup(self._get_series_document(series_id))

    def _extract_cards(self, soup, limit: int = 48) -> list[dict]:
        cards: list[dict] = []
        seen: set[str] = set()

        for link in soup.find_all("a", href=True):
            href = str(link.get("href") or "").strip()
            absolute = self._same_source_url(href)
            slug = self._slug_from_series_href(href)
            if not absolute or not slug or slug in seen:
                continue

            node = link
            title_node = link.select_one("h1, h2, h3, .title, .series-title")
            image_node = link.select_one("img")
            for _ in range(3):
                if title_node is not None and image_node is not None:
                    break
                node = getattr(node, "parent", None)
                if node is None:
                    break
                title_node = title_node or node.select_one("h1, h2, h3, .title, .series-title")
                image_node = image_node or node.select_one("img")

            title = self._clean(
                (title_node.get_text(" ", strip=True) if title_node is not None else "")
                or link.get("title")
                or link.get_text(" ", strip=True)
            )
            if not title or title.lower() in {
                "all", "popular", "ongoing", "completed", "new", "watch anime",
            }:
                continue

            image = ""
            if image_node is not None:
                image = self._safe_asset_url(
                    image_node.get("data-src") or image_node.get("data-lazy-src") or image_node.get("src")
                )

            nearby = self._clean(node.get_text(" ", strip=True) if node is not None else "")
            episode_match = self._EP_NUM_RE.search(nearby)
            latest = f"Episode {episode_match.group(1)}" if episode_match else ""

            seen.add(slug)
            cards.append({"id": slug, "title": title, "image": upgrade_cover_url(image), "latestChapter": latest})
            if len(cards) >= limit:
                break

        return cards

    @cached("animegg_home_v2", ttl_seconds=1800)
    def get_home_page_sections(self):
        updated: list[dict] = []
        popular: list[dict] = []
        try:
            updated = self._extract_cards(
                self._get_soup("/popular-series?sortBy=createdAt&sortDirection=DESC"),
                limit=36,
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            pass
        try:
            popular = self._extract_cards(self._get_soup("/popular-series"), limit=24)
        except CloudflareBlockedError:
            if not updated:
                raise
        except Exception:
            pass
        return {"updated": updated, "popular": popular}

    def search_manga(self, query: str):
        q = self._clean(query)
        if not q:
            return []
        try:
            soup = self._get_soup(f"/search/?q={quote_plus(q)}")
            cards = self._extract_cards(soup, limit=40)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

        tokens = [token for token in re.split(r"\s+", q.lower()) if len(token) > 1]

        def score(card: dict) -> tuple:
            haystack = f"{card.get('title', '')} {card.get('id', '')}".lower()
            misses = sum(token not in haystack for token in tokens)
            exact = 0 if (card.get("title") or "").strip().lower() == q.lower() else 1
            return misses, exact, card.get("title") or ""

        cards.sort(key=score)
        return cards

    def _normalise_series_id(self, value: object) -> str:
        raw = str(value or "").strip()
        slug = self._slug_from_series_href(raw)
        if slug:
            if "://" not in raw or self._same_source_url(raw):
                return slug
        raw = raw.strip("/")
        return raw if self._SLUG_RE.fullmatch(raw) else ""

    @staticmethod
    def _detail_title(soup, fallback: str) -> str:
        for element in soup.find_all("h1"):
            if element.select_one(".navbar-brand, #logo") is not None:
                continue
            title = AnimeGg._clean(element.get_text(" ", strip=True))
            if title and title.lower() not in {"watch anime online"}:
                return title
        return fallback.replace("-", " ").title()

    def get_manga_details(self, manga_id: str):
        mid = self._normalise_series_id(manga_id)
        if not mid:
            return {"id": "", "title": "", "description": "", "image": "", "source": self.SITE_TAG}
        try:
            soup = self._get_series_soup(mid)
            title = self._detail_title(soup, mid)
            poster = soup.select_one(".media img.media-object, img.media-object")
            image = self._safe_asset_url(
                poster.get("data-src") or poster.get("data-lazy-src") or poster.get("src")
                if poster is not None
                else ""
            )
            if not image:
                og = soup.select_one("meta[property='og:image'], meta[name='og:image']")
                image = self._safe_asset_url(og.get("content") if og is not None else "")

            summary = soup.select_one("p.ptext")
            description = self._clean(summary.get_text(" ", strip=True) if summary is not None else "")
            description = re.sub(r"^plot\s+summary\s*:\s*", "", description, flags=re.I)

            genres = []
            for tag in soup.select("ul.tagscat a"):
                value = self._clean(tag.get_text(" ", strip=True))
                if value and value not in genres:
                    genres.append(value)
            if genres:
                description = f"{description}\n\nGenres: {', '.join(genres)}".strip()

            return {
                "id": mid,
                "title": title,
                "description": description,
                "image": upgrade_cover_url(image),
                "source": self.SITE_TAG,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return {
                "id": mid,
                "title": mid.replace("-", " ").title(),
                "description": "",
                "image": "",
                "source": self.SITE_TAG,
            }

    def _episode_variant_rows(self, soup, series_id: str) -> dict[str, list[dict]]:
        rows: dict[str, list[dict]] = {"sub": [], "dub": [], "default": []}
        seen: dict[str, set[str]] = {key: set() for key in rows}

        for link in soup.select("a.anm_det_pop[href], a[href*='-episode-']"):
            href = str(link.get("href") or "").strip()
            if not self._same_source_url(href):
                continue
            slug = self._episode_slug(href)
            if not slug:
                continue
            if not slug.startswith(series_id + "-"):
                continue

            text = self._clean(link.get_text(" ", strip=True))
            match = self._EP_WORD_NUM_RE.search(f"{text} {slug.replace('-', ' ')}")
            if not match:
                continue

            variant = self._audio_variant_from_episode_href(href) or "default"
            if slug in seen[variant]:
                continue
            seen[variant].add(slug)

            fragment = self._AUDIO_FRAGMENT_BY_VARIANT.get(variant, "")
            episode_id = f"{slug}#{fragment}" if fragment else slug
            rows[variant].append({
                "id": episode_id,
                "name": f"Episode {int(match.group(1))}",
                "_number": int(match.group(1)),
            })

        for variant_rows in rows.values():
            variant_rows.sort(key=lambda item: item["_number"], reverse=True)
            for episode in variant_rows:
                episode.pop("_number", None)
        return rows

    @staticmethod
    def _variant_payload(variant: str, episodes: list[dict]) -> dict:
        return {
            "id": variant,
            "label": "Sub" if variant == "sub" else "Dub" if variant == "dub" else "Default",
            "episodes": [dict(episode) for episode in episodes],
        }

    def get_episode_variants(self, manga_id: str):
        mid = self._normalise_series_id(manga_id)
        if not mid:
            return self._unavailable_episodes("AnimeGG rejected an invalid series id.")
        try:
            rows = self._episode_variant_rows(self._get_series_soup(mid), mid)
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_episodes("AnimeGG episode data could not be loaded.")

        explicit = [variant for variant in ("sub", "dub") if rows[variant]]
        if explicit:
            default_variant = "sub" if rows["sub"] else "dub"
            return {
                "defaultVariant": default_variant,
                "variants": [self._variant_payload(variant, rows[variant]) for variant in explicit],
            }

        if rows["default"]:
            return {
                "defaultVariant": "default",
                "variants": [self._variant_payload("default", rows["default"])],
            }
        return self._unavailable_episodes("AnimeGG did not provide playable episode metadata.")

    def get_chapters(self, manga_id: str):
        variants = self.get_episode_variants(manga_id)
        if isinstance(variants, dict) and "_error" in variants:
            return variants
        if not isinstance(variants, dict):
            return self._unavailable_episodes("AnimeGG did not provide playable episode metadata.")

        default_variant = str(variants.get("defaultVariant") or "")
        for variant in variants.get("variants") or []:
            if isinstance(variant, dict) and variant.get("id") == default_variant:
                episodes = variant.get("episodes")
                if isinstance(episodes, list):
                    return [dict(episode) for episode in episodes if isinstance(episode, dict)]
        return self._unavailable_episodes("AnimeGG did not provide playable episode metadata.")

    @staticmethod
    def _quality_score(label: str) -> int:
        match = AnimeGg._QUALITY_RE.search(label or "")
        return int(match.group(1)) if match else 0

    def _extract_direct_sources(self, html: str) -> list[tuple[int, str]]:
        candidates: list[tuple[int, str]] = []
        seen: set[str] = set()
        for block in self._JSON_BLOCK_RE.finditer(html or ""):
            text = block.group(0)
            file_m = self._FILE_ATTR_RE.search(text)
            label_m = self._LABEL_ATTR_RE.search(text)
            if not file_m or not label_m:
                continue
            media = self._same_source_url(file_m.group(1))
            parsed = urlparse(media)
            if not media or not parsed.path.lower().endswith((".mp4", ".webm", ".m3u8")):
                continue
            if media in seen:
                continue
            seen.add(media)
            candidates.append((self._quality_score(label_m.group(1)), media))
        candidates.sort(key=lambda value: value[0], reverse=True)
        return candidates

    def _preferred_embed_from_page(self, soup, requested_variant: str = "") -> tuple[str, bool]:
        requested = str(requested_variant or "").strip().lower()
        if requested not in {"", "sub", "dub"}:
            return "", False

        for tab in soup.select("#videos a[data-version][href^='#']"):
            version = self._AUDIO_VARIANT_BY_FRAGMENT.get(
                self._clean(tab.get("data-version")).lower(),
                "",
            )
            if not version:
                continue
            if requested and version != requested:
                continue
            if not requested and version != "sub":
                continue
            tab_id = str(tab.get("href") or "").lstrip("#")
            if not tab_id:
                continue
            container = soup.find(id=tab_id)
            iframe = container.select_one("iframe[src]") if container is not None else None
            candidate = self._same_source_url(iframe.get("src") if iframe is not None else "")
            if candidate and urlparse(candidate).path.startswith("/embed/"):
                return candidate, version == "sub"

        if requested:
            return "", False

        for iframe in soup.select("iframe.video[src], iframe[src]"):
            candidate = self._same_source_url(iframe.get("src"))
            if candidate and urlparse(candidate).path.startswith("/embed/"):
                return candidate, False
        return "", False

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        mid = self._normalise_series_id(manga_id)
        episode = self._episode_slug(chapter_id)
        requested_variant = self._audio_variant_from_episode_href(chapter_id)
        if not mid or not episode or not episode.startswith(mid + "-"):
            return self._unavailable_playback("AnimeGG rejected an invalid episode page id.")

        page_url = self._same_source_url(f"/{episode}")
        try:
            page_html = self._get_text(page_url)
            embed_url, has_subtitles = self._preferred_embed_from_page(
                make_soup(page_html),
                requested_variant,
            )
            if not embed_url:
                if requested_variant:
                    return self._unavailable_playback(
                        f"AnimeGG did not provide the requested {requested_variant.title()} rendition for this episode."
                    )
                return self._unavailable_playback("AnimeGG did not provide a safe embedded player for this episode.")

            player_html = self._get_text(embed_url, referer=page_url)
            sources = self._extract_direct_sources(player_html)
            if not sources:
                return self._unavailable_playback("AnimeGG player did not provide a current playable media source.")

            resolved_episode_id = (
                f"{episode}#{self._AUDIO_FRAGMENT_BY_VARIANT[requested_variant]}"
                if requested_variant
                else episode
            )
            return {
                "id": resolved_episode_id,
                "mangaId": mid,
                "chapterId": resolved_episode_id,
                "pages": [],
                "mediaKind": "video",
                "streamPageUrl": page_url,
                "embedUrl": embed_url,
                "streamUrl": sources[0][1],
                "streamReferer": embed_url,
                "hasSubtitles": has_subtitles,
                "subtitleLanguage": "en" if has_subtitles else "",
                "subtitles": [],
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_playback("AnimeGG playback data could not be loaded.")


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._get_series_soup(self._normalise_series_id(slug)), offset=offset, limit=limit)


SCRAPER_CLASS = AnimeGg
