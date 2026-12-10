import re
from urllib.parse import quote_plus, urljoin

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import make_soup
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors


_MANGA_SLUG_RE = re.compile(r"/manga/([^/?#]+)/?")
_IMG_URL_RE = re.compile(r"https://[^\"'\s>]+\.(?:webp|png|jpe?g|avif)", re.IGNORECASE)


class KunManga:

    SITE_TAG = "kunmanga"

    def __init__(self):
        self.base_url = "https://www.kunmanga.co.uk"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.base_url}/",
            extra_cookie_names=("cf_cookies_kunmanga.com.json",),
        )
        self._sessions = [self.session]

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _get_soup(self, url):
        resp = self._request("GET", url)
        resp.raise_for_status()
        return make_soup(resp.text)

    def _normalize_image(self, src: str) -> str:
        src = (src or "").strip()
        if not src or src.startswith("data:image"):
            return ""
        if src.startswith("//"):
            src = "https:" + src
        elif src.startswith("/"):
            src = urljoin(self.base_url + "/", src.lstrip("/"))
        return src

    def _card_from_item(self, item, seen: set):
        a = item if item.name == "a" else item.select_one("a[href*='/manga/']")
        if not a:
            return None
        href = (a.get("href") or "").strip()
        match = _MANGA_SLUG_RE.search(href)
        if not match:
            return None
        mid = match.group(1)
        if not mid or mid in seen or "chapter" in href.lower():
            return None
        seen.add(mid)
        title = (a.get("title") or a.get_text(strip=True) or mid.replace("-", " ").title()).strip()
        img = item.select_one("img") if item.name != "a" else a.select_one("img")
        image = ""
        if img:
            image = self._normalize_image(
                img.get("data-src") or img.get("data-backup") or img.get("src") or ""
            )
        return {"id": mid, "mangaId": mid, "title": title, "image": image}

    def _extract_cards(self, soup, limit=40):
        cards = []
        seen = set()
        for item in soup.select(".manga-item, .item-summary, div.page-item-detail"):
            card = self._card_from_item(item, seen)
            if card:
                cards.append(card)
            if len(cards) >= limit:
                break
        return cards

    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            url = f"{self.base_url}/?s={quote_plus(query.strip())}"
            soup = self._get_soup(url)
            return self._extract_cards(soup, limit=30)
        except Exception:
            return []

    @cached("kunmanga_home_v2", ttl_seconds=7200)
    def get_home_page_sections(self):
        cards = []
        try:
            soup = self._get_soup(self.base_url)
            cards = self._extract_cards(soup, limit=40)
        except Exception:
            cards = []

        if not cards:
            for path in ("/manga/", "/?post_type=wp-manga"):
                try:
                    soup = self._get_soup(f"{self.base_url}{path}")
                    cards = self._extract_cards(soup, limit=40)
                    if cards:
                        break
                except CloudflareBlockedError:
                    raise
                except Exception:
                    continue

        if not cards:
            return {"updated": [], "popular": []}

        return {"updated": cards, "popular": cards[:20]}

    def get_manga_details(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        try:
            soup = self._get_soup(f"{self.base_url}/manga/{slug}")
            title_el = soup.select_one("h1")
            title = title_el.get_text(strip=True) if title_el else slug
            desc = ""
            for node in soup.select(".summary__content, .description, .manga-excerpt, p"):
                text = node.get_text(" ", strip=True)
                if len(text) > 40:
                    desc = text[:600]
                    break
            img = soup.select_one(".manga-cover img, .summary_image img, img[alt*='cover' i]")
            image = self._normalize_image(
                (img.get("data-src") or img.get("src") or "") if img else ""
            )
            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
                from_ld_json(soup),
            )
            desc = append_marker(desc, tags, max_chars=0)
            return {"id": slug, "title": title, "description": desc, "image": image}
        except Exception:
            return {"id": slug, "title": slug, "description": "", "image": ""}

    @cached("kunmanga_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = (manga_id or "").strip().strip("/")
        if not slug:
            return []
        try:
            soup = self._get_soup(f"{self.base_url}/manga/{slug}")
            chapters = []
            seen = set()
            pattern = re.compile(rf"/manga/{re.escape(slug)}/chapter-([^/?#]+)", re.I)
            for a in soup.select("a[href]"):
                href = (a.get("href") or "").strip()
                match = pattern.search(href)
                if not match:
                    continue
                cid = f"chapter-{match.group(1)}"
                if cid in seen:
                    continue
                name = a.get_text(strip=True) or cid.replace("-", " ").title()
                if name.lower() in ("read first", "read last"):
                    name = cid.replace("-", " ").title()
                seen.add(cid)
                chapters.append({"id": cid, "name": name})
            chapters.reverse()
            return chapters[:200]
        except Exception:
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        slug = (manga_id or "").strip().strip("/")
        chapter = (chapter_id or "").strip().strip("/")
        if not slug or not chapter:
            return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}
        if not chapter.startswith("chapter-"):
            chapter = f"chapter-{chapter}"
        try:
            soup = self._get_soup(f"{self.base_url}/manga/{slug}/{chapter}")
            pages = []
            seen = set()
            for img in soup.select(
                ".reading-content img, #readerarea img, .chapter-content img"
            ):
                src = self._normalize_image(
                    img.get("data-src") or img.get("data-backup") or img.get("src") or ""
                )
                if not src or src in seen:
                    continue
                low = src.lower()
                if "/thumb/" in low or "/logo" in low:
                    continue
                if not any(ext in low for ext in (".webp", ".png", ".jpg", ".jpeg", ".avif")):
                    continue
                seen.add(src)
                pages.append(src)

            if not pages:
                found = _IMG_URL_RE.findall(str(soup))
                for src in found:
                    if "/thumb/" in src.lower() or "/logo" in src.lower() or src in seen:
                        continue
                    seen.add(src)
                    pages.append(src)

            return {"mangaId": slug, "chapterId": chapter, "pages": pages}
        except Exception:
            return {"mangaId": slug, "chapterId": chapter, "pages": []}

    def download_image(self, url):
        from ._cf import download_image_with_sessions

        return download_image_with_sessions(
            self._sessions,
            url,
            referer=f"{self.base_url}/",
            origin=self.base_url,
            site_hint=self.SITE_TAG,
            timeout=self.timeout,
        )

    def close(self):
        for sess in self._sessions:
            try:
                sess.close()
            except Exception:
                pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import series_page_comments
        from ._errors import CloudflareBlockedError
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        try:
            soup = self._get_soup(f"{self.base_url}/manga/{slug}")
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"supported": False, "comments": [], "has_more": False}
        return series_page_comments(self._request, soup, self.base_url, offset=offset, limit=limit)
