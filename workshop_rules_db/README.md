# 《不问凡尘》模组冲突与角色映射规则库（Steam 创意工坊纯数据包）

本目录用于参考 RimPy / RimSort 双轨分发范式，向 Steam 创意工坊（AppID `4209920`）发布**纯数据规则库**条目。

## 严格合规声明

- 本发布包**仅包含纯文本 JSON 数据 (`rules.json`) 与说明文档 (`README.md`)**。
- **绝不包含**任何 `.exe`、`.dll`、`.bat`、`.ps1` 脚本、框架二进制文件或第三方可执行程序。
- 开源主程序「凡尘模组盒子 (`FanChenModManager`)」由独立开源仓库分发，玩家订阅本规则库后，桌面端会自动从 `steamapps/workshop/content/4209920/<WorkshopID>/rules.json` 读取最新社区规则，实现免更新主程序的规则库热同步。

## 规则库涵盖内容 (`rules.json`)

1. **角色中文真名映射表 (`npc_names`)**：为仅含视频/贴图而未附带 `npc.json` / `name.txt` 的角色外观目录提供准确的中文角色名解析。
2. **共享契约白名单**：保护 `*.Contracts.dll` 与 `*.Abstractions.dll`（如 `LocalModManager.Abstractions.dll`、`A1Tts.Contracts.dll`、`BuWenFanChen.Contracts.dll`），避免被误报为散落文件或误删。
3. **已知社区模组与附属工具元数据**：登记常见功能扩展的配置文件、快捷键（`F1/F5/F6/F7/F8`）、本地端口（`18765/8848/8892/8893`、`8790-8809`）、Web 控制台入口及后台无界面进程过滤表。
4. **互斥模组与高危配置规则**：识别同模块互斥变体（如 `A1GroupChat` 燃烧版与省流版）以及启动前已知闪退配置（如 `org.a1indextts.mod.cfg` 中 `[SpeechInput] Enabled = true`）。
