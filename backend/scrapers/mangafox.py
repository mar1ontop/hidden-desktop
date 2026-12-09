import codecs
import json
import re

import requests

from .cache import cached
from ._cf import build_sessions, is_cloudflare_block
from ._http import is_blocked_literal_url, is_ssrf_blocked_url, make_soup
from ._errors import CloudflareBlockedError, SsrfBlockedError
from ._base import BaseHttpScraper


_FOX_COMIC_ID_RE = re.compile(r"""\bcomicid\s*=\s*["'](\d{1,20})["']""")
_WORD_RE = re.compile(r"\b\w+\b")
_FOX_IMAGECOUNT_RE = re.compile(r"imagecount\s*=\s*(\d+);")
_FOX_CHAPTERID_RE = re.compile(r"chapterid\s*=\s*(\d+);")
_FOX_NEWIMGS_RE = re.compile(r"var\s+newImgs\s*=\s*\[(.*?)\]")
_FOX_GUIDKEY_RE = re.compile(r"guidkey\s*=\s*(.*?);")
_FOX_PIX_RE = re.compile(r'var\s+pix\s*=\s*"([^"]*)"')
_FOX_PVALUE_RE = re.compile(r"var\s+pvalue\s*=\s*\[(.*?)\]")


def parse_mangafox_comments(payload, offset=0, limit=30):
    from ._comments import pack_comment_threads

    rows = _fox_comment_rows(payload)
    if rows is None:
        return {"supported": False, "comments": [], "has_more": False}
    parsed = []
    quotes = []
    for row in rows:
        item = _fox_comment_item(row)
        if not item:
            continue
        parsed.append(item)
        quotes.append(_fox_quote_id(row))
    by_key = {item["key"]: item for item in parsed}
    reply_to = {}
    for item, quote in zip(parsed, quotes):
        if quote and quote != item["key"] and quote in by_key:
            reply_to[item["key"]] = quote
    parents = []
    for item in parsed:
        parent_key = reply_to.get(item["key"], "")
        target = by_key.get(parent_key)
        if target is None or target["key"] in reply_to or target is item:
            item.setdefault("replies", [])
            parents.append(item)
            continue
        target.setdefault("replies", []).append({
            "key": item["key"],
            "author": item["author"],
            "text": item["text"],
            "likes": item["likes"],
        })
    return pack_comment_threads(parents, offset=offset, limit=limit, supported=True)


def _fox_comment_rows(payload):
    if isinstance(payload, list):
        return payload
    if isinstance(payload, dict):
        rows = payload.get("comments")
        if isinstance(rows, list):
            return rows
        return None
    if not isinstance(payload, str) or not payload.strip():
        return None
    text = payload.strip()
    if not text.startswith(("[", "{")):
        return None
    try:
        data = json.loads(text)
    except Exception:
        return None
    if isinstance(data, list):
        return data
    if isinstance(data, dict) and isinstance(data.get("comments"), list):
        return data["comments"]
    return None


def _fox_comment_item(row):
    from ._comments import _clamp_likes, _plain

    if not isinstance(row, dict):
        return None
    key = re.sub(r"[^A-Za-z0-9_-]", "", str(row.get("Id") if row.get("Id") is not None else ""))[:80]
    text = _plain(str(row.get("PostContent") or ""))
    if not key or not text:
        return None
    author = _plain(str(row.get("Poster") or "")) or "Reader"
    raw_likes = row.get("PraiseCount")
    if isinstance(raw_likes, bool):
        likes = 0
    elif isinstance(raw_likes, (int, float)) and raw_likes < 0:
        likes = 0
    elif isinstance(raw_likes, str) and re.fullmatch(r"-\d+", raw_likes.strip()):
        likes = 0
    else:
        likes = _clamp_likes(raw_likes)
    return {
        "key": key,
        "author": author[:80],
        "text": text,
        "likes": likes,
        "replies": [],
    }


def _fox_quote_id(row):
    """ToPostShowDataItems is the post this row quotes, not a child reply."""
    if not isinstance(row, dict):
        return ""
    quoted = row.get("ToPostShowDataItems")
    if not isinstance(quoted, list) or not quoted or not isinstance(quoted[0], dict):
        return ""
    return re.sub(r"[^A-Za-z0-9_-]", "", str(quoted[0].get("Id") or ""))[:80]


class MangaFox(BaseHttpScraper):
    SITE_TAG = "mangafox"
    BASE_URL = "https://fanfox.net"
    _MAX_CHAPTER_PAGE_COUNT = 600
    _UNPACK_MAX_WORDS = 10000
    _PACKED_EVAL_RE = re.compile(
        r"eval\(function\(p,a,c,k,e,d\).*?\}\('(.*?)'\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*'(.*?)'\.split",
        re.DOTALL,
    )

    def __init__(self):
        super().__init__()
        self.domain = self.BASE_URL
        try:
            self.session.close()
        except Exception:
            pass
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
        )
        self._sessions = [self.session]
        self.session.cookies.set("isAdult", "1", domain="fanfox.net")
        self.timeout = 8

    def _get_soup(self, url):
        r = self._get(url, timeout=self.timeout)
        if is_cloudflare_block(r):
            raise CloudflareBlockedError(f"Cloudflare blocked request for {url}")
        r.raise_for_status()
        return make_soup(r.text)

    def _manga_slug_from_href(self, href):
        href = (href or "").strip()
        if "/manga/" not in href:
            return None
        parts = [p for p in href.split("/") if p]
        try:
            idx = parts.index("manga")
        except ValueError:
            return None
        if idx + 1 >= len(parts):
            return None
        slug = parts[idx + 1]
        rest = parts[idx + 2 :]
        if not slug or slug.endswith(".html"):
            return None
        if rest:
            first = rest[0].lower()
            if first.startswith("c") and first[1:].replace("_", "").isdigit():
                return None
            if any(seg.endswith(".html") for seg in rest):
                return None
        return slug

    def _extract_cards(self, soup, container_selector):
        cards = []
        seen = set()
        container = soup.select_one(container_selector)
        if not container:
            return cards
        for li in container.select("li"):
            mid = None
            title = None
            title_a = li.select_one(
                ".manga-list-4-item-title a, .manga-list-1-item-title a, .manga-list-2-item-title a"
            )
            if title_a:
                mid = self._manga_slug_from_href(title_a.get("href"))
                title = (title_a.get("title") or title_a.get_text(strip=True) or "").strip()
            if not mid:
                for a in li.select("a[href*='/manga/']"):
                    slug = self._manga_slug_from_href(a.get("href"))
                    if not slug:
                        continue
                    mid = slug
                    candidate = (a.get("title") or a.get_text(strip=True) or "").strip()
                    low = candidate.lower()
                    if candidate and not low.startswith("ch.") and "more updates" not in low:
                        title = candidate
                        break
            if not mid or mid in seen:
                continue
            seen.add(mid)
            if not title:
                title = mid.replace("_", " ").title()

            img = li.select_one(
                "img.manga-list-4-cover, img.manga-list-1-cover, img.manga-list-2-cover, img.manga-list-3-cover, img"
            )
            image = img.get("src", "") if img else ""
            if image.startswith("//"):
                image = "https:" + image
            elif image.startswith("/"):
                image = self.domain + image

            cards.append({
                "id": mid,
                "mangaId": mid,
                "title": title,
                "image": image,
            })
        return cards

    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            url = f"{self.domain}/search?k={requests.utils.quote(query.strip())}"
            soup = self._get_soup(url)
            cards = []
            seen = set()
            for a in soup.select("a[href*='/manga/']"):
                href = a.get("href", "")
                mid = self._manga_slug_from_href(href)
                if not mid or mid in seen:
                    continue
                seen.add(mid)
                title = a.get_text(strip=True) or a.get("title", mid)
                if title.lower().startswith("ch."):
                    continue
                img = a.select_one("img")
                image = img.get("src", "") if img else ""
                if image.startswith("//"):
                    image = "https:" + image
                elif image.startswith("/"):
                    image = self.domain + image
                cards.append({"id": mid, "mangaId": mid, "title": title, "image": image})
            return cards[:40]
        except Exception:
            return []

    @cached("mangafox_home_v3", ttl_seconds=7200)
    def get_home_page_sections(self):
        try:
            soup = self._get_soup(self.domain)
            updated = self._extract_cards(soup, "div.manga-list-4")
            popular = self._extract_cards(soup, "div.manga-list-1")
            
            if len(updated) < 5:
                all_cards = []
                seen = set()
                for a in soup.select("a[href*='/manga/']"):
                    href = a.get("href", "")
                    mid = self._manga_slug_from_href(href)
                    if not mid or mid in seen:
                        continue
                    seen.add(mid)
                    title = a.get_text(strip=True) or a.get("title", mid)
                    if title.lower().startswith("ch."):
                        continue
                    img = a.select_one("img")
                    image = img.get("src", "") if img else ""
                    if image.startswith("//"):
                        image = "https:" + image
                    elif image.startswith("/"):
                        image = self.domain + image
                    all_cards.append({"id": mid, "mangaId": mid, "title": title, "image": image})
                updated = all_cards[:40]
                popular = all_cards[:20]
            
            return {
                "updated": updated[:40],
                "popular": popular[:40]
            }
        except CloudflareBlockedError:
            raise
        except Exception:
            return {"updated": [], "popular": []}

    def get_manga_details(self, manga_id):
        try:
            url = f"{self.domain}/manga/{manga_id}"
            soup = self._get_soup(url)
            title_el = soup.select_one(".detail-info-right-title-font")
            if not title_el:
                title_el = soup.select_one("h1, .detail-info h1")
            title = title_el.get_text(strip=True) if title_el else manga_id
            desc = ""
            for p in soup.select("p, .detail-info p"):
                t = p.get_text(strip=True)
                if len(t) > 30:
                    desc = t[:500]
                    break
            
            genre_selectors = [
                ".detail-info-right-tag a",
                ".detail-info-right-say a[href*='/directory/']",
                ".detail-info-right-say a[href*='/search?genres=']"
            ]
            tags = []
            for sel in genre_selectors:
                for a in soup.select(sel):
                    t = a.get_text(strip=True)
                    if t and t not in tags:
                        tags.append(t)
            if tags:
                tag_text = ", ".join(tags)
                if desc:
                    desc = f"{desc}\n\nGenres: {tag_text}"
                else:
                    desc = f"Genres: {tag_text}"
            
            img = soup.select_one("img.detail-cover, .manga-cover img, .detail-info-cover img")
            image = (img.get("data-src") or img.get("src") or "") if img else ""
            if image.startswith("//"):
                image = "https:" + image
            elif image.startswith("/"):
                image = self.domain + image
            return {
                "id": manga_id,
                "title": title,
                "description": desc[:600],
                "image": image,
            }
        except Exception:
            return {"id": manga_id, "title": manga_id, "description": "", "image": ""}

    def get_chapters(self, manga_id):
        try:
            url = f"{self.domain}/manga/{manga_id}"
            soup = self._get_soup(url)
            prefix = f"/manga/{manga_id}/"
            anchors = soup.select("a[href*='/manga/" + manga_id + "/']")
            seen = set()
            uniq = []
            for a in reversed(anchors):
                href = (a.get("href") or "").strip()
                if prefix not in href:
                    continue
                cid = href.split(prefix, 1)[1].strip("/")
                if not cid or cid in seen:
                    continue
                seen.add(cid)
                name = a.get_text(strip=True) or cid
                uniq.append({"id": cid, "name": name})
            return uniq[:150]
        except Exception:
            return []

    def _unpack(self, p, a, c, k):
        try:
            a = int(a)
            c = int(c)
        except (TypeError, ValueError):
            return p
        if a < 2 or c < 1:
            return p
        c = min(c, self._UNPACK_MAX_WORDS)

        def baseN(num, b):
            res = ""
            while num:
                num, r = divmod(num, b)
                res = "0123456789abcdefghijklmnopqrstuvwxyz"[r] + res
            return res or "0"

        def e_func(c_val):
            digits = []
            while c_val >= a:
                mod = c_val % a
                digits.append(chr(mod + 29) if mod > 35 else baseN(mod, 36))
                c_val = int(c_val / a)
            mod = c_val % a
            digits.append(chr(mod + 29) if mod > 35 else baseN(mod, 36))
            return "".join(reversed(digits))

        d = {}
        for i in range(c):
            key = e_func(i)
            val = k[i] if i < len(k) and k[i] else key
            d[key] = val

        def replacement(match):
            word = match.group(0)
            return d.get(word, word)

        return _WORD_RE.sub(replacement, p)

    def _decode_packed_eval(self, text):
        match = self._PACKED_EVAL_RE.search(text)
        if not match:
            return None
        payload = codecs.decode(match.group(1), "unicode_escape")
        return self._unpack(
            payload,
            int(match.group(2)),
            int(match.group(3)),
            match.group(4).split('|'),
        )

    def get_chapter_details(self, manga_id, chapter_id):
        try:
            chapter_token = str(chapter_id or "").strip()
            if chapter_token.endswith(".html"):
                url = f"{self.domain}/manga/{manga_id}/{chapter_token}"
            else:
                url = f"{self.domain}/manga/{manga_id}/{chapter_token}/1.html"
            
            if not url or is_blocked_literal_url(url) or is_ssrf_blocked_url(url):
                raise SsrfBlockedError("internal or invalid host blocked")
            r = self.session.get(url, timeout=self.timeout)
            if is_cloudflare_block(r):
                raise CloudflareBlockedError(f"Cloudflare blocked request for {url}")
            r.raise_for_status()
            html = r.text

            m_ic = _FOX_IMAGECOUNT_RE.search(html)
            m_cid = _FOX_CHAPTERID_RE.search(html)
            if not m_ic or not m_cid:
                return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}

            imagecount = int(m_ic.group(1))
            chapterid = int(m_cid.group(1))
            if imagecount < 1 or imagecount > self._MAX_CHAPTER_PAGE_COUNT:
                return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}

            decoded = self._decode_packed_eval(html)
            if decoded is None:
                return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}

            pages = []
            seen_pages = set()
            m_imgs = _FOX_NEWIMGS_RE.search(decoded)
            if m_imgs:
                urls = re.findall(r"['\"]([^'\"]+)['\"]", m_imgs.group(1))
                for val in urls:
                    if not val:
                        continue
                    full_url = val
                    if full_url.startswith("//"):
                        full_url = "https:" + full_url
                    if full_url in seen_pages:
                        continue
                    seen_pages.add(full_url)
                    pages.append(full_url)
                    if len(pages) >= self._MAX_CHAPTER_PAGE_COUNT:
                        break
                if pages:
                    return {
                        "mangaId": manga_id,
                        "chapterId": chapter_id,
                        "pages": pages,
                    }

            m_key = _FOX_GUIDKEY_RE.search(decoded)
            if not m_key:
                return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}

            guid_expr = m_key.group(1)
            guidkey = "".join(re.findall(r"'([^']*)'", guid_expr))

            base_ashx_url = url.split("1.html")[0] if "1.html" in url else url.rsplit("/", 1)[0] + "/"
            
            from .async_http import parallel_map

            def fetch_page_data(p_idx):
                api_url = f"{base_ashx_url}chapterfun.ashx?cid={chapterid}&page={p_idx}&key={guidkey}"
                try:
                    resp = self._get(api_url, timeout=self.timeout)
                    resp_text = resp.text
                    decoded_resp = self._decode_packed_eval(resp_text)
                    if decoded_resp is None:
                        return []
                    
                    m_pix = _FOX_PIX_RE.search(decoded_resp)
                    m_pvalue = _FOX_PVALUE_RE.search(decoded_resp)
                    
                    urls = []
                    if m_pix and m_pvalue:
                        pix = m_pix.group(1)
                        if pix.startswith("//"):
                            pix = "https:" + pix
                        pvalue = re.findall(r'"([^"]*)"', m_pvalue.group(1))
                        
                        for val in pvalue:
                            if not val:
                                continue
                            full_url = val if val.startswith("http") or val.startswith("//") else pix + val
                            if full_url.startswith("//"):
                                full_url = "https:" + full_url
                            urls.append(full_url)
                    return urls
                except Exception:
                    return []

            page_indices = list(range(1, imagecount + 1, 2))
            results = parallel_map(fetch_page_data, page_indices, max_workers=8)
            for urls in results:
                for full_url in urls:
                    if full_url in seen_pages:
                        continue
                    seen_pages.add(full_url)
                    pages.append(full_url)
                    if len(pages) >= self._MAX_CHAPTER_PAGE_COUNT:
                        break
                if len(pages) >= self._MAX_CHAPTER_PAGE_COUNT:
                    break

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
            [self.session],
            url,
            referer=f"{self.domain}/",
            origin=self.domain,
            site_hint=self.SITE_TAG,
            timeout=self.timeout,
        )

    def close(self):
        try:
            self.session.close()
        except Exception:
            pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._http import response_text

        slug = str(manga_id or "").strip().strip("/")
        unsupported = {"supported": False, "comments": [], "has_more": False}
        if not slug:
            return unsupported
        page_url = f"{self.domain}/manga/{slug}/"
        try:
            response = self._get(page_url)
        except CloudflareBlockedError:
            raise
        except Exception:
            return unsupported
        if is_cloudflare_block(response):
            raise CloudflareBlockedError("Cloudflare blocked request")
        page_html = response_text(response) or getattr(response, "text", "") or ""
        comic_match = _FOX_COMIC_ID_RE.search(page_html)
        if not comic_match:
            return unsupported
        comic_id = comic_match.group(1)
        headers = {
            "X-Requested-With": "XMLHttpRequest",
            "Accept": "text/plain, */*; q=0.01",
            "Referer": str(getattr(response, "url", "") or page_url),
        }
        collected = []
        seen_ids = set()
        saw_feed = False
        for page_no in range(1, 4):
            try:
                listed = self._get(
                    f"{self.domain}/pagerdata.ashx",
                    params={
                        "pageindex": str(page_no),
                        "pagesize": "10",
                        "mid": comic_id,
                        "t": "4",
                        "sort": "0",
                    },
                    headers=headers,
                )
            except CloudflareBlockedError:
                raise
            except Exception:
                if saw_feed:
                    break
                return unsupported
            if is_cloudflare_block(listed):
                raise CloudflareBlockedError("Cloudflare blocked request")
            body = response_text(listed) or getattr(listed, "text", "") or ""
            rows = _fox_comment_rows(body)
            if rows is None:
                if saw_feed:
                    break
                return unsupported
            saw_feed = True
            if not rows:
                break
            fresh = False
            for row in rows:
                key = str(row.get("Id") or "") if isinstance(row, dict) else ""
                if key and key in seen_ids:
                    continue
                if key:
                    seen_ids.add(key)
                collected.append(row)
                fresh = True
            if not fresh or len(collected) >= 30:
                break
        parsed = parse_mangafox_comments(collected, offset=offset, limit=limit)
        if not parsed.get("supported"):
            return unsupported
        try:
            counted = self._get(
                f"{self.domain}/post.ashx",
                params={"mid": comic_id, "type": "1", "action": "postcount"},
                headers=headers,
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            return parsed
        if is_cloudflare_block(counted):
            raise CloudflareBlockedError("Cloudflare blocked request")
        total_text = (response_text(counted) or getattr(counted, "text", "") or "").strip()
        if re.fullmatch(r"\d+", total_text):
            returned = sum(1 for row in parsed["comments"] if not row.get("parent_key"))
            if int(total_text) > returned:
                parsed["has_more"] = True
        return parsed
