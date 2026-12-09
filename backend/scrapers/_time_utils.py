import re
from datetime import datetime, timezone

_EXISTING_SUFFIX_RE = re.compile(r"\s*\[[^\]]*ago\]\s*$", flags=re.IGNORECASE)
_RELATIVE_RE = re.compile(
    r"\b(\d+)\s*(seconds?|secs?|s|minutes?|mins?|m|hours?|hrs?|h|days?|d|weeks?|w|months?|mos?|mo|years?|yrs?|y)\s+ago\b",
    flags=re.IGNORECASE,
)
_SINGLE_RE = re.compile(
    r"\b(an?|one)\s+(second|minute|hour|day|week|month|year)s?\s+ago\b",
    flags=re.IGNORECASE,
)
_MONTH_DATE_RE = re.compile(
    r"\b(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|"
    r"aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\s+\d{1,2},\s+\d{4}\b",
    flags=re.IGNORECASE,
)
_SLASH_DATE_RE = re.compile(r"\b\d{1,2}/\d{1,2}/\d{2,4}\b")
_ISO_DATE_RE = re.compile(
    r"\b\d{4}-\d{2}-\d{2}(?:[T\s]\d{2}:\d{2}(?::\d{2}(?:\.\d{1,6})?)?(?:Z|[+-]\d{2}:?\d{2})?)?\b"
)
_TZ_NOCOLON_RE = re.compile(r"[+-]\d{4}$")
_SINGLE_UNIT_SECONDS = {
    "second": 1,
    "minute": 60,
    "hour": 3600,
    "day": 86400,
    "week": 604800,
    "month": 2592000,
    "year": 31536000,
}
_MONTH_DATE_FORMATS = ("%b %d, %Y", "%B %d, %Y")
_SLASH_DATE_FORMATS = ("%m/%d/%Y", "%m/%d/%y", "%d/%m/%Y", "%d/%m/%y")


def _normalize_utc(dt):
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=timezone.utc)
    return dt.astimezone(timezone.utc)


def _format_relative(seconds):
    if seconds < 0:
        if seconds >= -300:
            seconds = 0
        else:
            return None

    if seconds < 60:
        return "just now" if seconds < 10 else f"{max(1, seconds)}s ago"

    minutes = seconds // 60
    if minutes < 60:
        return f"{minutes}m ago"

    hours = minutes // 60
    if hours < 24:
        return f"{hours}h ago"

    days = hours // 24
    if days < 30:
        return f"{days}d ago"

    months = days // 30
    if months < 12:
        return f"{months}mo ago"

    years = days // 365
    return f"{years}y ago"


def _label_from_datetime(dt):
    now = datetime.now(timezone.utc)
    seconds = int((now - _normalize_utc(dt)).total_seconds())
    return _format_relative(seconds)


def _parse_iso_datetime(text):
    value = str(text or "").strip()
    if not value:
        return None

    if value.endswith("Z"):
        value = value[:-1] + "+00:00"

    if _TZ_NOCOLON_RE.search(value):
        value = value[:-5] + value[-5:-2] + ":" + value[-2:]

    try:
        return _normalize_utc(datetime.fromisoformat(value))
    except Exception:
        return None


def _parse_datetime_from_text(text):
    raw = str(text or "").strip()
    if not raw:
        return None

    direct = _parse_iso_datetime(raw)
    if direct is not None:
        return direct

    for match in _ISO_DATE_RE.findall(raw):
        parsed = _parse_iso_datetime(match)
        if parsed is not None:
            return parsed

    for match in _MONTH_DATE_RE.findall(raw):
        for fmt in _MONTH_DATE_FORMATS:
            try:
                parsed = datetime.strptime(match, fmt)
                return _normalize_utc(parsed)
            except Exception:
                continue

    for match in _SLASH_DATE_RE.findall(raw):
        for fmt in _SLASH_DATE_FORMATS:
            try:
                parsed = datetime.strptime(match, fmt)
                return _normalize_utc(parsed)
            except Exception:
                continue

    return None


def _label_from_text(text):
    lowered = " ".join(str(text or "").lower().split())
    if not lowered:
        return None

    if "just now" in lowered or "moments ago" in lowered:
        return "just now"

    if "yesterday" in lowered:
        return "1d ago"

    single = _SINGLE_RE.search(lowered)
    if single:
        unit = single.group(2)
        return _format_relative(_SINGLE_UNIT_SECONDS.get(unit, 60))

    rel = _RELATIVE_RE.search(lowered)
    if rel:
        value = int(rel.group(1))
        unit = rel.group(2).lower()
        if unit.startswith("s") and unit not in {"sec", "secs", "second", "seconds"}:
            return None

        if unit.startswith(("sec", "second")):
            seconds = value
        elif unit.startswith(("mo", "month")):
            seconds = value * 2592000
        elif unit.startswith(("m", "min")):
            seconds = value * 60
        elif unit.startswith(("h", "hr", "hour")):
            seconds = value * 3600
        elif unit.startswith(("d", "day")):
            seconds = value * 86400
        elif unit.startswith(("w", "week")):
            seconds = value * 604800
        else:
            seconds = value * 31536000

        return _format_relative(seconds)

    # Absolute dates are parsed once by the caller on the original text, where
    # case-sensitive ISO markers ('T'/'Z') are still intact.
    return None


def relative_time_label(value):
    if isinstance(value, datetime):
        return _label_from_datetime(value)

    if isinstance(value, (int, float)) and value > 0:
        timestamp = float(value)
        if timestamp > 1_000_000_000_000:
            timestamp /= 1000.0
        try:
            dt = datetime.fromtimestamp(timestamp, tz=timezone.utc)
            return _label_from_datetime(dt)
        except Exception:
            return None

    if value is None:
        return None

    text = str(value).strip()
    if not text:
        return None

    label = _label_from_text(text)
    if label:
        return label

    parsed = _parse_datetime_from_text(text)
    if parsed is not None:
        return _label_from_datetime(parsed)

    return None


def append_release_label(name, *candidates):
    base = str(name or "").strip()
    if not base:
        return base

    if _EXISTING_SUFFIX_RE.search(base):
        return base

    label = None
    for candidate in candidates:
        label = relative_time_label(candidate)
        if label:
            break

    if not label:
        return base

    return f"{base} [{label}]"
