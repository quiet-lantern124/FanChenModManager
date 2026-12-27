using System.Runtime.InteropServices;
using System.Text;

namespace FanChenModManager.InGame.Services;

[Flags]
public enum SteamItemStateFlags : uint
{
    k_EItemStateNone = 0,
    k_EItemStateSubscribed = 1,
    k_EItemStateLegacyItem = 2,
    k_EItemStateInstalled = 4,
    k_EItemStateNeedsUpdate = 8,
    k_EItemStateDownloading = 16,
    k_EItemStateDownloadPending = 32,
    k_EItemStateDisabledLocally = 64,
}

public enum EUGCQuery : int
{
    k_EUGCQuery_RankedByVote = 0,
    k_EUGCQuery_RankedByPublicationDate = 1,
    k_EUGCQuery_AcceptedForGameRankedByAcceptanceDate = 2,
    k_EUGCQuery_RankedByTrend = 3,
    k_EUGCQuery_RankedByVotesUp = 10,
    k_EUGCQuery_RankedByTextSearch = 11,
    k_EUGCQuery_RankedByTotalUniqueSubscriptions = 12,
    k_EUGCQuery_RankedByLastUpdatedDate = 19,
}

public enum EUGCMatchingUGCType : int
{
    k_EUGCMatchingUGCType_Items = 0,
    k_EUGCMatchingUGCType_Items_Mtx = 1,
    k_EUGCMatchingUGCType_Items_ReadyToUse = 2,
    k_EUGCMatchingUGCType_Collections = 3,
    k_EUGCMatchingUGCType_All = -1,
}

public enum EItemStatistic : int
{
    k_EItemStatistic_NumSubscriptions = 0,
    k_EItemStatistic_NumFavorites = 1,
    k_EItemStatistic_NumFollowers = 2,
    k_EItemStatistic_NumUniqueSubscriptions = 3,
    k_EItemStatistic_NumUniqueFavorites = 4,
    k_EItemStatistic_NumUniqueWebsiteViews = 6,
    k_EItemStatistic_NumComments = 10,
}

public enum EActivateGameOverlayToWebPageMode : int
{
    k_EActivateGameOverlayToWebPageMode_Default = 0,
    k_EActivateGameOverlayToWebPageMode_Modal = 1,
}

public readonly struct NativeSteamUgcItemRecord
{
    public ulong PublishedFileId { get; init; }
    public int Result { get; init; }
    public string Title { get; init; }
    public string Description { get; init; }
    public ulong CreatorSteamId { get; init; }
    public uint TimeCreated { get; init; }
    public uint TimeUpdated { get; init; }
    public string TagsCommaSeparated { get; init; }
    public long FileSizeBytes { get; init; }
    public uint VotesUp { get; init; }
    public uint VotesDown { get; init; }
    public float Score { get; init; }
    public string PreviewUrl { get; init; }
    public ulong NumSubscriptions { get; init; }
    public ulong NumFavorites { get; init; }
    public ulong NumUniqueSubscriptions { get; init; }
    public ulong NumWebsiteViews { get; init; }
    public ulong NumComments { get; init; }
}

public readonly struct NativeUgcQueryCompletion
{
    public ulong QueryHandle { get; init; }
    public int Result { get; init; }
    public uint NumResultsReturned { get; init; }
    public uint TotalMatchingResults { get; init; }
    public bool CachedData { get; init; }
}

/// <summary>
/// Direct flat C P/Invoke bindings against WorldApart's in-process steam_api64.dll.
/// Uses explicit unmanaged buffers (9784 bytes for details, Win64 Pack=8 callback layouts)
/// and safe DllNotFoundException / EntryPointNotFoundException guards for offline testing.
/// </summary>
public static class SteamNativeApi
{
    private const string DllName = "steam_api64";

    public const uint FanChenAppId = 4209920u;
    public const ulong InvalidQueryHandle = 0xffffffffffffffffUL;
    public const ulong InvalidApiCall = 0UL;
    public const int EResultOK = 1;

    // Win64 Pack=8 verified callback identifiers and struct sizes
    public const int CallbackIdSubscribePublishedFileResult = 1313;
    public const int CallbackSizeSubscribePublishedFileResult = 16;

    public const int CallbackIdUnsubscribePublishedFileResult = 1315;
    public const int CallbackSizeUnsubscribePublishedFileResult = 16;

    public const int CallbackIdSteamUgcQueryCompleted = 3401;
    public const int CallbackSizeSteamUgcQueryCompleted = 288;

    // Exact unmanaged buffer size for SteamUGCDetails_t
    public const int SteamUgcDetailsBufferSize = 9784;

    // Verified Win64 Pack=8 byte offsets for SteamUGCDetails_t (9784 bytes)
    public const int DetailsOffsetPublishedFileId = 0;
    public const int DetailsOffsetResult = 8;
    public const int DetailsOffsetFileType = 12;
    public const int DetailsOffsetTitle = 24;
    public const int DetailsMaxTitleBytes = 129;
    public const int DetailsOffsetDescription = 153;
    public const int DetailsMaxDescriptionBytes = 8000;
    public const int DetailsOffsetSteamIdOwner = 8160;
    public const int DetailsOffsetTimeCreated = 8168;
    public const int DetailsOffsetTimeUpdated = 8172;
    public const int DetailsOffsetTags = 8187;
    public const int DetailsMaxTagsBytes = 1025;
    public const int DetailsOffsetLegacyFileSize = 9492;
    public const int DetailsOffsetVotesUp = 9756;
    public const int DetailsOffsetVotesDown = 9760;
    public const int DetailsOffsetScore = 9764;
    public const int DetailsOffsetTotalFilesSize = 9776;

    private static volatile bool _nativeUnavailable;
    private static volatile bool _friendsV018Missing;
    private static volatile bool _friendsV017Missing;
    private static volatile bool _personaNameExportsMissing;

    // 1. Interface Accessors
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr SteamAPI_SteamUGC_v021();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr SteamAPI_SteamUtils_v010();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr SteamAPI_SteamFriends_v018();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr SteamAPI_SteamFriends_v017();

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

    // 3. Safe In-Game Querying (polled in Update, zero managed callback delegates)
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

    // 4. Update() Polling API (ISteamUtils)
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

    // 5. Steam In-Game Web Overlay & Persona Resolution (ISteamFriends)
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void SteamAPI_ISteamFriends_ActivateGameOverlayToWebPage(
        IntPtr self,
        IntPtr pchURLUtf8,
        int eMode);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr SteamAPI_ISteamFriends_GetFriendPersonaName(
        IntPtr self,
        ulong steamIDFriend);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SteamAPI_ISteamFriends_RequestUserInformation(
        IntPtr self,
        ulong steamIDUser,
        [MarshalAs(UnmanagedType.I1)] bool bRequireNameOnly);

    public static IntPtr AllocUtf8(string? text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length + 1);
        if (bytes.Length > 0)
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
        }
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return ptr;
    }

    public static string ReadUtf8(IntPtr buffer, int offset, int maxBytes)
    {
        if (buffer == IntPtr.Zero || maxBytes <= 0)
        {
            return "";
        }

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

    // ------------------------------------------------------------------
    // Safe Guarded Wrappers (DllNotFoundException / EntryPointNotFoundException safe)
    // ------------------------------------------------------------------

    public static bool TryGetUgcInterface(out IntPtr ugcPtr)
    {
        ugcPtr = IntPtr.Zero;
        if (_nativeUnavailable)
        {
            return false;
        }

        try
        {
            ugcPtr = SteamAPI_SteamUGC_v021();
            return ugcPtr != IntPtr.Zero;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetUtilsInterface(out IntPtr utilsPtr)
    {
        utilsPtr = IntPtr.Zero;
        if (_nativeUnavailable)
        {
            return false;
        }

        try
        {
            utilsPtr = SteamAPI_SteamUtils_v010();
            return utilsPtr != IntPtr.Zero;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves ISteamFriends with automatic version fallback (v018 -> v017) without crashing on SDK minor bumps.
    /// </summary>
    public static bool TryGetFriendsInterface(out IntPtr friendsPtr)
    {
        friendsPtr = IntPtr.Zero;
        if (_nativeUnavailable)
        {
            return false;
        }

        if (!_friendsV018Missing)
        {
            try
            {
                friendsPtr = SteamAPI_SteamFriends_v018();
                if (friendsPtr != IntPtr.Zero)
                {
                    return true;
                }
            }
            catch (DllNotFoundException)
            {
                _nativeUnavailable = true;
                return false;
            }
            catch (BadImageFormatException)
            {
                _nativeUnavailable = true;
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                _friendsV018Missing = true;
            }
            catch
            {
                // Try v017 fallback
            }
        }

        if (!_friendsV017Missing)
        {
            try
            {
                friendsPtr = SteamAPI_SteamFriends_v017();
                if (friendsPtr != IntPtr.Zero)
                {
                    return true;
                }
            }
            catch (DllNotFoundException)
            {
                _nativeUnavailable = true;
                return false;
            }
            catch (BadImageFormatException)
            {
                _nativeUnavailable = true;
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                _friendsV017Missing = true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves a Steam author's display nickname via ISteamFriends_GetFriendPersonaName.
    /// Filters empty strings, "[unknown]", and pure numeric IDs; on miss calls RequestUserInformation(id, true)
    /// so subsequent ticks/refreshes can resolve the cached persona name.
    /// </summary>
    public static bool TryGetPersonaName(ulong steamId64, out string personaName)
    {
        personaName = "";
        if (steamId64 == 0UL || _personaNameExportsMissing || !TryGetFriendsInterface(out IntPtr friendsPtr))
        {
            return false;
        }

        try
        {
            IntPtr namePtr = SteamAPI_ISteamFriends_GetFriendPersonaName(friendsPtr, steamId64);
            string raw = namePtr != IntPtr.Zero ? ReadUtf8(namePtr, 0, 256).Trim() : "";

            if (IsValidPersonaDisplayName(raw))
            {
                personaName = raw;
                return true;
            }

            // Trigger async Steam client persona hydration (name-only, low overhead)
            SteamAPI_ISteamFriends_RequestUserInformation(friendsPtr, steamId64, bRequireNameOnly: true);
            return false;
        }
        catch (DllNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            _personaNameExportsMissing = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsValidPersonaDisplayName(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        string trimmed = candidate!.Trim();
        if (trimmed.Equals("[unknown]", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool allDigits = true;
        for (int i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] < '0' || trimmed[i] > '9')
            {
                allDigits = false;
                break;
            }
        }
        if (allDigits && trimmed.Length >= 8)
        {
            return false;
        }

        return true;
    }

    public static bool IsSteamAvailable()
    {
        return TryGetUgcInterface(out _) && TryGetUtilsInterface(out _);
    }

    public static bool TrySubscribeItem(ulong fileId, out ulong apiCallHandle)
    {
        apiCallHandle = InvalidApiCall;
        if (fileId == 0 || !TryGetUgcInterface(out IntPtr ugcPtr))
        {
            return false;
        }

        try
        {
            apiCallHandle = SteamAPI_ISteamUGC_SubscribeItem(ugcPtr, fileId);
            return apiCallHandle != InvalidApiCall;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryUnsubscribeItem(ulong fileId, out ulong apiCallHandle)
    {
        apiCallHandle = InvalidApiCall;
        if (fileId == 0 || !TryGetUgcInterface(out IntPtr ugcPtr))
        {
            return false;
        }

        try
        {
            apiCallHandle = SteamAPI_ISteamUGC_UnsubscribeItem(ugcPtr, fileId);
            return apiCallHandle != InvalidApiCall;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryDownloadItem(ulong fileId, bool highPriority)
    {
        if (fileId == 0 || !TryGetUgcInterface(out IntPtr ugcPtr))
        {
            return false;
        }

        try
        {
            return SteamAPI_ISteamUGC_DownloadItem(ugcPtr, fileId, highPriority);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetItemState(ulong fileId, out uint stateFlags)
    {
        stateFlags = 0u;
        if (fileId == 0 || !TryGetUgcInterface(out IntPtr ugcPtr))
        {
            return false;
        }

        try
        {
            stateFlags = SteamAPI_ISteamUGC_GetItemState(ugcPtr, fileId);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetItemDownloadInfo(ulong fileId, out ulong downloadedBytes, out ulong totalBytes)
    {
        downloadedBytes = 0UL;
        totalBytes = 0UL;
        if (fileId == 0 || !TryGetUgcInterface(out IntPtr ugcPtr))
        {
            return false;
        }

        try
        {
            return SteamAPI_ISteamUGC_GetItemDownloadInfo(ugcPtr, fileId, out downloadedBytes, out totalBytes);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetItemInstallInfo(ulong fileId, out ulong sizeOnDisk, out string installFolder, out uint timestamp)
    {
        sizeOnDisk = 0UL;
        installFolder = "";
        timestamp = 0u;
        if (fileId == 0 || !TryGetUgcInterface(out IntPtr ugcPtr))
        {
            return false;
        }

        const int folderBufBytes = 2048;
        IntPtr folderBuf = Marshal.AllocHGlobal(folderBufBytes);
        try
        {
            Marshal.WriteByte(folderBuf, 0, 0);
            bool ok = SteamAPI_ISteamUGC_GetItemInstallInfo(
                ugcPtr,
                fileId,
                out sizeOnDisk,
                folderBuf,
                (uint)folderBufBytes,
                out timestamp);
            if (!ok)
            {
                return false;
            }
            installFolder = ReadUtf8(folderBuf, 0, folderBufBytes);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(folderBuf);
        }
    }

    public static bool TryGetSubscribedItems(out ulong[] fileIds, bool includeLocallyDisabled = true)
    {
        fileIds = Array.Empty<ulong>();
        if (!TryGetUgcInterface(out IntPtr ugcPtr))
        {
            return false;
        }

        try
        {
            uint count = SteamAPI_ISteamUGC_GetNumSubscribedItems(ugcPtr, includeLocallyDisabled);
            if (count == 0)
            {
                return true;
            }
            uint cap = Math.Min(count, 4096u);
            var buf = new ulong[cap];
            uint written = SteamAPI_ISteamUGC_GetSubscribedItems(ugcPtr, buf, cap, includeLocallyDisabled);
            if (written < cap)
            {
                Array.Resize(ref buf, (int)written);
            }
            fileIds = buf;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryPollSubscribeOrUnsubscribeCall(
        ulong apiCallHandle,
        int expectedCallbackId,
        out bool completed,
        out int eResult,
        out ulong publishedFileId)
    {
        completed = false;
        eResult = 0;
        publishedFileId = 0UL;

        if (apiCallHandle == InvalidApiCall || !TryGetUtilsInterface(out IntPtr utilsPtr))
        {
            return false;
        }

        try
        {
            if (!SteamAPI_ISteamUtils_IsAPICallCompleted(utilsPtr, apiCallHandle, out bool ioFailed))
            {
                return true;
            }

            completed = true;
            if (ioFailed)
            {
                return false;
            }

            IntPtr buf16 = Marshal.AllocHGlobal(CallbackSizeSubscribePublishedFileResult);
            try
            {
                for (int i = 0; i < CallbackSizeSubscribePublishedFileResult; i++)
                {
                    Marshal.WriteByte(buf16, i, 0);
                }

                bool ok = SteamAPI_ISteamUtils_GetAPICallResult(
                    utilsPtr,
                    apiCallHandle,
                    buf16,
                    CallbackSizeSubscribePublishedFileResult,
                    expectedCallbackId,
                    out bool resultFailed);
                if (!ok || resultFailed)
                {
                    return false;
                }

                eResult = Marshal.ReadInt32(buf16, 0);
                publishedFileId = (ulong)Marshal.ReadInt64(buf16, 8);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buf16);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryStartBrowseQuery(
        EUGCQuery queryType,
        uint page,
        string? searchText,
        uint trendDays,
        string[]? requiredTags,
        string[]? excludedTags,
        out ulong queryHandle,
        out ulong apiCallHandle,
        bool returnLongDescription = false)
    {
        queryHandle = InvalidQueryHandle;
        apiCallHandle = InvalidApiCall;

        if (!TryGetUgcInterface(out IntPtr ugcPtr))
        {
            return false;
        }

        try
        {
            ulong handle = SteamAPI_ISteamUGC_CreateQueryAllUGCRequestPage(
                ugcPtr,
                (int)queryType,
                (int)EUGCMatchingUGCType.k_EUGCMatchingUGCType_Items_ReadyToUse,
                FanChenAppId,
                FanChenAppId,
                Math.Max(1u, page));

            if (handle == InvalidQueryHandle || handle == 0UL)
            {
                return false;
            }

            // Browse list queries default to short descriptions (false) to slash Steam IPC payload size
            SteamAPI_ISteamUGC_SetReturnLongDescription(ugcPtr, handle, returnLongDescription);

            if (queryType == EUGCQuery.k_EUGCQuery_RankedByTrend && trendDays > 0)
            {
                SteamAPI_ISteamUGC_SetRankedByTrendDays(ugcPtr, handle, trendDays);
            }

            if (!string.IsNullOrWhiteSpace(searchText))
            {
                IntPtr searchUtf8 = AllocUtf8(searchText!.Trim());
                try
                {
                    SteamAPI_ISteamUGC_SetSearchText(ugcPtr, handle, searchUtf8);
                }
                finally
                {
                    Marshal.FreeHGlobal(searchUtf8);
                }
            }

            if (requiredTags != null)
            {
                foreach (string tag in requiredTags)
                {
                    if (string.IsNullOrWhiteSpace(tag)) continue;
                    IntPtr tagUtf8 = AllocUtf8(tag);
                    try
                    {
                        SteamAPI_ISteamUGC_AddRequiredTag(ugcPtr, handle, tagUtf8);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(tagUtf8);
                    }
                }
            }

            if (excludedTags != null)
            {
                foreach (string tag in excludedTags)
                {
                    if (string.IsNullOrWhiteSpace(tag)) continue;
                    IntPtr tagUtf8 = AllocUtf8(tag);
                    try
                    {
                        SteamAPI_ISteamUGC_AddExcludedTag(ugcPtr, handle, tagUtf8);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(tagUtf8);
                    }
                }
            }

            ulong call = SteamAPI_ISteamUGC_SendQueryUGCRequest(ugcPtr, handle);
            if (call == InvalidApiCall)
            {
                SteamAPI_ISteamUGC_ReleaseQueryUGCRequest(ugcPtr, handle);
                return false;
            }

            queryHandle = handle;
            apiCallHandle = call;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            if (queryHandle != InvalidQueryHandle && queryHandle != 0UL)
            {
                TryReleaseQueryHandle(queryHandle);
                queryHandle = InvalidQueryHandle;
            }
            return false;
        }
    }

    public static bool TryStartDetailsQuery(ulong[] fileIds, out ulong queryHandle, out ulong apiCallHandle)
    {
        queryHandle = InvalidQueryHandle;
        apiCallHandle = InvalidApiCall;

        if (fileIds == null || fileIds.Length == 0 || !TryGetUgcInterface(out IntPtr ugcPtr))
        {
            return false;
        }

        try
        {
            ulong handle = SteamAPI_ISteamUGC_CreateQueryUGCDetailsRequest(ugcPtr, fileIds, (uint)fileIds.Length);
            if (handle == InvalidQueryHandle || handle == 0UL)
            {
                return false;
            }

            SteamAPI_ISteamUGC_SetReturnLongDescription(ugcPtr, handle, true);
            ulong call = SteamAPI_ISteamUGC_SendQueryUGCRequest(ugcPtr, handle);
            if (call == InvalidApiCall)
            {
                SteamAPI_ISteamUGC_ReleaseQueryUGCRequest(ugcPtr, handle);
                return false;
            }

            queryHandle = handle;
            apiCallHandle = call;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            if (queryHandle != InvalidQueryHandle && queryHandle != 0UL)
            {
                TryReleaseQueryHandle(queryHandle);
                queryHandle = InvalidQueryHandle;
            }
            return false;
        }
    }

    public static bool TryPollUgcQueryCall(
        ulong apiCallHandle,
        out bool completed,
        out NativeUgcQueryCompletion completion)
    {
        completed = false;
        completion = default;

        if (apiCallHandle == InvalidApiCall || !TryGetUtilsInterface(out IntPtr utilsPtr))
        {
            return false;
        }

        try
        {
            if (!SteamAPI_ISteamUtils_IsAPICallCompleted(utilsPtr, apiCallHandle, out bool ioFailed))
            {
                return true;
            }

            completed = true;
            if (ioFailed)
            {
                return false;
            }

            IntPtr buf288 = Marshal.AllocHGlobal(CallbackSizeSteamUgcQueryCompleted);
            try
            {
                for (int i = 0; i < CallbackSizeSteamUgcQueryCompleted; i++)
                {
                    Marshal.WriteByte(buf288, i, 0);
                }

                bool ok = SteamAPI_ISteamUtils_GetAPICallResult(
                    utilsPtr,
                    apiCallHandle,
                    buf288,
                    CallbackSizeSteamUgcQueryCompleted,
                    CallbackIdSteamUgcQueryCompleted,
                    out bool resultFailed);
                if (!ok || resultFailed)
                {
                    return false;
                }

                completion = new NativeUgcQueryCompletion
                {
                    QueryHandle = (ulong)Marshal.ReadInt64(buf288, 0),
                    Result = Marshal.ReadInt32(buf288, 8),
                    NumResultsReturned = (uint)Marshal.ReadInt32(buf288, 12),
                    TotalMatchingResults = (uint)Marshal.ReadInt32(buf288, 16),
                    CachedData = Marshal.ReadByte(buf288, 20) != 0,
                };
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buf288);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static List<NativeSteamUgcItemRecord> ExtractQueryRecordsAndRelease(ulong queryHandle, uint count)
    {
        var results = new List<NativeSteamUgcItemRecord>();
        if (queryHandle == InvalidQueryHandle || queryHandle == 0UL || !TryGetUgcInterface(out IntPtr ugcPtr))
        {
            return results;
        }

        const int urlBufBytes = 2048;
        IntPtr detailsBuf = Marshal.AllocHGlobal(SteamUgcDetailsBufferSize);
        IntPtr urlBuf = Marshal.AllocHGlobal(urlBufBytes);
        try
        {
            uint safeCount = Math.Min(count, 100u);
            for (uint i = 0; i < safeCount; i++)
            {
                for (int b = 0; b < 32; b++)
                {
                    Marshal.WriteByte(detailsBuf, b, 0);
                }
                Marshal.WriteByte(urlBuf, 0, 0);

                if (!SteamAPI_ISteamUGC_GetQueryUGCResult(ugcPtr, queryHandle, i, detailsBuf))
                {
                    continue;
                }

                ulong fileId = (ulong)Marshal.ReadInt64(detailsBuf, DetailsOffsetPublishedFileId);
                int itemResult = Marshal.ReadInt32(detailsBuf, DetailsOffsetResult);
                if (fileId == 0UL)
                {
                    continue;
                }

                string title = ReadUtf8(detailsBuf, DetailsOffsetTitle, DetailsMaxTitleBytes);
                string desc = ReadUtf8(detailsBuf, DetailsOffsetDescription, DetailsMaxDescriptionBytes);
                ulong owner = (ulong)Marshal.ReadInt64(detailsBuf, DetailsOffsetSteamIdOwner);
                uint created = (uint)Marshal.ReadInt32(detailsBuf, DetailsOffsetTimeCreated);
                uint updated = (uint)Marshal.ReadInt32(detailsBuf, DetailsOffsetTimeUpdated);
                string tagsCsv = ReadUtf8(detailsBuf, DetailsOffsetTags, DetailsMaxTagsBytes);
                int legacySize = Marshal.ReadInt32(detailsBuf, DetailsOffsetLegacyFileSize);
                uint votesUp = (uint)Marshal.ReadInt32(detailsBuf, DetailsOffsetVotesUp);
                uint votesDown = (uint)Marshal.ReadInt32(detailsBuf, DetailsOffsetVotesDown);
                float score = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(detailsBuf, DetailsOffsetScore));
                ulong totalSizeU64 = (ulong)Marshal.ReadInt64(detailsBuf, DetailsOffsetTotalFilesSize);

                long resolvedSize = totalSizeU64 > 0UL && totalSizeU64 <= (ulong)long.MaxValue
                    ? (long)totalSizeU64
                    : Math.Max(0L, (long)legacySize);

                string previewUrl = "";
                if (SteamAPI_ISteamUGC_GetQueryUGCPreviewURL(ugcPtr, queryHandle, i, urlBuf, (uint)urlBufBytes))
                {
                    previewUrl = ReadUtf8(urlBuf, 0, urlBufBytes);
                }

                SteamAPI_ISteamUGC_GetQueryUGCStatistic(ugcPtr, queryHandle, i, (int)EItemStatistic.k_EItemStatistic_NumSubscriptions, out ulong subs);
                SteamAPI_ISteamUGC_GetQueryUGCStatistic(ugcPtr, queryHandle, i, (int)EItemStatistic.k_EItemStatistic_NumFavorites, out ulong favs);
                SteamAPI_ISteamUGC_GetQueryUGCStatistic(ugcPtr, queryHandle, i, (int)EItemStatistic.k_EItemStatistic_NumUniqueSubscriptions, out ulong uniqueSubs);
                SteamAPI_ISteamUGC_GetQueryUGCStatistic(ugcPtr, queryHandle, i, (int)EItemStatistic.k_EItemStatistic_NumUniqueWebsiteViews, out ulong views);
                SteamAPI_ISteamUGC_GetQueryUGCStatistic(ugcPtr, queryHandle, i, (int)EItemStatistic.k_EItemStatistic_NumComments, out ulong comments);

                results.Add(new NativeSteamUgcItemRecord
                {
                    PublishedFileId = fileId,
                    Result = itemResult,
                    Title = title,
                    Description = desc,
                    CreatorSteamId = owner,
                    TimeCreated = created,
                    TimeUpdated = updated,
                    TagsCommaSeparated = tagsCsv,
                    FileSizeBytes = resolvedSize,
                    VotesUp = votesUp,
                    VotesDown = votesDown,
                    Score = score,
                    PreviewUrl = previewUrl,
                    NumSubscriptions = subs,
                    NumFavorites = favs,
                    NumUniqueSubscriptions = uniqueSubs,
                    NumWebsiteViews = views,
                    NumComments = comments,
                });
            }
        }
        catch
        {
            // Return any items safely extracted so far
        }
        finally
        {
            Marshal.FreeHGlobal(urlBuf);
            Marshal.FreeHGlobal(detailsBuf);
            TryReleaseQueryHandle(queryHandle);
        }

        return results;
    }

    public static void TryReleaseQueryHandle(ulong queryHandle)
    {
        if (queryHandle == InvalidQueryHandle || queryHandle == 0UL || !TryGetUgcInterface(out IntPtr ugcPtr))
        {
            return;
        }
        try
        {
            SteamAPI_ISteamUGC_ReleaseQueryUGCRequest(ugcPtr, queryHandle);
        }
        catch
        {
            // Ignore cleanup failure
        }
    }

    public static bool TryOpenOverlayWebPage(string httpsUrl)
    {
        if (string.IsNullOrWhiteSpace(httpsUrl))
        {
            return false;
        }
        if (!TryGetUtilsInterface(out IntPtr utilsPtr) || !TryGetFriendsInterface(out IntPtr friendsPtr))
        {
            return false;
        }

        try
        {
            if (!SteamAPI_ISteamUtils_IsOverlayEnabled(utilsPtr))
            {
                return false;
            }

            IntPtr urlUtf8 = AllocUtf8(httpsUrl.Trim());
            try
            {
                SteamAPI_ISteamFriends_ActivateGameOverlayToWebPage(
                    friendsPtr,
                    urlUtf8,
                    (int)EActivateGameOverlayToWebPageMode.k_EActivateGameOverlayToWebPageMode_Default);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(urlUtf8);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _nativeUnavailable = true;
            return false;
        }
        catch
        {
            return false;
        }
    }
}
