import re

from .cache import cached
from ._errors import CloudflareBlockedError
from ._madara import MadaraScraper


_TOKEN_RE = re.compile(r"[^a-z0-9]+")


def _relevant_cards(query, cards):
    """Keep only cards whose title/id actually match the query.

    manhuanext's ``?s=`` results page also renders sidebar/widget cards, and
    the base Madara search returns them unfiltered, so unrelated queries all
    yield the same junk list. Every normalized query token must appear in the
    card's title or id (whole word, or substring of the compacted text).
    """
    tokens = [t for t in _TOKEN_RE.sub(" ", (query or "").lower()).split() if t]
    if not tokens:
        return []
    out = []
    for card in cards or []:
        if not isinstance(card, dict):
            continue
        hay = _TOKEN_RE.sub(" ", f"{card.get('title', '')} {card.get('id', '')}".lower())
        padded = f" {hay} "
        compact = hay.replace(" ", "")
        if all(f" {token} " in padded or token in compact for token in tokens):
            out.append(card)
    return out


class Manhuanext(MadaraScraper):
    SITE_TAG = "manhuanext"

    def __init__(self):
        super().__init__(base_url="https://manhuanext.com", chapter_endpoint=2, site_tag="manhuanext")

    @cached("manhuanext_search_v3", ttl_seconds=600, cache_empty=True)
    def search_manga(self, query):
        q = (query or "").strip()
        if len(q) < 2:
            return []
        try:
            cards = super().search_manga(query)
        except CloudflareBlockedError:
            raise
        except Exception:
            return []
        return _relevant_cards(q, cards)


SCRAPER_CLASS = Manhuanext
