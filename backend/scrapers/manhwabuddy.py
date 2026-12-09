import re
from urllib.parse import urljoin, urlparse

from .cache import cached
from ._madara_site import MadaraSiteScraper
from ._time_utils import append_release_label

_CHAPTER_LEAD_RE = re.compile(r"(Chapter\s+[\d.]+)", re.IGNORECASE)


class ManhwaBuddy(MadaraSiteScraper):

    SITE_TAG = "manhwabuddy"
    DOMAIN = "https://manhwabuddy.com"
    EXTRA_COOKIE_FILES = ("cf_cookies_manhwabuddy.com.json",)
    MANGA_PREFIXES = ("manhwa",)
    HOME_LATEST_PATHS = (
        "/manhwa/?m_orderby=latest",
        "/manhwa/?m_orderby=new-manga",
        "/manhwa/",
        "/",
    )
    HOME_TRENDING_PATHS = (
        "/manhwa/?m_orderby=trending",
        "/manhwa/?m_orderby=views",
    )
    HOME_LATEST_FALLBACK_PATHS = (
        "/manhwa/?m_orderby=latest",
        "/manhwa/",
        "/",
    )

    def _extract_cards(self, soup, limit=80):
        cards_by_id = {}
        order = []
        for anchor in soup.select('a[href*="/manhwa/"]'):
            href = (anchor.get("href") or "").strip()
            if not href or "/chapter-" in href.lower():
                continue
            path = (urlparse(href).path or "").strip("/")
            parts = [part for part in path.split("/") if part]
            if len(parts) < 2 or parts[0] != "manhwa":
                continue
            slug = parts[1]
            fallback_title = slug.replace("-", " ").title()
            title = anchor.get_text(" ", strip=True)
            img = anchor.select_one("img")
            image = ""
            if img is not None:
                image = (img.get("src") or img.get("data-src") or "").strip()
                if image:
                    image = urljoin(f"{self.domain}/", image)
            existing = cards_by_id.get(slug)
            if existing is None:
                cards_by_id[slug] = {
                    "id": slug,
                    "mangaId": slug,
                    "title": title or fallback_title,
                    "image": image,
                }
                order.append(slug)
                if len(order) >= limit:
                    break
                continue
            if title and (
                not existing["title"]
                or existing["title"] == fallback_title
            ):
                existing["title"] = title
            if image and not existing["image"]:
                existing["image"] = image
        return [cards_by_id[sid] for sid in order]

    @cached("manhwabuddy_home_v2", ttl_seconds=7200)
    def get_home_page_sections(self):
        sections = {"updated": [], "popular": [], "featured": []}
        try:
            resp = self._request("GET", f"{self.domain}/")
            cards = self._extract_cards(self._soup(self._body(resp)))
            if cards:
                sections["updated"] = cards
                sections["popular"] = cards[: min(20, len(cards))]
                sections["featured"] = cards[: min(12, len(cards))]
                return sections
        except Exception as ex:
            if self._is_protection_error(ex):
                raise
        return super().get_home_page_sections()

    @cached("manhwabuddy_search_v2", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q_raw = (query or "").strip()
        if not q_raw:
            return []
        try:
            resp = self._request(
                "GET", f"{self.domain}/search/", params={"s": q_raw}
            )
            return self._extract_cards(self._soup(self._body(resp)))[:40]
        except Exception as ex:
            if self._is_protection_error(ex):
                raise
        return super().search_manga(query)

    @cached("manhwabuddy_details_v2", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        details = {
            "id": slug,
            "title": slug.replace("-", " ").title(),
            "image": "",
            "description": "",
        }
        if not slug:
            return details
        try:
            resp = self._request("GET", f"{self.domain}/manhwa/{slug}/")
            soup = self._soup(self._body(resp))
            title_node = soup.select_one("h1")
            if title_node is not None:
                title = title_node.get_text(" ", strip=True)
                if title:
                    details["title"] = title
            cover = soup.select_one("img.img-cover")
            if cover is not None:
                details["image"] = (cover.get("src") or cover.get("data-src") or "").strip()
            if not details["image"]:
                og_image = soup.select_one('meta[property="og:image"]')
                if og_image is not None and og_image.get("content"):
                    details["image"] = str(og_image["content"]).strip()
            desc_meta = soup.select_one(
                'meta[property="og:description"], meta[name="description"]'
            )
            if desc_meta is not None and desc_meta.get("content"):
                details["description"] = str(desc_meta["content"]).strip()[:600]
            if details["title"] and details["title"] != slug.replace("-", " ").title():
                return details
        except Exception as ex:
            if self._is_protection_error(ex):
                raise
        fallback = super().get_manga_details(manga_id)
        return fallback if isinstance(fallback, dict) and fallback.get("title") else details

    @cached("manhwabuddy_chapters_v2", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/").lower()
        chapters = []
        if slug:
            try:
                resp = self._request("GET", f"{self.domain}/manhwa/{slug}/")
                soup = self._soup(self._body(resp))
                seen = set()
                for anchor in soup.select(f'a[href*="/manhwa/{slug}/chapter-"]'):
                    href = (anchor.get("href") or "").strip()
                    if not href:
                        continue
                    chapter_id = href.rstrip("/").split("/")[-1]
                    if not chapter_id or chapter_id in seen:
                        continue
                    seen.add(chapter_id)
                    text = anchor.get_text(" ", strip=True)
                    match = _CHAPTER_LEAD_RE.match(text)
                    name = match.group(1) if match else (text or chapter_id)
                    row = anchor.find_parent(["li", "div"])
                    hint = " ".join(row.stripped_strings) if row else text
                    chapters.append(
                        {"id": chapter_id, "name": append_release_label(name, hint)}
                    )
            except Exception as ex:
                if self._is_protection_error(ex):
                    raise
        if chapters:
            return chapters
        return super().get_chapters(manga_id)

    def get_chapter_details(self, manga_id, chapter_id):
        slug = (manga_id or "").strip().strip("/")
        chapter = (chapter_id or "").strip().strip("/")
        if chapter and not chapter.lower().startswith("chapter-"):
            chapter = f"chapter-{chapter}"
        pages = []
        if slug and chapter:
            try:
                resp = self._request(
                    "GET", f"{self.domain}/manhwa/{slug}/{chapter}/"
                )
                soup = self._soup(self._body(resp))
                seen_pages = set()
                for img in soup.select(
                    'img.loading[src*="/chapters/"], img[src*="/chapters/"]'
                ):
                    src = (img.get("data-src") or img.get("src") or "").strip()
                    if not src or src.startswith("data:"):
                        continue
                    full = urljoin(f"{self.domain}/", src)
                    if full not in seen_pages:
                        seen_pages.add(full)
                        pages.append(full)
            except Exception as ex:
                if self._is_protection_error(ex):
                    raise
        if pages:
            return {"id": chapter, "mangaId": slug, "pages": pages}
        return super().get_chapter_details(manga_id, chapter_id)


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(
            lambda: self._request("GET", f"{self.domain}/manhwa/{slug}/"),
            offset=offset,
            limit=limit,
            request=self._request,
        )


SCRAPER_CLASS = ManhwaBuddy
