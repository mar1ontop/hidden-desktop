
from __future__ import annotations

import json
import re
from urllib.parse import parse_qs, quote_plus, urljoin, urlparse, unquote

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import is_ssrf_blocked_url, make_soup, response_text, upgrade_cover_url
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors
from ._megaplay import resolve_megaplay_stream, resolve_megavid_stream

_SERIES_HREF_RE = re.compile(r'/series/([^/?#]+)')
_EPISODE_SLUG_RE = re.compile(r'/([^/?#]+)-episode-\d+')
_EPISODE_LABEL_RE = re.compile(r'\b(?:Episode|Ep)\.?\s*(\d+)\b', re.I)
_SUB_COUNT_RE = re.compile(r'\b(\d+)\s*Sub\b', re.I)
_SLUG_HASH_RE = re.compile(r'-[a-z0-9]{4,6}$')
_EP_LINK_RE = re.compile(
    r'href=["\']([^"\']+episode[-/]?(\d+)(?:[.-](\d+))?[^"\']*)["\']',
    re.I,
)
_CHAPTER_NUM_RE = re.compile(r"(\d+(?:\.\d+)?)")
_SOCIAL_HREF_TOKENS = ('/feed/', 'facebook', 'twitter', 'whatsapp', 'pinterest', 'telegram')


def _is_poster_image(src: str) -> bool:
    if not src:
        return False
    lower = src.lower()
    return (
        (".jpg" in lower or ".png" in lower or ".webp" in lower or ".jpeg" in lower)
        and "logo" not in lower
        and ".js" not in lower
    )


class Miruro:
    SITE_TAG = "miruro"
    BASE_URL = "https://miruro.ro"
    TIMEOUT = 15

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

    def _get_soup(self, path_or_url: str):
        return make_soup(self._get_text(path_or_url))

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

    def _is_safe_series_page_url(self, value: str) -> bool:
        if not self._is_safe_external_url(value):
            return False
        return (urlparse(value).hostname or "").lower() == (urlparse(self.domain).hostname or "").lower()

    def _slug_from_href(self, href: str) -> str:
        h = (href or "").strip()
        if any(bad in h for bad in _SOCIAL_HREF_TOKENS):
            return ""
        m = _SERIES_HREF_RE.search(h)
        if m:
            return m.group(1).rstrip("/")
        m_ep = _EPISODE_SLUG_RE.search(h)
        if m_ep:
            return m_ep.group(1).rstrip("/")
        host = (urlparse(self.domain).hostname or "miruro.ro").lower()
        m_path = re.search(re.escape(host) + r"/([^/?#]+)/?$", h, re.I)
        if m_path:
            p = m_path.group(1)
            if p not in ['series', 'search', 'genre', 'anime', 'manga']:
                return p
        return ""

    @staticmethod
    def _clean_slug_title(slug: str) -> str:
        clean = _SLUG_HASH_RE.sub('', slug)
        return clean.replace("-", " ").title()

    def _cards_from_soup(self, soup, limit: int = 48) -> list[dict]:
        seen: set[str] = set()
        cards: list[dict] = []

        for slide in soup.select("div.slide-item"):
            a = slide.select_one("a[href]")
            if not a:
                continue
            href = a.get("href") or ""
            slug = self._slug_from_href(href)
            if not slug or slug in seen:
                continue
            seen.add(slug)

            title = (a.get("title") or "").strip()
            if not title:
                title_el = slide.select_one(".title, .ellipsis, span")
                if title_el:
                    title = title_el.get_text().strip()
            if not title:
                title = self._clean_slug_title(slug)

            image = ""
            img = slide.select_one("img")
            if img:
                src = (img.get("src") or img.get("data-src") or "").strip()
                if _is_poster_image(src):
                    image = upgrade_cover_url(src, self.domain)

            cards.append({"id": slug, "title": title, "image": image, "latestChapter": ""})
            if len(cards) >= limit:
                return cards

        for article in soup.select("article.bs"):
            a = article.select_one("a[href]")
            if not a:
                continue
            href = a.get("href") or ""
            slug = self._slug_from_href(href)
            if not slug or slug in seen:
                continue
            seen.add(slug)

            title = (a.get("title") or "").strip()
            if not title:
                h2 = article.select_one("h2, .tt")
                title = h2.get_text().strip() if h2 else self._clean_slug_title(slug)

            image = ""
            img = article.select_one("img")
            if img:
                src = (img.get("src") or img.get("data-src") or "").strip()
                if _is_poster_image(src):
                    image = upgrade_cover_url(src, self.domain)

            card_text = article.get_text(" ", strip=True) if article else ""
            latest_ep = ""
            ep_m = _EPISODE_LABEL_RE.search(f"{title} {card_text}")
            if ep_m:
                latest_ep = f"Episode {ep_m.group(1)}"
            else:
                sub_m = _SUB_COUNT_RE.search(card_text)
                if sub_m:
                    latest_ep = f"Episode {sub_m.group(1)}"

            cards.append({"id": slug, "title": title, "image": image, "latestChapter": latest_ep})
            if len(cards) >= limit:
                return cards

        for a in soup.select("a[href*='/series/']"):
            href = a.get("href") or ""
            slug = self._slug_from_href(href)
            if not slug or slug in seen:
                continue
            seen.add(slug)

            title = (a.get("title") or "").strip()
            if not title:
                title = a.get_text().strip()
            if not title:
                title = self._clean_slug_title(slug)

            image = ""
            node = a.parent
            for _ in range(5):
                if node is None:
                    break
                img = node.find("img")
                if img:
                    src = (img.get("src") or img.get("data-src") or "").strip()
                    if _is_poster_image(src):
                        image = upgrade_cover_url(src, self.domain)
                        break
                node = getattr(node, "parent", None)

            card_text = a.parent.get_text(" ", strip=True) if a.parent else ""
            latest_ep = ""
            ep_m = _EPISODE_LABEL_RE.search(f"{title} {card_text}")
            if ep_m:
                latest_ep = f"Episode {ep_m.group(1)}"

            cards.append({"id": slug, "title": title, "image": image, "latestChapter": latest_ep})
            if len(cards) >= limit:
                break

        return cards

    @cached("miruro_home_v1", ttl_seconds=1800)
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
        return {"updated": updated, "popular": popular}

    def search_manga(self, query: str):
        q = (query or "").strip()
        if not q:
            return []
        try:
            soup = self._get_soup(f"{self.domain}/?s={quote_plus(q)}")
            cards = self._cards_from_soup(soup, limit=40)
            tokens = [t for t in re.split(r'\s+', q.lower()) if len(t) > 1]

            scored = []
            for card in cards:
                haystack = (str(card.get("title") or "") + " " + str(card.get("id") or "")).lower()
                if tokens and not any(tok in haystack for tok in tokens):
                    continue
                miss = sum(1 for tok in tokens if tok not in haystack)
                scored.append((miss, card.get("title") or "", card))
            scored.sort(key=lambda item: (item[0], item[1]))
            return [card for _, _, card in scored]
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def get_manga_details(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        try:
            soup = self._get_soup(f"{self.domain}/series/{mid}/")
            title_el = soup.select_one("h1.entry-title, h1, .entry-title")
            title = title_el.get_text().strip() if title_el else self._clean_slug_title(mid)
            image = ""
            og = soup.select_one('meta[property="og:image"]')
            if og:
                image = (og.get("content") or "").strip()
            if not image:
                img_el = soup.select_one("img.wp-post-image, .thumb img, .poster img")
                if img_el:
                    src = (img_el.get("src") or img_el.get("data-src") or "").strip()
                    if src and (".jpg" in src or ".png" in src or ".webp" in src):
                        image = src
            desc_el = soup.select_one(".entry-content p, .synp .entry-content, .description")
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
                "image": upgrade_cover_url(image, self.domain),
                "source": self.SITE_TAG,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return {
                "id": mid,
                "title": self._clean_slug_title(mid),
                "description": "",
                "image": "",
                "source": self.SITE_TAG,
            }

    def get_chapters(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        episodes: list[dict] = []
        
        urls_to_try = [
            f"{self.domain}/series/{mid}/",
            f"{self.domain}/{mid}/",
        ]
        
        html = ""
        for u in urls_to_try:
            try:
                resp = self._request("GET", u)
                if resp.status_code == 200:
                    html = response_text(resp)
                    break
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        if not html:
            try:
                search_cards = self.search_manga(mid)
                if search_cards:
                    real_slug = str(search_cards[0].get("id") or "")
                    wanted = {t for t in re.split(r"[-_]+", mid.lower()) if len(t) > 1}
                    found = f"{search_cards[0].get('title', '')} {real_slug}".lower()
                    if real_slug and (real_slug == mid or (wanted and any(t in found for t in wanted))):
                        resp = self._request("GET", f"{self.domain}/series/{real_slug}/")
                        if resp.status_code == 200:
                            html = response_text(resp)
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        if html:
            try:
                ep_links = _EP_LINK_RE.findall(html)
                seen: set[str] = set()
                for href, ep_major, ep_minor in ep_links:
                    if any(
                        bad in href.lower()
                        for bad in ['/feed/', '/wp-json/', 'embed?url=', 'facebook', 'twitter', 'whatsapp']
                    ):
                        continue
                    slug_match = re.search(r'/([^/?#]*episode[-/]?\d+[^/?#]*)/?', href, re.I)
                    slug = slug_match.group(1) if slug_match else href.rstrip("/").split("/")[-1]
                    if not slug or "episode" not in slug.lower() or slug in seen:
                        continue
                    seen.add(slug)
                    number = f"{ep_major}.{ep_minor}" if ep_minor else ep_major
                    url = href if href.startswith("http") else self._full_url(href)
                    episodes.append({
                        "id": slug,
                        "name": f"Episode {number}",
                        "url": url,
                    })

                def _sort_num(e):
                    m = _CHAPTER_NUM_RE.search(e["name"])
                    try:
                        return float(m.group(1)) if m else 0.0
                    except ValueError:
                        return 0.0

                episodes.sort(key=_sort_num, reverse=True)
            except Exception:
                pass

        if not episodes:
            return self._unavailable_episodes("Miruro did not provide playable episode metadata.")

        return episodes

    def _megavid_source_api(self, embed_url: str) -> str:
        raw = (embed_url or "").strip()
        base = raw.split("?")[0].split("#")[0].rstrip("/")
        api = base if base.endswith("/source") else f"{base}/source"
        return api if self._is_safe_external_url(api) else ""

    def _megavid_tracks(self, payload: dict) -> list[dict]:
        tracks = payload.get("tracks") or []
        subtitles: list[dict] = []
        if not isinstance(tracks, list):
            return subtitles
        for track in tracks:
            if not isinstance(track, dict):
                continue
            file_url = str(track.get("file") or "").strip()
            if not file_url or not self._is_safe_external_url(file_url):
                continue
            label = str(track.get("label") or "English").strip() or "English"
            subtitles.append({"url": file_url, "lang": label})
        return subtitles

    def _megavid_provider_sources(self, embed_url: str) -> tuple[str, list[dict], str]:
        # Default /source often points at an unroutable megavid host. Other axsv
        # providers on the same API return a reachable playlist.
        raw = (embed_url or "").strip()
        api = self._megavid_source_api(raw)
        if not api:
            return "", [], ""
        headers = {"Referer": raw, "Accept": "application/json, text/plain, */*"}
        try:
            response = self._request("GET", api, headers=headers)
            payload = json.loads(response_text(response))
        except CloudflareBlockedError:
            raise
        except Exception:
            return "", [], ""
        if not isinstance(payload, dict):
            return "", [], ""

        provider_ids: list[str] = []
        providers = payload.get("providers")
        if isinstance(providers, list):
            for item in providers:
                if not isinstance(item, dict):
                    continue
                provider_id = str(item.get("id") or "").strip()
                if provider_id and re.fullmatch(r"[A-Za-z0-9_-]{1,24}", provider_id):
                    provider_ids.append(provider_id)

        attempts: list[tuple[str, dict | None]] = [("", payload)]
        attempts.extend((provider_id, None) for provider_id in provider_ids)
        for provider_id, known in attempts:
            data = known
            if data is None:
                try:
                    alt = self._request(
                        "GET",
                        f"{api}?axsv={quote_plus(provider_id)}",
                        headers=headers,
                    )
                    data = json.loads(response_text(alt))
                except CloudflareBlockedError:
                    raise
                except Exception:
                    continue
            if not isinstance(data, dict):
                continue
            source = str(data.get("source") or "").strip()
            if not source or not self._is_safe_external_url(source):
                continue
            return source, self._megavid_tracks(data), "https://megavid.buzz/"
        return "", [], ""

    def _direct_media_from_player_html(self, html: str) -> str:
        text = (
            (html or "")
            .replace("\\/", "/")
            .replace("\\u0026", "&")
            .replace("&amp;", "&")
        )
        media = [
            candidate
            for candidate in re.findall(
                r"https?://[^\s\"'<>\\]+?\.(?:m3u8|mp4)(?:\?[^\s\"'<>\\]*)?",
                text,
                re.I,
            )
            if self._is_safe_external_url(candidate)
        ]
        playlists = [
            candidate
            for candidate in media
            if ".m3u8" in candidate.lower().split("?", 1)[0]
        ]
        if playlists:
            return playlists[0]
        playbacks = [
            candidate
            for candidate in re.findall(
                r"https?://[^\s\"'<>\\]*googlevideo\.com/videoplayback[^\s\"'<>\\]*",
                text,
                re.I,
            )
            if self._is_safe_external_url(candidate)
        ]
        for candidate in playbacks:
            lowered = candidate.lower()
            if "mime=video" in lowered or "mime%3dvideo" in lowered:
                return candidate
        if playbacks:
            return playbacks[0]
        return media[0] if media else ""

    _ANIHOSHI_TRACK_RE = re.compile(
        r'"label"\s*:\s*"([^"]+)"\s*,\s*"url"\s*:\s*"(https?://[^"]+)"', re.I)

    def _anihoshi_subtitles(self, embed_url: str, emb_text: str, referer: str) -> list[dict]:
        """Best-effort caption tracks for AniHoshi embeds (never raises)."""
        tracks: list[dict] = []
        base = (embed_url or "").strip().rstrip("/")
        if base and "/" in base and self._is_safe_external_url(base):
            api = base.rsplit("/", 1)[0] + "/source.json"
            if self._is_safe_external_url(api):
                try:
                    payload = json.loads(response_text(
                        self._request("GET", api, headers={"Referer": referer or embed_url})))
                except Exception:
                    payload = {}
                items = payload.get("subtitles") if isinstance(payload, dict) else None
                if isinstance(items, list):
                    for item in items:
                        if not isinstance(item, dict):
                            continue
                        file_url = str(item.get("url") or "").strip()
                        if not file_url or not self._is_safe_external_url(file_url):
                            continue
                        label = str(item.get("label") or "English").strip() or "English"
                        tracks.append({
                            "url": file_url,
                            "lang": label[:32],
                            "label": label[:64],
                            "default": bool(item.get("default")),
                        })
                    if tracks:
                        return tracks
        text = (emb_text or "").replace("\\/", "/").replace("\\u0026", "&").replace("&amp;", "&")
        seen: set[str] = set()
        for label, file_url in self._ANIHOSHI_TRACK_RE.findall(text):
            file_url = file_url.strip()
            if not file_url or file_url in seen or not self._is_safe_external_url(file_url):
                continue
            if not file_url.lower().split("?", 1)[0].endswith((".vtt", ".srt")):
                continue
            seen.add(file_url)
            clean_label = (label or "English").strip() or "English"
            tracks.append({"url": file_url, "lang": clean_label[:32],
                           "label": clean_label[:64], "default": len(tracks) == 0})
        return tracks

    def _resolve_megaplay_direct(self, embed_url: str) -> tuple[str, list[dict], str]:
        if "megavid" in (embed_url or "").lower():
            res = resolve_megavid_stream(embed_url, session=self.session, timeout=self.TIMEOUT)
        else:
            res = resolve_megaplay_stream(embed_url, session=self.session, timeout=self.TIMEOUT)
        s_url = str(res.get("stream_url") or "")
        subs = list(res.get("subtitles") or [])
        ref = str(res.get("stream_referer") or "")
        if s_url:
            return s_url, subs, ref
        if "megavid" in (embed_url or "").lower():
            return self._megavid_provider_sources(embed_url)
        return "", [], ""

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        cid = (chapter_id or "").strip().strip("/")
        url = self._full_url(cid + "/") if not cid.startswith("http") else cid
        if not self._is_safe_series_page_url(url):
            return self._unavailable_playback("Miruro rejected an invalid episode page URL.")
        stream_url = ""
        embed_url = ""
        stream_referer = ""
        subtitles = []
        
        try:
            html = self._get_text(url)
            tags = re.findall(r"<iframe\b[^>]*>", html, re.I)
            fallback = ""
            for tag in tags:
                src = re.search(r'(?:src|data-src|data-lazy-src)=["\']([^"\']+)["\']', tag, re.I)
                if not src:
                    continue
                candidate = src.group(1).strip()
                if candidate.startswith("//"):
                    candidate = "https:" + candidate
                elif not candidate.startswith(("http://", "https://")):
                    candidate = self._full_url(candidate)
                if not self._is_safe_external_url(candidate):
                    continue
                if not fallback:
                    fallback = candidate
                if re.search(
                    r"\ballowfullscreen\b|\ballow\s*=\s*[\"'][^\"']*\bfullscreen\b"
                    r"|\b(?:id|class)\s*=\s*[\"'][^\"']*(?:player|video|embed)",
                    tag,
                    re.I,
                ):
                    embed_url = candidate
                    break
            else:
                embed_url = fallback

            if embed_url:
                
                target_url = embed_url
                if "player" in target_url or "dramastream" in target_url:
                    parsed_target = urlparse(target_url)
                    qs = parse_qs(parsed_target.query)
                    extracted = None
                    for param in ("url", "source", "file", "src", "link"):
                        if param in qs and qs[param]:
                            candidate_param = qs[param][0].strip()
                            if candidate_param.startswith("//"):
                                candidate_param = "https:" + candidate_param
                            if candidate_param.startswith(("http://", "https://")):
                                extracted = candidate_param
                                break
                    if extracted:
                        target_url = extracted
                    else:
                        try:
                            p_resp = self._request("GET", target_url, headers={"Referer": url})
                            p_html = response_text(p_resp)
                            inner_iframes = re.findall(
                                r'<iframe[^>]+(?:src|data-src|data-lazy-src)=["\']([^"\']+)["\']', p_html, re.I
                            )
                            if inner_iframes:
                                target_url = inner_iframes[0].strip()
                                if target_url.startswith("//"):
                                    target_url = "https:" + target_url
                                elif not target_url.startswith(("http://", "https://")):
                                    target_url = self._full_url(target_url)
                        except CloudflareBlockedError:
                            raise
                        except Exception:
                            pass

                target_url = unquote(target_url)
                if not self._is_safe_external_url(target_url):
                    return self._unavailable_playback("Miruro rejected an unsafe player source.")

                embed_url = target_url

                if any(x in target_url.lower() for x in ("megaplay", "vidwish", "1anime", "megavid")):
                    s_url, subs, s_ref = self._resolve_megaplay_direct(target_url)
                    if s_url:
                        stream_url = s_url
                        subtitles = subs
                        if s_ref:
                            stream_referer = s_ref

                if not stream_url:
                    try:
                        emb_resp = self._request("GET", embed_url, headers={"Referer": url})
                        emb_text = response_text(emb_resp)
                        direct_media = self._direct_media_from_player_html(emb_text)
                        if direct_media:
                            stream_url = direct_media
                            if not stream_referer:
                                stream_referer = embed_url
                        if "anihoshi" in (embed_url or "").lower() and not subtitles:
                            subtitles = self._anihoshi_subtitles(embed_url, emb_text, url)
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        pass

                if not stream_url and embed_url:
                    try:
                        try:
                            from scrapers.consumet_helper import ConsumetHelper
                        except ImportError:
                            from backend.scrapers.consumet_helper import ConsumetHelper
                        c_res = ConsumetHelper().resolve_embed(embed_url)
                        candidate_stream = c_res.get("stream_url") or ""
                        if self._is_safe_external_url(candidate_stream):
                            stream_url = candidate_stream
                            subtitles = [
                                subtitle
                                for subtitle in c_res.get("subtitles", [])
                                if isinstance(subtitle, dict)
                                and self._is_safe_external_url(str(subtitle.get("url") or ""))
                            ]
                            raw_headers = c_res.get("headers")
                            if isinstance(raw_headers, dict):
                                for header_key in ("Referer", "referer", "Origin", "origin"):
                                    header_value = raw_headers.get(header_key)
                                    if self._is_safe_external_url(header_value):
                                        stream_referer = str(header_value).strip()
                                        break
                    except Exception:
                        pass
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        if not stream_url and not embed_url:
            return self._unavailable_playback("Miruro did not provide a safe playable source for this episode.")

        return {
            "streamUrl": stream_url,
            "embedUrl": embed_url,
            "streamReferer": stream_referer or embed_url or url,
            "streamPageUrl": url,
            "hasSubtitles": bool(subtitles),
            "subtitles": subtitles
        }


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._get_soup(f"{self.domain}/series/{slug}/"), offset=offset, limit=limit)
