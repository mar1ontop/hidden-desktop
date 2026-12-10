from __future__ import annotations

import json
import re
from urllib.parse import quote_plus, urlparse

from ._anime import (
    episode_sort_key,
    safe_external_url,
    unavailable_episodes,
    unavailable_playback,
)
from ._base import BaseHttpScraper
from ._errors import CloudflareBlockedError
from ._http import make_soup, response_text, upgrade_cover_url
from ._megaplay import resolve_megaplay_stream


_SLUG_RE = re.compile(r"^[a-z0-9][a-z0-9-]{0,160}$")
_EPISODE_RE = re.compile(
    r"^(?P<slug>[a-z0-9][a-z0-9-]{0,160})__(?P<num>\d{1,5}(?:\.\d{1,2})?)"
    r"#(?P<audio>sub|dub)(?:\|(?P<server>[a-z][a-z0-9_-]{0,23}))?$",
    re.I,
)
_NUMBER_RE = re.compile(r"\d+(?:\.\d+)?")
_EP_SUFFIX_RE = re.compile(r"/ep-[^/]+$")
_WATCH_SLUG_RE = re.compile(r"/watch/([a-z0-9][a-z0-9-]{0,160})(?:/ep-[^/]+)?/?$", re.I)
_NONALNUM_RUN_RE = re.compile(r"[^a-z0-9]+")


def _server_id(label: str) -> str:
    slug = _NONALNUM_RUN_RE.sub("-", (label or "").lower()).strip("-")[:24]
    if not slug or not slug[0].isalpha():
        slug = ("s-" + slug).strip("-")[:24]
    if not slug or not slug[0].isalpha():
        return ""
    return slug


def _link_id(value: object) -> str:
    raw = str(value or "").strip()
    if not raw or len(raw) > 4096 or raw.startswith(("/", "http:", "https:")):
        return ""
    if any(char in raw for char in " \r\n\t<>\"'\\"):
        return ""
    return raw


class Anikoto(BaseHttpScraper):
    SITE_TAG = "anikoto"
    BASE_URL = "https://anikototv.bz"

    def __init__(self):
        super().__init__()
        self._anime_ids: dict[str, str] = {}
        self._episode_index: dict[str, dict] = {}

    def _page(self, path: str) -> str:
        response = self._get(path, headers={"Referer": f"{self.domain}/"})
        response.raise_for_status()
        return response_text(response)

    def _ajax(self, path: str, params: dict | None = None) -> dict:
        response = self._get(
            path,
            params=params,
            headers={
                "Referer": f"{self.domain}/",
                "X-Requested-With": "XMLHttpRequest",
                "Accept": "application/json, text/javascript, */*; q=0.01",
            },
        )
        response.raise_for_status()
        payload = json.loads(response_text(response))
        if not isinstance(payload, dict) or payload.get("status") not in (200, "200"):
            raise ValueError("anikoto ajax payload was not usable")
        return payload

    @staticmethod
    def _series_slug(manga_id: object) -> str:
        slug = str(manga_id or "").strip().strip("/").lower()
        slug = _EP_SUFFIX_RE.sub("", slug)
        return slug if _SLUG_RE.fullmatch(slug) else ""

    @staticmethod
    def _slug_from_href(href: object) -> str:
        path = urlparse(str(href or "")).path
        match = _WATCH_SLUG_RE.search(path)
        return match.group(1).lower() if match else ""

    def _cards_from_html(self, html: str, limit: int) -> list[dict]:
        soup = make_soup(html or "")
        cards: list[dict] = []
        seen: set[str] = set()
        for anchor in soup.select("a[href*='/watch/']"):
            slug = self._slug_from_href(anchor.get("href"))
            if not slug or slug in seen:
                continue
            item = anchor.find_parent(class_="item")
            title = ""
            image = ""
            if item is not None:
                name = item.select_one("a.name, a.d-title")
                if name is not None:
                    title = self._clean_text(name.get_text(" "))
                img = item.select_one("img")
            else:
                img = anchor.select_one("img")
            if img is not None:
                if not title:
                    title = self._clean_text(img.get("alt"))
                image = self._clean_text(img.get("src") or img.get("data-src"))
            if not title:
                title = self._clean_text(anchor.get_text(" "))
            if not title or title.lower() in {"watch now", "watch"}:
                continue
            latest = ""
            if item is not None:
                status = item.select_one(".ep-status.sub span")
                if status is not None:
                    number = self._clean_text(status.get_text(" "))
                    if _NUMBER_RE.fullmatch(number):
                        latest = f"Episode {number}"
            seen.add(slug)
            cards.append({
                "id": slug,
                "title": title[:180],
                "image": upgrade_cover_url(self._absolutize(image)) if image else "",
                "latestChapter": latest,
            })
            if len(cards) >= limit:
                break
        return cards

    def get_home_page_sections(self):
        try:
            updated = self._cards_from_html(self._page("/home"), 36)
            popular: list[dict] = []
            try:
                widget = self._ajax("/ajax/home/widget/trending", {"page": "1"})
                popular = self._cards_from_html(str(widget.get("result") or ""), 32)
            except CloudflareBlockedError:
                if not updated:
                    raise
            except Exception:
                popular = []
            return {"updated": updated, "popular": popular}
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"updated": [], "popular": []}

    def search_manga(self, query: str):
        text = (query or "").strip()
        if not text:
            return []
        try:
            return self._cards_from_html(self._page(f"/search?keyword={quote_plus(text)}"), 40)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []

    def _anime_id(self, slug: str) -> str:
        cached = self._anime_ids.get(slug)
        if cached:
            return cached
        soup = make_soup(self._page(f"/watch/{slug}"))
        node = soup.select_one(".watch-wrap[data-id]")
        anime_id = str(node.get("data-id") or "").strip() if node is not None else ""
        if not anime_id.isdigit():
            raise ValueError("anikoto series id was missing")
        self._anime_ids[slug] = anime_id
        return anime_id

    def _index(self, slug: str) -> dict:
        cached = self._episode_index.get(slug)
        if cached:
            return cached
        anime_id = self._anime_id(slug)
        payload = self._ajax(f"/ajax/episode/list/{anime_id}")
        soup = make_soup(str(payload.get("result") or ""))
        rows = []
        for node in soup.select("[data-num][data-ids]"):
            number = str(node.get("data-num") or "").strip()
            token = _link_id(node.get("data-ids"))
            if not _NUMBER_RE.fullmatch(number) or not token:
                continue
            rows.append({
                "num": number,
                "token": token,
                "sub": str(node.get("data-sub") or "") == "1",
                "dub": str(node.get("data-dub") or "") == "1",
            })
        if not rows:
            raise ValueError("anikoto episode list was empty")
        index = {"rows": rows}
        self._episode_index[slug] = index
        return index

    def _groups_for(self, token: str) -> dict[str, list[dict]]:
        payload = self._ajax("/ajax/server/list", {"servers": token})
        soup = make_soup(str(payload.get("result") or ""))
        groups = {"sub": [], "dub": []}
        seen = {"sub": set(), "dub": set()}
        for block in soup.select(".type[data-type], [data-type='sub'], [data-type='dub']"):
            kind = str(block.get("data-type") or "").strip().lower()
            if kind not in groups:
                continue
            for item in block.select("li[data-link-id]"):
                label = self._clean_text(item.get_text(" ")) or "Server"
                server_id = _server_id(label)
                link = _link_id(item.get("data-link-id"))
                if not server_id or not link or server_id in seen[kind]:
                    continue
                seen[kind].add(server_id)
                groups[kind].append({"id": server_id, "label": label[:40], "link": link})
        return groups

    def _embed_for(self, link: str) -> str:
        payload = self._ajax("/ajax/server", {"get": link})
        result = payload.get("result") if isinstance(payload.get("result"), dict) else {}
        return safe_external_url(result.get("url"), check_literal=True)

    def _servers(self, groups: dict[str, list[dict]]) -> list[dict]:
        chosen = groups.get("sub") or groups.get("dub") or []
        servers = []
        seen: set[str] = set()
        for item in chosen:
            if item["id"] in seen or len(servers) >= 8:
                continue
            try:
                embed = self._embed_for(item["link"])
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
            host = (urlparse(embed).hostname or "").lower().rstrip(".")
            if not host or not embed:
                continue
            seen.add(item["id"])
            servers.append({"id": item["id"], "label": item["label"], "host": host})
        return servers

    def get_episode_variants(self, manga_id: str):
        slug = self._series_slug(manga_id)
        if not slug:
            return unavailable_episodes("Anikoto rejected an invalid series id.")
        try:
            rows = self._index(slug)["rows"]
            variants = []
            for audio, label in (("sub", "Sub"), ("dub", "Dub")):
                episodes = [
                    {"id": f"{slug}__{row['num']}#{audio}", "name": f"Episode {row['num']}"}
                    for row in rows
                    if row[audio]
                ]
                episodes.sort(key=episode_sort_key, reverse=True)
                if episodes:
                    variants.append({"id": audio, "label": label, "episodes": episodes})
            if not variants:
                return unavailable_episodes("Anikoto did not provide playable episode metadata.")
            sample = min(
                (row for row in rows if row["sub"] or row["dub"]),
                key=lambda row: float(row["num"]),
            )
            servers = self._servers(self._groups_for(sample["token"]))
            return {
                "defaultVariant": variants[0]["id"],
                "variants": variants,
                "servers": servers,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return unavailable_episodes("Anikoto episode data could not be loaded.")

    def get_chapters(self, manga_id: str):
        variants = self.get_episode_variants(manga_id)
        if isinstance(variants, dict) and variants.get("_error"):
            return variants
        for variant in variants.get("variants") or []:
            episodes = variant.get("episodes")
            if isinstance(episodes, list) and episodes:
                return [dict(episode) for episode in episodes]
        return unavailable_episodes("Anikoto did not provide playable episode metadata.")

    def get_manga_details(self, manga_id: str):
        slug = self._series_slug(manga_id)
        if not slug:
            return {"id": "", "title": "", "description": "", "image": "", "source": self.SITE_TAG}
        try:
            soup = make_soup(self._page(f"/watch/{slug}"))
            title = ""
            og_title = soup.select_one("meta[property='og:title']")
            if og_title is not None:
                title = self._clean_text(og_title.get("content"))
            title = re.sub(r"\s+[-|]\s+Anikoto\b.*$", "", title, flags=re.I).strip()
            if not title:
                heading = soup.select_one("h1")
                title = self._clean_text(heading.get_text(" ")) if heading is not None else ""
            description = ""
            og_desc = soup.select_one("meta[property='og:description'], meta[name='description']")
            if og_desc is not None:
                description = self._clean_text(og_desc.get("content"))[:1200]
            image = ""
            og_image = soup.select_one("meta[property='og:image']")
            if og_image is not None:
                image = self._clean_text(og_image.get("content"))
            return {
                "id": slug,
                "title": title or slug,
                "description": description,
                "image": upgrade_cover_url(self._absolutize(image)) if image else "",
                "source": self.SITE_TAG,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"id": slug, "title": slug, "description": "", "image": "", "source": self.SITE_TAG}

    def get_chapter_details(self, manga_id: str, chapter_id: str):
        slug = self._series_slug(manga_id)
        match = _EPISODE_RE.fullmatch(str(chapter_id or "").strip())
        if not slug or not match or match.group("slug").lower() != slug:
            return unavailable_playback("Anikoto rejected an invalid episode id.")
        number = match.group("num")
        audio = match.group("audio").lower()
        preferred = (match.group("server") or "").lower()
        page_url = f"{self.domain}/watch/{slug}"
        try:
            row = next((item for item in self._index(slug)["rows"] if item["num"] == number), None)
            if row is None or not row.get(audio):
                return unavailable_playback("Anikoto does not have that audio track for this episode.")
            group = self._groups_for(row["token"]).get(audio) or []
            if not group:
                return unavailable_playback("Anikoto did not provide a playable server for this episode.")
            if preferred:
                # Honor an explicit server pick (player dropdown); no silent switching.
                ordered = [item for item in group if item["id"] == preferred]
                if not ordered:
                    return unavailable_playback("Anikoto does not have that server for this episode.")
            else:
                ordered = list(group)
            embed = ""
            stream_url = ""
            subtitles: list[dict] = []
            referer = ""
            for item in ordered:
                try:
                    candidate_embed = self._embed_for(item["link"])
                except CloudflareBlockedError:
                    if not embed:
                        raise
                    break
                except Exception:
                    continue
                if not candidate_embed:
                    continue
                candidate_host = (urlparse(candidate_embed).hostname or "").lower()
                candidate_referer = "https://megaplay.buzz/" if "megaplay" in candidate_host else candidate_embed
                candidate_stream = ""
                candidate_subs: list[dict] = []
                if "megaplay" in candidate_host:
                    try:
                        resolved = resolve_megaplay_stream(candidate_embed, session=self.session)
                    except CloudflareBlockedError:
                        if not embed:
                            raise
                        break
                    except Exception:
                        continue
                    candidate_stream = safe_external_url(resolved.get("stream_url"), check_literal=True)
                    candidate_referer = safe_external_url(
                        resolved.get("stream_referer"), check_literal=True) or candidate_referer
                    if audio == "sub":
                        for track in resolved.get("subtitles") or []:
                            if not isinstance(track, dict):
                                continue
                            track_url = safe_external_url(track.get("url"), check_literal=True)
                            if track_url:
                                candidate_subs.append({
                                    "url": track_url,
                                    "lang": str(track.get("lang") or "English")[:32] or "English",
                                })
                if not embed:
                    embed, stream_url, referer = candidate_embed, candidate_stream, candidate_referer
                if candidate_stream and not stream_url:
                    embed, stream_url, referer = candidate_embed, candidate_stream, candidate_referer
                if candidate_subs and not subtitles:
                    subtitles = candidate_subs
                if (stream_url or embed) and (audio != "sub" or subtitles or preferred):
                    break
            if not embed:
                return unavailable_playback("Anikoto did not provide a safe embed for this episode.")
            has_subtitles = audio == "sub"
            clean_id = f"{slug}__{number}#{audio}"
            return {
                "id": clean_id,
                "mangaId": slug,
                "chapterId": clean_id,
                "pages": [],
                "mediaKind": "video",
                "streamPageUrl": page_url,
                "embedUrl": embed,
                "streamUrl": stream_url,
                "streamReferer": referer,
                "hasSubtitles": has_subtitles,
                "subtitleLanguage": "en" if has_subtitles else "",
                "subtitles": subtitles,
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return unavailable_playback("Anikoto playback data could not be loaded.")


SCRAPER_CLASS = Anikoto
