
from __future__ import annotations

import requests
from html import unescape
from urllib.parse import urljoin
import re

from . import _http
from ._errors import SsrfBlockedError
from ._cf import download_image_with_sessions, is_cloudflare_block
from .cache import cached


class BaseHttpScraper:

    SITE_TAG: str = ""
    TIMEOUT: float = _http.TimeoutPolicy.PAGE_FETCH_SECONDS
    BASE_URL: str = ""

    def __init__(self):
        self.domain = (self.BASE_URL or "").rstrip("/")
        self.session = requests.Session()
        _http.optimize_session(self.session)
        self.session.headers.update({
            "User-Agent": (
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
                "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
            ),
            "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
            "Accept-Language": "en-US,en;q=0.9",
        })

    def close(self):
        try:
            self.session.close()
        except Exception:
            pass

    def _full_url(self, path: str) -> str:
        value = (path or "").strip()
        if not value:
            return ""
        if value.startswith(("http://", "https://")):
            return value
        if value.startswith("//"):
            return "https:" + value
        base = self.domain or self.BASE_URL or ""
        if value.startswith("/"):
            return base.rstrip("/") + value
        return f"{base}/{value}"

    _REDIRECT_STATUSES = frozenset({301, 302, 303, 307, 308})
    _MAX_REDIRECT_HOPS = 8

    def _get(self, path: str, **kwargs):
        url = self._full_url(path)
        if not url or _http.is_blocked_literal_url(url) or _http.is_ssrf_blocked_url(url, strict_dns=False):
            raise SsrfBlockedError("internal or invalid host blocked")
        kwargs.setdefault("timeout", getattr(self, "TIMEOUT", _http.TimeoutPolicy.PAGE_FETCH_SECONDS))
        kwargs.pop("allow_redirects", None)
        current = url
        for _ in range(self._MAX_REDIRECT_HOPS + 1):
            resp = self.session.get(current, allow_redirects=False, **kwargs)
            if resp.status_code not in self._REDIRECT_STATUSES:
                return resp
            try:
                location = (resp.headers.get("Location") or "").strip()
            except Exception:
                location = ""
            try:
                resp.close()
            except Exception:
                pass
            if not location:
                return resp
            current = urljoin(current, location)
            if _http.is_blocked_literal_url(current) or _http.is_ssrf_blocked_url(current, strict_dns=False):
                raise SsrfBlockedError("redirect to internal or invalid host blocked")
        raise requests.TooManyRedirects(f"Exceeded {self._MAX_REDIRECT_HOPS} redirects for {url}")

    def _get_soup(self, path: str, **kwargs):
        resp = self._get(path, **kwargs)
        resp.raise_for_status()
        return _http.make_soup(_http.response_text(resp))

    def _clean_text(self, value: str | None) -> str:
        return re.sub(r"\s+", " ", unescape(str(value or ""))).strip()

    def _absolutize(self, image: str) -> str:
        return _http.normalize_asset_url(image, self.domain or self.BASE_URL)

    def get_series_comments(self, manga_id, offset=0, limit=30):
        return {"supported": False, "comments": [], "has_more": False}

    def download_image(self, url: str) -> dict:
        base = (self.domain or self.BASE_URL or "").rstrip("/")
        return download_image_with_sessions(
            [self.session],
            url,
            referer=f"{base}/" if base else "",
            origin=base or None,
            timeout=15,
            site_hint=getattr(self, "SITE_TAG", ""),
        )

    def _looks_like_cloudflare(self, response: requests.Response) -> bool:
        try:
            return is_cloudflare_block(response)
        except Exception:
            text = (getattr(response, "text", "") or "")[:200].lower()
            return response.status_code in (403, 503) and (
                "just a moment" in text
                or "cloudflare" in text
                or bool(response.headers.get("cf-ray"))
            )


cached = cached
