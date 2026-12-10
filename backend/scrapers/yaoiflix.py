import re

from .cache import cached
from ._errors import reraise_cloudflare
from ._madara_site import MadaraSiteScraper
from ._time_utils import append_release_label

_BOLUM_NUM_RE = re.compile(r"bolum-(\d+)", re.I)
_BOLUM_SLUG_RE = re.compile(r"^[a-z0-9][a-z0-9-]{0,120}$")
_CHAPTER_DATE_RE = re.compile(r"(\d{1,2}[./-]\d{1,2}[./-]\d{2,4})")


class Yaoiflix(MadaraSiteScraper):
    SITE_TAG = "yaoiflix"
    DOMAIN = "https://yaoiflix.nl"

    @cached("get_chapters_v2", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/").lower()
        chapters = []
        if slug:
            try:
                resp = self._request("GET", f"{self.domain}/manga/{slug}/")
                soup = self._soup(self._body(resp))
                seen = set()
                for anchor in soup.select('a[href*="/bolum-"]'):
                    href = (anchor.get("href") or "").strip().rstrip("/")
                    href_low = href.lower()
                    if f"/manga/{slug}/" not in href_low and not href_low.startswith("/manga/"):
                        continue
                    chapter_slug = href_low.split("/")[-1]
                    if not _BOLUM_SLUG_RE.fullmatch(chapter_slug) or chapter_slug in seen:
                        continue
                    seen.add(chapter_slug)
                    num = _BOLUM_NUM_RE.search(chapter_slug)
                    name = f"Chapter {num.group(1)}" if num else chapter_slug
                    text = anchor.get_text(" ", strip=True)
                    date_text = ""
                    date_match = _CHAPTER_DATE_RE.search(text or "")
                    if date_match:
                        date_text = date_match.group(1)
                    chapters.append(
                        {"id": chapter_slug, "name": append_release_label(name, date_text)}
                    )
            except Exception as ex:
                if self._is_protection_error(ex):
                    raise
        if chapters:
            return chapters
        return super().get_chapters(manga_id)

    def get_chapter_details(self, manga_id, chapter_id):
        slug = (manga_id or "").strip().strip("/")
        chapter_slug = (chapter_id or "").strip().strip("/")
        pages: list[str] = []
        if slug and chapter_slug:
            try:
                resp = self._request(
                    "GET", f"{self.domain}/manga/{slug}/{chapter_slug}/"
                )
                soup = self._soup(self._body(resp))
                seen = set()
                for img in soup.select("img[src]"):
                    src = (img.get("src") or "").strip()
                    if not src or "/bolum-" not in src.lower():
                        continue
                    if src.startswith("//"):
                        src = "https:" + src
                    elif src.startswith("/"):
                        src = self._full_url(src)
                    low = src.lower()
                    if not low.startswith(("http://", "https://")):
                        continue
                    if "placeholder" in low or "blank.gif" in low or low.startswith("data:image/"):
                        continue
                    if src in seen:
                        continue
                    seen.add(src)
                    pages.append(src)
            except Exception as ex:
                reraise_cloudflare(ex)
                if self._is_protection_error(ex):
                    raise
        if pages:
            return {"id": chapter_id, "mangaId": manga_id, "pages": pages}
        return super().get_chapter_details(manga_id, chapter_id)

    def get_series_comments(self, manga_id, offset=0, limit=30):
        # Series pages carry no comment list and no public comment read.
        # The fetch stays so transport blocks (Cloudflare) still propagate.
        slug = (manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        self._request("GET", f"{self.domain}/manga/{slug}/")
        return {"supported": False, "comments": [], "has_more": False}


SCRAPER_CLASS = Yaoiflix
