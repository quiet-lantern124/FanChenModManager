using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FanChenModManager.Shared;

public sealed class WorkshopSelfUpdateResult
{
    public bool Checked { get; set; }
    public bool Updated { get; set; }
    public string PreviousVersion { get; set; } = "";
    public string NewVersion { get; set; } = "";
    public string? SourceDirectory { get; set; }
    public List<string> UpdatedFiles { get; } = new();
    public string Message { get; set; } = "";
}

/// <summary>
/// Seamless Steam Workshop self-updater for FanChenModManager.
/// Runs safely during BepInEx Preloader boot (before Chainloader loads plugins/FanChenModManager.InGame.dll)
/// and during out-of-process StandaloneFullDeployer / FanChenRestartHelper runs.
/// </summary>
public static class WorkshopSelfAutoUpdater
{
    public const string SelfMarkerFileName = "fanchen_manager_self.json";
    public const string InstalledVersionFileName = "installed_self_version.txt";
    public const string PendingPatcherUpgradeFileName = "pending_patcher_upgrade.txt";
    public const string DefaultInitialSelfVersion = "1.0.0";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Regex LeadingNumericVersionRegex = new(@"^\s*[vV]?(\d+(?:\.\d+){0,3})(.*)$", RegexOptions.Compiled);

    private static readonly string[] ForbiddenHelperPrefixes =
    {
        "bepinex.", "unityengine.", "unity.", "il2cpp", "0harmony", "semanticversioning", "mono.cecil",
    };

    public static bool IsManagerSelfPackageDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }
        try
        {
            return File.Exists(Path.Combine(directoryPath!, SelfMarkerFileName));
        }
        catch
        {
            return false;
        }
    }

    public static string GetInstalledSelfVersionFilePath(string gameDir)
    {
        return Path.Combine(gameDir, "BepInEx", "cache", "FanChenModManager", InstalledVersionFileName);
    }

    public static string GetPendingPatcherUpgradeFilePath(string gameDir)
    {
        return Path.Combine(gameDir, "BepInEx", "cache", "FanChenModManager", PendingPatcherUpgradeFileName);
    }

    public static string ReadPendingPatcherUpgradeVersion(string? gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir))
        {
            return "";
        }
        try
        {
            string path = GetPendingPatcherUpgradeFilePath(gameDir!);
            if (!File.Exists(path))
            {
                return "";
            }
            return StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(path)).Trim();
        }
        catch
        {
            return "";
        }
    }

    public static void WritePendingPatcherUpgradeVersion(string? gameDir, string version)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || string.IsNullOrWhiteSpace(version))
        {
            return;
        }
        try
        {
            string path = GetPendingPatcherUpgradeFilePath(gameDir!);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, version.Trim() + "\n", Utf8NoBom);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Never fail caller due to pending patcher marker write
        }
    }

    public static void ClearPendingPatcherUpgradeVersion(string? gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir))
        {
            return;
        }
        try
        {
            string path = GetPendingPatcherUpgradeFilePath(gameDir!);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort cleanup
        }
    }

    public static string ReadInstalledSelfVersion(string? gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir))
        {
            return "";
        }
        try
        {
            string path = GetInstalledSelfVersionFilePath(gameDir!);
            if (!File.Exists(path))
            {
                return "";
            }
            return StandaloneJsonHelper.DecodeTextBytes(File.ReadAllBytes(path)).Trim();
        }
        catch
        {
            return "";
        }
    }

    public static void WriteInstalledSelfVersion(string? gameDir, string version)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || string.IsNullOrWhiteSpace(version))
        {
            return;
        }
        try
        {
            string path = GetInstalledSelfVersionFilePath(gameDir!);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, version.Trim() + "\n", Utf8NoBom);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Never fail caller due to version stamp write
        }
    }

    public static int CompareVersions(string? versionA, string? versionB)
    {
        string a = (versionA ?? "").Trim();
        string b = (versionB ?? "").Trim();
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        if (string.IsNullOrEmpty(a))
        {
            return -1;
        }
        if (string.IsNullOrEmpty(b))
        {
            return 1;
        }

        bool okA = TryParseNormalizedVersion(a, out Version normA, out string suffixA);
        bool okB = TryParseNormalizedVersion(b, out Version normB, out string suffixB);

        if (okA && okB)
        {
            int cmp = normA.CompareTo(normB);
            if (cmp != 0)
            {
                return cmp;
            }
            return string.Compare(suffixA, suffixB, StringComparison.OrdinalIgnoreCase);
        }

        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    public static WorkshopSelfUpdateResult TryAutoUpdateFromWorkshop(
        StandalonePaths paths,
        bool isInProcessPreloader = false,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null)
    {
        if (paths == null)
        {
            return new WorkshopSelfUpdateResult();
        }
        paths.FillFallbacks();
        return TryAutoUpdateFromWorkshopCore(
            paths: paths,
            isInProcessPreloader: isInProcessPreloader,
            logInfo: logInfo,
            logWarn: logWarn);
    }

    public static WorkshopSelfUpdateResult TryAutoUpdateFromWorkshop(
        string? gameDir,
        string? workshopDir = null,
        string? bridgeJsonPath = null,
        bool isInProcessPreloader = false,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null)
    {
        try
        {
            StandalonePaths paths = !string.IsNullOrWhiteSpace(bridgeJsonPath) && File.Exists(bridgeJsonPath)
                ? StandalonePaths.FromBridgeFile(bridgeJsonPath!)
                : StandalonePaths.FromGameRoot(gameDir, workshopDir: workshopDir);

            if (!string.IsNullOrWhiteSpace(gameDir))
            {
                paths.GameDir = gameDir;
            }
            if (!string.IsNullOrWhiteSpace(workshopDir))
            {
                paths.WorkshopDir = workshopDir;
            }
            paths.FillFallbacks();

            return TryAutoUpdateFromWorkshopCore(
                paths: paths,
                isInProcessPreloader: isInProcessPreloader,
                logInfo: logInfo,
                logWarn: logWarn);
        }
        catch (Exception ex)
        {
            logWarn?.Invoke($"Workshop self-update check skipped safely: {ex.Message}");
            return new WorkshopSelfUpdateResult
            {
                Checked = false,
                Updated = false,
                Message = ex.Message,
            };
        }
    }

    private static WorkshopSelfUpdateResult TryAutoUpdateFromWorkshopCore(
        StandalonePaths paths,
        bool isInProcessPreloader,
        Action<string>? logInfo,
        Action<string>? logWarn)
    {
        var result = new WorkshopSelfUpdateResult();

        try
        {
            string? gameDir = paths.GameDir;
            string? workshopDir = paths.WorkshopDir;

            if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir) ||
                string.IsNullOrWhiteSpace(workshopDir) || !Directory.Exists(workshopDir))
            {
                return result;
            }

            // Respect user's explicit toggle if they disabled the In-Game UI
            JsonObject? stateObj = StandaloneJsonHelper.TryParseJsonObjectFile(paths.EffectiveStatePath);
            if (stateObj != null && !StandaloneJsonHelper.GetBool(stateObj, "enable_ingame_ui", true))
            {
                result.Checked = true;
                result.Message = "In-Game UI is disabled in manager_state.json.";
                return result;
            }

            (string? bestPkgDir, string? bestPrebuiltDir, string bestVersion) = FindNewestWorkshopSelfPackage(workshopDir!);
            result.Checked = true;

            if (string.IsNullOrWhiteSpace(bestPkgDir) ||
                string.IsNullOrWhiteSpace(bestPrebuiltDir) ||
                string.IsNullOrWhiteSpace(bestVersion))
            {
                return result;
            }

            string installedVersion = ReadInstalledSelfVersion(gameDir);
            result.PreviousVersion = installedVersion;
            result.SourceDirectory = bestPkgDir;

            string srcInGame = Path.Combine(bestPrebuiltDir!, "plugins", "FanChenModManager.InGame", "FanChenModManager.InGame.dll");
            string srcPatcher = Path.Combine(bestPrebuiltDir!, "patchers", "FanChenModManager.Patcher", "FanChenModManager.Patcher.dll");
            string srcHelperDir = Path.Combine(bestPrebuiltDir!, "helper");
            string srcRules = Path.Combine(bestPkgDir!, "rules", "rules.json");

            string dstInGame = Path.Combine(gameDir!, "BepInEx", "plugins", "FanChenModManager.InGame", "FanChenModManager.InGame.dll");
            string dstPatcher = Path.Combine(gameDir!, "BepInEx", "patchers", "FanChenModManager.Patcher", "FanChenModManager.Patcher.dll");
            string dstHelperDir = Path.Combine(gameDir!, "BepInEx", "cache", "FanChenRestartHelper");
            string dstRules = Path.Combine(gameDir!, "BepInEx", "cache", "FanChenModManager", "rules.json");

            // Guardrail: NEVER resurrect FanChenModManager.InGame.dll when the user manually removed/uninstalled it!
            // Even if a leftover Patcher triggers TryAutoUpdateFromWorkshop on boot, missing dstInGame must skip cleanly.
            if (!File.Exists(dstInGame))
            {
                string skipMsg = "Skipped Workshop self-auto-update because FanChenModManager.InGame.dll is not installed (respecting manual uninstall).";
                logInfo?.Invoke(skipMsg);
                result.Message = skipMsg;
                return result;
            }

            int cmp;
            if (string.IsNullOrWhiteSpace(installedVersion))
            {
                cmp = CompareVersions(bestVersion, DefaultInitialSelfVersion);
            }
            else
            {
                cmp = CompareVersions(bestVersion, installedVersion);
            }

            if (cmp < 0)
            {
                result.Message = $"Installed version '{installedVersion}' is newer than Workshop version '{bestVersion}'.";
                return result;
            }

            string pendingPatcherVer = ReadPendingPatcherUpgradeVersion(gameDir);
            bool pendingPatcherMatches = !string.IsNullOrWhiteSpace(pendingPatcherVer) &&
                                         CompareVersions(pendingPatcherVer, bestVersion) == 0;

            if (cmp == 0)
            {
                bool patcherNeedsSync =
                    !isInProcessPreloader &&
                    File.Exists(srcPatcher) &&
                    (pendingPatcherMatches
                        ? !FilesEqualBySizeAndSha256(srcPatcher, dstPatcher)
                        : ShouldUpdateFileForSameVersion(srcPatcher, dstPatcher));

                bool anyEligibleUpdate =
                    ShouldUpdateFileForSameVersion(srcInGame, dstInGame, allowCreateIfMissing: false) ||
                    ShouldUpdateFileForSameVersion(srcRules, dstRules) ||
                    patcherNeedsSync ||
                    HasEligibleHelperUpdateForSameVersion(srcHelperDir, dstHelperDir);

                if (!anyEligibleUpdate)
                {
                    if (!isInProcessPreloader && pendingPatcherMatches)
                    {
                        ClearPendingPatcherUpgradeVersion(gameDir);
                    }
                    result.NewVersion = bestVersion;
                    result.Message = $"Already up to date at version {bestVersion}.";
                    return result;
                }
            }

            // 1. Update FanChenModManager.InGame.dll ONLY when dstInGame already exists (never resurrect deleted plugin!)
            bool shouldUpdateInGame = File.Exists(dstInGame) && (cmp > 0
                ? (File.Exists(srcInGame) && !FilesEqualBySizeAndSha256(srcInGame, dstInGame))
                : ShouldUpdateFileForSameVersion(srcInGame, dstInGame, allowCreateIfMissing: false));
            if (shouldUpdateInGame && TryCopyFileSafely(srcInGame, dstInGame, logWarn))
            {
                result.UpdatedFiles.Add("FanChenModManager.InGame.dll");
                RemoveDisabledTwinsSafely(dstInGame);
            }

            // 2. Update FanChenRestartHelper.* in BepInEx/cache/FanChenRestartHelper/
            if (Directory.Exists(srcHelperDir))
            {
                try
                {
                    Directory.CreateDirectory(dstHelperDir);
                    foreach (string item in Directory.GetFiles(srcHelperDir))
                    {
                        string fname = Path.GetFileName(item);
                        if (ForbiddenHelperPrefixes.Any(fp => fname.StartsWith(fp, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }
                        string dstItem = Path.Combine(dstHelperDir, fname);
                        bool shouldUpdateItem = cmp > 0
                            ? !FilesEqualBySizeAndSha256(item, dstItem)
                            : ShouldUpdateFileForSameVersion(item, dstItem);
                        if (shouldUpdateItem && TryCopyFileSafely(item, dstItem, logWarn))
                        {
                            result.UpdatedFiles.Add($"helper/{fname}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    logWarn?.Invoke($"Workshop self-update skipped helper sync: {ex.Message}");
                }
            }

            // 3. Update cached rules.json in BepInEx/cache/FanChenModManager/rules.json
            bool shouldUpdateRules = cmp > 0
                ? (File.Exists(srcRules) && !FilesEqualBySizeAndSha256(srcRules, dstRules))
                : ShouldUpdateFileForSameVersion(srcRules, dstRules);
            if (shouldUpdateRules && TryCopyFileSafely(srcRules, dstRules, logWarn))
            {
                result.UpdatedFiles.Add("rules.json");
            }

            // 4. Update FanChenModManager.Patcher.dll when out-of-process (not locked by Preloader itself),
            //    or record pending_patcher_upgrade.txt during in-process Preloader version upgrades.
            if (isInProcessPreloader)
            {
                if (cmp > 0)
                {
                    WritePendingPatcherUpgradeVersion(gameDir, bestVersion);
                }
            }
            else if (File.Exists(srcPatcher))
            {
                bool shouldUpdatePatcher = (cmp > 0 || pendingPatcherMatches)
                    ? !FilesEqualBySizeAndSha256(srcPatcher, dstPatcher)
                    : ShouldUpdateFileForSameVersion(srcPatcher, dstPatcher);

                if (shouldUpdatePatcher)
                {
                    if (TryCopyFileSafely(srcPatcher, dstPatcher, logWarn))
                    {
                        result.UpdatedFiles.Add("FanChenModManager.Patcher.dll");
                        ClearPendingPatcherUpgradeVersion(gameDir);
                    }
                }
                else if (cmp > 0 || pendingPatcherMatches)
                {
                    ClearPendingPatcherUpgradeVersion(gameDir);
                }
            }

            if (result.UpdatedFiles.Count > 0 || cmp > 0)
            {
                WriteInstalledSelfVersion(gameDir, bestVersion);
                result.Updated = result.UpdatedFiles.Count > 0;
                result.NewVersion = bestVersion;
                result.Message = $"Workshop self-auto-update synced v{bestVersion} ({result.UpdatedFiles.Count} file(s) updated).";
                if (result.Updated)
                {
                    logInfo?.Invoke(result.Message);
                }
            }
        }
        catch (Exception ex)
        {
            logWarn?.Invoke($"Workshop self-auto-update encountered non-fatal error: {ex.Message}");
            result.Message = ex.Message;
        }

        return result;
    }

    private static (string? BestPkgDir, string? BestPrebuiltDir, string BestVersion) FindNewestWorkshopSelfPackage(string workshopDir)
    {
        string? bestDir = null;
        string? bestPrebuilt = null;
        string bestVer = "";

        string[] subDirs;
        try
        {
            subDirs = Directory.GetDirectories(workshopDir);
        }
        catch
        {
            return (null, null, "");
        }

        foreach (string subDir in subDirs)
        {
            string markerPath = Path.Combine(subDir, SelfMarkerFileName);
            if (!File.Exists(markerPath))
            {
                continue;
            }

            JsonObject? marker = StandaloneJsonHelper.TryParseJsonObjectFile(markerPath);
            if (marker == null)
            {
                continue;
            }

            bool isSelf = StandaloneJsonHelper.GetBool(marker, "self_package", false) ||
                          string.Equals(StandaloneJsonHelper.GetString(marker, "app"), "FanChenModManager", StringComparison.OrdinalIgnoreCase);
            string ver = (StandaloneJsonHelper.GetString(marker, "version") ?? "").Trim();
            if (!isSelf && string.IsNullOrEmpty(ver))
            {
                continue;
            }
            if (string.IsNullOrEmpty(ver))
            {
                ver = DefaultInitialSelfVersion;
            }

            string? prebuiltCand = ResolvePackagePrebuiltDir(subDir);
            if (prebuiltCand == null)
            {
                continue;
            }

            if (bestDir == null || CompareVersions(ver, bestVer) > 0)
            {
                bestDir = subDir;
                bestPrebuilt = prebuiltCand;
                bestVer = ver;
            }
        }

        return (bestDir, bestPrebuilt, bestVer);
    }

    private static string? ResolvePackagePrebuiltDir(string pkgDir)
    {
        foreach (string cand in new[]
        {
            Path.Combine(pkgDir, "fanchen_mm", "prebuilt"),
            Path.Combine(pkgDir, "prebuilt"),
        })
        {
            if (File.Exists(Path.Combine(cand, "plugins", "FanChenModManager.InGame", "FanChenModManager.InGame.dll")))
            {
                return cand;
            }
        }
        return null;
    }

    private static bool ShouldUpdateFileForSameVersion(string srcPath, string dstPath, bool allowCreateIfMissing = true)
    {
        if (!File.Exists(srcPath))
        {
            return false;
        }
        if (!File.Exists(dstPath))
        {
            return allowCreateIfMissing;
        }
        try
        {
            DateTime srcMtime = File.GetLastWriteTimeUtc(srcPath);
            DateTime dstMtime = File.GetLastWriteTimeUtc(dstPath);
            if (srcMtime <= dstMtime.AddSeconds(2))
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
        return !FilesEqualBySizeAndSha256(srcPath, dstPath);
    }

    private static bool HasEligibleHelperUpdateForSameVersion(string srcHelperDir, string dstHelperDir)
    {
        if (!Directory.Exists(srcHelperDir))
        {
            return false;
        }
        try
        {
            foreach (string srcFile in Directory.GetFiles(srcHelperDir))
            {
                string fname = Path.GetFileName(srcFile);
                if (ForbiddenHelperPrefixes.Any(fp => fname.StartsWith(fp, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                string dstFile = Path.Combine(dstHelperDir, fname);
                if (ShouldUpdateFileForSameVersion(srcFile, dstFile))
                {
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }
        return false;
    }

    private static bool FilesEqualBySizeAndSha256(string pathA, string pathB)
    {
        if (!File.Exists(pathA) || !File.Exists(pathB))
        {
            return false;
        }
        try
        {
            var fiA = new FileInfo(pathA);
            var fiB = new FileInfo(pathB);
            if (fiA.Length != fiB.Length)
            {
                return false;
            }
            if (string.Equals(fiA.FullName, fiB.FullName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            using var sha = SHA256.Create();
            using var fsA = new FileStream(pathA, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var fsB = new FileStream(pathB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] hashA = sha.ComputeHash(fsA);
            byte[] hashB = sha.ComputeHash(fsB);
            return hashA.AsSpan().SequenceEqual(hashB);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryCopyFileSafely(string srcPath, string dstPath, Action<string>? logWarn)
    {
        try
        {
            if (string.Equals(Path.GetFullPath(srcPath), Path.GetFullPath(dstPath), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            string? dir = Path.GetDirectoryName(dstPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.Copy(srcPath, dstPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            logWarn?.Invoke($"Skipped updating '{Path.GetFileName(dstPath)}': {ex.Message}");
            return false;
        }
    }

    private static void RemoveDisabledTwinsSafely(string activeDllPath)
    {
        foreach (string suffix in new[] { ".disabled", ".off" })
        {
            string twin = activeDllPath + suffix;
            if (File.Exists(twin))
            {
                try
                {
                    File.Delete(twin);
                }
                catch
                {
                    // Best effort cleanup
                }
            }
        }
    }

    private static bool TryParseNormalizedVersion(string raw, out Version normalized, out string suffix)
    {
        normalized = new Version(0, 0, 0, 0);
        suffix = "";

        Match m = LeadingNumericVersionRegex.Match(raw);
        if (!m.Success)
        {
            return false;
        }

        string numPart = m.Groups[1].Value;
        suffix = m.Groups[2].Value.Trim();
        if (!numPart.Contains('.'))
        {
            numPart += ".0";
        }

        if (!Version.TryParse(numPart, out Version? parsed) || parsed == null)
        {
            return false;
        }

        normalized = new Version(
            Math.Max(0, parsed.Major),
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
        return true;
    }
}
