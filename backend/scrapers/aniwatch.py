
from __future__ import annotations

import base64
import html as html_lib
import json
import re
from urllib.parse import quote_plus, urljoin, urlparse

from .cache import cached
from ._anime import (
    clean_text,
    decode_base64_html,
    episode_sort_key,
    resolve_with_consumet_fallback,
    safe_external_url,
    unavailable_episodes,
    unavailable_playback,
)
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import is_ssrf_blocked_url, make_soup, response_text, upgrade_cover_url
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors
from ._megaplay import playback_referer_for, resolve_megaplay_stream, resolve_megavid_stream


class AniWatch:
    SITE_TAG = "aniwatch"
    BASE_URL = "https://aniwatchtv.ro"
    TIMEOUT = 15
    _REST_PREFIX = "wp-json/v1/otakuthemes/"
    _EPISODE_REF_RE = re.compile(
        r"^(?P<slug>.+?)__epid__(?P<epid>\d+)\s*(?:#\s*(?P<variant>sub|dub)\s*)?$",
        re.I,
    )
    _SERVER_SUFFIX_RE = re.compile(r"\|([a-z0-9_-]{1,32})\s*$", re.I)
    _KNOWN_RESOLVER_HOSTS = ("megaplay", "vidwish", "megavid", "1anime", "kisskh", "kissasian")
    _ANIME_SLUG_RE = re.compile(r"/anime/([^/?#]+)")
    _EP_LABEL_RE = re.compile(r"\b(?:Episode|Ep)\.?\s*(\d+)\b", re.I)
    _SUB_COUNT_RE = re.compile(r"\b(\d+)\s*Sub\b", re.I)
    _TITLE_EP_SUFFIX_RE = re.compile(r"\s+(?:Episode|Ep)\s*\d+.*$", re.I)
    _DUB_SUFFIX_RE = re.compile(r" - (EN Sub|Sub|Dub)$", re.I)
    _EP_TAG_RE = re.compile(r'<a[^>]*class=(?:"[^"]*ep-item[^"]*"|\'[^\']*ep-item[^\']*\')[^>]*>', re.I)
    _EP_NUM_ATTR_RE = re.compile(r'data-number=["\']?(\d+(?:\.\d+)?)["\']?', re.I)
    _EP_ID_ATTR_RE = re.compile(r'data-id=["\']?(\d+)["\']?', re.I)
    _EP_HREF_ATTR_RE = re.compile(r'href=["\']([^"\']+)["\']', re.I)
    _M3U8_URL_RE = re.compile(r'https?://[^\s"\'<>\\]+?\.(?:m3u8|mp4)[^\s"\'<>\\]*', re.I)
    _JSON_SRC_RE = re.compile(r'["\'](?:source|file|url|src)["\']\s*:\s*["\'](https?://[^"\']+)["\']', re.I)
    _DATA_HASH_RE = re.compile(r'data-hash=["\']([^"\']+)["\']', re.I)

    def __init__(self):
        self.domain = self.BASE_URL.rstrip("/")
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
        )
        self.session.headers.setdefault("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8")
        self.session.headers.setdefault("Accept-Language", "en-US,en;q=0.9")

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
        return request_with_fallback([self.session], method, url, **kwargs)

    def _get_text(self, path_or_url: str) -> str:
        resp = self._request("GET", path_or_url)
        resp.raise_for_status()
        return response_text(resp)

    def _get_soup(self, path_or_url: str):
        return make_soup(self._get_text(path_or_url))

    @staticmethod
    def _unavailable_episodes(reason: str) -> dict:
        return unavailable_episodes(reason)

    @staticmethod
    def _unavailable_playback(reason: str) -> dict:
        return unavailable_playback(reason)

    @staticmethod
    def _is_safe_external_url(value: object) -> bool:
        return bool(safe_external_url(value, is_blocked=is_ssrf_blocked_url))

    def _is_safe_series_page_url(self, value: str) -> bool:
        if not self._is_safe_external_url(value):
            return False
        return (urlparse(value).hostname or "").lower() == (urlparse(self.domain).hostname or "").lower()

    @staticmethod
    def _slug_from_href(href: str) -> str:
        m = AniWatch._ANIME_SLUG_RE.search(href or "")
        return m.group(1).rstrip("/") if m else ""

    def _cards_from_soup(self, soup, limit: int = 48) -> list[dict]:
        seen: set[str] = set()
        cards: list[dict] = []
        for a in soup.select("a[href*='/anime/']"):
            href = a.get("href") or ""
            slug = self._slug_from_href(href)
            if not slug or slug in seen:
                continue
            seen.add(slug)
            title = (a.get("title") or "").strip()
            if not title:
                title_el = a.select_one(".entry-title, h2, h3, .title")
                title = title_el.get_text().strip() if title_el else slug.replace("-", " ").title()
            node = a.parent
            for _ in range(2):
                parent = getattr(node, "parent", None)
                if parent is None:
                    break
                node = parent
            parent_text = node.get_text(" ", strip=True) if node is not None else ""

            latest_ep = ""
            ep_m = self._EP_LABEL_RE.search(f"{title} {parent_text}")
            if ep_m:
                latest_ep = f"Episode {ep_m.group(1)}"
            else:
                sub_m = self._SUB_COUNT_RE.search(parent_text)
                if sub_m:
                    latest_ep = f"Episode {sub_m.group(1)}"

            clean_title = self._TITLE_EP_SUFFIX_RE.sub("", title).strip()
            if clean_title:
                title = clean_title

            image = ""
            node = a.parent
            for _ in range(5):
                if node is None:
                    break
                img_el = node.select_one("img")
                if img_el:
                    image = (img_el.get("data-src") or img_el.get("src") or "").strip()
                    if image and "/loading.gif" not in image:
                        break
                    image = ""
                node = getattr(node, "parent", None)
            if not title:
                continue
            cards.append({"id": slug, "title": title, "image": upgrade_cover_url(image), "latestChapter": latest_ep})
            if len(cards) >= limit:
                break
        return cards

    @cached("aniwatch_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        updated: list[dict] = []
        popular: list[dict] = []
        try:
            soup = self._get_soup(f"{self.domain}/")
            updated = self._cards_from_soup(soup, limit=36)
        except CloudflareBlockedError:
            raise
        except Exception:
            pass
        try:
            # This route is the source's own popularity ranking, unlike the
            # home page's recently updated carousel.
            popular = self._cards_from_soup(
                self._get_soup(f"{self.domain}/most-popular/"),
                limit=32,
            )
        except CloudflareBlockedError:
            if not updated:
                raise
        except Exception:
            pass
        return {"updated": updated, "popular": popular}

    def _search_via_suggestions(self, query: str) -> list[dict]:
        resp = self._request(
            "GET",
            f"{self.domain}/wp-json/hianime/v1/search/suggestions?keyword={quote_plus(query)}",
            headers={"Accept": "application/json"},
        )
        resp.raise_for_status()
        data = json.loads(response_text(resp))
        html = data.get("html") if isinstance(data, dict) else ""
        if not html or (isinstance(data, dict) and data.get("success") is False):
            return []
        soup = make_soup(html)
        cards: list[dict] = []
        seen: set[str] = set()
        for a in soup.select("a[href*='/anime/']"):
            slug = self._slug_from_href(a.get("href") or "")
            if not slug or slug in seen:
                continue
            seen.add(slug)
            title_el = a.select_one("h3.film-name, .film-name")
            title = title_el.get_text(" ", strip=True) if title_el else ""
            if not title:
                title = (a.get("title") or "").strip()
            if not title:
                img_alt = a.select_one("img[alt]")
                title = (img_alt.get("alt") or "").strip() if img_alt else ""
            if not title:
                title = slug.replace("-", " ").title()
            img_el = a.select_one("img")
            image = ""
            if img_el is not None:
                image = (img_el.get("data-src") or img_el.get("src") or "").strip()
            cards.append({
                "id": slug,
                "title": title,
                "image": upgrade_cover_url(image),
                "latestChapter": "",
            })
            if len(cards) >= 40:
                break
        return cards

    def search_manga(self, query: str):
        q = (query or "").strip()
        if not q:
            return []
        try:
            try:
                cards = self._search_via_suggestions(q)
            except Exception:
                cards = []
            try:
                soup = self._get_soup(f"{self.domain}/?s={quote_plus(q)}")
                _seen_ids = {card.get("id") for card in cards}
                cards.extend(
                    card for card in self._cards_from_soup(soup, limit=40)
                    if card.get("id") not in _seen_ids
                )
            except Exception:
                pass
            tokens = [t for t in re.split(r"\s+", q.lower()) if len(t) > 1]
            pairs = [
                (f"{c.get('title', '')} {c.get('id', '')}".lower(), c) for c in cards
            ]
            pairs.sort(key=lambda pair: (
                sum(1 for tok in tokens if tok not in pair[0]),
                pair[1].get("title") or "",
            ))
            if tokens:
                pairs = [pair for pair in pairs if any(tok in pair[0] for tok in tokens)]
            return [card for _hay, card in pairs]
        except Exception:
            return []

    @staticmethod
    def _episode_sort_key(episode: dict) -> float:
        return episode_sort_key(episode)

    @staticmethod
    def _declared_series_audio_variant(manga_id: object) -> str:
        slug = str(manga_id or "").strip().strip("/").lower()
        return "dub" if re.search(r"(?:^|-)dub(?:bed)?$", slug) else "sub"

    @classmethod
    def _episode_audio_variant(cls, chapter_id: object, manga_id: object) -> str:
        episode_slug, _server = cls._split_episode_server(chapter_id)
        episode_slug = episode_slug.strip().strip("/").lower()
        pinned = re.search(r"#\s*(sub|dub)\s*$", episode_slug)
        if pinned:
            return pinned.group(1)
        if re.search(r"(?:^|-)dub(?:bed)?(?:-|$)", episode_slug):
            return "dub"
        return cls._declared_series_audio_variant(manga_id)

    @classmethod
    def _split_episode_server(cls, chapter_id: object) -> tuple[str, str]:
        cleaned = str(chapter_id or "").strip().strip("/")
        match = cls._SERVER_SUFFIX_RE.search(cleaned)
        if not match:
            return cleaned, ""
        return cleaned[:match.start()].strip(), match.group(1).lower()

    @classmethod
    def _parse_episode_ref(cls, chapter_id: object) -> tuple[str, str, str]:
        match = cls._EPISODE_REF_RE.match(str(chapter_id or "").strip().strip("/"))
        if not match:
            return "", "", ""
        return (
            match.group("slug") or "",
            match.group("epid") or "",
            (match.group("variant") or "").lower(),
        )

    @staticmethod
    def _anime_id_from_series_html(html: str, manga_id: str) -> str:
        markup = html or ""
        mid = str(manga_id or "").strip().strip("/")
        if mid:
            declared: list[str] = []
            for tag in re.findall(r'<link[^>]+rel=["\']canonical["\'][^>]*>', markup, re.I):
                href = re.search(r'href=["\']([^"\']+)["\']', tag, re.I)
                if href:
                    declared.append(href.group(1))
            og_tag = re.search(r'<meta[^>]+property=["\']og:url["\'][^>]*>', markup, re.I)
            if og_tag:
                content = re.search(r'content=["\']([^"\']+)["\']', og_tag.group(0), re.I)
                if content:
                    declared.append(content.group(1))
            if declared and not any(f"/anime/{mid}" in str(url) for url in declared):
                return ""
        match = re.search(r'data-anime-?id=["\'](\d+)["\']', markup)
        return match.group(1) if match else ""

    def _rest_json(self, path: str) -> dict:
        url = f"{self.domain}/{self._REST_PREFIX}{path.lstrip('/')}"
        resp = self._request("GET", url, headers={"Accept": "application/json"})
        resp.raise_for_status()
        data = json.loads(response_text(resp))
        return data if isinstance(data, dict) else {}

    @staticmethod
    def _rest_episode_rows(rest_html: object) -> list[dict]:
        rows: list[dict] = []
        seen: set[tuple[str, str]] = set()
        for tag in AniWatch._EP_TAG_RE.findall(str(rest_html or "")):
            number = AniWatch._EP_NUM_ATTR_RE.search(tag)
            epid = AniWatch._EP_ID_ATTR_RE.search(tag)
            href = AniWatch._EP_HREF_ATTR_RE.search(tag)
            if not (number and epid and href):
                continue
            slug = href.group(1).rstrip("/").split("/")[-1]
            key = (slug, epid.group(1))
            if not slug or key in seen:
                continue
            seen.add(key)
            rows.append({
                "number": number.group(1),
                "episode_id": epid.group(1),
                "slug": slug,
                "href": href.group(1),
            })
        return rows

    def _episodes_from_rest_rows(
        self, rows: list[dict], manga_id: str, episode_label_suffix: str
    ) -> list[dict]:
        episodes: list[dict] = []
        prefix = f"{(manga_id or '').strip().strip('/').lower()}-episode-"
        for row in rows:
            if prefix != "-episode-" and not row["slug"].lower().startswith(prefix):
                continue
            href = row["href"]
            episodes.append({
                "id": f"{row['slug']}__epid__{row['episode_id']}",
                "name": f"Episode {row['number']} - {episode_label_suffix}",
                "url": href if href.startswith("http") else self._full_url(href),
            })
        episodes.sort(key=self._episode_sort_key, reverse=True)
        return episodes

    def _server_entries(self, servers_html: object, variant: str = "") -> list[dict]:
        """Extract deduplicated, SSRF-safe server metadata and embed URLs from REST server HTML."""
        markup = str(servers_html or "")
        if not markup.strip():
            return []
        soup = make_soup(markup)
        grouped: dict[str, list[dict]] = {"sub": [], "dub": [], "": []}
        seen_urls: dict[str, set[str]] = {"sub": set(), "dub": set(), "": set()}
        used_ids: dict[str, set[str]] = {"sub": set(), "dub": set(), "": set()}

        for item in soup.select(".server-item"):
            dtype = clean_text(item.get("data-type")).lower()
            bucket = dtype if dtype in ("sub", "dub") else ""
            if variant in ("sub", "dub") and bucket != variant:
                continue
            raw_hash = item.get("data-hash")
            if not raw_hash:
                continue
            decoded = decode_base64_html(raw_hash)
            candidate = self._normalize_embed_url(decoded)
            if not candidate or candidate in seen_urls[bucket]:
                continue

            host = (urlparse(candidate).hostname or "").lower().rstrip(".")
            label = clean_text(item.get("data-server-name") or item.get_text(" ", strip=True)) or host or "Server"
            base_id = re.sub(r"[^a-z0-9_-]+", "-", label.lower()).strip("-")[:24] or "server"
            server_id = base_id
            suffix = 2
            while server_id in used_ids[bucket]:
                server_id = f"{base_id[:20]}-{suffix}"
                suffix += 1
            seen_urls[bucket].add(candidate)
            used_ids[bucket].add(server_id)
            grouped[bucket].append({
                "id": server_id,
                "label": label[:64],
                "host": host,
                "url": candidate,
            })

        ordered: list[dict] = []
        seen_ordered: set[str] = set()
        for key in ((variant,) if variant in ("sub", "dub") else ("sub", "dub", "")):
            group = sorted(
                grouped[key],
                key=lambda entry: (
                    0 if any(host in entry["url"].lower() for host in self._KNOWN_RESOLVER_HOSTS) else 1
                ),
            )
            for entry in group:
                if entry["url"] in seen_ordered and variant not in ("sub", "dub"):
                    continue
                seen_ordered.add(entry["url"])
                ordered.append(entry)
        return ordered

    def _server_embeds(self, servers_html: object, variant: str) -> list[str]:
        return [entry["url"] for entry in self._server_entries(servers_html, variant)]

    def _preferred_server_embeds(self, servers_html: object, variant: str, preferred_server: str) -> list[str]:
        entries = self._server_entries(servers_html, variant)
        if not entries or not preferred_server:
            return [entry["url"] for entry in entries]
        pref = preferred_server.strip().lower()
        prioritized = [entry["url"] for entry in entries if entry["id"] == pref]
        for entry in entries:
            if entry["url"] not in prioritized:
                prioritized.append(entry["url"])
        return prioritized

    def get_manga_details(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        try:
            html = self._get_text(f"{self.domain}/anime/{mid}/")
            soup = make_soup(html)
            title_el = soup.select_one("h1.entry-title, h1, h2.film-name, .film-name")
            title = title_el.get_text().strip() if title_el else mid.replace("-", " ").title()
            image = ""
            og_img = soup.select_one('meta[property="og:image"]')
            if og_img:
                image = (og_img.get("content") or "").strip()

            if not image or "150x150" in image:
                img_el = soup.select_one(".film-poster img, .poster img, .entry-thumbnail img")
                if img_el:
                    src = (img_el.get("data-src") or img_el.get("src") or "").strip()
                    if src and not src.startswith("data:image"):
                        image = src
            desc_el = soup.select_one(".entry-content p, .description, .overview, .film-description")
            description = desc_el.get_text().strip() if desc_el else ""
            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
                from_ld_json(soup),
            )
            description = append_marker(description, tags, max_chars=0)
            return {"id": mid, "title": title, "description": description,
                    "image": upgrade_cover_url(image), "source": self.SITE_TAG}
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"id": mid, "title": mid.replace("-", " ").title(), "description": "",
                    "image": "", "source": self.SITE_TAG}

    def get_chapters(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        audio_variant = self._declared_series_audio_variant(mid)
        episode_label_suffix = "Dub" if audio_variant == "dub" else "EN Sub"
        episodes: list[dict] = []
        try:
            html = self._get_text(f"{self.domain}/anime/{mid}/")
            anime_id = self._anime_id_from_series_html(html, mid)
            if anime_id:
                try:
                    data = self._rest_json(f"episode/list/{anime_id}")
                    rest_html = data.get("html") if isinstance(data, dict) else ""
                    episodes = self._episodes_from_rest_rows(
                        self._rest_episode_rows(rest_html), mid, episode_label_suffix
                    )
                except CloudflareBlockedError:
                    raise
                except Exception:
                    episodes = []
            if not episodes:
                episodes = self._episodes_from_legacy_html(html, mid, episode_label_suffix)
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_episodes("AniWatch episode data could not be loaded.")

        if not episodes:
            return self._unavailable_episodes("AniWatch did not provide playable episode metadata.")
        return episodes

    def _episodes_from_legacy_html(
        self, html: str, manga_id: str, episode_label_suffix: str
    ) -> list[dict]:
        episodes: list[dict] = []
        prefix = f"{(manga_id or '').strip().strip('/').lower()}-episode-"
        ep_links = re.findall(
            r'href=["\']([^"\']+)["\'][^>]*class=["\'][^"\']*ep-item[^"\']*["\']',
            html, re.I
        )
        if not ep_links:
            ep_links = re.findall(
                r'class=["\'][^"\']*ep-item[^"\']*["\'][^>]*href=["\']([^"\']+)["\']',
                html, re.I
            )
        if not ep_links:
            ep_links = re.findall(
                rf'href=["\']({re.escape(self.domain)}/[^"\']+episode-\d+(?:\.\d+)?/)["\']',
                html, re.I
            )
        ep_data = re.findall(
            r'<a[^>]+href=["\']([^"\']+)["\'][^>]*data-number=["\']?(\d+(?:\.\d+)?)["\']?',
            html, re.I
        )
        seen_slugs: set[str] = set()

        def append_episode(href: str) -> None:
            ep_m = re.search(r'episode[-/]?(\d+(?:\.\d+)?)', href, re.I)
            if not ep_m:
                return
            slug = href.rstrip("/").split("/")[-1]
            if not slug or slug in seen_slugs:
                return
            if prefix != "-episode-" and not slug.lower().startswith(prefix):
                return
            seen_slugs.add(slug)
            episodes.append({
                "id": slug,
                "name": f"Episode {ep_m.group(1)} - {episode_label_suffix}",
                "url": href if href.startswith("http") else self._full_url(href),
            })

        if ep_data:
            for href, _num in sorted(ep_data, key=lambda x: float(x[1]), reverse=True):
                append_episode(href)
        elif ep_links:
            for href in ep_links:
                append_episode(href)
            episodes.sort(key=self._episode_sort_key, reverse=True)
        return episodes

    def get_episode_variants(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        if not mid:
            return self._unavailable_episodes("AniWatch rejected an invalid series id.")

        is_dub = self._declared_series_audio_variant(mid) == "dub"
        base_slug = re.sub(r"(?:^|-)dub(?:bed)?$", "", mid, flags=re.I).strip("-")
        dub_slug = mid if is_dub else f"{mid}-dub"
        sub_slug = base_slug or mid

        current_eps = self.get_chapters(mid)
        if isinstance(current_eps, dict) and "_error" in current_eps:
            return current_eps
        if not isinstance(current_eps, list) or not current_eps:
            return self._unavailable_episodes("AniWatch did not provide playable episode metadata.")

        sub_eps = current_eps if not is_dub else []
        dub_eps = current_eps if is_dub else []

        alt_slug = dub_slug if not is_dub else sub_slug
        try:
            alt_res = self.get_chapters(alt_slug)
            if isinstance(alt_res, list) and alt_res:
                if is_dub:
                    sub_eps = alt_res
                else:
                    dub_eps = alt_res
        except Exception:
            pass

        variants = []
        if sub_eps:
            variants.append({
                "id": "sub",
                "label": "Sub",
                "episodes": sub_eps,
            })
        if dub_eps:
            variants.append({
                "id": "dub",
                "label": "Dub",
                "episodes": dub_eps,
            })
        if not any(v["id"] == "dub" for v in variants):
            sampled_html = self._sample_episode_servers_html(sub_eps or current_eps)
            if sampled_html and re.search(r'data-type=["\']dub["\']', sampled_html, re.I):
                native_dub = self._build_dub_variant_from_sub(sub_eps or current_eps)
                if native_dub is not None:
                    variants.append(native_dub)
        else:
            sampled_html = self._sample_episode_servers_html(sub_eps or dub_eps or current_eps)

        default_variant = "dub" if is_dub and dub_eps else "sub"
        if not any(v["id"] == default_variant for v in variants):
            default_variant = variants[0]["id"]

        servers = self._build_server_list(sampled_html, default_variant) if sampled_html else []
        payload = {
            "defaultVariant": default_variant,
            "variants": variants,
        }
        if servers:
            payload["servers"] = servers
        return payload

    def _sample_episode_servers_html(self, episodes: list) -> str:
        if not episodes:
            return ""
        sampled_ids: list[str] = []
        seen_ids: set[str] = set()
        for episode in list(reversed(episodes))[:2] + episodes[:1]:
            if not isinstance(episode, dict):
                continue
            _slug, episode_id, _variant = self._parse_episode_ref(episode.get("id"))
            if episode_id and episode_id not in seen_ids:
                seen_ids.add(episode_id)
                sampled_ids.append(episode_id)
        for episode_id in sampled_ids:
            try:
                data = self._rest_json(f"episode/servers?episodeId={episode_id}")
            except Exception:
                continue
            servers_html = data.get("html") if isinstance(data, dict) else ""
            if servers_html:
                return str(servers_html)
        return ""

    @staticmethod
    def _build_dub_variant_from_sub(episodes: list) -> dict | None:
        dub_episodes: list[dict] = []
        for episode in episodes:
            if not isinstance(episode, dict):
                continue
            base_id = str(episode.get("id") or "")
            if not base_id:
                continue
            dub_id = base_id if base_id.endswith("#dub") else f"{base_id}#dub"
            name = AniWatch._DUB_SUFFIX_RE.sub("", str(episode.get("name") or "")).strip()
            dub_episodes.append({
                "id": dub_id,
                "name": f"{name} - Dub" if name else "Dub",
                "url": episode.get("url", ""),
            })
        if not dub_episodes:
            return None
        return {"id": "dub", "label": "Dub", "episodes": dub_episodes}

    def _build_server_list(self, servers_html: object, preferred_variant: str = "") -> list[dict]:
        entries = self._server_entries(servers_html, preferred_variant)
        if not entries and preferred_variant in ("sub", "dub"):
            entries = self._server_entries(servers_html, "")
        servers: list[dict] = []
        seen_ids: set[str] = set()
        for entry in entries:
            if entry["id"] in seen_ids:
                continue
            seen_ids.add(entry["id"])
            servers.append({
                "id": entry["id"],
                "label": entry["label"],
                "host": entry["host"],
            })
        return servers

    def _native_dub_variant(self, episodes: list) -> dict | None:
        sampled_html = self._sample_episode_servers_html(episodes)
        if not sampled_html or not re.search(r'data-type=["\']dub["\']', sampled_html, re.I):
            return None
        return self._build_dub_variant_from_sub(episodes)

    def _resolve_kisskh_direct(self, embed_url: str) -> tuple[str, list[dict]]:
        if not self._is_safe_external_url(embed_url):
            return "", []

        try:
            clean_url = embed_url.rstrip("/")
            source_api = clean_url if clean_url.endswith("/source") else f"{clean_url}/source"
            if not self._is_safe_external_url(source_api):
                return "", []
            resp = self._request("GET", source_api, headers={"Referer": embed_url, "Accept": "application/json"})
            if resp.status_code == 200:
                data = json.loads(response_text(resp))
                if isinstance(data, dict) and data.get("status") == "ok":
                    s_url = data.get("source") or ""
                    if not self._is_safe_external_url(s_url):
                        s_url = ""
                    tracks = data.get("tracks") or []
                    subs = [
                        {"url": t.get("file"), "lang": t.get("label") or "English"}
                        for t in tracks
                        if isinstance(t, dict)
                        and t.get("file")
                        and self._is_safe_external_url(str(t.get("file")))
                    ]
                    return s_url, subs
        except Exception:
            pass
        return "", []

    def _normalize_embed_url(self, value: object) -> str:
        candidate = html_lib.unescape(str(value or "")).strip()
        if candidate.startswith("//"):
            candidate = "https:" + candidate
        elif not candidate.startswith(("http://", "https://")):
            candidate = self._full_url(candidate)
        return candidate if self._is_safe_external_url(candidate) else ""

    def _embed_candidates_from_html(self, markup: str) -> list[str]:
        candidates: list[str] = []
        seen: set[str] = set()

        def append(raw: object) -> None:
            candidate = self._normalize_embed_url(raw)
            if candidate and candidate not in seen and len(candidates) < 4:
                seen.add(candidate)
                candidates.append(candidate)

        for encoded in self._DATA_HASH_RE.findall(markup or ""):
            decoded = decode_base64_html(encoded)
            if not decoded:
                continue
            for raw in re.findall(r'<iframe\b[^>]*?\bsrc\s*=\s*["\']\s*([^"\']+?)\s*["\']', decoded, re.I):
                append(raw)

        for tag in re.findall(r"<iframe\b[^>]*>", markup or "", re.I):
            looks_like_player = bool(re.search(
                r"\ballowfullscreen\b|\ballow\s*=\s*[\"'][^\"']*\bfullscreen\b|\b(?:id|class)\s*=\s*[\"'][^\"']*(?:player|video|embed)",
                tag,
                re.I,
            ))
            if not looks_like_player:
                continue
            src_match = re.search(r"\bsrc\s*=\s*[\"']\s*([^\"']+?)\s*[\"']", tag, re.I)
            if src_match:
                append(src_match.group(1))

        return candidates

    def _caption_tracks_from_html(self, markup: str, base_url: str) -> list[dict]:
        tracks: list[dict] = []
        seen: set[str] = set()
        try:
            soup = make_soup(markup)
            for track in soup.select("track[src], track[data-src]"):
                raw_url = track.get("src") or track.get("data-src") or ""
                candidate = self._normalize_embed_url(urljoin(base_url, raw_url))
                if not candidate or candidate in seen:
                    continue
                if not urlparse(candidate).path.lower().endswith(".vtt"):
                    continue
                kind = str(track.get("kind") or "subtitles").lower()
                if kind not in {"subtitle", "subtitles", "caption", "captions"}:
                    continue
                seen.add(candidate)
                tracks.append({
                    "url": candidate,
                    "lang": str(track.get("srclang") or track.get("label") or "English").strip()[:96] or "English",
                })
                if len(tracks) >= 32:
                    break
        except Exception:
            pass
        return tracks

    def _resolve_known_embed_host(self, target_url: str) -> tuple[str, list[dict]]:
        lowered = target_url.lower()
        sess = getattr(self, "session", None)
        if "kisskh" in lowered or "kissasian" in lowered or lowered.rstrip("/").endswith("/source"):
            return self._resolve_kisskh_direct(target_url)
        if "megavid" in lowered:
            res = resolve_megavid_stream(target_url, session=sess, timeout=self.TIMEOUT)
        elif any(x in lowered for x in ("vidwish", "megaplay", "1anime")):
            res = resolve_megaplay_stream(target_url, session=sess, timeout=self.TIMEOUT)
        else:
            return "", []
        candidate = res.get("stream_url") or ""
        if candidate and self._is_safe_external_url(candidate):
            return candidate, list(res.get("subtitles") or [])
        return "", []

    def _resolve_embed(self, embed_url: str, page_url: str) -> tuple[str, list[dict]]:
        stream_url = ""
        subtitles: list[dict] = []

        try:
            stream_url, subtitles = self._resolve_known_embed_host(embed_url)
        except CloudflareBlockedError:
            raise
        except Exception:
            stream_url, subtitles = "", []

        if not stream_url:
            try:
                emb_resp = self._request("GET", embed_url, headers={"Referer": page_url})
                emb_html = response_text(emb_resp)
                m3u8_matches = self._M3U8_URL_RE.findall(emb_html)
                for candidate in m3u8_matches:
                    if self._is_safe_external_url(candidate):
                        stream_url = candidate
                        break
                else:
                    json_src = self._JSON_SRC_RE.findall(emb_html)
                    for src in json_src:
                        if (any(ext in src.lower() for ext in [".m3u8", ".mp4", "/hls/", "playlist", "master"])
                                and self._is_safe_external_url(src)):
                            stream_url = src
                            break
                subtitles = self._caption_tracks_from_html(emb_html, embed_url)
                if not stream_url:
                    for inner in re.findall(
                        r'<iframe\b[^>]*?\bsrc\s*=\s*["\']\s*([^"\']+?)\s*["\']',
                        emb_html,
                        re.I,
                    ):
                        inner_url = self._normalize_embed_url(urljoin(embed_url, inner))
                        if not inner_url or inner_url == embed_url:
                            continue
                        if not any(h in inner_url.lower() for h in self._KNOWN_RESOLVER_HOSTS):
                            continue
                        cand, c_subs = self._resolve_known_embed_host(inner_url)
                        if cand:
                            stream_url = cand
                            if c_subs:
                                subtitles = c_subs
                            break
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        if not stream_url:
            stream_url, c_subs = resolve_with_consumet_fallback(
                embed_url,
                is_safe_url=self._is_safe_external_url,
            )
            if stream_url and c_subs:
                subtitles = c_subs

        return stream_url, subtitles

    @staticmethod
    def _series_slug_from_episode_slug(slug: str) -> tuple[str, str]:
        cleaned = re.sub(r"#\s*(sub|dub)\s*$", "", str(slug or "").strip().strip("/"), flags=re.I)
        number_match = re.search(r"-episode[-/]?(\d+(?:\.\d+)?)$", cleaned, re.I)
        if not number_match:
            return "", ""
        return cleaned[:number_match.start()].strip("-"), number_match.group(1)

    def _play_embeds(self, manga_id: str, chapter_id: str, page_url: str, embeds: list[str],
                     strict_first: bool = False) -> dict:
        stream_url = ""
        subtitles: list[dict] = []
        found_embed = embeds[0] if embeds else ""
        wants_subs = self._episode_audio_variant(chapter_id, manga_id) == "sub" and not strict_first
        for embed in embeds:
            try:
                candidate_stream, candidate_subtitles = self._resolve_embed(embed, page_url)
            except CloudflareBlockedError:
                if not stream_url:
                    raise
                break
            except Exception:
                if strict_first:
                    break
                continue
            if candidate_stream and not stream_url:
                stream_url = candidate_stream
                found_embed = embed
            if candidate_subtitles and not subtitles:
                subtitles = candidate_subtitles
            if strict_first:
                break
            if stream_url and (not wants_subs or subtitles):
                found_embed = found_embed or embed
                break

        if not stream_url and not found_embed:
            return self._unavailable_playback("AniWatch did not provide a safe playable source for this episode.")

        has_subtitles = (
            self._episode_audio_variant(chapter_id, manga_id) == "sub"
            or bool(subtitles)
        )
        lowered_embed = (found_embed or "").lower()
        use_megaplay_referer = stream_url and any(h in lowered_embed for h in ("vidwish", "megaplay", "megavid"))
        referer = playback_referer_for(stream_url, found_embed or page_url) if use_megaplay_referer else (found_embed or page_url)
        return {
            "streamUrl": stream_url,
            "embedUrl": found_embed,
            "streamReferer": referer,
            "streamPageUrl": page_url,
            "hasSubtitles": has_subtitles,
            "subtitleLanguage": "en" if has_subtitles else "",
            "subtitles": subtitles,
            "subtitleTracks": subtitles,
        }

    def _chapter_details_via_servers(
        self,
        manga_id: str,
        chapter_id: str,
        slug: str,
        episode_id: str,
        variant: str,
        preferred_server: str = "",
    ) -> dict:
        try:
            data = self._rest_json(f"episode/servers?episodeId={episode_id}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_playback("AniWatch episode servers could not be loaded.")
        servers_html = data.get("html") if isinstance(data, dict) else ""
        embeds = (
            self._preferred_server_embeds(servers_html, variant, preferred_server)
            if preferred_server
            else self._server_embeds(servers_html, variant)
        )
        page_url = f"{self.domain}/{slug.strip('/')}/" if slug else f"{self.domain}/"
        return self._play_embeds(manga_id, chapter_id, page_url, embeds,
                                 strict_first=bool(preferred_server))

    def _chapter_details_via_number(self, manga_id: str, chapter_id: str, preferred_server: str = "") -> dict | None:
        slug, _server = self._split_episode_server(chapter_id)
        slug = slug.strip("/")
        if not slug or slug.startswith("http") or "__epid__" in slug:
            return None
        series_slug, number = self._series_slug_from_episode_slug(slug)
        if not series_slug or not number:
            return None
        try:
            series_html = self._get_text(f"{self.domain}/anime/{series_slug}/")
        except CloudflareBlockedError:
            raise
        except Exception:
            return None
        anime_id = self._anime_id_from_series_html(series_html, series_slug)
        if not anime_id:
            return None
        try:
            data = self._rest_json(f"episode/list/{anime_id}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return None
        rest_html = data.get("html") if isinstance(data, dict) else ""
        for row in self._rest_episode_rows(rest_html):
            if row["number"] == number or row["slug"].lower() == slug.lower():
                return self._chapter_details_via_servers(
                    manga_id, chapter_id, row["slug"], row["episode_id"], "", preferred_server
                )
        return None

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        raw_cid = (chapter_id or "").strip().strip("/")
        cid, preferred_server = self._split_episode_server(raw_cid)
        slug, episode_id, variant = self._parse_episode_ref(cid)
        if episode_id:
            return self._chapter_details_via_servers(
                manga_id, raw_cid, slug, episode_id, variant, preferred_server
            )

        url = cid if cid.startswith("http") else f"{self.domain}/{cid}/"
        if not self._is_safe_series_page_url(url):
            return self._unavailable_playback("AniWatch rejected an invalid episode page URL.")

        embeds: list[str] = []
        try:
            html = self._get_text(url)
            embeds = self._embed_candidates_from_html(html)
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        if not embeds:
            fallback = self._chapter_details_via_number(manga_id, raw_cid, preferred_server)
            if fallback is not None:
                return fallback
            return self._unavailable_playback("AniWatch did not provide a safe playable source for this episode.")

        result = self._play_embeds(manga_id, raw_cid, url, embeds)
        if "_error" in result:
            fallback = self._chapter_details_via_number(manga_id, raw_cid, preferred_server)
            if fallback is not None:
                return fallback
        return result


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._get_text(f"{self.domain}/anime/{slug}/"), offset=offset, limit=limit)
