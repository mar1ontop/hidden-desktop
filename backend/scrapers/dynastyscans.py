import re
import requests

from .cache import cached
from ._cf import build_sessions, is_cloudflare_block
from ._http import normalize_asset_url, make_soup
from ._errors import CloudflareBlockedError
from ._base import BaseHttpScraper

_CHAPTER_SLUG_RE = re.compile(r"[-_]ch\d+", re.IGNORECASE)


class DynastyScans(BaseHttpScraper):
    SITE_TAG = "dynastyscans"
    BASE_URL = "https://dynasty-scans.com"
    _SKIP_PERMALINKS = {"added", "recentlyadded", "recent", "new"}

    def __init__(self):
        super().__init__()
        self.domain = self.BASE_URL
        try:
            self.session.close()
        except Exception:
            pass
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
        )
        self._sessions = [self.session]
        self.timeout = 10

    def _get_soup(self, url):
        r = self._get(url, timeout=self.timeout)
        if is_cloudflare_block(r):
            raise CloudflareBlockedError(f"Cloudflare blocked request for {url}")
        r.raise_for_status()
        return make_soup(r.text)

    def _get_series_json(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        if not slug:
            raise ValueError("empty manga id")
        last_response = None
        for path in (f"/series/{slug}.json", f"/titles/{slug}.json"):
            series_url = f"{self.domain}{path}"
            r = self._get(series_url, timeout=self.timeout)
            if is_cloudflare_block(r):
                raise CloudflareBlockedError(f"Cloudflare blocked request for {series_url}")
            if r.status_code == 200:
                return r.json()
            last_response = r
        if last_response is not None:
            last_response.raise_for_status()
        raise RuntimeError("DynastyScans did not return a series response")

    def _get_chapter_json(self, slug):
        value = (slug or "").strip().strip("/")
        if not value:
            raise ValueError("empty chapter id")
        url = f"{self.domain}/chapters/{value}.json"
        r = self._get(url, timeout=self.timeout)
        if is_cloudflare_block(r):
            raise CloudflareBlockedError(f"Cloudflare blocked request for {url}")
        r.raise_for_status()
        data = r.json()
        if not isinstance(data, dict):
            raise RuntimeError("DynastyScans did not return a chapter response")
        return data

    def _series_id_from_href(self, href):
        href = (href or "").strip()
        if "/series/" not in href:
            return None
        slug = href.rstrip("/").split("/series/")[-1].split("/")[0].strip()
        return slug or None

    def _chapter_id_from_href(self, href):
        href = (href or "").strip()
        if "/chapters/" not in href or "/chapters/added" in href:
            return None
        return href.rstrip("/").split("/")[-1] or None

    def _card_from_series_slug(self, slug, title="", image=""):
        if not slug:
            return None
        return {
            "id": slug,
            "mangaId": slug,
            "title": title or slug.replace("_", " "),
            "image": normalize_asset_url(image, self.domain),
        }

    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            url = f"{self.domain}/search?q={requests.utils.quote(query.strip())}"
            soup = self._get_soup(url)
            cards = []
            seen = set()

            for a in soup.select("a[href*='/series/']"):
                slug = self._series_id_from_href(a.get("href", ""))
                if not slug or slug in seen:
                    continue
                seen.add(slug)
                title = a.get_text(strip=True) or slug
                img = a.select_one("img")
                image = (img.get("src") or img.get("data-src") or "") if img else ""
                card = self._card_from_series_slug(slug, title, image)
                if card:
                    cards.append(card)

            for a in soup.select("a[href*='/chapters/']"):
                chapter_id = self._chapter_id_from_href(a.get("href", ""))
                if not chapter_id or chapter_id in seen:
                    continue
                seen.add(chapter_id)
                title = a.get_text(strip=True) or chapter_id.replace("_", " ")
                cards.append({
                    "id": chapter_id,
                    "mangaId": chapter_id,
                    "title": title,
                    "image": "",
                })

            return cards[:40]
        except Exception:
            return []

    @cached("dynasty_home_v5", ttl_seconds=7200)
    def get_home_page_sections(self):
        cards = []
        seen = set()
        try:
            for path in ("/", "/series"):
                soup = self._get_soup(f"{self.domain}{path}")
                for a in soup.select("a[href*='/series/']"):
                    href = (a.get("href") or "").strip()
                    slug = self._series_id_from_href(href)
                    if not slug or slug in seen:
                        continue
                    seen.add(slug)
                    title = a.get_text(strip=True) or slug
                    img = a.select_one("img")
                    image = (img.get("src") or img.get("data-src") or "") if img else ""
                    card = self._card_from_series_slug(slug, title, image)
                    if card:
                        cards.append(card)
                    if len(cards) >= 40:
                        break
                if len(cards) >= 40:
                    break
        except CloudflareBlockedError:
            raise
        except Exception:
            pass
        return {"updated": cards[:40], "popular": cards[:40]}

    def _details_from_chapter_json(self, manga_id):
        data = self._get_chapter_json(manga_id)
        title = data.get("title") or data.get("long_title") or manga_id
        tags = []
        for tag in data.get("tags", []):
            tname = tag.get("name") if isinstance(tag, dict) else None
            if tname:
                tags.append(tname)
        desc = f"Genres: {', '.join(tags)}" if tags else ""
        image = ""
        pages = data.get("pages") or []
        if pages and isinstance(pages[0], dict):
            image = normalize_asset_url(pages[0].get("url") or "", self.domain)
        return {
            "id": manga_id,
            "title": title,
            "description": desc[:600],
            "image": image,
        }

    def get_manga_details(self, manga_id):
        try:
            data = self._get_series_json(manga_id)
            title = data.get("name") or manga_id
            desc_html = data.get("description") or ""
            desc = make_soup(desc_html).get_text(" ", strip=True)[:500]

            tags = []
            for tag in data.get("tags", []):
                tname = tag.get("name")
                if tname:
                    tags.append(tname)
            if tags:
                tag_text = ", ".join(tags)
                if desc:
                    desc = f"{desc}\n\nGenres: {tag_text}"
                else:
                    desc = f"Genres: {tag_text}"

            image = normalize_asset_url(data.get("cover") or "", self.domain)
            return {
                "id": manga_id,
                "title": title,
                "description": desc[:600],
                "image": image,
            }
        except Exception:
            pass
        try:
            return self._details_from_chapter_json(manga_id)
        except Exception:
            return {"id": manga_id, "title": manga_id, "description": "", "image": ""}

    def _chapters_from_json(self, data):
        chs = []
        seen = set()
        for item in data.get("taggings", []):
            if not isinstance(item, dict):
                continue
            if item.get("header") and not item.get("permalink"):
                continue
            permalink = (item.get("permalink") or "").strip()
            if not permalink or permalink in seen:
                continue
            if permalink.lower() in self._SKIP_PERMALINKS:
                continue
            seen.add(permalink)
            title = item.get("title", permalink)
            chs.append({"id": permalink, "name": title})
        chs.reverse()
        return chs

    def _chapters_from_html(self, manga_id):
        chs = []
        seen = set()
        for base in (f"{self.domain}/series/{manga_id}", f"{self.domain}/titles/{manga_id}"):
            try:
                soup = self._get_soup(base)
            except Exception:
                continue
            for a in soup.select(
                "dl.chapter-list a[href*='/chapters/'], "
                ".chapter-list a[href*='/chapters/'], "
                "#chapters a[href*='/chapters/'], "
                "a[href*='/chapters/']"
            ):
                href = (a.get("href") or "").strip()
                cid = self._chapter_id_from_href(href)
                if not cid or cid in seen:
                    continue
                if cid.lower() in self._SKIP_PERMALINKS:
                    continue
                seen.add(cid)
                name = a.get_text(strip=True) or cid
                chs.append({"id": cid, "name": name})
            if chs:
                break
        chs.reverse()
        return chs

    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        if not slug:
            return []

        if "/chapters/" in slug or bool(_CHAPTER_SLUG_RE.search(slug)):
            return [{"id": slug, "name": slug.replace("_", " ").title()}]

        try:
            data = self._get_series_json(slug)
        except Exception:
            try:
                chapter = self._get_chapter_json(slug)
                name = chapter.get("title") or slug.replace("_", " ").title()
                return [{"id": slug, "name": name}]
            except Exception:
                pass
            try:
                return self._chapters_from_html(slug)[:150]
            except Exception:
                return []
        chs = self._chapters_from_json(data)
        if not chs:
            chs = self._chapters_from_html(slug)
        return chs[:150]

    def get_chapter_details(self, manga_id, chapter_id):
        try:
            url = f"{self.domain}/chapters/{chapter_id}.json"
            r = self._get(url, timeout=self.timeout)
            if is_cloudflare_block(r):
                raise CloudflareBlockedError(f"Cloudflare blocked request for {url}")
            r.raise_for_status()
            data = r.json()
            pages = []
            for page in data.get("pages", []):
                p_url = page.get("url")
                if p_url:
                    pages.append(normalize_asset_url(p_url, self.domain))
            return {
                "id": chapter_id,
                "mangaId": manga_id,
                "chapterId": chapter_id,
                "pages": pages,
            }
        except Exception:
            return {"id": chapter_id, "mangaId": manga_id, "chapterId": chapter_id, "pages": []}

    def close(self):
        try:
            self.session.close()
        except Exception:
            pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._get_soup(f"/series/{slug}"), offset=offset, limit=limit)


SCRAPER_CLASS = DynastyScans
