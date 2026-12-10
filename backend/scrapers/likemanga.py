import re
from urllib.parse import urlparse

from .cache import cached
from ._errors import reraise_cloudflare
from ._madara_site import MadaraSiteScraper
from ._time_utils import append_release_label
from ._http import make_soup


class Likemanga(MadaraSiteScraper):

    SITE_TAG = "likemanga"
    DOMAIN = "https://mgread.io"
    EXTRA_COOKIE_FILES = (
        "cf_cookies_mgread.json",
        "cf_cookies_likemanga.io.json",
        "cf_cookies_likemanga.ink.json",
    )
    HOME_LATEST_PATHS = (
        "/recently-updated/",
        "/manga/",
        "/trending-manga/",
    )
    HOME_TRENDING_PATHS = (
        "/trending-manga/",
        "/top-rated-manga/",
    )
    HOME_LATEST_FALLBACK_PATHS = (
        "/recently-updated/",
        "/manga/",
        "/",
    )

    @cached("likemanga_get_chapters_v2", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/").lower()
        if not slug:
            return []

        chapters = []
        seen = set()

        def _append_chapter(chapter_id, name, release_text=""):
            chapter_id = str(chapter_id or "").strip()
            if not chapter_id or chapter_id in seen:
                return
            seen.add(chapter_id)
            label = name or chapter_id.replace("-", " ").title()
            chapters.append(
                {
                    "id": chapter_id,
                    "name": append_release_label(label, release_text),
                }
            )

        try:
            resp = self._request("GET", f"{self.domain}/manga/{slug}/")
            soup = make_soup(resp.text)

            needle = f"/manga/{slug}/"
            selectors = [
                ".chapter-item a[href*='/chapter-']",
                ".chapter-list a[href*='/chapter-']",
                f'a[href*="/manga/{slug}/chapter-"]',
                'a[href*="/chapter-"]',
            ]
            for selector in selectors:
                for anchor in soup.select(selector):
                    href = (anchor.get("href") or "").strip()
                    if not href:
                        continue
                    path = (urlparse(self._full_url(href)).path or "").lower()
                    if needle not in path or "/chapter-" not in path:
                        continue
                    chapter_id = path.rstrip("/").split("/")[-1]
                    if not chapter_id.startswith("chapter-"):
                        continue
                    if chapter_id in seen:
                        continue
                    name = anchor.get_text(" ", strip=True) or chapter_id
                    parent = anchor.find_parent(["li", "article", "div"])
                    row_text = " ".join(parent.stripped_strings) if parent else ""
                    _append_chapter(chapter_id, name, row_text)
                if chapters:
                    break

            if not chapters:
                for href in re.findall(
                    rf'https?://[^"\'<>\s]+/manga/{re.escape(slug)}/chapter-[^"\'<>\s/]+',
                    resp.text,
                    flags=re.IGNORECASE,
                ):
                    chapter_id = href.rstrip("/").split("/")[-1].lower()
                    _append_chapter(chapter_id, chapter_id.replace("-", " ").title())

            if not chapters:
                chapters = super().get_chapters(manga_id)
        except Exception as exc:
            reraise_cloudflare(exc)

        return chapters

    def get_manga_details(self, manga_id):
        details = {"id": manga_id, "title": manga_id, "image": "", "description": ""}
        try:
            slug = (manga_id or "").strip().strip("/").lower()
            resp = self._request("GET", f"{self.domain}/manga/{slug}/")
            soup = make_soup(resp.text)

            title_elem = soup.select_one("h1")
            if title_elem:
                details["title"] = title_elem.get_text(" ", strip=True)

            img_elem = soup.select_one(".story-cover img") or soup.select_one("img[alt*='Cover image']")
            if img_elem:
                details["image"] = img_elem.get("src") or img_elem.get("data-src") or ""
                if details["image"].startswith("/"):
                    details["image"] = self._full_url(details["image"])

            desc_elem = soup.select_one(".max-3-line") or soup.select_one("div.uk-margin p")
            desc = ""
            if desc_elem:
                desc = desc_elem.get_text(" ", strip=True)

            genre_nodes = soup.select("a[href*='/genre/'], a[href*='/genres/']")
            tags = []
            tags_seen = set()
            for a in genre_nodes:
                t = a.get_text(strip=True)
                if not t or t in tags_seen or t.lower() in {"all", "manga", "manhua", "manhwa"}:
                    continue
                tags_seen.add(t)
                tags.append(t)
            if tags:
                tag_text = ", ".join(tags)
                if desc:
                    desc = f"{desc}\n\nGenres: {tag_text}"
                else:
                    desc = f"Genres: {tag_text}"

            details["description"] = desc[:600]
        except Exception as exc:
            reraise_cloudflare(exc)

        return details


SCRAPER_CLASS = Likemanga
