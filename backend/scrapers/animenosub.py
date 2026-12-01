from __future__ import annotations

import base64
import json
import re
from urllib.parse import quote_plus, urlparse

from Crypto.Cipher import AES

from ._base import BaseHttpScraper
from ._comments import guarded_page_comments
from ._errors import CloudflareBlockedError
from ._http import is_blocked_literal_url, is_ssrf_blocked_url, make_soup, response_text, upgrade_cover_url
from ._megaplay import resolve_megaplay_stream
from .cache import cached


def _b64u_decode(value: str) -> bytes:
    cleaned = str(value or "").strip().replace("-", "+").replace("_", "/")
    if not cleaned:
        return b""
    pad = (-len(cleaned)) % 4
    if pad:
        cleaned += "=" * pad
    return base64.b64decode(cleaned)


def decrypt_byse_playback(playback: dict) -> dict:
    """Decrypt Byse/FileMoon AES-256-GCM playback payload using key_parts and version."""
    if not isinstance(playback, dict):
        return {}
    if str(playback.get("algorithm") or "").upper() != "AES-256-GCM":
        return {}
    try:
        version = int(str(playback.get("version") or "").strip())
    except ValueError:
        return {}
    parts = playback.get("key_parts") or []
    if not isinstance(parts, list) or not (1 <= version <= 20):
        return {}
    idx_a = version - 1
    idx_b = (31 - version) - 1
    if not (0 <= idx_a < len(parts) and 0 <= idx_b < len(parts)):
        return {}
    key = _b64u_decode(str(parts[idx_a])) + _b64u_decode(str(parts[idx_b]))
    iv = _b64u_decode(str(playback.get("iv") or ""))
    raw = _b64u_decode(str(playback.get("payload") or ""))
    if len(key) not in (16, 24, 32) or len(raw) <= 16 or not iv:
        return {}
    ciphertext, tag = raw[:-16], raw[-16:]
    plaintext = AES.new(key, AES.MODE_GCM, nonce=iv).decrypt_and_verify(ciphertext, tag)
    data = json.loads(plaintext.decode("utf-8"))
    return data if isinstance(data, dict) else {}


class AnimeNoSub(BaseHttpScraper):
    """AnimeNoSub (`animenosub.to`) adapter supporting Sub/Dub mirrors, `-dub` siblings, and Byse/MegaPlay HLS."""

    SITE_TAG = "animenosub"
    BASE_URL = "https://animenosub.to"
    TIMEOUT = 15

    _SLUG_RE = re.compile(r"^[a-z0-9][a-z0-9._-]{0,200}$", re.I)
    _EP_REF_RE = re.compile(
        r"^(?P<slug>[a-z0-9][a-z0-9._-]{0,220}?)(?:#(?P<variant>sub|dub|default))?(?:\|(?P<server>[a-z0-9_-]+))?$",
        re.I,
    )
    _BYSE_CODE_RE = re.compile(r"/e/([A-Za-z0-9_-]{6,40})", re.I)
    _IFRAME_SRC_RE = re.compile(r'<iframe[^>]+src=["\']([^"\']+)["\']', re.I)

    def __init__(self):
        super().__init__()
        self.session.headers.update({"Referer": f"{self.domain}/"})

    @staticmethod
    def _unavailable_episodes(reason: str) -> dict:
        return {"_error": {"type": "EpisodesUnavailable", "message": reason}}

    @staticmethod
    def _unavailable_playback(reason: str) -> dict:
        return {"_error": {"type": "PlaybackUnavailable", "message": reason}}

    def _safe_external_url(self, value: object) -> str:
        raw = str(value or "").strip()
        if not raw:
            return ""
        if raw.startswith("//"):
            raw = "https:" + raw
        parsed = urlparse(raw)
        if parsed.scheme not in {"http", "https"} or not parsed.hostname:
            return ""
        if is_blocked_literal_url(raw) or is_ssrf_blocked_url(raw, strict_dns=False):
            return ""
        return raw

    def _get_page_response(self, path_or_url: str, *, referer: str = ""):
        headers = {"Referer": referer} if referer else {"Referer": f"{self.domain}/"}
        resp = self._get(path_or_url, headers=headers, timeout=self.TIMEOUT)
        if self._looks_like_cloudflare(resp):
            raise CloudflareBlockedError("Cloudflare blocked request")
        if hasattr(resp, "raise_for_status"):
            resp.raise_for_status()
        elif getattr(resp, "status_code", 200) >= 400:
            raise RuntimeError(f"HTTP {resp.status_code}")
        return resp

    def _get_page_soup(self, path_or_url: str, *, referer: str = ""):
        return make_soup(response_text(self._get_page_response(path_or_url, referer=referer)))

    def _series_slug_from_href(self, href: object) -> str:
        raw = str(href or "").strip()
        if not raw:
            return ""
        path = urlparse(raw).path if "://" in raw else raw.split("?", 1)[0].split("#", 1)[0]
        match = re.fullmatch(r"/?anime/([^/]+)/?", path or "", re.I)
        slug = match.group(1).strip() if match else ""
        return slug if self._SLUG_RE.fullmatch(slug) else ""

    def _episode_slug_from_href(self, href: object) -> str:
        raw = str(href or "").strip()
        if not raw:
            return ""
        path = urlparse(raw).path if "://" in raw else raw.split("?", 1)[0].split("#", 1)[0]
        slug = path.strip("/")
        if "/" in slug or not self._SLUG_RE.fullmatch(slug):
            return ""
        return slug

    def _extract_cards(self, soup, limit: int = 40) -> list[dict]:
        cards: list[dict] = []
        seen: set[str] = set()
        for item in soup.select(".bsx"):
            link = item.select_one("a[href]")
            if link is None:
                continue
            slug = self._series_slug_from_href(link.get("href"))
            if not slug or slug in seen:
                continue
            title_el = item.select_one(".tt h2") or item.select_one(".tt") or item.select_one("h2")
            title = self._clean_text(title_el.get_text(" ", strip=True) if title_el else link.get("title"))
            if not title:
                continue
            img = item.select_one("img")
            img_url = ""
            if img is not None:
                img_url = self._absolutize(
                    img.get("data-src") or img.get("data-lazy-src") or img.get("src") or ""
                )
            epx = item.select_one(".epx")
            latest = self._clean_text(epx.get_text(" ", strip=True) if epx else "")
            seen.add(slug)
            cards.append({
                "id": slug,
                "title": title,
                "image": upgrade_cover_url(img_url),
                "latestChapter": latest,
            })
            if len(cards) >= limit:
                break
        return cards

    @cached("animenosub_home_v1", ttl_seconds=900)
    def get_home_page_sections(self):
        updated: list[dict] = []
        popular: list[dict] = []
        try:
            updated = self._extract_cards(self._get_page_soup("/anime/?order=update"), limit=36)
        except CloudflareBlockedError:
            raise
        except Exception:
            updated = []
        try:
            popular = self._extract_cards(self._get_page_soup("/anime/?order=popular"), limit=24)
        except CloudflareBlockedError:
            if not updated:
                raise
            popular = []
        except Exception:
            popular = []
        return {"updated": updated, "popular": popular}

    @cached("animenosub_latest_batch_v1", ttl_seconds=180)
    def get_latest_batch(self, offset=0, limit=30):
        try:
            safe_offset = max(0, int(offset or 0))
        except (TypeError, ValueError):
            safe_offset = 0
        try:
            safe_limit = max(1, min(int(limit or 30), 40))
        except (TypeError, ValueError):
            safe_limit = 30

        page_size = 20
        page = (safe_offset // page_size) + 1
        page_offset = safe_offset % page_size
        try:
            cards = self._extract_cards(self._get_page_soup(f"/anime/?page={page}&order=update"), limit=page_size)
        except Exception:
            cards = []

        batch = cards[page_offset:page_offset + safe_limit]
        next_offset = safe_offset + len(batch)
        has_more = (page_offset + len(batch) < len(cards)) or len(cards) >= page_size
        return {"cards": batch, "hasMore": has_more, "nextOffset": next_offset}

    def search_manga(self, query: str):
        q = (query or "").strip()
        if not q:
            return []
        try:
            soup = self._get_page_soup(f"/?s={quote_plus(q)}")
            cards = self._extract_cards(soup, limit=40)
            tokens = [t for t in re.split(r"\s+", q.lower()) if len(t) > 1]

            def rank(card: dict) -> tuple:
                title = (card.get("title") or "").lower()
                cid = (card.get("id") or "").lower()
                hay = f"{title} {cid}"
                misses = sum(t not in hay for t in tokens)
                is_dub = 1 if (cid.endswith("-dub") or re.search(r"\bdub\b", title)) else 0
                exact = 0 if title == q.lower() else 1
                return (misses, is_dub, exact, title)

            cards.sort(key=rank)
            return cards
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def _normalise_series_id(self, manga_id: object) -> str:
        raw = str(manga_id or "").strip().strip("/")
        slug = self._series_slug_from_href(raw)
        if slug:
            return slug
        return raw if self._SLUG_RE.fullmatch(raw) else ""

    def get_manga_details(self, manga_id: str):
        slug = self._normalise_series_id(manga_id)
        if not slug:
            return {"id": "", "title": "", "description": "", "image": "", "source": self.SITE_TAG}
        try:
            soup = self._get_page_soup(f"/anime/{slug}/")
            title_el = soup.select_one("h1.entry-title, h1")
            title = self._clean_text(title_el.get_text(" ", strip=True) if title_el else slug.replace("-", " ").title())
            poster = soup.select_one(".thumb img, .thumbook img, img.wp-post-image")
            image = self._absolutize(
                (poster.get("data-src") or poster.get("data-lazy-src") or poster.get("src") or "")
                if poster is not None
                else ""
            )
            desc_el = soup.select_one(".entry-content[itemprop='description'], .synp .entry-content, .desc")
            description = self._clean_text(desc_el.get_text(" ", strip=True) if desc_el else "")
            genres = [
                self._clean_text(a.get_text(" ", strip=True))
                for a in soup.select(".genxed a, .spe a[href*='/genres/']")
                if self._clean_text(a.get_text(" ", strip=True))
            ]
            if genres:
                genre_line = f"Genres: {', '.join(dict.fromkeys(genres))}"
                description = f"{description}\n\n{genre_line}".strip() if description else genre_line
            return {
                "id": slug,
                "title": title,
                "description": description,
                "image": upgrade_cover_url(image),
                "source": self.SITE_TAG,
            }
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
        m = re.search(r"(\d+(?:\.\d+)?)", str(item.get("name") or ""))
        try:
            return float(m.group(1)) if m else -1.0
        except (TypeError, ValueError):
            return -1.0

    def _scrape_series_episodes(self, slug: str) -> list[dict]:
        soup = self._get_page_soup(f"/anime/{slug}/")
        episodes: list[dict] = []
        seen: set[str] = set()
        for link in soup.select(".eplister a[href]"):
            ep_slug = self._episode_slug_from_href(link.get("href"))
            if not ep_slug or ep_slug in seen:
                continue
            seen.add(ep_slug)
            num_el = link.select_one(".epl-num")
            title_el = link.select_one(".epl-title")
            num_text = self._clean_text(num_el.get_text(" ", strip=True) if num_el else "")
            ep_title = self._clean_text(title_el.get_text(" ", strip=True) if title_el else "")
            if not num_text:
                m = re.search(r"episode[-\s]*(\d+(?:\.\d+)?)", f"{ep_title} {ep_slug}", re.I)
                num_text = m.group(1) if m else ""
            name = f"Episode {num_text}" if num_text else (ep_title or ep_slug.replace("-", " ").title())
            episodes.append({"id": ep_slug, "name": name})
        episodes.sort(key=self._episode_sort_key, reverse=True)
        return episodes

    def _parse_mirror_options(self, soup) -> list[dict]:
        mirrors: list[dict] = []
        for opt in soup.select("select.mirror option"):
            raw_val = str(opt.get("value") or "").strip()
            label = self._clean_text(opt.get_text(" ", strip=True))
            if not raw_val or not label:
                continue
            try:
                decoded = base64.b64decode(raw_val).decode("utf-8", errors="ignore")
            except Exception:
                continue
            src_match = self._IFRAME_SRC_RE.search(decoded)
            if not src_match:
                continue
            embed_url = self._safe_external_url(src_match.group(1))
            if not embed_url:
                continue

            variant = "default"
            server_name = label
            pref = re.match(r"^(SUB|DUB|RAW)\s*-\s*(.+)$", label, re.I)
            if pref:
                kind = pref.group(1).lower()
                if kind == "raw":
                    continue
                variant = kind
                server_name = self._clean_text(pref.group(2))

            server_id = re.sub(r"[^a-z0-9_-]", "", server_name.lower())[:24]
            host = (urlparse(embed_url).hostname or "").lower().rstrip(".")
            if not server_id or not host:
                continue
            mirrors.append({
                "variant": variant,
                "server_id": server_id,
                "label": server_name[:64],
                "host": host,
                "embed_url": embed_url,
            })
        return mirrors

    def get_episode_variants(self, manga_id: str):
        slug = self._normalise_series_id(manga_id)
        if not slug:
            return self._unavailable_episodes("AnimeNoSub rejected an invalid series id.")
        try:
            primary_eps = self._scrape_series_episodes(slug)
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_episodes("AnimeNoSub episode data could not be loaded.")

        if not primary_eps:
            return self._unavailable_episodes("AnimeNoSub did not provide playable episode metadata.")

        # Inspect latest episode mirrors to detect inline SUB/DUB buttons and video servers.
        mirrors: list[dict] = []
        try:
            ep_soup = self._get_page_soup(f"/{primary_eps[0]['id']}/", referer=f"{self.domain}/anime/{slug}/")
            mirrors = self._parse_mirror_options(ep_soup)
        except CloudflareBlockedError:
            raise
        except Exception:
            mirrors = []

        has_sub_mirrors = any(m["variant"] == "sub" for m in mirrors)
        has_dub_mirrors = any(m["variant"] == "dub" for m in mirrors)

        servers: list[dict] = []
        seen_srv: set[str] = set()
        for m in mirrors:
            if m["server_id"] in seen_srv:
                continue
            seen_srv.add(m["server_id"])
            servers.append({"id": m["server_id"], "label": m["label"], "host": m["host"]})

        variants: list[dict] = []
        if has_sub_mirrors and has_dub_mirrors:
            variants.append({
                "id": "sub",
                "label": "Sub",
                "episodes": [{"id": f"{ep['id']}#sub", "name": ep["name"]} for ep in primary_eps],
            })
            variants.append({
                "id": "dub",
                "label": "Dub",
                "episodes": [{"id": f"{ep['id']}#dub", "name": ep["name"]} for ep in primary_eps],
            })
        else:
            is_dub_slug = slug.lower().endswith("-dub")
            sub_eps: list[dict] = []
            dub_eps: list[dict] = []
            if is_dub_slug:
                dub_eps = [{"id": f"{ep['id']}#dub", "name": ep["name"]} for ep in primary_eps]
                base_slug = re.sub(r"-dub$", "", slug, flags=re.I)
                try:
                    alt_sub = self._scrape_series_episodes(base_slug)
                    if alt_sub:
                        sub_eps = [{"id": f"{ep['id']}#sub", "name": ep["name"]} for ep in alt_sub]
                except Exception:
                    pass
            else:
                sub_eps = [{"id": f"{ep['id']}#sub", "name": ep["name"]} for ep in primary_eps]
                try:
                    alt_dub = self._scrape_series_episodes(f"{slug}-dub")
                    if alt_dub:
                        dub_eps = [{"id": f"{ep['id']}#dub", "name": ep["name"]} for ep in alt_dub]
                except Exception:
                    pass

            if sub_eps:
                variants.append({"id": "sub", "label": "Sub", "episodes": sub_eps})
            if dub_eps:
                variants.append({"id": "dub", "label": "Dub", "episodes": dub_eps})

        default_variant = "dub" if slug.lower().endswith("-dub") and any(v["id"] == "dub" for v in variants) else (
            "sub" if any(v["id"] == "sub" for v in variants) else variants[0]["id"]
        )
        return {
            "defaultVariant": default_variant,
            "variants": variants,
            "servers": servers,
        }

    def get_chapters(self, manga_id: str):
        variants = self.get_episode_variants(manga_id)
        if isinstance(variants, dict) and "_error" in variants:
            return variants
        default_id = str(variants.get("defaultVariant") or "")
        for variant in variants.get("variants") or []:
            if variant.get("id") == default_id:
                return [dict(ep) for ep in variant.get("episodes") or []]
        return self._unavailable_episodes("AnimeNoSub did not provide playable episode metadata.")

    def _resolve_byse_stream(self, embed_url: str) -> tuple[str, list[dict]]:
        parsed = urlparse(embed_url)
        match = self._BYSE_CODE_RE.search(parsed.path or "")
        if not match:
            return "", []
        code = match.group(1)
        api_url = f"{parsed.scheme}://{parsed.netloc}/api/videos/{code}"
        if is_blocked_literal_url(api_url) or is_ssrf_blocked_url(api_url, strict_dns=False):
            return "", []
        resp = self._get(api_url, headers={"Referer": embed_url}, timeout=self.TIMEOUT)
        if self._looks_like_cloudflare(resp):
            raise CloudflareBlockedError("Cloudflare blocked request")
        resp.raise_for_status()
        data = json.loads(response_text(resp))
        decrypted = decrypt_byse_playback(data.get("playback") or {})
        sources = [s for s in (decrypted.get("sources") or []) if isinstance(s, dict)]
        sources.sort(
            key=lambda s: (int(s.get("height") or 0), int(s.get("bitrate_kbps") or 0)),
            reverse=True,
        )
        stream_url = ""
        for src in sources:
            candidate = self._safe_external_url(src.get("url"))
            if candidate:
                stream_url = candidate
                break

        subtitles: list[dict] = []
        for track in (decrypted.get("tracks") or data.get("tracks") or []):
            if not isinstance(track, dict):
                continue
            sub_url = self._safe_external_url(track.get("file") or track.get("url") or track.get("src"))
            if not sub_url:
                continue
            lang = self._clean_text(track.get("lang") or track.get("language") or "en").lower()
            label = self._clean_text(track.get("label") or lang.upper())
            subtitles.append({
                "url": sub_url,
                "language": lang,
                "label": label,
                "default": bool(track.get("default")) or lang.startswith("en"),
            })
        return stream_url, subtitles

    def _resolve_mirror_candidate(self, embed_url: str, page_url: str) -> dict:
        host = (urlparse(embed_url).hostname or "").lower()
        if "bysesayeveum" in host or host.startswith("byse"):
            stream_url, subs = self._resolve_byse_stream(embed_url)
            if stream_url:
                return {
                    "embedUrl": embed_url,
                    "streamUrl": stream_url,
                    "streamReferer": f"https://{host}/",
                    "subtitles": subs,
                }
        if "megaplay" in host:
            resolved = resolve_megaplay_stream(embed_url, session=self.session, timeout=self.TIMEOUT)
            stream_url = self._safe_external_url(resolved.get("stream_url"))
            if stream_url:
                return {
                    "embedUrl": embed_url,
                    "streamUrl": stream_url,
                    "streamReferer": self._safe_external_url(resolved.get("stream_referer")) or f"https://{host}/",
                    "subtitles": list(resolved.get("subtitles") or []),
                }
        return {
            "embedUrl": embed_url,
            "streamUrl": "",
            "streamReferer": page_url,
            "subtitles": [],
        }

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        slug = self._normalise_series_id(manga_id)
        parsed = self._EP_REF_RE.fullmatch(str(chapter_id or "").strip())
        if not slug or not parsed:
            return self._unavailable_playback("AnimeNoSub rejected an invalid episode id.")

        ep_slug = parsed.group("slug")
        requested_variant = (parsed.group("variant") or "").lower()
        preferred_server = (parsed.group("server") or "").lower()
        page_url = f"{self.domain}/{ep_slug}/"

        try:
            soup = self._get_page_soup(page_url, referer=f"{self.domain}/anime/{slug}/")
            mirrors = self._parse_mirror_options(soup)
            if not mirrors:
                iframe = soup.select_one("iframe[src]")
                fallback_src = self._safe_external_url(iframe.get("src") if iframe else "")
                if fallback_src:
                    mirrors = [{
                        "variant": requested_variant or "default",
                        "server_id": "default",
                        "label": "Default",
                        "host": urlparse(fallback_src).hostname or "",
                        "embed_url": fallback_src,
                    }]

            if requested_variant in {"sub", "dub"}:
                filtered = [m for m in mirrors if m["variant"] == requested_variant]
                if filtered:
                    mirrors = filtered

            if not mirrors:
                return self._unavailable_playback("AnimeNoSub did not provide a safe video server for this episode.")

            def mirror_priority(m: dict) -> tuple[int, int]:
                pref_rank = 0 if (preferred_server and m["server_id"] == preferred_server) else 1
                host = m["host"]
                direct_rank = 0 if ("bysesayeveum" in host or "megaplay" in host) else 1
                return (pref_rank, direct_rank)

            mirrors.sort(key=mirror_priority)

            chosen = {"embedUrl": "", "streamUrl": "", "streamReferer": page_url, "subtitles": []}
            for m in mirrors:
                resolved = self._resolve_mirror_candidate(m["embed_url"], page_url)
                if resolved["streamUrl"]:
                    chosen = resolved
                    break
                if not chosen["embedUrl"] and resolved["embedUrl"]:
                    chosen = resolved

            if not chosen["streamUrl"] and not chosen["embedUrl"]:
                return self._unavailable_playback("AnimeNoSub did not provide a playable stream.")

            is_dub = requested_variant == "dub" or slug.lower().endswith("-dub") or "-dub" in ep_slug.lower()
            has_subs = not is_dub
            clean_id = f"{ep_slug}#{requested_variant}" if requested_variant else ep_slug
            return {
                "id": clean_id,
                "mangaId": slug,
                "chapterId": clean_id,
                "pages": [],
                "mediaKind": "video",
                "streamPageUrl": page_url,
                "embedUrl": chosen["embedUrl"],
                "streamUrl": chosen["streamUrl"],
                "streamReferer": chosen["streamReferer"],
                "hasSubtitles": has_subs,
                "subtitleLanguage": "en" if has_subs else "",
                "subtitles": [] if is_dub else chosen["subtitles"],
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_playback("AnimeNoSub playback data could not be loaded.")

    def get_series_comments(self, manga_id, offset=0, limit=30):
        slug = self._normalise_series_id(manga_id)
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(
            lambda: self._get_page_response(f"/anime/{slug}/"),
            offset=offset,
            limit=limit,
        )


SCRAPER_CLASS = AnimeNoSub
