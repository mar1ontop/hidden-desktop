from ._madara import MadaraScraper
from .cache import cached
from ._errors import CloudflareBlockedError


class CoffeeManga(MadaraScraper):
    SITE_TAG = "coffeemanga"

    def __init__(self):
        super().__init__(
            base_url="https://coffeemanga.art",
            chapter_endpoint=2,
            directory_path="manga",
            site_tag="coffeemanga",
        )

    def _ajax_search_manga(self, query):
        return []

    @cached("coffeemanga_home_v2", ttl_seconds=7200)
    def get_home_page_sections(self):
        sections = super().get_home_page_sections()
        if len(sections.get("updated", [])) >= 24:
            return sections

        try:
            soup = self._get_soup(f"{self.base_url}/{self.directory_path}/?m_orderby=latest")
            cards = self._extract_cards_from_soup(soup, limit=48)
            if len(cards) > len(sections.get("updated", [])):
                sections["updated"] = cards
                sections["popular"] = cards[: min(15, len(cards))]
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return sections

    def get_chapter_details(self, manga_id, chapter_id):
        try:
            url = f"{self.base_url}/{self.directory_path}/{manga_id}/{chapter_id}/"
            soup = self._get_soup(url)
            pages = []
            seen = set()
            for img in soup.select(
                "div.page-break img, .reading-content img, img.wp-manga-chapter-img, #readerarea img"
            ):
                src = self._get_image(img)
                if not src:
                    if img.get("srcset"):
                        try:
                            for item in str(img.get("srcset")).split(","):
                                token = item.strip()
                                if not token:
                                    continue
                                pieces = token.split()
                                src = pieces[0].strip()
                                if src and not src.startswith("data:image"):
                                    break
                        except Exception:
                            pass
                    if not src:
                        continue
                if src in seen:
                    continue
                low = src.lower()
                if "coffeemanga-note" in low or "note_result" in low:
                    continue
                seen.add(src)
                pages.append(src)
            return {
                "id": chapter_id,
                "mangaId": manga_id,
                "chapterId": chapter_id,
                "pages": pages,
            }
        except Exception:
            return {
                "id": chapter_id,
                "mangaId": manga_id,
                "chapterId": chapter_id,
                "pages": [],
            }


SCRAPER_CLASS = CoffeeManga
