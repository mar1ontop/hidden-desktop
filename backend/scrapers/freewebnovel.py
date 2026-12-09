"""English light-novel source. Chapter payload is text."""

import re

from ._ln_html import HtmlLightNovelScraper
from .cache import cached


_RULES_MARKER_RE = re.compile(
    r"(?im)^\s*(?:use arrow keys\s*\(or\s*a\s*/\s*d\)\s*to\s*prev/next\s*chapter|please read these rules before posting)\b.*$"
)
_RANGE_RE = re.compile(r"\bC\s*\.\s*(\d{1,6})\s*-\s*C\s*\.\s*(\d{1,6})\b", re.IGNORECASE)
_CHAPTER_PATH_RE = re.compile(r"^(?P<prefix>.+/chapter-)(?P<number>\d{1,6})$", re.IGNORECASE)


class Freewebnovel(HtmlLightNovelScraper):
    SITE_TAG = "freewebnovel"
    BASE_URL = "https://freewebnovel.com"
    ADULT = False

    def _prose(self, soup) -> str:
        prose = super()._prose(soup)
        # Freewebnovel appends its comment posting rules after chapter text in
        # some chapter templates, inside the same content container.
        marker = _RULES_MARKER_RE.search(prose)
        return prose[:marker.start()].rstrip() if marker else prose

    @cached(ttl_seconds=3600)
    def get_chapters(self, manga_id: str):
        chapters = super().get_chapters(manga_id)
        ident = (manga_id or "").strip().strip("/")
        soup = self._soup("/" + ident)

        ranges = []
        for option in soup.select("#indexselect option[value]"):
            label = self._clean_text(option.get_text(" "))
            match = _RANGE_RE.search(label)
            if match is None:
                continue
            first, last = (int(value) for value in match.groups())
            if first < 1 or last < first or last > 50_000:
                continue
            ranges.append((first, last))

        if not ranges:
            return chapters

        chapter_path = _CHAPTER_PATH_RE
        prefix = None
        existing = {}
        for chapter in chapters:
            found = chapter_path.match((chapter.get("id") or "").strip())
            if found is None:
                continue
            candidate = found.group("prefix")
            if prefix is not None and prefix != candidate:
                return chapters
            prefix = candidate
            existing[int(found.group("number"))] = chapter

        if prefix is None:
            return chapters

        # These ranges are the complete catalog; ordinary HTML contains only its first page and latest batch.
        complete = {}
        for first, last in ranges:
            for number in range(first, last + 1):
                complete[number] = existing.get(number, {
                    "id": f"{prefix}{number}",
                    "name": f"Chapter {number}",
                })
        if not complete:
            return chapters
        return list(complete.values())


SCRAPER_CLASS = Freewebnovel
