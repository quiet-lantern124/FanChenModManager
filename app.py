#!/usr/bin/env python3
"""Entry point for 凡尘模组盒子 (FanChenModManager v1.0.0)."""

from __future__ import annotations

import argparse
import ctypes
import json
import os
import sys
import threading
import webbrowser
from pathlib import Path
from typing import Any

# Ensure package import works regardless of working directory
_ROOT = Path(__file__).resolve().parent
if str(_ROOT) not in sys.path:
    sys.path.insert(0, str(_ROOT))

from fanchen_mm.ai_gateway import DEFAULT_PORT as DEFAULT_GATEWAY_PORT
from fanchen_mm.ai_gateway import LocalAIGateway
from fanchen_mm.server import APP_NAME, APP_VERSION, DEFAULT_HOST, DEFAULT_PORT, create_app


def build_arg_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="app.py",
        description=f"{APP_NAME} (FanChenModManager v{APP_VERSION}) — 《不问凡尘》本地模组与 AI 网关管理面板",
    )
    parser.add_argument(
        "--host",
        default=DEFAULT_HOST,
        help=f"Web 管理面板监听地址（默认 {DEFAULT_HOST}）",
    )
    parser.add_argument(
        "--port",
        type=int,
        default=DEFAULT_PORT,
        help=f"Web 管理面板监听端口（默认 {DEFAULT_PORT}）",
    )
    parser.add_argument(
        "--gateway-port",
        type=int,
        default=DEFAULT_GATEWAY_PORT,
        help=f"本地 AI 转发网关端口（默认 {DEFAULT_GATEWAY_PORT}）",
    )
    parser.add_argument(
        "--no-browser",
        action="store_true",
        help="启动后不自动打开默认浏览器",
    )
    parser.add_argument(
        "--auto-gateway",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="启动面板时自动开启本地 AI 转发网关（默认开启，可用 --no-auto-gateway 关闭）",
    )
    parser.add_argument(
        "--apply-pending",
        action="store_true",
        help="无头事务模式：消费 pending_ops.json 并完成物理部署与快照同步后立即退出（不启动 HTTP 服务）",
    )
    parser.add_argument(
        "--bridge",
        default=None,
        help="可选：指定 FanChenModManager.bridge.json 路径（供无感重启助手或隔离环境定位目录）",
    )
    parser.add_argument(
        "--data-dir",
        default=None,
        help="可选：指定管理器数据目录（默认使用项目下 data/）",
    )
    parser.add_argument(
        "--parent-pid",
        type=int,
        default=None,
        help="可选：绑定父进程 PID（例如游戏进程 WorldApart.exe）；父进程退出后自动优雅退出，防止残留",
    )
    return parser


_WIN_SYNCHRONIZE = 0x00100000
_WIN_WAIT_OBJECT_0 = 0x00000000
_WIN_WAIT_TIMEOUT = 0x00000102
_WIN_WAIT_FAILED = 0xFFFFFFFF


def _get_win32_kernel32() -> Any:
    """Return kernel32 with explicit argtypes/restype for safe 64-bit HANDLE manipulation."""
    if os.name != "nt":
        return None
    from ctypes import wintypes

    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    k32.OpenProcess.restype = wintypes.HANDLE
    k32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    k32.WaitForSingleObject.restype = wintypes.DWORD
    k32.CloseHandle.argtypes = [wintypes.HANDLE]
    k32.CloseHandle.restype = wintypes.BOOL
    return k32


def _open_parent_process_handle(parent_pid: int) -> tuple[Any, Any] | None:
    """Acquire a Windows SYNCHRONIZE handle to parent_pid (immune to PID reuse).

    Returns (kernel32, handle) if the parent process is alive, or None if already exited / invalid.
    """
    if parent_pid <= 0:
        return None
    k32 = _get_win32_kernel32()
    if k32 is None:
        return None
    handle = k32.OpenProcess(_WIN_SYNCHRONIZE, False, int(parent_pid))
    if not handle:
        return None
    # Verify process has not already signaled exit before returning
    state = k32.WaitForSingleObject(handle, 0)
    if state in (_WIN_WAIT_OBJECT_0, _WIN_WAIT_FAILED):
        try:
            k32.CloseHandle(handle)
        except Exception:
            pass
        return None
    return (k32, handle)


def _start_parent_pid_watchdog(
    k32: Any,
    handle: Any,
    stop_event: threading.Event,
    parent_pid: int,
) -> threading.Thread:
    """Monitor parent process handle in a daemon thread and set stop_event when parent exits."""

    def _watch() -> None:
        try:
            while not stop_event.is_set():
                res = k32.WaitForSingleObject(handle, 500)
                if res == _WIN_WAIT_OBJECT_0:
                    print(f"[生命周期] 检测到关联父进程 (PID={parent_pid}) 已退出，正在自动优雅关闭服务...")
                    try:
                        sys.stdout.flush()
                    except Exception:
                        pass
                    stop_event.set()
                    return
                if res == _WIN_WAIT_FAILED:
                    stop_event.set()
                    return
        finally:
            try:
                k32.CloseHandle(handle)
            except Exception:
                pass

    t = threading.Thread(
        target=_watch,
        name=f"ParentPidWatchdog-{parent_pid}",
        daemon=True,
    )
    t.start()
    return t


def _resolve_paths_for_cli(bridge_arg: str | None, data_dir_arg: str | None) -> Any:
    """Resolve AppPaths for headless --apply-pending mode, honoring --bridge / env / cwd bridge."""
    from fanchen_mm.paths import detect_paths

    bridge_candidate: Path | None = None
    raw_bridge = bridge_arg or os.environ.get("FANCHEN_BRIDGE_PATH")
    if raw_bridge and str(raw_bridge).strip():
        p = Path(str(raw_bridge).strip())
        if p.is_file():
            bridge_candidate = p
    else:
        # When invoked by FanChenRestartHelper with WorkingDirectory inside <game_dir>/BepInEx/...,
        # locate the sibling BepInEx/config/FanChenModManager.bridge.json automatically.
        cwd = Path.cwd().resolve()
        if cwd != _ROOT.resolve():
            for parent in (cwd, *cwd.parents):
                cand = parent / "config" / "FanChenModManager.bridge.json"
                if parent.name.lower() == "bepinex" and cand.is_file():
                    bridge_candidate = cand
                    break
                cand2 = parent / "BepInEx" / "config" / "FanChenModManager.bridge.json"
                if cand2.is_file():
                    bridge_candidate = cand2
                    break

    if bridge_candidate is not None:
        try:
            bdata = json.loads(bridge_candidate.read_text(encoding="utf-8-sig"))
            if isinstance(bdata, dict):
                overrides: dict[str, Any] = {}
                for key in ("steam_root", "game_dir", "workshop_dir", "appdata_dir", "manager_data_dir"):
                    if bdata.get(key):
                        overrides[key] = str(bdata[key])
                if data_dir_arg:
                    overrides["manager_data_dir"] = str(data_dir_arg)
                return detect_paths(
                    overrides=overrides,
                    manager_data_dir=overrides.get("manager_data_dir"),
                )
        except Exception:
            pass

    if data_dir_arg:
        return detect_paths(manager_data_dir=data_dir_arg)
    return detect_paths()


def _run_apply_pending(args: argparse.Namespace) -> int:
    """Execute headless pending_ops application without starting any HTTP servers."""
    from fanchen_mm import deployer

    paths = _resolve_paths_for_cli(args.bridge, args.data_dir)
    if not hasattr(deployer, "apply_pending_operations"):
        print(
            json.dumps(
                {"ok": False, "error": "当前 deployer 模块尚未提供 apply_pending_operations"},
                ensure_ascii=False,
            )
        )
        return 1

    try:
        res = deployer.apply_pending_operations(paths)
    except Exception as exc:
        print(
            json.dumps(
                {"ok": False, "applied_count": 0, "message": f"执行待处理变更失败: {exc}"},
                ensure_ascii=False,
            )
        )
        return 1

    ok = bool(res.get("ok", res.get("success", False))) if isinstance(res, dict) else bool(res)
    payload = (
        {
            "ok": ok,
            "applied_count": res.get("applied_count", 0),
            "message": res.get("message", ""),
        }
        if isinstance(res, dict)
        else {"ok": ok}
    )
    print(json.dumps(payload, ensure_ascii=False))
    sys.stdout.flush()
    return 0 if ok else 1


def main(argv: list[str] | None = None) -> int:
    # Under Windows pythonw.exe (headless background launch from In-Game UI), sys.stdout/sys.stderr are None.
    # Redirect None streams to os.devnull so print(), sys.stdout.flush(), and BaseHTTPRequestHandler logging never crash.
    if sys.stdout is None:
        sys.stdout = open(os.devnull, "w", encoding="utf-8")
    if sys.stderr is None:
        sys.stderr = open(os.devnull, "w", encoding="utf-8")

    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            try:
                stream.reconfigure(encoding="utf-8", errors="replace")
            except Exception:
                pass

    args = build_arg_parser().parse_args(argv)

    if args.apply_pending:
        return _run_apply_pending(args)

    parent_watch: tuple[Any, Any] | None = None
    if args.parent_pid is not None:
        if args.parent_pid <= 0:
            print(f"[生命周期] 无效的 --parent-pid 参数 ({args.parent_pid})，直接退出。")
            return 0
        if os.name == "nt":
            parent_watch = _open_parent_process_handle(args.parent_pid)
            if parent_watch is None:
                print(f"[生命周期] 关联父进程 (PID={args.parent_pid}) 已退出，自动放弃启动并退出。")
                return 0

    resolved_paths = (
        _resolve_paths_for_cli(args.bridge, args.data_dir)
        if (args.bridge or args.data_dir)
        else None
    )

    gateway = LocalAIGateway(host=args.host, port=args.gateway_port)
    if args.auto_gateway:
        try:
            gateway.start()
        except OSError as exc:
            print(f"[警告] 本地 AI 网关自动启动失败（端口 {args.gateway_port} 可能已被占用）: {exc}")

    try:
        server = create_app(paths=resolved_paths, gateway=gateway, host=args.host, port=args.port)
    except OSError as exc:
        print(f"[错误] 无法启动管理面板 http://{args.host}:{args.port}: {exc}")
        gateway.stop()
        if parent_watch is not None:
            try:
                parent_watch[0].CloseHandle(parent_watch[1])
            except Exception:
                pass
        return 1

    url = server.base_url
    gw_status = gateway.get_status()

    print("=" * 62)
    print(f"  {APP_NAME} (FanChenModManager v{APP_VERSION})")
    print("=" * 62)
    print(f"  Web 管理面板:  {url}")
    if gw_status["running"]:
        print(f"  本地 AI 网关:  {gw_status['listen_url']}  [运行中]")
    else:
        print(f"  本地 AI 网关:  {gw_status['listen_url']}  [未启动]")
    print(f"  系统代理状态:  {gw_status['proxy']['summary']}")
    if args.parent_pid is not None:
        print(f"  关联父进程:    PID {args.parent_pid}（退出时自动优雅停止）")
    print("-" * 62)
    print("  游玩期间可保持本窗口最小化；按 Ctrl+C 安全退出。")
    print("=" * 62)
    sys.stdout.flush()

    stop_event = threading.Event()
    watchdog_thread: threading.Thread | None = None
    if parent_watch is not None:
        watchdog_thread = _start_parent_pid_watchdog(
            parent_watch[0],
            parent_watch[1],
            stop_event,
            args.parent_pid,
        )

    if not args.no_browser:
        threading.Timer(0.6, lambda: webbrowser.open(url)).start()

    server.start_in_background()
    try:
        while not stop_event.is_set():
            stop_event.wait(timeout=0.3)
    except KeyboardInterrupt:
        stop_event.set()
        print("\n正在安全停止服务...")
    finally:
        stop_event.set()
        server.stop()
        gateway.stop()
        if watchdog_thread is not None and watchdog_thread.is_alive():
            watchdog_thread.join(timeout=1.5)
        print("已安全退出凡尘模组盒子。")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
