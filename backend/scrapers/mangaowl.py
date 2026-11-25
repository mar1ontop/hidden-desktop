from ._madara import MadaraScraper


class Mangaowl(MadaraScraper):
    SITE_TAG = "mangaowl"

    def __init__(self):
        super().__init__(
            base_url="https://mangaowl.io",
            chapter_endpoint=1,
            directory_path="read-1",
            site_tag="mangaowl",
        )


SCRAPER_CLASS = Mangaowl
