"""English light-novel source. Chapter payload is text."""

from __future__ import annotations

import re
from urllib.parse import urlparse

from ._ln_html import HtmlLightNovelScraper


_CHAPTER_LABEL = re.compile(
    r"^(?:\d+\s+)?(?P<label>Chapter\s+\d+\b)"
    r"(?::\s*(?P<title>.*?))?"
    r"(?:\s+\d+)?"
    r"(?:\s+\d+\s+(?:second|minute|hour|day|week|month|year)s?\s+ago)?"
    r"\s*$",
    re.IGNORECASE,
)
_BUTTON = re.compile(r"^(read(?:\s+now)?|start|continue|latest)$", re.IGNORECASE)
_NUM_ONLY = re.compile(r"^\d+$")


class NovelFire(HtmlLightNovelScraper):
    SITE_TAG = "novelfire"
    BASE_URL = "https://novelfire.net"
    ADULT = False
    HOME_PATHS = (
        "/latest-release-novels",
        "/genre-fantasy/sort-popular/status-all/all-novel",
        "/ranking",
    )

    def _is_series_path(self, path: str) -> bool:
        low = (path or "").lower().rstrip("/")
        if low.endswith("/chapters"):
            return False
        return super()._is_series_path(path)

    def _is_same_series_list(self, url: str, series_id: str) -> bool:
        series = (series_id or "").split("?", 1)[0].strip("/")
        path = (urlparse(url).path or "").strip("/")
        if series and path == f"{series}/chapters" and self._same_site(url):
            return True
        return super()._is_same_series_list(url, series_id)

    def _chapter_index_url(self, soup) -> str:
        for _anchor, url in self._iter_links(soup):
            if urlparse(url).path.rstrip("/").lower().endswith("/chapters"):
                return url
        return super()._chapter_index_url(soup)

    def _chapter_name(self, node, ident: str) -> str:
        name = super()._chapter_name(node, ident)
        match = _CHAPTER_LABEL.match(name)
        if match is not None:
            title = _NUM_ONLY.sub("", (match.group("title") or "").strip(" -:")).strip()
            label = re.sub(r"^chapter", "Chapter", match.group("label"), count=1, flags=re.IGNORECASE)
            if title:
                return f"{label}: {title}"[:180]
            return label[:180]
        slug = (ident or "").split("/")[-1].split("?")[0]
        number = re.fullmatch(r"chapter-(\d+)", slug, re.IGNORECASE)
        if number and (_BUTTON.match(name) or len(name) < 2):
            return f"Chapter {int(number.group(1))}"
        return name


SCRAPER_CLASS = NovelFire
