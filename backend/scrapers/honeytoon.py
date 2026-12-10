"""Honeytoon source: shared Honeytoon base with a v2 search override.

The legacy POST /api/comic/search endpoint now returns [] for every query.
The site's search-v2 bundle uses POST /api/search/v2/result-page with
FormData (query, page, sort), which needs the session cookies from a visit
to /search. This override primes each session with that page visit, then
POSTs on the same session, and falls back to the legacy search on failure.
"""

from ._cf import is_cloudflare_block
from ._errors import CloudflareBlockedError
from ._honeytoon import Honeytoon as _HoneytoonBase
from ._http import strip_html_fast
from .cache import cached


class Honeytoon(_HoneytoonBase):
    SITE_TAG = "honeytoon"

    def _search_v2_results(self, query):
        q_raw = self._clean_text(query)
        if not q_raw:
            return []
        page_headers = {
            "Referer": f"{self.domain}/",
            "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        }
        api_headers = {
            "Referer": f"{self.domain}/search",
            "Origin": self.domain,
            "Accept": "application/json",
            "X-Requested-With": "XMLHttpRequest",
        }
        for sess in self._sessions:
            if sess is None:
                continue
            try:
                prime = sess.get(
                    f"{self.domain}/search",
                    params={"q": q_raw},
                    headers=page_headers,
                    timeout=self.timeout,
                )
                if is_cloudflare_block(prime):
                    raise CloudflareBlockedError("Cloudflare blocked request")
                resp = sess.post(
                    f"{self.domain}/api/search/v2/result-page",
                    data={"query": q_raw, "page": "1", "sort": "relevant"},
                    headers=api_headers,
                    timeout=self.timeout,
                )
                if is_cloudflare_block(resp):
                    raise CloudflareBlockedError("Cloudflare blocked request")
                if resp.status_code != 200:
                    continue
                try:
                    payload = resp.json()
                except Exception:
                    continue
                if not isinstance(payload, dict) or not payload.get("status"):
                    continue
                items = list(payload.get("comics") or []) + list(payload.get("manga") or [])
                results = []
                seen = set()
                for item in items:
                    if not isinstance(item, dict):
                        continue
                    link = self._clean_text(item.get("link"))
                    if "/comic/" not in link:
                        continue
                    slug = self._slug_from_href(link)
                    if not slug or slug in seen:
                        continue
                    seen.add(slug)
                    title = strip_html_fast(self._clean_text(item.get("title")))
                    results.append({
                        "id": slug,
                        "mangaId": slug,
                        "title": title or slug.replace("-", " ").title(),
                        "image": self._normalize_image(item.get("image")),
                    })
                if results:
                    return results[:80]
            except CloudflareBlockedError:
                raise
            except Exception:
                continue
        return []

    @cached("honeytoon_search_v3", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        try:
            results = self._search_v2_results(query)
        except CloudflareBlockedError:
            raise
        except Exception:
            results = []
        if results:
            return results
        return super().search_manga(query)


SCRAPER_CLASS = Honeytoon
