import requests
from .cache import cached
from ._cf import request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import optimize_session, normalize_asset_url, is_non_content_image, make_soup
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors

class MangaFreak:
    SITE_TAG = "mangafreak"
    BASE_URL = "https://ww3.mangafreak.me"

    def __init__(self):
        self.session = requests.Session()
        optimize_session(self.session)
        self.base = self.BASE_URL
        self.domain = self.BASE_URL
        self.session.headers.update({
            "User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36",
            "Referer": f"{self.BASE_URL}/",
        })
        self.timeout = 8

    def _get_soup(self, url):
        r = request_with_fallback(
            [self.session], "GET", url, timeout=self.timeout,
            _site_hint=self.SITE_TAG,
        )
        r.raise_for_status()
        return make_soup(r.text)

    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            url = f"{self.base}/Find/{requests.utils.quote(query.strip())}"
            soup = self._get_soup(url)
            cards = []
            seen = set()
            for item in soup.select("div.manga_search_item"):
                a_title = item.select_one("h3 a[href*='/Manga/']")
                if not a_title:
                    continue
                href = a_title.get("href", "")
                mid = href.rstrip("/").split("/")[-1]
                if not mid or mid in seen:
                    continue
                seen.add(mid)
                title = a_title.get_text(strip=True) or mid.replace("_", " ")
                img = item.select_one("img")
                image = normalize_asset_url(img.get("src", "") if img else "", self.base)
                cards.append({"id": mid, "mangaId": mid, "title": title, "image": image})
            
            if not cards:
                for a in soup.select("a[href*='/Manga/']"):
                    href = a.get("href", "")
                    mid = href.rstrip("/").split("/")[-1]
                    if not mid or mid in seen:
                        continue
                    seen.add(mid)
                    title = a.get_text(strip=True) or mid.replace("_", " ")
                    img = a.select_one("img")
                    image = normalize_asset_url(img.get("src", "") if img else "", self.base)
                    cards.append({"id": mid, "mangaId": mid, "title": title, "image": image})

            return cards[:40]
        except Exception:
            return []

    @cached("mangafreak_home_v2", ttl_seconds=7200)
    def get_home_page_sections(self):
        try:
            soup = self._get_soup(f"{self.base}/")
            updated = []
            seen = set()
            for item in soup.select("div.latest_item"):
                name_a = item.select_one("a.name")
                if not name_a:
                    continue
                href = name_a.get("href", "")
                if "/Manga/" not in href:
                    continue
                mid = href.rstrip("/").split("/")[-1]
                if not mid or mid in seen:
                    continue
                seen.add(mid)
                title = name_a.get_text(strip=True) or mid.replace("_", " ")
                img_tag = item.select_one("a.image img")
                image = normalize_asset_url(img_tag.get("src", "") if img_tag else "", self.base)
                updated.append({"id": mid, "mangaId": mid, "title": title, "image": image})

            popular = []
            for item in soup.select("div.featured_item"):
                info_a = item.select_one("div.featured_item_info a[href*='/Manga/']")
                if not info_a:
                    continue
                href = info_a.get("href", "")
                mid = href.rstrip("/").split("/")[-1]
                if not mid or mid in seen:
                    continue
                seen.add(mid)
                title = info_a.get_text(strip=True) or mid.replace("_", " ")
                img_tag = item.select_one("div.featured_item_image img")
                image = normalize_asset_url(img_tag.get("src", "") if img_tag else "", self.base)
                popular.append({"id": mid, "mangaId": mid, "title": title, "image": image})

            if len(updated) < 5:
                fallback_cards = []
                for a in soup.select('a[href*="/Manga/"]'):
                    href = a.get("href", "")
                    if "/Manga/" not in href:
                        continue
                    mid = href.rstrip("/").split("/")[-1]
                    if not mid or mid in seen:
                        continue
                    seen.add(mid)
                    title = a.get_text(strip=True) or mid.replace("_", " ")
                    img = a.select_one("img")
                    image = normalize_asset_url(img.get("src", "") if img else "", self.base)
                    fallback_cards.append({"id": mid, "mangaId": mid, "title": title, "image": image})
                updated.extend(fallback_cards)
            
            if not popular:
                popular = updated[:40]

            return {"updated": updated[:40], "popular": popular[:40]}
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"updated": [], "popular": []}

    def get_manga_details(self, manga_id):
        try:
            soup = self._get_soup(f"{self.base}/Manga/{manga_id}")
            title_node = soup.select_one("h1, .title, h2")
            title = title_node.get_text(strip=True) if title_node else manga_id.replace("_", " ")
            desc = ""
            for p in soup.select("p, .description, .summary"):
                t = p.get_text(strip=True)
                if len(t) > 30:
                    desc = t[:500]
                    break
            img = soup.select_one("img[src*='manga'], .cover img, img.cover")
            image = img.get("src", "") if img else ""
            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
                from_ld_json(soup),
            )
            desc = append_marker(desc, tags, max_chars=0)
            return {"id": manga_id, "title": title, "description": desc, "image": image}
        except Exception:
            return {"id": manga_id, "title": manga_id.replace("_", " "), "description": "", "image": ""}

    def get_chapters(self, manga_id):
        try:
            soup = self._get_soup(f"{self.base}/Manga/{manga_id}")
            chs = []
            for a in soup.select("a[href*='/Read'], .chapter-list a, .chapters a"):
                href = a.get("href", "") or ""
                t = a.get_text(strip=True) or ""
                if "/Read" not in href and "chapter" not in (href + t).lower():
                    continue
                cid = href.rstrip("/").split("/")[-1] or t.replace(" ", "_")
                name = t or cid.replace("_", " ").title()
                if name and cid:
                    chs.append({"id": cid, "name": name})
            seen = set()
            uniq = []
            for c in chs:
                if c["id"] not in seen:
                    seen.add(c["id"])
                    uniq.append(c)
            return uniq[:150]
        except Exception:
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        try:
            token = chapter_id.strip("/")
            url = f"{self.base}/{token}"
            soup = self._get_soup(url)
            pages = []
            for img in soup.select("img[src*='mangas/'], .reader img, #reader img, img.chapter"):
                src = img.get("data-src") or img.get("src") or ""
                if not src or is_non_content_image(src):
                    continue
                src = normalize_asset_url(src, self.base)
                if not src.startswith("http"):
                    continue
                if src not in pages:
                    pages.append(src)
            return {"mangaId": manga_id, "chapterId": chapter_id, "pages": pages}
        except Exception:
            return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}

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
        return guarded_page_comments(lambda: self._get_soup(f"{self.base}/Manga/{slug}"), offset=offset, limit=limit)
