
from __future__ import annotations

import json
import re
from urllib.parse import quote_plus, urljoin

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import is_ssrf_blocked_url, make_soup, response_text, upgrade_cover_url
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors
from ._megaplay import playback_referer_for, resolve_megaplay_stream, resolve_megavid_stream


class AnimeKai:
    SITE_TAG = "animekai"
    BASE_URL = "https://animekai.beer"
    TIMEOUT = 15
    _EPISODE_ID_RE = re.compile(
        r"__ep__(?P<pid>[^_]+)__s(?P<season>\d+)_e(?P<episode>\d+)(?:__v(?P<variant>sub|dub))?$",
        re.I,
    )
    _SERVER_VARIANT_RE = re.compile(r"^\s*(?P<variant>sub|dub)\s*:\s*\d*\s*$", re.I)
    _EPISODE_SORT_SEASON_RE = re.compile(r'_s(\d+)_')
    _EPISODE_SORT_EPISODE_RE = re.compile(r'_e(\d+)$')
    _ANIME_SLUG_RE = re.compile(r"/anime/([^/?#]+)")
    _PID_RE = re.compile(r"[A-Za-z0-9-]+")
    _SRC_ATTR_RE = re.compile(r'src=["\']([^"\']+)["\']')
    _IFRAME_SRC_RE = re.compile(r'iframe[^>]+src=["\']([^"\']+)["\']', re.I)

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

    @staticmethod
    def _is_safe_external_url(value: object) -> bool:
        url = str(value or "").strip()
        return bool(url) and not is_ssrf_blocked_url(url)

    @staticmethod
    def _slug_from_href(href: str) -> str:
        m = AnimeKai._ANIME_SLUG_RE.search(href or "")
        return m.group(1).rstrip("/") if m else ""

    def _extract_cards_from_html(self, html: str, limit: int = 48) -> list[dict]:
        seen: set[str] = set()
        cards: list[dict] = []
        soup = make_soup(html)
        for card in soup.select(".display-item"):
            anchor = card.select_one('a[data-ptype="tvshows"][href*="/anime/"]')
            if anchor is None:
                continue
            href = str(anchor.get("href") or "")
            slug = self._slug_from_href(href)
            if not slug or slug in seen:
                continue

            title_el = card.select_one(".item-desc-title h3, h3")
            image_el = card.select_one("img")
            title = (
                str(anchor.get("title") or "").strip()
                or (title_el.get_text(" ", strip=True) if title_el else "")
                or str(image_el.get("alt") if image_el else "").strip()
            )
            if not title:
                continue
            image = ""
            if image_el is not None:
                image = str(
                    image_el.get("data-original")
                    or image_el.get("data-src")
                    or image_el.get("src")
                    or ""
                ).strip()
            if image:
                image = upgrade_cover_url(self._full_url(image))
            quality_el = card.select_one(".item-quality")
            latest_ep = quality_el.get_text(" ", strip=True) if quality_el else ""

            seen.add(slug)
            cards.append({"id": slug, "title": title, "image": image, "latestChapter": latest_ep})
            if len(cards) >= limit:
                break

        return cards

    @cached("animekai_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        updated: list[dict] = []
        popular: list[dict] = []
        try:
            html1 = self._get_text(f"{self.domain}/anime/")
            updated = self._extract_cards_from_html(html1, limit=36)
            if len(updated) < 20:
                try:
                    html2 = self._get_text(f"{self.domain}/anime/page/2/")
                    updated.extend(self._extract_cards_from_html(html2, limit=20))
                except CloudflareBlockedError:
                    raise
                except Exception:
                    pass
        except CloudflareBlockedError:
            raise
        except Exception:
            try:
                html = self._get_text(f"{self.domain}/")
                updated = self._extract_cards_from_html(html, limit=36)
            except CloudflareBlockedError:
                raise
            except Exception:
                pass
        return {"updated": updated, "popular": popular}

    def search_manga(self, query: str):
        q = (query or "").strip()
        if not q:
            return []
        try:
            html = self._get_text(f"{self.domain}/?s={quote_plus(q)}")
            cards = self._extract_cards_from_html(html, limit=40)
            tokens = [t for t in re.split(r"\s+", q.lower()) if len(t) > 1]
            pairs = [
                (f"{c.get('title', '')} {c.get('id', '')}".lower(), c) for c in cards
            ]
            pairs.sort(key=lambda pair: (
                sum(1 for tok in tokens if tok not in pair[0]),
                pair[1].get("title") or "",
            ))
            if tokens:
                matched = [c for hay, c in pairs if any(tok in hay for tok in tokens)]
                if matched:
                    return matched
            return [c for _hay, c in pairs]
        except Exception:
            return []

    def get_manga_details(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        try:
            html = self._get_text(f"{self.domain}/anime/{mid}/")
            soup = make_soup(html)
            title_el = soup.select_one("h1, h2.film-name, .film-name, .entry-title, h1.entry-title")
            title = title_el.get_text().strip() if title_el else mid.replace("-", " ").title()
            image = ""
            img_el = soup.select_one("img.poster-img, .film-poster img, .poster img, .entry-thumbnail img")
            if img_el:
                image = (img_el.get("src") or img_el.get("data-src") or "").strip()
                
            if not image:
                for img in soup.select("img[src*='tmdb'], img[src*='wp-content']"):
                    src = (img.get("src") or img.get("data-src") or "").strip()
                    if src and "logo" not in src.lower():
                        image = src
                        raw_classes = img.get("class") or []
                        classes = raw_classes if isinstance(raw_classes, str) else " ".join(raw_classes)
                        if "poster" in classes.lower():
                            break

            if not image:
                bg_m = re.search(r'background(?:-image)?\s*:\s*url\(["\']?(https?://[^"\')\s]+)["\']?\)', html, re.I)
                if bg_m:
                    image = bg_m.group(1)
            if not image:
                og_img = soup.select_one('meta[property="og:image"]')
                if og_img:
                    image = (og_img.get("content") or "").strip()
            desc_el = soup.select_one(".description, .overview, .film-description, p")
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
            return {
                "id": mid,
                "title": mid.replace("-", " ").title(),
                "description": "",
                "image": "",
                "source": self.SITE_TAG,
            }

    @classmethod
    def _parse_episode_id(cls, chapter_id: str) -> tuple[str, str, str, str]:
        match = cls._EPISODE_ID_RE.search((chapter_id or "").strip())
        if not match:
            return "", "", "", ""
        pid = match.group("pid") or ""
        if not cls._PID_RE.fullmatch(pid):
            return "", "", "", ""
        return (
            pid,
            match.group("season") or "",
            match.group("episode") or "",
            (match.group("variant") or "").lower(),
        )

    @classmethod
    def _server_variant(cls, server: object) -> str:
        if not isinstance(server, dict):
            return ""
        match = cls._SERVER_VARIANT_RE.match(str(server.get("name") or ""))
        return (match.group("variant") if match else "").lower()

    def get_chapters(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        episodes: list[dict] = []
        try:
            html = self._get_text(f"{self.domain}/anime/{mid}/")
            soup = make_soup(html)
            
            seen: set[str] = set()
            season_count = len({a.get("data-ssid") for a in soup.select("a[data-ssid]") if a.get("data-ssid")})
            for a in soup.select("a[data-pid], a.play-ep"):
                pid = a.get("data-pid") or ""
                epid = a.get("data-epid") or ""
                ssid = a.get("data-ssid") or "1"
                if not pid or not epid:
                    continue
                
                ep_key = f"{ssid}-{epid}-{pid}"
                if ep_key in seen:
                    continue
                seen.add(ep_key)
                
                season_prefix = f"S{ssid} " if season_count > 1 else ""
                name = f"{season_prefix}Episode {epid}"
                ep_id = f"{mid}__ep__{pid}__s{ssid}_e{epid}"
                url = f"{self.domain}/anime/{mid}/"
                episodes.append({"id": ep_id, "name": name, "url": url})

            if episodes:
                def _sort_key(e):
                    eid = e.get("id", "")
                    s_m = self._EPISODE_SORT_SEASON_RE.search(eid)
                    e_m = self._EPISODE_SORT_EPISODE_RE.search(eid)
                    return (int(s_m.group(1)) if s_m else 0, int(e_m.group(1)) if e_m else 0)

                episodes.sort(key=_sort_key, reverse=True)

        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_episodes("AnimeKai episode data could not be loaded.")

        if not episodes:
            return self._unavailable_episodes("AnimeKai did not provide playable episode metadata.")
        return episodes

    def _sample_available_variants(self, episodes: list[dict], series_url: str) -> set[str] | None:
        """Probe one episode's embed list; None means the probe failed (fail open)."""
        pid = ""
        for ep in episodes[:3]:
            pid = self._parse_episode_id(ep.get("id") or "")[0]
            if pid:
                break
        if not pid:
            return None
        try:
            resp = self._request("GET", f"{self.domain}/wp-json/zetaplayer/v2/tvep/{pid}",
                                 headers={"Referer": series_url})
            data = json.loads(response_text(resp))
        except CloudflareBlockedError:
            raise
        except Exception:
            return None
        embeds = data.get("embed", []) if isinstance(data, dict) else []
        if not embeds:
            return None
        return {v for v in (self._server_variant(item) for item in embeds) if v in {"sub", "dub"}}

    def get_episode_variants(self, manga_id: str):
        episodes = self.get_chapters(manga_id)
        if isinstance(episodes, dict) and "_error" in episodes:
            return episodes
        if not isinstance(episodes, list) or not episodes:
            return self._unavailable_episodes("AnimeKai did not provide playable episode metadata.")
        mid = (manga_id or "").strip().strip("/")
        try:
            available = self._sample_available_variants(
                [ep for ep in episodes if isinstance(ep, dict)],
                f"{self.domain}/anime/{mid}/")
        except CloudflareBlockedError:
            raise
        except Exception:
            available = None
        if not available:
            available = {"sub", "dub"}
        variants = []
        for variant_id, label in (("sub", "Sub"), ("dub", "Dub")):
            if variant_id not in available:
                continue
            variants.append({
                "id": variant_id,
                "label": label,
                "episodes": [
                    {"id": f"{ep['id']}__v{variant_id}", "name": ep["name"], "url": ep.get("url", "")}
                    for ep in episodes
                ],
            })
        if not variants:
            return self._unavailable_episodes("AnimeKai did not provide playable episode metadata.")
        return {
            "defaultVariant": "sub" if any(v["id"] == "sub" for v in variants) else variants[0]["id"],
            "variants": variants,
        }

    def _resolve_megaplay_direct(self, embed_url: str) -> tuple[str, list[dict]]:
        if not self._is_safe_external_url(embed_url):
            return "", []

        try:
            low = embed_url.lower()
            if "megavid" in low:
                res = resolve_megavid_stream(embed_url, session=self.session or None, timeout=self.TIMEOUT)
            else:
                res = resolve_megaplay_stream(embed_url, session=self.session or None, timeout=self.TIMEOUT)
            s_url = res.get("stream_url") or ""
            if s_url and not self._is_safe_external_url(s_url):
                s_url = ""
            return s_url, res.get("subtitles") or []
        except CloudflareBlockedError:
            raise
        except Exception:
            return "", []

    def _try_server_embed(self, server: object, pid: str, series_url: str) -> tuple[str, str, list]:
        if not isinstance(server, dict):
            return "", "", []
        num = server.get("num", 1)
        ep_api_url = f"{self.domain}/wp-json/zetaplayer/v2/{pid}/ep/{num}"
        try:
            ep_resp = self._request("GET", ep_api_url, headers={"Referer": series_url})
            ep_data = json.loads(response_text(ep_resp))
        except CloudflareBlockedError:
            raise
        except Exception:
            return "", "", []
        if not isinstance(ep_data, dict):
            return "", "", []
        raw_embed_html = ep_data.get("embed_url") or ""
        iframe_m = self._SRC_ATTR_RE.search(raw_embed_html)
        if not iframe_m:
            return "", "", []
        emb = iframe_m.group(1).replace("&amp;", "&")
        if emb.startswith("//"):
            emb = "https:" + emb
        if not self._is_safe_external_url(emb):
            return "", "", []

        target_url = emb
        if "gogoanime" in target_url or "newplayer.php" in target_url:
            try:
                g_resp = self._request("GET", target_url, headers={"Referer": series_url})
                g_html = response_text(g_resp)
                g_m = self._IFRAME_SRC_RE.search(g_html)
                if g_m:
                    target_url = g_m.group(1).replace("&amp;", "&")
                    if target_url.startswith("//"):
                        target_url = "https:" + target_url
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        if not self._is_safe_external_url(target_url):
            return "", "", []

        embed_url = target_url

        if any(x in target_url.lower() for x in ("megaplay", "vidwish", "1anime", "megavid")):
            s_url, subs = self._resolve_megaplay_direct(target_url)
            if s_url:
                return embed_url, s_url, subs

        try:
            try:
                from scrapers.consumet_helper import ConsumetHelper
            except ImportError:
                from backend.scrapers.consumet_helper import ConsumetHelper
            c_res = ConsumetHelper().resolve_embed(target_url)
            candidate_stream = c_res.get("stream_url") or ""
            if self._is_safe_external_url(candidate_stream):
                return embed_url, candidate_stream, [
                    subtitle
                    for subtitle in c_res.get("subtitles", [])
                    if isinstance(subtitle, dict)
                    and self._is_safe_external_url(str(subtitle.get("url") or ""))
                ]
        except Exception:
            pass

        return embed_url, "", []

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        cid = (chapter_id or "").strip().strip("/")
        stream_url = ""
        embed_url = ""
        subtitles = []
        series_url = f"{self.domain}/anime/{manga_id}/"

        pid, _season, _episode, requested_variant = self._parse_episode_id(cid)
        if pid:
            try:
                api_url = f"{self.domain}/wp-json/zetaplayer/v2/tvep/{pid}"
                resp = self._request("GET", api_url, headers={"Referer": series_url})
                data = json.loads(response_text(resp))
                embeds = data.get("embed", []) if isinstance(data, dict) else []

                if requested_variant:
                    candidate_embeds = [
                        item for item in embeds
                        if self._server_variant(item) == requested_variant
                    ]
                else:
                    candidate_embeds = sorted(
                        embeds,
                        key=lambda item: {"sub": 0, "": 1, "dub": 2}.get(
                            self._server_variant(item), 1),
                    )

                fallback_embed = ""
                for item in candidate_embeds:
                    try:
                        candidate = self._try_server_embed(item, pid, series_url)
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue
                    if not candidate[0] and not candidate[1]:
                        continue
                    if candidate[0] and not fallback_embed:
                        fallback_embed = candidate[0]
                    if candidate[1]:
                        embed_url, stream_url, subtitles = candidate
                        break
                if not stream_url and fallback_embed:
                    embed_url = fallback_embed
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        if not stream_url and not embed_url:
            return self._unavailable_playback("AnimeKai did not provide a safe playable source for this episode.")

        hosts = f"{embed_url or ''} {stream_url or ''}".lower()
        if "megaplay" in hosts:
            referer = playback_referer_for(stream_url, embed_url or series_url)
        else:
            referer = embed_url or series_url
        return {
            "streamUrl": stream_url,
            "embedUrl": embed_url,
            "streamReferer": referer,
            "streamPageUrl": series_url,
            "hasSubtitles": bool(subtitles),
            "subtitles": subtitles,
            "subtitleTracks": subtitles,
        }


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._get_text(f"{self.domain}/anime/{slug}/"), offset=offset, limit=limit)
