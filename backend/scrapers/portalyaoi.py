import base64
import re

from ._madara_site import MadaraSiteScraper

_SHIELD_KEY_RE = re.compile(r'var _k\s*=\s*"([0-9a-fA-F]{16,})"')
_CONTENT_NODE_RE = re.compile(r'data-content-node="([^"]+)"')


class Portalyaoi(MadaraSiteScraper):
    SITE_TAG = "portalyaoi"
    DOMAIN = "https://lerboyslove.com"

    @staticmethod
    def _decrypt_content_node(obf, key):
        try:
            raw = base64.b64decode((obf or "")[::-1])
        except Exception:
            return ""
        try:
            text = bytes(b ^ ord(key[i % len(key)]) for i, b in enumerate(raw)).decode("utf-8")
        except Exception:
            return ""
        cleaned = text.strip()
        if cleaned.startswith("http://") or cleaned.startswith("https://"):
            return cleaned
        return ""

    def get_chapter_details(self, manga_id, chapter_id):
        result = super().get_chapter_details(manga_id, chapter_id)
        if result.get("pages"):
            return result
        try:
            resp = self._request("GET", f"{self.domain}/manga/{manga_id}/{chapter_id}/")
            body = self._body(resp)
        except Exception:
            return result
        key_match = _SHIELD_KEY_RE.search(body or "")
        if not key_match:
            return result
        key = key_match.group(1)
        pages = []
        seen = set()
        for obf in _CONTENT_NODE_RE.findall(body or ""):
            url = self._decrypt_content_node(obf, key)
            if url and url not in seen:
                seen.add(url)
                pages.append(url)
        if pages:
            result["pages"] = pages
        return result


SCRAPER_CLASS = Portalyaoi
