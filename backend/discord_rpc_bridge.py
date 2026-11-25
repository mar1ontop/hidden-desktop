import os
import sys
import json
import time
import re
from typing import Optional
from urllib import request
from pypresence import Presence

MAX_IMAGE_KEY_LEN = 256
MAX_IMAGE_URL_LEN = 2048
MAX_ASSET_RESPONSE_BYTES = 1_048_576
MAX_STDIN_LINE_CHARS = 1_048_576
PUBLIC_LOGO_URL = os.environ.get(
    "NF10_DISCORD_LOGO_URL",
    "https://wsrv.nl/?url=https%3A%2F%2Ffiles.catbox.moe%2F54rhfx.png&w=512&h=512&fit=contain&output=png",
)
FALLBACK_DISCORD_CLIENT_ID = "1489808092425359360"

SOURCE_DISPLAY_NAMES = {
    "asurascans": "AsuraScans",
    "flamecomics": "FlameComics",
    "manhuafast": "ManhuaFast",
    "manhuaus": "ManhuaUS",
    "manhwahub": "ManhwaHub",
    "manhwaraw": "ManhwaRaw",
    "manhwatop": "ManhwaTop",
    "mangapill": "MangaPill",
    "mangabuddy": "MangaBuddy",
    "mgeko": "Mgeko",
    "resetscans": "ResetScans",
    "omegascans": "OmegaScans",
    "qimanhwa": "QiManhwa",
    "weebcentral": "WeebCentral",
    "nineanimeme": "9anime",
    "9anime": "9anime",
    "nineanime": "9anime",
    "animegg": "AnimeGG",
    "aniwaves": "AniWaves",
    "miruro": "Miruro",
    "aniwatch": "AniWatch",
    "animekai": "AnimeKai",
}


def normalize_image_key(value: Optional[str]) -> Optional[str]:
    if not value or not isinstance(value, str):
        return None

    cleaned = value.strip().rstrip("&")
    if not cleaned:
        return None

    lowered = cleaned.lower()
    if lowered.startswith(("http://", "https://")):
        return cleaned if len(cleaned) <= MAX_IMAGE_URL_LEN else None

    if len(cleaned) > MAX_IMAGE_KEY_LEN:
        return None

    return cleaned


def clean_text(value: Optional[str], fallback: str, max_len: int = 128) -> str:
    if value is None:
        return fallback

    text = re.sub(r"\s+", " ", str(value)).strip()
    if not text:
        text = fallback
    return text[:max_len]


def prettify_source(value: Optional[str]) -> str:
    source = clean_text(value, "Unknown Source", 64)
    normalized = source.lower().replace(" ", "").replace("-", "")
    if normalized in SOURCE_DISPLAY_NAMES:
        return SOURCE_DISPLAY_NAMES[normalized]

    return source.title()


def format_chapter(value: Optional[str]) -> str:
    chapter = clean_text(value, "Unknown Chapter", 96)
    low = chapter.lower()

    if low.startswith("chapter "):
        return "Ch. " + chapter[8:].strip()
    if low.startswith("ch "):
        return "Ch. " + chapter[3:].strip()
    return chapter


def format_episode(value: Optional[str]) -> str:
    episode = clean_text(value, "Unknown Episode", 96)
    low = episode.lower()

    if low.startswith("episode "):
        return "Ep. " + episode[8:].strip()
    if low.startswith("ep "):
        return "Ep. " + episode[3:].strip()
    if low.startswith("ep."):
        return "Ep. " + episode[3:].strip()
    return episode


def is_anime_payload(payload: dict) -> bool:
    media = str(payload.get("media") or "").strip().lower()
    if media in ("anime", "watching", "episode"):
        return True
    if payload.get("isAnime") is True:
        return True
    if payload.get("isAnime") is False:
        return False
    return False


def _log(message: str) -> None:
    sys.stderr.write(message + "\n")
    sys.stderr.flush()


def _emit_presence_update(rpc, update_key, last_update_key, **fields):
    if update_key == last_update_key:
        return last_update_key, False
    rpc.update(**fields)
    return update_key, True


def _read_response_capped(resp, max_bytes=MAX_ASSET_RESPONSE_BYTES):
    try:
        content_length = resp.headers.get("Content-Length")
        if content_length is not None and str(content_length).isdigit():
            if int(content_length) > max_bytes:
                resp.close()
                return None
    except Exception:
        pass
    try:
        data = resp.read(max_bytes + 1)
    except Exception:
        return None
    if data is None or len(data) > max_bytes:
        return None
    return data


def fetch_discord_asset_keys(client_id: str) -> set[str]:
    url = f"https://discord.com/api/v10/oauth2/applications/{client_id}/assets"
    req = request.Request(url, headers={"User-Agent": "NF10-DiscordRPC/1.0"})

    try:
        with request.urlopen(req, timeout=8) as resp:
            body = _read_response_capped(resp)
            if body is None:
                return set()
            data = json.loads(body.decode("utf-8"))
    except Exception:
        return set()

    keys: set[str] = set()
    if isinstance(data, list):
        for item in data:
            if not isinstance(item, dict):
                continue
            name = item.get("name")
            if isinstance(name, str) and name.strip():
                keys.add(name.strip())
    return keys

def _stdin_line_is_oversized(line: str) -> bool:
    content_len = len(line) - (1 if line.endswith("\n") else 0)
    return content_len > MAX_STDIN_LINE_CHARS


def _drain_stdin_remainder(max_chunks: int = 256) -> None:
    for _ in range(max_chunks):
        chunk = sys.stdin.readline(MAX_STDIN_LINE_CHARS + 1)
        if not chunk or chunk.endswith("\n"):
            return


def main():
    client_id = (
        os.environ.get("NF10_DISCORD_CLIENT_ID", "").strip()
        or (sys.argv[1] if len(sys.argv) > 1 else "")
        or FALLBACK_DISCORD_CLIENT_ID
    )
    if not re.fullmatch(r"\d{5,32}", client_id or ""):
        client_id = FALLBACK_DISCORD_CLIENT_ID

    try:
        rpc = Presence(client_id)
        rpc.connect()
        print('{"status": "connected"}', flush=True)
        _log(f"[Discord RPC] Connected with client ID: {client_id}")
    except Exception as e:
        print(json.dumps({"status": "error", "message": str(e)}), flush=True)
        _log(f"[Discord RPC] Connection failed: {str(e)}")
        sys.exit(1)

    app_start_time = int(time.time())
    current_state = None
    state_start_time = app_start_time
    last_update_key = None
    
    preferred_logo_keys = ["logo", "hidden_mark", "hidden", "nf10"]
    available_asset_keys = fetch_discord_asset_keys(client_id)

    logo_asset_key = next((k for k in preferred_logo_keys if k in available_asset_keys), None)
    idle_image = logo_asset_key or normalize_image_key(PUBLIC_LOGO_URL)

    if logo_asset_key:
        _log(f"[Discord RPC] Using logo asset key: {logo_asset_key}")
    else:
        available_list = ", ".join(sorted(available_asset_keys)) if available_asset_keys else "(none)"
        _log(
            "[Discord RPC] No matching logo asset found for this app ID. "
            f"Available assets: {available_list}. Using PUBLIC_LOGO_URL fallback."
        )

    try:
        while True:
            raw = sys.stdin.readline(MAX_STDIN_LINE_CHARS + 1)
            if not raw:
                break
            if _stdin_line_is_oversized(raw):
                _drain_stdin_remainder()
                _log("[Discord RPC] Dropped oversized stdin line")
                continue
            line = raw.strip()
            if not line:
                continue
            try:
                payload = json.loads(line)
                cmd = payload.get("cmd")
                _log(f"[Discord RPC] Received command: {cmd}")

                if cmd == "idle":
                    if current_state != "idle":
                        state_start_time = app_start_time
                        current_state = "idle"

                    update_key = (
                        "idle",
                        "Browsing homepage",
                        None,
                        idle_image,
                        "Hidden",
                        None,
                        state_start_time,
                    )

                    last_update_key, changed = _emit_presence_update(
                        rpc,
                        update_key,
                        last_update_key,
                        details="Browsing homepage",
                        state=None,
                        large_image=idle_image,
                        large_text="Hidden" if idle_image else None,
                        start=state_start_time,
                    )
                    if changed:
                        _log("[Discord RPC] Updated to idle state")
                elif cmd == "series":
                    anime = is_anime_payload(payload)
                    title = clean_text(
                        payload.get("title"),
                        "Unknown Anime" if anime else "Unknown Manga",
                        128,
                    )
                    source = prettify_source(payload.get("source"))
                    chapter_count_raw = payload.get("chapterCount", 0)
                    cover = normalize_image_key(payload.get("cover", ""))

                    try:
                        chapter_count = max(0, int(chapter_count_raw))
                    except Exception:
                        chapter_count = 0

                    unit = "episodes" if anime else "chapters"
                    state_text = f"Viewing {unit} • {chapter_count}"
                    if source:
                        state_text += f" • {source}"

                    reading_marker = f"series|{'a' if anime else 'm'}|{title}|{source}|{chapter_count}"
                    if current_state != reading_marker:
                        state_start_time = int(time.time())
                        current_state = reading_marker

                    image_key = cover or idle_image

                    update_key = (
                        "series",
                        "anime" if anime else "manga",
                        title,
                        state_text[:128],
                        image_key,
                        title,
                        logo_asset_key,
                        state_start_time,
                    )

                    last_update_key, changed = _emit_presence_update(
                        rpc,
                        update_key,
                        last_update_key,
                        details=title,
                        state=state_text[:128],
                        large_image=image_key,
                        large_text=title,
                        small_image=logo_asset_key,
                        small_text="Hidden" if logo_asset_key else None,
                        start=state_start_time,
                    )
                    if changed:
                        kind = "episode list" if anime else "chapter list"
                        _log(f"[Discord RPC] Updated to {kind}: {title}")
                elif cmd == "reading":
                    title = clean_text(payload.get("title"), "Unknown Manga", 128)
                    chapter = format_chapter(payload.get("chapter"))
                    source = prettify_source(payload.get("source"))
                    cover = normalize_image_key(payload.get("cover", ""))
                    
                    state_text = f"Reading {chapter} • {source}" if source else f"Reading {chapter}"
                    
                    reading_marker = f"read|{title}|{chapter}|{source}"
                    if current_state != reading_marker:
                        state_start_time = int(time.time())
                        current_state = reading_marker
                    
                    image_key = cover or idle_image

                    update_key = (
                        "reading",
                        title,
                        state_text[:128],
                        image_key,
                        title,
                        logo_asset_key,
                        state_start_time,
                    )

                    last_update_key, changed = _emit_presence_update(
                        rpc,
                        update_key,
                        last_update_key,
                        details=f"Reading {title}"[:128],
                        state=state_text[:128],
                        large_image=image_key,
                        large_text=title,
                        small_image=logo_asset_key,
                        small_text="Hidden" if logo_asset_key else None,
                        start=state_start_time,
                    )
                    if changed:
                        _log(f"[Discord RPC] Updated to reading: {title} - {chapter}")
                elif cmd == "watching":
                    title = clean_text(payload.get("title"), "Unknown Anime", 128)
                    episode = format_episode(
                        payload.get("episode") or payload.get("chapter")
                    )
                    source = prettify_source(payload.get("source"))
                    cover = normalize_image_key(payload.get("cover", ""))

                    state_text = (
                        f"Watching {episode} • {source}"
                        if source
                        else f"Watching {episode}"
                    )

                    watching_marker = f"watch|{title}|{episode}|{source}"
                    if current_state != watching_marker:
                        state_start_time = int(time.time())
                        current_state = watching_marker

                    image_key = cover or idle_image

                    update_key = (
                        "watching",
                        title,
                        state_text[:128],
                        image_key,
                        title,
                        logo_asset_key,
                        state_start_time,
                    )

                    last_update_key, changed = _emit_presence_update(
                        rpc,
                        update_key,
                        last_update_key,
                        details=f"Watching {title}"[:128],
                        state=state_text[:128],
                        large_image=image_key,
                        large_text=title,
                        small_image=logo_asset_key,
                        small_text="Hidden" if logo_asset_key else None,
                        start=state_start_time,
                    )
                    if changed:
                        _log(f"[Discord RPC] Updated to watching: {title} - {episode}")
                elif cmd == "clear":
                    rpc.clear()
                    last_update_key = None
                    current_state = None
                elif cmd == "exit":
                    try:
                        rpc.clear()
                        last_update_key = None
                        time.sleep(0.5)
                    except Exception as e:
                        _log(f"[Discord RPC] Error during exit clear: {e}")
                    break
            except Exception as e:
                _log(f"[Discord RPC] Error processing payload: {str(e)}")
    except KeyboardInterrupt:
        pass

    try:
        rpc.close()
    except Exception as e:
        _log(f"[Discord RPC] Error during close: {e}")

if __name__ == "__main__":
    main()
