from __future__ import annotations

import html as html_lib
import json
import re
from urllib.parse import urlparse

from ._anime import (
    episode_sort_key,
    safe_external_url,
    unavailable_episodes,
    unavailable_playback,
)
from ._base import BaseHttpScraper
from ._comments import guarded_page_comments
from ._errors import CloudflareBlockedError, SsrfBlockedError
from ._http import is_blocked_literal_url, is_ssrf_blocked_url, response_text, upgrade_cover_url
from .cache import cached


class Kaa(BaseHttpScraper):
    """KickAssAnime (`kaa.lt`) JSON API adapter with Sub/Dub variants and HLS streams."""

    SITE_TAG = "kaa"
    BASE_URL = "https://kaa.lt"
    TIMEOUT = 15

    _SLUG_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,180}$")
    _EP_REF_RE = re.compile(
        r"^(?P<show>[A-Za-z0-9._-]+)__ep__(?P<ep_num>[A-Za-z0-9._-]+)__(?P<ep_slug>[A-Za-z0-9_-]+)"
        r"(?:#(?P<variant>sub|dub|default))?(?:\|(?P<server>[a-z0-9_-]+))?$",
        re.I,
    )
    _M3U8_RE = re.compile(r"https?://[^\s\"'<>\\]+\.m3u8[^\s\"'<>\\]*", re.I)
    _SUBTITLE_OBJ_RE = re.compile(
        r'"language"\s*:\s*\[0,\s*"([^"]+)"\][^{]*?'
        r'"name"\s*:\s*\[0,\s*"([^"]+)"\][^{]*?'
        r'"src"\s*:\s*\[0,\s*"(https?://[^"]+)"\]',
        re.I,
    )
    _SCHEMELESS_URL_RE = re.compile(r'"(?:https:)?/+([A-Za-z0-9])')
    _SERVER_ID_CLEAN_RE = re.compile(r"[^a-z0-9_-]")

    def __init__(self):
        super().__init__()
        self.session.headers.update({
            "Accept": "application/json, text/html, */*;q=0.8",
            "Origin": self.domain,
            "Referer": f"{self.domain}/",
        })

    @staticmethod
    def _unavailable_episodes(reason: str) -> dict:
        return unavailable_episodes(reason)

    @staticmethod
    def _unavailable_playback(reason: str) -> dict:
        return unavailable_playback(reason)

    def _safe_external_url(self, value: object) -> str:
        return safe_external_url(
            value,
            is_blocked=is_ssrf_blocked_url,
            check_literal=True,
        )

    def _get_json(self, path: str, *, params: dict | None = None):
        resp = self._get(path, params=params, headers={"Referer": f"{self.domain}/"}, timeout=self.TIMEOUT)
        if self._looks_like_cloudflare(resp):
            raise CloudflareBlockedError("Cloudflare blocked request")
        if hasattr(resp, "raise_for_status"):
            resp.raise_for_status()
        elif getattr(resp, "status_code", 200) >= 400:
            raise RuntimeError(f"HTTP {resp.status_code}")
        return json.loads(response_text(resp))

    def _post_json(self, path: str, payload: dict):
        url = self._full_url(path)
        if not url or is_blocked_literal_url(url) or is_ssrf_blocked_url(url):
            raise SsrfBlockedError("internal or invalid host blocked")
        resp = self.session.post(
            url,
            json=payload,
            headers={"Referer": f"{self.domain}/", "Origin": self.domain},
            allow_redirects=False,
            timeout=self.TIMEOUT,
        )
        if self._looks_like_cloudflare(resp):
            raise CloudflareBlockedError("Cloudflare blocked request")
        resp.raise_for_status()
        return json.loads(response_text(resp))

    def _poster_url(self, poster: object) -> str:
        if not isinstance(poster, dict):
            return ""
        slug = str(poster.get("hq") or poster.get("sm") or "").strip().lstrip("/")
        if not slug:
            return ""
        formats = [str(fmt).lower() for fmt in (poster.get("formats") or [])]
        ext = "jpg" if "jpeg" in formats or "jpg" in formats or not formats else formats[0]
        return upgrade_cover_url(f"{self.domain}/image/poster/{slug}.{ext}")

    def _card_from_item(self, item: object) -> dict | None:
        if not isinstance(item, dict):
            return None
        slug = str(item.get("slug") or "").strip().strip("/")
        if not slug or not self._SLUG_RE.fullmatch(slug):
            return None
        title = self._clean_text(item.get("title_en") or item.get("title") or slug)
        if not title:
            return None
        ep_num = item.get("episode_number") or item.get("episode_string")
        latest = f"Episode {ep_num}" if ep_num not in (None, "") else ""
        return {
            "id": slug,
            "title": title,
            "image": self._poster_url(item.get("poster")),
            "latestChapter": latest,
        }

    def _cards_from_list(self, items: object, limit: int = 36) -> list[dict]:
        if not isinstance(items, list):
            return []
        cards: list[dict] = []
        seen: set[str] = set()
        for item in items:
            card = self._card_from_item(item)
            if not card or card["id"] in seen:
                continue
            seen.add(card["id"])
            cards.append(card)
            if len(cards) >= limit:
                break
        return cards

    @cached("kaa_home_v1", ttl_seconds=900)
    def get_home_page_sections(self):
        sections = {"updated": [], "popular": [], "featured": []}
        endpoints = (
            ("updated", "/api/show/recent"),
            ("popular", "/api/show/popular"),
            ("featured", "/api/show/trending"),
        )
        for key, path in endpoints:
            try:
                data = self._get_json(path, params={"page": 1})
                sections[key] = self._cards_from_list(data.get("result"), limit=36)
            except CloudflareBlockedError:
                if key == "updated":
                    raise
            except Exception:
                pass
        return sections

    @cached("kaa_latest_batch_v1", ttl_seconds=180)
    def get_latest_batch(self, offset=0, limit=30):
        try:
            safe_offset = max(0, int(offset or 0))
        except (TypeError, ValueError):
            safe_offset = 0
        try:
            safe_limit = max(1, min(int(limit or 30), 36))
        except (TypeError, ValueError):
            safe_limit = 30

        page_size = 36
        page = (safe_offset // page_size) + 1
        page_offset = safe_offset % page_size
        try:
            data = self._get_json("/api/show/recent", params={"page": page})
            cards = self._cards_from_list(data.get("result"), limit=page_size)
            had_next = bool(data.get("hadNext"))
        except CloudflareBlockedError:
            raise
        except Exception:
            cards = []
            had_next = False

        batch = cards[page_offset:page_offset + safe_limit]
        next_offset = safe_offset + len(batch)
        has_more = (page_offset + len(batch) < len(cards)) or (had_next and bool(batch))
        return {"cards": batch, "hasMore": has_more, "nextOffset": next_offset}

    def search_manga(self, query: str):
        q = (query or "").strip()
        if not q:
            return []
        try:
            data = self._post_json("/api/search", {"query": q})
            return self._cards_from_list(data, limit=40)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def _normalise_series_id(self, manga_id: object) -> str:
        raw = str(manga_id or "").strip().strip("/")
        if "/anime/" in raw:
            raw = raw.split("/anime/", 1)[-1].split("/", 1)[0].split("?", 1)[0]
        return raw if self._SLUG_RE.fullmatch(raw) else ""

    def get_manga_details(self, manga_id: str):
        slug = self._normalise_series_id(manga_id)
        if not slug:
            return {"id": "", "title": "", "description": "", "image": "", "source": self.SITE_TAG}
        try:
            data = self._get_json(f"/api/show/{slug}")
            title = self._clean_text(data.get("title_en") or data.get("title") or slug)
            description = self._clean_text(data.get("synopsis") or "")
            genres = []
            for raw_genre in data.get("genres") or []:
                genre = self._clean_text(raw_genre)
                if genre:
                    genres.append(genre)
            if genres:
                genre_line = f"Genres: {', '.join(genres)}"
                description = f"{description}\n\n{genre_line}".strip() if description else genre_line
            return {
                "id": slug,
                "title": title,
                "description": description,
                "image": self._poster_url(data.get("poster")),
                "source": self.SITE_TAG,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return {
                "id": slug,
                "title": slug.replace("-", " ").title(),
                "description": "",
                "image": "",
                "source": self.SITE_TAG,
            }

    @staticmethod
    def _episode_sort_key(item: dict) -> float:
        return episode_sort_key(item)

    def _fetch_locale_episodes(self, slug: str, locale: str, variant_id: str) -> list[dict]:
        first = self._get_json(f"/api/show/{slug}/episodes", params={"ep": 1, "lang": locale})
        pages = first.get("pages") or []
        results = list(first.get("result") or [])
        if isinstance(pages, list) and len(pages) > 1:
            for page_info in pages[1:20]:
                page_num = page_info.get("number") if isinstance(page_info, dict) else None
                if not isinstance(page_num, int) or page_num <= 1:
                    continue
                extra = self._get_json(f"/api/show/{slug}/episodes", params={"page": page_num, "lang": locale})
                results.extend(extra.get("result") or [])

        episodes: list[dict] = []
        seen: set[str] = set()
        for ep in results:
            if not isinstance(ep, dict):
                continue
            ep_slug = str(ep.get("slug") or "").strip()
            ep_str = str(ep.get("episode_string") or ep.get("episode_number") or "").strip()
            if not ep_slug or not ep_str:
                continue
            ep_id = f"{slug}__ep__{ep_str}__{ep_slug}#{variant_id}"
            if ep_id in seen:
                continue
            seen.add(ep_id)
            ep_title = self._clean_text(ep.get("title") or "")
            label = f"Episode {ep_str}"
            if ep_title and ep_title.lower() not in {label.lower(), f"ep {ep_str}", f"episode {ep_str}"}:
                label = f"{label}: {ep_title}"
            episodes.append({"id": ep_id, "name": label})

        episodes.sort(key=self._episode_sort_key, reverse=True)
        return episodes

    def _episode_servers_for(self, slug: str, episode_id: str) -> list[dict]:
        parsed = self._EP_REF_RE.fullmatch((episode_id or "").strip())
        if not parsed:
            return []
        ep_num = parsed.group("ep_num")
        ep_slug = parsed.group("ep_slug")
        try:
            ep_data = self._get_json(f"/api/show/{slug}/episode/ep-{ep_num}-{ep_slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

        servers: list[dict] = []
        seen: set[str] = set()
        for raw in ep_data.get("servers") or []:
            if not isinstance(raw, dict):
                continue
            name = self._clean_text(raw.get("name") or raw.get("shortName") or "")
            src = self._safe_external_url(raw.get("src"))
            if not name or not src:
                continue
            server_id = self._SERVER_ID_CLEAN_RE.sub("", name.lower())[:24]
            host = (urlparse(src).hostname or "").lower().rstrip(".")
            if not server_id or server_id in seen or not host:
                continue
            seen.add(server_id)
            servers.append({"id": server_id, "label": name[:64], "host": host})
        return servers

    def get_episode_variants(self, manga_id: str):
        slug = self._normalise_series_id(manga_id)
        if not slug:
            return self._unavailable_episodes("KickAssAnime rejected an invalid series id.")
        try:
            show = self._get_json(f"/api/show/{slug}")
            raw_locales = [str(loc).strip() for loc in (show.get("locales") or []) if str(loc).strip()]
            locale_map: list[tuple[str, str, str]] = []
            if "ja-JP" in raw_locales:
                locale_map.append(("sub", "Sub", "ja-JP"))
            if "en-US" in raw_locales:
                locale_map.append(("dub", "Dub", "en-US"))
            if not locale_map and raw_locales:
                locale_map.append(("default", "Default", raw_locales[0]))
            if not locale_map:
                locale_map.append(("sub", "Sub", "ja-JP"))

            variants: list[dict] = []
            for variant_id, label, locale in locale_map:
                eps = self._fetch_locale_episodes(slug, locale, variant_id)
                if eps:
                    variants.append({"id": variant_id, "label": label, "episodes": eps})

            if not variants:
                return self._unavailable_episodes("KickAssAnime did not provide playable episode metadata.")

            default_variant = "sub" if any(v["id"] == "sub" for v in variants) else variants[0]["id"]
            sample_ep = variants[0]["episodes"][0]["id"]
            servers = self._episode_servers_for(slug, sample_ep)
            return {
                "defaultVariant": default_variant,
                "variants": variants,
                "servers": servers,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_episodes("KickAssAnime episode data could not be loaded.")

    def get_chapters(self, manga_id: str):
        variants = self.get_episode_variants(manga_id)
        if isinstance(variants, dict) and "_error" in variants:
            return variants
        default_id = str(variants.get("defaultVariant") or "")
        for variant in variants.get("variants") or []:
            if variant.get("id") == default_id:
                return [dict(ep) for ep in variant.get("episodes") or []]
        return self._unavailable_episodes("KickAssAnime did not provide playable episode metadata.")

    def _extract_krussdomi_media(self, embed_url: str) -> tuple[str, list[dict]]:
        resp = self._get(embed_url, headers={"Referer": f"{self.domain}/"}, timeout=self.TIMEOUT)
        if self._looks_like_cloudflare(resp):
            raise CloudflareBlockedError("Cloudflare blocked request")
        resp.raise_for_status()
        decoded = html_lib.unescape(response_text(resp))
        # CatStream serializes protocol-relative ("//host/...") and triple-slash
        # ("https:///host/...") URLs; normalize both before extracting.
        decoded = self._SCHEMELESS_URL_RE.sub(r'"https://\1', decoded)

        stream_url = ""
        for match in self._M3U8_RE.finditer(decoded):
            candidate = self._safe_external_url(match.group(0))
            if candidate:
                stream_url = candidate
                break

        subtitles: list[dict] = []
        seen_sub_urls: set[str] = set()
        for lang, name, sub_src in self._SUBTITLE_OBJ_RE.findall(decoded):
            sub_url = self._safe_external_url(sub_src)
            if not sub_url or sub_url in seen_sub_urls or "preview" in sub_url.lower():
                continue
            seen_sub_urls.add(sub_url)
            lang_clean = self._clean_text(lang).lower()
            subtitles.append({
                "url": sub_url,
                "language": lang_clean or "en",
                "label": self._clean_text(name) or lang_clean.upper(),
                "default": lang_clean.startswith("en"),
            })
        return stream_url, subtitles

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        slug = self._normalise_series_id(manga_id)
        parsed = self._EP_REF_RE.fullmatch(str(chapter_id or "").strip())
        if not slug or not parsed or parsed.group("show") != slug:
            return self._unavailable_playback("KickAssAnime rejected an invalid episode id.")

        ep_num = parsed.group("ep_num")
        ep_slug = parsed.group("ep_slug")
        variant = (parsed.group("variant") or "sub").lower()
        preferred_server = (parsed.group("server") or "").lower()
        page_url = f"{self.domain}/anime/{slug}/ep-{ep_num}-{ep_slug}"

        try:
            ep_data = self._get_json(f"/api/show/{slug}/episode/ep-{ep_num}-{ep_slug}")
            raw_servers = [s for s in (ep_data.get("servers") or []) if isinstance(s, dict)]
            candidates: list[tuple[str, str]] = []
            for srv in raw_servers:
                name = self._SERVER_ID_CLEAN_RE.sub("", str(srv.get("name") or srv.get("shortName") or "").lower())[:24]
                src = self._safe_external_url(srv.get("src"))
                if name and src:
                    candidates.append((name, src))

            if not candidates:
                return self._unavailable_playback("KickAssAnime did not provide a safe video server for this episode.")

            if preferred_server:
                candidates.sort(key=lambda item: 0 if item[0] == preferred_server else 1)
            else:
                candidates.sort(key=lambda item: 0 if "vid" in item[0] or "type=dash" not in item[1].lower() else 1)

            chosen_embed = ""
            chosen_stream = ""
            chosen_subs: list[dict] = []
            for srv_name, embed_url in candidates:
                stream_url, subs = self._extract_krussdomi_media(embed_url)
                if stream_url:
                    chosen_embed = embed_url
                    chosen_stream = stream_url
                    chosen_subs = subs
                    break
                if preferred_server and srv_name == preferred_server:
                    chosen_embed = embed_url
                    chosen_subs = subs
                    break
                if not chosen_embed:
                    chosen_embed = embed_url
                    chosen_subs = subs

            if not chosen_stream and not chosen_embed:
                return self._unavailable_playback("KickAssAnime did not provide a playable stream.")

            embed_host = urlparse(chosen_embed).hostname or ""
            stream_referer = f"https://{embed_host}/" if embed_host else f"{self.domain}/"
            is_dub = variant == "dub"
            has_subs = (not is_dub) and bool(chosen_subs or chosen_stream)
            clean_id = f"{slug}__ep__{ep_num}__{ep_slug}#{variant}"
            return {
                "id": clean_id,
                "mangaId": slug,
                "chapterId": clean_id,
                "pages": [],
                "mediaKind": "video",
                "streamPageUrl": page_url,
                "embedUrl": chosen_embed,
                "streamUrl": chosen_stream,
                "streamReferer": stream_referer,
                "hasSubtitles": has_subs,
                "subtitleLanguage": "en" if has_subs else "",
                "subtitles": [] if is_dub else chosen_subs,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_playback("KickAssAnime playback data could not be loaded.")

    def get_series_comments(self, manga_id, offset=0, limit=30):
        slug = self._normalise_series_id(manga_id)
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(
            lambda: self._get(f"/anime/{slug}", headers={"Accept": "text/html,*/*;q=0.8"}),
            offset=offset,
            limit=limit,
        )


SCRAPER_CLASS = Kaa
