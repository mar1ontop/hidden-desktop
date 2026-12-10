import codecs
import json
import re
from urllib.parse import quote

from .cache import cached
from ._http import manga_slug_from_href, normalize_asset_url, make_soup
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError

_HERE_COMIC_ID_RE = re.compile(r"""\bcomicid\s*=\s*["'](\d{1,20})["']""")
_WORD_RE = re.compile(r"\b\w+\b")
_HERE_IMAGECOUNT_RE = re.compile(r"imagecount\s*=\s*(\d+);")
_HERE_CHAPTERID_RE = re.compile(r"chapterid\s*=\s*(\d+);")
_HERE_NEWIMGS_RE = re.compile(r"var\s+newImgs\s*=\s*\[(.*?)\]")
_HERE_GUIDKEY_RE = re.compile(r"guidkey\s*=\s*(.*?);")
_HERE_PIX_RE = re.compile(r'var\s+pix\s*=\s*"([^"]*)"')
_HERE_PVALUE_RE = re.compile(r"var\s+pvalue\s*=\s*\[(.*?)\]")
_CH_TITLE_RE = re.compile(r"^ch\.\d+", re.IGNORECASE)


def parse_mangahere_comments(payload, offset=0, limit=30):
    from ._comments import pack_comment_threads

    rows = _here_comment_rows(payload)
    if rows is None:
        return {"supported": False, "comments": [], "has_more": False}
    parsed = []
    quotes = []
    for row in rows:
        item = _here_comment_item(row)
        if not item:
            continue
        parsed.append(item)
        quotes.append(_here_quote_id(row))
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


def _here_comment_rows(payload):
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


def _here_comment_item(row):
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


def _here_quote_id(row):
    """ToPostShowDataItems is the post this row quotes, not a child reply."""
    if not isinstance(row, dict):
        return ""
    quoted = row.get("ToPostShowDataItems")
    if not isinstance(quoted, list) or not quoted or not isinstance(quoted[0], dict):
        return ""
    return re.sub(r"[^A-Za-z0-9_-]", "", str(quoted[0].get("Id") or ""))[:80]


class MangaHere:
    SITE_TAG = "mangahere"
    _UNPACK_MAX_WORDS = 10000

    _PACKED_EVAL_RE = re.compile(
        r"eval\(function\(p,a,c,k,e,d\).*?\}\('(.*?)'\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*'(.*?)'\.split",
        re.DOTALL,
    )

    def __init__(self):
        self.domain = "https://www.mangahere.cc"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            self.SITE_TAG,
            f"{self.domain}/",
            use_cloudscraper=True,
        )
        self._sessions = [s for s in (self.cf_session, self.session) if s is not None]

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        kwargs.setdefault("_site_hint", self.SITE_TAG)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    def _get_soup(self, url):
        r = self._request("GET", url)
        r.raise_for_status()
        return make_soup(r.text)

    def _extract_cards(self, soup, container_selector):
        cards = []
        seen = set()
        container = soup.select_one(container_selector)
        if not container:
            return cards
        for li in container.select("li"):
            a = None
            mid = None
            for candidate in li.select("a[href*='/manga/']"):
                slug = manga_slug_from_href(candidate.get("href", ""))
                if slug:
                    a = candidate
                    mid = slug
                    break
            if not a or not mid or mid in seen:
                continue
            seen.add(mid)
            title = a.get("title", "")
            if not title:
                title_a = li.select_one(
                    ".manga-list-4-item-title a, .manga-list-1-item-title a, "
                    ".manga-list-2-item-title a, a[title]"
                )
                if title_a:
                    title = title_a.get("title", "") or title_a.get_text(strip=True)
            if not title or _CH_TITLE_RE.match(title):
                title = mid
            
            img = li.select_one(
                "img.manga-list-4-cover, img.manga-list-1-cover, img.manga-list-2-cover, "
                "img.manga-list-3-cover, img"
            )
            image = normalize_asset_url(img.get("src", "") if img else "", self.domain)
                
            cards.append({
                "id": mid,
                "mangaId": mid,
                "title": title,
                "image": image
            })
        return cards

    def search_manga(self, query):
        if not query or len(query.strip()) < 2:
            return []
        try:
            url = f"{self.domain}/search?k={quote(query.strip())}"
            soup = self._get_soup(url)
            cards = []
            seen = set()
            for a in soup.select("a[href*='/manga/']"):
                mid = manga_slug_from_href(a.get("href", ""))
                if not mid or mid in seen:
                    continue
                seen.add(mid)
                title = a.get("title") or a.get_text(strip=True) or mid
                if _CH_TITLE_RE.match(title):
                    continue
                img = a.select_one("img")
                image = normalize_asset_url(img.get("src", "") if img else "", self.domain)
                cards.append({"id": mid, "mangaId": mid, "title": title, "image": image})
            return cards[:40]
        except Exception:
            return []

    @cached("mangahere_home_v3", ttl_seconds=7200)
    def get_home_page_sections(self):
        try:
            soup = self._get_soup(self.domain)
            updated = self._extract_cards(soup, "div.manga-list-4")
            popular = self._extract_cards(soup, "div.manga-list-1")
            
            if len(updated) < 5:
                all_cards = []
                seen = set()
                for a in soup.select("a[href*='/manga/']"):
                    mid = manga_slug_from_href(a.get("href", ""))
                    if not mid or mid in seen:
                        continue
                    seen.add(mid)
                    title = a.get("title") or a.get_text(strip=True) or mid
                    if _CH_TITLE_RE.match(title):
                        continue
                    img = a.select_one("img")
                    image = normalize_asset_url(img.get("src", "") if img else "", self.domain)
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
            title_node = soup.select_one("h1, .detail-info h1")
            title = title_node.get_text(strip=True) if title_node else ""
            if not title:
                og_title = soup.select_one('meta[property="og:title"]')
                if og_title is not None and og_title.get("content"):
                    title = str(og_title["content"]).strip()
            if not title:
                # e.g. "<Title> Manga - Read <Title> Online at MangaHere"
                tab = soup.select_one("title")
                if tab is not None:
                    raw = tab.get_text(strip=True)
                    for marker in (" Manga - Read", " - Read ", " Online at "):
                        if marker in raw:
                            raw = raw.split(marker, 1)[0].strip()
                            break
                    title = raw
            if not title:
                title = manga_id
            desc = ""
            for p in soup.select("p, .detail-info p"):
                t = p.get_text(strip=True)
                if len(t) > 30:
                    desc = t[:500]
                    break
            img = soup.select_one("img.detail-cover, .manga-cover img, .detail-info-cover img")
            image = normalize_asset_url(
                (img.get("data-src") or img.get("src") or "") if img else "",
                self.domain,
            )
            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(
                    soup,
                    [
                        ".detail-info a[href*='genre']",
                        ".manga_detail a[href*='genre']",
                        "a[href*='/genre/']",
                    ],
                ),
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
            
            for sess in self._sessions:
                sess.headers["Referer"] = url

            r = self._request("GET", url)
            r.raise_for_status()
            html = r.text

            m_ic = _HERE_IMAGECOUNT_RE.search(html)
            m_cid = _HERE_CHAPTERID_RE.search(html)
            if not m_ic or not m_cid:
                return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}

            imagecount = int(m_ic.group(1))
            chapterid = int(m_cid.group(1))

            decoded = self._decode_packed_eval(html)
            if decoded is None:
                return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}

            pages = []
            seen_pages = set()
            m_imgs = _HERE_NEWIMGS_RE.search(decoded)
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
                if pages:
                    return {
                        "mangaId": manga_id,
                        "chapterId": chapter_id,
                        "pages": pages,
                    }

            m_key = _HERE_GUIDKEY_RE.search(decoded)
            if not m_key:
                return {"mangaId": manga_id, "chapterId": chapter_id, "pages": []}

            guid_expr = m_key.group(1)
            guidkey = "".join(re.findall(r"'([^']*)'", guid_expr))

            base_ashx_url = url.split("1.html")[0] if "1.html" in url else url.rsplit("/", 1)[0] + "/"
            
            from .async_http import parallel_map

            def fetch_page_data(p_idx):
                api_url = f"{base_ashx_url}chapterfun.ashx?cid={chapterid}&page={p_idx}&key={guidkey}"
                try:
                    resp = self._request("GET", api_url, headers={"Referer": url})
                    resp_text = resp.text
                    decoded_resp = self._decode_packed_eval(resp_text)
                    if decoded_resp is None:
                        return []
                    
                    m_pix = _HERE_PIX_RE.search(decoded_resp)
                    m_pvalue = _HERE_PVALUE_RE.search(decoded_resp)
                    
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
            url,
            referer=f"{self.domain}/",
            origin=self.domain,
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
        from ._comments import _raise_if_cloudflare
        from ._errors import CloudflareBlockedError
        from ._http import response_text

        slug = str(manga_id or "").strip().strip("/")
        unsupported = {"supported": False, "comments": [], "has_more": False}
        if not slug:
            return unsupported
        page_url = f"{self.domain}/manga/{slug}/"
        try:
            response = self._request("GET", page_url)
        except CloudflareBlockedError:
            raise
        except Exception:
            return unsupported
        _raise_if_cloudflare(response)
        page_html = response_text(response) or getattr(response, "text", "") or ""
        comic_match = _HERE_COMIC_ID_RE.search(page_html)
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
                listed = self._request(
                    "GET",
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
            _raise_if_cloudflare(listed)
            body = response_text(listed) or getattr(listed, "text", "") or ""
            rows = _here_comment_rows(body)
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
        parsed = parse_mangahere_comments(collected, offset=offset, limit=limit)
        if not parsed.get("supported"):
            return unsupported
        try:
            counted = self._request(
                "GET",
                f"{self.domain}/post.ashx",
                params={"mid": comic_id, "type": "1", "action": "postcount"},
                headers=headers,
            )
        except CloudflareBlockedError:
            raise
        except Exception:
            return parsed
        _raise_if_cloudflare(counted)
        total_text = (response_text(counted) or getattr(counted, "text", "") or "").strip()
        if re.fullmatch(r"\d+", total_text):
            returned = sum(1 for row in parsed["comments"] if not row.get("parent_key"))
            if int(total_text) > returned:
                parsed["has_more"] = True
        return parsed
