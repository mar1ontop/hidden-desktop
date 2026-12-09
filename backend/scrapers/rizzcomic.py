import re
from html import unescape
from urllib.parse import urlparse

from .cache import cached
from ._cf import build_sessions, download_image_with_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import NON_CONTENT_IMAGE_SKIP, make_soup, response_text
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors

_FALLBACK_IMAGE_RE = re.compile(r'https://[^"\'<>\s]+\.(?:webp|png|jpg|jpeg)', re.IGNORECASE)
_SEARCH_NORM_RE = re.compile(r"[^a-z0-9]+")
_READER_IMG_SELECTORS = ".reading-content img, .chapter-content img, #readerarea img, .page-break img"


class Rizzcomic:

    SITE_TAG = "rizzcomic"

    def __init__(self):
        self.domain = "https://rizzfables.com"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            extra_cookie_names=(
                "cf_cookies_rizzcomic.com.json",
                "cf_cookies_rizzfables.com.json",
            ),
        )
        self._sessions = [s for s in (self.cf_session, self.session) if s is not None]

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _full_url(self, path):
        value = (path or "").strip()
        if value.startswith("http://") or value.startswith("https://"):
            return value
        if value.startswith("//"):
            return f"https:{value}"
        if not value.startswith("/"):
            value = f"/{value}"
        return f"{self.domain}{value}"

    @staticmethod
    def _clean_text(value):
        return re.sub(r"\s+", " ", unescape(str(value or ""))).strip()

    def _series_id_from_href(self, href):
        path = (urlparse(self._full_url(href)).path or "").strip("/")
        if not path.startswith("series/"):
            return ""
        return path.split("series/", 1)[-1].split("/")[0].strip()

    def _chapter_id_from_href(self, href, series_id=""):
        path = (urlparse(self._full_url(href)).path or "").strip("/")
        if path.startswith("chapter/"):
            return path.split("chapter/", 1)[-1].split("/")[0].strip()
        if series_id and path.startswith(f"series/{series_id}/"):
            return path.split("/")[-1].strip()
        return ""

    def _extract_cards(self, soup):
        cards_by_id = {}
        order = []
        for anchor in soup.select('a[href*="/series/"]'):
            href = (anchor.get("href") or "").strip()
            series_id = self._series_id_from_href(href)
            if not series_id:
                continue
            title = self._clean_text(anchor.get("title") or anchor.get_text(" ", strip=True) or series_id)
            if title.lower().startswith("chapter "):
                continue
            img = anchor.select_one("img")
            image = ""
            if img is not None:
                image = self._full_url(img.get("src") or img.get("data-src") or "")
            candidate = {
                "id": series_id,
                "mangaId": series_id,
                "title": title,
                "image": image,
            }
            if series_id not in cards_by_id:
                cards_by_id[series_id] = candidate
                order.append(series_id)
            elif not cards_by_id[series_id].get("image") and image:
                cards_by_id[series_id]["image"] = image
        return [cards_by_id[sid] for sid in order]

    @cached("rizzcomic_home_v2", ttl_seconds=7200)
    def get_home_page_sections(self):
        sections = {"updated": [], "popular": [], "featured": []}
        try:
            resp = self._request("GET", f"{self.domain}/")
            soup = make_soup(response_text(resp))
            cards = self._extract_cards(soup)
            sections["updated"] = cards[:60]
            sections["popular"] = cards[:30]
            sections["featured"] = cards[:12]
        except CloudflareBlockedError:
            raise
        except Exception:
            pass
        return sections

    @cached("rizzcomic_search_v2", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q = (query or "").strip()
        if len(q) < 2:
            return []

        def _norm(value):
            return _SEARCH_NORM_RE.sub(" ", (value or "").lower()).strip()

        q_norm = _norm(q)
        tokens = [t for t in q_norm.split(" ") if t]
        ranked = {}

        def _upsert(row, bias=0):
            sid = str(row.get("id", "")).strip()
            if not sid:
                return
            title = str(row.get("title", "")).strip()
            score = 0
            for candidate in (_norm(title), _norm(sid.replace("-", " "))):
                if not candidate:
                    continue
                if candidate == q_norm:
                    score = max(score, 1200)
                elif q_norm in candidate:
                    score = max(score, 760)
                if tokens:
                    hits = sum(1 for token in tokens if token in candidate)
                    if hits:
                        score = max(score, hits * 120 + bias)
            if score <= 0:
                return
            existing = ranked.get(sid)
            if existing is None or score > existing["score"]:
                ranked[sid] = {"score": score, "row": row}

        try:
            resp = self._request("GET", f"{self.domain}/series", params={"search": q})
            for row in self._extract_cards(make_soup(response_text(resp))):
                _upsert(row, 120)
        except Exception:
            pass

        if not ranked:
            for row in self.get_home_page_sections().get("updated", []):
                _upsert(row, 40)

        if len(ranked) < 3:
            try:
                resp = self._request("GET", f"{self.domain}/series/", params={"q": q})
                for row in self._extract_cards(make_soup(response_text(resp))):
                    _upsert(row, 80)
            except Exception:
                pass

        ordered = sorted(ranked.values(), key=lambda item: item.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:40]]

    def get_manga_details(self, manga_id):
        series_id = (manga_id or "").strip().strip("/")
        details = {
            "id": series_id,
            "title": series_id.replace("-", " ").title(),
            "image": "",
            "description": "",
        }
        if not series_id:
            return details
        try:
            resp = self._request("GET", f"{self.domain}/series/{series_id}")
            soup = make_soup(response_text(resp))
            title = soup.select_one("h1, .series-title, .post-title")
            if title:
                details["title"] = self._clean_text(title.get_text(" ", strip=True))
            img = soup.select_one(".series-cover img, .thumb img, meta[property='og:image']")
            if img is not None:
                details["image"] = self._full_url(img.get("src") or img.get("content") or "")
            desc = soup.select_one(".description, .summary, .series-description, meta[name='description']")
            if desc is not None:
                details["description"] = self._clean_text(
                    desc.get("content") if desc.name == "meta" else desc.get_text(" ", strip=True)
                )[:600]
            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
                from_ld_json(soup),
            )
            details["description"] = append_marker(details["description"], tags, max_chars=0)
        except Exception:
            pass
        return details

    @cached("rizzcomic_chapters_v2", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        series_id = (manga_id or "").strip().strip("/")
        if not series_id:
            return []
        chapters = []
        seen = set()
        try:
            resp = self._request("GET", f"{self.domain}/series/{series_id}")
            soup = make_soup(response_text(resp))
            prefix = f"{series_id}-"
            for anchor in soup.select('a[href*="/chapter/"]'):
                href = (anchor.get("href") or "").strip()
                chapter_id = self._chapter_id_from_href(href, series_id)
                if not chapter_id or not chapter_id.startswith(prefix):
                    continue
                if chapter_id in seen:
                    continue
                seen.add(chapter_id)
                name = self._clean_text(anchor.get_text(" ", strip=True) or chapter_id)
                chapters.append({"id": chapter_id, "name": name})
            if not chapters:
                for href in re.findall(
                    rf'https?://[^"\'<>\s]+/chapter/{re.escape(prefix)}[^"\'<>\s/]+',
                    resp.text,
                    flags=re.IGNORECASE,
                ):
                    chapter_id = href.rstrip("/").split("/")[-1]
                    if chapter_id in seen:
                        continue
                    seen.add(chapter_id)
                    chapters.append({"id": chapter_id, "name": chapter_id.replace("-", " ").title()})
        except Exception:
            pass
        return chapters[:200]

    def get_chapter_details(self, manga_id, chapter_id):
        series_id = (manga_id or "").strip().strip("/")
        chapter_key = (chapter_id or "").strip().strip("/")
        pages = []
        seen_pages = set()
        if not series_id or not chapter_key:
            return {"id": chapter_key, "mangaId": series_id, "pages": pages}
        try:
            chapter_url = f"{self.domain}/chapter/{chapter_key}"
            resp = self._request(
                "GET",
                chapter_url,
                headers={"Referer": f"{self.domain}/series/{series_id}"},
            )
            soup = make_soup(response_text(resp))
            scoped_imgs = soup.select(_READER_IMG_SELECTORS)
            for img in scoped_imgs or soup.select("img"):
                src = self._full_url(img.get("data-src") or img.get("src") or "")
                if not src:
                    continue
                low = src.lower()
                if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                    continue
                if src not in seen_pages:
                    seen_pages.add(src)
                    pages.append(src)
            if not pages:
                for url in _FALLBACK_IMAGE_RE.findall(resp.text):
                    low = url.lower()
                    if any(skip in low for skip in NON_CONTENT_IMAGE_SKIP):
                        continue
                    if url not in seen_pages:
                        seen_pages.add(url)
                        pages.append(url)
        except Exception:
            pass
        return {"id": chapter_key, "mangaId": series_id, "pages": pages}

    def download_image(self, url):
        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{self.domain}/",
            timeout=self.timeout,
            site_hint=self.SITE_TAG,
        )


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(
            lambda: self._request("GET", f"{self.domain}/series/{slug}"),
            offset=offset,
            limit=limit,
            request=self._request,
        )


SCRAPER_CLASS = Rizzcomic
