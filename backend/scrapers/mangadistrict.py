from ._madara import MadaraScraper
from .cache import cached


class MangaDistrict(MadaraScraper):

    SITE_TAG = "mangadistrict"

    def __init__(self):
        super().__init__(
            base_url="https://mangadistrict.com",
            chapter_endpoint=1,
            directory_path="series",
            site_tag="mangadistrict",
        )

    def _get_image(self, img_tag):
        if img_tag:
            for attr in ("data-default-src", "data-mature-static", "data-src", "data-lazy-src"):
                value = (img_tag.get(attr) or "").strip()
                if value and not value.startswith("data:image"):
                    if value.startswith("//"):
                        value = "https:" + value
                    return value
        return super()._get_image(img_tag)

    def get_chapter_details(self, manga_id, chapter_id):
        result = super().get_chapter_details(manga_id, chapter_id)
        pages = [
            url
            for url in (result.get("pages") or [])
            if "/assets/publication/" not in (url or "").lower()
        ]
        result["pages"] = pages
        return result

    @cached("mangadistrict_home_v2", ttl_seconds=7200)
    def get_home_page_sections(self):
        sections = super().get_home_page_sections()
        if len(sections.get("updated", [])) >= 24:
            return sections

        try:
            soup = self._get_soup(f"{self.base_url}/manga/?m_orderby=latest")
            cards = self._extract_cards_from_soup(soup, limit=48)
            if len(cards) > len(sections.get("updated", [])):
                sections["updated"] = cards
                sections["popular"] = cards[: min(15, len(cards))]
        except Exception:
            pass

        return sections


SCRAPER_CLASS = MangaDistrict
