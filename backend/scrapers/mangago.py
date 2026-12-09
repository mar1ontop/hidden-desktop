import base64
import re
from html import unescape
from urllib.parse import urljoin, urlparse

try:
    from Crypto.Cipher import AES as _AES
except Exception:
    _AES = None

from .cache import cached
from ._cf import build_sessions, request_with_fallback
from ._errors import CloudflareBlockedError
from ._http import is_non_content_image, make_soup, response_text
from ._genres import append_marker, first_nonempty, from_labeled_rows, from_ld_json, from_link_selectors

from ._time_utils import append_release_label, relative_time_label


_MAX_REN_JS_STATEMENTS = 500
_MAX_REN_VALUE_CHARS = 65536
_WS_RE = re.compile(r"\s+")
_DASH_RE = re.compile(r"[-_]+")
_NORM_RE = re.compile(r"[^a-z0-9]+")
_REN_SKIP_TOKENS = frozenset({"jQuery", "document", "getContext", "toDataURL", "getImageData", "width", "height"})
_LINE_COMMENT_RE = re.compile(r"//.*$")


class MangaGo:
    SITE_TAG = "mangago"

    _CHAPTER_LIST_LIMIT = 500
    _SPLIT_RE = re.compile(r"[a-zA-Z]+")
    _IMG_SRCS_RE = re.compile(r"""var\s+imgsrcs\s*=\s*['"]([a-zA-Z0-9+=/]+)['"]""")
    _KEY_RE = re.compile(r"""var\s+key\s*=\s*CryptoJS\.enc\.Hex\.parse\("([0-9a-zA-Z]+)"\)""")
    _IV_RE = re.compile(r"""var\s+iv\s*=\s*CryptoJS\.enc\.Hex\.parse\("([0-9a-zA-Z]+)"\)""")
    _KEY_LOC_RE = re.compile(r"""str\.charAt\(\s*(\d+)\s*\)""")
    _COLS_RE = re.compile(r"""var\s*widthnum\s*=\s*heightnum\s*=\s*(\d+);""")

    def __init__(self):
        self.domain = "https://www.mangago.me"
        self.timeout = 8
        self.session, self.cf_session, _ua = build_sessions(
            "mangago",
            f"{self.domain}/",
            use_cloudscraper=True,
        )
        self._sessions = [s for s in (self.cf_session, self.session) if s is not None]
        for sess in self._sessions:
            try:
                sess.cookies.set("_m_superu", "1", domain="mangago.me")
            except Exception:
                pass

    @staticmethod
    def _clean_text(value):
        text = unescape(str(value or ""))
        return _WS_RE.sub(" ", text).strip()

    @staticmethod
    def _humanize_slug(value):
        text = _DASH_RE.sub(" ", str(value or "")).strip()
        if not text:
            return "Untitled"
        return " ".join(part.capitalize() for part in text.split())

    def _full_url(self, path):
        value = self._clean_text(path)
        if not value:
            return ""
        if value.startswith("http://"):
            return "https://" + value[7:]
        if value.startswith("https://"):
            return value
        if value.startswith("//"):
            return f"https:{value}"
        return urljoin(f"{self.domain}/", value)

    def _request(self, method, url, **kwargs):
        kwargs.setdefault("timeout", self.timeout)
        return request_with_fallback(self._sessions, method, url, **kwargs)

    @staticmethod
    def _series_slug_from_href(href):
        href = str(href or "").strip()
        if "/read-manga/" not in href:
            return ""
        tail = href.split("/read-manga/", 1)[-1].strip("/")
        if not tail:
            return ""
        slug = tail.split("/", 1)[0].strip()
        if not slug or slug.lower() in {"search", "genre"}:
            return ""
        if "br_chapter" in slug:
            return ""
        return slug

    def _normalize_series_slug(self, manga_id):
        value = self._clean_text(manga_id)
        if not value:
            return ""

        if value.startswith("http://") or value.startswith("https://"):
            value = (urlparse(value).path or "").strip("/")

        parts = [part for part in value.strip("/").split("/") if part]
        if not parts:
            return ""

        if parts[0] == "read-manga" and len(parts) >= 2:
            return parts[1].lower()

        return parts[0].lower()

    def _normalize_chapter_token(self, series_slug, chapter_id):
        value = self._clean_text(chapter_id)
        if not value:
            return ""

        if value.startswith("http://") or value.startswith("https://"):
            path = (urlparse(value).path or "").strip("/")
            parts = [part for part in path.split("/") if part]
            if len(parts) >= 3 and parts[0] == "read-manga":
                return "/".join(parts[2:]).strip("/")
            return path

        value = value.strip("/")
        prefix = f"read-manga/{series_slug}/"
        if value.startswith(prefix):
            return value[len(prefix) :].strip("/")
        return value

    def _chapter_page_url(self, series_slug, chapter_token):
        token = self._normalize_chapter_token(series_slug, chapter_token)
        if not token:
            return ""
        if token.startswith("http://") or token.startswith("https://"):
            return self._full_url(token)
        return self._full_url(f"read-manga/{series_slug}/{token}")

    def _best_image_url(self, img):
        if img is None:
            return ""

        candidates = [
            img.get("data-cfsrc"),
            img.get("data-src"),
            img.get("data-lazy-src"),
            img.get("src"),
        ]
        srcset = (img.get("srcset") or "").strip()
        if srcset:
            candidates.append(srcset.split(",")[0].strip().split(" ")[0])

        for raw in candidates:
            value = self._clean_text(raw)
            if not value or value.startswith("data:image"):
                continue
            return self._full_url(value)
        return ""

    def _manga_from_listing_element(self, element):
        if element is None:
            return None

        link = element.select_one(".thm-effect") or element.select_one("a[href*='/read-manga/']")
        if link is None:
            return None

        href = self._clean_text(link.get("href"))
        slug = self._series_slug_from_href(href)
        if not slug:
            return None

        title = self._clean_text(link.get("title") or link.get_text(" ", strip=True))
        if not title:
            title = self._humanize_slug(slug)

        image_node = link.select_one("img") or element.select_one("img")
        return {
            "id": slug,
            "mangaId": slug,
            "title": title,
            "image": self._best_image_url(image_node),
        }

    def _extract_listing_cards(self, soup, selectors=None):
        cards = []
        seen = set()
        selector_list = selectors or [".updatesli", ".pic_list > li"]

        for selector in selector_list:
            for element in soup.select(selector):
                row = self._manga_from_listing_element(element)
                if not row:
                    continue
                manga_id = row.get("id")
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                cards.append(row)
        return cards

    def _fetch_genre_page(self, page, sortby):
        return self._request(
            "GET",
            f"{self.domain}/genre/all/{max(1, int(page or 1))}/",
            params={"f": "1", "o": "1", "sortby": sortby, "e": ""},
        )

    @staticmethod
    def _decode_sojson_v4(jsf):
        if not jsf.startswith("['sojson.v4']"):
            raise ValueError("Obfuscated code is not sojson.v4")
        args = MangaGo._SPLIT_RE.split(jsf[240 : len(jsf) - 59])
        return "".join(chr(int(part)) for part in args if part)

    @staticmethod
    def _aes_decrypt_zero_padding(ciphertext, key_hex, iv_hex):
        if _AES is None:
            raise RuntimeError("pycryptodome is required for MangaGo chapter decryption")
        cipher = _AES.new(bytes.fromhex(key_hex), _AES.MODE_CBC, bytes.fromhex(iv_hex))
        plain = cipher.decrypt(ciphertext)
        return plain.rstrip(b"\x00").decode("utf-8", errors="replace")

    @staticmethod
    def _unscramble_string(value, keys):
        chars = list(value)
        for step in reversed(keys):
            for i in range(len(chars) - 1, step - 1, -1):
                if i % 2 != 0:
                    chars[i - step], chars[i] = chars[i], chars[i - step]
        return "".join(chars)

    def _unscramble_image_list(self, image_list, js):
        img_list = image_list
        try:
            key_locations = list(
                dict.fromkeys(int(m.group(1)) for m in self._KEY_LOC_RE.finditer(js))
            )
            unscramble_key = [int(img_list[pos]) for pos in key_locations]
            for idx, pos in enumerate(key_locations):
                img_list = img_list[: pos - idx] + img_list[pos - idx + 1 :]
            img_list = self._unscramble_string(img_list, unscramble_key)
        except ValueError:
            pass
        return img_list

    @staticmethod
    def _extract_ren_js(chapter_js):
        block = (chapter_js or "").split("var renImg = function(img,width,height,id){", 1)
        if len(block) < 2:
            return ""
        body = block[1].split("key = key.split(", 1)[0]
        lines = []
        for line in body.split("\n"):
            if any(token in line for token in _REN_SKIP_TOKENS):
                continue
            lines.append(line.replace("img.src", "url"))
        return "\n".join(lines)

    @staticmethod
    def _safe_eval_ren_js(ren_js, urls):
        import ast

        if not ren_js or not urls:
            return {}
        cspic_urls = [u for u in urls if "cspiclink" in u]
        if not cspic_urls:
            return {}

        def eval_node(node, env):
            if isinstance(node, ast.Constant):
                return node.value
            if isinstance(node, ast.Name):
                return env.get(node.id, "")
            if isinstance(node, ast.BinOp):
                left = eval_node(node.left, env)
                right = eval_node(node.right, env)
                if isinstance(node.op, ast.Add):
                    return str(left) + str(right)
                if isinstance(node.op, ast.Sub) and isinstance(left, int) and isinstance(right, int):
                    return left - right
            if isinstance(node, ast.Subscript):
                v = eval_node(node.value, env)
                idx = eval_node(node.slice, env)
                if isinstance(v, str) and isinstance(idx, int) and 0 <= idx < len(v):
                    return v[idx]
                return ""
            if isinstance(node, ast.Call):
                if isinstance(node.func, ast.Name) and node.func.id == "replacePos":
                    args = [eval_node(a, env) for a in node.args]
                    if len(args) == 3 and isinstance(args[0], str) and isinstance(args[1], int):
                        pos = args[1]
                        s = args[0]
                        rep = str(args[2])
                        if 0 <= pos < len(s):
                            return s[:pos] + rep + s[pos + 1:]
                        return s
                elif isinstance(node.func, ast.Attribute) and isinstance(node.func.value, ast.Name):
                    obj = env.get(node.func.value.id, "")
                    method = node.func.attr
                    args = [eval_node(a, env) for a in node.args]
                    if isinstance(obj, str):
                        if method == "charAt" and len(args) >= 1 and isinstance(args[0], int):
                            idx = args[0]
                            return obj[idx] if 0 <= idx < len(obj) else ""
                        elif method == "substr" and len(args) >= 1 and isinstance(args[0], int):
                            start = max(0, len(obj) + args[0]) if args[0] < 0 else args[0]
                            length = args[1] if len(args) > 1 and isinstance(args[1], int) else len(obj)
                            return obj[start:start + max(0, length)]
                        elif method == "substring" and len(args) >= 1 and isinstance(args[0], int):
                            start = max(0, args[0])
                            end = max(0, args[1]) if len(args) > 1 and isinstance(args[1], int) else len(obj)
                            if start > end:
                                start, end = end, start
                            return obj[start:end]
            raise ValueError(f"Disallowed AST construct: {type(node).__name__}")

        stmts = []
        for line in ren_js.split("\n"):
            line = _LINE_COMMENT_RE.sub("", line).strip()
            if not line:
                continue
            line = re.sub(r"\b(var|let|const)\s+", "", line).rstrip(";")
            if any(kwd in line for kwd in ("import", "eval", "exec", "open", "os", "sys", "subprocess", "__")):
                return {}
            try:
                parsed = ast.parse(line)
                for stmt in parsed.body:
                    if (
                        isinstance(stmt, ast.Assign)
                        and len(stmt.targets) == 1
                        and isinstance(stmt.targets[0], ast.Name)
                    ):
                        stmts.append((stmt.targets[0].id, stmt.value))
                    elif isinstance(stmt, ast.Expr):
                        pass
                    else:
                        return {}
            except Exception:
                return {}

        if len(stmts) > _MAX_REN_JS_STATEMENTS:
            return {}

        keys = {}
        for target_url in cspic_urls:
            env = {"url": target_url, "key": ""}
            try:
                for target_var, expr in stmts:
                    env[target_var] = str(eval_node(expr, env))
                    if len(env[target_var]) > _MAX_REN_VALUE_CHARS:
                        return {}
                derived = env.get("key", "")
                if derived:
                    keys[target_url] = derived
            except Exception:
                pass
        return keys

    def _chapter_pages_from_selectors(self, soup):
        pages = []
        seen = set()
        for img in soup.select("#pic_container img, .pic_box img, #chapter_content img, .chapter-content img"):
            url = self._best_image_url(img)
            if not url or url in seen or is_non_content_image(url):
                continue
            seen.add(url)
            pages.append(url)
        return pages

    def _extract_chapter_pages(self, html):
        soup = make_soup(html)
        match = self._IMG_SRCS_RE.search(html or "")
        script_tag = soup.select_one("script[src*='chapter.js']")
        if match is not None and script_tag is not None:
            try:
                chapter_js_url = self._full_url(script_tag.get("src"))
                if "mangapicgallery.com" in chapter_js_url and not chapter_js_url.startswith("https://"):
                    chapter_js_url = chapter_js_url.replace("http://", "https://", 1)

                raw_js = response_text(self._request("GET", chapter_js_url))
                chapter_js = self._decode_sojson_v4(raw_js) if raw_js.startswith("['sojson.v4']") else raw_js
                key_match = self._KEY_RE.search(chapter_js)
                iv_match = self._IV_RE.search(chapter_js)
                if key_match and iv_match:
                    blob = base64.b64decode(match.group(1))
                    image_list = self._aes_decrypt_zero_padding(blob, key_match.group(1), iv_match.group(1))
                    image_list = self._unscramble_image_list(image_list, chapter_js)
                    urls = [part.strip() for part in image_list.split(",") if part.strip()]

                    cols_match = self._COLS_RE.search(chapter_js)
                    cols = cols_match.group(1) if cols_match else ""

                    ren_js = self._extract_ren_js(chapter_js)
                    keys = self._safe_eval_ren_js(ren_js, urls)

                    pages = []
                    seen = set()
                    for item in urls:
                        if "cspiclink" in item:
                            desc_key = keys.get(item, "")
                            if desc_key and cols:
                                page_url = f"{item}#desckey={desc_key}&cols={cols}"
                            else:
                                page_url = item
                        else:
                            page_url = item

                        page_url = self._full_url(page_url)
                        if not page_url or page_url in seen:
                            continue
                        seen.add(page_url)
                        pages.append(page_url)
                    if pages:
                        return pages
            except Exception:
                pass
        return self._chapter_pages_from_selectors(soup)

    def parse_captured_home(self):
        from ._cf import home_sections_from_rows, load_cleared_home_pages

        host = urlparse(self.domain or "").hostname or ""
        pages = load_cleared_home_pages(self.SITE_TAG, host)
        if not pages:
            return None
        updated = []
        seen = set()
        for page in pages:
            try:
                soup = make_soup(page.get("html") or "")
            except Exception:
                continue
            rows = self._extract_listing_cards(soup)
            if not rows:
                for h2 in soup.select("h2"):
                    title = self._clean_text(h2.get_text(" ", strip=True)).lower()
                    if title != "new chapters":
                        continue
                    parent = h2.find_parent("div")
                    if parent is None:
                        continue
                    rows = self._extract_listing_cards(parent)
                    break
            for row in rows:
                manga_id = str(row.get("id", "")).strip()
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                updated.append(row)
            if len(updated) >= 120:
                break
        if not updated:
            return None
        return home_sections_from_rows(updated, updated[:80])

    @cached("mangago_get_home_sections_v2", ttl_seconds=900)
    def get_home_page_sections(self):
        sections = {"updated": [], "featured": [], "popular": []}

        try:
            from concurrent.futures import ThreadPoolExecutor

            with ThreadPoolExecutor(max_workers=2) as pool:
                fut_u = pool.submit(self._fetch_genre_page, 1, "update_date")
                fut_p = pool.submit(self._fetch_genre_page, 1, "view")
                try:
                    latest_resp = fut_u.result(timeout=25)
                    sections["updated"] = self._extract_listing_cards(
                        make_soup(response_text(latest_resp))
                    )[:120]
                except CloudflareBlockedError:
                    raise
                except Exception:
                    sections["updated"] = []
                try:
                    popular_resp = fut_p.result(timeout=25)
                    sections["popular"] = self._extract_listing_cards(
                        make_soup(response_text(popular_resp))
                    )[:120]
                except CloudflareBlockedError:
                    raise
                except Exception:
                    sections["popular"] = []
        except CloudflareBlockedError:
            raise
        except Exception:
            sections["updated"] = []
            sections["popular"] = []

        if not sections["updated"]:
            try:
                home_resp = self._request("GET", f"{self.domain}/")
                home_soup = make_soup(response_text(home_resp))
                for h2 in home_soup.select("h2"):
                    title = self._clean_text(h2.get_text(" ", strip=True)).lower()
                    if title != "new chapters":
                        continue
                    parent = h2.find_parent("div")
                    if parent is None:
                        continue
                    sections["updated"] = self._extract_listing_cards(parent)[:120]
                    break
            except CloudflareBlockedError:
                raise
            except Exception:
                pass

        if sections["updated"]:
            seen = {str(row.get("id", "")) for row in sections["updated"]}
            sections["popular"] = [
                row for row in sections["popular"] if str(row.get("id", "")) not in seen
            ]

        if not sections["popular"] and sections["updated"]:
            sections["popular"] = sections["updated"][:80]

        sections["featured"] = (sections["popular"] or sections["updated"])[:15]
        return sections

    @cached("mangago_get_latest_batch_v1", ttl_seconds=180)
    def get_latest_batch(self, offset=0, limit=30):
        safe_offset = max(0, int(offset or 0))
        safe_limit = max(1, min(int(limit or 30), 90))

        latest_rows = self.get_home_page_sections().get("updated", [])
        cards = latest_rows[safe_offset : safe_offset + safe_limit]
        next_offset = safe_offset + len(cards)
        has_more = next_offset < len(latest_rows)

        return {
            "cards": cards,
            "hasMore": has_more,
            "nextOffset": next_offset,
        }

    @cached("mangago_get_series_catalog_v1", ttl_seconds=21600)
    def get_series_catalog(self):
        catalog = []
        seen = set()

        def add_rows(rows):
            for row in rows:
                manga_id = self._clean_text(row.get("id"))
                if not manga_id or manga_id in seen:
                    continue
                seen.add(manga_id)
                catalog.append(row)

        try:
            sections = self.get_home_page_sections()
            add_rows(sections.get("updated", []))
            add_rows(sections.get("popular", []))
            add_rows(sections.get("featured", []))

            for page in (2,):
                for sortby in ("update_date", "view"):
                    try:
                        resp = self._fetch_genre_page(page, sortby)
                        soup = make_soup(response_text(resp))
                        add_rows(self._extract_listing_cards(soup))
                    except CloudflareBlockedError:
                        raise
                    except Exception:
                        continue
        except CloudflareBlockedError:
            raise
        except Exception:
            pass

        return catalog

    @cached("mangago_get_manga_details_v1", ttl_seconds=86400)
    def get_manga_details(self, manga_id):
        slug = self._normalize_series_slug(manga_id)
        details = {
            "id": slug,
            "title": self._humanize_slug(slug),
            "image": "",
            "description": "",
        }

        if not slug:
            return details

        try:
            resp = self._request("GET", f"{self.domain}/read-manga/{slug}/")
            soup = make_soup(response_text(resp))

            title_node = soup.select_one(".w-title h1, h1")
            if title_node:
                details["title"] = self._clean_text(title_node.get_text(" ", strip=True)) or details["title"]

            info = soup.select_one("#information")
            if info is not None:
                image_node = info.select_one("img")
                details["image"] = self._best_image_url(image_node) or details["image"]

                summary = info.select_one(".manga_summary")
                if summary is not None:
                    font = summary.select_one("font")
                    if font is not None:
                        font.decompose()
                    details["description"] = self._clean_text(summary.get_text(" ", strip=True))

            if not details["image"]:
                cover = soup.select_one(".cover img, img.showdesc, meta[property='og:image']")
                if cover is not None:
                    if cover.name == "meta":
                        details["image"] = self._full_url(cover.get("content"))
                    else:
                        details["image"] = self._best_image_url(cover)

            if not details["description"]:
                meta = soup.select_one('meta[name="description"]')
                if meta and meta.get("content"):
                    details["description"] = self._clean_text(
                        make_soup(meta.get("content")).get_text(" ", strip=True)
                    )

            tags = first_nonempty(
                from_labeled_rows(soup),
                from_link_selectors(
                    soup,
                    [
                        ".manga_summary a[href*='genre']",
                        "#information a[href*='genre']",
                        "a[href*='/genre/']",
                    ],
                ),
                from_ld_json(soup),
            )
            details["description"] = append_marker(details["description"], tags, max_chars=0)
        except Exception:
            pass

        return details

    @cached("mangago_get_chapters_v1", ttl_seconds=1800)
    def get_chapters(self, manga_id):
        slug = self._normalize_series_slug(manga_id)
        if not slug:
            return []

        chapters = []
        seen = set()

        try:
            resp = self._request("GET", f"{self.domain}/read-manga/{slug}/")
            soup = make_soup(response_text(resp))

            for row in soup.select("table#chapter_table > tbody > tr, table.uk-table > tbody > tr"):
                link = row.select_one("a.chico")
                if link is None:
                    continue

                href = self._clean_text(link.get("href"))
                chapter_token = self._normalize_chapter_token(slug, href)
                if not chapter_token or chapter_token in seen:
                    continue
                seen.add(chapter_token)

                name = self._clean_text(link.get_text(" ", strip=True)) or self._humanize_slug(chapter_token)
                row_text = " ".join(row.stripped_strings)
                label = relative_time_label(row_text)
                if label:
                    name = append_release_label(name, label)

                chapters.append({"id": chapter_token, "name": name})
        except Exception:
            pass

        return chapters[: self._CHAPTER_LIST_LIMIT]

    def get_chapter_details(self, manga_id, chapter_id):
        series_slug = self._normalize_series_slug(manga_id)
        chapter_token = self._normalize_chapter_token(series_slug, chapter_id)
        pages = []

        if not series_slug or not chapter_token:
            return {
                "id": self._clean_text(chapter_id),
                "mangaId": series_slug,
                "pages": pages,
            }

        try:
            chapter_url = self._chapter_page_url(series_slug, chapter_token)
            resp = self._request(
                "GET",
                chapter_url,
                headers={"Referer": f"{self.domain}/read-manga/{series_slug}/"},
            )
            pages = self._extract_chapter_pages(resp.text)
        except Exception:
            pages = []

        return {
            "id": chapter_token,
            "mangaId": series_slug,
            "pages": pages,
        }

    def download_image(self, url):
        from urllib.parse import parse_qs

        from ._cf import download_image_with_sessions
        from ._http import descramble_mangago_image

        raw = str(url or "")
        parsed = urlparse(raw)
        fragment = parse_qs(parsed.fragment)
        desckey = (fragment.get("desckey") or [""])[0]
        cols = (fragment.get("cols") or [""])[0]
        fetch_url = parsed._replace(fragment="").geturl()

        payload = download_image_with_sessions(
            self._sessions,
            fetch_url,
            referer=f"{self.domain}/",
            origin=self.domain,
            timeout=self.timeout,
            site_hint=self.SITE_TAG,
        )
        if (
            payload.get("ok")
            and desckey
            and cols
            and "cspiclink" in fetch_url.lower()
        ):
            try:
                body = base64.b64decode(payload["data"])
                body = descramble_mangago_image(body, desckey, int(cols))
                payload["data"] = base64.b64encode(body).decode("ascii")
            except Exception:
                pass
        return payload

    @cached("mangago_search_manga_v1", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        raw_query = self._clean_text(query)
        if len(raw_query) < 2:
            return []

        def norm(value):
            return _NORM_RE.sub(" ", self._clean_text(value).lower()).strip()

        query_norm = norm(raw_query)
        tokens = [token for token in query_norm.split(" ") if token]
        if not tokens:
            return []

        ranked = {}

        def score_row(title, manga_id):
            best = 0
            compact_query = query_norm.replace(" ", "")
            for candidate in (norm(title), norm(manga_id)):
                if not candidate:
                    continue
                if candidate == query_norm:
                    best = max(best, 1200)
                elif candidate.startswith(query_norm):
                    best = max(best, 950)
                elif query_norm in candidate:
                    best = max(best, 760)
                compact_candidate = candidate.replace(" ", "")
                if compact_query and compact_query in compact_candidate:
                    best = max(best, 820)
                hits = sum(1 for token in tokens if token in candidate)
                if hits:
                    token_score = hits * 120
                    if hits == len(tokens) and len(tokens) > 1:
                        token_score += 220
                    best = max(best, token_score)
            return best

        def upsert(row, source_bias=0):
            manga_id = self._clean_text(row.get("id"))
            if not manga_id:
                return
            title = self._clean_text(row.get("title")) or self._humanize_slug(manga_id)
            image = self._clean_text(row.get("image"))
            score = score_row(title, manga_id)
            if score <= 0:
                return
            score += source_bias
            existing = ranked.get(manga_id)
            candidate = {"id": manga_id, "mangaId": manga_id, "title": title, "image": image}
            if existing is None:
                ranked[manga_id] = {"score": score, "row": candidate}
                return
            if score > existing["score"]:
                existing["score"] = score
            if not existing["row"].get("image") and image:
                existing["row"]["image"] = image
            if len(title) > len(self._clean_text(existing["row"].get("title"))):
                existing["row"]["title"] = title

        try:
            search_resp = self._request(
                "GET",
                f"{self.domain}/r/l_search",
                params={"name": raw_query, "page": "1"},
            )
            search_soup = make_soup(response_text(search_resp))
            for row in self._extract_listing_cards(
                search_soup,
                selectors=[".pic_list > li", ".updatesli"],
            ):
                upsert(row, source_bias=120)
        except Exception:
            pass

        if not ranked:
            try:
                sections = self.get_home_page_sections()
                for row in sections.get("updated", []):
                    upsert(row, source_bias=40)
                for row in sections.get("popular", []):
                    upsert(row, source_bias=30)
            except Exception:
                pass

        if not ranked:
            try:
                for row in self.get_series_catalog()[:260]:
                    upsert(row, source_bias=10)
            except Exception:
                pass

        ordered = sorted(ranked.values(), key=lambda item: item.get("score", 0), reverse=True)
        return [entry["row"] for entry in ordered[:200]]

    def close(self):
        for sess in self._sessions:
            try:
                sess.close()
            except Exception:
                pass


    def get_series_comments(self, manga_id, offset=0, limit=30):
        from ._comments import guarded_page_comments
        slug = str(manga_id or "").strip().strip("/")
        if not slug:
            return {"supported": False, "comments": [], "has_more": False}
        return guarded_page_comments(lambda: self._request("GET", f"{self.domain}/read-manga/{slug}/"), offset=offset, limit=limit)


SCRAPER_CLASS = MangaGo
