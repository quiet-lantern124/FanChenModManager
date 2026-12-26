"""Keyless Steam Workshop SSR browser, 4-tier mod classifier, BBCode cleaner & SSRF-safe thumbnail proxy.

Implements docs/STEAM_WORKSHOP_SPEC.md §4–§6 using pure Python 3.12 standard library:
- Parses Steam Community React-Query `#valve-ssr-data` JSON (int64 file sizes >2GB safe,
  1..5/-1 star ratings, PlayerLinkDetails author persona_name hydration, pagination).
- Server-side tag partitioning (`functional` -> excludedtags avatar/dual/flying;
  `appearance` -> requiredtags avatar) and `mostsubscribed` 365-day/toprated ordering.
- Deterministic 4-tier pre-download mod category classifier (`功能扩展` / `角色外观` / `辅助工具`).
- `ISteamRemoteStorage/GetPublishedFileDetails/v1/` full description fetcher + BBCode stripper.
- Strict SSRF-whitelisted thumbnail fetcher with 120-item thread-safe in-memory LRU cache.
"""

from __future__ import annotations

import collections
import html
import ipaddress
import json
import os
import re
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any, Optional

from .ai_gateway import build_opener, detect_system_proxy
from .deployer import load_state
from .paths import AppPaths, GAME_APP_ID
from .scanner import (
    is_numeric_steamid,
    load_merged_workshop_meta_cache,
    load_rules,
    scan_all_mods,
    upsert_workshop_meta_cache,
)

STEAM_APP_ID = GAME_APP_ID
WORKSHOP_BROWSE_URL = "https://steamcommunity.com/workshop/browse/"
PUBLISHED_FILE_DETAILS_URL = (
    "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/"
)

ALLOWED_THUMBNAIL_HOSTS: frozenset[str] = frozenset(
    {
        "images.steamusercontent.com",
        "steamuserimages-a.akamaihd.net",
        "cdn.akamai.steamstatic.com",
    }
)

_RESIZABLE_STEAM_CDN_HOSTS: frozenset[str] = frozenset(
    {
        "images.steamusercontent.com",
        "steamuserimages-a.akamaihd.net",
    }
)

_USER_AGENT = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)

_VALVE_SSR_SCRIPT_RE = re.compile(
    r'<script\b[^>]*\bid=["\']valve-ssr-data["\'][^>]*>(.*?)</script>',
    re.IGNORECASE | re.DOTALL,
)

# BBCode cleaning regexes (carefully scoped to real Steam BBCode tags so normal brackets like [SpeechInput] survive!)
_BBCODE_STRIP_BLOCK_RE = re.compile(
    r"\[(?:img|previewyoutube(?:=[^\]]*)?)\].*?\[/(?:img|previewyoutube)\]",
    re.IGNORECASE | re.DOTALL,
)
_BBCODE_HEADING_RE = re.compile(r"\[h([1-3])\](.*?)\[/h\1\]", re.IGNORECASE | re.DOTALL)
_BBCODE_URL_LABEL_RE = re.compile(r"\[url=([^\]]+)\](.*?)\[/url\]", re.IGNORECASE | re.DOTALL)
_BBCODE_URL_PLAIN_RE = re.compile(r"\[url\](.*?)\[/url\]", re.IGNORECASE | re.DOTALL)
_BBCODE_HR_RE = re.compile(r"\[hr\]\s*(?:\[/hr\])?", re.IGNORECASE)
_BBCODE_LIST_ITEM_RE = re.compile(r"\[\*\]\s*")
_BBCODE_KNOWN_TAG_RE = re.compile(
    r"\[/?(?:b|i|u|s|h[1-6]|quote|code|list|olist|spoiler|strike|noparse|table|tr|th|td)(?:=[^\]]*)?\]",
    re.IGNORECASE,
)
_MULTI_BLANK_LINES_RE = re.compile(r"\n{3,}")

# 4-tier classifier keyword tuples (docs/STEAM_WORKSHOP_SPEC.md §5)
_STRONG_CODE_KEYWORDS = ("bepinex", ".dll", "修改器", "trainer", "插件")
_STANDALONE_TOOL_KEYWORDS = ("写卡工具", "写卡小工具", "存档编辑器", "外部工具", "独立桌面工具")
_FUNCTIONAL_KEYWORDS = (
    "bepinex",
    ".dll",
    "修改器",
    "trainer",
    "插件",
    "功能",
    "ai",
    "语音",
    "tts",
    "记忆",
    "人格",
    "言灵",
    "qte",
    "自动",
    "优化",
    "qol",
    "助手",
    "攻略",
    "图谱",
    "生图",
    "编辑器",
    "系统",
    "减负",
    "神器",
    "倍率",
    "跳过",
)
_APPEARANCE_KEYWORDS = (
    "立绘",
    "外观",
    "泳装",
    "清凉",
    "霓裳",
    "服饰",
    "换装",
    "动态",
    "结缘",
    "合欢",
    "双修",
    "御剑",
    "化身",
    "18+",
    "r18",
)
_APPEARANCE_TAGS = frozenset({"avatar", "dual", "flying"})

_BROWSE_CACHE_TTL_SEC = 90.0
_BROWSE_CACHE_MAX = 64
_DETAILS_CACHE_TTL_SEC = 120.0
_DETAILS_CACHE_MAX = 256
_THUMB_CACHE_MAX = 120
_MAX_THUMB_BYTES = 8 * 1024 * 1024  # 8 MB safety ceiling


class WorkshopSSRFError(PermissionError):
    """Raised when a thumbnail URL violates the strict Steam CDN HTTPS domain whitelist."""


class _TTLLRUCache:
    """Thread-safe bounded TTL LRU cache."""

    def __init__(self, max_entries: int, ttl_sec: Optional[float] = None) -> None:
        self._max_entries = max(1, int(max_entries))
        self._ttl_sec = ttl_sec
        self._lock = threading.RLock()
        self._store: collections.OrderedDict[Any, tuple[float, Any]] = collections.OrderedDict()

    def get(self, key: Any) -> Any:
        now = time.monotonic()
        with self._lock:
            hit = self._store.get(key)
            if hit is None:
                return None
            ts, val = hit
            if self._ttl_sec is not None and (now - ts) > self._ttl_sec:
                self._store.pop(key, None)
                return None
            self._store.move_to_end(key)
            return val

    def set(self, key: Any, value: Any) -> None:
        now = time.monotonic()
        with self._lock:
            if key in self._store:
                self._store.move_to_end(key)
            self._store[key] = (now, value)
            while len(self._store) > self._max_entries:
                self._store.popitem(last=False)

    def clear(self) -> None:
        with self._lock:
            self._store.clear()


_BROWSE_CACHE = _TTLLRUCache(max_entries=_BROWSE_CACHE_MAX, ttl_sec=_BROWSE_CACHE_TTL_SEC)
_DETAILS_CACHE = _TTLLRUCache(max_entries=_DETAILS_CACHE_MAX, ttl_sec=_DETAILS_CACHE_TTL_SEC)
_THUMB_CACHE = _TTLLRUCache(max_entries=_THUMB_CACHE_MAX, ttl_sec=600.0)


def clear_workshop_caches() -> None:
    """Clear all in-memory Workshop browse, details, and thumbnail caches."""
    _BROWSE_CACHE.clear()
    _DETAILS_CACHE.clear()
    _THUMB_CACHE.clear()


def _safe_int64(value: Any, default: int = 0) -> int:
    """Parse arbitrary-precision integer safely (supports >2GB Steam file_size strings)."""
    if value is None or isinstance(value, bool):
        return default
    if isinstance(value, int):
        return value
    s = str(value).strip()
    if not s:
        return default
    try:
        return int(s)
    except ValueError:
        try:
            return int(float(s))
        except (ValueError, OverflowError):
            return default


def _normalize_tags(raw_tags: Any) -> list[dict[str, str]]:
    out: list[dict[str, str]] = []
    if not isinstance(raw_tags, list):
        return out
    for item in raw_tags:
        if isinstance(item, dict):
            tag_val = str(item.get("tag") or item.get("display_name") or "").strip()
            disp_val = str(item.get("display_name") or tag_val).strip()
            if tag_val:
                out.append({"tag": tag_val, "display_name": disp_val or tag_val})
        elif isinstance(item, str) and item.strip():
            s = item.strip()
            out.append({"tag": s, "display_name": s})
    return out


def strip_steam_bbcode(text: str) -> str:
    """Convert Steam Workshop BBCode description into clean, readable plain text paragraphs."""
    if not text:
        return ""
    cleaned = html.unescape(str(text)).replace("\r\n", "\n").replace("\r", "\n")
    cleaned = _BBCODE_STRIP_BLOCK_RE.sub("", cleaned)
    cleaned = _BBCODE_HEADING_RE.sub(lambda m: f"\n\n{m.group(2).strip()}\n", cleaned)
    cleaned = _BBCODE_URL_LABEL_RE.sub(lambda m: m.group(2).strip() or m.group(1).strip(), cleaned)
    cleaned = _BBCODE_URL_PLAIN_RE.sub(lambda m: m.group(1).strip(), cleaned)
    cleaned = _BBCODE_HR_RE.sub("\n----------------\n", cleaned)
    cleaned = _BBCODE_LIST_ITEM_RE.sub("\n- ", cleaned)
    cleaned = _BBCODE_KNOWN_TAG_RE.sub("", cleaned)
    lines = [ln.rstrip() for ln in cleaned.split("\n")]
    cleaned = "\n".join(lines).strip()
    cleaned = _MULTI_BLANK_LINES_RE.sub("\n\n", cleaned)
    return cleaned


def classify_workshop_item(
    publishedfileid: str,
    title: str,
    short_desc: str,
    tags: Any,
    rules: Optional[dict[str, Any]] = None,
    local_mod_map: Optional[dict[str, Any]] = None,
) -> str:
    """Deterministic 4-tier Workshop mod classifier (`功能扩展` | `角色外观` | `辅助工具`)."""
    fid = str(publishedfileid or "").strip()

    # Tier 1: Exact local installed ModInfo override
    if local_mod_map and fid in local_mod_map:
        loc = local_mod_map[fid]
        cat = getattr(loc, "category_label", None) if not isinstance(loc, dict) else loc.get("category_label")
        if cat in ("功能扩展", "角色外观", "辅助工具"):
            return str(cat)

    # Tier 2: Curated rules.json known_mods match
    if isinstance(rules, dict):
        known_mods = rules.get("known_mods")
        if isinstance(known_mods, dict):
            for _rule_id, entry in known_mods.items():
                if isinstance(entry, dict) and (
                    fid == str(_rule_id)
                    or fid in [str(x) for x in entry.get("workshop_ids", [])]
                ):
                    cat_override = str(entry.get("category") or "").strip()
                    return cat_override if cat_override in ("功能扩展", "角色外观", "辅助工具") else "功能扩展"

    # Tier 3: Official Steam Workshop tags (`avatar`, `dual`, `flying`)
    norm_tags = _normalize_tags(tags)
    tag_set = {t["tag"].lower() for t in norm_tags}
    combined_low = f"{title or ''}\n{short_desc or ''}".lower()

    if (tag_set & _APPEARANCE_TAGS) and not any(kw in combined_low for kw in _STRONG_CODE_KEYWORDS):
        return "角色外观"

    # Tier 4: Title & description keyword heuristics + 37-character NPC dictionary
    if any(kw in combined_low for kw in _STANDALONE_TOOL_KEYWORDS) and not any(
        kw in combined_low for kw in ("bepinex", ".dll", "插件")
    ):
        return "辅助工具"

    if any(kw in combined_low for kw in _FUNCTIONAL_KEYWORDS):
        return "功能扩展"

    if any(kw in combined_low for kw in _APPEARANCE_KEYWORDS):
        return "角色外观"

    if isinstance(rules, dict):
        npc_names = rules.get("npc_names")
        if isinstance(npc_names, dict):
            for cname in npc_names.values():
                cname_s = str(cname or "").strip()
                if cname_s and cname_s in (title or "") or (cname_s and cname_s in (short_desc or "")):
                    return "角色外观"

    return "功能扩展"


def _extract_authors_from_queries(queries: list[Any]) -> dict[str, str]:
    authors: dict[str, str] = {}
    for q in queries:
        if not isinstance(q, dict):
            continue
        qkey = q.get("queryKey")
        state = q.get("state")
        data = state.get("data") if isinstance(state, dict) else None

        if isinstance(qkey, list) and len(qkey) >= 2 and str(qkey[0]) == "PlayerLinkDetails":
            steamid = str(qkey[1]).strip()
            persona = ""
            if isinstance(data, dict):
                pub = data.get("public_data")
                if isinstance(pub, dict):
                    persona = str(pub.get("persona_name") or "").strip()
                if not persona:
                    persona = str(data.get("persona_name") or "").strip()
            if steamid and persona:
                authors[steamid] = persona

        if isinstance(data, dict) and isinstance(data.get("accounts"), list):
            for acc in data["accounts"]:
                if not isinstance(acc, dict):
                    continue
                pub = acc.get("public_data") if isinstance(acc.get("public_data"), dict) else acc
                sid = str(pub.get("steamid") or "").strip()
                pname = str(pub.get("persona_name") or "").strip()
                if sid and pname:
                    authors.setdefault(sid, pname)
    return authors


def parse_valve_ssr_html(html_text: str) -> dict[str, Any]:
    """Extract pagination, hydrated author nicknames, and items from Steam `#valve-ssr-data` HTML."""
    empty_result: dict[str, Any] = {
        "found_ssr": False,
        "current_page": 1,
        "total_pages": 1,
        "total_count": 0,
        "authors_by_steamid": {},
        "items": [],
    }
    if not html_text:
        return empty_result

    match = _VALVE_SSR_SCRIPT_RE.search(html_text)
    if match is None:
        return empty_result

    raw_script_json = match.group(1).strip()
    if not raw_script_json:
        return empty_result

    try:
        outer = json.loads(raw_script_json)
    except json.JSONDecodeError:
        return empty_result

    if not isinstance(outer, dict):
        return empty_result

    render_ctx = outer.get("renderContext")
    raw_query_data = render_ctx.get("queryData") if isinstance(render_ctx, dict) else outer.get("queryData")
    if isinstance(raw_query_data, str):
        try:
            query_data = json.loads(raw_query_data)
        except json.JSONDecodeError:
            return empty_result
    elif isinstance(raw_query_data, dict):
        query_data = raw_query_data
    else:
        return empty_result

    queries = query_data.get("queries") if isinstance(query_data, dict) else None
    if not isinstance(queries, list):
        return empty_result

    authors_by_steamid = _extract_authors_from_queries(queries)
    browse_data: Optional[dict[str, Any]] = None

    for q in queries:
        if not isinstance(q, dict):
            continue
        qkey = q.get("queryKey")
        state = q.get("state")
        data = state.get("data") if isinstance(state, dict) else None
        if not isinstance(data, dict):
            continue
        if isinstance(qkey, list) and qkey and "workshop_browse" in str(qkey[0]).lower():
            browse_data = data
            break
        if "results" in data and ("total_count" in data or "total_pages" in data):
            browse_data = data

    if browse_data is None:
        return {
            **empty_result,
            "found_ssr": True,
            "authors_by_steamid": authors_by_steamid,
        }

    current_page = max(1, _safe_int64(browse_data.get("current_page"), 1))
    total_pages = max(1, _safe_int64(browse_data.get("total_pages"), 1))
    total_count = max(0, _safe_int64(browse_data.get("total_count"), 0))
    raw_results = browse_data.get("results") if isinstance(browse_data.get("results"), list) else []

    parsed_items: list[dict[str, Any]] = []
    for raw in raw_results:
        if not isinstance(raw, dict):
            continue
        fid = str(raw.get("publishedfileid") or "").strip()
        if not fid:
            continue
        creator_id = str(raw.get("creator") or "").strip()
        author = str(
            raw.get("author")
            or raw.get("creator_name")
            or authors_by_steamid.get(creator_id, "")
            or ""
        ).strip()
        title = html.unescape(str(raw.get("title") or "").strip())
        short_desc = strip_steam_bbcode(str(raw.get("short_description") or raw.get("description") or ""))
        preview_url = str(raw.get("preview_url") or "").strip()
        file_size_bytes = max(0, _safe_int64(raw.get("file_size"), 0))
        raw_star = _safe_int64(raw.get("star_rating"), -1)
        star_rating = raw_star if 1 <= raw_star <= 5 else -1

        parsed_items.append(
            {
                "publishedfileid": fid,
                "title": title,
                "author": author,
                "creator_steamid": creator_id,
                "short_description": short_desc,
                "preview_url": preview_url,
                "file_size_bytes": file_size_bytes,
                "time_created": max(0, _safe_int64(raw.get("time_created"), 0)),
                "time_updated": max(0, _safe_int64(raw.get("time_updated"), 0)),
                "subscriptions": max(0, _safe_int64(raw.get("subscriptions"), 0)),
                "lifetime_subscriptions": max(0, _safe_int64(raw.get("lifetime_subscriptions"), 0)),
                "favorited": max(0, _safe_int64(raw.get("favorited"), 0)),
                "views": max(0, _safe_int64(raw.get("views"), 0)),
                "num_comments": max(0, _safe_int64(raw.get("num_comments_public"), 0)),
                "star_rating": star_rating,
                "total_votes": max(0, _safe_int64(raw.get("total_votes"), 0)),
                "tags": _normalize_tags(raw.get("tags")),
            }
        )

    return {
        "found_ssr": True,
        "current_page": current_page,
        "total_pages": total_pages,
        "total_count": total_count,
        "authors_by_steamid": authors_by_steamid,
        "items": parsed_items,
    }


def is_allowed_thumbnail_url(url: str) -> bool:
    """Return True only if url strictly targets a whitelisted Steam HTTPS image CDN."""
    try:
        validate_thumbnail_url(url)
        return True
    except WorkshopSSRFError:
        return False


def validate_thumbnail_url(url: str) -> str:
    """Validate thumbnail URL against SSRF attacks and return normalized HTTPS CDN URL."""
    clean = str(url or "").strip()
    if not clean or any(ch in clean for ch in ("\r", "\n", "\t", " ")):
        raise WorkshopSSRFError("无效的缩略图 URL")

    parsed = urllib.parse.urlparse(clean)
    if parsed.scheme.lower() != "https":
        raise WorkshopSSRFError(f"仅允许 HTTPS 协议的 Steam 缩略图地址: {parsed.scheme}")
    if parsed.username or parsed.password:
        raise WorkshopSSRFError("禁止在缩略图 URL 中携带凭据信息")
    if parsed.port not in (None, 443):
        raise WorkshopSSRFError(f"禁止访问非标准端口: {parsed.port}")

    host = (parsed.hostname or "").strip().lower().rstrip(".")
    if not host:
        raise WorkshopSSRFError("缺少缩略图主机名")

    # Explicitly block any IPv4/IPv6 literal
    try:
        ipaddress.ip_address(host)
        raise WorkshopSSRFError("禁止直接请求 IP 地址")
    except ValueError:
        pass

    if host not in ALLOWED_THUMBNAIL_HOSTS:
        raise WorkshopSSRFError(f"域名不在 Steam 官方缩略图白名单内: {host}")

    if ".." in parsed.path.split("/"):
        raise WorkshopSSRFError("缩略图路径包含非法上级目录段 (..)")

    # Append server-side 256x256 fit resize parameters on Steam UGC CDN when absent
    query_str = parsed.query
    if host in _RESIZABLE_STEAM_CDN_HOSTS and "imw=" not in query_str.lower():
        resize_qs = "imw=256&imh=256&ima=fit"
        query_str = f"{query_str}&{resize_qs}" if query_str else resize_qs

    rebuilt = urllib.parse.urlunparse(
        ("https", host, parsed.path or "/", "", query_str, "")
    )
    return rebuilt


def _sniff_image_mime(data: bytes, header_ctype: str) -> Optional[str]:
    low = (header_ctype or "").split(";", 1)[0].strip().lower()
    if data.startswith(b"\x89PNG\r\n\x1a\n"):
        return "image/png"
    if data.startswith(b"\xff\xd8\xff"):
        return "image/jpeg"
    if len(data) >= 12 and data[:4] == b"RIFF" and data[8:12] == b"WEBP":
        return "image/webp"
    if data.startswith((b"GIF87a", b"GIF89a")):
        return "image/gif"
    if low in ("image/png", "image/jpeg", "image/webp", "image/gif") and data:
        return low
    return None


def fetch_workshop_thumbnail(
    url: str,
    opener: Any = None,
) -> Optional[tuple[bytes, str]]:
    """Fetch a Workshop preview thumbnail strictly from whitelisted Steam CDNs (120-item LRU cache)."""
    normalized_url = validate_thumbnail_url(url)
    cache_key = (normalized_url, id(opener) if opener is not None else 0)
    cached = _THUMB_CACHE.get(cache_key)
    if cached is not None:
        return cached

    active_opener = opener if opener is not None else build_opener(normalized_url, use_system_proxy=True)
    req = urllib.request.Request(
        normalized_url,
        headers={
            "User-Agent": _USER_AGENT,
            "Accept": "image/webp,image/apng,image/png,image/jpeg,image/*;q=0.8",
        },
        method="GET",
    )

    try:
        with active_opener.open(req, timeout=10.0) as resp:
            status = getattr(resp, "status", 200)
            if status != 200:
                return None
            hdrs = getattr(resp, "headers", {}) or {}
            ctype = hdrs.get("Content-Type") or hdrs.get("content-type") or ""
            raw = resp.read(_MAX_THUMB_BYTES + 1)
    except (urllib.error.URLError, OSError, TimeoutError, ValueError):
        return None

    if not raw or len(raw) > _MAX_THUMB_BYTES:
        return None

    mime = _sniff_image_mime(raw, ctype)
    if mime is None:
        return None

    result = (raw, mime)
    _THUMB_CACHE.set(cache_key, result)
    return result


def _dir_latest_mtime(folder: Path) -> int:
    """Fast check of mod directory/manifest mtime for remote update comparison."""
    if not folder.exists():
        return 0
    best = 0.0
    try:
        best = folder.stat().st_mtime
        for child_name in ("mod.json", "mod.json.fanchen_disabled", "component.txt"):
            cp = folder / child_name
            if cp.exists():
                best = max(best, cp.stat().st_mtime)
        for child in folder.iterdir():
            try:
                best = max(best, child.stat().st_mtime)
            except OSError:
                continue
    except OSError:
        pass
    return int(best)


def _build_workshop_browse_url(
    *,
    sort: str,
    category: str,
    query: str,
    page: int,
    days: int,
) -> str:
    params: list[tuple[str, str]] = [
        ("appid", STEAM_APP_ID),
        ("section", "readytouseitems"),
        ("l", "schinese"),
    ]

    if sort == "toprated":
        params.extend([("browsesort", "toprated"), ("actualsort", "toprated")])
    elif sort == "mostrecent":
        params.extend([("browsesort", "mostrecent"), ("actualsort", "mostrecent")])
    elif sort == "mostsubscribed":
        # Avoid Steam SSR's silent fallback on legacy `mostsubscribed` by querying 365-day high-volume pool
        params.extend([("browsesort", "trend"), ("actualsort", "trend"), ("days", "365")])
    else:
        params.extend([("browsesort", "trend"), ("actualsort", "trend"), ("days", str(days))])

    if query:
        params.append(("searchtext", query))

    if category == "appearance":
        params.append(("requiredtags[]", "avatar"))
    elif category == "functional":
        for ex_tag in ("avatar", "dual", "flying"):
            params.append(("excludedtags[]", ex_tag))

    params.append(("p", str(max(1, page))))
    return f"{WORKSHOP_BROWSE_URL}?{urllib.parse.urlencode(params)}"


def _fetch_ssr_page(url: str, opener: Any = None) -> dict[str, Any]:
    active_opener = opener if opener is not None else build_opener(url, use_system_proxy=True)
    req = urllib.request.Request(
        url,
        headers={
            "User-Agent": _USER_AGENT,
            "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
            "Accept-Language": "zh-CN,zh;q=0.9,en;q=0.6",
        },
        method="GET",
    )
    with active_opener.open(req, timeout=12.0) as resp:
        raw = resp.read()
    html_text = raw.decode("utf-8", errors="replace")
    return parse_valve_ssr_html(html_text)


def _format_browse_item(
    raw_item: dict[str, Any],
    rules: dict[str, Any],
    local_by_wid: dict[str, Any],
) -> dict[str, Any]:
    fid = str(raw_item["publishedfileid"])
    title = str(raw_item.get("title") or "")
    short_desc = str(raw_item.get("short_description") or "")
    tags = raw_item.get("tags") or []
    preview_url = str(raw_item.get("preview_url") or "").strip()

    category_label = classify_workshop_item(
        publishedfileid=fid,
        title=title,
        short_desc=short_desc,
        tags=tags,
        rules=rules,
        local_mod_map=local_by_wid,
    )

    local_mod = local_by_wid.get(fid)
    is_installed = local_mod is not None
    has_remote_update = False
    if local_mod is not None and raw_item.get("time_updated", 0) > 0 and local_mod.source_path:
        local_mtime = _dir_latest_mtime(Path(local_mod.source_path))
        if local_mtime > 0 and int(raw_item["time_updated"]) > local_mtime + 60:
            has_remote_update = True

    thumb_proxy = (
        f"/api/workshop/thumb?url={urllib.parse.quote(preview_url, safe='')}"
        if preview_url and is_allowed_thumbnail_url(preview_url)
        else ""
    )

    return {
        "publishedfileid": fid,
        "title": title,
        "author": str(raw_item.get("author") or ""),
        "creator_steamid": str(raw_item.get("creator_steamid") or ""),
        "category_label": category_label,
        "short_description": short_desc,
        "preview_url": preview_url,
        "thumb_proxy_url": thumb_proxy,
        "file_size_bytes": int(raw_item.get("file_size_bytes", 0)),
        "time_created": int(raw_item.get("time_created", 0)),
        "time_updated": int(raw_item.get("time_updated", 0)),
        "subscriptions": int(raw_item.get("subscriptions", 0)),
        "lifetime_subscriptions": int(raw_item.get("lifetime_subscriptions", 0)),
        "favorited": int(raw_item.get("favorited", 0)),
        "views": int(raw_item.get("views", 0)),
        "star_rating": int(raw_item.get("star_rating", -1)),
        "total_votes": int(raw_item.get("total_votes", 0)),
        "tags": tags,
        "is_installed_locally": is_installed,
        "local_mod_id": local_mod.id if local_mod is not None else None,
        "local_enabled": bool(local_mod.enabled) if local_mod is not None else False,
        "local_deployed": bool(local_mod.deployed) if local_mod is not None else False,
        "has_remote_update": has_remote_update,
        "workshop_page_url": f"https://steamcommunity.com/sharedfiles/filedetails/?id={fid}",
        "steam_protocol_url": f"steam://url/CommunityFilePage/{fid}",
    }


def _browse_local_subscribed(
    local_by_wid: dict[str, Any],
    *,
    meta_cache: Optional[dict[str, dict[str, Any]]] = None,
    sort: str,
    query: str,
    page: int,
    proxy_summary: str,
) -> dict[str, Any]:
    """Offline-capable browse view for `category='subscribed'` showing locally subscribed Workshop items."""
    q_low = query.lower()
    resolved_cache = meta_cache or {}
    items: list[dict[str, Any]] = []
    for wid, mod in local_by_wid.items():
        cached = resolved_cache.get(wid, {})
        cached_author = str(cached.get("author") or "").strip()
        eff_author = (
            mod.author
            if (mod.author and not is_numeric_steamid(mod.author))
            else (cached_author if not is_numeric_steamid(cached_author) else "")
        )
        eff_preview = str(cached.get("preview_url") or "").strip()
        eff_thumb = mod.cover_url or ""
        if eff_thumb.lower().startswith("https://") and is_allowed_thumbnail_url(eff_thumb):
            eff_thumb = f"/api/workshop/thumb?url={urllib.parse.quote(eff_thumb, safe='')}"
        elif not eff_thumb and eff_preview and is_allowed_thumbnail_url(eff_preview):
            eff_thumb = f"/api/workshop/thumb?url={urllib.parse.quote(eff_preview, safe='')}"

        if q_low and q_low not in mod.name.lower() and q_low not in (mod.summary or "").lower() and q_low not in wid:
            continue
        local_mtime = _dir_latest_mtime(Path(mod.source_path)) if mod.source_path else 0
        mtime = max(local_mtime, int(cached.get("time_updated", 0) or 0))
        items.append(
            {
                "publishedfileid": wid,
                "title": mod.name,
                "author": eff_author,
                "creator_steamid": "",
                "category_label": mod.category_label,
                "short_description": mod.summary or "",
                "preview_url": eff_preview,
                "thumb_proxy_url": eff_thumb,
                "file_size_bytes": int(mod.size_bytes),
                "time_created": local_mtime,
                "time_updated": mtime,
                "subscriptions": int(cached.get("subscriptions", 0) or 0),
                "lifetime_subscriptions": int(cached.get("subscriptions", 0) or 0),
                "favorited": 0,
                "views": 0,
                "star_rating": int(cached.get("star_rating", -1) or -1),
                "total_votes": int(cached.get("total_votes", 0) or 0),
                "tags": [{"tag": "avatar", "display_name": "avatar"}] if mod.mod_type == "native_ugc" else [],
                "is_installed_locally": True,
                "local_mod_id": mod.id,
                "local_enabled": bool(mod.enabled),
                "local_deployed": bool(mod.deployed),
                "has_remote_update": False,
                "workshop_page_url": f"https://steamcommunity.com/sharedfiles/filedetails/?id={wid}",
                "steam_protocol_url": f"steam://url/CommunityFilePage/{wid}",
            }
        )

    if sort == "mostrecent":
        items.sort(key=lambda x: x["time_updated"], reverse=True)
    else:
        items.sort(key=lambda x: (not x["local_enabled"], x["title"]))

    per_page = 30
    total_count = len(items)
    total_pages = max(1, (total_count + per_page - 1) // per_page)
    cur_page = min(max(1, page), total_pages)
    start = (cur_page - 1) * per_page
    return {
        "ok": True,
        "app_id": STEAM_APP_ID,
        "sort": sort,
        "category": "subscribed",
        "query": query,
        "page": cur_page,
        "total_pages": total_pages,
        "total_count": total_count,
        "proxy_summary": proxy_summary,
        "items": items[start : start + per_page],
    }


def browse_workshop(
    paths: AppPaths,
    *,
    sort: str = "trend",
    category: str = "all",
    query: str = "",
    page: int = 1,
    days: int = 7,
    opener: Any = None,
) -> dict[str, Any]:
    """Browse/search Steam Workshop (AppID 4209920) via keyless SSR JSON with 90s TTL cache & local mod cross-ref."""
    clean_sort = str(sort or "trend").strip().lower()
    if clean_sort not in ("trend", "toprated", "mostsubscribed", "mostrecent"):
        clean_sort = "trend"

    clean_cat = str(category or "all").strip().lower()
    if clean_cat not in ("all", "functional", "appearance", "subscribed"):
        clean_cat = "all"

    clean_query = str(query or "").strip()
    clean_page = max(1, int(page or 1))
    clean_days = int(days or 7)
    if clean_days not in (1, 7, 30, 90, 180, 365):
        clean_days = 7

    proxy_summary = detect_system_proxy()["summary"]
    rules = load_rules(paths=paths)
    state = load_state(paths)
    local_mods = scan_all_mods(paths, state=state, rules=rules)
    local_by_wid = {str(m.workshop_id): m for m in local_mods if m.workshop_id}

    if clean_cat == "subscribed":
        return _browse_local_subscribed(
            local_by_wid,
            meta_cache=load_merged_workshop_meta_cache(paths),
            sort=clean_sort,
            query=clean_query,
            page=clean_page,
            proxy_summary=proxy_summary,
        )

    cache_key = (
        clean_sort,
        clean_cat,
        clean_query,
        clean_page,
        clean_days,
        id(opener) if opener is not None else 0,
    )
    ssr_data = _BROWSE_CACHE.get(cache_key)

    if ssr_data is None:
        target_url = _build_workshop_browse_url(
            sort=clean_sort,
            category=clean_cat,
            query=clean_query,
            page=clean_page,
            days=clean_days,
        )
        try:
            ssr_data = _fetch_ssr_page(target_url, opener=opener)
            # For mostsubscribed page 1 without search query, optionally merge toprated page 1
            # if using real network or mock opener supports it, then stable-sort by subscriptions desc.
            if clean_sort == "mostsubscribed" and ssr_data.get("items"):
                raw_list = list(ssr_data["items"])
                if clean_page == 1 and not clean_query:
                    try:
                        top_url = _build_workshop_browse_url(
                            sort="toprated",
                            category=clean_cat,
                            query="",
                            page=1,
                            days=365,
                        )
                        top_ssr = _fetch_ssr_page(top_url, opener=opener)
                        seen_ids = {it["publishedfileid"] for it in raw_list}
                        for extra_it in top_ssr.get("items", []):
                            if extra_it["publishedfileid"] not in seen_ids:
                                seen_ids.add(extra_it["publishedfileid"])
                                raw_list.append(extra_it)
                    except Exception:
                        pass
                raw_list.sort(
                    key=lambda x: (int(x.get("subscriptions", 0)), int(x.get("lifetime_subscriptions", 0))),
                    reverse=True,
                )
                ssr_data = {
                    **ssr_data,
                    "items": raw_list[:30],
                }
            _BROWSE_CACHE.set(cache_key, ssr_data)
        except (urllib.error.URLError, OSError, TimeoutError) as exc:
            return {
                "ok": False,
                "app_id": STEAM_APP_ID,
                "sort": clean_sort,
                "category": clean_cat,
                "query": clean_query,
                "page": clean_page,
                "total_pages": 1,
                "total_count": 0,
                "proxy_summary": proxy_summary,
                "error": f"连接 Steam 创意工坊失败，请检查网络或系统代理设置: {exc}",
                "items": [],
            }

    items_out = [
        _format_browse_item(raw_it, rules=rules, local_by_wid=local_by_wid)
        for raw_it in ssr_data.get("items", [])
    ]

    if items_out:
        merged_cache = upsert_workshop_meta_cache(paths, items_out)
        for it in items_out:
            cached = merged_cache.get(it["publishedfileid"])
            if isinstance(cached, dict):
                c_auth = str(cached.get("author") or "").strip()
                if (not it.get("author") or is_numeric_steamid(it.get("author"))) and c_auth and not is_numeric_steamid(c_auth):
                    it["author"] = c_auth
                if int(it.get("star_rating", -1)) <= 0 and int(cached.get("star_rating", -1)) > 0:
                    it["star_rating"] = int(cached["star_rating"])

    return {
        "ok": True,
        "app_id": STEAM_APP_ID,
        "sort": clean_sort,
        "category": clean_cat,
        "query": clean_query,
        "page": int(ssr_data.get("current_page", clean_page)),
        "total_pages": int(ssr_data.get("total_pages", 1)),
        "total_count": int(ssr_data.get("total_count", len(items_out))),
        "proxy_summary": proxy_summary,
        "items": items_out,
    }


def get_workshop_details(
    file_ids: list[str],
    opener: Any = None,
    paths: Optional[AppPaths] = None,
) -> dict[str, Any]:
    """Fetch full BBCode & plain-text descriptions via keyless POST GetPublishedFileDetails/v1/."""
    clean_ids: list[str] = []
    seen: set[str] = set()
    for raw in file_ids or []:
        for tok in str(raw or "").split(","):
            s = tok.strip()
            if s.isdigit() and s not in seen:
                seen.add(s)
                clean_ids.append(s)
            if len(clean_ids) >= 50:
                break
        if len(clean_ids) >= 50:
            break

    if not clean_ids:
        raise ValueError("缺少有效的创意工坊物品 ID")

    rules = load_rules(paths=paths)
    local_by_wid: dict[str, Any] = {}
    if paths is not None:
        local_mods = scan_all_mods(paths, state=load_state(paths), rules=rules)
        local_by_wid = {str(m.workshop_id): m for m in local_mods if m.workshop_id}

    opener_tag = id(opener) if opener is not None else 0
    cached_by_id: dict[str, dict[str, Any]] = {}
    missing_ids: list[str] = []

    for fid in clean_ids:
        hit = _DETAILS_CACHE.get((fid, opener_tag))
        if hit is not None:
            cached_by_id[fid] = dict(hit)
        else:
            missing_ids.append(fid)

    if missing_ids:
        form_pairs: list[tuple[str, str]] = [("itemcount", str(len(missing_ids)))]
        for idx, fid in enumerate(missing_ids):
            form_pairs.append((f"publishedfileids[{idx}]", fid))
        encoded_body = urllib.parse.urlencode(form_pairs).encode("utf-8")

        active_opener = (
            opener
            if opener is not None
            else build_opener(PUBLISHED_FILE_DETAILS_URL, use_system_proxy=True)
        )
        req = urllib.request.Request(
            PUBLISHED_FILE_DETAILS_URL,
            data=encoded_body,
            headers={
                "User-Agent": _USER_AGENT,
                "Content-Type": "application/x-www-form-urlencoded; charset=utf-8",
                "Accept": "application/json",
            },
            method="POST",
        )
        try:
            with active_opener.open(req, timeout=12.0) as resp:
                raw_json = resp.read().decode("utf-8", errors="replace")
            parsed = json.loads(raw_json)
        except (urllib.error.URLError, OSError, TimeoutError, json.JSONDecodeError) as exc:
            return {
                "ok": False,
                "error": f"获取创意工坊详情失败: {exc}",
                "items": [],
                "details": {},
            }

        details_list = (
            (parsed.get("response") or {}).get("publishedfiledetails")
            if isinstance(parsed, dict)
            else None
        )
        if isinstance(details_list, list):
            for entry in details_list:
                if not isinstance(entry, dict):
                    continue
                fid = str(entry.get("publishedfileid") or "").strip()
                if not fid:
                    continue
                raw_desc = str(entry.get("description") or "")
                clean_desc = strip_steam_bbcode(raw_desc)
                title = html.unescape(str(entry.get("title") or "").strip())
                tags = _normalize_tags(entry.get("tags"))
                preview_url = str(entry.get("preview_url") or "").strip()
                thumb_proxy = (
                    f"/api/workshop/thumb?url={urllib.parse.quote(preview_url, safe='')}"
                    if preview_url and is_allowed_thumbnail_url(preview_url)
                    else ""
                )
                cat_label = classify_workshop_item(
                    publishedfileid=fid,
                    title=title,
                    short_desc=clean_desc[:300],
                    tags=tags,
                    rules=rules,
                    local_mod_map=local_by_wid,
                )
                normalized = {
                    "publishedfileid": fid,
                    "result": int(_safe_int64(entry.get("result"), 0)),
                    "title": title,
                    "creator_steamid": str(entry.get("creator") or ""),
                    "category_label": cat_label,
                    "description_bbcode": raw_desc,
                    "description_text": clean_desc,
                    "preview_url": preview_url,
                    "thumb_proxy_url": thumb_proxy,
                    "file_size_bytes": max(0, _safe_int64(entry.get("file_size"), 0)),
                    "time_created": max(0, _safe_int64(entry.get("time_created"), 0)),
                    "time_updated": max(0, _safe_int64(entry.get("time_updated"), 0)),
                    "subscriptions": max(0, _safe_int64(entry.get("subscriptions"), 0)),
                    "lifetime_subscriptions": max(0, _safe_int64(entry.get("lifetime_subscriptions"), 0)),
                    "favorited": max(0, _safe_int64(entry.get("favorited"), 0)),
                    "views": max(0, _safe_int64(entry.get("views"), 0)),
                    "tags": tags,
                    "workshop_page_url": f"https://steamcommunity.com/sharedfiles/filedetails/?id={fid}",
                    "steam_protocol_url": f"steam://url/CommunityFilePage/{fid}",
                }
                _DETAILS_CACHE.set((fid, opener_tag), normalized)
                cached_by_id[fid] = normalized

    ordered: list[dict[str, Any]] = []
    details_map: dict[str, dict[str, Any]] = {}
    for fid in clean_ids:
        item = cached_by_id.get(fid)
        if item is not None:
            item_copy = dict(item)
            loc = local_by_wid.get(fid)
            item_copy["is_installed_locally"] = loc is not None
            item_copy["local_mod_id"] = loc.id if loc is not None else None
            item_copy["local_enabled"] = bool(loc.enabled) if loc is not None else False
            ordered.append(item_copy)
            details_map[fid] = item_copy

    if paths is not None and ordered:
        merged_cache = upsert_workshop_meta_cache(paths, ordered)
        for it in ordered:
            cached = merged_cache.get(it["publishedfileid"])
            if isinstance(cached, dict):
                c_auth = str(cached.get("author") or "").strip()
                if c_auth and not is_numeric_steamid(c_auth):
                    it["author"] = c_auth
                if int(cached.get("star_rating", -1)) > 0:
                    it["star_rating"] = int(cached["star_rating"])
                if int(cached.get("total_votes", 0)) > 0 and not it.get("total_votes"):
                    it["total_votes"] = int(cached["total_votes"])

    return {
        "ok": True,
        "items": ordered,
        "details": details_map,
    }


get_workshop_item_details = get_workshop_details
