from .cache import cached
from ._base import BaseHttpScraper


class MangaDex(BaseHttpScraper):
    SITE_TAG = "mangadex"
    BASE_URL = "https://api.mangadex.org"
    MAX_CHAPTERS = 300
    CHAPTER_PAGE_SIZE = 100

    def __init__(self):
        super().__init__()
        self.session.headers.update({
            "User-Agent": "NF10-MangaDexScraper/1.0 (compatible)",
            "Accept": "application/json",
        })
        self.timeout = 8

    def _get(self, path, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        r = super()._get(path, **kwargs)
        r.raise_for_status()
        return r.json()

    def _cover_from_item(self, item):
        mid = item.get("id")
        cover = ""
        for rel in item.get("relationships", []):
            if rel.get("type") == "cover_art":
                fname = rel.get("attributes", {}).get("fileName")
                if fname and mid:
                    cover = f"https://uploads.mangadex.org/covers/{mid}/{fname}.256.jpg"
                break
        return cover

    def _card_from_item(self, item):
        attr = item.get("attributes", {})
        mid = item.get("id")
        title = attr.get("title", {}).get("en") or next(iter(attr.get("title", {}).values()), mid)
        return {
            "id": mid,
            "mangaId": mid,
            "title": title,
            "image": self._cover_from_item(item),
        }

    def search_manga(self, query):
        if not query or not query.strip():
            return []
        try:
            data = self._get("/manga", params={
                "title": query.strip(),
                "limit": 20,
                "order[relevance]": "desc",
                "includes[]": ["cover_art"],
            })
            results = []
            for item in data.get("data", []):
                card = self._card_from_item(item)
                if card.get("id"):
                    results.append(card)
            return results
        except Exception:
            return []

    @cached("mangadex_home_v3", ttl_seconds=14400)
    def get_home_page_sections(self):
        try:
            from concurrent.futures import ThreadPoolExecutor

            updated_params = {
                "limit": 12,
                "order[latestUploadedChapter]": "desc",
                "includes[]": ["cover_art"],
                "contentRating[]": ["safe", "suggestive", "erotica"],
            }
            popular_params = {
                "limit": 12,
                "order[followedCount]": "desc",
                "includes[]": ["cover_art"],
                "contentRating[]": ["safe", "suggestive", "erotica"],
            }
            with ThreadPoolExecutor(max_workers=2) as pool:
                fut_u = pool.submit(self._get, "/manga", params=updated_params)
                fut_p = pool.submit(self._get, "/manga", params=popular_params)
                updated_data = fut_u.result(timeout=25)
                popular_data = fut_p.result(timeout=25)

            updated = [
                self._card_from_item(item)
                for item in updated_data.get("data", [])
            ]
            popular = [
                self._card_from_item(item)
                for item in popular_data.get("data", [])
            ]
            return {"updated": updated, "popular": popular[:12]}
        except Exception:
            return {"updated": [], "popular": []}

    def get_manga_details(self, manga_id):
        try:
            data = self._get(f"/manga/{manga_id}", params={"includes[]": ["cover_art", "author", "artist"]})
            item = data.get("data", {})
            attr = item.get("attributes", {})
            title = attr.get("title", {}).get("en") or next(iter(attr.get("title", {}).values()), manga_id)
            desc = attr.get("description", {}).get("en") or ""
            
            tags = []
            demographic = attr.get("publicationDemographic")
            if demographic:
                tags.append(demographic.title())
            rating = attr.get("contentRating")
            if rating and rating != "safe":
                tags.append(rating.title())
            for tag in attr.get("tags", []):
                tname = tag.get("attributes", {}).get("name", {}).get("en")
                if tname and tname not in tags:
                    tags.append(tname)
            if tags:
                tag_text = ", ".join(tags)
                if desc:
                    desc = f"{desc}\n\nGenres: {tag_text}"
                else:
                    desc = f"Genres: {tag_text}"
            
            cover = ""
            for rel in item.get("relationships", []):
                if rel.get("type") == "cover_art":
                    fname = rel.get("attributes", {}).get("fileName")
                    if fname:
                        cover = f"https://uploads.mangadex.org/covers/{manga_id}/{fname}.512.jpg"
                    break
            return {
                "id": manga_id,
                "title": title,
                "description": desc[:600],
                "image": cover,
            }
        except Exception:
            return {"id": manga_id, "title": manga_id, "description": "", "image": ""}

    def get_chapters(self, manga_id):
        try:
            chapters = []

            first_data = self._get("/chapter", params={
                "manga": manga_id,
                "limit": self.CHAPTER_PAGE_SIZE,
                "offset": 0,
                "order[chapter]": "desc",
                "translatedLanguage[]": ["en"],
                "includes[]": ["scanlation_group"],
            })
            
            def parse_chapters_data(data):
                parsed = []
                for ch in data.get("data", []):
                    attr = ch.get("attributes", {})
                    ch_num = attr.get("chapter") or "?"
                    lang = attr.get("translatedLanguage", "??")
                    title = attr.get("title") or ""
                    name = f"Ch. {ch_num} [{lang.upper()}]" + (f" - {title}" if title else "")
                    parsed.append({
                        "id": ch.get("id"),
                        "name": name,
                    })
                return parsed

            chapters.extend(parse_chapters_data(first_data))
            
            total = first_data.get("total", 0)
            
            offsets = list(
                range(
                    self.CHAPTER_PAGE_SIZE,
                    min(self.MAX_CHAPTERS, total),
                    self.CHAPTER_PAGE_SIZE,
                )
            )
                
            if offsets:
                from .async_http import parallel_map
                
                def fetch_offset_data(offset):
                    try:
                        return self._get("/chapter", params={
                            "manga": manga_id,
                            "limit": self.CHAPTER_PAGE_SIZE,
                            "offset": offset,
                            "order[chapter]": "desc",
                            "translatedLanguage[]": ["en"],
                            "includes[]": ["scanlation_group"],
                        })
                    except Exception:
                        return {}
                
                results = parallel_map(fetch_offset_data, offsets, max_workers=len(offsets))
                for res in results:
                    chapters.extend(parse_chapters_data(res))

            def sort_key(c):
                try:
                    num = float(c["name"].split("Ch. ")[1].split(" ")[0]) if "Ch. " in c["name"] else 0
                    return -num
                except (IndexError, ValueError):
                    return 0
            chapters.sort(key=sort_key)
            return chapters[: self.MAX_CHAPTERS]
        except Exception:
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        try:
            data = self._get(f"/at-home/server/{chapter_id}")
            base = data.get("baseUrl", "")
            ch = data.get("chapter", {})
            hashv = ch.get("hash", "")
            pages = []
            for p in ch.get("data", []):
                pages.append(f"{base}/data/{hashv}/{p}")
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

    def download_image(self, url):
        from ._cf import download_image_with_sessions

        return download_image_with_sessions(
            [self.session],
            url,
            referer="https://mangadex.org/",
            origin="https://mangadex.org",
            site_hint=self.SITE_TAG,
            timeout=self.timeout,
        )

    def close(self):
        try:
            self.session.close()
        except Exception:
            pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        return {"supported": False, "comments": [], "has_more": False}
