import re

import requests

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import optimize_session, make_soup
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors

class MangaKatana:
    SITE_TAG = "mangakatana"

    def __init__(self):
        self.domain = "https://mangakatana.com"
        self.timeout = 10
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
        )
        self._sessions = [self.session]
        if self.session:
            optimize_session(self.session)

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _get_html(self, resp):
        try:
            txt = getattr(resp, "text", "") or ""
            if isinstance(txt, str) and (txt[:2] == "\x1f\x8b" or (len(txt) > 3 and "\x1f\x8b" in txt[:4])):
                raw = getattr(resp, "content", b"") or b""
                if isinstance(raw, (bytes, bytearray)) and raw[:2] == b"\x1f\x8b":
                    import gzip
                    raw = gzip.decompress(raw)
                if isinstance(raw, (bytes, bytearray)):
                    txt = raw.decode("utf-8", errors="replace")
                else:
                    txt = str(raw or "")
            return txt
        except Exception:
            return getattr(resp, "text", "") or ""

    def _get_soup(self, url):
        resp = self._request("GET", url)
        resp.raise_for_status()
        return make_soup(self._get_html(resp))

    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            url = f"{self.domain}/manga?search={requests.utils.quote(query.strip())}"
            soup = self._get_soup(url)
            cards = []
            seen = set()
            for item in soup.select("div.item"):
                a = item.select_one("h3.title a, .title a")
                if not a:
                    continue
                href = a.get("href", "")
                if "/manga/" not in href:
                    continue
                manga_part = href.split("/manga/", 1)[1].strip("/")
                mid = manga_part.split("/")[0]
                if not mid or mid in seen:
                    continue
                seen.add(mid)
                title = a.get_text(strip=True) or a.get("title", mid)
                img = item.select_one(".wrap_img img")
                image = img.get("src", "") if img else ""
                if image.startswith("/"):
                    image = self.domain + image
                cards.append({"id": mid, "mangaId": mid, "title": title, "image": image})
            return cards[:40]
        except Exception:
            return []

    @cached("mangakatana_home_v2", ttl_seconds=7200)
    def get_home_page_sections(self):
        try:
            soup = self._get_soup(self.domain)
            
            def _extract(container_selector):
                cards = []
                seen = set()
                select_query = f"{container_selector} div.item" if container_selector else "div.item"
                for item in soup.select(select_query):
                    a = item.select_one("h3.title a, .title a")
                    if not a:
                        continue
                    href = a.get("href", "")
                    if not href:
                        continue
                    if "/manga/" not in href:
                        continue
                    manga_part = href.split("/manga/", 1)[1].strip("/")
                    mid = manga_part.split("/")[0]
                    if not mid or mid in seen:
                        continue
                    seen.add(mid)
                    title = a.get_text(strip=True) or mid
                    img = item.select_one(".wrap_img img")
                    image = img.get("src", "") if img else ""
                    if image.startswith("/"):
                        image = self.domain + image
                    cards.append({"id": mid, "mangaId": mid, "title": title, "image": image})
                return cards

            updated = _extract("#hot_update")
            popular = _extract("#hot_book")
            
            if not updated:
                updated = _extract("")[:40]
            if not popular:
                popular = updated[:20]

            return {"updated": updated[:40], "popular": popular[:40]}
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"updated": [], "popular": []}

    def get_manga_details(self, manga_id):
        try:
            url = f"{self.domain}/manga/{manga_id}"
            soup = self._get_soup(url)
            title_node = soup.select_one("h1, .title, .manga-title")
            title = title_node.get_text(strip=True) if title_node else manga_id
            desc = ""
            for p in soup.select("p, .description, .summary"):
                t = p.get_text(strip=True)
                if len(t) > 20:
                    desc = t[:500]
                    break
            img = soup.select_one("img.cover, .manga-cover img, img[src*='cover']")
            image = img.get("src", "") if img else ""
            if image.startswith("/"):
                image = self.domain + image
            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(soup, ["a[href*='/genre/']", ".genres a"]),
                from_ld_json(soup),
            )
            desc = append_marker(desc, tags, max_chars=0)
            return {
                "id": manga_id,
                "title": title,
                "description": desc,
                "image": image,
            }
        except Exception:
            return {"id": manga_id, "title": manga_id, "description": "", "image": ""}

    def get_chapters(self, manga_id):
        try:
            url = f"{self.domain}/manga/{manga_id}"
            soup = self._get_soup(url)
            chs = []
            for a in soup.select("a[href]"):
                href = a.get("href", "") or ""
                t = a.get_text(strip=True) or ""
                if f"/{manga_id}/" not in href:
                    continue
                if (
                    "/chapter" not in href.lower()
                    and "chapter" not in t.lower()
                    and not any(c in href for c in ["/c", "/fc"])
                ):
                    continue
                cid = href.rstrip("/").split("/")[-1]
                name = t or cid
                if cid and name:
                    chs.append({"id": cid, "name": name})
            seen = set()
            uniq = []
            for c in chs:
                if c["id"] not in seen:
                    seen.add(c["id"])
                    uniq.append(c)
            uniq.reverse()
            return uniq[:100]
        except Exception:
            return []

    def get_chapter_details(self, manga_id, chapter_id):
        try:
            url = f"{self.domain}/manga/{manga_id}/{chapter_id}"
            resp = self._request(
                "GET",
                url,
                headers={"Referer": f"{self.domain}/manga/{manga_id}"},
            )
            resp.raise_for_status()
            html = self._get_html(resp)
            pages = []
            seen = set()

            def _append(raw):
                value = (raw or "").strip()
                if not value or value.startswith("data:image") or value in {"#", "javascript:void(0)"}:
                    return
                if value.startswith("//"):
                    value = f"https:{value}"
                elif value.startswith("/"):
                    value = f"{self.domain}{value}"
                lowered = value.lower()
                if not value.startswith(("http://", "https://")):
                    return
                if "logo" in lowered or "/static/" in lowered or value in seen:
                    return
                seen.add(value)
                pages.append(value)

            soup = make_soup(html)
            for img in soup.select("#single img, .chapter_img img, .manga-reader img, img"):
                _append(img.get("data-src") or img.get("data-original") or img.get("src"))

            for match in re.finditer(r"var\s+\w+\s*=\s*(\[[^\]]+\])", html):
                arr_str = match.group(1)
                for u in re.findall(r"['\"](https?://[^'\"]+)['\"]", arr_str):
                    if "token" in u or re.search(r"\.(?:webp|png|jpe?g)(?:\?|$)", u, re.I):
                        _append(u)

            if not pages:
                for u in re.findall(
                    r"https?://[^\"'<>\s]+\.(?:webp|png|jpe?g)(?:\?[^\"'<>\s]*)?",
                    html,
                    flags=re.IGNORECASE,
                ):
                    _append(u)

            return {
                "mangaId": manga_id,
                "chapterId": chapter_id,
                "pages": pages,
            }
        except Exception:
            return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}

    def download_image(self, url):
        from ._cf import download_image_with_sessions

        return download_image_with_sessions(
            self._sessions,
            (url or "").split("#", 1)[0],
            referer=f"{self.domain}/",
            origin=self.domain,
            timeout=self.timeout,
            site_hint=self.SITE_TAG,
        )

    def close(self):
        for sess in list(getattr(self, "_sessions", []) or [getattr(self, "session", None)]):
            if sess is None:
                continue
            try:
                sess.close()
            except Exception:
                pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._get_soup(f"{self.domain}/manga/{slug}"), offset=offset, limit=limit)


SCRAPER_CLASS = MangaKatana
