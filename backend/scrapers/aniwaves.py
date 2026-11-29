
from __future__ import annotations

import json
import random
import re
import string
import time
from urllib.parse import quote_plus, urljoin, urlparse

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import is_ssrf_blocked_url, make_soup, response_text, upgrade_cover_url
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors
from ._megaplay import is_sprite_caption_track, resolve_megaplay_stream, resolve_megavid_stream


class AniWaves:
    SITE_TAG = "aniwaves"
    BASE_URL = "https://aniwaves.ru"
    TIMEOUT = 15
    _KNOWN_NON_MEDIA_EMBED_HOSTS = frozenset({"playmqoq.com"})

    def __init__(self):
        self.domain = self.BASE_URL.rstrip("/")
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            use_cloudscraper=True,
        )
        for s in (self.session, self.cf_session):
            if s is None:
                continue
            s.headers.setdefault("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8")
            s.headers.setdefault("Accept-Language", "en-US,en;q=0.9")

    def close(self):
        for s in (self.session, self.cf_session):
            if s is None:
                continue
            try:
                s.close()
            except Exception:
                pass

    def _full_url(self, path: str) -> str:
        value = (path or "").strip()
        if not value:
            return ""
        if value.startswith(("http://", "https://")):
            return value
        if value.startswith("//"):
            return "https:" + value
        return urljoin(self.domain + "/", value.lstrip("/"))

    def _request(self, method: str, path_or_url: str, **kwargs):
        url = path_or_url if str(path_or_url).startswith("http") else self._full_url(path_or_url)
        headers = kwargs.pop("headers", {}) or {}
        merged = {"Referer": f"{self.domain}/", "Accept-Language": "en-US,en;q=0.9"}
        merged.update(headers)
        kwargs["headers"] = merged
        kwargs.setdefault("timeout", self.TIMEOUT)
        sessions = (
            [self.cf_session, self.session]
            if self.cf_session and self.cf_session is not self.session
            else [self.session]
        )
        return request_with_fallback(sessions, method, url, **kwargs)

    def _get_text(self, path_or_url: str) -> str:
        resp = self._request("GET", path_or_url)
        resp.raise_for_status()
        return response_text(resp)

    @staticmethod
    def _unavailable_episodes(reason: str) -> dict:
        return {"_error": {"type": "EpisodesUnavailable", "message": reason}}

    @staticmethod
    def _unavailable_playback(reason: str) -> dict:
        return {"_error": {"type": "PlaybackUnavailable", "message": reason}}

    @classmethod
    def _is_known_non_media_url(cls, value: object) -> bool:
        try:
            host = (urlparse(str(value or "")).hostname or "").lower().rstrip(".")
        except ValueError:
            return False
        return bool(host) and any(
            host == blocked or host.endswith("." + blocked)
            for blocked in cls._KNOWN_NON_MEDIA_EMBED_HOSTS
        )

    @classmethod
    def _is_safe_external_url(cls, value: object) -> bool:
        url = str(value or "").strip()
        if not url:
            return False
        try:
            host = (urlparse(url).hostname or "").lower().rstrip(".")
        except ValueError:
            return False
        if not host:
            return False
        if cls._is_known_non_media_url(url):
            return False
        return not is_ssrf_blocked_url(url)

    @classmethod
    def _response_redirected_to_known_non_media_host(cls, response) -> bool:
        final_url = str(getattr(response, "url", "") or "").strip()
        return bool(final_url) and cls._is_known_non_media_url(final_url)

    def _ajax_get(self, path: str) -> str:
        url = self._full_url(path)
        resp = self._request("GET", url, headers={
            "X-Requested-With": "XMLHttpRequest",
            "Accept": "application/json, text/html",
        })
        resp.raise_for_status()
        text = response_text(resp)
        try:
            data = json.loads(text)
            if isinstance(data, dict) and "result" in data:
                return data["result"]
        except (json.JSONDecodeError, ValueError):
            pass
        return text

    @staticmethod
    def _slug_from_href(href: str) -> str:
        m = re.search(r'/watch/([^/?#]+)', href or "")
        return m.group(1) if m else ""

    def _cards_from_html(self, html: str, limit: int = 48) -> list[dict]:
        soup = make_soup(html)
        seen: set[str] = set()
        cards: list[dict] = []

        for a in soup.select("a[href*='/watch/']"):
            href = a.get("href") or ""
            slug = self._slug_from_href(href)
            if not slug or slug in seen:
                continue
            seen.add(slug)

            card_root = a.find_parent(class_="item") or a.parent
            title = ""
            if card_root:
                for title_link in card_root.select("a.name[href*='/watch/'], a.d-title[href*='/watch/']"):
                    if self._slug_from_href(title_link.get("href") or "") != slug:
                        continue
                    candidate = title_link.get_text(" ", strip=True)
                    if candidate:
                        title = candidate
                        break

            img_el = a.find("img")
            image = self._image_from_element(img_el)
            if img_el and not title:
                title = (img_el.get("alt") or "").strip()
                title = re.sub(
                    r'\s+(?:Japanese|English|Subbed|Dubbed|HD|Sub|Dub).*$', '', title, flags=re.I
                ).strip()

            if not title:
                parent = a.parent
                for _ in range(3):
                    if parent is None:
                        break
                    name_el = parent.select_one(".name, .title, h2, h3")
                    if name_el:
                        title = name_el.get_text().strip()
                        break
                    parent = getattr(parent, "parent", None)

            if not title:
                clean = re.sub(r'-\d{5,}$', '', slug)
                title = clean.replace("-", " ").title()

            if not image:
                parent = a.parent
                for _ in range(3):
                    if parent is None:
                        break
                    img_el = parent.find("img")
                    if img_el:
                        image = self._image_from_element(img_el)
                        break
                    parent = getattr(parent, "parent", None)

            card_text = card_root.get_text(" ", strip=True) if card_root else ""
            latest_ep = ""
            sub_badge = card_root.select_one(".ep-status.sub") if card_root else None
            sub_number = re.search(r'\d+', sub_badge.get_text(" ", strip=True)) if sub_badge else None
            if sub_number:
                latest_ep = f"Episode {sub_number.group(0)}"
            else:
                ep_m = re.search(r'\b(?:Episode|Ep)\.?\s*(\d+)\b', f"{title} {card_text}", re.I)
                if ep_m:
                    latest_ep = f"Episode {ep_m.group(1)}"
                else:
                    sub_m = re.search(r'\b(\d+)\s*Sub\b', card_text, re.I)
                    if sub_m:
                        latest_ep = f"Episode {sub_m.group(1)}"

            cards.append({"id": slug, "title": title, "image": image, "latestChapter": latest_ep})
            if len(cards) >= limit:
                break

        return cards

    @cached("aniwaves_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        updated: list[dict] = []
        popular: list[dict] = []
        try:
            html = self._ajax_get("/ajax/home/widget/updated")
            updated = self._cards_from_html(html, limit=36)
        except CloudflareBlockedError:
            raise
        except Exception:
            pass
        try:
            html = self._ajax_get("/ajax/home/widget/trending")
            popular = self._cards_from_html(html, limit=24)
        except CloudflareBlockedError:
            raise
        except Exception:
            popular = []
        return {"updated": updated, "popular": popular}

    def search_manga(self, query: str):
        q = (query or "").strip()
        if not q:
            return []
        try:
            html = self._get_text(f"{self.domain}/filter?keyword={quote_plus(q)}")
            cards = self._cards_from_html(html, limit=40)
            tokens = [t for t in re.split(r'\s+', q.lower()) if len(t) > 1]

            def rank(c: dict) -> tuple:
                t = (str(c.get("title") or "") + " " + str(c.get("id") or "")).lower()
                miss = sum(1 for tok in tokens if tok not in t)
                return (miss, c.get("title") or "")

            cards.sort(key=rank)
            if tokens:
                cards = [
                    card
                    for card in cards
                    if any(
                        token in (str(card.get("title") or "") + " " + str(card.get("id") or "")).lower()
                        for token in tokens
                    )
                ]
            return cards
        except Exception:
            return []

    @staticmethod
    def _episode_sort_key(episode: dict) -> float:
        match = re.search(r"(?:episode|ep)?\s*(\d+(?:\.\d+)?)", str(episode.get("name") or ""), re.I)
        try:
            return float(match.group(1)) if match else -1.0
        except (TypeError, ValueError):
            return -1.0

    _PATH_SIZE_RE = re.compile(r"/(\d{2,4})x(\d{2,4})(?=/)")
    _SRCSET_WIDTH_RE = re.compile(r"(\d+)w\b", re.I)
    _SRCSET_DENSITY_RE = re.compile(r"([\d.]+)x\b", re.I)

    @classmethod
    def _cover_area(cls, url: str, hint: int = 0) -> int:
        match = cls._PATH_SIZE_RE.search(url or "")
        if match:
            return int(match.group(1)) * int(match.group(2))
        return hint

    @classmethod
    def _candidates_from_img(cls, img) -> list[tuple[str, int]]:
        if img is None:
            return []
        found: list[tuple[str, int]] = []
        for attr in ("data-src", "data-lazy-src", "data-original", "src"):
            raw = (img.get(attr) or "").strip()
            if raw and not raw.startswith("data:"):
                found.append((raw, cls._cover_area(raw)))
        srcset = img.get("data-srcset") or img.get("srcset") or ""
        for item in str(srcset).split(","):
            parts = item.strip().split()
            if not parts:
                continue
            url = parts[0].strip()
            if not url or url.startswith("data:"):
                continue
            hint = 0
            if len(parts) > 1:
                width = cls._SRCSET_WIDTH_RE.search(parts[1])
                if width:
                    hint = int(width.group(1)) ** 2
                else:
                    density = cls._SRCSET_DENSITY_RE.search(parts[1])
                    if density:
                        hint = int(float(density.group(1)) * 1000)
            found.append((url, max(cls._cover_area(url), hint)))
        return found

    @staticmethod
    def _pick_cover(pairs: list[tuple[str, int]]) -> str:
        best = ""
        best_area = -1
        for url, area in pairs:
            if not url or "og-default" in url.lower():
                continue
            if not best or area > best_area:
                best = url
                best_area = area
        return best

    def _finalize_cover_url(self, url: str) -> str:
        value = (url or "").strip()
        if value.startswith("/"):
            value = self._full_url(value)
        return upgrade_cover_url(value)

    def _image_from_element(self, img) -> str:
        return self._finalize_cover_url(self._pick_cover(self._candidates_from_img(img)))

    def _series_cover_from_soup(self, soup) -> str:
        img_el = soup.select_one("img[itemprop='image']")
        if img_el is None:
            img_el = soup.select_one(".binfo .poster img, #w-info .poster img, img.poster, .film-poster img")
        pairs = self._candidates_from_img(img_el)
        for meta in soup.select(
            "meta[property='og:image'], meta[property='og:image:secure_url'], meta[name='twitter:image']"
        ):
            cand = (meta.get("content") or "").strip()
            if cand:
                pairs.append((cand, self._cover_area(cand)))
        if not pairs:
            pairs = self._candidates_from_img(soup.select_one("img[src*='static.aniwaves']"))
        return self._finalize_cover_url(self._pick_cover(pairs))

    def get_manga_details(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        try:
            html = self._get_text(f"{self.domain}/watch/{mid}")
            soup = make_soup(html)
            title_el = soup.select_one("h1, h2.film-name, .title, .current-episode-name")
            title = title_el.get_text().strip() if title_el else ""
            if not title:
                clean = re.sub(r'-\d{5,}$', '', mid)
                title = clean.replace("-", " ").title()
            image = self._series_cover_from_soup(soup)
            desc_el = soup.select_one(".description, .overview, .synopsis")
            description = desc_el.get_text().strip() if desc_el else ""
            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
                from_ld_json(soup),
            )
            description = append_marker(description, tags, max_chars=0)
            return {
                "id": mid,
                "title": title,
                "description": description,
                "image": upgrade_cover_url(image),
                "source": self.SITE_TAG,
            }
        except Exception:
            clean = re.sub(r'-\d{5,}$', '', mid)
            return {
                "id": mid,
                "title": clean.replace("-", " ").title(),
                "description": "",
                "image": "",
                "source": self.SITE_TAG,
            }

    @staticmethod
    def _has_episode_variant_flag(value: object) -> bool:
        return str(value or "").strip().lower() in {"1", "true", "yes"}

    def _episode_variant_rows(self, manga_id: str, html: str) -> dict[str, list[dict]]:
        rows: dict[str, list[dict]] = {"sub": [], "dub": [], "default": []}
        seen: dict[str, set[str]] = {variant: set() for variant in rows}
        soup = make_soup(html)
        for anchor in soup.select("a[data-ids]"):
            data_ids = str(anchor.get("data-ids") or "").strip()
            number_source = anchor.get("data-num") or anchor.get_text().strip()
            number_match = re.search(r"\d+(?:\.\d+)?", number_source)
            if not data_ids or not number_match:
                continue

            available = [
                variant
                for variant in ("sub", "dub")
                if self._has_episode_variant_flag(anchor.get(f"data-{variant}"))
            ]
            if not available:
                available = ["default"]
            number = number_match.group(0)
            for variant in available:
                if data_ids in seen[variant]:
                    continue
                seen[variant].add(data_ids)
                suffix = f"#{variant}" if variant in {"sub", "dub"} else ""
                rows[variant].append({
                    "id": f"{manga_id}__eps__{data_ids}{suffix}",
                    "name": f"Episode {number}",
                    "url": f"{self.domain}/watch/{manga_id}?eps={number}",
                })

        for variant_rows in rows.values():
            variant_rows.sort(key=self._episode_sort_key, reverse=True)
        return rows

    @staticmethod
    def _variant_payload(variant: str, episodes: list[dict]) -> dict:
        return {
            "id": variant,
            "label": "Sub" if variant == "sub" else "Dub" if variant == "dub" else "Default",
            "episodes": [dict(episode) for episode in episodes],
        }

    def get_episode_variants(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        if not mid:
            return self._unavailable_episodes("AniWaves rejected an invalid series id.")
        id_m = re.search(r'-(\d+)$', mid)
        raw_id = id_m.group(1) if id_m else mid
        if not re.fullmatch(r"\d+", raw_id):
            return self._unavailable_episodes("AniWaves rejected an invalid series id.")
        try:
            html = self._ajax_get(f"{self.domain}/ajax/episode/list/{raw_id}?vrf=test")
            rows = self._episode_variant_rows(mid, html)
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_episodes("AniWaves episode data could not be loaded.")

        explicit = [variant for variant in ("sub", "dub") if rows[variant]]
        playable_rows = rows.get("sub") or rows.get("dub") or rows.get("default") or []
        player_servers = self._episode_player_servers(playable_rows[0].get("id", "")) if playable_rows else []
        if explicit:
            default_variant = "sub" if rows["sub"] else "dub"
            return {
                "defaultVariant": default_variant,
                "variants": [self._variant_payload(variant, rows[variant]) for variant in explicit],
                "servers": player_servers,
            }
        if rows["default"]:
            return {
                "defaultVariant": "default",
                "variants": [self._variant_payload("default", rows["default"])],
                "servers": player_servers,
            }
        return self._unavailable_episodes("AniWaves did not provide playable episode metadata.")

    def _episode_player_servers(self, chapter_id: str) -> list[dict]:
        target_ids, requested_variant, _provider = self._episode_source_reference(chapter_id)
        if not target_ids:
            return []
        try:
            soup = make_soup(self._ajax_get(self._server_list_url(target_ids)))
            servers = []
            seen = set()
            server_types = {requested_variant}
            if requested_variant == "sub":
                # AniWaves exposes soft-sub-only players such as MyCloud in
                # their own group, separate from the regular Sub row.
                server_types.add("ssub")
            elif not requested_variant:
                server_types = {"sub", "ssub", "dub"}
            for root in soup.find_all(attrs={"data-type": True}):
                if str(root.get("data-type") or "").strip().lower() not in server_types:
                    continue
                elements = ([root] if root.has_attr("data-link-id") else []) + root.select("[data-link-id]")
                for element in elements:
                    link_id = str(element.get("data-link-id") or "").strip()
                    label = self._server_label(element)
                    server_id = re.sub(r"[^a-z0-9_-]", "", label.lower())[:24]
                    if not link_id or not label or not server_id or server_id in seen:
                        continue
                    try:
                        embed = self._source_embed_url(link_id)
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue
                    host = (urlparse(embed).hostname or "").rstrip(".").lower() if embed else ""
                    if not host or not re.fullmatch(r"[a-z0-9.-]{1,253}", host):
                        continue
                    seen.add(server_id)
                    servers.append({"id": server_id, "label": label[:64], "host": host})
                    if len(servers) >= 8:
                        return servers
            return servers
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def get_chapters(self, manga_id: str):
        variants = self.get_episode_variants(manga_id)
        if isinstance(variants, dict) and "_error" in variants:
            return variants
        if not isinstance(variants, dict):
            return self._unavailable_episodes("AniWaves did not provide playable episode metadata.")
        default_variant = str(variants.get("defaultVariant") or "")
        for variant in variants.get("variants") or []:
            if isinstance(variant, dict) and variant.get("id") == default_variant:
                episodes = variant.get("episodes")
                if isinstance(episodes, list):
                    return [dict(episode) for episode in episodes if isinstance(episode, dict)]
        return self._unavailable_episodes("AniWaves did not provide playable episode metadata.")

    def _resolve_myvidplay_direct(self, embed_url: str) -> tuple[str, bool]:
        if not self._is_safe_external_url(embed_url):
            return "", self._is_known_non_media_url(embed_url)
        try:
            emb_resp = self._request("GET", embed_url, headers={"Referer": f"{self.domain}/"})
            if self._response_redirected_to_known_non_media_host(emb_resp):
                return "", True
            emb_html = response_text(emb_resp)
            m_pass = re.search(r'/pass_md5/[^"\']+', emb_html)
            if m_pass:
                pass_path = m_pass.group(0)
                pass_url = f"https://myvidplay.com{pass_path}"
                if not self._is_safe_external_url(pass_url):
                    return "", self._is_known_non_media_url(pass_url)
                r_pass = self._request("GET", pass_url, headers={"Referer": embed_url})
                if self._response_redirected_to_known_non_media_host(r_pass):
                    return "", True
                raw_prefix = response_text(r_pass).strip()
                if raw_prefix.startswith("http"):
                    token = pass_path.split("/")[-1]
                    rnd = ''.join(random.choices(string.ascii_letters + string.digits, k=10))
                    stream_url = f"{raw_prefix}{rnd}?token={token}&expiry={int(time.time() * 1000)}"
                    if self._is_safe_external_url(stream_url):
                        return stream_url, False
        except CloudflareBlockedError:
            raise
        except Exception:
            pass
        return "", False

    def _resolve_megaplay_or_megavid_direct(self, embed_url: str) -> tuple[str, bool]:
        if not self._is_safe_external_url(embed_url):
            return "", self._is_known_non_media_url(embed_url)
        low = embed_url.lower()
        if "megavid" in low:
            try:
                res = resolve_megavid_stream(embed_url, session=self.session or None, timeout=self.TIMEOUT)
                s = str(res.get("stream_url") or "").strip()
                if s and self._is_safe_external_url(s):
                    return s, False
            except CloudflareBlockedError:
                raise
            except Exception:
                pass
        elif any(x in low for x in ("megaplay", "vidwish", "1anime")):
            try:
                res = resolve_megaplay_stream(embed_url, session=self.session or None, timeout=self.TIMEOUT)
                s = str(res.get("stream_url") or "").strip()
                if s and self._is_safe_external_url(s):
                    return s, False
            except CloudflareBlockedError:
                raise
            except Exception:
                pass
        return "", False

    @staticmethod
    def _uses_myvidplay_resolver(embed_url: str) -> bool:
        try:
            host = (urlparse(str(embed_url or "")).hostname or "").lower()
        except ValueError:
            return False
        return host == "myvidplay.com" or host.endswith(".myvidplay.com") or "dood" in host

    @staticmethod
    def _uses_echovideo_resolver(embed_url: str) -> bool:
        try:
            host = (urlparse(str(embed_url or "")).hostname or "").lower()
        except ValueError:
            return False
        # play.vhscdn.to serves the same data-id/getSources player as echovideo.
        return "echovideo" in host or host == "vhscdn.to" or host.endswith(".vhscdn.to")

    _ECHOVIDEO_QUALITY_ORDER = (
        "2160", "1440", "1080", "HD", "FHD", "720", "HQ", "480", "SD", "360",
    )

    @classmethod
    def _echovideo_source_url(cls, sources: object) -> str:
        if isinstance(sources, str):
            return sources.strip()
        if isinstance(sources, list):
            for item in sources:
                if isinstance(item, str) and item.strip():
                    return item.strip()
                if isinstance(item, dict):
                    candidate = str(item.get("file") or item.get("src") or "").strip()
                    if candidate:
                        return candidate
            return ""
        if isinstance(sources, dict):
            direct = str(sources.get("file") or sources.get("src") or "").strip()
            if direct:
                return direct
            by_quality = {str(key).upper(): key for key in sources}
            ordered_keys = [by_quality[token] for token in cls._ECHOVIDEO_QUALITY_ORDER if token in by_quality]
            ordered_keys.extend(key for key in sources if key not in ordered_keys)
            for key in ordered_keys:
                candidate = cls._echovideo_source_url(sources[key])
                if candidate:
                    return candidate
            return ""
        return ""

    @classmethod
    def _echovideo_tracks(cls, payload: object, base_url: str) -> list[dict]:
        tracks: list[dict] = []
        seen: set[str] = set()
        items = payload.get("tracks") if isinstance(payload, dict) else None
        if not isinstance(items, list):
            return tracks
        for item in items:
            if not isinstance(item, dict):
                continue
            raw_url = str(item.get("file") or item.get("src") or item.get("url") or "").strip()
            if not raw_url:
                continue
            candidate = urljoin(base_url, raw_url)
            if candidate in seen or not cls._is_safe_external_url(candidate) or is_sprite_caption_track(item, candidate):
                continue
            seen.add(candidate)
            tracks.append({
                "url": candidate,
                "lang": (
                    str(item.get("label") or item.get("lang") or item.get("name") or "English").strip()[:96]
                    or "English"
                ),
            })
            if len(tracks) >= 32:
                break
        return tracks

    def _resolve_echovideo_direct(self, embed_url: str) -> tuple[str, list[dict], bool]:
        if not self._is_safe_external_url(embed_url):
            return "", [], self._is_known_non_media_url(embed_url)
        try:
            page_resp = self._request("GET", embed_url, headers={"Referer": f"{self.domain}/"})
            if self._response_redirected_to_known_non_media_host(page_resp):
                return "", [], True
            page_html = response_text(page_resp)
            source_match = None
            for player_id in ("screen", "mg-player"):
                source_match = re.search(
                    rf'id="{player_id}"[^>]*data-id="([^"]+)"', page_html
                ) or re.search(
                    rf'data-id="([^"]+)"[^>]*id="{player_id}"', page_html
                )
                if source_match:
                    break
            if not source_match:
                return "", [], False
            source_id = source_match.group(1).strip()
            if not source_id:
                return "", [], False
            api_url = urljoin(embed_url, f"getSources?id={quote_plus(source_id)}")
            if not self._is_safe_external_url(api_url):
                return "", [], self._is_known_non_media_url(api_url)
            api_resp = self._request(
                "GET", api_url, headers={"Referer": embed_url, "Accept": "application/json"}
            )
            if self._response_redirected_to_known_non_media_host(api_resp):
                return "", [], True
            payload = json.loads(response_text(api_resp))
            if not isinstance(payload, dict):
                return "", [], False
            raw_stream = self._echovideo_source_url(payload.get("sources"))
            stream_url = urljoin(embed_url, raw_stream) if raw_stream else ""
            if not stream_url or not self._is_safe_external_url(stream_url):
                stream_url = ""
            return stream_url, self._echovideo_tracks(payload, api_url), False
        except CloudflareBlockedError:
            raise
        except Exception:
            return "", [], False

    def _source_embed_url(self, link_id: object) -> str:
        source_id = str(link_id or "").strip()
        if not source_id:
            return ""
        src_url = f"{self.domain}/ajax/sources?id={quote_plus(source_id)}&asi=1&autoPlay=1&vrf=test"
        resp = self._request("GET", src_url, headers={"X-Requested-With": "XMLHttpRequest"})
        data = json.loads(response_text(resp))
        if not isinstance(data, dict):
            return ""
        result = data.get("result")
        if not isinstance(result, dict):
            return ""
        candidate = str(result.get("url") or "").strip()
        return candidate if self._is_safe_external_url(candidate) else ""

    def _resolve_direct_embed_url(self, embed_url: str) -> tuple[str, bool]:
        try:
            emb_resp = self._request("GET", embed_url, headers={"Referer": f"{self.domain}/"})
            if self._response_redirected_to_known_non_media_host(emb_resp):
                return "", True
            emb_html = response_text(emb_resp)
            candidates = re.findall(
                r'https?://[^\s"\'<>\\]+?\.(?:m3u8|mp4)[^\s"\'<>\\]*',
                emb_html,
            )
            return next(
                (
                    candidate
                    for candidate in candidates
                    if self._is_safe_external_url(candidate)
                ),
                "",
            ), False
        except CloudflareBlockedError:
            raise
        except Exception:
            return "", False

    def _resolve_with_consumet_fallback(self, embed_url: str) -> str:
        try:
            try:
                from scrapers.consumet_helper import ConsumetHelper
            except ImportError:
                from backend.scrapers.consumet_helper import ConsumetHelper
            result = ConsumetHelper().resolve_embed(embed_url)
            candidate = result.get("stream_url") or ""
            return candidate if self._is_safe_external_url(candidate) else ""
        except Exception:
            return ""

    @staticmethod
    def _episode_source_reference(chapter_id: object) -> tuple[str, str, str]:
        cid = str(chapter_id or "").strip().strip("/")
        if "__eps__" not in cid:
            return "", "", ""
        target_ids = cid.split("__eps__", 1)[1]
        raw_ids, separator, fragment = target_ids.partition("#")
        if not raw_ids:
            return "", "", ""
        if not separator:
            return raw_ids, "", ""
        variant, _, provider = fragment.strip().lower().partition("|")
        if variant not in {"sub", "dub"}:
            return "", "", ""
        provider = re.sub(r"[^a-z0-9]", "", provider)[:24]
        return raw_ids, variant, provider

    @staticmethod
    def _server_label(element) -> str:
        values = (
            element.get("data-server-name"),
            element.get("data-server"),
            element.get("data-name"),
            element.get("title"),
            element.get_text(" ", strip=True),
        )
        for value in values:
            label = re.sub(r"\s+", " ", str(value or "").strip())
            if label:
                return label
        return ""

    @staticmethod
    def _server_link_ids_in_type(soup, variant: str, preferred_provider: str = "") -> list[str]:
        ids: list[str] = []
        seen: set[str] = set()
        for root in soup.find_all(attrs={"data-type": True}):
            if str(root.get("data-type") or "").strip().lower() != variant:
                continue
            candidates = [root]
            candidates.extend(root.select("[data-link-id]"))
            for element in candidates:
                link_id = str(element.get("data-link-id") or "").strip()
                label_token = re.sub(r"[^a-z0-9]", "", AniWaves._server_label(element).lower())
                if preferred_provider and preferred_provider not in label_token:
                    continue
                if link_id and link_id not in seen:
                    seen.add(link_id)
                    ids.append(link_id)
        return ids

    def _server_link_ids_for_episode(self, soup, requested_variant: str, preferred_provider: str = "") -> list[str]:
        if requested_variant in {"sub", "dub"}:
            selected = self._server_link_ids_in_type(soup, requested_variant, preferred_provider)
            if not selected and preferred_provider and requested_variant == "sub":
                selected = self._server_link_ids_in_type(soup, "ssub", preferred_provider)
            if selected:
                return selected
            return self._server_link_ids_in_type(soup, requested_variant)

        for preferred in ("sub", "dub"):
            ids = self._server_link_ids_in_type(soup, preferred, preferred_provider)
            if ids:
                return ids
        seen: set[str] = set()
        legacy_ids: list[str] = []
        for element in soup.select("[data-link-id]"):
            link_id = str(element.get("data-link-id") or "").strip()
            if link_id and link_id not in seen:
                seen.add(link_id)
                legacy_ids.append(link_id)
        return legacy_ids

    def _server_list_url(self, target_ids: str) -> str:
        server_ids: list[str] = []
        extra: list[str] = []
        for chunk in str(target_ids or "").split(","):
            segments = [s.strip() for s in chunk.split("&") if s.strip()]
            if not segments:
                continue
            server_ids.append(quote_plus(segments[0], safe=""))
            for segment in segments[1:]:
                key, sep, value = segment.partition("=")
                if not sep or key.strip() != "eps":
                    continue
                number = value.strip()
                if not re.fullmatch(r"\d+(?:\.\d+)?", number):
                    continue
                extra.append(f"eps={quote_plus(number, safe='')}")
        url = f"{self.domain}/ajax/server/list?servers={','.join(server_ids)}"
        if extra:
            url += "&" + "&".join(extra)
        return url + "&vrf=test"

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        stream_url = ""
        embed_url = ""
        subtitle_list: list[dict] = []
        target_ids, requested_variant, preferred_provider = self._episode_source_reference(chapter_id)

        if not target_ids:
            return self._unavailable_playback("AniWaves rejected an episode without source metadata.")

        if target_ids:
            deferred_embeds: list[str] = []
            rejected_embeds: set[str] = set()
            try:
                server_url = self._server_list_url(target_ids)
                server_html = self._ajax_get(server_url)
                soup = make_soup(server_html)
                link_ids = self._server_link_ids_for_episode(soup, requested_variant, preferred_provider)
                seen_embeds: set[str] = set()
                attempted_fast_path: set[str] = set()

                for link_id in link_ids:
                    try:
                        emb = self._source_embed_url(link_id)
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue
                    if not emb or emb in seen_embeds:
                        continue
                    seen_embeds.add(emb)
                    deferred_embeds.append(emb)
                    embed_url = emb

                    if self._uses_myvidplay_resolver(emb):
                        attempted_fast_path.add(emb)
                        stream_url, rejected = self._resolve_myvidplay_direct(emb)
                        if rejected:
                            rejected_embeds.add(emb)
                        if stream_url:
                            break
                    elif any(x in emb.lower() for x in ("megaplay", "vidwish", "1anime", "megavid")):
                        attempted_fast_path.add(emb)
                        stream_url, rejected = self._resolve_megaplay_or_megavid_direct(emb)
                        if rejected:
                            rejected_embeds.add(emb)
                        if stream_url:
                            break
                    elif self._uses_echovideo_resolver(emb):
                        attempted_fast_path.add(emb)
                        stream_url, echo_subtitles, rejected = self._resolve_echovideo_direct(emb)
                        if echo_subtitles:
                            subtitle_list = echo_subtitles
                        if rejected:
                            rejected_embeds.add(emb)
                        if stream_url:
                            break

                if not stream_url:
                    for emb in deferred_embeds:
                        if emb in rejected_embeds:
                            continue
                        if self._uses_myvidplay_resolver(emb) and emb not in attempted_fast_path:
                            stream_url, rejected = self._resolve_myvidplay_direct(emb)
                            if rejected:
                                rejected_embeds.add(emb)
                                continue
                        if (
                            not stream_url
                            and any(x in emb.lower() for x in ("megaplay", "vidwish", "1anime", "megavid"))
                            and emb not in attempted_fast_path
                        ):
                            stream_url, rejected = self._resolve_megaplay_or_megavid_direct(emb)
                            if rejected:
                                rejected_embeds.add(emb)
                                continue
                        if not stream_url and self._uses_echovideo_resolver(emb) and emb not in attempted_fast_path:
                            stream_url, echo_subtitles, rejected = self._resolve_echovideo_direct(emb)
                            if echo_subtitles:
                                subtitle_list = echo_subtitles
                            if rejected:
                                rejected_embeds.add(emb)
                                continue
                        if not stream_url:
                            stream_url, rejected = self._resolve_direct_embed_url(emb)
                            if rejected:
                                rejected_embeds.add(emb)
                                continue
                        if not stream_url:
                            stream_url = self._resolve_with_consumet_fallback(emb)
                        if stream_url:
                            embed_url = emb
                            break
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

            if embed_url in rejected_embeds:
                embed_url = next(
                    (candidate for candidate in reversed(deferred_embeds) if candidate not in rejected_embeds),
                    "",
                )
                
        if not stream_url and not embed_url:
            return self._unavailable_playback("AniWaves did not provide a safe playable source for this episode.")

        canonical_chapter_id = str(chapter_id or "").split("|", 1)[0].strip()
        return {
            "chapterId": canonical_chapter_id,
            "streamUrl": stream_url,
            "embedUrl": embed_url,
            "streamReferer": embed_url or f"{self.domain}/",
            "streamPageUrl": f"{self.domain}/watch/{manga_id}",
            "hasSubtitles": requested_variant == "sub",
            "subtitleLanguage": "en" if requested_variant == "sub" else "",
            "subtitles": subtitle_list,
        }


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._errors import CloudflareBlockedError

        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            html = self._get_text(f"{self.domain}/watch/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        target = _aniwaves_embed(html)
        if not target:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            first = self._disgus_get(target)
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        if not isinstance(first, dict) or first.get("status") is not True or "html" not in first:
            return {"supported": False, "comments": [], "has_more": False}
        pages = [first.get("html") or ""]
        next_page = _aniwaves_more_page(pages[0])
        seen_pages = {1}
        more = False
        while next_page and next_page not in seen_pages and _aniwaves_parent_count(pages) < 30 and len(seen_pages) < 4:
            seen_pages.add(next_page)
            try:
                listed = self._disgus_get(target, part3="list", page=str(next_page))
            except CloudflareBlockedError:
                raise
            except Exception:
                more = True
                break
            if not isinstance(listed, dict) or listed.get("status") is not True or "html" not in listed:
                more = True
                break
            pages.append(listed.get("html") or "")
            next_page = _page_number(listed.get("nextPage"))
        if next_page and next_page not in seen_pages and _aniwaves_parent_count(pages) >= 30:
            more = True
        return parse_aniwaves_comments(
            {"status": True, "html_pages": pages},
            offset=offset,
            limit=limit,
            more=more,
        )

    def _disgus_get(self, target, **extra):
        from ._comments import _raise_if_cloudflare

        params = {
            "key": target["key"],
            "thread": target["thread"],
            "title": target["title"],
            "url": target["url"],
            "session": "",
            "extparams": target.get("extparams") or "{}",
            "part3": "widget",
            "sort": "top",
            "type": "all",
            "page": "1",
        }
        params.update(extra)
        response = self._request(
            "GET",
            "https://disgus.ru/api",
            params=params,
            headers={"Referer": "https://disgus.ru/embed/", "Accept": "application/json, text/html"},
        )
        _raise_if_cloudflare(response)
        try:
            payload = response.json()
        except Exception:
            return None
        return payload if isinstance(payload, dict) else None


def _aniwaves_embed(html: str):
    """Read the Disgus embed the watch page already prints. The key stays on the page."""
    from html import unescape

    if not isinstance(html, str) or "disgus.ru/assets/embed.js" not in html:
        return None

    def attr(name):
        match = re.search(rf'{name}="([^"]*)"', html)
        return unescape(match.group(1)).strip() if match else ""

    key = attr("data-key")
    thread = attr("data-base-thread") or attr("data-thread")
    url = attr("data-base-url")
    if not url.startswith("http"):
        raw = attr("data-url")
        if raw.startswith("http"):
            url = raw
        elif raw.startswith("/"):
            url = "https://aniwaves.tv" + raw
    if not key or not thread or not url.startswith("http"):
        return None
    return {
        "key": key,
        "thread": thread,
        "url": url.split("#")[0],
        "title": attr("data-title"),
        "extparams": attr("data-extparams") or "{}",
    }


def _page_number(value) -> int:
    match = re.search(r"\d+", str(value if value is not None else ""))
    if not match:
        return 0
    number = int(match.group(0))
    return number if 0 < number < 1000 else 0


def _aniwaves_more_page(html: str) -> int:
    soup = make_soup(html or "")
    button = soup.select_one("#cm-view-more")
    if button is None:
        return 0
    return _page_number(button.get("data-page"))


def _aniwaves_likes(node, key: str) -> int:
    box = node.find(id=f"rc-{key}")
    if box is None:
        return 0
    total = 0
    spans = box.find_all("span", recursive=False)
    for span in spans:
        numbers = re.findall(r"\d+", span.get_text(" ", strip=True))
        if numbers:
            total += int(numbers[-1])
    return min(1_000_000, total)


def _aniwaves_author(node) -> str:
    from ._comments import _plain

    author = node.select_one(".ihead .user-name")
    if author is None:
        return "Reader"
    parts = []
    for child in author.children:
        if getattr(child, "name", None) in {"span", "i"}:
            continue
        parts.append(str(child))
    text = _plain(" ".join(parts))
    return (text or "Reader")[:80]


def _aniwaves_text(node) -> str:
    from ._comments import _plain

    body = node.select_one(".ibody")
    if body is None:
        return ""
    paragraph = body.find("p")
    if paragraph is None:
        return ""
    return _plain(paragraph.decode_contents())


def _aniwaves_comment(node) -> dict | None:
    match = re.fullmatch(r"cm-(\d+)", str(node.get("id") or ""))
    if not match:
        return None
    text = _aniwaves_text(node)
    if not text:
        return None
    key = match.group(1)
    return {
        "key": key,
        "author": _aniwaves_author(node),
        "text": text,
        "likes": _aniwaves_likes(node, key),
        "replies": [],
    }


def _aniwaves_parents(html: str) -> list:
    soup = make_soup(html or "")
    parents = []
    for node in soup.select(".cw_l-line"):
        if node.find_parent(class_="cw_l-line") is not None:
            continue
        item = _aniwaves_comment(node)
        if item:
            parents.append(item)
    return parents


def _aniwaves_parent_count(pages) -> int:
    seen = set()
    for html in pages or []:
        for item in _aniwaves_parents(html):
            seen.add(item["key"])
    return len(seen)


def parse_aniwaves_comments(payload, offset: int = 0, limit: int = 30, more: bool = False) -> dict:
    """Map a Disgus ``part3=widget`` JSON body. Reaction totals are the likes."""
    from ._comments import pack_comment_threads

    if not isinstance(payload, dict) or payload.get("status") is not True:
        return {"supported": False, "comments": [], "has_more": False}
    chunks = payload.get("html_pages")
    if chunks is None:
        if "html" not in payload:
            return {"supported": False, "comments": [], "has_more": False}
        chunks = [payload.get("html") or ""]
    if not isinstance(chunks, list):
        return {"supported": False, "comments": [], "has_more": False}
    parents = []
    seen = set()
    for chunk in chunks:
        for item in _aniwaves_parents(chunk or ""):
            if item["key"] in seen:
                continue
            seen.add(item["key"])
            parents.append(item)
    result = pack_comment_threads(parents, offset=offset, limit=limit, supported=True)
    if more:
        result["has_more"] = True
    return result
