from __future__ import annotations


class CloudflareBlockedError(RuntimeError):

    error_code = "cloudflare_blocked"


class RateLimitedError(RuntimeError):

    error_code = "rate_limited"

    def __init__(self, message: str = "Rate limited by upstream",
                 retry_after_seconds: float | None = None):
        super().__init__(message)
        self.retry_after_seconds = retry_after_seconds


class SsrfBlockedError(RuntimeError, ValueError):

    error_code = "ssrf_blocked"


# Body and exception text that means a challenge, not a generic 403/503.
# An empty catalog or supported:false is cached and never opens clearance.
_CLOUDFLARE_BLOCK_MARKERS = (
    "cloudflare",
    "cf-ray",
    "cf-mitigated",
    "just a moment",
    "attention required",
    "cf-browser-verification",
    "challenge running",
    "turnstile",
    "security check to access",
)


def exception_is_cloudflare_block(exc: BaseException) -> bool:
    if isinstance(exc, CloudflareBlockedError):
        return True
    text = str(exc or "").lower()
    return any(marker in text for marker in _CLOUDFLARE_BLOCK_MARKERS)


def reraise_cloudflare(exc: BaseException) -> None:
    """Raise CloudflareBlockedError for a block and return for every other failure."""
    if isinstance(exc, CloudflareBlockedError):
        raise exc
    if exception_is_cloudflare_block(exc):
        raise CloudflareBlockedError("Cloudflare blocked request") from exc
