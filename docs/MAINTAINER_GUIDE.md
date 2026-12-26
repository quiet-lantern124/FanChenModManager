# 维护者架构与迭代手册 (Maintainer Guide)

本文档面向项目长期维护与版本迭代，汇总《凡尘模组盒子》(`FanChenModManager`) 的目录职责、构建发版流水线与核心工程红线（避免后续维护重踩 IL2CPP、UGUI 或 Windows 批处理兼容性陷阱）。

---

## 1. 仓库目录职责速览

```text
FanChenModManager/
├── 一键安装到游戏.bat              # 面向所有玩家的免 Python 一键安装/更新/卸载入口 (Windows CRLF)
├── 启动凡尘模组盒子.bat            # 面向桌面 Web 端 (:18760) 与本地 AI 网关 (:18765) 的启动入口
├── app.py                         # Python 桌面服务端与 --apply-pending CLI 入口
├── CHANGELOG.md                   # 历次版本更新日志
├── fanchen_mm/                    # Python 3.12 纯标准库后端核心
│   ├── paths.py                   # Steam 注册表 / VDF / 多盘符路径探测与桥接 SHA256 版本校验
│   ├── scanner.py                 # 4 类模组形态扫描、37 角色中文映射、工坊元数据水合与自包跳过
│   ├── deployer.py                # BepInEx 6 底座托管、无锁部署、契约引用计数与 _fanchen_override 合成
│   ├── conflicts.py               # 四维冲突与多引导器/残留插件诊断
│   ├── workshop_browser.py        # Steam React SSR (#valve-ssr-data) 解析与缩略图安全代理
│   ├── ai_gateway.py              # 本地低延迟 Gemini/OpenAI 兼容网关与思考档位自动归一化
│   ├── config_editor.py           # 无损 BepInEx .cfg 双态解析与回写
│   ├── backups.py                 # StorageV1 存档快照保险箱
│   ├── server.py                  # REST API 路由层
│   └── prebuilt/                  # 已编译就绪的游戏内 C# 组件 (InGame.dll, Patcher.dll, RestartHelper)
├── web/                           # 零构建、零外部 CDN 的原生桌面 Web 前端 (index.html, styles.css, app.js)
├── ingame/                        # 游戏内原生主界面 C# 解决方案 (.NET 6.0 / BepInEx 6 IL2CPP)
│   ├── Directory.Build.props      # 确定性编译配置 (<DebugType>none</DebugType>, 禁止内嵌本机 PDB 路径)
│   ├── FanChenModManager.Shared/  # 纯 C# 独立扫描、冲突修复、部署、存档备份、元数据缓存与工坊自热更
│   ├── FanChenModManager.Patcher/ # Preloader 启动前无锁事务执行器与工坊新版自同步入口
│   ├── FanChenRestartHelper/      # 独立进程重启与离线部署助手
│   └── FanChenModManager.InGame/  # 标题页/F9 六栏原生黑曜石 UGUI 界面与 steam_api64 P/Invoke 工坊引擎
├── rules/ & workshop_rules_db/    # 纯 JSON 社区模组规则库与 37 位角色中文名映射表 (两处保持同步)
├── tools/
│   ├── install_ingame.ps1         # PowerShell 5.1 免 Python 安装/自检/卸载内核
│   └── build_release.py           # GitHub Release 双压缩包打包与动态零隐私泄露取证审计器
└── tests/                         # 全套隔离沙盒自动化回归测试 (Python + Node 语法检查 + .NET 6 运行时验证)
```

---

## 2. 常见维护场景操作指南

### 场景 A：录入社区新模组规则或新角色映射（无需重编 C#）
1. 同时更新 `rules/rules.json` 与 `workshop_rules_db/rules.json`（递增顶部 `version` 字段，例如 `2026.12.28.1`）：
   - 在 `known_mods` 中补充工坊数字 ID、友好名称、分类、占用快捷键（`hotkeys`）与本地端口（`ports`）；
   - 如游戏大版本新增可攻略/可替换角色，在 `npc_names`（以及 C# `StandaloneNpcAndRulesDb.cs`）补充 `spaces/<spaceId>/npc_<id>` 映射。
2. 运行 `python -m unittest discover -s tests -v` 验证双轨 `rules.json` 字节一致性测试通过。

### 场景 B：修改游戏内 C# 界面、工坊服务或独立部署逻辑
1. 编辑 `ingame/` 下对应模块后，执行确定性全量重编：
   ```powershell
   dotnet build ingame/FanChenModManager.InGame.sln -t:Rebuild -c Release -warnaserror
   ```
2. 将编译产物同步至 `fanchen_mm/prebuilt/`：
   - `ingame/FanChenModManager.Patcher/bin/Release/net6.0/FanChenModManager.Patcher.dll` -> `fanchen_mm/prebuilt/patchers/FanChenModManager.Patcher/`
   - `ingame/FanChenModManager.InGame/bin/Release/net6.0/FanChenModManager.InGame.dll` -> `fanchen_mm/prebuilt/plugins/FanChenModManager.InGame/`
   - `ingame/FanChenRestartHelper/bin/Release/net6.0/FanChenRestartHelper.{exe,dll,runtimeconfig.json}` -> `fanchen_mm/prebuilt/helper/`
   - **切勿复制任何 `.pdb` 或游戏引用 `BepInEx.*/UnityEngine.*/Il2Cpp*` DLL 到 `prebuilt/`**。

### 场景 C：游戏官方大版本更新（如 `WorldApart.exe` / `GameAssembly.dll` 更新）
1. 模组盒子的 `paths.py` 与 C# 引擎已内置 `GameAssembly.dll` 指纹比对提示；主菜单注入（`TitleAndEscapeEntryHooks.cs`）采用「主菜单原生按钮克隆 -> 右上角悬浮胶囊 -> `F9` 全局热键」三级降级链。
2. 若官方重写了标题页组件类名（当前为 `Game.MainMenuPanel`），仅需在游戏启动生成最新 `BepInEx/interop/Game.dll` 后，在 `TitleAndEscapeEntryHooks.cs` 的候选面板名列表中追加新类名并重编 `InGame.dll`。

### 场景 D：打包发布新版本（例如 `v1.1.0`）
1. 更新版本号：
   - `fanchen_mm/__init__.py` (`__version__`)
   - `tools/build_release.py` (`RELEASE_TAG = "v1.1.0"`)
   - `CHANGELOG.md`（将本次改动整理进 `## [1.1.0] - YYYY-MM-DD`）
2. 运行打包与动态零泄露审计：
   ```powershell
   python -B tools/build_release.py
   ```
3. 运行全量自动化回归门禁（必须 100% 通过）：
   ```powershell
   python -m unittest discover -s tests -v
   ```

---

## 3. 核心工程红线（修改代码前必读）

1. **IL2CPP `SteamUGC` 防栈溢出铁律**：
   - 严禁调用 `Il2CppInterop` 生成的 `SteamUGC.GetQueryUGCResult(handle, index, out SteamUGCDetails_t)` 或注册 `CallResult<T>` 委托（因 `9,784` 字节结构体按 `8` 字节指针封送会瞬间击穿主线程栈导致无日志闪退）。
   - 所有 Steamworks 调用必须走 `Services/SteamNativeApi.cs` 对 `steam_api64.dll` 扁平 C 导出的直接 P/Invoke + `Marshal.AllocHGlobal` + `MonoBehaviour.Update()` 轮询。
2. **游戏内 UGUI 零拉伸、零白块与零 `□` 缺字铁律**：
   - 《不问凡尘》内置 SDF 字库不含 `★ ☆ ⭐ ◈ ▾ ↻ ✕ ✓ ●` 及 Emoji 代理对：`ingame/**/*.cs` 源码严禁硬编码上述特殊符号（全部使用 `UguiFactory` 程序化抗锯齿 `Sprite`），外部工坊文本必须经过 `WorkshopFormatting.SanitizeExternalUgcText` 清洗。
   - 所有异步封面 `UI.Image` 在纹理未就绪前必须绑定暖黑曜石占位 `Sprite` 与 `PlaceholderTint`（`#1C1915`），严禁留空 `sprite == null && color == Color.white`。
   - `UguiFactory.SetLayout` 默认保持 `flexibleWidth = 0, flexibleHeight = 0`，防止 `VerticalLayoutGroup` / `HorizontalLayoutGroup` 把筛选栏拉成巨型色块。
3. **Windows `.bat` 批处理防闪退铁律**：
   - 所有 `.bat` / `.cmd` 必须严格保持 **Windows `CRLF` (`\r\n`) 换行、UTF-8 无 BOM、前 3 行纯 ASCII 初始化（`@echo off` / `setlocal` / `chcp 65001 >nul`）且异常分支带 `pause`**，修改后必须用 `cmd.exe /d /c` 实测校验。
4. **公开发布零隐私泄露铁律**：
   - `ingame/Directory.Build.props` 必须保持 `<DebugType>none</DebugType>` 与 `<DebugSymbols>false</DebugSymbols>`（防止 `.dll` 内嵌压缩 `MPDB` 暴露本机编译路径）。
   - 任何提交到 Git 的源码、文档或测试中严禁写入本机用户名、工作区目录名或真实 API 密钥片段。
