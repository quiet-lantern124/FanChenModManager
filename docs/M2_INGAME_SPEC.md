# 凡尘模组盒子 (FanChenModManager) Milestone 2 技术规格书
## 游戏内标题界面模组管理器 + Preloader 事务补丁器 + 无感重启助手

> **文档状态**：基于本机《不问凡尘》(World Apart `v0.67`, Steam AppID `4209920`, BuildID `27667399`) 实机 `BepInEx\core\`、`BepInEx\interop\`（154 个生成程序集）、`A1IndexTTSMod.dll` (`v0.9.6`)、`BuWenFanChen.dll` (`v1.5.0`)、`Player.log` 与 `BepInEx\LogOutput.log` 的 **100% 零猜测只读逆向实勘**编写。  
> **设计铁律**：桌面端 Python (`FanChenModManager v1.0`) 保持「单一事实源（Single Source of Truth）与崩溃前自救主控」地位；游戏内 C# 组件作为轻量高可靠前端与无锁启动期执行器，实现**桌面端 $\leftrightarrow$ 游戏标题界面双向 100% 状态同步**。

---

## 1. 实机运行时基线与编译工具链

### 1.1 已验证的实机环境指纹
| 组件 | 实勘确认值 | 路径 / 证据 |
| :--- | :--- | :--- |
| **本机 .NET SDK** | **`.NET SDK 8.0.428`**（原生支持编译 `net6.0`） | `C:\Program Files\dotnet\sdk\8.0.428` |
| **游戏引擎与架构** | **Unity `2022.3.43f1 (85497d293fa1)` IL2CPP x64** | `WorldApart.exe` + `GameAssembly.dll` + `global-metadata.dat` (v31.1) |
| **Doorstop 注入层** | **UnityDoorstop `4.5.0`** | `winhttp.dll` + `doorstop_config.ini` + 内置 `dotnet\` (`.NET Runtime 6.0.7`) |
| **BepInEx 框架** | **`6.0.0-be.788+5b766a3`** (`BepInEx.Unity.IL2CPP`) | `C:\Program Files (x86)\Steam\steamapps\common\A1\BepInEx\core\` |
| **Il2CppInterop** | **`1.5.3+dbda1cb`** (`Il2CppInterop.Runtime.dll`) | `BepInEx\core\Il2CppInterop.*.dll` |
| **HarmonyX** | **`2.10.2.0`** (`0Harmony.dll`) | `BepInEx\core\0Harmony.dll` |
| **Mono.Cecil** | **`0.11.4.0`** (`Mono.Cecil.dll`) | `BepInEx\core\Mono.Cecil.dll` |

### 1.2 关键编译陷阱：`unity-libs\` vs `interop\`
在 `C:\Program Files (x86)\Steam\steamapps\common\A1\BepInEx\` 下同时存在 `unity-libs\`（67 个 DLL）与 `interop\`（154 个文件）：
1. **`BepInEx\unity-libs\*.dll` 严禁用于编译 `FanChenModManager.InGame.dll`**：
   - `unity-libs\` 是供 `Il2CppInterop.Generator` 读取的未裁剪 Mono 签名桩库，其类型继承自 `System.Object`，且**不包含** `UnityEngine.UI.dll`、`Unity.TextMeshPro.dll`、`Unity.InputSystem.dll`、`Il2Cppmscorlib.dll`、`Game.dll`、`A1GUI.dll`。
   - 在 IL2CPP 运行时中，所有 Unity 与游戏类型均由 `BepInEx\interop\*.dll` 提供，继承自 `Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase`，基础委托/集合来自 `Il2Cppmscorlib.dll` (`Il2CppSystem.*`)。若插件误引用 `unity-libs\`，运行期会立即触发 `TypeLoadException` / `MissingMethodException`。
2. **游戏专属程序集（`Game.dll` / `A1GUI.dll` / `A1.UPF.Runtime.dll`）采用「软反射 + 动态 Harmony Patch」而非硬编译引用**：
   - `interop\Game.dll` 体积高达 `83.79 MB`（8,326 个类型），且随每次游戏热更重建。
   - **架构决策**：`FanChenModManager.InGame.dll` 编译期**仅硬引用** `BepInEx\core\` 与 `BepInEx\interop\` 中跨版本高度稳定的 **Unity 官方模块**（`UnityEngine.CoreModule`、`UnityEngine.UI`、`Unity.TextMeshPro`、`Unity.InputSystem`、`UnityEngine.IMGUIModule` 等）；对 `Game.MainMenuPanel`、`Game.MainEntryButton`、`Game.EscapeMenuPanel`、`Game.UIManager`、`Atom.UI.Runtime.Components.UIButton`/`UIText` 一律通过**运行时反射 + `Harmony.Patch(MethodBase, ...)`** 绑定。
   - **收益**：即便《不问凡尘》升级到 `v0.68+` 改动了某个面板签名，`FanChenModManager.InGame.dll` **绝不崩溃、绝不拖垮游戏启动**，L1 原生按钮失败时自动无缝降级至 L2 角落悬浮胶囊与 L3 `F9` 快捷键。

---

## 2. 三大 `.NET 6.0` 交付物与精确 `.csproj` 引用规范

建议在仓库新增 `ingame/` 目录管理 C# 源码与构建脚本：
```text
FanChenModManager/
└── ingame/
    ├── Directory.Build.props
    ├── FanChenModManager.InGame.sln
    ├── FanChenModManager.Patcher/
    │   └── FanChenModManager.Patcher.csproj
    ├── FanChenModManager.InGame/
    │   └── FanChenModManager.InGame.csproj
    └── FanChenRestartHelper/
        └── FanChenRestartHelper.csproj
```

### 2.1 `Directory.Build.props`（统一路径变量与零冗余拷贝约束）
所有外部引用**必须设置 `<Private>false</Private>`**，严禁把 `BepInEx.Core.dll`、`UnityEngine.*.dll` 或 `0Harmony.dll` 复制到 `plugins/` 或 `patchers/` 输出目录！

```xml
<Project>
  <PropertyGroup>
    <TargetFramework>net6.0</TargetFramework>
    <LangVersion>latest</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <PlatformTarget>x64</PlatformTarget>
    <GenerateDependencyFile>false</GenerateDependencyFile>
    <DebugType>none</DebugType>
    <DebugSymbols>false</DebugSymbols>
    <!-- 默认指向《不问凡尘》标准 Steam 安装目录，支持 dotnet build -p:GameDir="..." 覆盖 -->
    <GameDir Condition="'$(GameDir)' == ''">C:\Program Files (x86)\Steam\steamapps\common\A1</GameDir>
    <BepInExDir>$(GameDir)\BepInEx</BepInExDir>
    <BepInExCoreDir>$(BepInExDir)\core</BepInExCoreDir>
    <BepInExInteropDir>$(BepInExDir)\interop</BepInExInteropDir>
  </PropertyGroup>
</Project>
```

### 2.2 项目 A：`FanChenModManager.Patcher.csproj`
- **部署目标路径**：`<GameDir>\BepInEx\patchers\FanChenModManager.Patcher\FanChenModManager.Patcher.dll`
- **桌面端预置产物路径**：`FanChenModManager\fanchen_mm\prebuilt\patchers\FanChenModManager.Patcher\FanChenModManager.Patcher.dll`
- **依赖特征**：**零 `interop\` 依赖**（即便玩家从未启动过游戏、尚未生成 `interop\` 也能 100% 编译和运行）。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <AssemblyName>FanChenModManager.Patcher</AssemblyName>
    <RootNamespace>FanChenModManager.Patcher</RootNamespace>
    <Version>2.0.0</Version>
  </PropertyGroup>

  <ItemGroup>
    <Reference Include="BepInEx.Core">
      <HintPath>$(BepInExCoreDir)\BepInEx.Core.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="BepInEx.Preloader.Core">
      <HintPath>$(BepInExCoreDir)\BepInEx.Preloader.Core.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="SemanticVersioning">
      <HintPath>$(BepInExCoreDir)\SemanticVersioning.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>
```

### 2.3 项目 B：`FanChenModManager.InGame.csproj`
- **部署目标路径**：`<GameDir>\BepInEx\plugins\FanChenModManager.InGame\FanChenModManager.InGame.dll`
- **桌面端预置产物路径**：`FanChenModManager\fanchen_mm\prebuilt\plugins\FanChenModManager.InGame\FanChenModManager.InGame.dll`
- **精确程序集清单**（全部已在 `C:\Program Files (x86)\Steam\steamapps\common\A1\BepInEx\core\` 与 `interop\` 实勘确认存在且版本匹配）：

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <AssemblyName>FanChenModManager.InGame</AssemblyName>
    <RootNamespace>FanChenModManager.InGame</RootNamespace>
    <Version>2.0.0</Version>
  </PropertyGroup>

  <ItemGroup>
    <!-- 1. BepInEx 6 IL2CPP 核心层 (BepInEx\core\) -->
    <Reference Include="BepInEx.Core">
      <HintPath>$(BepInExCoreDir)\BepInEx.Core.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="BepInEx.Unity.Common">
      <HintPath>$(BepInExCoreDir)\BepInEx.Unity.Common.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="BepInEx.Unity.IL2CPP">
      <HintPath>$(BepInExCoreDir)\BepInEx.Unity.IL2CPP.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Il2CppInterop.Common">
      <HintPath>$(BepInExCoreDir)\Il2CppInterop.Common.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Il2CppInterop.Runtime">
      <HintPath>$(BepInExCoreDir)\Il2CppInterop.Runtime.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="0Harmony">
      <HintPath>$(BepInExCoreDir)\0Harmony.dll</HintPath>
      <Private>false</Private>
    </Reference>

    <!-- 2. IL2CPP 基础系统与已验证未裁剪的 Unity 模块 (BepInEx\interop\) -->
    <Reference Include="Il2Cppmscorlib">
      <HintPath>$(BepInExInteropDir)\Il2Cppmscorlib.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Il2CppSystem">
      <HintPath>$(BepInExInteropDir)\Il2CppSystem.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="UnityEngine.CoreModule">
      <HintPath>$(BepInExInteropDir)\UnityEngine.CoreModule.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="UnityEngine.UIModule">
      <HintPath>$(BepInExInteropDir)\UnityEngine.UIModule.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="UnityEngine.UI">
      <HintPath>$(BepInExInteropDir)\UnityEngine.UI.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Unity.TextMeshPro">
      <HintPath>$(BepInExInteropDir)\Unity.TextMeshPro.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="Unity.InputSystem">
      <HintPath>$(BepInExInteropDir)\Unity.InputSystem.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="UnityEngine.IMGUIModule">
      <HintPath>$(BepInExInteropDir)\UnityEngine.IMGUIModule.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="UnityEngine.TextRenderingModule">
      <HintPath>$(BepInExInteropDir)\UnityEngine.TextRenderingModule.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="UnityEngine.ImageConversionModule">
      <HintPath>$(BepInExInteropDir)\UnityEngine.ImageConversionModule.dll</HintPath>
      <Private>false</Private>
    </Reference>
    <Reference Include="UnityEngine.InputLegacyModule">
      <HintPath>$(BepInExInteropDir)\UnityEngine.InputLegacyModule.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>
```

### 2.4 项目 C：`FanChenRestartHelper.csproj`
- **部署目标路径**：`<GameDir>\BepInEx\plugins\FanChenModManager.InGame\FanChenRestartHelper.exe`（注：仅生成 `WinExe` 引导头 + `FanChenRestartHelper.dll` + `.runtimeconfig.json`；**或者**使用 `<OutputType>WinExe</OutputType>` 配合游戏根目录现成的 `<GameDir>\dotnet\dotnet.exe FanChenRestartHelper.dll ...` 启动，彻底免去系统全局安装 `.NET 6 Desktop/Console Host` 的要求！**强烈推荐同时输出 `WinExe` 并优先由 `<GameDir>\dotnet\dotnet.exe` 驱动 `FanChenRestartHelper.dll`，当 `dotnet\dotnet.exe` 不在时回退直接执行 `FanChenRestartHelper.exe`**）。
- **重要细节**：把 `FanChenRestartHelper.dll` 放在子目录 `BepInEx\plugins\FanChenModManager.InGame\helper\`（或后缀不用 `.dll` 插件扫描路径，注意 BepInEx `IL2CPPChainloader` 会递归扫描 `BepInEx\plugins\**\*.dll` 检查是否有 `BasePlugin` 子类——虽然无 `BasePlugin` 的 DLL 会被安全跳过，但放到 `BepInEx\patchers\FanChenModManager.Patcher\helper\` 或在 `FanChenModManager\data\helper\` 之外保留一份更干净，且**游戏退出后修改 `BepInEx\plugins\` 时不会锁住 helper 自身**！因此执行前或构建时置于 `FanChenModManager\fanchen_mm\prebuilt\helper\`，部署时拷入 `BepInEx\cache\FanChenRestartHelper\` —— `BepInEx\cache\` **既不被 Chainloader 扫描，也不阻碍 `plugins\` 目录重命名/清理**！）。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <AssemblyName>FanChenRestartHelper</AssemblyName>
    <RootNamespace>FanChenModManager.RestartHelper</RootNamespace>
    <GenerateDependencyFile>true</GenerateDependencyFile>
    <RollForward>Major</RollForward>
  </PropertyGroup>
</Project>
```

---

## 3. 既有《不问凡尘》v0.67 插件只读逆向实证总结

通过内存 `Mono.Cecil` 只读解构 `A1IndexTTSMod.dll` (`0.9.6`) 与 `BuWenFanChen.dll` (`1.5.0`)，确认本游戏 IL2CPP 运行时的全部可用模块与避坑准则如下：

### 3.1 已验证未裁剪（Unstripped）的核心 Unity API 清单
| 模块 (`BepInEx\interop\`) | 实证确认可用的关键类与方法 | 实证来源 |
| :--- | :--- | :--- |
| `UnityEngine.CoreModule.dll` | `GameObject`, `Transform`, `RectTransform`, `MonoBehaviour`, `Object.DontDestroyOnLoad`, `Object.Instantiate`, `Object.Destroy`, `Resources.FindObjectsOfTypeAll<T>()`, `HideFlags.HideAndDontSave`, `Application.persistentDataPath`, `Application.isFocused`, `Application.quitting`, `Application.Quit()`, `Screen.width/height/safeArea/dpi`, `Time.unscaledTime/frameCount`, `Texture2D`, `Sprite.Create` | 两款插件均重度使用 |
| `UnityEngine.UIModule.dll` | `Canvas` (`renderMode`, `sortingOrder`, `overrideSorting`), `CanvasGroup` (`interactable`, `blocksRaycasts`, `alpha`), `RectTransformUtility` | 两款插件均使用 |
| `UnityEngine.UI.dll` | `CanvasScaler`, `GraphicRaycaster`, `Image`, `Button`, `Toggle`, `ScrollRect`, `VerticalLayoutGroup`, `HorizontalLayoutGroup`, `LayoutElement`, `ContentSizeFitter`, `Selectable`, `Navigation`, `EventSystem` | `A1IndexTTSMod` + `interop\UnityEngine.UI.dll` (818 KB) |
| `Unity.TextMeshPro.dll` | `TMP_Text`, `TextMeshProUGUI`, `TMP_FontAsset`, `TMP_InputField` | `A1IndexTTSMod` + `Game.MainMenuPanel` |
| `Unity.InputSystem.dll` | `Keyboard`, `Pointer`, `InputAction`, `InputAction.CallbackContext`, `InputControl`, `InputDevice` | `A1IndexTTSMod` + `BepInEx.NewInputSystem` |
| `UnityEngine.IMGUIModule.dll` | **完全未裁剪（429 KB）**！`GUI`, `GUILayout`, `GUIStyle`, `GUISkin`, `GUIUtility.systemCopyBuffer`, `Event.current` (`mousePosition`, `type`, `button`, `keyCode`, `Use()`), `GUI.matrix` | `A1IndexTTSMod.SpeechPanelUi` 与 `BuWenFanChen.PanelHud` 主面板均用其绘制 |
| `UnityEngine.TextRenderingModule.dll` | `UnityEngine.Font`（注：位于 `TextRenderingModule` 而非 `CoreModule`！含 `Resources.FindObjectsOfTypeAll<Font>()` 与 `Font.CreateDynamicFontFromOSFont`）、`TextAnchor`, `FontStyle` | `BuWenFanChen.OptionsHud.TryLoadFont` |
| `UnityEngine.ImageConversionModule.dll` | `ImageConversion.LoadImage(Texture2D, Il2CppStructArray<byte>)` | 两款插件加载外部 PNG 皮肤均使用 |
| `BepInEx.Unity.IL2CPP.dll` | `BasePlugin`, `IL2CPPChainloader.Instance`, `IL2CPPChainloader.AddUnityComponent<T>()`, `BepInEx.UnityInput.Current` (自动桥接 `NewInputSystem`), `BepInEx.Unity.IL2CPP.Configuration.KeyboardShortcut` | `A1IndexTTSMod` + `BuWenFanChen` |

### 3.2 IL2CPP `MonoBehaviour` 挂载与防回收标准范式
综合两款实机存活插件，`FanChenModManager.InGame` 的宿主组件挂载必须遵守以下 5 条铁律：
1. **构造函数与注册**：
   ```csharp
   public sealed class ModManagerUiHost : MonoBehaviour
   {
       public ModManagerUiHost(IntPtr ptr) : base(ptr) { }
       // 所有含纯托管参数（如自定义 C# class/record）的方法必须标注 [HideFromIl2Cpp]
   }
   ```
   挂载前检查：`if (!ClassInjector.IsTypeRegisteredInIl2Cpp<ModManagerUiHost>()) ClassInjector.RegisterTypeInIl2Cpp<ModManagerUiHost>();`
2. **防场景切换销毁 + 静态强引用**：
   - `BepInEx.cfg` 已由 `deployer.py` 写入 `[Chainloader] HideManagerGameObject = true`。
   - 自建根对象必须：
     ```csharp
     var go = new GameObject("FanChenModManager.InGameHost");
     go.hideFlags = HideFlags.HideAndDontSave;
     UnityEngine.Object.DontDestroyOnLoad(go);
     _hostInstance = go.AddComponent<ModManagerUiHost>(); // C# static 字段持有强引用防 GC
     ```
   - 借鉴 `BuWenFanChen.PanelWatchdog` / `A1IndexTTSMod.EnsureInstance()`：在 Harmony UI 钩子回调中始终调用 `ModManagerUiHost.EnsureInstance()`，若极端情况下组件被销毁则自动无感重建。
3. **跨 IL2CPP 边界委托转换**：
   - 向 Unity / 游戏组件注册回调（如 `Button.onClick.AddListener(...)`、`UIButton.OnClick = ...`、`Application.add_quitting(...)`）时，**必须**使用 `DelegateSupport.ConvertDelegate<UnityAction>(...)` 或 `DelegateSupport.ConvertDelegate<Il2CppSystem.Action>(...)`。
4. **HarmonyX 反射大坑（实机 `LogOutput.log` 捕获）**：
   - `interop\UnityEngine.CoreModule.dll` 中存在 `LightProbesQueryDisposeJob` 等无法被 CLR 反射加载的生成结构，直接调用 `assembly.GetTypes()` 会抛 `ReflectionTypeLoadException` 刷屏日志！
   - **铁律**：① **严禁**无参调用 `_harmony.PatchAll()`，必须显式限定 `_harmony.PatchAll(typeof(Plugin).Assembly)` 或手写 `_harmony.Patch(targetMethod, ...)`；② 任何反射遍历 `assembly.GetTypes()` 必须 `catch (ReflectionTypeLoadException ex)` 并取 `ex.Types.Where(t => t != null)`，优先直接调用 `assembly.GetType("Full.Type.Name", throwOnError: false)`。
5. **中文字体零乱码获取策略**：
   - **UGUI (`TextMeshProUGUI`)**：优先从当前激活的 `MainMenuPanel` / `EscapeMenuPanel`（或 `Resources.FindObjectsOfTypeAll<TMP_FontAsset>()`）克隆游戏原生国风/黑体 `TMP_Text.font` 与 `TMP_Text.fontSharedMaterial`。
   - **IMGUI / `UnityEngine.UI.Text` 兜底**：复用 `BuWenFanChen.OptionsHud.TryLoadFont` 实证成功的双级策略：
     1) `Resources.FindObjectsOfTypeAll<Font>()` 按名称优先级匹配 `"FZ"`, `"STKAI"`, `"HWMZT"`, `"msyh"`, `"SimSun"`, `"宋体"`；
     2) 回退 `Font.CreateDynamicFontFromOSFont(new Il2CppStringArray(new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "SimSun" }), 16)`。

### 3.3 新输入系统（New Input System）防点击穿透与快捷键拦截
《不问凡尘》同时运行 `Unity.InputSystem` (`Game.InputHandler.ButtonInputHandler`) 与 `UnityEngine.EventSystems.EventSystem`。实勘 `A1IndexTTSMod.Probe` (`OnUiShortcutPrefix` / `OnUiEventSystemPrefix`) 与 `OpenFromEscape` 确认，当模组盒子大面板打开（`IsModalOpen == true`）时，采用**三层无死角防穿透方案**：
1. **UGUI 模态遮罩层**：若采用独立 `ScreenSpaceOverlay` UGUI `Canvas` (`sortingOrder = 32000`)，底层铺满全屏半透明暗色 `Image`（`color = new Color(0.04f, 0.06f, 0.10f, 0.72f)`, `raycastTarget = true`）；若同时宿在 `MainMenuPanel` / `EscapeMenuPanel` 上，对其根节点（`MainMenuRoot` / `menuRoot`）临时挂载或设置 `CanvasGroup { interactable = false, blocksRaycasts = false }`，关闭面板时精确还原。
2. **`EventSystem.Update()` 前缀拦截**（当使用混合/IMGUI 弹层或模态锁定时）：
   - Harmony Prefix 钩住 `UnityEngine.EventSystems.EventSystem.Update()`：当 `IsModalOpen` 且需要阻断底层 UGUI 导航/悬停时，将 `__instance.sendNavigationEvents = false`（Postfix 还原）；若采用 IMGUI 绘制窗口且鼠标位于窗口内，Prefix 返回 `false` 彻底吞掉底层 UGUI 点击穿透！
3. **`Game.InputHandler.ButtonInputHandler.InvokePerformed` 前缀拦截**：
   - 通过反射定位 `Game` 程序集中的 `Game.InputHandler.ButtonInputHandler.InvokePerformed`（2 参数重载：`(LubanDatas.KeybindingItem, InputAction.CallbackContext)`）。
   - 当 `IsModalOpen == true` 时：若玩家正在搜索框输入文字或按下 `ESC` 关闭模组盒子面板，Prefix 直接返回 `false`，阻止游戏底层触发“打开/关闭游戏 ESC 菜单”或其它全局热键冲突（并在 `CloseModal()` 记录 `_closedFrame = Time.frameCount`，同帧内拦截 `MainMenuPanel` / `EscapeMenuPanel.NavigateBack()`）。

---

## 4. 《不问凡尘》标题界面架构与三级抗更新入口规范（L1 + L2 + L3）

### 4.1 核心架构发现：标题界面不是独立 Scene，而是 `Game.MainMenuPanel` (`PanelId = 1000`)！
通过解构 `DefaultPackage_1.0.json`（全部 164 个 `.unity` 均为 `Assets/ResTemp/Scene/**` 地点子场景）、`Player-prev.log` (L25002–L25300) 与 `interop\Game.dll`，确认：
- 游戏全程驻留单一启动根场景（`Game.A1Main` 单例常驻），**标题主菜单并非通过 `SceneManager.LoadScene("Title")` 切换**！
- 无论是首次冷启动，还是游戏中点击 `ESC -> 返回主菜单`（`Game.EscapeMenuPanel.QuitToMainMenu()`），游戏均执行：
  `Game.BootLoadStorage.PrepareTitleState()` $\rightarrow$ `Game.BootLoadStorage.OpenTitleCoverAsync()` $\rightarrow$ `Game.UIManager.DestroyAllGamePanels()` $\rightarrow$ 打开 **`Game.MainMenuPanel`**（枚举 `Game.PanelId.MainMenuPanel = 1000`，Prefab 路径 `Assets/Res/GUI/Prefabs/MainMenuPanel.prefab`）。
- **结论**：判定“当前是否处于标题主菜单”的**唯一权威判据**是：
  1. `Game.MainMenuPanel` 实例存活且 `gameObject.activeInHierarchy == true`；
  2. 且其视图状态 `_currentViewState == MainMenuPanel.PanelViewState.MainMenu (0)`（或 `_mainMenuRoot.activeInHierarchy == true`，即未切入二级存档槽位列表 `ProfileList`/`ProfileDetail`）。

### 4.2 L1 首选方案：原生克隆标题主菜单按钮（`Game.MainMenuPanel` + `Game.MainEntryButton`）

#### A. 已验证的 `Game.MainMenuPanel` & `Game.MainEntryButton` 真实结构
```text
Game.MainMenuPanel : Game.BaseUI (PanelId.MainMenuPanel = 1000)
├── GameObject _mainMenuRoot / MainMenuRoot             // 主菜单一级视图根节点
├── Game.MainEntryButton mainMenuButtonTemplate         // 原生主菜单按钮模板
├── Dictionary<LubanDatas.MainMenuButtonType, Game.MainEntryButton> _menuButtons
│     └── LubanDatas.MainMenuButtonType:
│           ContinueGame = 1, NewGame = 2, LoadGame = 3,
│           Settings = 4, ExitGame = 5, EarlyAccessDisclaimer = 6, Workshop = 7
├── PanelViewState _currentViewState                    // MainMenu = 0, ProfileList = 1, ProfileDetail = 2
├── Transform FindMainMenuButtonContainer()             // 返回主菜单 VerticalLayoutGroup 容器
├── void BuildMainMenuButtons()                         // 动态生成所有主菜单按钮（L1 核心 Hook 点！）
├── void BindMainMenuHoverEffect(MainEntryButton btn)   // 绑定水墨悬停动效与音效
├── void OnShow() / void OnHide()                       // 面板显隐生命周期
└── TMP_Text versionText                                // 版本号文本（天然可用的中文 TMP_FontAsset 来源！）

Game.MainEntryButton : UnityEngine.MonoBehaviour
├── Atom.UI.Runtime.Components.UIButton button          // 底层可点击按钮
├── Atom.UI.Runtime.Components.UIText btnText           // 主标题文字组件（继承自 TextMeshProUGUI）
├── Atom.UI.Runtime.Components.UIText extraText         // 副标题/角标文字组件
├── void SetBtnText(string text)                        // 设置按钮主文案
├── void SetExtraText(string text)                      // 设置副文案（如 "待重启" 或 ""）
├── void SetDisabled(bool disabled)
└── void AddClickListener(Il2CppSystem.Action action)   // 注册点击事件
```

#### B. L1 注入步骤（通过反射安装 Harmony Postfix，100% 幂等）
1. **Hook 目标**：
   - `Game.MainMenuPanel.BuildMainMenuButtons()` —— **Postfix**（每次主菜单构建或语言刷新重建按钮时自动注入）；
   - `Game.MainMenuPanel.OnShow()` —— **Postfix**（兜底确保主菜单重新显示时按钮存在并刷新待重启角标文案）；
   - `Game.MainMenuPanel.OnHide()` —— **Postfix**（离开主菜单进入游戏时自动收起模组盒子面板）。
2. **原生按钮克隆与本地化锁死（极其关键）**：
   - 在 `BuildMainMenuButtons` Postfix 中：
     1) 调用 `__instance.FindMainMenuButtonContainer()`（若反射未命中则取 `_menuButtons` 中任意按钮的 `transform.parent`）；
     2) 幂等检查：`container.Find("FanChenModManager.MainMenuBtn")`，若已存在则直接刷新文案并返回；
     3) 选取克隆源：优先从 `_menuButtons` 取 `Workshop (7)`（`创意工坊`）或 `Settings (4)`（`设置`）对应的 `MainEntryButton`，次选 `__instance.mainMenuButtonTemplate`；
     4) `var cloneGo = UnityEngine.Object.Instantiate(templateBtn.gameObject, container);`
        `cloneGo.name = "FanChenModManager.MainMenuBtn";`
        `cloneGo.SetActive(true);`
     5) **排序位置**：紧跟在 `Workshop` (`创意工坊`) 按钮下方（或 `Settings` 上方）：`cloneGo.transform.SetSiblingIndex(workshopBtn.transform.GetSiblingIndex() + 1)`；
     6) **清除本地化覆写 ID（血泪经验，来自 `A1IndexTTSMod.ConfigureNativeEntry` 实证）**：
        `Atom.UI.Runtime.Components.UIText` 内部有 `int m_LocalizationId` 属性；若克隆后不将其清零，`OnEnable` / `RefreshLocalization` 会把文字强行刷回原按钮的“创意工坊/设置”！**必须**反射将 `cloneGo` 下所有 `UIText` 的 `m_LocalizationId = 0`，然后再调用 `entryBtn.SetBtnText("模组盒子")` 及 `entryBtn.SetExtraText(hasPendingRestart ? "待重启" : "")`！
     7) **彻底净化旧点击委托并绑定水墨悬停**：
        将 `entryBtn.button` 上的 `OnClick`、`OnDoubleClick`、`OnClickPointerPos`、`OnBtnDown`、`OnBtnUp`、`OnRightClick` 全部置 `null`，再调用 `entryBtn.AddClickListener(DelegateSupport.ConvertDelegate<Il2CppSystem.Action>(OnTitleModBoxClicked))`，最后调用 `__instance.BindMainMenuHoverEffect(entryBtn)` 完美继承原版水墨悬停流光与点击音效！

### 4.3 可选协同入口：`ESC` 暂停菜单只读状态入口（`Game.EscapeMenuPanel`）
- 玩家在游戏存档内按 `ESC` 打开 `Game.EscapeMenuPanel` (`PanelId = 1001`) 时：
  - 可选参考 `A1IndexTTSMod.SpeechPanelUi.InstallEscapeEntry` 在 `EscapeMenuPanel.BuildMenuButtonList()` Postfix 中检查 `settingsButton.transform.parent.Find("FanChenModManager.EscapeEntry")`（注意与 `"A1IndexTTS.EscapeSpeechSettings"` 独立命名、互不覆盖，动态读取当前 `_menuButtons` 数组追加一项，绝不写死下标！）。
  - **安全护栏**：在游戏存档运行中（非标题主菜单）打开模组盒子时，顶部横幅明确提示 **`当前处于游玩中：插件与外观变更将在「保存并重启游戏」或下次启动时安全生效`**，仅允许修改 `.cfg` 即时配置、调用支持 `IManagedFeaturePlugin.SetEnabled` 的热开关或排入 `pending_ops.json` 重启队列，**严禁在游玩中途强退未保存进度的玩家游戏**（必须二次确认“未保存的当前对话/进度将丢失，是否保存队列并立即重启？”或选择“仅加入下次启动队列”）。

### 4.4 L2 抗更新兜底方案：独立 UGUI 角落悬浮胶囊（`sortingOrder = 32000`）
当游戏大版本更新导致 L1 反射找不到 `MainMenuPanel.BuildMainMenuButtons` 或 `MainEntryButton` 克隆抛异常时，`L1Injected == false`：
- **触发显示条件**：检测到标题界面处于活跃态（① 反射命中 `MainMenuPanel` GameObject `activeInHierarchy`，或 ② `GameObject.Find("MainMenuPanel")` / `GameObject.Find("MainMenuPanel(Clone)")` 处于激活态，或 ③ 启动后尚未加载任何 `CityMainScene` / `NpcDialoguePanel` 且 `L1` 连续 3 秒未就绪）。
- **表现形式**：在自建的 `ScreenSpaceOverlay` UGUI `Canvas` (`sortingOrder = 32000`) 右上角（距顶 `24px`、距右 `28px`，避开右下角版本号与左下角 EA 声明按钮）渲染半透明深墨金边胶囊按钮：
  `[ ◈ 凡尘模组盒子 · 已启用 6 | F9 ]`（存在待重启变更或冲突警告时右侧亮琥珀/玫瑰圆点）。
- 一旦进入正式游玩场景（且 L1/标题界面已关闭），L2 胶囊自动隐藏，绝不遮挡玩家正常游戏画面！

### 4.5 L3 终极兜底方案：零冲突可配置快捷键 `F9`
- **生态热键避让核查**（已与 `rules/rules.json` 全量核对）：
  - `F1`：`BepInEx.ConfigurationManager` / 旧版纸鹤管理器
  - `F5`：`sinai-dev/BepInExConfigManager`
  - `F6`：`WorldApartTrainer`（全能减负修改器）
  - `F7`：`FanChenSuite`（凡尘体验优化）/ `小游戏速玩及补遗`
  - `F8`：`A1IndexTTSMod`（语音输入）/ `仙途芳华录`
  - **`F9`**：**全《不问凡尘》模组生态 100% 空闲无冲突！**
- **配置项定义**（持久化于 `BepInEx\config\com.fanchen.modmanager.ingame.cfg`）：
  - `[General] ToggleHotkey = F9`（类型 `BepInEx.Unity.IL2CPP.Configuration.KeyboardShortcut`，可在桌面端可视化 `.cfg` 编辑器与游戏内面板同步修改）
  - `[General] EnableTitleButton = true`
  - `[General] EnableEscapeMenuEntry = true`
  - `[General] UiScalePercent = 100`（`75`–`175`）

---

## 5. 游戏内 UI 交互架构与视觉规范

### 5.1 渲染技术选型：独立高层级 UGUI Canvas 为主（IMGUI 仅作极端故障安全窗）
为什么主面板优先采用 **自建 `ScreenSpaceOverlay` UGUI (`UnityEngine.UI` + `TMPro`)** 而非纯 `OnGUI`：
1. `interop\UnityEngine.UI.dll` 与 `interop\Unity.TextMeshPro.dll` 在《不问凡尘》中 **100% 完整未裁剪**（含 `CanvasScaler`、`GraphicRaycaster`、`ScrollRect`、`VerticalLayoutGroup`、`Toggle`、`Button`、`Image`、`TextMeshProUGUI`）；
2. UGUI 原生共享游戏的 `TMP_FontAsset`（矢量 SDF 字体，在 `2880x1800` 等 2K/4K 高分屏下边缘锐利无锯齿，彻底告别 IMGUI 动态字体的发虚与 `GUI.matrix` 坐标换算漂移——注：实机 `LogOutput.log` 显示用户屏幕正是 **`2880x1800` 高分屏**！）；
3. `ScrollRect` 惯性滚轮、悬浮高亮、封面缩略图（`ImageConversion.LoadImage` $\rightarrow$ `Sprite.Create`）与防点击穿透在 UGUI `Canvas (sortingOrder = 32000)` + `CanvasScaler (ScaleWithScreenSize, 1920x1080, matchWidthOrHeight = 0.5f)` 下天然完美适配任意分辨率！

### 5.2 游戏内标题面板四大核心标签页（简洁干练、零技术黑话）
遵循 `V1_BLUEPRINT.md` 文案铁律（使用 `功能扩展`、`角色外观`、`角色覆盖`、`待处理问题`，**零受众标签词汇**，最小字号折算 1080p 基准 $\ge 14\text{px}$）：

```text
┌────────────────────────────────────────────────────────────────────────────────────┐
│  ◈ 凡尘模组盒子 v2.0          [方案: 全开方案测试 ▾]     ● 网关 :18765 在线    [✕ 关闭] │
├────────────────────────────────────────────────────────────────────────────────────┤
│  [ 全部模组 (6) ]   [ 参数配置 (2) ]   [ 角色外观裁决 (7) ]   [ 诊断与工具 (0) ]    │
├───────────────────────────────────────────────────┬────────────────────────────────┤
│  🔍 筛选: [全部] [功能扩展 2] [角色外观 4]          │  仙途有声更有情 (v0.9.6)        │
│  ┌─────────────────────────────────────────────┐  │  状态: ● 运行中 (热开关可用)    │
│  │ [●] [封面] 仙途有声更有情        [功能扩展] │  │  ────────────────────────────  │
│  │            本地语音合成与数字人 · 实时热启停 │  │  [实时停用语音]  [⚙ 参数配置]   │
│  └─────────────────────────────────────────────┘  │  [打开模组目录]                 │
│  ┌─────────────────────────────────────────────┐  │                                │
│  │ [○] [封面] 不问凡尘·记忆增强 [待重启停用 ↻] │  │  简介：                         │
│  │            角色长期记忆与人格增强 · :8848    │  │  本地语音合成与语音输入扩展...  │
│  └─────────────────────────────────────────────┘  │  [打开记忆控制台 :8848]         │
│  ┌─────────────────────────────────────────────┐  │                                │
│  │ [●] [封面] 老吃家 2              [角色外观] │  │                                │
│  │            包含 苏倾盏、谢锦雪 等 13 位角色  │  │                                │
│  └─────────────────────────────────────────────┘  │                                │
├───────────────────────────────────────────────────┴────────────────────────────────┤
│  ⚠ 有 1 项启停变更需重启生效               [撤销未存变更]  [打开桌面盒子]  [保存并重启游戏] │
└────────────────────────────────────────────────────────────────────────────────────┘
```

1. **`全部模组`**：
   - 展示所有已订阅工坊模组、本地导入模组与已安装插件（读取 `ingame_catalog.json` + 合并当前运行态）；
   - 区分两类开关反馈：
     - **支持 `IManagedFeaturePlugin` 热启停**（如 `A1IndexTTSMod`）：提供「实时功能开关」（立即调用 `SetEnabled(bool)` 零重启生效）+「下次启动加载开关」（控制 DLL 启停）；
     - **常规代码扩展 / 角色外观包**：拨动开关后立即标记 `[待重启生效 ↻]`，写入内存脏队列，底部亮起琥珀色提示条与 **`[保存并重启游戏]`** 主按钮。
2. **`参数配置`**：
   - 直接读取并无损回写 `BepInEx\config\*.cfg`（解析 `## 说明`、`# Setting type`、`# Acceptable values`、`# Acceptable value range`，渲染开关、步进滑条、枚举切换与快捷键捕获）；修改 `.cfg` 后点击「保存配置」立即落盘生效。
3. **`角色外观裁决`**：
   - 展示外观包整体优先级上移/下移，以及重叠角色（如 `苏倾盏`、`莲心`、`谢锦雪`）的**立绘缩略图并排点选器**（通过 `ImageConversion.LoadImage` 按需懒加载候选 `portrait.jpg/cover.png`），切换赢家后计入待重启合成队列。
4. **`诊断与工具`**：
   - 展示冲突诊断项与一键修复（如一键关闭 `[SpeechInput] Enabled` 高危项）、AI 统一网关连通状态（只读探测 `settings.json` 中的 `127.0.0.1:18765` 与 `BwfcApi` 状态，**绝不在游戏内主动抢占端口**）、一键用浏览器打开桌面端管理面板（或拉起桌面端 `app.py`）、一键打开 `BuWenFanChen` `:8848` 记忆控制台。

---

## 6. Preloader 时序铁律、双向同步文件契约与无感重启流水线

### 6.1 `BepInEx.Unity.IL2CPP.Preloader.Run()` 真实反编译时序（极重要！）
对 `BepInEx.Unity.IL2CPP.dll` 中 `Preloader.Run()` 的 IL 逐条核查证明，BepInEx 6 IL2CPP 的精确启动顺序为：

```mermaid
sequenceDiagram
    participant DS as Doorstop 4.5 (winhttp.dll)
    participant IM as Il2CppInteropManager.Initialize()
    participant AP as AssemblyPatcher (BasePatcher.Initialize)
    participant CL as IL2CPPChainloader.Initialize()
    participant GM as Unity A1Main & Game.Mod.ModRegistry

    DS->>IM: 1. 校验 interop/assembly-hash.txt，生成并预加载 BepInEx/interop/*.dll
    IM->>AP: 2. 扫描 BepInEx/patchers/*.dll 并调用 BasePatcher.Initialize()
    Note over AP: ★ 黄金无锁窗口期 ★<br/>此时 plugins/**/*.dll 100% 未扫描未加载！<br/>Game.Mod.ModRegistry 100% 未扫描 mod.json！<br/>(注意：interop/*.dll 此时已加载，严禁在 Patcher 内删 interop！)
    AP->>CL: 3. 扫描 BepInEx/plugins/**/*.dll，实例化 BasePlugin.Load()
    CL->>GM: 4. 进入 Unity 主循环，Game.Mod.ModRegistry 扫描工坊与 AppData/Mods/
```

> **架构铁律（避开致命删库锁）**：
> - 由于 `Il2CppInteropManager.Initialize()` 在 `BasePatcher.Initialize()` **之前**运行且已将 `interop\*.dll` 载入当前 AppDomain（并且它本身已通过 `interop\assembly-hash.txt` 自动检测 `GameAssembly.dll` 更新并重建 Interop），**`FanChenModManager.Patcher.dll` 严禁在 `Initialize()` 内删除 `BepInEx\interop\` 目录**！
> - 需要清理 `interop\`、解压 `197 MB` 嵌套 `.zip` 新模组、拷贝多文件镜像包或合成 `_fanchen_override` 时，统一由进程外的 **`FanChenRestartHelper.exe` $\rightarrow$ `python app.py --apply-pending`** 在旧 `WorldApart.exe` 完全退出后、新 `WorldApart.exe` 启动前执行！
> - **`FanChenModManager.Patcher.dll` 的职责保持极简、幂等、毫秒级（`< 30ms`）**：当玩家在标题页或桌面端排入了启停队列但**直接用 Alt+F4 / Steam 停止再点开始游戏**（跳过了 `FanChenRestartHelper.exe`）时，`Patcher` 在 `Chainloader` 扫描前兜底完成所有已部署插件的 `.dll` $\leftrightarrow$ `.dll.disabled` 原子改名与原生 UGC 包的 `mod.json` $\leftrightarrow$ `mod.json.fanchen_disabled` 原子改名！

### 6.2 跨端定位桥接文件：`BepInEx/config/FanChenModManager.bridge.json`
由桌面端 `deployer.py` 在每次安装底座或部署模组时自动原子写入 `<GameDir>\BepInEx\config\FanChenModManager.bridge.json`，使游戏内插件、Preloader Patcher 与 RestartHelper 无需猜测路径即可精确定位桌面端：

```json
{
  "schema_version": 1,
  "updated_at": "2026-12-26T15:30:00+00:00",
  "steam_app_id": "4209920",
  "game_dir": "C:\\Program Files (x86)\\Steam\\steamapps\\common\\A1",
  "workshop_dir": "C:\\Program Files (x86)\\Steam\\steamapps\\workshop\\content\\4209920",
  "appdata_dir": "C:\\Users\\Player\\AppData\\LocalLow\\Nuverse\\WorldApart",
  "manager_root": "C:\\Tools\\FanChenModManager",
  "manager_data_dir": "C:\\Tools\\FanChenModManager\\data",
  "python_exe": "C:\\Program Files\\Python312\\python.exe",
  "app_py": "C:\\Tools\\FanChenModManager\\app.py",
  "catalog_path": "C:\\Tools\\FanChenModManager\\data\\ingame_catalog.json",
  "state_path": "C:\\Tools\\FanChenModManager\\data\\manager_state.json",
  "pending_ops_path": "C:\\Tools\\FanChenModManager\\data\\pending_ops.json",
  "restart_helper_dir": "C:\\Program Files (x86)\\Steam\\steamapps\\common\\A1\\BepInEx\\cache\\FanChenRestartHelper",
  "web_panel_url": "http://127.0.0.1:18760",
  "ai_gateway_url": "http://127.0.0.1:18765/v1"
}
```
*(若玩家移动了桌面端目录或处于纯离线无桌面端目录环境，C# 端降级在 `<GameDir>\BepInEx\config\FanChenModManager.pending_ops.json` 读写本地事务并直接扫描 `BepInEx\plugins\`、`workshop\content\4209920\` 与 `AppData\Mods\`，确保永不崩溃。)*

### 6.3 只读/双向快照契约：`data/ingame_catalog.json`（即 `FanChenModManager.catalog.json`）
由 Python 端在 `scan_all_mods()` / `deploy_mods()` / 状态变更后原子写入 `data/ingame_catalog.json`（并在 `<GameDir>\BepInEx\config\FanChenModManager.catalog.json` 保留同步镜像或经 `bridge.json` 直读），让游戏内 C# 面板直接获得完整中文角色真名、嵌套 Zip 模组信息、立绘磁盘绝对路径与冲突一键修复元数据：

```json
{
  "schema_version": 2,
  "generated_at": "2026-12-26T15:30:00+00:00",
  "active_profile": "全开方案测试",
  "profiles": [
    { "name": "纯净原版", "builtin": true, "enabled_ids": [] },
    { "name": "全开方案测试", "builtin": false, "enabled_ids": ["3817030666", "3821078180", "3840949094"] }
  ],
  "dirty_state": {
    "is_dirty": false,
    "pending_count": 0,
    "reasons": []
  },
  "mods": [
    {
      "id": "3817030666",
      "rule_id": "A1IndexTTSMod",
      "bepinex_guid": "org.a1indextts.mod",
      "name": "仙途有声更有情 (A1IndexTTSMod)",
      "mod_type": "bepinex_mirror",
      "category_label": "功能扩展",
      "version": "0.9.6",
      "author": "havoc123",
      "summary": "本地语音合成与语音输入扩展（支持 CosyVoice3 / BreezeTTS2 推理与数字人口型驱动）。",
      "enabled": true,
      "deployed": true,
      "requires_full_deploy": false,
      "source_path": "C:\\Program Files (x86)\\Steam\\steamapps\\workshop\\content\\4209920\\3817030666",
      "cover_file": null,
      "plugin_dirs": ["A1IndexTTSMod"],
      "cfg_files": ["org.a1indextts.mod.cfg"],
      "web_consoles": [],
      "hotkeys": ["F8"]
    },
    {
      "id": "3840949094",
      "rule_id": null,
      "bepinex_guid": null,
      "name": "老吃家 2",
      "mod_type": "native_ugc",
      "category_label": "角色外观",
      "version": "1.0.0",
      "author": "",
      "summary": "包含 苏倾盏、谢锦雪 等 13 位角色外观 · 1048.8 MB",
      "enabled": true,
      "deployed": true,
      "requires_full_deploy": false,
      "source_path": "C:\\Program Files (x86)\\Steam\\steamapps\\workshop\\content\\4209920\\3840949094",
      "cover_file": "C:\\Program Files (x86)\\Steam\\steamapps\\workshop\\content\\4209920\\3840949094\\cover.png",
      "plugin_dirs": [],
      "cfg_files": [],
      "web_consoles": [],
      "hotkeys": []
    }
  ],
  "ugc_overlaps": {
    "priority_order": ["3806778927", "3807210374", "3840949094", "3857901707"],
    "per_npc_overrides": {
      "spaces/10005/npc_100000": "3840949094"
    },
    "overlaps": [
      {
        "target_key": "spaces/10005/npc_100000",
        "display_name": "苏倾盏",
        "space_id": "10005",
        "effective_winner_mod_id": "3840949094",
        "candidates": [
          {
            "mod_id": "3806778927",
            "mod_name": "泳装系列",
            "portrait_file": "C:\\Program Files (x86)\\Steam\\steamapps\\workshop\\content\\4209920\\3806778927\\spaces\\10005\\npc_100000\\portrait.jpg"
          },
          {
            "mod_id": "3840949094",
            "mod_name": "老吃家 2",
            "portrait_file": "C:\\Program Files (x86)\\Steam\\steamapps\\workshop\\content\\4209920\\3840949094\\spaces\\10005\\npc_100000\\cover.png"
          }
        ]
      }
    ]
  },
  "conflicts": [
    {
      "id": "rule_crash:a1indextts_speech_input_crash",
      "severity": "error",
      "title": "高危启动崩溃配置：语音输入 [SpeechInput] 已开启",
      "description": "部分音频驱动或与记忆增强扩展共存时开启麦克风语音输入会引发原生内存访问冲突。",
      "auto_fix": {
        "fix_id": "fix_speech_input_crash",
        "kind": "set_cfg_value",
        "label": "一键关闭语音输入",
        "params": {
          "file": "org.a1indextts.mod.cfg",
          "section": "SpeechInput",
          "key": "Enabled",
          "value": "false"
        }
      }
    }
  ]
}
```
> **重要字段 `requires_full_deploy`**：当某代码模组在创意工坊新订阅、但**尚未首次解压部署到 `BepInEx\plugins\`**（即 `deployed == false` 且磁盘无对应 `.dll.disabled`，例如嵌套 `.zip` 模组 `3821078180`）时，`requires_full_deploy = true`。游戏内启用此类模组必须走 `FanChenRestartHelper.exe` $\rightarrow$ `python app.py --apply-pending` 完成首次完整解压，Patcher 不会在启动期尝试解压 200MB 嵌套压缩包。

### 6.4 待执行事务队列契约：`data/pending_ops.json`（向下兼容 v1 `deployer.py`）
兼容现有 `deployer.py:write_pending_ops` 的顶层结构，升级至 `schema_version: 2`：

```json
{
  "schema_version": 2,
  "created_at": "2026-12-26T15:35:12+00:00",
  "source": "ingame_title_ui",
  "reason": "ingame_save_and_restart",
  "operations": [
    {
      "op": "set_mod_enabled",
      "mod_id": "3821078180",
      "enabled": false,
      "mod_type": "bepinex_zip",
      "plugin_dirs": ["BuWenFanChen"],
      "source_path": "C:\\Program Files (x86)\\Steam\\steamapps\\workshop\\content\\4209920\\3821078180"
    },
    {
      "op": "set_mod_enabled",
      "mod_id": "3806778927",
      "enabled": false,
      "mod_type": "native_ugc",
      "plugin_dirs": [],
      "source_path": "C:\\Program Files (x86)\\Steam\\steamapps\\workshop\\content\\4209920\\3806778927"
    },
    {
      "op": "set_ugc_winner",
      "target_key": "spaces/10005/npc_100000",
      "winner_mod_id": "3807210374"
    },
    {
      "op": "set_ugc_priority",
      "priority_order": ["3807210374", "3840949094", "3857901707", "3806778927"]
    },
    {
      "op": "apply_profile",
      "profile_name": "全开方案测试"
    },
    {
      "op": "set_cfg_value",
      "file": "org.a1indextts.mod.cfg",
      "section": "SpeechInput",
      "key": "Enabled",
      "value": "false"
    }
  ]
}
```
*(同时保留对 v1 旧动作码 `enable_plugin_dir`、`disable_plugin_dir`、`enable_ugc`、`disable_ugc`、`clean_interop` 的 100% 兼容执行支持！)*

### 6.5 `python app.py --apply-pending` + `FanChenRestartHelper` 端到端闭环时序

1. **游戏内点击「保存并重启游戏」**：
   - `FanChenModManager.InGame.dll` 使用 UTF-8（无 BOM）原子写 `pending_ops.json.tmp` $\rightarrow$ `File.Move(..., overwrite: true)` 落盘至 `bridge.pending_ops_path`（同时镜像一份到 `<GameDir>\BepInEx\config\FanChenModManager.pending_ops.json` 作为双保险）。
   - 启动脱离父进程的重启助手：
     - 优先使用游戏自带 `.NET 6` 运行时：`<GameDir>\dotnet\dotnet.exe "<restart_helper_dir>\FanChenRestartHelper.dll" --wait-pid <CurrentPID> --bridge "<GameDir>\BepInEx\config\FanChenModManager.bridge.json" --relaunch-appid 4209920`（`UseShellExecute = false`, `CreateNoWindow = true`, `WorkingDirectory = restart_helper_dir`——**切勿将 `WorkingDirectory` 设为 `BepInEx\plugins\` 以免锁目录**！）。
   - 请求游戏干净退出：优先反射调用 `Game.A1Main.Instance?.RequestQuit()`，若 0.5 秒内未开始退出则调用 `UnityEngine.Application.Quit()`。

2. **`FanChenRestartHelper` 进程等待与无锁提交**：
   - **步骤 1（等待锁释放）**：调用 `Process.GetProcessById(waitPid).WaitForExit(30000)` 等待旧 `WorldApart.exe` 自然退出（**严禁野蛮 `Kill()` 正在写存档的游戏进程**！若 30s 超时仍未退出则写错误日志并安全中止）；退出后轮询探测 `<GameDir>\GameAssembly.dll` 与 `<GameDir>\BepInEx\plugins\` 下目标 `.dll` 可用 `FileShare.None` 打开（最多重试 10 次 × 200ms），确保 Windows 内核文件映射句柄已彻底释放。
   - **步骤 2（调用 Python 全能引擎）**：调用 `"<python_exe>" "<app_py>" --apply-pending`（限时 120s，`CREATE_NO_WINDOW`）：
     - Python `app.py` 新增 `--apply-pending` 无头 CLI 模式（**不启动 18760/18765 HTTP 服务、不弹窗**！若桌面端 `app.py` 恰在后台运行，它们通过 `data/deploy.lock` 文件互斥并落盘最新 `manager_state.json` + `deploy_manifest.json` + `ingame_catalog.json`，桌面端下次请求 `/api/mods` 时自动读取最新磁盘状态，**零冲突双向同步**！）；
     - `--apply-pending` 依次把 `pending_ops.json` 中的 `apply_profile`、`set_mod_enabled`、`set_ugc_priority`、`set_ugc_winner`、`set_cfg_value` 更新进 `manager_state.json` / `.cfg`，然后调用 `deploy_mods(paths, mods, state, install_bepinex_if_missing=True)` 完成完整的 Zip 解压、插件启停、合约引用计数保护、`_fanchen_override` 合成，重新导出最新 `ingame_catalog.json`，最后删除两处 `pending_ops.json`！
   - **步骤 3（无 Python 环境独立降级）**：若 `python_exe` 缺失或返回非 0 退出码，`FanChenRestartHelper` 自身内置的轻量 C# 执行器直接按 `pending_ops.json` 完成 `.dll` $\leftrightarrow$ `.dll.disabled` 与 `mod.json` $\leftrightarrow$ `mod.json.fanchen_disabled` 切换并删除 `pending_ops.json`。
   - **步骤 4（Steam 协议重拉游戏）**：执行 `Process.Start(new ProcessStartInfo("steam://rungameid/4209920") { UseShellExecute = true })`，完整保留 Steam Overlay、云存档与创意工坊上下文！

3. **`FanChenModManager.Patcher.dll` 启动期秒级兜底（`BasePatcher.Initialize()`）**：
   - 每次游戏启动进入 `BasePatcher.Initialize()` 时：
     1) 检查 `bridge.pending_ops_path` 与 `BepInEx\config\FanChenModManager.pending_ops.json` 是否存在；
     2) 若不存在（已被桌面端或 `FanChenRestartHelper` 消费完毕），`0ms` 直接返回；
     3) 若存在（说明玩家上次未点“保存并重启”，而是手动关游戏后再从 Steam 启动），在 `Chainloader` 扫描前立即对所有已部署模组执行 `.dll` $\leftrightarrow$ `.dll.disabled` 与 `mod.json` $\leftrightarrow$ `mod.json.fanchen_disabled` 原子改名，同步更新 `manager_state.json` 中的 `enabled_mods` 键值，对无法在 Patcher 内解压的新 `bepinex_zip` 保留在 `pending_ops` 并记入 `Log.LogWarning` 提示玩家用桌面端/重启助手完成首次部署。

---

## 7. 社区生态软反射契约对接规范（零硬依赖 DLL 引用）

本机 `BepInEx\plugins\` 根目录实勘存在三份社区契约库：`LocalModManager.Abstractions.dll` (`1.0.0.0`)、`BuWenFanChen.Contracts.dll` (`1.0.0.0`)、`A1Tts.Contracts.dll` (`1.0.0.0`)。  
**规范要求**：`FanChenModManager.InGame.dll` **不在 `.csproj` 硬引用这三份契约 DLL**（防止玩家卸载对应模组后缺少契约 DLL 导致管理器自身加载失败），全部通过**精确签名软反射适配器**对接！

### 7.1 `LocalModManager.Abstractions.IManagedFeaturePlugin`（实机由 `A1IndexTTSMod.Plugin` 实现）

#### 已逆向验证的精确二进制签名
```csharp
// Assembly: LocalModManager.Abstractions, Version=1.0.0.0 (net6.0)
namespace LocalModManager.Abstractions
{
    public enum FeaturePluginState
    {
        Stopped  = 0,
        Starting = 1,
        Running  = 2,
        Stopping = 3,
        Failed   = 4
    }

    public interface IManagedFeaturePlugin
    {
        string FeatureId { get; }       // 例: "org.a1indextts.mod"
        string DisplayName { get; }     // 例: "A1 语音"
        string Description { get; }     // 例: "玩家、NPC、旁白和剧情的语音设置与播放"
        string FeatureVersion { get; }  // 例: "0.9.6"
        bool DesiredEnabled { get; }    // 对应配置项开关
        FeaturePluginState State { get; }
        string StatusMessage { get; }   // 实时健康/故障原因文本（如显卡选卡诊断）
        void SetEnabled(bool enabled);  // ★ 零重启实时热启停并自动持久化 .cfg！
    }
}
```

#### 软反射对接方式
遍历 `IL2CPPChainloader.Instance.Plugins.Values`（每个元素为 `BepInEx.PluginInfo`）：
1. 取 `object? instance = pluginInfo.Instance;`；
2. 查找 `instance.GetType().GetInterfaces().FirstOrDefault(i => i.FullName == "LocalModManager.Abstractions.IManagedFeaturePlugin")`；
3. 若命中，缓存该接口类型的 `PropertyInfo`（`FeatureId`, `DisplayName`, `Description`, `FeatureVersion`, `DesiredEnabled`, `State`, `StatusMessage`）与 `MethodInfo`（`SetEnabled(bool)`）；
4. 在游戏内模组卡片与详情栏中：
   - 按 `pluginInfo.Metadata.GUID`（如 `"org.a1indextts.mod"`）与 `ingame_catalog.json` 中的模组关联；
   - 实时展示运行徽章：`● 运行中` (`Running=2`) / `● 启动中` (`Starting=1`) / `○ 已停止` (`Stopped=0`) / `⚠ 启动异常` (`Failed=4`，直接展示 `StatusMessage` 方便玩家排障！)；
   - 提供**「实时启用 / 实时停用」按钮**，点击直接反射调用 `SetEnabled(!DesiredEnabled)`，**无需重启游戏即可热开关语音服务**！

### 7.2 `BuWenFanChen.Contracts.BwfcApi`（实机由 `BuWenFanChen v1.5.0` 发布）

#### 已逆向验证的精确二进制签名（只读聚合诊断，不写记忆）
```csharp
// Assembly: BuWenFanChen.Contracts, Version=1.0.0.0 (net6.0)
namespace BuWenFanChen.Contracts
{
    public static class BwfcApi
    {
        public const string ContractVersion = "0.1";
        public static IBwfcApi? Current { get; set; }
        public static bool IsAvailable { get; } // Current != null
    }

    public interface IBwfcApi
    {
        string ApiVersion { get; }      // "0.1"
        string HostVersion { get; }     // "1.5.0"
        bool IsCompatible(string requires);
        PromptConfigSnapshot GetPromptConfig();
        // CardEnabled (bool), ApiHost (string, 脱敏无 Key), Model (string),
        // OutputLanguage (string), AllowNpcActing (bool), ReplyLenTotal (int)
    }
}
```

#### 软反射对接方式
1. 在 `AppDomain.CurrentDomain.GetAssemblies()` 中查找 `a.GetName().Name == "BuWenFanChen.Contracts"`；
2. 反射读取静态属性 `BuWenFanChen.Contracts.BwfcApi.Current`：
   - 若为 `null`：说明 `BuWenFanChen` 未安装或已停用，静默跳过；
   - 若非 `null`：先调用 `IsCompatible("0.1")`，通过后读取 `HostVersion` 与 `GetPromptConfig()`（展示 `当前记忆引擎: v1.5.0 · 模型: gemini-helium · 接口: 127.0.0.1:18765 · 角色卡注入: 开启`），并在详情页提供一键用系统默认浏览器打开 `http://127.0.0.1:8848` 记忆控制台按钮。

---

## 8. Milestone 2 模块实施边界与验收清单（Definition of Done）

### 8.1 桌面端 Python 扩展点（最小非破坏增量）
1. **`fanchen_mm/deployer.py`**：
   - 部署托管 BepInEx 底座或执行 `deploy_mods()` 时，同步部署预编译好的：
     - `BepInEx/patchers/FanChenModManager.Patcher/FanChenModManager.Patcher.dll`
     - `BepInEx/plugins/FanChenModManager.InGame/FanChenModManager.InGame.dll`
     - `BepInEx/cache/FanChenRestartHelper/FanChenRestartHelper.{exe,dll,runtimeconfig.json}`
   - 每次部署与状态保存后，原子写出 `<GameDir>/BepInEx/config/FanChenModManager.bridge.json` 与 `data/ingame_catalog.json`（及 `<GameDir>/BepInEx/config/FanChenModManager.catalog.json` 镜像）；
   - `rescue_to_vanilla()` 无需特殊改动（停用 Doorstop 后全部 Patcher/InGame 自动静默旁路，100% 干净还原原版）。
2. **`app.py`**：
   - 新增 `--apply-pending` 命令行参数：加文件锁 `data/deploy.lock` $\rightarrow$ 消费 `pending_ops.json` $\rightarrow$ 执行 `deploy_mods(..., install_bepinex_if_missing=True)` $\rightarrow$ 刷新 `ingame_catalog.json` $\rightarrow$ 清理 `pending_ops.json` $\rightarrow$ 退出码 `0`（不监听 `18760` / `18765` 端口，绝不干扰后台已开着的桌面端服务）。

### 8.2 C# 游戏内组件与构建验收标准
1. **一键离线编译**：`dotnet build ingame/FanChenModManager.InGame.sln -c Release` **0 Error、0 Warning**，输出目录无任何多余的 `UnityEngine.*.dll` 或 `BepInEx.*.dll` 副本（`<Private>false</Private>` 100% 生效）。
2. **三级入口全通**：
   - **L1**：标题界面 `Game.MainMenuPanel` 原生按钮列（`创意工坊` 旁）自动出现同款水墨风 **`模组盒子`** 按钮（文字不被 `m_LocalizationId` 覆盖、悬停动效正常）；
   - **L2**：模拟屏蔽 L1 类名时，标题界面右上角自动降级显示 UGUI 胶囊入口，进入正式游玩后自动隐藏；
   - **L3**：按下 `F9`（或自定义热键）在标题界面与游戏中均可流畅呼出/收起面板，`ESC` 键可关闭面板且不误触底层菜单。
3. **高分屏与防穿透**：在 `1920x1080` 与 `2880x1800` 下中文清晰锐利零方块字（`□□□`），面板打开时点击、滚轮、拖拽与搜索输入 **0 次穿透到底层主菜单按钮**。
4. **双向真同步与无感重启**：
   - 在标题页关闭任意功能扩展或切换角色胜出立绘 $\rightarrow$ 点击「保存并重启游戏」$\rightarrow$ 游戏平稳退出、无文件锁冲突完成物理部署与覆盖层合成、自动经 `steam://rungameid/4209920` 重启进入标题页，且桌面端刷新后开关与角色裁决状态 **100% 一致**；
   - 对实现 `IManagedFeaturePlugin` 的插件（如 `A1IndexTTSMod`），点击实时热开关可零重启切换 `Running` $\leftrightarrow$ `Stopped` 并同步回写 `.cfg`。
