
from __future__ import annotations

import base64
import binascii
import hashlib
import re
from urllib.parse import quote_plus, urljoin, urlparse

from .cache import cached
from ._anime import (
    clean_text,
    parse_mirror_select_options,
    safe_external_url,
    unavailable_episodes,
)
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import is_ssrf_blocked_url, make_soup, response_text, upgrade_cover_url
from ._megaplay import resolve_megaplay_stream, resolve_megavid_stream

_SEARCH_TERM_RE = re.compile(r"[a-z0-9]+")
_SERIES_HREF_RE = re.compile(r"/series/([^/]+)/?", re.I)
_EP_SHORT_RE = re.compile(r"ep-\d+")
_EPISODE_NUM_RE = re.compile(r"episode[-\s]?(\d+)", re.I)
_EPISODE_SPACE_NUM_RE = re.compile(r"episode\s*(\d+)", re.I)
_EPISODE_SLASH_NUM_RE = re.compile(r"episode[-/]?(\d+)", re.I)
_EP_NAME_NUM_RE = re.compile(r"\bep[-\s]?(\d+)", re.I)
_EP_ID_NUM_RE = re.compile(r"\bep[-/]?(\d+)", re.I)
_TRAILING_NUM_RE = re.compile(r"(\d+)")
_RAW_WORD_RE = re.compile(r"\braw\b")
_DIRECT_MEDIA_RES = tuple(
    re.compile(pat, re.I)
    for pat in (
        r'https?://[^\s"\'<>\\]+?\.m3u8[^\s"\'<>\\]*',
        r'https?://[^\s"\'<>\\]+?\.mp4[^\s"\'<>\\]*',
        r'https?://[^\s"\'<>\\]+?\.webm[^\s"\'<>\\]*',
        r'["\']file["\']\s*:\s*["\'](https?://[^"\']+)["\']',
        r'["\']source["\']\s*:\s*["\'](https?://[^"\']+)["\']',
        r'["\']src["\']\s*:\s*["\'](https?://[^"\']+\.(?:m3u8|mp4)[^"\']*)["\']',
    )
)
_EMBED_RES = tuple(
    re.compile(pat, re.I)
    for pat in (
        r'<iframe[^>]+src=["\'](https?://[^"\']+)["\']',
        r'data-src=["\'](https?://[^"\']+)["\']',
        r'data-lazy-src=["\'](https?://[^"\']+)["\']',
        r'data-video=["\'](https?://[^"\']+)["\']',
        r'data-embed=["\'](https?://[^"\']+)["\']',
        r'data-url=["\'](https?://[^"\']+)["\']',
        r'["\']file["\']\s*:\s*["\'](https?://[^"\']+\.m3u8[^"\']*)["\']',
        r'["\']source["\']\s*:\s*["\'](https?://[^"\']+)["\']',
    )
)


class NineAnimeMe:
    SITE_TAG = "nineanimeme"
    BASE_URL = "https://9anime.me.uk"
    TIMEOUT = 15
    _SEARCH_STOP_WORDS = frozenset({
        "a", "an", "and", "at", "be", "by", "for", "from", "in", "no",
        "of", "on", "or", "the", "to", "with",
    })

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
            s.headers.setdefault(
                "Accept",
                "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
            )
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
        merged = {
            "Referer": f"{self.domain}/",
            "Accept-Language": "en-US,en;q=0.9",
        }
        merged.update(headers)
        kwargs["headers"] = merged
        kwargs.setdefault("timeout", self.TIMEOUT)
        sessions = (
            [self.cf_session, self.session]
            if self.cf_session and self.cf_session is not self.session
            else [self.session]
        )
        return request_with_fallback(sessions, method, url, **kwargs)

    def _get_soup(self, path_or_url: str):
        resp = self._request("GET", path_or_url)
        resp.raise_for_status()
        return make_soup(response_text(resp))

    def _get_html(self, path_or_url: str) -> str:
        resp = self._request("GET", path_or_url)
        resp.raise_for_status()
        return response_text(resp)

    @staticmethod
    def _unavailable_episodes(reason: str) -> dict:
        return unavailable_episodes(reason)

    @staticmethod
    def _clean(text: str | None) -> str:
        return clean_text(text)

    @classmethod
    def _search_terms(cls, query: str) -> list[str]:
        raw = [term for term in _SEARCH_TERM_RE.findall((query or "").lower()) if len(term) > 1]
        meaningful = [term for term in raw if term not in cls._SEARCH_STOP_WORDS]
        return meaningful or raw

    @staticmethod
    def _search_match_count(card: dict, terms: list[str]) -> int:
        haystack = f"{card.get('title', '')} {card.get('id', '')}".lower()
        words = set(_SEARCH_TERM_RE.findall(haystack))
        return sum(term in words for term in terms)

    @staticmethod
    def _series_id_from_href(href: str) -> str:
        m = _SERIES_HREF_RE.search(href or "")
        return m.group(1).strip() if m else ""

    @staticmethod
    def _episode_id_from_href(href: str) -> str:
        href = (href or "").strip()
        if not href:
            return ""
        path = urlparse(href).path if "://" in href else href
        path = path.strip("/")
        if path and "series/" not in path.lower():
            return path.split("/")[-1] if "/" in path else path
        return path

    @staticmethod
    def _looks_raw(text: str) -> bool:
        t = (text or "").lower()
        return bool(_RAW_WORD_RE.search(t)) and "sub" not in t

    @staticmethod
    def _looks_english_sub(text: str) -> bool:
        t = (text or "").lower()
        return "subbed" in t or "english sub" in t or "eng sub" in t

    def _is_first_party_url(self, href: str) -> bool:
        value = (href or "").strip()
        if not value:
            return False
        if value.startswith(("/", "./", "../")) and not value.startswith("//"):
            return True
        source_origin = self.domain.rstrip("/").lower()
        lowered = value.lower()
        if lowered == source_origin or lowered.startswith(source_origin + "/"):
            return True

        parsed = urlparse(value)
        if parsed.username or parsed.password:
            return False
        if parsed.scheme and parsed.scheme.lower() not in {"http", "https"}:
            return False
        host = (parsed.hostname or "").rstrip(".").lower()
        if not host:
            return True
        source_host = (urlparse(self.domain).hostname or "").rstrip(".").lower()
        if not source_host:
            return False
        canonical_host = source_host[4:] if source_host.startswith("www.") else source_host
        return host in {canonical_host, f"www.{canonical_host}"}

    @staticmethod
    def _is_public_http_url(value: str) -> bool:
        return bool(safe_external_url(value, is_blocked=is_ssrf_blocked_url))

    @staticmethod
    def _episode_list_roots(soup) -> list:
        candidates: list = []
        seen: set[int] = set()

        def is_ancestor(ancestor, node) -> bool:
            return any(parent is ancestor for parent in getattr(node, "parents", ()))

        for box in soup.select(
            "#episode_list, .eplister, .episodes-list, .episode-list,"
            " ul.episodes, .bixbox.bxcl"
        ):
            identity = id(box)
            if identity in seen:
                continue
            seen.add(identity)
            candidates.append(box)

        return [
            box
            for box in candidates
            if not any(other is not box and is_ancestor(box, other) for other in candidates)
        ]

    def _extract_card(self, node) -> dict | None:
        if node is None:
            return None
        link = node if getattr(node, "name", None) == "a" else node.select_one("a[href*='/series/']")
        if link is None:
            for a in node.select("a[href]") if hasattr(node, "select") else []:
                href = a.get("href") or ""
                if "/series/" in href:
                    link = a
                    break
        if link is None:
            return None
        href = link.get("href") or ""
        series_id = self._series_id_from_href(href)
        if not series_id:
            return None

        title = self._clean(link.get("title") or link.get_text())
        if not title:
            h = node.select_one("h2, h3, .tt, .title, .entry-title") if hasattr(node, "select_one") else None
            title = self._clean(h.get_text() if h else "")
        if not title:
            title = series_id.replace("-", " ").title()

        low_id = series_id.lower()
        low_title = title.lower()

        if any(bad in low_id for bad in ["list-mode", "type=", "?type", "dmca", "contact", "az-list", "request"]):
            return None
        if low_title in {
            "movies", "text mode", "list mode", "dmca", "contact", "contact us",
            "az list", "search", "genres", "types",
        }:
            return None

        img = None
        if hasattr(node, "select_one"):
            img = node.select_one("img")
        image = ""
        if img is not None:
            image = (
                img.get("data-src")
                or img.get("data-lazy-src")
                or img.get("src")
                or ""
            ).strip()
            if image.startswith("data:"):
                image = (img.get("data-src") or "").strip()

        card_text = self._clean(node.get_text() if hasattr(node, 'get_text') else '')
        latest_ep = ""
        ep_m = re.search(r'\b(?:Episode|Ep)\.?\s*(\d+)\b', f"{title} {card_text}", re.I)
        if ep_m:
            latest_ep = f"Episode {ep_m.group(1)}"

        clean_title = re.sub(r'\s+(?:Episode|Ep)\s*\d+.*$', '', title, flags=re.I).strip()
        if clean_title:
            title = clean_title

        return {
            "id": series_id,
            "title": title,
            "image": self._upgrade_image_url(image),
            "latestChapter": latest_ep,
        }

    def _cards_from_soup(self, soup, limit: int = 48) -> list[dict]:
        seen: set[str] = set()
        cards: list[dict] = []
        for a in soup.select("a[href*='/series/']"):
            href = a.get("href") or ""
            sid = self._series_id_from_href(href)
            if not sid or sid in seen:
                continue
            parent = a
            for _ in range(4):
                if parent is None:
                    break
                parent = getattr(parent, "parent", None)
                if parent is None:
                    break
                classes = " ".join(parent.get("class") or [])
                if any(k in classes for k in ("bs", "bsx", "card", "item", "series", "post", "anime")):
                    break
            node = parent if parent is not None else a
            card = self._extract_card(node) or self._extract_card(a)
            if not card:
                continue
            if card["id"] in seen:
                continue
            seen.add(card["id"])
            cards.append(card)
            if len(cards) >= limit:
                break
        return cards

    @cached("nineanimeme_home_v1", ttl_seconds=1800)
    def get_home_page_sections(self):
        updated: list[dict] = []
        popular: list[dict] = []
        try:
            soup = self._get_soup(f"{self.domain}/series/?status=&type=&order=update")
            updated = self._cards_from_soup(soup, limit=48)
        except CloudflareBlockedError:
            raise
        except Exception:
            try:
                soup = self._get_soup(f"{self.domain}/")
                updated = self._cards_from_soup(soup, limit=36)
            except CloudflareBlockedError:
                raise
            except Exception:
                updated = []

        try:
            soup_pop = self._get_soup(f"{self.domain}/series/?status=&type=&order=popular")
            popular = self._cards_from_soup(soup_pop, limit=24)
        except CloudflareBlockedError:
            if not updated:
                raise
            popular = []
        except Exception:
            popular = []
        return {"updated": updated, "popular": popular}

    @cached("nineanimeme_latest_batch_v1", ttl_seconds=180)
    def get_latest_batch(self, offset=0, limit=30):
        try:
            safe_offset = max(0, int(offset or 0))
        except (TypeError, ValueError):
            safe_offset = 0
        try:
            safe_limit = max(1, min(int(limit or 30), 48))
        except (TypeError, ValueError):
            safe_limit = 30
        upstream_page_size = 48
        upstream_page = (safe_offset // upstream_page_size) + 1
        page_offset = safe_offset % upstream_page_size

        try:
            url = f"{self.domain}/series/?status=&type=&order=update&page={upstream_page}"
            cards = self._cards_from_soup(self._get_soup(url), limit=upstream_page_size)
        except CloudflareBlockedError:
            raise
        except Exception:
            cards = []

        deduped = []
        seen = set()
        for card in cards:
            card_id = str(card.get("id") or "").strip()
            if not card_id or card_id in seen:
                continue
            seen.add(card_id)
            deduped.append(card)
        cards = deduped
        batch = cards[page_offset:page_offset + safe_limit]
        next_offset = safe_offset + len(batch)
        has_more = (page_offset + len(batch) < len(cards)) or len(cards) >= upstream_page_size
        return {"cards": batch, "hasMore": has_more, "nextOffset": next_offset}

    def search_manga(self, query: str):
        q = (query or "").strip()
        if not q:
            return []
        try:
            soup = self._get_soup(f"{self.domain}/?s={quote_plus(q)}")
            root = soup.select_one("#content, .search-content, main, .postbody, #main") or soup
            cards = self._cards_from_soup(root, limit=40)
            tokens = self._search_terms(q)

            def rank(c: dict) -> tuple:
                t = f"{c.get('title','')} {c.get('id','')}".lower()
                miss = len(tokens) - self._search_match_count(c, tokens)
                raw = 1 if self._looks_raw(t) else 0
                dub_only = 1 if re.search(r"\bdub\b", t) and "sub" not in t else 0
                uncensored = 1 if "uncensored" in t else 0
                return (miss, raw, uncensored, dub_only, c.get("title") or "")

            cards.sort(key=rank)
            if tokens:
                filtered = [
                    c
                    for c in cards
                    if self._search_match_count(c, tokens) > 0
                ]
                cards = filtered
            return cards
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def get_manga_details(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        if not mid:
            return {"id": "", "title": "", "description": "", "image": ""}
        url = f"{self.domain}/series/{mid}/"
        try:
            soup = self._get_soup(url)
            title_el = soup.select_one("h1.entry-title, h1, .entry-title")
            title = self._clean(title_el.get_text() if title_el else mid.replace("-", " ").title())
            description = self._extract_series_synopsis(soup)
            image = self._extract_series_cover(soup)
            if not image or self._looks_like_logo_url(image):
                og = soup.select_one("meta[property='og:image'], meta[name='og:image'], meta[property='twitter:image']")
                if og is not None:
                    og_url = (og.get("content") or "").strip()
                    if og_url and not self._looks_like_logo_url(og_url):
                        image = og_url
            image = self._upgrade_image_url(image)

            genres = self._extract_genres(soup)
            if genres:
                tag_text = ", ".join(genres)
                if description:
                    description = f"{description}\n\nGenres: {tag_text}"
                else:
                    description = f"Genres: {tag_text}"

            return {
                "id": mid,
                "title": title,
                "description": description,
                "image": image,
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

    def get_chapters(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        if not mid:
            return self._unavailable_episodes("NineAnime rejected an invalid series id.")
        url = f"{self.domain}/series/{mid}/"
        mid_core = re.sub(
            r"^(hd-|ep-|video-|enjoy-hd-|replay-hd-|bft-)+",
            "",
            mid,
            flags=re.I,
        ).strip("-")
        try:
            soup = self._get_soup(url)
            episodes: list[dict] = []
            seen: set[str] = set()

            roots = self._episode_list_roots(soup)
            has_dedicated_roots = bool(roots)
            if not roots:
                roots = [soup]

            for root in roots:
                for a in root.find_all("a", href=True):
                    href = (a.get("href") or "").strip()
                    if not href:
                        continue
                    low = href.lower()
                    if not self._is_first_party_url(href):
                        continue
                    if "/series/" in low:
                        continue
                    if "episode" not in low and not _EP_SHORT_RE.search(low):
                        continue

                    text = self._clean(a.get_text() or a.get("title") or "")
                    blob = f"{href} {text}".lower()
                    if self._looks_raw(blob):
                        continue

                    eid = self._episode_id_from_href(href)
                    if not eid or eid in seen:
                        continue
                    if "episode" not in eid.lower() and not re.search(r"ep-?\d+", eid.lower()):
                        continue

                    if not has_dedicated_roots:
                        eid_l = eid.lower()
                        mid_l = mid.lower()
                        core_l = mid_core.lower()
                        if mid_l not in eid_l and core_l and core_l not in eid_l:
                            tokens = [t for t in re.split(r"[-_]+", core_l) if len(t) > 2][:4]
                            if tokens and not all(t in eid_l or t in blob for t in tokens[:2]):
                                continue

                    seen.add(eid)
                    num_m = _EPISODE_NUM_RE.search(eid) or _EPISODE_NUM_RE.search(text)
                    num = num_m.group(1) if num_m else ""
                    if num:
                        name = f"Episode {num}"
                    else:
                        name = text or eid.replace("-", " ").title()
                    if self._looks_english_sub(blob):
                        name = f"{name} - EN Sub"
                    elif re.search(r"\bdub\b", blob):
                        name = f"{name} - Dub"
                    episodes.append({"id": eid, "name": name})

            if not episodes:
                return self._unavailable_episodes("NineAnime did not provide playable episode metadata.")

            def ep_key(item: dict):
                name = item.get("name") or ""
                eid = item.get("id") or ""
                m = (
                    _EPISODE_SPACE_NUM_RE.search(name)
                    or _EPISODE_SLASH_NUM_RE.search(eid)
                    or _EP_NAME_NUM_RE.search(name)
                    or _EP_ID_NUM_RE.search(eid)
                    or _TRAILING_NUM_RE.search(eid)
                )
                return int(m.group(1)) if m else 0

            episodes.sort(key=ep_key, reverse=True)
            return episodes
        except CloudflareBlockedError:
            raise
        except Exception:
            return self._unavailable_episodes("NineAnime episode data could not be loaded.")

    @staticmethod
    def _strip_dub_suffix(slug: str) -> str:
        return re.sub(r"(?:^|-)dub(?:bed)?$", "", str(slug or "").strip().lower(), flags=re.I).strip("-")

    @classmethod
    def _same_prefixed_series(cls, first_slug: str, second_slug: str) -> bool:
        a = cls._strip_dub_suffix(first_slug)
        b = cls._strip_dub_suffix(second_slug)
        if not a or not b:
            return False
        if a == b:
            return True
        if re.fullmatch(rf"[a-z0-9]{{2,5}}-{re.escape(a)}", b):
            return True
        if re.fullmatch(rf"[a-z0-9]{{2,5}}-{re.escape(b)}", a):
            return True
        return False

    def _sibling_variant_episodes(self, mid: str, *, want_dub: bool) -> list[dict]:
        """Find Dub or Sub sibling episodes when the counterpart series uses a prefixed slug."""
        base_slug = self._strip_dub_suffix(mid)
        if not base_slug:
            return []
        unprefixed = re.sub(r"^[a-z0-9]{2,5}-", "", base_slug)
        if want_dub:
            direct_candidates = [f"{mid}-dub", f"{base_slug}-dub", f"{base_slug}-dubbed"]
        else:
            direct_candidates = [base_slug, unprefixed]
        tried: set[str] = {mid.lower()}
        for cand in direct_candidates:
            cand_clean = cand.strip().strip("/")
            if not cand_clean or cand_clean.lower() in tried:
                continue
            tried.add(cand_clean.lower())
            try:
                eps = self.get_chapters(cand_clean)
                if isinstance(eps, list) and eps:
                    return [dict(ep) for ep in eps]
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        # Some 9anime dub/sub entries carry random prefixes like `mjku-solo-leveling-dub`.
        query_slug = base_slug if want_dub else (unprefixed or base_slug)
        query = re.sub(r"-+", " ", query_slug).strip()
        if not query or len(query) < 3:
            return []
        try:
            cards = self.search_manga(query)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []
        for card in cards or []:
            cand_id = str(card.get("id") or "").strip().strip("/")
            if not cand_id or cand_id.lower() in tried:
                continue
            is_dub_card = bool(re.search(r"-dub(?:bed)?$", cand_id, re.I))
            if is_dub_card != want_dub:
                continue
            if not self._same_prefixed_series(base_slug, cand_id):
                continue
            tried.add(cand_id.lower())
            try:
                eps = self.get_chapters(cand_id)
                if isinstance(eps, list) and eps:
                    return [dict(ep) for ep in eps]
            except CloudflareBlockedError:
                raise
            except Exception:
                pass
        return []

    def get_episode_variants(self, manga_id: str):
        mid = (manga_id or "").strip().strip("/")
        if not mid:
            return {"_error": {"type": "EpisodesUnavailable", "message": "NineAnime rejected an invalid series id."}}

        episodes = self.get_chapters(mid)
        if isinstance(episodes, dict) and "_error" in episodes:
            return episodes
        if not isinstance(episodes, list) or not episodes:
            return {"_error": {
                "type": "EpisodesUnavailable",
                "message": "NineAnime did not provide playable episode metadata.",
            }}

        sub_eps: list[dict] = []
        dub_eps: list[dict] = []
        neutral_eps: list[dict] = []

        for ep in episodes:
            name = ep.get("name") or ""
            eid = ep.get("id") or ""
            blob = f"{name} {eid}".lower()
            if "- dub" in blob or re.search(r"\bdub\b", blob):
                dub_eps.append(dict(ep))
            elif self._looks_english_sub(blob) or re.search(r"\bsub\b", blob):
                sub_eps.append(dict(ep))
            else:
                neutral_eps.append(dict(ep))

        is_dub_series = bool(re.search(r"-dub(?:bed)?$", mid, re.I))
        if not dub_eps and not is_dub_series:
            dub_eps = self._sibling_variant_episodes(mid, want_dub=True)

        if not sub_eps and is_dub_series:
            sub_eps = self._sibling_variant_episodes(mid, want_dub=False)

        if not sub_eps and dub_eps and neutral_eps:
            sub_eps = neutral_eps
            neutral_eps = []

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
        if neutral_eps:
            variants.append({
                "id": "default",
                "label": "Default",
                "episodes": neutral_eps,
            })

        if not variants:
            variants.append({
                "id": "default",
                "label": "Default",
                "episodes": [dict(ep) for ep in episodes],
            })

        is_dub_pref = mid.lower().endswith("-dub") or (not sub_eps and bool(dub_eps))
        default_variant = "dub" if is_dub_pref and dub_eps else "sub"
        if not any(v["id"] == default_variant for v in variants):
            default_variant = variants[0]["id"]

        return {
            "defaultVariant": default_variant,
            "variants": variants,
            "servers": self._episode_player_servers(episodes[0].get("id", "")) if episodes else [],
        }

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        mid = (manga_id or "").strip().strip("/")
        eid = (chapter_id or "").strip().strip("/")
        eid, preferred_server_id = self._episode_server_reference(eid)
        if eid and not self._is_first_party_url(eid):
            return {
                "id": eid,
                "mangaId": mid,
                "chapterId": eid,
                "pages": [],
                "mediaKind": "video",
                "streamPageUrl": "",
                "embedUrl": "",
                "streamUrl": "",
                "streamReferer": "",
                "hasSubtitles": False,
                "subtitleLanguage": "",
                "subtitleTracks": [],
            }
        page_url = self._full_url(eid)
        if eid and "://" not in eid:
            page_url = f"{self.domain}/{eid.strip('/')}/"

        embed_url = None
        stream_url = None
        inner_embed = ""
        subtitle_tracks: list[dict] = []
        selected_player_unavailable = False
        stream_referer = page_url
        has_subs = self._looks_english_sub(page_url) or self._looks_english_sub(eid)
        sub_lang = "en" if has_subs else None

        try:
            html = self._get_html(page_url)
            if self._looks_raw(page_url):
                has_subs = False
                sub_lang = None
            elif "english-subbed" in page_url.lower() or "subbed" in page_url.lower():
                has_subs = True
                sub_lang = "en"

            embed_url = self._extract_embed(html, preferred_server_id)
            if embed_url:
                try:
                    embed_html = self._get_html_with_referer(embed_url, page_url)
                    if self._is_unavailable_player_html(embed_html):
                        selected_player_unavailable = True
                    else:
                        inner_embed = self._extract_embed(embed_html)
                        if inner_embed and inner_embed != embed_url and "http" in inner_embed:
                            parent_embed = embed_url
                            try:
                                inner_html = self._get_html_with_referer(inner_embed, parent_embed)
                                if self._is_unavailable_player_html(inner_html):
                                    selected_player_unavailable = True
                                else:
                                    stream_url = self._extract_direct_media(inner_html)
                                    if stream_url:
                                        stream_referer = inner_embed
                            except CloudflareBlockedError:
                                raise
                            except Exception:
                                pass

                        if not stream_url:
                            stream_url = self._extract_direct_media(embed_html)
                            if stream_url:
                                stream_referer = embed_url
                except CloudflareBlockedError:
                    raise
                except Exception:
                    pass
            if not stream_url:
                stream_url = self._extract_direct_media(html)
                if stream_url:
                    stream_referer = page_url

            target_cand = ""
            megaplay_resolver = None
            default_referer = ""
            if embed_url:
                target_cand = inner_embed or embed_url
                cand_low = (target_cand or "").lower()
                if "megavid" in cand_low:
                    megaplay_resolver, default_referer = resolve_megavid_stream, "https://megavid.buzz/"
                elif any(x in cand_low for x in ("megaplay", "vidwish", "1anime")):
                    megaplay_resolver, default_referer = resolve_megaplay_stream, "https://megaplay.buzz/"
            if megaplay_resolver is not None and (not stream_url or not subtitle_tracks):
                try:
                    m_res = megaplay_resolver(target_cand, session=self.session or None, timeout=self.TIMEOUT)
                    m_stream = m_res.get("stream_url") or ""
                    if m_stream and not is_ssrf_blocked_url(m_stream) and not stream_url:
                        stream_url = m_stream
                        stream_referer = m_res.get("stream_referer") or default_referer
                    if m_res.get("subtitles"):
                        subtitle_tracks = m_res["subtitles"]
                        has_subs = True
                        sub_lang = "en"
                except CloudflareBlockedError:
                    # Best-effort subtitle fetch: a challenge here must not kill
                    # an already-resolved direct stream.
                    if not stream_url:
                        raise
                except Exception:
                    pass

            if "english sub" in html.lower() or "english-subbed" in html.lower() or "subbed" in html.lower():
                has_subs = True
                sub_lang = sub_lang or "en"
            if embed_url and ("/sub" in embed_url.lower() or "subtitle" in embed_url.lower()):
                has_subs = True
                sub_lang = sub_lang or "en"
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        if selected_player_unavailable and not stream_url:
            embed_url = None

        return {
            "id": eid,
            "mangaId": mid,
            "chapterId": eid,
            "pages": [],
            "mediaKind": "video",
            "streamPageUrl": page_url,
            "embedUrl": embed_url or "",
            "streamUrl": stream_url or "",
            "streamReferer": stream_referer or page_url,
            "hasSubtitles": bool(has_subs),
            "subtitleLanguage": sub_lang or "",
            "subtitleTracks": subtitle_tracks,
        }

    def _get_html_with_referer(self, path_or_url: str, referer: str) -> str:
        resp = self._request(
            "GET",
            path_or_url,
            headers={"Referer": referer or f"{self.domain}/"},
        )
        resp.raise_for_status()
        return response_text(resp)

    def _extract_direct_media(self, html: str) -> str | None:
        if not html:
            return None
        candidates: list[str] = []

        def add(url: str | None) -> None:
            if not url:
                return
            url = url.strip().replace("\\/", "/").replace("\\u0026", "&")
            if not url.startswith("http"):
                return
            if url not in candidates:
                candidates.append(url)

        for m in re.finditer(
            r'<source[^>]+src=["\'](https?://[^"\']+)["\'][^>]*(?:type=["\']video/[^"\']+["\'])?',
            html,
            flags=re.I,
        ):
            add(m.group(1))
        for m in re.finditer(
            r'<source[^>]+type=["\']video/[^"\']+["\'][^>]+src=["\'](https?://[^"\']+)["\']',
            html,
            flags=re.I,
        ):
            add(m.group(1))
        for m in re.finditer(
            r'<video[^>]+src=["\'](https?://[^"\']+)["\']',
            html,
            flags=re.I,
        ):
            add(m.group(1))

        for m in re.finditer(
            r'VIDEO_TOKEN\s*=\s*["\']([a-f0-9]{16,})["\']',
            html,
            flags=re.I,
        ):
            token = m.group(1)
            add(f"https://my.1anime.site/stream/{token}")
            add(f"https://1anime.site/stream/{token}")

        for m in re.finditer(
            r'https?://(?:my\.)?1anime\.site/stream/([a-f0-9]{16,})',
            html,
            flags=re.I,
        ):
            add(m.group(0))

        for rx in _DIRECT_MEDIA_RES:
            for m in rx.finditer(html):
                add(m.group(1) if m.lastindex else m.group(0))

        def is_plausible_media(url: str) -> bool:
            low = url.lower()
            reject = (
                "gmpg.org", "w3.org/", "schema.org", "facebook.com", "twitter.com",
                "doubleclick", "googlesyndication", "googleapis.com/css",
                ".js", ".css", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg",
                ".woff", ".ttf", "favicon", "plyr.io",
            )
            if any(x in low for x in reject):
                return False
            if any(x in low for x in (".m3u8", ".mp4", ".webm", ".mkv", "/stream/", "/videos/", "/hls/")):
                return True
            if "type=video" in low or "video/" in low:
                return True
            return False

        def score(url: str) -> tuple:
            low = url.lower()
            good = 0
            bad = 0
            if "/stream/" in low and "1anime" in low:
                good += 20
            if "/videos/" in low and ".mp4" in low:
                good += 22
            if ".m3u8" in low:
                good += 10
            if ".mp4" in low:
                good += 8
            if any(k in low for k in ("1080", "fhd", "fullhd", "1920")):
                good += 12
            elif any(k in low for k in ("720", "hd")):
                good += 7
            elif any(k in low for k in ("480", "360", "240")):
                good -= 2
            if "preview" in low or "trailer" in low or "sample" in low:
                bad += 10
            if "ads" in low or "banner" in low:
                bad += 10
            return (bad, -good)

        ranked = sorted((c for c in candidates if is_plausible_media(c)), key=score)
        for candidate in ranked:
            if not self._is_public_http_url(candidate):
                continue
            resolved = self._resolve_stream_redirect(candidate)
            return resolved or candidate
        return None

    @staticmethod
    def _is_unavailable_player_html(html: str) -> bool:
        low = (html or "").lower()
        return (
            "error 410" in low
            or "410 gone" in low
            or "file has been removed" in low
            or "this file was removed" in low
        )

    def _resolve_stream_redirect(self, url: str) -> str | None:
        low = (url or "").lower()
        if "/stream/" not in low:
            return None
        headers = {"Referer": url.rsplit("/stream/", 1)[0] + "/", "Accept": "*/*"}
        try:
            resp = self._request("HEAD", url, headers=headers, allow_redirects=False)
            if resp.status_code in (405, 501):
                try:
                    resp.close()
                except Exception:
                    pass
                resp = self._request("GET", url, headers=headers, allow_redirects=False)
            try:
                loc = resp.headers.get("Location") or ""
                if resp.status_code in (301, 302, 303, 307, 308) and loc.startswith("http"):
                    if any(x in loc.lower() for x in (".mp4", ".m3u8", "/videos/")) and self._is_public_http_url(loc):
                        return loc
                ct = (resp.headers.get("content-type") or "").lower()
                if "video/" in ct:
                    return url
            finally:
                try:
                    resp.close()
                except Exception:
                    pass
        except Exception:
            return None
        return None

    @staticmethod
    def _looks_like_logo_url(url: str) -> bool:
        low = (url or "").lower()
        if not low:
            return True
        if any(k in low for k in (
            "logo", "favicon", "sprite", "wp-includes", "/themes/", "gravatar",
            "9anime.png", "9anime.jpg", "9anime.webp", "9anime-logo", "brand",
        )):
            return True
        if "resize=16" in low or "resize=32" in low or "16x16" in low or "32x32" in low:
            return True
        return False

    @staticmethod
    def _upgrade_image_url(url: str) -> str:
        u = upgrade_cover_url(url)
        if "9anime.me.uk" in u.lower():
            u = re.sub(r"^https?://i\d\.wp\.com/", "https://", u, flags=re.I)
        return u

    def _extract_genres(self, soup) -> list[str]:
        detail = soup.select_one("article .infox, .single-info .infox, .animefull .infox, .infox")
        if detail is None:
            return []

        genres: list[str] = []
        seen: set[str] = set()
        selectors = (
            ".genxed a",
            ".genres a",
            ".mgen a",
            ".genre-info a",
            "span.genre a",
            ".info-content a[href*='genre']",
            "a[href*='/genres/']",
        )
        for sel in selectors:
            for a in detail.select(sel):
                name = self._clean(a.get_text())
                if not name or len(name) > 40:
                    continue
                low = name.lower()
                if low in ("genre", "genres", "more", "view all"):
                    continue
                key = low
                if key in seen:
                    continue
                seen.add(key)
                genres.append(name)
            if genres:
                break
        return genres[:16]

    def _extract_series_synopsis(self, soup) -> str:
        detail = soup.select_one("article .infox, .single-info .infox, .animefull .infox, .infox")
        if detail is None:
            return ""

        for selector in (".series-synops", ".summary", ".synopsis", ".description"):
            for box in detail.select(selector):
                parts = [
                    self._clean(part.get_text())
                    for part in box.select("p")
                    if self._clean(part.get_text())
                ]
                text = "\n\n".join(parts[:4]) if parts else self._clean(box.get_text())
                if self._is_real_synopsis(text):
                    return text

        for entry in detail.select(".entry-content"):
            for child in entry.find_all("p", recursive=False):
                text = self._clean(child.get_text())
                if self._is_real_synopsis(text):
                    return text

        return ""

    @staticmethod
    def _is_real_synopsis(text: str) -> bool:
        value = (text or "").strip()
        if len(value) < 40:
            return False
        low = value.lower()
        is_site_promo = "9anime" in low and (
            "watch full episodes" in low
            or "watch streaming" in low
            or "download" in low
            or "english subbed" in low
            or "eng sub" in low
        )
        return not is_site_promo

    @staticmethod
    def _episode_server_reference(chapter_id: str) -> tuple[str, str]:
        episode_id, separator, fragment = (chapter_id or "").partition("#")
        match = re.fullmatch(r"server=(srv-[a-f0-9]{12})", fragment.strip(), flags=re.I) if separator else None
        return episode_id, match.group(1).lower() if match else ""

    @staticmethod
    def _player_server_id(label: str, host: str) -> str:
        normalized_label = re.sub(r"\s+", " ", label.strip()).lower()
        key = f"{normalized_label}|{host.lower()}"
        return "srv-" + hashlib.sha256(key.encode("utf-8")).hexdigest()[:12]

    def _mirror_options(self, soup) -> list[dict]:
        return [
            {
                "id": self._player_server_id(mirror["label"], mirror["host"]),
                "label": mirror["label"],
                "host": mirror["host"],
                "embed_url": mirror["embed_url"],
            }
            for mirror in parse_mirror_select_options(soup, is_safe_url=self._is_public_http_url)
        ]

    def _episode_player_servers(self, episode_id: str) -> list[dict]:
        episode_id = (episode_id or "").strip().strip("/")
        if not episode_id or not self._is_first_party_url(episode_id):
            return []
        try:
            html = self._get_html(self._full_url(episode_id))
        except CloudflareBlockedError:
            raise
        except Exception:
            return []
        return [
            {"id": mirror["id"], "label": mirror["label"], "host": mirror["host"]}
            for mirror in self._mirror_options(make_soup(html))
        ]

    def _extract_embed(self, html: str, preferred_server_id: str = "") -> str | None:
        if not html:
            return None
        if preferred_server_id:
            for mirror in self._mirror_options(make_soup(html)):
                if mirror["id"] == preferred_server_id:
                    return mirror["embed_url"]
        candidates: list[str] = []
        for rx in _EMBED_RES:
            for m in rx.finditer(html):
                url = m.group(1).strip()
                if url and url not in candidates:
                    candidates.append(url)

        def score(url: str) -> tuple:
            low = url.lower()
            if any(x in low for x in (
                "facebook.com", "twitter.com", "t.me", "whatsapp", "pinterest",
                "doubleclick", "googlesyndication", "pagead", "popads", "exoclick",
                "youtube.com", "youtu.be", "youtube-nocookie.com",
                "vimeo.com", "dailymotion.com", "dai.ly",
            )):
                return (99, 0)
            if "google" in low and "recaptcha" in low:
                return (99, 0)
            bad = 0
            good = 0
            if "/sub" in low or "subtitle" in low or "softsub" in low or "english" in low:
                good += 5
            if any(k in low for k in ("1080", "fhd", "fullhd", "hd-2", "hd2", "server=2", "q=1080")):
                good += 12
            elif any(k in low for k in ("720", "hd-1", "hd1", "q=720")):
                good += 7
            elif any(k in low for k in ("480", "360", "240", "sd", "q=480", "q=360")):
                good -= 3
            if any(k in low for k in (
                "megaplay", "filemoon", "mp4upload", "streamtape", "dood",
                "vidstream", "mcloud", "embed", "player", "stream", "video",
            )):
                good += 4
            if low.endswith(".m3u8") or ".m3u8?" in low:
                good += 8
            if low.endswith(".mp4") or ".mp4?" in low:
                good += 6
            if "9anime.me.uk" in low:
                bad += 2
            if "ads" in low or "banner" in low:
                bad += 8
            return (bad, -good)

        ranked = sorted((c for c in candidates if score(c)[0] < 50), key=score)
        for candidate in ranked:
            if self._is_public_http_url(candidate):
                return candidate
        return None

    def _extract_series_cover(self, soup) -> str:
        candidates: list[str] = []
        for sel in (
            "meta[property='og:image']",
            "meta[name='og:image']",
            "meta[property='twitter:image']",
            "meta[name='twitter:image']",
        ):
            el = soup.select_one(sel)
            if el is not None:
                c = (el.get("content") or "").strip()
                if c:
                    candidates.append(c)

        selectors = (
            ".thumb img",
            ".series-thumb img",
            ".poster img",
            "img.wp-post-image",
            ".main-info img",
            ".infox + .thumb img",
            "article img",
            "img",
        )
        seen: set[str] = set(candidates)
        for sel in selectors:
            for img in soup.select(sel):
                for attr in ("data-src", "data-lazy-src", "data-original", "src"):
                    raw = (img.get(attr) or "").strip()
                    if not raw or raw.startswith("data:"):
                        continue
                    if raw in seen:
                        continue
                    seen.add(raw)
                    candidates.append(raw)

        def score(url: str) -> tuple:
            low = url.lower()
            bad = 0
            if self._looks_like_logo_url(low):
                bad += 10
            if any(k in low for k in ("logo", "favicon", "icon", "sprite", "avatar", "emoji", "badge")):
                bad += 10
            if "9anime" in low and ("logo" in low or "icon" in low or "/themes/" in low):
                bad += 10
            if any(k in low for k in ("wp-includes", "gravatar", "plugins/")):
                bad += 8
            if "resize=16" in low or "resize=32" in low or "16x16" in low or "32x32" in low:
                bad += 6
            if "resize=65" in low or "resize=85" in low:
                bad += 1
            good = 0
            if "wp-content/uploads" in low:
                good += 2
            if any(k in low for k in (".jpg", ".jpeg", ".webp", ".png")):
                good += 1
            return (bad, -good, len(url))

        if not candidates:
            return ""
        candidates.sort(key=score)
        best = candidates[0]
        if score(best)[0] >= 8:
            return ""
        return best

    def download_image(self, url: str) -> dict:
        from ._cf import download_image_with_sessions

        sessions = (
            [self.cf_session, self.session]
            if self.cf_session and self.cf_session is not self.session
            else [self.session]
        )
        return download_image_with_sessions(
            sessions,
            url,
            referer=f"{self.domain}/",
            origin=self.domain,
            timeout=15,
            site_hint=self.SITE_TAG,
        )


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._get_soup(f"{self.domain}/series/{slug}/"), offset=offset, limit=limit)


SCRAPER_CLASS = NineAnimeMe
