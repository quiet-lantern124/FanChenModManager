# 凡尘模组盒子 (FanChenModManager) v1.0 产品与 UI 架构蓝图

> **定位**：面向《不问凡尘》(Steam AppID `4209920` / `WorldApart.exe`) 的零依赖离线桌面级本地模组管家与 AI 统一网关。  
> **技术栈约束**：后端保持 **Python 3.12 标准库** (`ThreadingHTTPServer`)，前端保持 **100% 离线原生 HTML5 / CSS3 / ES6 JS**（零外部 CDN、零构建链依赖，双击 `.bat` 即开即用）。

---

## 1. v0.1 痛点复盘与实证诊断（基于实机截图与代码审计）

结合用户实机截图（深色初版与浅色改版）及对 `fanchen_mm/`、`web/` 的全量代码审计，v0.1 原型存在 **三大体验断层** 与 **七项功能未闭环**：

### 1.1 视觉与交互三大断层
1. **字号偏小、桌面比例失衡**：
   - 在主流 1080p / 2K / 4K 桌面显示器中，`15px` 正文、`12px` 标签、`38px` 按钮与 `216px` 窄侧栏显得过于局促，玩家需要凑近屏幕辨认。
2. **“白开水”单调感与大面积灰白空洞**：
   - 主内容区限制在 `max-width: 1000px`，两侧留出近 45% 的灰白虚空；
   - 模组行退化为纯文字白条（`[开关] 泳装系列 ...... [冲突 6] [UGC] 106 MB 详情`），**缺少封面缩略图、缺少一句直观简介/角色数摘要、缺少主从详情检视器（Inspector）**，毫无桌面客户端应有的视觉锚点与精致层次。
3. **首页充斥技术黑话，且将“外观重叠”渲染成“系统故障”**：
   - 首页筛选栏与徽章直接暴露 `UGC`、`插件`、`BepInEx`、`目录镜像`、`Zip嵌套`、`spaces/10005/npc_100000` 等开发术语，普通玩家反馈“根本看不懂第一页模块，只有『全部』能看懂”；
   - 4 个立绘/角色包因包含相同 NPC 而全线亮起刺眼的 `冲突 6 / 冲突 5`，但界面只给出一句无力的文字提示（“建议仅保留其中一个”），既看不到撞了哪位角色，也看不到两边立绘长什么样。

### 1.2 核心功能七项未闭环（必须彻底根除的“半成品”缺陷）
1. **致命假开关（Fake Toggle）**：`server.py` 的 `toggle_mod()` 对 `native_ugc`（角色外观）仅修改了 `data/manager_state.json` 中的布尔值，而 `deployer.py` 的 `deploy_mods()` 仅处理 `bepinex_*` 代码模组，**完全忽略 `native_ugc`**——玩家在界面关掉 `泳装系列` 并点击“部署”，进游戏后该外观依然全量生效。
2. **无动作出口的冲突告警**：`conflicts.py` 能检测 4 类问题，但除 `interop` 清理外全部只有静态文字建议，缺少“按优先级排序”“按角色挑选立绘赢家”和“一键修复高危配置”。
3. **无可视化插件配置编辑器（`.cfg`）**：修改 `A1IndexTTSMod`、`BuWenFanChen`、快捷键或语音开关仍需玩家去游戏目录手改 INI/CFG 文本。
4. **无封面图、角色真名与立绘预览提取**：`scanner.py` 未读取模组封面（`cover.*`/`preview.*`）、说明文档（`README.*`）及角色目录中的真实姓名（`name.txt`/`npc.json`）与头像（`portrait.*`）。
5. **无“待应用变更（Dirty State）”感知**：拨动开关后，顶部“部署”按钮无任何待同步计数或高亮状态变化；未部署就点“启动游戏”也无同步提醒。
6. **无本地 `.zip` 拖拽导入与附属工具启动器**：玩家从网盘/群文件下载的 `.zip` 模组无法直接拖入安装；`BuWenFanChen` 的 `:8848` 控制台、外部 `.exe` 辅助工具、模组源目录与工坊页面缺少一键直达入口。
7. **配置方案深埋三级菜单且无存档备份保护**：`配置方案` 藏在 `高级设置` 子页，顶部无法一键切方案；启用大型记忆/修改器模组前缺少存档与 `settings.json` 快照备份。

---

## 2. 标杆产品对标与核心机制吸收

| 标杆产品 | 玩家推崇的核心体验 | 吸收到《凡尘模组盒子》v1.0 的落地方案 |
| :--- | :--- | :--- |
| **Modrinth App** | 封面缩略图卡片、清晰的顶部实例/方案上下文、极速搜索筛选、优雅的桌面卡片密度与层次感 | **封面缩略图 + 双行信息卡片**（标题 + 一句话简介/涉及角色数）、**顶部栏方案快速切换器**、**顶部 3 卡片状态概览条**、全窗口 `.zip` 拖拽导入浮层 |
| **Gale** *(r2modman 继任者)* | 主从分栏/右侧抽屉检视器（README / 配置 / 文件）、**原生可视化 BepInEx `.cfg` 编辑器**、Dirty 状态提醒、附属链接与目录直达 | **右侧滑出式详情检视器（Inspector Drawer）**（含「概览/文档」「参数配置」「包含角色」三标签）、自动解析 `## 描述` / `# Setting type` / `# Acceptable values` 渲染开关/滑块/下拉框/热键控件、顶部 **`应用变更 (N)` 动态脏状态按钮**、快捷打开目录/Web 控制台/辅助 `.exe` |
| **Mod Organizer 2 (MO2) & Fluffy** | 将被动的“文件覆盖警告”转化为**可拖拽优先级排序** + **单资产/单角色赢家指定（Per-Asset Override）** + **直观图像预览对比** | 新增**「角色外观调优 / 覆盖裁决」机制**：把 `角色覆盖`（琥珀色/青色提示）与 `异常冲突`（红色报错）彻底分离；支持**外观包整体优先级排序**，并支持对重叠角色弹出**并排立绘对比卡片，点击谁就让谁生效** |
| **RimSort** | 社区纯 JSON 规则库、**一键自动修复（1-Click Auto-Fix）**、启动前健康拦截、**存档快照备份** | 为每条规则冲突绑定结构化 `auto_fix` 动作（一键改 `.cfg` 崩溃项、一键规整散落 DLL、一键去 URL 空格、一键清过期 Interop、一键二选一互斥模组）；内置**「存档备份」快照中心**与启动前可选自动备份 |

---

## 3. v1.0 功能闭环架构（Feature Closure Specification）

### 3.1 零假开关：双轨真实生效部署引擎（`deployer.py`）
- **功能扩展（`bepinex_mirror` / `bepinex_zip` / `bepinex_direct`）**：
  - 延续并强化托管 BepInEx 6 (`6.0.0-be.788`) 底座自动提取、自带旧底座剥离、`*.Contracts.dll` / `*.Abstractions.dll` 引用计数保护、用户 `.cfg` 保留与 `.dll` ↔ `.dll.disabled` 原子切换。
- **角色外观（`native_ugc`）真实启停与优先级合成（彻底消灭假开关）**：
  - 严格依据《不问凡尘》真实原生 UGC 加载优先级与配置机制（与 `AppData\LocalLow\Nuverse\WorldApart\` 配置及本地 `Mods\` 覆盖层联动）：
    1. **原生配置同步层**：若游戏原生配置文件（如 `settings.json` 或 UGC 状态列表）维护启用清单/加载顺序，部署时原子同步写入启用态与排序权重；
    2. **托管合成覆盖包（`AppData\...\Mods\__FanChenMergedOverride\` 或受控目录软硬链接/安全标记）**：当多个已启用的角色外观包在 `spaces/<spaceId>/npc_<id>` 发生重叠，或玩家对指定角色挑选了“胜出外观”，部署器按 **「单角色手动指定赢家 > 外观包优先级顺序」** 生成高优先级本地托管覆盖层（并在禁用全部或还原原版时干净卸载该托管层，**绝不破坏或篡改 Steam `workshop/content/4209920` 原始文件以防触发 Steam 校验重下，除非游戏仅认工坊目录且采用可逆非破坏隔离**）。
  - **Dirty State（待应用状态）闭环**：
    - 后端实时对比 `manager_state.json`（期望启用集 + 外观优先级 + 单角色指定赢家）与 `deploy_manifest.json`（磁盘实际已部署快照），计算 `dirty: bool` 与 `pending_changes_count: int`。
    - 当 `dirty == true` 且玩家点击「启动游戏」时，前端弹出轻量确认框：`有 N 项模组变更尚未应用，是否立即应用并启动？`（提供 `[应用并启动]` / `[直接启动]` / `[取消]`）。

### 3.2 封面、真实角色名与立绘预览解析（`scanner.py` + `/api/media`）
- **模组封面图自动探测**：按优先级扫描模组根目录下的 `cover.{png,jpg,jpeg,webp}`、`preview.{png,jpg,jpeg,webp}`、`icon.{png,jpg}`（嵌套 Zip 模组可缓存小体积缩略图至 `data/cache/covers/<mod_id>.png`）；无封面时由前端按模组类别渲染高质感渐变矢量图章（绝不留白或裂图）。
- **角色真名与立绘提取**：扫描 `spaces/<spaceId>/npc_<id>/` 时，自动解析该角色目录下的 `name.txt` / `npc.json`（提取角色中文姓名，如 `苏晚`）及立绘预览图（`portrait.{jpg,png,webp}` / `cover.{jpg,png}` / 首张角色图），组装为结构化 `npc_items` 数组，彻底告别裸露的 `spaces/10005/npc_100000`！
- **README 文档提取**：自动识别模组内 `README.md`、`说明.txt`、`使用说明.md`（自动兼容 UTF-8 / UTF-8-SIG / GB18030 解码），供右侧检视器干净渲染。
- **安全本地媒体服务（`GET /api/media`）**：仅允许读取已注册路径白名单（`workshop_dir`、`appdata_dir/Mods`、`data/local_mods`、`data/cache`）下的图片扩展名（`.png/.jpg/.jpeg/.webp/.gif`），严格校验 `Path.resolve().is_relative_to(...)`，杜绝任意文件读取。

### 3.3 角色覆盖可视化裁决器（MO2 + Fluffy 模式）
- **分级语义纠偏**：
  - **`角色覆盖`（琥珀/青色提醒，非错误）**：多个角色外观包包含同一位角色。不计入红色崩溃报错，不在首页制造恐慌。
  - **`异常冲突`（玫瑰红/橙色告警）**：代码插件互斥、崩溃配置项、端口占用、热键撞键、底座/Interop 异常。
- **两级直观解决体验**：
  1. **包级优先级排序**：在「模组 → 角色外观」视图或「冲突与调优 → 角色覆盖」面板中，支持上移/下移（或拖拽）调整外观包优先级（排在更优先位置的外观包默认胜出全部重叠角色）。
  2. **角色级并排立绘点选（Per-Character Winner Picker）**：按重叠角色聚合展示卡片（显示**角色真名** + 所属场景编号），横向并排展示每个涉及模组提供的**立绘缩略图 + 模组名**，玩家直接点击心仪的那张立绘即可锁定“该角色采用此立绘”（带 `当前生效 ✓` 角标），一键混搭多个合集包的精华角色！

### 3.4 内置可视化插件配置编辑器（Gale 模式，`config_editor.py`）
- **扫描范围**：`game_dir/BepInEx/config/*.cfg`（自动按文件名/GUID/规则库 `cfg_files` 关联至对应模组；未部署前亦可只读预览源包内的默认 `.cfg`）。
- **BepInEx `.cfg` 标准元数据无损解析器**：
  - `[SectionName]` → 分组折叠卡片；
  - `## ...` → 配置项中文/英文说明文案（Tooltip / 副标题）；
  - `# Setting type: <Type>` → 映射原生表单控件：
    - `Boolean` → Switch 开关；
    - `Int32` / `Single` / `Double`（若含 `# Acceptable value range: min to max`）→ 范围滑块（Slider）+ 数字输入框联动；无范围时渲染数字输入框；
    - 含 `# Acceptable values: A, B, C`（枚举或受限字符串）→ Select 下拉选择框；
    - `KeyboardShortcut` / `KeyCode`（或键名含 `Key`/`Hotkey`）→ 按键捕获器（点击后按下键盘自动识别 `F6`、`LeftControl + F8` 等）；
    - `String` → 文本输入框；
  - `# Default value: <Val>` → 在控件旁显示「恢复默认」小图标按钮（当前值不等于默认值时高亮）。
- **无损回写（Lossless Serialization）**：保存时仅原地替换目标 `[Section]` 下对应 `Key = NewValue` 行，**100% 保留原文件所有注释、空行、编码与未知段落**。

### 3.5 一键自动修复健康中心（RimSort 模式）
每条 `ConflictItem` 携带可选的 `auto_fix` 结构化动作描述，前端直接渲染明确的修复按钮：
- `set_cfg_value`：如 `org.a1indextts.mod.cfg` 中 `[SpeechInput] Enabled = true` 高危崩溃项 → 按钮 **`一键关闭语音输入`**（自动改写 `.cfg` 并刷新诊断）；
- `disable_mod`：互斥模组同时启用（如群聊燃烧版 vs 省流版）→ 并排提供 **`仅保留燃烧版`** / **`仅保留省流版`** 一键按钮；
- `quarantine_stray_dll`：`BepInEx/plugins/` 根目录散落非契约 DLL → 按钮 **`归入独立子目录`**（自动移入 `BepInEx/plugins/<Stem>/`）；
- `clean_interop`：`GameAssembly.dll` 更新导致 Interop 过期 → 按钮 **`清理过期缓存`**；
- `sync_ai_gateway`：`settings.json` URL 含首尾空格 → 按钮 **`修复地址空格`**；
- `open_cfg_hotkey`：热键撞键（如双 `F7`）→ 按钮 **`修改快捷键`**（直接打开对应模组的 `.cfg` 可视化配置抽屉并定位到热键项）。

### 3.6 本地 `.zip` 模组拖拽导入与附属工具启动器
- **本地模组导入（`data/local_mods/`）**：
  - 点击页面「导入模组」按钮或将 `.zip` 压缩包直接拖拽到窗口任意位置，后端自动嗅探压缩包内部结构（支持 `mod.json + spaces/` 角色外观、`BepInEx/plugins/` 功能扩展、含嵌套目录的前缀包），解压托管至 `data/local_mods/<safe_slug>/`，自动纳入模组列表并享受同等冲突扫描、启停部署与一键移除能力。
- **附属工具与快捷入口（Companion Launcher）**：
  - 在模组详情检视器顶部提供干净的操作栏：
    - **打开控制台**：若模组声明了本地 Web 端口（如 `BuWenFanChen` 的 `http://127.0.0.1:8848`），探测端口可达时高亮直达；
    - **启动辅助程序**：对 `external_tool` 或模组内白名单附属 `.exe`（如语音配置器/外部面板），支持一键拉起进程；
    - **打开源目录** / **创意工坊页**：后端通过 `explorer.exe` 打开本地文件夹，或通过 `steam://url/CommunityFilePage/<workshop_id>` 打开工坊详情。

### 3.7 存档与配置快照备份（RimSort 模式，`backups.py`）
- **备份范围**：打包 `AppData\LocalLow\Nuverse\WorldApart\` 下的玩家存档目录（`StorageV1\` / `saves\` 等真实存档路径，自动排除体积巨大的 `Player.log` 或临时缓存）及 `settings.json`、`ainpc_custom.json`、`data/manager_state.json`，输出为 `data/backups/backup_<YYYYMMDD_HHMMSS>_<tag>.zip`。
- **触发方式**：支持**手动一键新建备份**（可填备注），以及开关项**「应用变更后首次启动游戏前自动备份存档」**（默认保留最近 10 份自动备份，超出自动轮转清理，手动备份永久保留）。
- **安全回滚**：仅在检测到 `WorldApart.exe` 未运行时允许一键恢复，并在恢复前自动为当前状态生成一份防误操作保护快照。

---

## 4. 桌面级浅色 UI 设计系统与布局蓝图（Desktop Light Design System）

### 4.1 玩家友好命名体系与文案红线（Copywriting Guardrails）

#### A. 首页零技术黑话映射表（主视图全面采用玩家直觉词汇）
| 内部 `mod_type` / 概念 | v0.1 旧文案（禁用在主视图） | **v1.0 标准玩家文案（主视图 & 导航）** | 技术细节归宿 |
| :--- | :--- | :--- | :--- |
| `bepinex_mirror` / `zip` / `direct` | `代码插件 (BepInEx)` / `插件` / `Zip嵌套` | **`功能扩展`** | `BepInEx 6` / `目录镜像` / `DLL` 仅出现在右侧「详情检视器 → 技术信息」与「高级设置」 |
| `native_ugc` | `原生 UGC` / `UGC` / `游戏原生直读` | **`角色外观`** | `mod.json` / `spaces/...` 路径仅在详情检视器折叠区展示，主界面一律显示角色真名 |
| `external_tool` | `外部工具` | **`辅助工具`** | 具体 `.exe` 路径置于检视器内 |
| `ugc_overlap` | `冲突 6`（红/橙警告） | **`角色覆盖`**（柔和青/琥珀标签，如 `覆盖 4 人`） | 点击直接进入并排立绘挑选器 |
| `rule_conflict` / `baseline` / `port` | `冲突` | **`待处理问题`** / **`异常冲突`**（玫瑰红标签） | 附带一键修复按钮 |
| `deploy`（有未同步变更） | `立即部署生效` / `部署` | **`应用变更 (N)`**（高亮主按钮） | 已同步状态下静默显示 `已同步 ✓` |

#### B. 绝对文案禁令（测试套件静态扫描强制拦截）
1. **严禁出现任何受众贴标签或自嗨元词汇**：全局 HTML/JS/Python 返回消息中 **零容忍** 以下词汇：`轻度用户`、`重度用户`、`普通用户`、`新手`、`小白`、`高玩`、`专家模式`、`傻瓜式`。
2. **严禁说教式括号副标题与啰嗦按钮**：
   - 写 `应用变更`，**禁止**写 `立即部署生效（将勾选插件写入游戏目录）`；
   - 写 `还原原版`，**禁止**写 `纯净自救（不删存档与配置）`；
   - 写 `模组`，**禁止**在标题下挂一整段解释什么是 BepInEx 和共享契约的说明文字；
   - 所有主导航、主按钮保持 **2～5 个汉字** 的干练桌面软件质感。

---

### 4.2 字体排版与桌面空间尺度（彻底解决“字太小”与“空洞感”）

专为 Windows 桌面高分屏（`Microsoft YaHei UI`, `PingFang SC`, `Segoe UI`, `sans-serif`）调校的黄金字号阶梯（**全局严禁任何小于 `13px` 的字号**）：

| UI 元素 | v0.1 字号/尺寸 | **v1.0 标准尺度** | 字重与行高 | 视觉作用 |
| :--- | :--- | :--- | :--- | :--- |
| 全局基准正文 (`body`) | `15px` | **`16px`** (`1rem`) | `400`, `line-height: 1.6` | 长时间阅读零眼疲劳 |
| 页面主标题 (`.panel-title`) | `23px` | **`26px–28px`** | `700`, `letter-spacing: -0.02em` | 稳健的桌面级页面锚点 |
| 顶部统计大数字 (`.stat-value`) | 无 | **`28px`** (`tabular-nums`) | `700`, `line-height: 1.15` | 首页第一眼视觉焦点 |
| 分组小标题 / 卡片标题 | `16px` | **`18px–19px`** | `600` | 清晰划分功能区块 |
| 模组卡片主标题 (`.mod-name`) | `15.5px` | **`17.5px–18px`** | `600`, `#0F172A` | 扫视列表瞬间锁定模组名 |
| 模组一句话简介 / 角色摘要 | 无 | **`14.5px`** | `400`, `#475569`（单行省略） | 消除单薄白条感，看懂模组用途 |
| 侧边导航项 (`.nav-item`) | `15px`, 高 `42px`, 宽 `216px` | **`16px`, 高 `46px`, 侧栏宽 `244px`** | `500`（激活态 `600`） | 大气稳重的桌面导航栏 |
| 按钮 / 输入框 / 下拉框 | `14px`, 高 `38px` | **`15px–15.5px`, 高 `42px–44px`** | `500`–`600` | 舒适点击热区与呼吸感 |
| 徽章 / 次要元数据 / 代码标签 | `12px` | **`13px–14px`** | `500` | 最小下限 `13px`，清晰易读 |
| 主工作区最大宽度 | `1000px` | **`1320px`**（打开检视器时自适应主从双栏） | 内边距 `28px 36px` | 饱满填充宽屏显示器，拒绝灰白虚空 |

---

### 4.3 色彩与光影层级（摆脱平淡白开水，塑造温润精致感）

```css
:root {
  /* 背景层：柔和珍珠岩灰底 + 顶部极淡靛蓝空气感渐变洗色 */
  --bg-canvas: #F1F5F9;
  --bg-canvas-gradient: linear-gradient(180deg, #EEF2FF 0%, #F1F5F9 220px, #F1F5F9 100%);
  --bg-topbar: rgba(255, 255, 255, 0.88); /* 配合 backdrop-filter: blur(12px) */
  --bg-surface: #FFFFFF;
  --bg-subtle: #F8FAFC;
  --bg-muted: #E2E8F0;

  /* 文字层：高对比深邃墨色 */
  --text-primary: #0F172A;
  --text-secondary: #334155;
  --text-muted: #64748B;

  /* 品牌主色：深邃靛蓝微渐变（用于品牌徽标与脏状态「应用变更」主按钮） */
  --accent: #2563EB;
  --accent-gradient: linear-gradient(135deg, #2563EB 0%, #4F46E5 100%);
  --accent-soft: #EFF6FF;
  --accent-text: #1D4ED8;

  /* 语义色：严格区分“功能扩展(靛蓝)”、“角色外观(青碧)”、“角色覆盖(暖琥珀)”、“真正异常(玫瑰红)” */
  --teal-soft: #F0FDFA;    --teal-text: #0F766E;    --teal-border: #99F6E4;   /* 角色外观 */
  --indigo-soft: #EEF2FF;  --indigo-text: #4338CA;  --indigo-border: #C7D2FE; /* 功能扩展 */
  --amber-soft: #FFFBEB;   --amber-text: #B45309;   --amber-border: #FDE68A;  /* 角色覆盖 */
  --emerald-soft: #ECFDF5; --emerald-text: #047857; --emerald-border: #A7F3D0;/* 正常/已同步 */
  --rose-soft: #FFF1F2;    --rose-text: #BE123C;    --rose-border: #FECDD3;   /* 异常冲突 */

  /* 立体卡片层次 */
  --border-card: #E2E8F0;
  --shadow-card: 0 1px 3px rgba(15, 23, 42, 0.05), 0 6px 18px rgba(15, 23, 42, 0.035);
  --shadow-card-hover: 0 4px 12px rgba(15, 23, 42, 0.08), 0 12px 28px rgba(37, 99, 235, 0.06);
  --shadow-drawer: -12px 0 36px rgba(15, 23, 42, 0.10);
}
```

---

### 4.4 全局桌面壳层与五大核心界面布局蓝图

```
┌──────────────────────────────────────────────────────────────────────────────────────────┐
│ [凡] 凡尘模组盒子 v1.0   [方案: 默认游玩 ▾]    ● 游戏已就绪  ● AI 网关运行中   [应用变更 (2)] [▶ 启动游戏 ▾] │
├──────────────────┬──────────────────────────────────────────────────┬────────────────────┤
│                  │  模组                                 [+ 导入模组] [↻ 刷新] │  ✕ 仙途有声更有情     │
│  ◈ 模组     6/6  │  ┌──────────────┐ ┌──────────────┐ ┌──────────────┐ │  [功能扩展]  2.2 GB  │
│  ⚡ 调优与诊断 1  │  │ 已启用    6  │ │ 角色覆盖 4人 │ │ 待处理问题 0 │ │  [打开目录] [配置]   │
│  ☼ AI 网关    ●  │  └──────────────┘ └──────────────┘ └──────────────┘ │ ────────────────── │
│  ⛁ 存档备份   3  │  [全部 6] [功能扩展 2] [角色外观 4] [角色覆盖 4]  [🔍 搜索模组或角色名...] │  [概览] [参数配置]   │
│  ⚙ 高级设置      │  ┌────────────────────────────────────────────────┐ │                    │
│                  │  │ [●] [64×64封面] 泳装系列               [角色外观] │ │  [语音输入]          │
│                  │  │                包含 苏晚、林羽 等 12 位角色 · 106 MB │ │  启用麦克风   [○]   │
│                  │  │                                [覆盖 6人] [配置/详情 ›]│ │  快捷键      [ F8 ] │
│                  │  └────────────────────────────────────────────────┘ │  推理端口    [8892] │
│                  │  ┌────────────────────────────────────────────────┐ │                    │
│                  │  │ [●] [64×64封面] 仙途有声更有情          [功能扩展] │ │  [保存配置] [恢复默认]│
│                  │  │                本地语音合成与数字人驱动 · 2.2 GB   │ │                    │
│                  │  │                            [⚙ 参数配置] [详情 ›] │ │                    │
└──────────────────┴──────────────────────────────────────────────────┴────────────────────┘
```

#### 1. 顶部全局指挥栏（Sticky Frosted Topbar，高 `68px`）
- **左区**：品牌图标 + `凡尘模组盒子` + **方案快速切换器（`方案：默认游玩 ▾`）**（下拉支持一键切换已有方案、`纯净原版`、`+ 保存当前为新方案`）。
- **中区**：轻量环境状态胶囊（`● 游戏已就绪`、`● 网关运行中`，点击平滑跳转对应页面）。
- **右区**：
  - **智能脏状态部署按钮**：
    - 有未同步变更时：靛蓝渐变高亮按钮 **`应用变更 (N)`**（附微弱呼吸指示点）；
    - 无未同步变更时：柔和浅灰绿描边按钮 **`已同步 ✓`**（仍可点击强制重刷部署）；
  - **`▶ 启动游戏 ▾` 分体按钮**（Steam 启动 / 直接启动 `WorldApart.exe`）。

#### 2. 左侧精简五栏导航（宽 `244px`）
1. **`模组`**：核心模组库、拖拽导入、右侧滑出详情与可视化 `.cfg` 参数配置。
2. **`调优与诊断`**（原“冲突”升级）：上半区为 **`待处理问题`**（带 RimSort 一键修复按钮）；下半区为 **`角色外观裁决`**（外观包优先级调整 + 重叠角色并排立绘点选器）。角标仅在存在**红色/橙色异常问题**时亮红/橙数字；仅有良性角色覆盖时显示温和的青/琥珀点或已裁决状态。
3. **`AI 网关`**：网关开关、本地地址复制、模型/上下文/API Key 核心表单、一键连通测试与可折叠实时对话日志。
4. **`存档备份`**：一键新建存档快照、开启“启动前自动备份”、历史快照列表（时间、关联方案、体积、备注、一键恢复/打开目录）。
5. **`高级设置`**：四子页（`方案管理` / `环境与日志` / `AI 进阶参数` / `路径与规则库`）。

#### 3. 模组卡片与右侧滑出检视器（Master-Detail Inspector Drawer）
- **饱满的双行封面模组卡片（高 `88px–96px`）**：
  - 左侧：大尺寸顺滑开关（`48×26px`）+ **`64×64px` 圆角封面缩略图**（实拍封面图；无封面时按类别渲染带精致图标的渐变方章，如青碧画卷代表`角色外观`，靛蓝魔方代表`功能扩展`）。
  - 中部（双行结构）：
    - 第一行：**`18px` 加粗模组名** + 类别柔色徽章（`角色外观` / `功能扩展` / `辅助工具`）+ 本地导入标签（若为手动导入）；
    - 第二行：**`14.5px` 直观摘要**（如 `包含 苏晚、柳如烟 等 8 位角色外观 · 288 MB` 或 `角色长期记忆增强 · 控制台 :8848 · 188 MB`）。
  - 右侧快捷动作区：
    - 若有关联 `.cfg` 配置文件：直接露出 **`⚙ 配置`** 快捷按钮；
    - 若有本地 Web 控制台端口或 `.exe`：直接露出 **`打开控制台`** / **`启动工具`** 快捷按钮；
    - 若存在角色覆盖或异常：显示 **`覆盖 N 人`**（点击直达立绘对比）或 **`异常 N`**；
    - 最右侧箭头触发右侧检视器抽屉。
- **右侧检视器抽屉（宽 `440px–480px`）**：
  - 顶部大图/标题头 + 快捷操作条（`打开目录`、`工坊页面`、`打开控制台`、`移除本地包`）；
  - 内置分段标签页：
    1. **`概览`**：完整简介、渲染后的 `README` 说明文档、折叠的底层技术元数据（版本号、来源路径、组件、共享契约）；
    2. **`参数配置`**（仅含 `.cfg` 的功能扩展显示）：Gale 风格可视化表单 + 顶部搜索过滤 + 单项恢复默认 + 一键保存；
    3. **`包含角色`**（仅 `角色外观` 显示）：网格展示该模组修改的所有角色头像 + 角色真名 + 当前是否被其他模组覆盖（可直接点击 `设为生效立绘`）。

---

## 5. v1.0 前后端数据契约（Backend-to-Frontend Data Contracts）

> **兼容性铁律**：原有 v0.1 的全部 **19 条 `/api/*` 路由** 路径、HTTP 方法与已有响应字段 **100% 向下兼容保留**（确保现有 `tests/` 零破坏平滑演进），所有新增能力均以**扩展字段**或**新增正交 `/api/*` 路由**交付。

### 5.1 扩展后的 `ModInfo` 对象契约（`GET /api/mods`）
在原有字段基础上新增以下 v1.0 字段：

```json
{
  "id": "3806778927",
  "name": "泳装系列",
  "source": "workshop",
  "mod_type": "native_ugc",
  "category_label": "角色外观",
  "enabled": true,
  "deployed": true,
  "dirty": false,
  "priority": 10,
  "author": "工坊作者名",
  "summary": "包含 苏晚、林羽 等 12 位角色外观",
  "cover_url": "/api/media?scope=mod_cover&mod_id=3806778927",
  "has_readme": true,
  "cfg_files": [],
  "npc_items": [
    {
      "target_key": "spaces/10005/npc_100000",
      "space_id": "10005",
      "npc_id": "npc_100000",
      "display_name": "苏晚",
      "portrait_url": "/api/media?scope=npc_portrait&mod_id=3806778927&target=spaces/10005/npc_100000",
      "is_winner": true
    }
  ],
  "companion_actions": [
    { "kind": "open_folder", "label": "打开目录", "target": "source_path" },
    { "kind": "open_workshop", "label": "工坊页面", "url": "steam://url/CommunityFilePage/3806778927" }
  ]
}
```
*(对于 `BuWenFanChen` 等代码模组，`cfg_files` 返回 `["BuWenFanChen.cfg"]`，`companion_actions` 包含 `{"kind": "open_url", "label": "记忆控制台", "url": "http://127.0.0.1:8848", "port": 8848}`。)*

### 5.2 扩展后的全局状态与脏状态契约（`GET /api/status` & `GET /api/mods`）
新增 `dirty_state` 与 `active_profile` 顶层摘要：

```json
{
  "active_profile": "默认方案",
  "dirty_state": {
    "is_dirty": true,
    "pending_count": 2,
    "reasons": ["已启用 仙途有声更有情（待写入游戏目录）", "已调整角色「苏晚」生效外观"]
  }
}
```

### 5.3 新增 v1.0 核心 REST API 端点清单

#### A. 安全媒体与文档读取
1. **`GET /api/media?scope=<mod_cover|npc_portrait>&mod_id=<id>[&target=<spaces/...>]`**
   - 返回二进制图片流（`image/png`、`image/jpeg`、`image/webp`），带 `Cache-Control: public, max-age=300`；越界或不存在返回 `404`。
2. **`GET /api/mods/readme?mod_id=<id>`**
   - 返回 `{"ok": true, "mod_id": "...", "filename": "README.md", "content": "..."}`。

#### B. 角色外观优先级与单角色赢家裁决（MO2 / Fluffy 闭环）
3. **`GET /api/ugc/overlaps`**
   - 返回所有被 ≥1（或筛选 ≥2 重叠）个已启用 `角色外观` 修改的角色对比矩阵：
   ```json
   {
     "ok": true,
     "priority_order": ["3806778927", "3807210374", "3840949094", "3857901707"],
     "per_npc_overrides": {
       "spaces/10005/npc_100000": "3807210374"
     },
     "overlaps": [
       {
         "target_key": "spaces/10005/npc_100000",
         "display_name": "苏晚",
         "space_id": "10005",
         "effective_winner_mod_id": "3807210374",
         "resolution_mode": "manual_override",
         "candidates": [
           {
             "mod_id": "3806778927",
             "mod_name": "泳装系列",
             "portrait_url": "/api/media?scope=npc_portrait&mod_id=3806778927&target=spaces/10005/npc_100000"
           },
           {
             "mod_id": "3807210374",
             "mod_name": "不问凡尘 清凉合集高清版",
             "portrait_url": "/api/media?scope=npc_portrait&mod_id=3807210374&target=spaces/10005/npc_100000"
           }
         ]
       }
     ]
   }
   ```
4. **`POST /api/ugc/priority`**
   - 请求：`{"priority_order": ["3807210374", "3806778927", ...]}` → 更新 `manager_state.json` 中的外观优先级并置 `dirty = true`。
5. **`POST /api/ugc/winner`**
   - 请求：`{"target_key": "spaces/10005/npc_100000", "winner_mod_id": "3807210374"}`（传 `null` 恢复跟随包优先级）→ 保存单角色覆盖赢家并置 `dirty = true`。

#### C. 可视化 BepInEx `.cfg` 配置编辑器（Gale 闭环）
6. **`GET /api/configs?mod_id=<optional_id>`**
   - 返回可用 `.cfg` 文件列表及所属模组映射。
7. **`GET /api/configs/detail?file=<cfg_filename>&mod_id=<optional_id>`**
   - 返回结构化 Schema：
   ```json
   {
     "ok": true,
     "file": "org.a1indextts.mod.cfg",
     "writable": true,
     "sections": [
       {
         "name": "SpeechInput",
         "entries": [
           {
             "key": "Enabled",
             "value": "false",
             "default_value": "false",
             "setting_type": "Boolean",
             "widget": "switch",
             "description": "是否启用麦克风语音输入（部分声卡环境开启可能引发闪退）",
             "acceptable_values": null,
             "range": null
           }
         ]
       }
     ]
   }
   ```
8. **`POST /api/configs/update`**
   - 请求：`{"file": "org.a1indextts.mod.cfg", "updates": [{"section": "SpeechInput", "key": "Enabled", "value": "false"}]}` → 无损回写 `.cfg` 并重新运行冲突检测返回最新 `conflicts`。

#### D. 冲突一键自动修复（RimSort 闭环）
9. **`POST /api/conflicts/fix`**
   - `ConflictItem` 新增字段：
     ```json
     "auto_fix": {
       "fix_id": "fix_speech_input_crash",
       "kind": "set_cfg_value",
       "label": "一键关闭语音输入",
       "params": { "file": "org.a1indextts.mod.cfg", "section": "SpeechInput", "key": "Enabled", "value": "false" }
     }
     ```
   - 请求：`{"conflict_id": "rule_crash:a1indextts_speech_input_crash", "fix_id": "fix_speech_input_crash"}` → 执行对应原子修复并返回更新后的 `{ok, message, mods, conflicts, status}`。

#### E. 本地 `.zip` 导入、附属工具启动与存档快照备份
10. **`POST /api/mods/import`**
    - 支持上传本地 `.zip`（`application/octet-stream` / base64 / 本地路径选择），自动校验并安装至 `data/local_mods/<slug>/`，返回新识别的 `ModInfo` 与全量 `mods`。
11. **`POST /api/mods/delete`**
    - 仅允许删除 `source == "local"`（`data/local_mods/`）的手动导入模组（严禁删除 Steam 创意工坊目录），如已部署则先自动卸载已部署文件。
12. **`POST /api/tools/open`**
    - 请求：`{"action": "open_folder" | "open_exe" | "open_workshop", "mod_id": "...", "target": "..."}`（严格白名单校验路径必须位于该模组目录或 `appdata_dir`/`game_dir` 下，禁止任意命令执行）。
13. **`GET /api/backups` / `POST /api/backups/create` / `POST /api/backups/restore` / `POST /api/backups/delete`**
    - 管理 `data/backups/` 下的存档与配置快照：`{id, filename, created_at, size_bytes, note, profile_name, auto_created}`；`restore` 强制校验 `!is_game_running()`。

---

## 6. v1.0 验收完成标准（Definition of Done）

1. **真开关验证**：关闭任意 `角色外观` 或调整单角色胜出立绘并点击 `应用变更` 后，磁盘上的游戏加载层/覆盖层发生真实可验证变更；还原原版后 100% 干净回退且不伤工坊源文件与玩家存档。
2. **真角色与真封面**：主列表展示真实模组封面图（或高质感分类图章），重叠列表展示真实中文角色名与并排立绘预览，零裸露 `spaces/10005/npc_100000` 技术路径。
3. **真可视化改配置**：在前端修改 `.cfg` 开关/滑块/下拉/热键并保存，磁盘 `.cfg` 键值准确更新且原文件注释 100% 无损保留。
4. **真一键排障与存档保护**：高危配置、散落 DLL、URL 空格、过期缓存均可通过单次点击完成自动修复；存档快照创建与恢复在隔离测试中 100% 验证通过。
5. **桌面级高颜值与零黑话**：全局无任何 `< 13px` 小字，1080p/2K 桌面布局饱满立体，首页零 `UGC`/`BepInEx` 术语，全局零受众标签与说教式文案，100% 离线零外部 CDN 依赖。
