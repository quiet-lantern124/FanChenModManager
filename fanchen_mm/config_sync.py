"""Safe reader/updater for 《不问凡尘》 (WorldApart) AI configuration files.

Handles:
- AppData/LocalLow/Nuverse/WorldApart/settings.json (preserving all unrelated fields,
  redacting apiKey in all responses, trimming leading/trailing URL whitespace)
- AppData/LocalLow/Nuverse/WorldApart/ainpc_custom.json (preserving _examples,
  exposing max_tokens, structured_output, headers, extra_body & reasoning_effort helper)
- Curated late-2026 Google Gemini model catalog for the UI dropdown.
"""

from __future__ import annotations

import json
import os
import tempfile
import urllib.parse
from pathlib import Path
from typing import Any

from .ai_gateway import mask_token

VALID_REASONING_EFFORTS: tuple[str, ...] = ("none", "minimal", "low", "medium", "high", "xhigh")

REASONING_EFFORT_OPTIONS: list[dict[str, str]] = [
    {"value": "", "label": "默认不覆盖", "description": "使用模型或游戏默认行为，不写入 reasoning_effort"},
    {"value": "none", "label": "none（关闭思考）", "description": "最低延迟，适合纯快速响应"},
    {"value": "minimal", "label": "minimal（极简思考）", "description": "推荐搭配 gemini-3.5-flash-lite"},
    {"value": "low", "label": "low（轻量思考）", "description": "推荐搭配 gemini-helium / gemini-4-hydrogen"},
    {"value": "medium", "label": "medium（标准思考）", "description": "推荐搭配 gemini-4-neon / gemini-4-carbon"},
    {"value": "high", "label": "high（深度思考）", "description": "复杂剧情推理，响应较慢、消耗更高"},
]

MODELS_CATALOG: list[dict[str, Any]] = [
    {
        "id": "gemini-3.5-flash-lite",
        "name": "gemini-3.5-flash-lite",
        "label": "gemini-3.5-flash-lite — 极速省钱 ($0.30/$2.50, 默认 minimal 思考)",
        "provider": "gemini",
        "tag": "极速省钱",
        "pricing": "$0.30 / $2.50",
        "context_window": "1M",
        "recommended_reasoning_effort": "minimal",
        "description": "极速省钱 $0.30/$2.50，默认 minimal 思考，日常高频刷对话首选。",
    },
    {
        "id": "gemini-helium",
        "name": "gemini-helium",
        "label": "gemini-helium — 高速高频 ($1.50/$7.50, 1M 上下文)",
        "provider": "gemini",
        "tag": "高速高频",
        "pricing": "$1.50 / $7.50",
        "context_window": "1M",
        "recommended_reasoning_effort": "minimal",
        "description": "高速高频 $1.50/$7.50，1M 超长上下文，响应快且稳定性高。",
    },
    {
        "id": "gemini-4-hydrogen",
        "name": "gemini-4-hydrogen",
        "label": "gemini-4-hydrogen — 均衡主力 ($1.50/$7.50)",
        "provider": "gemini",
        "tag": "均衡主力",
        "pricing": "$1.50 / $7.50",
        "context_window": "1M",
        "recommended_reasoning_effort": "low",
        "description": "均衡主力 $1.50/$7.50，综合角色扮演质量与性价比均衡。",
    },
    {
        "id": "gemini-4-neon",
        "name": "gemini-4-neon",
        "label": "gemini-4-neon — 高端文笔 ($3.00/$15.00)",
        "provider": "gemini",
        "tag": "高端文笔",
        "pricing": "$3.00 / $15.00",
        "context_window": "1M",
        "recommended_reasoning_effort": "medium",
        "description": "高端文笔 $3.00/$15.00，修仙古风文采与人物情绪演绎更细腻。",
    },
    {
        "id": "gemini-4-carbon",
        "name": "gemini-4-carbon",
        "label": "gemini-4-carbon — 顶级旗舰 ($4.00/$20.00)",
        "provider": "gemini",
        "tag": "顶级旗舰",
        "pricing": "$4.00 / $20.00",
        "context_window": "1M",
        "recommended_reasoning_effort": "medium",
        "description": "顶级旗舰 $4.00/$20.00，最强复杂设定遵循与长线剧情推演能力。",
    },
    {
        "id": "gemini-3.8-flash",
        "name": "gemini-3.8-flash",
        "label": "gemini-3.8-flash — 高速 Flash",
        "provider": "gemini",
        "tag": "高速 Flash",
        "pricing": "Flash 档",
        "context_window": "1M",
        "recommended_reasoning_effort": "low",
        "description": "高速 Flash 模型，适合需要极快流式吐字的对话场景。",
    },
]

_UNSET = object()


def detect_ai_provider(url: str = "", model: str = "") -> str:
    """Identify the active AI provider from endpoint URL (priority) and model name.

    Returns one of: "gemini", "deepseek", "qwen", "siliconflow", "doubao", "openai_compat", or "".
    """
    clean_url = str(url or "").strip()
    clean_model = str(model or "").strip().lower()

    def _from_model(m: str) -> str:
        if not m:
            return ""
        if "gemini" in m:
            return "gemini"
        if "deepseek" in m:
            return "deepseek"
        if "qwen" in m or "qwq" in m:
            return "qwen"
        if "doubao" in m or m.startswith("ep-"):
            return "doubao"
        return ""

    if clean_url:
        try:
            parsed = urllib.parse.urlparse(clean_url if "://" in clean_url else f"https://{clean_url}")
            host = (parsed.hostname or "").lower()
        except ValueError:
            host = clean_url.lower()

        if host.endswith("googleapis.com"):
            return "gemini"
        if host.endswith("deepseek.com"):
            return "deepseek"
        if host.endswith("dashscope.aliyuncs.com") or host.endswith("dashscope-intl.aliyuncs.com"):
            return "qwen"
        if host.endswith("siliconflow.cn") or host.endswith("siliconflow.com"):
            return "siliconflow"
        if host.endswith("volces.com") or host.endswith("volcengine.com"):
            return "doubao"
        if host in ("127.0.0.1", "localhost", "::1"):
            return _from_model(clean_model) or "gemini"
        return _from_model(clean_model) or "openai_compat"

    return _from_model(clean_model)


def sanitize_ainpc_custom_for_provider(paths: Any, provider: str) -> dict[str, Any] | None:
    """Strip incompatible cross-provider extra_body keys from ainpc_custom.json without losing _examples.

    - Switching to non-Gemini removes stale `reasoning_effort`.
    - Switching to Gemini removes stale `thinking` and `enable_thinking`.
    """
    clean_provider = str(provider or "").strip().lower()
    if not clean_provider:
        return None
    custom_path = resolve_ainpc_custom_path(paths)
    data, exists, error = _load_json_dict(custom_path)
    if not exists or error:
        return None
    extra_body = data.get("extra_body")
    if not isinstance(extra_body, dict):
        return None

    changed = False
    if clean_provider == "gemini":
        for stale_key in ("thinking", "enable_thinking"):
            if stale_key in extra_body:
                extra_body.pop(stale_key, None)
                changed = True
    else:
        if "reasoning_effort" in extra_body:
            extra_body.pop("reasoning_effort", None)
            changed = True

    if not changed:
        return None

    data["extra_body"] = extra_body
    _atomic_write_json(custom_path, data)
    return read_ainpc_custom(paths)


def get_models_catalog() -> list[dict[str, Any]]:
    """Return a copy of the curated model catalog."""
    return [dict(item) for item in MODELS_CATALOG]


def _resolve_appdata_dir(paths: Any) -> Path:
    if paths is None:
        return Path.home() / "AppData" / "LocalLow" / "Nuverse" / "WorldApart"
    if isinstance(paths, (str, Path)):
        p = Path(paths)
        return p.parent if p.suffix.lower() == ".json" else p
    appdata = getattr(paths, "appdata_dir", None)
    if appdata:
        return Path(appdata)
    return Path.home() / "AppData" / "LocalLow" / "Nuverse" / "WorldApart"


def resolve_settings_path(paths: Any) -> Path:
    if isinstance(paths, (str, Path)) and Path(paths).name.lower() == "settings.json":
        return Path(paths)
    return _resolve_appdata_dir(paths) / "settings.json"


def resolve_ainpc_custom_path(paths: Any) -> Path:
    if isinstance(paths, (str, Path)) and Path(paths).name.lower() == "ainpc_custom.json":
        return Path(paths)
    return _resolve_appdata_dir(paths) / "ainpc_custom.json"


def _atomic_write_json(target: Path, data: dict[str, Any]) -> None:
    target.parent.mkdir(parents=True, exist_ok=True)
    preserve_bom = False
    if target.is_file():
        try:
            with target.open("rb") as existing_fh:
                preserve_bom = existing_fh.read(3) == b"\xef\xbb\xbf"
        except OSError:
            preserve_bom = False

    encoding = "utf-8-sig" if preserve_bom else "utf-8"
    serialized = json.dumps(data, ensure_ascii=False, indent=2) + "\n"
    fd, tmp_name = tempfile.mkstemp(prefix=f".{target.name}.", suffix=".tmp", dir=str(target.parent))
    try:
        with os.fdopen(fd, "w", encoding=encoding, newline="\n") as fh:
            fh.write(serialized)
        os.replace(tmp_name, target)
    except Exception:
        try:
            os.unlink(tmp_name)
        except OSError:
            pass
        raise


def _load_json_dict(path: Path) -> tuple[dict[str, Any], bool, str | None]:
    if not path.exists():
        return {}, False, None
    try:
        raw_text = path.read_text(encoding="utf-8-sig")
        data = json.loads(raw_text)
        if not isinstance(data, dict):
            return {}, True, f"{path.name} 顶层不是 JSON 对象"
        return data, True, None
    except Exception as exc:
        return {}, True, f"读取 {path.name} 失败: {exc}"


def _locate_ainpc_node(data: dict[str, Any], *, create: bool = False) -> tuple[dict[str, Any], dict[str, Any]]:
    """Locate the AI NPC settings dict inside settings.json.

    Supports:
    - Real WorldApart structure: {"ainpc": {"mode": 1, "url": ..., "apiKey": ..., "model": ..., "contextSize": ...}}
    - Nested custom structure: {"ainpc": {"mode": 1, "custom": {"url": ..., ...}}}
    - Flat test fixture structure: {"url": ..., "apiKey": ..., "model": ..., "contextSize": ...}

    Returns (parent_ainpc_dict, fields_dict).
    """
    ainpc = data.get("ainpc")
    if isinstance(ainpc, dict):
        custom = ainpc.get("custom")
        if isinstance(custom, dict) and any(k in custom for k in ("url", "apiKey", "model", "contextSize")):
            return ainpc, custom
        return ainpc, ainpc

    if any(k in data for k in ("url", "apiKey", "model", "contextSize")):
        return data, data

    if create:
        data["ainpc"] = {"mode": 1}
        return data["ainpc"], data["ainpc"]
    return {}, {}


def read_settings(paths: Any) -> dict[str, Any]:
    """Read settings.json and return a sanitized dict (NEVER returns raw apiKey)."""
    settings_path = resolve_settings_path(paths)
    data, exists, error = _load_json_dict(settings_path)
    ainpc_parent, node = _locate_ainpc_node(data, create=False)

    raw_url = str(node.get("url", "") or "")
    trimmed_url = raw_url.strip()
    raw_api_key = str(node.get("apiKey", "") or "")
    model = str(node.get("model", "") or "")

    ctx_raw = node.get("contextSize", node.get("context_size", 65536))
    try:
        context_size = int(ctx_raw) if ctx_raw is not None and ctx_raw != "" else 65536
    except (TypeError, ValueError):
        context_size = 65536

    mode_raw = ainpc_parent.get("mode", node.get("mode", 1))
    try:
        mode = int(mode_raw) if mode_raw is not None else 1
    except (TypeError, ValueError):
        mode = 1

    provider = detect_ai_provider(trimmed_url, model)

    return {
        "exists": exists,
        "path": str(settings_path),
        "mode": mode,
        "url": raw_url,
        "url_trimmed": trimmed_url,
        "url_has_whitespace": raw_url != trimmed_url,
        "model": model,
        "provider": provider,
        "context_size": context_size,
        "has_api_key": bool(raw_api_key.strip()),
        "api_key_masked": mask_token(raw_api_key) if raw_api_key.strip() else "",
        "error": error,
    }


def read_settings_for_conflicts(paths: Any) -> dict[str, Any] | None:
    """Return a key-free settings snapshot suitable for conflicts.analyze_conflicts()."""
    info = read_settings(paths)
    if not info["exists"]:
        return None
    return {
        "url": info["url"],
        "model": info["model"],
        "contextSize": info["context_size"],
        "ainpc": {
            "mode": info["mode"],
            "url": info["url"],
            "model": info["model"],
            "contextSize": info["context_size"],
        },
    }


def get_stored_api_key(paths: Any) -> str:
    """Internal server-side helper to fetch stored apiKey for upstream tests.

    MUST NEVER be serialized into API responses or logs.
    """
    settings_path = resolve_settings_path(paths)
    data, exists, error = _load_json_dict(settings_path)
    if not exists or error:
        return ""
    _, node = _locate_ainpc_node(data, create=False)
    return str(node.get("apiKey", "") or "").strip()


def update_settings(
    paths: Any,
    *,
    url: str | None = None,
    model: str | None = None,
    context_size: int | None = None,
    api_key: str | None = None,
    mode: int | None = None,
    trim_url: bool = True,
) -> dict[str, Any]:
    """Safely update settings.json while preserving all unrelated fields.

    - Leading/trailing whitespace in `url` is stripped by default.
    - `apiKey` is ONLY overwritten if `api_key` is a non-empty string.
    - Returns sanitized settings dict (never exposes raw apiKey).
    """
    settings_path = resolve_settings_path(paths)
    data, exists, error = _load_json_dict(settings_path)
    if exists and error:
        raise ValueError(error)

    ainpc_parent, node = _locate_ainpc_node(data, create=True)

    if url is not None:
        cleaned = str(url).strip() if trim_url else str(url)
        node["url"] = cleaned
    elif trim_url and isinstance(node.get("url"), str):
        node["url"] = node["url"].strip()

    if model is not None:
        node["model"] = str(model).strip()

    if context_size is not None and str(context_size).strip() != "":
        node["contextSize"] = int(context_size)

    if mode is not None:
        ainpc_parent["mode"] = int(mode)

    if api_key is not None and str(api_key).strip() != "":
        node["apiKey"] = str(api_key).strip()

    _atomic_write_json(settings_path, data)
    updated = read_settings(paths)
    if url is not None or model is not None:
        active_provider = updated.get("provider") or detect_ai_provider(
            updated.get("url_trimmed", ""), updated.get("model", "")
        )
        if active_provider:
            sanitize_ainpc_custom_for_provider(paths, active_provider)
    return updated


def sync_to_local_gateway(
    paths: Any,
    gateway_url: str = "http://127.0.0.1:18765/v1",
    model: str | None = None,
    context_size: int | None = None,
) -> dict[str, Any]:
    """One-click helper: trim whitespace and point game settings.json to local gateway."""
    clean_url = (gateway_url or "http://127.0.0.1:18765/v1").strip()
    return update_settings(
        paths,
        url=clean_url,
        model=model if (model is not None and str(model).strip()) else None,
        context_size=context_size,
        mode=1,
        trim_url=True,
    )


def _is_disable_thinking_active(extra_body: dict[str, Any]) -> bool:
    if extra_body.get("enable_thinking") is False:
        return True
    thinking_val = extra_body.get("thinking")
    if isinstance(thinking_val, dict) and str(thinking_val.get("type", "")).strip().lower() == "disabled":
        return True
    return False


def read_ainpc_custom(paths: Any) -> dict[str, Any]:
    """Read ainpc_custom.json while surfacing key controls and preserving _examples."""
    custom_path = resolve_ainpc_custom_path(paths)
    data, exists, error = _load_json_dict(custom_path)

    headers = data.get("headers") if isinstance(data.get("headers"), dict) else {}
    extra_body = data.get("extra_body") if isinstance(data.get("extra_body"), dict) else {}
    reasoning_effort = str(extra_body.get("reasoning_effort", "") or "")
    settings_info = read_settings(paths)
    provider = settings_info.get("provider", "") if settings_info.get("exists") else ""

    return {
        "exists": exists,
        "path": str(custom_path),
        "max_tokens": data.get("max_tokens"),
        "structured_output": data.get("structured_output"),
        "headers": dict(headers),
        "extra_body": dict(extra_body),
        "reasoning_effort": reasoning_effort,
        "disable_thinking": _is_disable_thinking_active(extra_body),
        "provider": provider,
        "has_examples": "_examples" in data,
        "error": error,
    }


def update_ainpc_custom(
    paths: Any,
    *,
    max_tokens: Any = _UNSET,
    structured_output: Any = _UNSET,
    headers: Any = _UNSET,
    extra_body: Any = _UNSET,
    reasoning_effort: Any = _UNSET,
    disable_thinking: Any = _UNSET,
    provider: Any = _UNSET,
) -> dict[str, Any]:
    """Update ainpc_custom.json while strictly preserving _examples, unknown keys & provider hygiene."""
    custom_path = resolve_ainpc_custom_path(paths)
    data, exists, error = _load_json_dict(custom_path)
    if exists and error:
        raise ValueError(error)

    settings_info = read_settings(paths)
    active_model = str(settings_info.get("model", "") or "").lower() if settings_info.get("exists") else ""
    if provider is not _UNSET and str(provider or "").strip():
        effective_provider = str(provider).strip().lower()
    elif settings_info.get("exists"):
        effective_provider = str(settings_info.get("provider") or "").strip().lower()
    else:
        effective_provider = ""

    if max_tokens is not _UNSET:
        if max_tokens is None or str(max_tokens).strip() == "":
            data.pop("max_tokens", None)
        else:
            val = int(max_tokens)
            if val <= 0:
                data.pop("max_tokens", None)
            else:
                data["max_tokens"] = val

    if structured_output is not _UNSET:
        if structured_output is None or structured_output == "":
            data.pop("structured_output", None)
        else:
            data["structured_output"] = structured_output

    if headers is not _UNSET:
        if headers is None:
            data.pop("headers", None)
        elif isinstance(headers, dict):
            data["headers"] = dict(headers)
        else:
            raise ValueError("headers 必须是 JSON 对象")

    if extra_body is not _UNSET:
        if extra_body is None:
            data.pop("extra_body", None)
        elif isinstance(extra_body, dict):
            data["extra_body"] = dict(extra_body)
        else:
            raise ValueError("extra_body 必须是 JSON 对象")

    if reasoning_effort is not _UNSET:
        effort_str = str(reasoning_effort or "").strip().lower()
        existing_extra = data.get("extra_body")
        if not isinstance(existing_extra, dict):
            existing_extra = {}
        if not effort_str or effort_str in ("default", "off"):
            existing_extra.pop("reasoning_effort", None)
            if existing_extra:
                data["extra_body"] = existing_extra
            elif "extra_body" in data and not data["extra_body"]:
                data["extra_body"] = {}
        else:
            if effort_str not in VALID_REASONING_EFFORTS:
                raise ValueError(
                    f"无效的 reasoning_effort: {effort_str}，可选值: {', '.join(VALID_REASONING_EFFORTS)}"
                )
            if effective_provider and effective_provider != "gemini":
                existing_extra.pop("reasoning_effort", None)
            else:
                existing_extra["reasoning_effort"] = effort_str
            data["extra_body"] = existing_extra

    if disable_thinking is not _UNSET:
        existing_extra = data.get("extra_body")
        if not isinstance(existing_extra, dict):
            existing_extra = {}
        if bool(disable_thinking):
            if effective_provider in ("deepseek", "doubao") or (
                effective_provider in ("siliconflow", "openai_compat", "")
                and ("deepseek" in active_model or "doubao" in active_model or active_model.startswith("ep-"))
            ):
                existing_extra["thinking"] = {"type": "disabled"}
                existing_extra.pop("enable_thinking", None)
                existing_extra.pop("reasoning_effort", None)
            elif effective_provider == "qwen" or (
                effective_provider in ("siliconflow", "openai_compat", "")
                and ("qwen" in active_model or "qwq" in active_model)
            ):
                existing_extra["enable_thinking"] = False
                existing_extra.pop("thinking", None)
                existing_extra.pop("reasoning_effort", None)
            elif effective_provider == "gemini":
                existing_extra.pop("thinking", None)
                existing_extra.pop("enable_thinking", None)
                existing_extra["reasoning_effort"] = "none"
            else:
                existing_extra["enable_thinking"] = False
                existing_extra.pop("thinking", None)
                existing_extra.pop("reasoning_effort", None)
        else:
            existing_extra.pop("thinking", None)
            existing_extra.pop("enable_thinking", None)
        data["extra_body"] = existing_extra

    # Cross-provider dirty field sanitization
    cur_extra = data.get("extra_body")
    if isinstance(cur_extra, dict) and effective_provider:
        if effective_provider == "gemini":
            cur_extra.pop("thinking", None)
            cur_extra.pop("enable_thinking", None)
        else:
            cur_extra.pop("reasoning_effort", None)
        data["extra_body"] = cur_extra

    _atomic_write_json(custom_path, data)
    return read_ainpc_custom(paths)


def get_ai_config_bundle(paths: Any, gateway: Any = None) -> dict[str, Any]:
    """Build the unified payload for GET /api/ai/config."""
    return {
        "settings": read_settings(paths),
        "ainpc_custom": read_ainpc_custom(paths),
        "models_catalog": get_models_catalog(),
        "reasoning_effort_options": list(REASONING_EFFORT_OPTIONS),
        "gateway": gateway.get_status() if gateway is not None else None,
    }
