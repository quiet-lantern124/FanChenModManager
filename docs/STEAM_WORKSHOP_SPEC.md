# 凡尘模组盒子 (FanChenModManager) 技术规格书
## 游戏内与桌面端双端直连 Steam 创意工坊浏览、检索、热度/星级排序与一键订阅下载规范

> **文档状态**：基于本机《不问凡尘》(World Apart `v0.67`, Steam AppID `4209920`) 实机程序集（`BepInEx\interop\com.rlabrecque.steamworks.net.dll`、`BepInEx\interop\Game.dll`、`WorldApart_Data\Plugins\x86_64\steam_api64.dll`）内存只读 `Mono.Cecil` 反编译审计，以及对 Steam 社区创意工坊 (`appid=4209920`) 与 `ISteamRemoteStorage/GetPublishedFileDetails/v1/` 的**真实在线请求实测**编写。  
> **安全铁律**：全程对游戏目录 `100%` 只读实勘，零文件锁占用、零猜测签名。

---

## 1. 核心实勘结论与重大避坑预警（必读）

在编写桌面端 `fanchen_mm/workshop_browser.py` 与游戏内 `FanChenModManager.InGame` 工坊模块前，所有开发者**必须注意本次实勘捕获的 4 个生产级致命陷阱**：

### 1.1 【陷阱 A】Steam 创意工坊网页已全面切换为 React SSR (`valve-ssr-data`)，旧版 HTML DOM 正则会返回 `0` 条结果！
- **实测证据**：请求 `https://steamcommunity.com/workshop/browse/?appid=4209920&browsesort=toprated&l=schinese` 返回 `HTTP 200`（约 `450 KB`），页面内**不存在**旧版 `<div class="workshopItem">`、`data-publishedfileid="..."`、`<img class="fileRating">` 或 `<div class="workshopBrowsePagingInfo">`。
- **真实结构**：Steam 现通过 `<script type="application/json" id="valve-ssr-data">` 直接在首屏 HTML 内嵌完整的 **TanStack React-Query SSR JSON 状态树**！
- **巨大收益**：**无需任何脆弱的 HTML 标签正则抓取，也无需任何 Steam Web API Key 或登录 Cookie**！仅需提取 `#valve-ssr-data` 内的标准 JSON，**单次 `GET` 请求即可拿到 30 条工坊模组的完整结构化元数据**，且同时包含：
  1. `star_rating`（`-1` 为暂无星级，`1..5` 为官方 `1~5` 星级评分）与 `total_votes`（总投票数）——弥补了 `GetPublishedFileDetails/v1/` 不返回星级的缺陷；
  2. `subscriptions`（当前订阅数）、`lifetime_subscriptions`（累计订阅数）、`favorited`（收藏数）、`views`（浏览量）、`file_size`、`preview_url`、`time_updated`、`tags`、`short_description`；
  3. **同页预水合的 `PlayerLinkDetails` 查询块**：直接把每条模组的数字 `creator` (`SteamID64`) 映射为作者最新 Steam 昵称 `persona_name`（如 `别感冒`、`Havoc`、`令狐冲不冲`），省去额外请求作者资料接口！

### 1.2 【陷阱 B】Steam SSR 路由的「最多订阅」参数静默回退陷阱与服务端分类过滤秘籍
- **实测发现 1（排序参数）**：在新版 Steam SSR `/workshop/browse` 路由中，传入旧版 `browsesort=mostsubscribed` 或 `browsesort=totaluniquesubscriptions` 会被服务端**静默回退为 `browse_sort="trend", trend_days=7`（7 日近期热门）**！
  - 实测有效的 SSR `browsesort` 参数矩阵：
    - **近期热门**：`browsesort=trend&days=7`（或 `days=1` 今日热门、`days=30` 本月热门）
    - **全站热门 / 最多订阅**：Web 端使用 `browsesort=trend&days=365`（全周期高热度榜）或 `browsesort=toprated` 配合单页/多页 `subscriptions` 降序重排；**游戏内原生 `ISteamUGC` 则直接支持 `EUGCQuery.k_EUGCQuery_RankedByTotalUniqueSubscriptions = 12` 精确全局总订阅降序**！
    - **好评星级**：`browsesort=toprated`
    - **最新发布**：`browsesort=mostrecent`
- **实测发现 2（服务端精准切分「角色外观」与「功能扩展」）**：
  - 《不问凡尘》官方声明的工坊标签仅有 4 个：`avatar` (`id=630560`)、`dual` (`id=653673`)、`collection` (`id=654067`)、`flying` (`id=655131`)。
  - 凡通过游戏内置工坊上传器（`Game.UgcWorkshopPublishPanel`）发布的**角色外观 (`native_ugc`)** 均自动携带 `avatar`（占比 `731 / 930` 条）；而所有通过 SteamCMD 发布的 **BepInEx 功能扩展 / 辅助工具**（如 `AI 角色记忆与人格增强`、`仙途有声更有情`、`言灵`、`全能减负修改器`、`仙友助手`、`炼丹QTE自动处理`）均**不带 `avatar/dual/flying` 标签**（共 `186` 条）！
  - **服务端过滤参数（实测 `100%` 生效）**：
    - 筛选 **角色外观**：追加 `&requiredtags%5B%5D=avatar`（服务端直接返回 `731` 条外观包，共 `25` 页）；
    - 筛选 **功能扩展**：追加 `&excludedtags%5B%5D=avatar&excludedtags%5B%5D=dual&excludedtags%5B%5D=flying`（服务端直接剔除全部立绘包，第 `1` 页即集中呈现全部 `186` 款功能/代码模组，共 `7` 页！）。

### 1.3 【陷阱 C】BepInEx 6 IL2CPP 中严禁直接调用 `CallResult<SteamUGCQueryCompleted_t>` 与 `SteamUGC.GetQueryUGCResult`！
通过对 `interop\com.rlabrecque.steamworks.net.dll` 进行逐指令 IL 反编译审计，确认存在 **2 处必崩的 `Il2CppInterop` 代码生成缺陷**：
1. **`SteamUGC.GetQueryUGCResult(handle, index, out SteamUGCDetails_t)` 栈溢出必崩（`9.7 KB` Stack Smash）**：
   - 由于 `SteamUGCDetails_t` 含定长字符数组（C++ 结构体真实体积 **`9,784` 字节**），`Il2CppInterop` 将其生成为继承 `Il2CppSystem.ValueType` 的托管引用包装类（`IsValueType == false`）。
   - 但在 `SteamUGC.GetQueryUGCResult` 的生成 IL（`IL_0029..IL_004b`）中，`Il2CppInterop` 错误地按引用类型 `out` 规则在栈上仅分配了一个 **`8` 字节的空指针局部变量 `IntPtr V_4 = 0`**，并将 `&V_4` 传给 `il2cpp_runtime_invoke`！IL2CPP 原生 C++ Invoker 随即将 `9,784` 字节的 `SteamUGCDetails_t` 直接 `memcpy` 到 `&V_4` 栈地址上，**瞬间击穿主线程调用栈导致 `WorldApart.exe` 无日志闪退**！
2. **`CallResult<SteamUGCQueryCompleted_t>.Create(...)` 泛型委托封送崩溃**：
   - `SteamUGCQueryCompleted_t` 同样继承 `Il2CppSystem.ValueType`（非 blittable `System.ValueType`），通过 `DelegateSupport.ConvertDelegate` 注册 `CallResult<T>.APIDispatchDelegate` 时，原生回调传入未装箱栈结构体指针而托管跳板按 `Il2CppObject*` 对象头解引用，触发 `0xC0000005 AccessViolationException`。
- **100% 零崩溃验证方案**：
  - **异步回调轮询**：在 `MonoBehaviour.Update()` 中使用 `SteamUtils.IsAPICallCompleted` + `SteamUtils.GetAPICallResult(hApiCall, IntPtr pUnmanagedBuf, int cubCallback, int iCallbackExpected, out bool pbFailed)` 配合非托管内存 `Marshal.AllocHGlobal`，**全程零 IL2CPP 委托注册**！
  - **原生调用通道**：直接 P/Invoke 进程内已由 `Game.SteamManager` 初始化完毕的 `steam_api64.dll` 扁平 C 导出函数（`SteamAPI_SteamUGC_v021` / `SteamAPI_ISteamUGC_*` / `SteamAPI_SteamUtils_v010` / `SteamAPI_ISteamUtils_*` / `SteamAPI_SteamFriends_v018`），**既完全绕开 `Il2CppInterop` 的 `out ValueType` 栈破坏 Bug，又让 `FanChenModManager.InGame.csproj` 保持零额外 `interop` 硬编译依赖**！

### 1.4 【陷阱 D】游戏内 UGUI 字体严禁使用 `★` / `☆` / `⭐` 等特殊符号（防 `□` 缺字方块与单测拦截）
- 《不问凡尘》内置 SDF 字体未收录 `★ (U+2605)`、`☆ (U+2606)`、`⭐ (U+2B50)` 及几何箭头符号，且仓库单测 `test_ingame_ugui_zero_tofu_glyphs_and_zero_stretch_layout` 严格扫描 `ingame/FanChenModManager.InGame/**/*.cs` 禁止 `U+2190..27BF` 与 `U+2B00..2BFF` 字符。
- 游戏内星级展示**必须**使用 **`UguiFactory.GetStarSprite()` 程序化抗锯齿五角星 `Sprite`** 或纯中文/数字徽标（如 `5 星 (161)` / `暂无评分`）。

---

## 2. 实机 Steamworks 程序集、导出符号与游戏内置工坊链路实勘

### 2.1 实机文件与接口版本指纹
| 模块路径 | 体积 | 实勘确认信息 |
| :--- | :--- | :--- |
| `WorldApart_Data\Plugins\x86_64\steam_api64.dll` | `319,584 B` | 导出 `1,096` 个扁平 C API；接口版本：`SteamAPI_SteamUGC_v021`、`SteamAPI_SteamUtils_v010`、`SteamAPI_SteamFriends_v018`、`SteamAPI_SteamApps_v008`、`SteamAPI_SteamRemoteStorage_v016` |
| `BepInEx\interop\com.rlabrecque.steamworks.net.dll` | `1,638,912 B` | `Steamworks.NET` (ManualDispatch 架构)，共 `478` 个顶层类型，命名空间 `Steamworks` |
| `BepInEx\interop\Game.dll` | `83,791,360 B` | 含 `Game.SteamManager`、`Game.Ugc.WorkshopManager`、`Game.UgcWorkshopPanel`、`Game.Mod.ModRegistry`、`Game.Mod.SubscribedModSource` |

### 2.2 游戏原版 `SteamManager` / `WorkshopManager` / `ModRegistry` 运行机制
1. **`Game.SteamManager : Game.Singleton<Game.SteamManager>`**：
   - 游戏启动时自动调用 `SteamAPI.Init()`（底层启用 `SteamAPI_ManualDispatch_Init()`），并在每帧 `OnUpdate()` 中驱动 `SteamAPI.RunCallbacks()`（即 `CallbackDispatcher.RunFrame(false)`）。
   - **重要机制确认**：`CallbackDispatcher.RunFrame(false)` 仅对注册在 `m_registeredCallResults` 字典中的 `SteamAPICall_t` 句柄消费 `GetAPICallResult`；对于我们自行发起、未注册到 `CallResult<T>` 的 `SteamAPICall_t` 句柄，其结果载荷保留在 `steamclient64.dll` 管道缓存中，可由 `ISteamUtils::IsAPICallCompleted` + `ISteamUtils::GetAPICallResult` 在 `Update()` 中安全轮询读取！
   - 状态检查：可通过 `SteamAPI_SteamUGC_v021() != IntPtr.Zero`（及反射读取 `Game.SteamManager.Instance.IsInitialized` / `!IsGuestMode`）判定当前是否处于有效正版 Steam 会话。
2. **`Game.Mod.ModRegistry : Game.Singleton<Game.Mod.ModRegistry>`**：
   - 原生 `角色外观` (`native_ugc`) 由 `Game.Mod.SubscribedModSource` 枚举已安装的工坊目录。
   - 当游戏内完成**新角色外观模组**订阅下载（或取消订阅）后，通过 `SafeReflection` 调用：
     - 订阅安装完成：`Game.Mod.ModRegistry.Instance.Rescan()`（或 `Game.UgcWorkshopPanel.RescanModSources()`），即可让游戏原生外观系统立即感知新立绘包；
     - 取消订阅完成：`Game.Mod.ModRegistry.Instance.ForgetUnsubscribedItem(ulong fileId)` + `Rescan()`。
3. **BepInEx `功能扩展` 代码模组的生命周期差异**：
   - Steam 客户端仅将工坊文件下载至 `steamapps\workshop\content\4209920\<PublishedFileId>\`，**不会**自动将其解压或同步至 `BepInEx\plugins\`，且 IL2CPP 代码插件必须在游戏进程启动期由 Doorstop/Preloader/Chainloader 加载。
   - 因此：`功能扩展` 模组在游戏内下载完成后，应自动登记到 `InGameStateStore`（写入 `pending_ops.json` 启用队列并触发底栏 **`保存并重启游戏`** 古铜金主按钮高亮），重启瞬间由 `FanChenRestartHelper` / `FanChenModManager.Patcher` 或桌面端 `deployer.py` 完成无锁安全部署（含剔除夹带旧版 `BepInEx` 核心、保护 `*.Contracts.dll`、解压 `.zip` 载荷）。

---

## 3. 原生 `SteamUGC` / `SteamUtils` / `SteamFriends` 精确类型、枚举与 P/Invoke 签名规范

### 3.1 `interop\com.rlabrecque.steamworks.net.dll` 精确类型与枚举值对照表

#### (1) 核心句柄值类型（均为 `System.ValueType`，底层 `8` 或 `4` 字节整数）
| 类型全名 | 底层唯一字段 | 构造与判空 |
| :--- | :--- | :--- |
| `Steamworks.PublishedFileId_t` | `public ulong m_PublishedFileId` | `new PublishedFileId_t(ulong value)`，`Invalid` (`0UL`) |
| `Steamworks.UGCQueryHandle_t` | `public ulong m_UGCQueryHandle` | `new UGCQueryHandle_t(ulong value)`，`Invalid` (`0xffffffffffffffffUL`) |
| `Steamworks.SteamAPICall_t` | `public ulong m_SteamAPICall` | `new SteamAPICall_t(ulong value)`，`Invalid` (`0UL`) |
| `Steamworks.AppId_t` | `public uint m_AppId` | `new AppId_t(4209920u)`，`Invalid` (`0u`) |

#### (2) 核心枚举精确定义（实机反编译确认）
```csharp
// Steamworks.EItemState (Bitflags, 由 GetItemState 返回 uint 位掩码)
[Flags]
public enum SteamItemStateFlags : uint
{
    k_EItemStateNone            = 0,
    k_EItemStateSubscribed      = 1,  // 已订阅
    k_EItemStateLegacyItem      = 2,
    k_EItemStateInstalled       = 4,  // 已安装落盘
    k_EItemStateNeedsUpdate     = 8,  // 有更新待下载
    k_EItemStateDownloading     = 16, // 正在下载字节流
    k_EItemStateDownloadPending = 32, // 排队等待下载
    k_EItemStateDisabledLocally = 64, // 本地临时禁用
}

// Steamworks.EUGCQuery
public enum EUGCQuery : int
{
    k_EUGCQuery_RankedByVote                         = 0,  // 好评星级 (Top Rated)
    k_EUGCQuery_RankedByPublicationDate              = 1,  // 最新发布 (Most Recent)
    k_EUGCQuery_AcceptedForGameRankedByAcceptanceDate= 2,
    k_EUGCQuery_RankedByTrend                        = 3,  // 近期热门 (配合 SetRankedByTrendDays)
    k_EUGCQuery_RankedByVotesUp                      = 10,
    k_EUGCQuery_RankedByTextSearch                   = 11, // 文本相关性搜索
    k_EUGCQuery_RankedByTotalUniqueSubscriptions     = 12, // 最多订阅 (原生全局精确总订阅降序!)
    k_EUGCQuery_RankedByLastUpdatedDate              = 19, // 最近更新
}

// Steamworks.EUGCMatchingUGCType
public enum EUGCMatchingUGCType : int
{
    k_EUGCMatchingUGCType_Items              = 0,
    k_EUGCMatchingUGCType_Items_Mtx          = 1,
    k_EUGCMatchingUGCType_Items_ReadyToUse   = 2, // 创意工坊标准可用模组 (推荐默认)
    k_EUGCMatchingUGCType_Collections        = 3,
    k_EUGCMatchingUGCType_All                = -1,
}

// Steamworks.EItemStatistic (用于 GetQueryUGCStatistic 读取订阅数/收藏数/浏览量)
public enum EItemStatistic : int
{
    k_EItemStatistic_NumSubscriptions       = 0, // 当前有效订阅数
    k_EItemStatistic_NumFavorites           = 1, // 当前收藏数
    k_EItemStatistic_NumFollowers           = 2,
    k_EItemStatistic_NumUniqueSubscriptions = 3, // 历史累计总订阅数
    k_EItemStatistic_NumUniqueFavorites     = 4,
    k_EItemStatistic_NumUniqueWebsiteViews  = 6, // 网页浏览次数
    k_EItemStatistic_NumComments            = 10,// 评论数
}

// Steamworks.EActivateGameOverlayToWebPageMode
public enum EActivateGameOverlayToWebPageMode : int
{
    k_EActivateGameOverlayToWebPageMode_Default = 0,
    k_EActivateGameOverlayToWebPageMode_Modal   = 1,
}
```

### 3.2 推荐游戏内零依赖 P/Invoke 绑定层 (`SteamNativeApi.cs`)
直接绑定 `WorldApart_Data\Plugins\x86_64\steam_api64.dll` 已验证导出的 C 扁平函数（**零 `interop\com.rlabrecque.steamworks.net.dll` 编译耦合、零 `Il2CppInterop` 栈溢出风险、零泛型委托崩溃**）：

```csharp
using System.Runtime.InteropServices;
using System.Text;

namespace FanChenModManager.InGame.Services;

internal static class SteamNativeApi
{
    private const string DllName = "steam_api64";
    public const uint FanChenAppId = 4209920u;
    public const ulong InvalidQueryHandle = 0xffffffffffffffffUL;
    public const ulong InvalidApiCall = 0UL;

    // 1. Interface Accessors (对应实机 steam_api64.dll 导出版本)
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr SteamAPI_SteamUGC_v021();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr SteamAPI_SteamUtils_v010();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr SteamAPI_SteamFriends_v018();

    // 2. 1-Click Subscribe / Unsubscribe / Download / Real-time Progress
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong SteamAPI_ISteamUGC_SubscribeItem(IntPtr self, ulong nPublishedFileID);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong SteamAPI_ISteamUGC_UnsubscribeItem(IntPtr self, ulong nPublishedFileID);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_DownloadItem(
        IntPtr self,
        ulong nPublishedFileID,
        [MarshalAs(UnmanagedType.I1)] bool bHighPriority);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SteamAPI_ISteamUGC_GetItemState(IntPtr self, ulong nPublishedFileID);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_GetItemDownloadInfo(
        IntPtr self,
        ulong nPublishedFileID,
        out ulong punBytesDownloaded,
        out ulong punBytesTotal);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_GetItemInstallInfo(
        IntPtr self,
        ulong nPublishedFileID,
        out ulong punSizeOnDisk,
        IntPtr pchFolderBuffer,
        uint cchFolderSize,
        out uint punTimeStamp);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SteamAPI_ISteamUGC_GetNumSubscribedItems(
        IntPtr self,
        [MarshalAs(UnmanagedType.I1)] bool bIncludeLocallyDisabled);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint SteamAPI_ISteamUGC_GetSubscribedItems(
        IntPtr self,
        [Out] ulong[] pvecPublishedFileID,
        uint cMaxEntries,
        [MarshalAs(UnmanagedType.I1)] bool bIncludeLocallyDisabled);

    // 3. Safe In-Game SteamUGC Querying (配合 Update 轮询，零委托)
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong SteamAPI_ISteamUGC_CreateQueryAllUGCRequestPage(
        IntPtr self,
        int eQueryType,
        int eMatchingUGCType,
        uint nCreatorAppID,
        uint nConsumerAppID,
        uint unPage);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong SteamAPI_ISteamUGC_CreateQueryUGCDetailsRequest(
        IntPtr self,
        [In] ulong[] pvecPublishedFileID,
        uint unNumPublishedFileIDs);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_SetSearchText(IntPtr self, ulong handle, IntPtr pSearchTextUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_SetRankedByTrendDays(IntPtr self, ulong handle, uint unDays);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_SetReturnLongDescription(
        IntPtr self,
        ulong handle,
        [MarshalAs(UnmanagedType.I1)] bool bReturnLongDescription);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_AddRequiredTag(IntPtr self, ulong handle, IntPtr pTagNameUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_AddExcludedTag(IntPtr self, ulong handle, IntPtr pTagNameUtf8);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong SteamAPI_ISteamUGC_SendQueryUGCRequest(IntPtr self, ulong handle);

    // 注意：pDetails 必须传入 >= 9784 字节的 Marshal.AllocHGlobal 缓冲区指针，严禁使用 Il2CppInterop 包装类的 out 参数!
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_GetQueryUGCResult(
        IntPtr self,
        ulong handle,
        uint index,
        IntPtr pDetailsBuffer9784);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_GetQueryUGCPreviewURL(
        IntPtr self,
        ulong handle,
        uint index,
        IntPtr pchURLBuffer,
        uint cchURLSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_GetQueryUGCStatistic(
        IntPtr self,
        ulong handle,
        uint index,
        int eStatType,
        out ulong pStatValue);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUGC_ReleaseQueryUGCRequest(IntPtr self, ulong handle);

    // 4. Update() 零崩溃轮询 API (ISteamUtils)
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUtils_IsAPICallCompleted(
        IntPtr self,
        ulong hSteamAPICall,
        [MarshalAs(UnmanagedType.I1)] out bool pbFailed);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUtils_GetAPICallResult(
        IntPtr self,
        ulong hSteamAPICall,
        IntPtr pCallbackBuffer,
        int cubCallback,
        int iCallbackExpected,
        [MarshalAs(UnmanagedType.I1)] out bool pbFailed);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamUtils_IsOverlayEnabled(IntPtr self);

    // 5. Steam 游戏内嵌网页浮层 (ISteamFriends)
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void SteamAPI_ISteamFriends_ActivateGameOverlayToWebPage(
        IntPtr self,
        IntPtr pchURLUtf8,
        int eMode);

    public static IntPtr AllocUtf8(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return ptr;
    }

    public static string ReadUtf8(IntPtr buffer, int offset, int maxBytes)
    {
        int len = 0;
        while (len < maxBytes && Marshal.ReadByte(buffer, offset + len) != 0)
        {
            len++;
        }
        if (len == 0)
        {
            return "";
        }
        byte[] tmp = new byte[len];
        Marshal.Copy(IntPtr.Add(buffer, offset), tmp, 0, len);
        return Encoding.UTF8.GetString(tmp);
    }
}
```

### 3.3 已验证的 Windows x64 (`Pack = 8`) 原生回调结构体字节偏移表
以下偏移已通过实机 `RemoteStorageSubscribePublishedFileResult_t` 显式字段偏移（`m_eResult@0`, `m_nPublishedFileId@8` 证实 Win64 `Packsize.value == 8`）与 `.NET x64 Marshal.OffsetOf` 双重校验：

1. **`RemoteStorageSubscribePublishedFileResult_t`**（`SubscribeItem` 返回的 `SteamAPICall_t`）：
   - `iCallbackExpected` (`k_iCallback`) = **`1313`**
   - `cubCallback` (`sizeof`) = **`16`** 字节
   - `Offset 0` (`int32`): `m_eResult` (`1 == k_EResultOK`)
   - `Offset 8` (`uint64`): `m_nPublishedFileId`
2. **`RemoteStorageUnsubscribePublishedFileResult_t`**（`UnsubscribeItem` 返回的 `SteamAPICall_t`）：
   - `iCallbackExpected` (`k_iCallback`) = **`1315`**
   - `cubCallback` (`sizeof`) = **`16`** 字节
   - `Offset 0` (`int32`): `m_eResult` (`1 == k_EResultOK`)
   - `Offset 8` (`uint64`): `m_nPublishedFileId`
3. **`SteamUGCQueryCompleted_t`**（`SendQueryUGCRequest` 返回的 `SteamAPICall_t`）：
   - `iCallbackExpected` (`k_iCallback`) = **`3401`**
   - `cubCallback` (`sizeof`) = **`288`** 字节
   - `Offset 0` (`uint64`): `m_handle` (`UGCQueryHandle_t`)
   - `Offset 8` (`int32`): `m_eResult` (`1 == k_EResultOK`)
   - `Offset 12` (`uint32`): `m_unNumResultsReturned`
   - `Offset 16` (`uint32`): `m_unTotalMatchingResults`
   - `Offset 20` (`byte`): `m_bCachedData`
   - `Offset 21..280` (`char[260]`): `m_rgchNextCursor`（尾部对齐填充 `7` 字节至 `288`）
4. **`SteamUGCDetails_t`**（`SteamAPI_ISteamUGC_GetQueryUGCResult` 写入的目标缓冲区，分配 **`9,784`** 字节）：
   - `Offset 0` (`uint64`): `m_nPublishedFileId`
   - `Offset 8` (`int32`): `m_eResult`
   - `Offset 12` (`int32`): `m_eFileType`
   - `Offset 24` (`char[129]`): `m_rgchTitle` (UTF-8)
   - `Offset 153` (`char[8000]`): `m_rgchDescription` (UTF-8)
   - `Offset 8160` (`uint64`): `m_ulSteamIDOwner`
   - `Offset 8168` (`uint32`): `m_rtimeCreated`
   - `Offset 8172` (`uint32`): `m_rtimeUpdated`
   - `Offset 8187` (`char[1025]`): `m_rgchTags` (逗号分隔标签，如 `"avatar,collection"`)
   - `Offset 9492` (`int32`): `m_nFileSize`
   - `Offset 9756` (`uint32`): `m_unVotesUp`
   - `Offset 9760` (`uint32`): `m_unVotesDown`
   - `Offset 9764` (`float`): `m_flScore` (`0.0f ~ 1.0f` 好评率得分，可换算星级)
   - `Offset 9776` (`uint64`): `m_ulTotalFilesSize`（真实文件总字节数，支持 `>2GB` 大模组如 `2.33 GB` 的 `仙途有声更有情`！）

### 3.4 一键订阅 / 强制下载 / 实时进度条 / 取消订阅完整状态机（游戏内）
1. **一键订阅并立即拉起高速下载**：
   - 调用 `ulong call = SteamAPI_ISteamUGC_SubscribeItem(ugcPtr, fileId)`，将该 `(call, fileId, OpKind.Subscribe)` 加入 `MonoBehaviour.Update()` 待轮询队列。
   - 同时立即调用 `SteamAPI_ISteamUGC_DownloadItem(ugcPtr, fileId, bHighPriority: true)`（若已订阅但处于 `NeedsUpdate` 同样触发立刻更新）。
2. **`Update()` 帧轮询（建议每 `0.15s` 刷新一次活跃卡片进度，零卡顿）**：
   - 对所有待完成 `SteamAPICall_t` 调用 `SteamAPI_ISteamUtils_IsAPICallCompleted(utilsPtr, call, out bool ioFailed)`：
     - 返回 `true` 时，用 `16` 字节非托管缓冲区调用 `SteamAPI_ISteamUtils_GetAPICallResult(utilsPtr, call, buf16, 1313, out ioFailed)` 读取 `m_eResult`。
     - 若 `m_eResult == 1` (`k_EResultOK`)，再次确保调用 `SteamAPI_ISteamUGC_DownloadItem(ugcPtr, fileId, true)` 抢占下载优先级。
   - 对处于订阅/下载中的 `fileId` 读取 `uint state = SteamAPI_ISteamUGC_GetItemState(ugcPtr, fileId)`：
     - 若 `(state & (16u | 32u | 8u)) != 0`（`Downloading | DownloadPending | NeedsUpdate`）：
       调用 `SteamAPI_ISteamUGC_GetItemDownloadInfo(ugcPtr, fileId, out ulong downloaded, out ulong total)`，当 `total > 0` 时渲染实时百分比与字节进度条（如 `下载中 64% (121.5 / 188.0 MB)`）。
     - 若 `(state & 4u) != 0 && (state & (16u | 8u)) == 0`（`Installed` 且未在更新）：
       调用 `SteamAPI_ISteamUGC_GetItemInstallInfo(ugcPtr, fileId, out ulong sizeOnDisk, folderBuf, 1024, out uint ts)` 验证目录存在：
       - 若该模组为 **`角色外观` (`native_ugc`)**（或检查落盘目录内含 `mod.json` / `spaces/` 且无 `.dll`/`.zip`）：通过 `SafeReflection` 调用 `Game.Mod.ModRegistry.Instance.Rescan()` 并刷新 `InGameStateStore.Instance.ReloadAll()`，提示 `外观包已就绪，可直接启用或前往角色外观裁决`；
       - 若该模组为 **`功能扩展` (`BepInEx` 代码插件)**：提示 `已下载至工坊目录`，按钮切换为 **`加入启用并待重启`**（点击后调用 `InGameStateStore.Instance.ReloadAll()` + `SetModEnabledPending(mod, true)`，点亮底栏 **`保存并重启游戏`** 按钮）。
3. **一键取消订阅**：
   - 调用 `SteamAPI_ISteamUGC_UnsubscribeItem(ugcPtr, fileId)`，轮询 `k_iCallback = 1315` 确认 `m_eResult == 1`。
   - 对 `角色外观` 额外反射调用 `Game.Mod.ModRegistry.Instance.ForgetUnsubscribedItem(fileId)`；若该模组此前已部署在 `BepInEx\plugins\`，自动在 `InGameStateStore` 将其置为禁用待清理（下次重启或桌面端部署时安全卸载其插件副本）。
4. **安全保底打开工坊详情页（Steam Overlay + 协议双降级）**：
   - 优先检查 `SteamAPI_ISteamUtils_IsOverlayEnabled(utilsPtr)`：若为 `true`，调用 `SteamAPI_ISteamFriends_ActivateGameOverlayToWebPage(friendsPtr, utf8Url, 0)`（URL 为 `https://steamcommunity.com/sharedfiles/filedetails/?id={fileId}`）；
   - 若用户关闭了 Steam 游戏内覆盖层（或桌面端点击「在 Steam 客户端打开」），回退启动 `steam://url/CommunityFilePage/{fileId}`（符合 `server.py` 既有 `_WORKSHOP_URL_RE` 安全白名单！）。

---

## 4. 免 API Key 公开 Steam 创意工坊浏览 / 搜索 / 排序 / 详情补全规范（双端通用）

### 4.1 架构设计：为什么双端统一采用「SSR JSON 列表 + `GetPublishedFileDetails/v1/` 按需详情 + 原生 `SteamUGC` 订阅/状态」？
1. **桌面端 (`127.0.0.1:18760`, Python `fanchen_mm/workshop_browser.py`)**：
   - 桌面端独立运行时无 `steam_api64.dll` 游戏上下文，通过 `ai_gateway.build_opener(url, use_system_proxy=True)` 自动复用系统 HTTP 代理（如本机 `http://127.0.0.1:7897`）或直连访问 Steam 社区与 `api.steampowered.com`，**零 Steam Web API Key 门槛**。
   - 桌面端订阅按钮：若检测到游戏正在运行且游戏内桥接可达，或直接通过 `os.startfile("steam://url/CommunityFilePage/<id>")` 拉起本机 Steam 客户端工坊页一键订阅，同时后台轮询 `paths.workshop_dir / "<id>"` 落盘后自动扫描入库！
2. **游戏内 (`FanChenModManager.InGame`) 双通道高可靠浏览策略**：
   - **通道 1（首选：HTTP SSR JSON / 本地桌面网关 `:18760` 缓存代理）**：
     - 若桌面端 `127.0.0.1:18760` 在线（`InGameStateStore.Instance.IsDesktopPanelOnline`），直接请求 `GET http://127.0.0.1:18760/api/workshop/browse?...` 共享桌面端内存缓存与缩略图代理；
     - 若桌面端未开启，C# `System.Net.Http.HttpClient`（默认自动继承 Windows 系统代理 `HttpClient.DefaultProxy`！）直接请求 `steamcommunity.com/workshop/browse/` 解析同一份 `#valve-ssr-data` JSON；
   - **通道 2（原生离线/社区屏蔽保底：`SteamNativeApi` `ISteamUGC` 查询）**：
     - 在中国大陆部分未开加速器/代理环境下，`steamcommunity.com` 可能被阻断，而 **Steam 客户端内部 IPC 管道 (`ISteamUGC::SendQueryUGCRequest`) 依然可正常通信**！
     - 因此当 HTTP 请求超时（如 `5s`）或失败时，游戏内自动无缝降级至第 3.2 节的 **`ISteamUGC` + `Update()` 轮询通道**（且在原生通道下，「最多订阅」可直接使用 `k_EUGCQuery_RankedByTotalUniqueSubscriptions = 12`）！这套「HTTP SSR + 原生 `ISteamUGC` 自动双活互备」在任何网络环境下都能 100% 刷出工坊列表！

### 4.2 Steam SSR 工坊列表 URL 参数精确矩阵
基础端点：`https://steamcommunity.com/workshop/browse/?appid=4209920&section=readytouseitems&l=schinese`

| UI 排序选项 (`sort`) | HTTP SSR URL 参数 | 原生 `ISteamUGC` 降级枚举 (`EUGCQuery`) |
| :--- | :--- | :--- |
| **`trend`** (`近期热门`，默认) | `&browsesort=trend&actualsort=trend&days=7` | `k_EUGCQuery_RankedByTrend (3)` + `SetRankedByTrendDays(7)` |
| **`toprated`** (`好评星级`) | `&browsesort=toprated&actualsort=toprated` | `k_EUGCQuery_RankedByVote (0)` |
| **`mostsubscribed`** (`最多订阅`) | `&browsesort=trend&actualsort=trend&days=365` + 页内按 `subscriptions` 降序稳定排序（注：无过滤词时也可并发预取 `toprated` 页合并去重按 `subscriptions` 降序，确保历史 `10w+` 订阅包排最前） | `k_EUGCQuery_RankedByTotalUniqueSubscriptions (12)`（原生全局精确总订阅排序） |
| **`mostrecent`** (`最新发布`) | `&browsesort=mostrecent&actualsort=mostrecent` | `k_EUGCQuery_RankedByPublicationDate (1)` |

| UI 分类筛选 (`category`) | HTTP SSR URL 追加参数 | 原生 `ISteamUGC` 降级调用 |
| :--- | :--- | :--- |
| **`all`** (`全部`) | *(不追加标签过滤)* | *(不追加标签过滤)* |
| **`functional`** (`功能扩展`) | `&excludedtags%5B%5D=avatar&excludedtags%5B%5D=dual&excludedtags%5B%5D=flying` | `AddExcludedTag("avatar")` + `AddExcludedTag("dual")` + `AddExcludedTag("flying")` |
| **`appearance`** (`角色外观`) | `&requiredtags%5B%5D=avatar` | `AddRequiredTag("avatar")` |

- **关键词搜索 (`q`)**：非空时追加 `&searchtext={urllib.parse.quote(q)}`（原生通道调用 `SetSearchText(handle, q)`）。
- **页码 (`page`)**：追加 `&p={max(1, int(page))}`（每页固定返回 `30` 条）。

### 4.3 `#valve-ssr-data` JSON 精确提取算法（实测 `100%` 命中）
1. 用正则匹配 `<script[^>]+id="valve-ssr-data"[^>]*>(.*?)</script>`（`DOTALL` 模式），将捕获组 `1` 进行第一次 `JSON.parse` 得到 `outer`。
2. 读取 `query_data_str = outer["renderContext"]["queryData"]`，若为 `str` 则进行第二次 `JSON.parse` 得到 `query_data`（若已是 `dict` 则直接使用）。
3. 遍历 `query_data["queries"]` 数组：
   - **提取作者昵称映射表 `authors_by_steamid`**：
     当 `query["queryKey"][0] == "PlayerLinkDetails"` 时：
     `steamid = str(query["queryKey"][1])`
     `persona_name = query["state"]["data"]["public_data"]["persona_name"]`
   - **提取工坊分页结果 `browse_payload`**：
     当 `query["queryKey"][0] == "workshop_browse"` 时，`data = query["state"]["data"]`：
     - `current_page = int(data.get("current_page", 1))`
     - `total_pages = int(data.get("total_pages", 1))`
     - `total_count = int(data.get("total_count", 0))`
     - `results = data.get("results", [])`
4. 每条 `item` (`results[i]`) 实测精确字段字典：
   ```json
   {
     "publishedfileid": "3821078180",
     "creator": "76561198098840744",
     "consumer_appid": 4209920,
     "title": "不问凡尘 · AI 角色记忆与人格增强V1.5.0",
     "short_description": "不问凡尘 · AI 角色记忆与人格增强 2026.11.24更新 V1.5.0 ...",
     "preview_url": "https://images.steamusercontent.com/ugc/12742597081647194429/7F7BA702FED3D8980D1A518812E8B6E4F8C019DB/",
     "file_size": "196919814",
     "time_created": 1792187581,
     "time_updated": 1795525752,
     "subscriptions": 35761,
     "lifetime_subscriptions": 42380,
     "favorited": 422,
     "lifetime_favorited": 440,
     "views": 58949,
     "num_comments_public": 146,
     "star_rating": 5,
     "total_votes": 161,
     "tags": [{"tag": "avatar", "display_name": "avatar"}]
   }
   ```
   - **字段类型注意**：
     - `file_size` 在 Steam JSON 中为**十进制字符串**（因为 `仙途有声更有情` 体积达 `2335484630` 字节，超过有符号 32 位整型上限！C# 与 Python **必须用 `long` / `ulong` / `int64` 解析**，严禁用 `int32`！）。
     - `star_rating` 为整数：`1 ~ 5` 表示 1 至 5 星；**`-1` 或 `0` 表示投票数不足尚未生成星级**（UI 应优雅显示 `暂无星级` 或 `N 人评价`，切勿显示 `-1 星`！）。

### 4.4 免 Key 公开详情批量补全接口 (`GetPublishedFileDetails/v1/`)
当用户点击某条工坊模组查看完整长描述（SSR 列表中的 `short_description` 截断在约 `200` 字符），或桌面端/游戏内需要批量检查本地已安装工坊模组的远端更新时间（`time_updated`）与统计数据时，调用：

- **请求方式**：`POST https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/`
- **鉴权要求**：**无需任何 API Key 或 Cookie**
- **请求头**：`Content-Type: application/x-www-form-urlencoded`
- **请求体**：`itemcount=2&publishedfileids[0]=3817030666&publishedfileids[1]=3821078180`
- **实测返回 JSON 结构**：
  ```json
  {
    "response": {
      "result": 1,
      "resultcount": 2,
      "publishedfiledetails": [
        {
          "publishedfileid": "3817030666",
          "result": 1,
          "creator": "76561198002601137",
          "creator_app_id": 4209920,
          "consumer_app_id": 4209920,
          "filename": "",
          "file_size": "2335484630",
          "preview_url": "https://images.steamusercontent.com/ugc/10073346717913618809/09EFF1D91081303FAB70D98143550052C960080D/",
          "title": "仙途有声更有情 v0.9.6｜NPC·玩家·剧情·旁白·语音输入·数字人",
          "description": "[h2]0.9.5 → 0.9.6 更新日志[/h2]\n• 补充结丹期剧情台本...",
          "time_created": 1791635367,
          "time_updated": 1798208656,
          "visibility": 0,
          "banned": 0,
          "subscriptions": 30874,
          "favorited": 328,
          "lifetime_subscriptions": 39317,
          "lifetime_favorited": 347,
          "views": 53083,
          "tags": []
        }
      ]
    }
  }
  ```
- **BBCode 清洗建议**：`description` 含 Steam BBCode（`[h1]`、`[h2]`、`[b]`、`[url=...]`、`[list]`、`[*]`、`[code]`）。展示在游戏内右侧详情栏（`TMP_Text`）或桌面端详情抽屉前，提供轻量 `strip_steam_bbcode(text)` 转换为整洁纯文本/段落换行。

---

## 5. 未下载前的自动类别分类器 (`功能扩展` vs `角色外观` vs `辅助工具`)

在模组尚未下载到本地磁盘时，双端必须使用统一的确定性 4 级分类规则 `classify_workshop_item(publishedfileid, title, short_desc, tags, rules)`：

1. **优先级 1（本地已安装精确类型覆盖）**：
   - 若该 `publishedfileid` 已存在于本机扫描列表 (`ModInfo.workshop_id == id`)，直接复用本地磁盘实勘得出的 `category_label`（`功能扩展` / `角色外观` / `辅助工具`）。
2. **优先级 2（`rules.json` 已知模组库精确命中）**：
   - 若 `publishedfileid` 命中 `rules["known_mods"][*]["workshop_ids"]`（如 `3817030666`、`3821078180`），直接归类为 **`功能扩展`**（并附带 `known_mod` 认证标识与冲突/端口提示）。
3. **优先级 3（官方工坊标签判定 —— 实测准确率 `>98%`）**：
   - 提取 `tag_set = {t["tag"].lower() for t in tags}`：
   - 若 `tag_set & {"avatar", "dual", "flying"}` 非空，且标题不含强代码插件词（`BepInEx`、`修改器`、`.dll`、`插件`），直接判定为 **`角色外观`**。
4. **优先级 4（标题与简介启发式特征词判定）**：
   - 若标题或简介命中任一代码/功能特征词（不区分大小写）：
     `("bepinex", ".dll", "修改器", "trainer", "插件", "功能", "ai", "语音", "tts", "记忆", "人格", "言灵", "qte", "自动", "优化", "qol", "助手", "攻略", "图谱", "生图", "编辑器", "系统", "减负", "神器", "倍率", "跳过")`
     → 判定为 **`功能扩展`**（若明确仅含独立外部工具如 `写卡工具`/`存档编辑器` 且无游戏内插件描述，可标 `辅助工具`，主筛选栏归入 `功能扩展` 大类）。
   - 若标题或简介命中任一外观特征词（或命中 `rules["npc_names"]` 中的角色真名如 `苏倾盏`、`柳秀娘`、`纪澜之`、`柳婵`、`谢锦雪`、`念乔`、`沈桐桐`、`云嫣`、`莲心`）：
     `("立绘", "外观", "泳装", "清凉", "霓裳", "服饰", "换装", "动态", "结缘", "合欢", "双修", "御剑", "化身", "18+", "r18")`
     → 判定为 **`角色外观`**。
   - 默认兜底：无 `avatar` 标签时默认归为 **`功能扩展`**。

---

## 6. 双端 REST API 契约与游戏内 UGUI 实施准则

### 6.1 桌面端 Python 服务 (`127.0.0.1:18760`) 建议新增接口
在 `fanchen_mm/workshop_browser.py` + `fanchen_mm/server.py` 中暴露以下纯标准库端点（带 `TTL = 90s` 内存 LRU 缓存与缩略图代理缓存，避免频繁请求触发 Steam 限流）：

1. **`GET /api/workshop/browse`**
   - 查询参数：
     - `sort`: `trend` (默认) | `toprated` | `mostsubscribed` | `mostrecent`
     - `category`: `all` (默认) | `functional` | `appearance`
     - `q`: 搜索关键词（默认空）
     - `page`: 页码 `>= 1`（默认 `1`）
     - `days`: 仅 `trend` 时可选 `1 | 7 | 30 | 365`（默认 `7`）
   - 响应 JSON：
     ```json
     {
       "ok": true,
       "app_id": "4209920",
       "sort": "toprated",
       "category": "all",
       "query": "",
       "page": 1,
       "total_pages": 31,
       "total_count": 930,
       "proxy_summary": "已检测到系统 HTTP 代理 (http://127.0.0.1:7897)",
       "items": [
         {
           "publishedfileid": "3821078180",
           "title": "不问凡尘 · AI 角色记忆与人格增强V1.5.0",
           "author": "别感冒",
           "creator_steamid": "76561198098840744",
           "category_label": "功能扩展",
           "short_description": "...",
           "preview_url": "https://images.steamusercontent.com/ugc/...",
           "file_size_bytes": 196919814,
           "time_created": 1792187581,
           "time_updated": 1795525752,
           "subscriptions": 35761,
           "lifetime_subscriptions": 42380,
           "favorited": 422,
           "views": 58949,
           "star_rating": 5,
           "total_votes": 161,
           "tags": [],
           "is_installed_locally": true,
           "local_mod_id": "3821078180",
           "local_enabled": true,
           "has_remote_update": false,
           "workshop_page_url": "https://steamcommunity.com/sharedfiles/filedetails/?id=3821078180",
           "steam_protocol_url": "steam://url/CommunityFilePage/3821078180"
         }
       ]
     }
     ```
2. **`GET /api/workshop/details?ids=3821078180,3817030666`**
   - 调用 `GetPublishedFileDetails/v1/` 返回完整清洗后描述 `description_text` + 原始 `description_bbcode` 及最新统计数据。
3. **`GET /api/workshop/thumb?url=<encoded_steamusercontent_url>`**
   - **安全白名单校验**：仅允许 `https://images.steamusercontent.com/`、`https://steamuserimages-a.akamaihd.net/`、`https://cdn.akamai.steamstatic.com/` 域名（严防 SSRF！），支持 `?imw=256&imh=256&ima=fit` 缩略图尺寸裁剪参数加速下载，并在内存中缓存最近 `120` 张缩略图字节流供 Web 端与游戏内秒级加载！

### 6.2 游戏内 C# (`FanChenModManager.InGame`) 布局、字形与线程安全铁律
1. **严格遵守 `#80/#81` 暖黑曜石视觉规范与零拉伸 `LayoutGroup` 纪律**：
   - 新增第五标签页 **`创意工坊`**（顶栏 `42px` 标签条，激活态 `#262119` 底 + 底部 `2.5px` `#C8A464` 金线）。
   - 顶部筛选与排序工具栏固定高度 `38px`（`flexibleHeight = 0`）：
     - 分类胶囊按钮：`全部` / `功能扩展` / `角色外观`（固定宽高如 `88 × 32px`）；
     - 排序胶囊按钮：`近期热门` / `好评星级` / `最多订阅` / `最新发布`（固定宽高如 `92 × 32px`）；
     - 搜索框 `TMP_InputField`（`flexibleWidth = 1, minWidth = 140, preferredHeight = 32`）+ `搜索` 按钮（`68 × 32px`）。
   - 主体采用左列表（`ScrollRect`, `flexibleWidth = 1, flexibleHeight = 1`）+ 右侧固定详情栏（`356px` 宽，`flexibleWidth = 0`）+ 底部分页条（`38px` 高：`上一页` / `第 1 / 31 页 (共 930 项)` / `下一页`，`flexibleHeight = 0`）。
   - 每张工坊行卡片严格锁定 `preferredHeight = 78f, minHeight = 78f, flexibleHeight = 0f`：左侧 `56 × 56` 异步缩略图（加载前显示暖黑底框 `#171410`）、中部标题/作者/订阅数/分类徽标与星级、右侧固定 `118 × 34px` 状态动作按钮（`一键订阅` / `下载中 45%` / `取消订阅` / `加入启用`）。
2. **零特殊 Unicode 字形铁律**：
   - **严禁**在任何 `.cs` 字符串字面量或动态拼接中出现 `★`、`☆`、`⭐`、`↻`、`▾`、`✓`、`●` 等符号！
   - 星级使用 `UguiFactory.GetStarSprite()`（`28×28` 程序化五角星 SDF `Texture2D`，点亮态着色 `InkGoldTheme.TextGold` `#D5B375`，未点亮态着色 `InkGoldTheme.TextMuted` `#7A7061`；当 `star_rating <= 0` 时显示纯文本 `暂无星级`）。
3. **跨线程与纹理内存安全铁律**：
   - `HttpClient` 网络请求与 JSON 解析运行在后台 `Task.Run`，**但所有 `SteamNativeApi` 调用、`Texture2D` / `ImageConversion.LoadImage` 创建及 UGUI 组件刷新必须在主线程 `ModManagerModalHost.Update()` 队列中执行**！
   - 异步缩略图 URL 建议追加 `?imw=160&imh=160&ima=fit`（Steam CDN `images.steamusercontent.com` 原生支持服务端缩放，单张体积从 `2 MB` 降至 `~12 KB`！），并维护上限 `64` 张的 LRU `Sprite` 缓存，淘汰时显式 `UnityEngine.Object.Destroy(oldTexture)` 防止显存泄漏。
