import base64
import json
import re
from html import unescape
from urllib.parse import urlparse

from .cache import cached
from ._cf import (
    _read_response_body_capped,
    _safe_session_get,
    build_sessions,
    download_image_with_sessions,
    is_cloudflare_block,
    request_with_fallback,
)
from ._comments import guarded_page_comments
from ._errors import CloudflareBlockedError
from ._http import NON_CONTENT_IMAGE_SKIP, is_supported_image_payload, make_soup, strip_html_fast
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors

_WS_RE = re.compile(r"\s+")
_SEARCH_NORM_RE = re.compile(r"[^a-z0-9]+")
_IMG_URL_RE = re.compile(r'https://[^"\'<>\s]+\.(?:webp|png|jpg|jpeg)', re.IGNORECASE)


class Honeytoon:

    SITE_TAG = "honeytoon"

    def __init__(self):
        self.domain = "https://honeytoon.com"
        self.image_cdn = "https://pic.honeytoon.com"
        self.timeout = 6
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            use_cloudscraper=False,
        )
        self._sessions = [s for s in (self.session, self.cf_session) if s is not None]
        for sess in self._sessions:
            if sess is not None:
                sess.cookies.set("eighteen", "1", domain="honeytoon.com")

    def _full_url(self, path):
        value = (path or "").strip()
        if not value:
            return ""
        if value.startswith("http://"):
            return "https://" + value[7:]
        if value.startswith("https://"):
            return value
        if value.startswith("//"):
            return f"https:{value}"
        if not value.startswith("/"):
            value = f"/{value}"
        return f"{self.domain}{value}"

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    @staticmethod
    def _clean_text(value):
        return _WS_RE.sub(" ", unescape(str(value or ""))).strip()

    def _normalize_image(self, raw):
        value = self._clean_text(raw)
        if not value or value.startswith("data:image"):
            return ""
        if value.startswith("//"):
            return f"https:{value}"
        if value.startswith("/"):
            return f"{self.image_cdn}{value}"
        if value.startswith("http"):
            return value
        return f"{self.image_cdn}/{value.lstrip('/')}"

    def _slug_from_href(self, href):
        path = (urlparse(self._full_url(href)).path or "").strip("/")
        if not path:
            return ""
        parts = [p for p in path.split("/") if p]
        if len(parts) >= 2 and parts[0] == "comic":
            return parts[1]
        if parts and parts[0] != "comic":
            return parts[0]
        return ""

    def _cards_from_section(self, soup, selector):
        cards = []
        seen = set()
        for anchor in soup.select(f"{selector} .preview-card__link"):
            href = self._clean_text(anchor.get("href"))
            slug = self._slug_from_href(href)
            if not slug or slug in seen:
                continue
            seen.add(slug)

            title_node = anchor.select_one(".preview-card__title")
            img = anchor.select_one(".preview-card__image")
            raw_title = title_node.get_text(" ", strip=True) if title_node else slug.replace("-", " ").title()
            title = self._clean_text(raw_title)
            image = ""
            if img is not None:
                image = self._normalize_image(img.get("src") or img.get("data-src"))

            cards.append(
                {
                    "id": slug,
                    "mangaId": slug,
                    "title": title,
                    "image": image,
                }
            )
        return cards

    def _cards_from_homepage(self, soup):
        cards = []
        seen = set()
        for anchor in soup.select("a[href*='/comic/']"):
            href = self._clean_text(anchor.get("href"))
            slug = self._slug_from_href(href)
            if not slug or slug in seen:
                continue
            seen.add(slug)
            img = anchor.select_one("img")
            title = self._clean_text(anchor.get("title") or anchor.get_text(" ", strip=True))
            if title.lower() in {"read now", "continue", "start reading", "read", "view"}:
                alt = ""
                if img is not None:
                    alt = self._clean_text(img.get("alt") or img.get("title") or "")
                title = alt
            if not title:
                title = slug.replace("-", " ").title()
            image = ""
            if img is not None:
                image = self._normalize_image(img.get("src") or img.get("data-src"))
            cards.append(
                {
                    "id": slug,
                    "mangaId": slug,
                    "title": title,
                    "image": image,
                }
            )
            if len(cards) >= 40:
                break
        return cards

    @cached("honeytoon_home_v3", ttl_seconds=7200)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}
        for path in ("/", "/ranking"):
            try:
                resp = self._request("GET", f"{self.domain}{path}", timeout=6)
                soup = make_soup(resp.text)
                if path == "/ranking":
                    sections["updated"] = self._cards_from_section(soup, ".section.new")[:80]
                    sections["popular"] = self._cards_from_section(soup, ".section.popular")[:80]
                    if not sections["updated"] and not sections["popular"]:
                        sections["updated"] = self._cards_from_section(soup, ".section")[:80]
                if not sections["updated"]:
                    preview = self._cards_from_section(soup, "body")
                    sections["updated"] = (preview or self._cards_from_homepage(soup))[:80]
                if not sections["popular"] and sections["updated"]:
                    sections["popular"] = sections["updated"][:20]
                if sections["updated"] or sections["popular"]:
                    break
            except CloudflareBlockedError:
                raise
            except Exception:
                continue

        if not sections["popular"] and sections["updated"]:
            sections["popular"] = sections["updated"][:15]
        sections["featured"] = (sections["popular"] or sections["updated"])[:15]
        return sections

    def get_latest_batch(self, offset=0, limit=30):
        rows = self.get_home_page_sections().get("updated", [])
        safe_offset = max(0, int(offset or 0))
        safe_limit = max(1, min(int(limit or 30), 80))
        cards = rows[safe_offset: safe_offset + safe_limit]
        next_offset = safe_offset + len(cards)
        return {"cards": cards, "hasMore": next_offset < len(rows), "nextOffset": next_offset}

    def get_series_catalog(self):
        sections = self.get_home_page_sections()
        catalog = []
        seen = set()
        for key in ("updated", "popular", "featured"):
            for row in sections.get(key, []) or []:
                manga_id = str(row.get("id", "")).strip()
                if manga_id and manga_id not in seen:
                    seen.add(manga_id)
                    catalog.append(row)
        return catalog

    @cached("honeytoon_search_v2", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = self._clean_text(query)
        if not q_raw:
            return []

        results = []
        try:
            resp = self._request(
                "POST",
                f"{self.domain}/api/comic/search",
                data={"query": q_raw},
                headers={
                    "Content-Type": "application/x-www-form-urlencoded",
                    "Origin": self.domain,
                    "Referer": f"{self.domain}/",
                },
            )
            payload = json.loads(resp.text or "[]")
            if isinstance(payload, list):
                for item in payload:
                    if not isinstance(item, dict):
                        continue
                    link = self._clean_text(item.get("link"))
                    slug = self._slug_from_href(link)
                    if not slug:
                        continue
                    title_html = self._clean_text(item.get("title"))
                    title = strip_html_fast(title_html) or slug.replace("-", " ").title()
                    image = self._normalize_image(item.get("image"))
                    results.append(
                        {
                            "id": slug,
                            "mangaId": slug,
                            "title": title,
                            "image": image,
                        }
                    )
        except Exception:
            pass

        if results:
            return results[:80]

        def _norm(value):
            return _SEARCH_NORM_RE.sub(" ", str(value or "").lower()).strip()

        q_norm = _norm(q_raw)
        tokens = [t for t in q_norm.split(" ") if t]
        ranked = {}
        home = self.get_home_page_sections()
        for row in (home.get("updated", []) or []) + (home.get("popular", []) or []):
            title = str(row.get("title", ""))
            slug = str(row.get("id", ""))
            score = 0
            for candidate in (_norm(title), _norm(slug.replace("-", " "))):
                if not candidate:
                    continue
                if candidate == q_norm:
                    score = max(score, 1200)
                elif q_norm in candidate:
                    score = max(score, 760)
                if tokens:
                    hits = sum(1 for token in tokens if token in candidate)
                    if hits:
                        score = max(score, hits * 120)
            if score > 0:
                ranked[slug] = {"score": score, "row": row}
        ordered = sorted(ranked.values(), key=lambda item: item.get("score", 0), reverse=True)
        if ordered:
            return [entry["row"] for entry in ordered[:40]]
        return []

    @cached("honeytoon_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        slug = self._clean_text(manga_id).strip("/")
        details = {
            "id": slug,
            "title": slug.replace("-", " ").title(),
            "image": "",
            "description": "",
        }
        if not slug:
            return details

        try:
            resp = self._request("GET", f"{self.domain}/comic/{slug}")
            soup = make_soup(resp.text)
            title_node = soup.select_one("h1")
            if title_node:
                details["title"] = self._clean_text(title_node.get_text(" ", strip=True))
            img = soup.select_one(".comic-book-img img")
            if img is not None:
                details["image"] = self._normalize_image(img.get("src") or img.get("data-src"))
            desc = soup.select_one(".comic-book__desc")
            if desc is not None:
                details["description"] = self._clean_text(desc.get_text(" ", strip=True))[:600]
            if not details["image"]:
                og = soup.select_one('meta[property="og:image"]')
                if og and og.get("content"):
                    details["image"] = self._normalize_image(og["content"])

            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
                from_ld_json(soup),
            )
            details["description"] = append_marker(details["description"], tags, max_chars=0)
        except Exception:
            pass
        return details

    @cached("honeytoon_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = self._clean_text(manga_id).strip("/")
        chapters = []
        if not slug:
            return chapters

        try:
            resp = self._request("GET", f"{self.domain}/comic/{slug}")
            soup = make_soup(resp.text)
            for anchor in soup.select(".comic-list-items > a"):
                if anchor.select_one(".lock-ico, .token-ico"):
                    continue
                href = self._clean_text(anchor.get("href"))
                if not href:
                    continue
                chapter_path = (urlparse(self._full_url(href)).path or "").strip("/")
                parts = [p for p in chapter_path.split("/") if p]
                chapter_id = parts[-1] if parts else ""
                if not chapter_id:
                    continue
                title_node = anchor.select_one(".comic-list__title-desc")
                name = self._clean_text(
                    (title_node.get_text(" ", strip=True) if title_node else "")
                    or anchor.get_text(" ", strip=True)
                    or chapter_id
                )
                chapters.append({"id": chapter_id, "name": name})
        except Exception:
            pass
        return chapters

    def get_chapter_details(self, manga_id, chapter_id):
        slug = self._clean_text(manga_id).strip("/")
        chapter = self._clean_text(chapter_id).strip("/")
        pages = []
        if not slug or not chapter:
            return {"id": chapter, "mangaId": slug, "pages": pages}

        try:
            resp = self._request("GET", f"{self.domain}/comic/{slug}/{chapter}")
            soup = make_soup(resp.text)
            seen = set()

            for img in soup.select(".single__item img"):
                url = self._normalize_image(img.get("data-src") or img.get("src"))
                if url and url not in seen:
                    seen.add(url)
                    pages.append(url)

            for node in soup.select(".comic-canvas-scramble"):
                token = self._clean_text(node.get("data-token"))
                if token:
                    sync_url = f"{self.domain}/api/common/resource/sync?t={token}"
                    if sync_url not in seen:
                        seen.add(sync_url)
                        pages.append(sync_url)

            if not pages:
                for url in _IMG_URL_RE.findall(resp.text or ""):
                    low = url.lower()
                    if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                        continue
                    if url in seen:
                        continue
                    seen.add(url)
                    pages.append(url)
        except Exception:
            pass

        return {"id": chapter, "mangaId": slug, "pages": pages}

    def download_image(self, url):
        if "/api/common/resource/sync" not in (url or ""):
            return download_image_with_sessions(
                self._sessions,
                url,
                referer=f"{self.domain}/",
                origin=self.domain,
                timeout=self.timeout,
                site_hint=self.SITE_TAG,
            )

        payload = {"ok": False, "status_code": 0, "content_type": "", "data": ""}
        if not url:
            return payload

        headers = {
            "Referer": f"{self.domain}/",
            "Origin": self.domain,
            "Accept": "image/webp,image/apng,image/png,image/jpeg,image/*,*/*;q=0.8",
        }
        for session in self._sessions:
            response = _safe_session_get(
                session,
                url,
                timeout=self.timeout,
                headers=headers,
                max_redirects=4,
                stream=True,
            )
            if (
                response is not None
                and int(getattr(response, "status_code", 0) or 0) != 200
                and is_cloudflare_block(response)
            ):
                try:
                    response.close()
                except Exception:
                    pass
                payload["error"] = "Cloudflare blocked request"
                return payload
            if response is None:
                continue

            payload["status_code"] = int(response.status_code)
            body = _read_response_body_capped(response) if response.status_code < 400 else None
            try:
                response.close()
            except Exception:
                pass
            if response.status_code != 200 or body is None:
                continue

            try:
                data = json.loads(body.decode("utf-8") or "{}")
                if not isinstance(data, dict):
                    continue
                raw_b64 = data.get("data") or data.get("image") or ""
                if not isinstance(raw_b64, str) or not raw_b64:
                    continue
                decoded = base64.b64decode(raw_b64, validate=True)
            except Exception:
                continue

            if not is_supported_image_payload(decoded):
                continue
            payload["ok"] = True
            payload["data"] = base64.b64encode(decoded).decode("ascii")
            return payload
        return payload


    def get_series_comments(self, manga_id, offset=0, limit=30):
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._request("GET", f"{self.domain}/comic/{slug}"), offset=offset, limit=limit)
