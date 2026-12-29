using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using FanChenModManager.Shared;

namespace FanChenModManager.RestartHelper;

internal static class Program
{
    private const string DefaultSteamAppId = "4209920";
    private const int WaitExitTimeoutMs = 30_000;
    private const int PythonTimeoutMs = 120_000;

    public static int Main(string[] args)
    {
        StandaloneJsonHelper.EnsureCodePagesRegistered();

        int waitPid = 0;
        string? bridgePath = null;
        string? explicitGameDir = null;
        string? relaunchAppId = null;
        string? restoreBackupTarget = null;
        string? explicitAppDataDir = null;
        string? explicitDataDir = null;
        bool noRelaunch = false;
        bool explicitRelaunch = false;
        bool forceCsharpDeploy = false;
        bool rescueVanilla = false;
        bool uninstallSelf = false;
        bool cleanupCfg = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--wait-pid":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out int parsedPid))
                    {
                        waitPid = parsedPid;
                    }
                    break;
                case "--bridge":
                    if (i + 1 < args.Length)
                    {
                        bridgePath = args[++i];
                    }
                    break;
                case "--game-dir":
                    if (i + 1 < args.Length)
                    {
                        explicitGameDir = args[++i];
                    }
                    break;
                case "--restore-backup":
                    if (i + 1 < args.Length)
                    {
                        restoreBackupTarget = args[++i];
                    }
                    break;
                case "--appdata-dir":
                    if (i + 1 < args.Length)
                    {
                        explicitAppDataDir = args[++i];
                    }
                    break;
                case "--data-dir":
                    if (i + 1 < args.Length)
                    {
                        explicitDataDir = args[++i];
                    }
                    break;
                case "--relaunch-appid":
                    if (i + 1 < args.Length)
                    {
                        relaunchAppId = args[++i];
                    }
                    break;
                case "--no-relaunch":
                    noRelaunch = true;
                    break;
                case "--relaunch":
                    explicitRelaunch = true;
                    break;
                case "--force-csharp-deploy":
                    forceCsharpDeploy = true;
                    break;
                case "--rescue-vanilla":
                    rescueVanilla = true;
                    break;
                case "--uninstall-self":
                    uninstallSelf = true;
                    break;
                case "--cleanup-cfg":
                    cleanupCfg = true;
                    break;
            }
        }

        var logLines = new List<string>();
        void Log(string message)
        {
            string line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
            logLines.Add(line);
        }

        // Dedicated Safe Self-Uninstall Mode: --uninstall-self --game-dir "<dir>" [--wait-pid <pid>] [--cleanup-cfg] [--relaunch]
        if (uninstallSelf)
        {
            return RunSelfUninstallMode(
                explicitGameDir: explicitGameDir,
                bridgePath: bridgePath,
                explicitAppDataDir: explicitAppDataDir,
                waitPid: waitPid,
                cleanupCfg: cleanupCfg,
                relaunch: explicitRelaunch && !noRelaunch,
                relaunchAppId: relaunchAppId ?? DefaultSteamAppId,
                log: Log,
                logLines: logLines);
        }

        StandalonePaths? standalonePaths = ResolveStandalonePaths(
            bridgePath,
            restoreBackupTarget,
            explicitAppDataDir,
            explicitDataDir,
            Log);

        if (standalonePaths == null)
        {
            FlushLog(null, bridgePath, logLines);
            return 1;
        }

        string? fullBridgePath = !string.IsNullOrWhiteSpace(bridgePath) && File.Exists(bridgePath)
            ? Path.GetFullPath(bridgePath)
            : standalonePaths.BridgeFilePath;
        string? gameDir = standalonePaths.GameDir;
        string? restartHelperDir = standalonePaths.RestartHelperDir;
        string effectiveAppId = !string.IsNullOrWhiteSpace(relaunchAppId)
            ? relaunchAppId!
            : (string.IsNullOrWhiteSpace(standalonePaths.SteamAppId) ? DefaultSteamAppId : standalonePaths.SteamAppId);

        Log($"FanChenRestartHelper v2.0 started (waitPid={waitPid}, noRelaunch={noRelaunch}, forceCsharp={forceCsharpDeploy}, restoreBackup={restoreBackupTarget ?? "none"}, rescueVanilla={rescueVanilla}, bridge={fullBridgePath ?? "auto"}).");

        // Step 1: Gracefully wait for old game process to exit (NEVER force-kill a saving game!)
        if (waitPid > 0)
        {
            if (!WaitForProcessExitGracefully(waitPid, WaitExitTimeoutMs, Log))
            {
                Log($"ABORT: Process PID {waitPid} did not exit within {WaitExitTimeoutMs}ms. Aborting without modifying files.");
                FlushLog(restartHelperDir, fullBridgePath, logLines);
                return 2;
            }
        }

        // Step 2: Verify target game DLL handles are completely unlocked by Windows kernel
        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
        {
            WaitForDllHandlesReleased(gameDir!, Log);
        }

        // Step 3: Optional Save Backup Restoration (runs right after WorldApart.exe exits and before deploy/relaunch!)
        if (!string.IsNullOrWhiteSpace(restoreBackupTarget))
        {
            Log($"Restoring save backup snapshot '{restoreBackupTarget}'...");
            StandaloneBackupResult restoreRes = StandaloneSaveAndAiService.RestoreBackup(
                standalonePaths,
                restoreBackupTarget!,
                createSafetySnapshot: true,
                requireGameClosed: false);

            Log($"Backup restore finished: Ok={restoreRes.Ok}, RestoredFiles={restoreRes.RestoredFiles}, SafetyBackupId={restoreRes.SafetyBackupId ?? "none"}, Message={restoreRes.Message}");
            if (!restoreRes.Ok)
            {
                FlushLog(restartHelperDir, fullBridgePath, logLines);
                return 1;
            }
        }

        // Step 4: Optional 1-click Vanilla Rescue
        if (rescueVanilla && !string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
        {
            Log("Executing native C# RescueToVanilla...");
            StandaloneDeployResult rescueRes = StandaloneFullDeployer.RescueToVanilla(standalonePaths, m => Log($"[Rescue] {m}"));
            StandaloneFullDeployer.ExportInGameCatalog(standalonePaths, syncToGameDir: true);
            Log($"RescueToVanilla result: Success={rescueRes.Success}, Message={rescueRes.Message}");
            if (!rescueRes.Success)
            {
                FlushLog(restartHelperDir, fullBridgePath, logLines);
                return 1;
            }
        }

        // Step 5: Pending Operations & Mod Deployment (Python --apply-pending when configured, or 100% Standalone C# Full Deployer!)
        bool hasGameDir = !string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir);
        bool hasPendingOps = HasUnconsumedPendingOps(standalonePaths.PendingOpsPath, gameDir);

        if (hasGameDir && !rescueVanilla && (hasPendingOps || forceCsharpDeploy || string.IsNullOrWhiteSpace(restoreBackupTarget)))
        {
            bool pythonSucceeded = false;
            if (!forceCsharpDeploy && !string.IsNullOrWhiteSpace(fullBridgePath) && File.Exists(fullBridgePath))
            {
                pythonSucceeded = TryRunPythonApplyPending(
                    standalonePaths.PythonExe,
                    standalonePaths.AppPy,
                    fullBridgePath!,
                    Log);
            }
            else if (forceCsharpDeploy)
            {
                Log("Skipping Python engine because --force-csharp-deploy was specified.");
            }

            bool remainingPending = HasUnconsumedPendingOps(standalonePaths.PendingOpsPath, gameDir);
            if (forceCsharpDeploy || !pythonSucceeded || remainingPending)
            {
                Log($"Executing StandaloneFullDeployer in pure C# (forceCsharp={forceCsharpDeploy}, pythonSucceeded={pythonSucceeded}, remainingPending={remainingPending})...");
                StandaloneDeployResult deployRes = StandaloneFullDeployer.ApplyPendingAndDeploy(
                    standalonePaths,
                    installBepInExIfMissing: true,
                    forceReextract: false,
                    logInfo: m => Log($"[C# FullDeployer] {m}"),
                    logWarn: m => Log($"[C# FullDeployer WARN] {m}"));

                Log($"StandaloneFullDeployer finished: Success={deployRes.Success}, AppliedPending={deployRes.AppliedPendingCount}, Deployed={deployRes.DeployedMods.Count}, Disabled={deployRes.DisabledMods.Count}, OverrideSlots={deployRes.UgcOverrideSlots}, Stripped={deployRes.StrippedBepInExFiles}, Message={deployRes.Message}");
                if (!deployRes.Success)
                {
                    foreach (string err in deployRes.Errors)
                    {
                        Log($"ERROR: {err}");
                    }
                    FlushLog(restartHelperDir, fullBridgePath, logLines);
                    return 1;
                }
            }
        }

        // Step 6: Relaunch game via Steam protocol unless --no-relaunch is specified
        if (!noRelaunch)
        {
            try
            {
                string steamUri = $"steam://rungameid/{effectiveAppId}";
                Log($"Relaunching via {steamUri}");
                Process.Start(new ProcessStartInfo(steamUri)
                {
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                Log($"WARN: Failed to relaunch Steam URI: {ex.Message}");
            }
        }
        else
        {
            Log("Skipping Steam relaunch (--no-relaunch).");
        }

        FlushLog(restartHelperDir, fullBridgePath, logLines);
        return 0;
    }

    private static int RunSelfUninstallMode(
        string? explicitGameDir,
        string? bridgePath,
        string? explicitAppDataDir,
        int waitPid,
        bool cleanupCfg,
        bool relaunch,
        string relaunchAppId,
        Action<string> log,
        List<string> logLines)
    {
        log($"FanChenRestartHelper --uninstall-self started (gameDir={explicitGameDir ?? "auto"}, waitPid={waitPid}, cleanupCfg={cleanupCfg}, relaunch={relaunch}).");

        string? gameDir = explicitGameDir;
        string? appDataDir = explicitAppDataDir;
        if ((string.IsNullOrWhiteSpace(gameDir) || string.IsNullOrWhiteSpace(appDataDir)) &&
            !string.IsNullOrWhiteSpace(bridgePath) && File.Exists(bridgePath))
        {
            try
            {
                StandalonePaths sp = StandalonePaths.FromBridgeFile(bridgePath);
                if (string.IsNullOrWhiteSpace(gameDir)) gameDir = sp.GameDir;
                if (string.IsNullOrWhiteSpace(appDataDir)) appDataDir = sp.AppDataDir;
            }
            catch
            {
                // Continue with explicit arguments
            }
        }

        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            log($"ERROR: Invalid or missing --game-dir for --uninstall-self: '{gameDir ?? ""}'.");
            FlushSelfUninstallLog(logLines);
            return 1;
        }

        string fullGameDir = Path.GetFullPath(gameDir!).TrimEnd('\\', '/');
        if (string.Equals(fullGameDir, Path.GetPathRoot(fullGameDir)?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            log($"ABORT: Refusing to uninstall against drive root '{fullGameDir}'.");
            FlushSelfUninstallLog(logLines);
            return 1;
        }

        if (string.IsNullOrWhiteSpace(appDataDir))
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                string cand = Path.Combine(userProfile, "AppData", "LocalLow", "Nuverse", "WorldApart");
                if (Directory.Exists(cand))
                {
                    appDataDir = cand;
                }
            }
        }

        // Step 1: Wait for explicit PID and any running WorldApart / A1 process from this game dir (max 15s)
        const int uninstallWaitMs = 15_000;
        if (waitPid > 0 && !WaitForProcessExitGracefully(waitPid, uninstallWaitMs, log))
        {
            log($"ABORT: Process PID {waitPid} did not exit within {uninstallWaitMs}ms.");
            FlushSelfUninstallLog(logLines);
            return 2;
        }

        WaitForNamedGameProcessesExit(fullGameDir, uninstallWaitMs, log);

        // Step 2: Poll-verify Patcher/InGame DLL handles are released (up to 15s)
        WaitForUninstallHandlesReleased(fullGameDir, uninstallWaitMs, log);

        // Step 3: Strict reverse-order deletion (Patcher FIRST -> InGame SECOND -> Cache -> Config -> bat -> legacy overrides -> optional cfg)
        // NEVER touches saves (StorageV1), BepInEx baseline, or any third-party mods!
        string bepDir = Path.Combine(fullGameDir, "BepInEx");
        string patchersDir = Path.Combine(bepDir, "patchers");
        string pluginsDir = Path.Combine(bepDir, "plugins");
        string cacheDir = Path.Combine(bepDir, "cache");
        string cfgDir = Path.Combine(bepDir, "config");

        var deletedItems = new List<string>();
        var remainingItems = new List<string>();

        void DeleteDirVerified(string dirPath)
        {
            if (!Directory.Exists(dirPath)) return;
            if (TryDeleteDirectoryWithRetries(dirPath, 3000))
            {
                deletedItems.Add(dirPath);
            }
            else if (Directory.Exists(dirPath))
            {
                remainingItems.Add(dirPath);
            }
        }

        void DeleteFileVerified(string filePath)
        {
            if (!File.Exists(filePath)) return;
            if (TryDeleteFileWithRetries(filePath, 3000))
            {
                deletedItems.Add(filePath);
            }
            else if (File.Exists(filePath))
            {
                remainingItems.Add(filePath);
            }
        }

        void DeletePatternFiles(string parentDir, string pattern)
        {
            if (!Directory.Exists(parentDir)) return;
            try
            {
                foreach (string f in Directory.GetFiles(parentDir, pattern, SearchOption.TopDirectoryOnly))
                {
                    DeleteFileVerified(f);
                }
            }
            catch
            {
                // Best effort
            }
        }

        // 3a. Patcher FIRST (prevents any future Preloader zombie resurrection!)
        DeleteDirVerified(Path.Combine(patchersDir, "FanChenModManager.Patcher"));
        DeletePatternFiles(patchersDir, "FanChenModManager.Patcher.dll*");

        // 3b. InGame plugin SECOND
        DeleteDirVerified(Path.Combine(pluginsDir, "FanChenModManager.InGame"));
        DeletePatternFiles(pluginsDir, "FanChenModManager.InGame.dll*");

        // 3c. Helper & Manager cache folders
        DeleteDirVerified(Path.Combine(cacheDir, "FanChenRestartHelper"));
        DeleteDirVerified(Path.Combine(cacheDir, "FanChenModManager"));
        DeleteDirVerified(Path.Combine(cacheDir, "FanChenModManagerData"));

        // 3d. Bridge/catalog/pending_ops/rules config files & FanChenModManager config subdir
        DeletePatternFiles(cfgDir, "FanChenModManager.*");
        DeleteDirVerified(Path.Combine(cfgDir, "FanChenModManager"));

        // 3e. Standalone uninstaller .bat
        DeleteFileVerified(Path.Combine(bepDir, "卸载凡尘模组盒子.bat"));

        // 3f. AppData manager data & legacy overrides (NEVER touches StorageV1 saves!)
        if (!string.IsNullOrWhiteSpace(appDataDir) && Directory.Exists(appDataDir))
        {
            DeleteDirVerified(Path.Combine(appDataDir!, "FanChenModManagerData"));
            string appModsDir = Path.Combine(appDataDir!, "Mods");
            DeleteDirVerified(Path.Combine(appModsDir, "_fanchen_override"));
            DeleteDirVerified(Path.Combine(appModsDir, "__FanChenMergedOverride"));
        }

        // 3g. Optional user cfg cleanup
        if (cleanupCfg)
        {
            DeleteFileVerified(Path.Combine(cfgDir, "com.fanchen.modmanager.ingame.cfg"));
        }

        log($"Self-uninstall summary: removed={deletedItems.Count}, residual={remainingItems.Count}.");
        foreach (string res in remainingItems)
        {
            log($"RESIDUAL: {res}");
        }

        // Step 4: Optional Steam relaunch
        if (relaunch)
        {
            try
            {
                string steamUri = $"steam://rungameid/{(string.IsNullOrWhiteSpace(relaunchAppId) ? DefaultSteamAppId : relaunchAppId)}";
                log($"Relaunching via {steamUri}");
                Process.Start(new ProcessStartInfo(steamUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                log($"WARN: Failed to relaunch Steam URI: {ex.Message}");
            }
        }

        FlushSelfUninstallLog(logLines);

        // Step 5: Self-clean temp runner folder %TEMP%\FanChenSelfUninstall_* if running from it
        TryScheduleTempSelfCleanup(log);

        return remainingItems.Count == 0 ? 0 : 3;
    }

    private static void WaitForNamedGameProcessesExit(string fullGameDir, int timeoutMs, Action<string> log)
    {
        var sw = Stopwatch.StartNew();
        string normGameDir = fullGameDir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            bool anyRunning = false;
            foreach (string procName in new[] { "WorldApart", "A1" })
            {
                Process[] procs;
                try
                {
                    procs = Process.GetProcessesByName(procName);
                }
                catch
                {
                    continue;
                }
                foreach (Process p in procs)
                {
                    try
                    {
                        if (p.HasExited) continue;
                        string? exePath = null;
                        try { exePath = p.MainModule?.FileName; } catch { }
                        if (string.IsNullOrWhiteSpace(exePath) ||
                            Path.GetFullPath(exePath).StartsWith(normGameDir, StringComparison.OrdinalIgnoreCase))
                        {
                            anyRunning = true;
                        }
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
            if (!anyRunning)
            {
                return;
            }
            Thread.Sleep(250);
        }
        log($"WARN: Timed out waiting {timeoutMs}ms for WorldApart/A1 process exit.");
    }

    private static void WaitForUninstallHandlesReleased(string fullGameDir, int timeoutMs, Action<string> log)
    {
        string[] targets =
        {
            Path.Combine(fullGameDir, "BepInEx", "patchers", "FanChenModManager.Patcher", "FanChenModManager.Patcher.dll"),
            Path.Combine(fullGameDir, "BepInEx", "plugins", "FanChenModManager.InGame", "FanChenModManager.InGame.dll"),
            Path.Combine(fullGameDir, "GameAssembly.dll"),
        };

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            bool allUnlocked = true;
            foreach (string file in targets)
            {
                if (!File.Exists(file)) continue;
                try
                {
                    using FileStream fs = new(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException)
                {
                    allUnlocked = false;
                    break;
                }
                catch (UnauthorizedAccessException)
                {
                    // Read-only attribute or ACL; do not hang
                }
            }
            if (allUnlocked)
            {
                return;
            }
            Thread.Sleep(250);
        }
        log($"WARN: Uninstall DLL handle probe reached {timeoutMs}ms timeout; proceeding cautiously.");
    }

    private static bool TryDeleteFileWithRetries(string filePath, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (!File.Exists(filePath)) return true;
                FileAttributes attrs = File.GetAttributes(filePath);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
                }
                File.Delete(filePath);
                return !File.Exists(filePath);
            }
            catch
            {
                if (sw.ElapsedMilliseconds >= timeoutMs) return !File.Exists(filePath);
                Thread.Sleep(200);
            }
        }
    }

    private static bool TryDeleteDirectoryWithRetries(string dirPath, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (!Directory.Exists(dirPath)) return true;
                foreach (string f in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        FileAttributes attrs = File.GetAttributes(f);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(f, attrs & ~FileAttributes.ReadOnly);
                        }
                    }
                    catch { }
                }
                Directory.Delete(dirPath, recursive: true);
                return !Directory.Exists(dirPath);
            }
            catch
            {
                if (sw.ElapsedMilliseconds >= timeoutMs) return !Directory.Exists(dirPath);
                Thread.Sleep(200);
            }
        }
    }

    private static void TryScheduleTempSelfCleanup(Action<string> log)
    {
        try
        {
            string baseDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\', '/');
            string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            string folderName = Path.GetFileName(baseDir);

            if (baseDir.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) &&
                folderName.StartsWith("FanChenSelfUninstall_", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{baseDir}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
            }
        }
        catch (Exception ex)
        {
            log($"WARN: Could not schedule temp self-cleanup: {ex.Message}");
        }
    }

    private static void FlushSelfUninstallLog(List<string> lines)
    {
        try
        {
            string logPath = Path.Combine(Path.GetTempPath(), "FanChenSelfUninstall.log");
            File.WriteAllLines(logPath, lines, new UTF8Encoding(false));
        }
        catch
        {
            // Never crash on log write
        }
    }

    private static StandalonePaths? ResolveStandalonePaths(
        string? bridgePath,
        string? restoreBackupTarget,
        string? explicitAppDataDir,
        string? explicitDataDir,
        Action<string> log)
    {
        if (!string.IsNullOrWhiteSpace(bridgePath))
        {
            if (!File.Exists(bridgePath))
            {
                log($"ERROR: Specified --bridge file does not exist: '{bridgePath}'");
                return null;
            }
            string fullBridge = Path.GetFullPath(bridgePath);
            if (StandaloneJsonHelper.TryParseJsonObjectFile(fullBridge) == null)
            {
                log($"ERROR: Failed to parse bridge JSON: '{fullBridge}'");
                return null;
            }
            StandalonePaths fromBridge = StandalonePaths.FromBridgeFile(fullBridge);
            if (!string.IsNullOrWhiteSpace(explicitAppDataDir))
            {
                fromBridge.AppDataDir = explicitAppDataDir;
            }
            if (!string.IsNullOrWhiteSpace(explicitDataDir))
            {
                fromBridge.ManagerDataDir = explicitDataDir;
            }
            fromBridge.FillFallbacks();
            return fromBridge;
        }

        // Support standalone --restore-backup <zipPath> invocation even without --bridge
        if (!string.IsNullOrWhiteSpace(restoreBackupTarget))
        {
            var inferred = new StandalonePaths
            {
                AppDataDir = explicitAppDataDir,
                ManagerDataDir = explicitDataDir,
            };

            if (File.Exists(restoreBackupTarget))
            {
                try
                {
                    string fullZip = Path.GetFullPath(restoreBackupTarget);
                    DirectoryInfo? backupsDir = Directory.GetParent(fullZip);
                    if (backupsDir != null && backupsDir.Name.Equals("backups", StringComparison.OrdinalIgnoreCase))
                    {
                        DirectoryInfo? dataDir = backupsDir.Parent;
                        if (dataDir != null)
                        {
                            inferred.ManagerDataDir ??= dataDir.FullName;
                            string cfgJson = Path.Combine(dataDir.FullName, "config.json");
                            JsonObject? cfgObj = StandaloneJsonHelper.TryParseJsonObjectFile(cfgJson);
                            JsonObject? pathsNode = (cfgObj?["paths"] as JsonObject) ?? cfgObj;
                            if (pathsNode != null)
                            {
                                inferred.GameDir ??= StandaloneJsonHelper.GetString(pathsNode, "game_dir");
                                inferred.WorkshopDir ??= StandaloneJsonHelper.GetString(pathsNode, "workshop_dir");
                                inferred.AppDataDir ??= StandaloneJsonHelper.GetString(pathsNode, "appdata_dir");
                            }

                            // Also check sibling workspace AppData layout (e.g. SyntheticWorkspace root/AppData/LocalLow/Nuverse/WorldApart)
                            if (string.IsNullOrWhiteSpace(inferred.AppDataDir) && dataDir.Parent != null)
                            {
                                string siblingAppData = Path.Combine(dataDir.Parent.FullName, "AppData", "LocalLow", "Nuverse", "WorldApart");
                                if (Directory.Exists(siblingAppData))
                                {
                                    inferred.AppDataDir = siblingAppData;
                                }
                            }
                        }
                    }
                }
                catch
                {
                    // Keep explicit/default fallbacks
                }
            }

            inferred.FillFallbacks();
            return inferred;
        }

        log("ERROR: Missing required --bridge <path> (or --restore-backup <zipPath>).");
        return null;
    }

    private static bool WaitForProcessExitGracefully(int pid, int timeoutMs, Action<string> log)
    {
        try
        {
            using Process proc = Process.GetProcessById(pid);
            if (proc.HasExited)
            {
                log($"Process PID {pid} already exited.");
                return true;
            }
            log($"Waiting up to {timeoutMs}ms for PID {pid} to exit naturally...");
            bool exited = proc.WaitForExit(timeoutMs);
            if (exited)
            {
                log($"Process PID {pid} exited cleanly.");
            }
            return exited;
        }
        catch (ArgumentException)
        {
            log($"Process PID {pid} is no longer running.");
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static void WaitForDllHandlesReleased(string gameDir, Action<string> log)
    {
        var probeTargets = new List<string>();
        string gameAssembly = Path.Combine(gameDir, "GameAssembly.dll");
        if (File.Exists(gameAssembly))
        {
            probeTargets.Add(gameAssembly);
        }

        string pluginsDir = Path.Combine(gameDir, "BepInEx", "plugins");
        if (Directory.Exists(pluginsDir))
        {
            foreach (string dll in Directory.EnumerateFiles(pluginsDir, "*.dll", SearchOption.AllDirectories))
            {
                probeTargets.Add(dll);
                if (probeTargets.Count >= 16)
                {
                    break;
                }
            }
        }

        if (probeTargets.Count == 0)
        {
            return;
        }

        for (int attempt = 0; attempt < 15; attempt++)
        {
            bool allUnlocked = true;
            foreach (string file in probeTargets)
            {
                if (!File.Exists(file))
                {
                    continue;
                }
                try
                {
                    FileAttributes attrs = File.GetAttributes(file);
                    FileAccess access = (attrs & FileAttributes.ReadOnly) != 0
                        ? FileAccess.Read
                        : FileAccess.ReadWrite;
                    using FileStream fs = new(file, FileMode.Open, access, FileShare.None);
                }
                catch (IOException)
                {
                    allUnlocked = false;
                    break;
                }
                catch (UnauthorizedAccessException)
                {
                    // Read-only ACL or permission quirk; don't block forever
                }
            }

            if (allUnlocked)
            {
                if (attempt > 0)
                {
                    log($"All probed DLL file locks released after {attempt * 200}ms.");
                }
                return;
            }
            Thread.Sleep(200);
        }

        log("WARN: File lock probe reached max retries (3000ms); proceeding cautiously.");
    }

    private static bool TryRunPythonApplyPending(
        string? pythonExe,
        string? appPy,
        string fullBridgePath,
        Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(pythonExe) || string.IsNullOrWhiteSpace(appPy))
        {
            log("Python path or app.py not configured in bridge.json.");
            return false;
        }

        if (!File.Exists(appPy))
        {
            log($"app.py does not exist at '{appPy}'.");
            return false;
        }

        if (Path.IsPathRooted(pythonExe) && !File.Exists(pythonExe))
        {
            log($"Configured python_exe does not exist at '{pythonExe}'.");
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(appPy)) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add(appPy);
            psi.ArgumentList.Add("--apply-pending");
            psi.ArgumentList.Add("--bridge");
            psi.ArgumentList.Add(fullBridgePath);
            psi.Environment["FANCHEN_BRIDGE_PATH"] = fullBridgePath;
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            log($"Starting Python headless deploy: \"{pythonExe}\" \"{appPy}\" --apply-pending --bridge \"{fullBridgePath}\"");
            using Process? proc = Process.Start(psi);
            if (proc == null)
            {
                log("Failed to start Python process.");
                return false;
            }

            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(PythonTimeoutMs))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort cleanup of timed-out child CLI
                }
                log($"Python --apply-pending timed out after {PythonTimeoutMs}ms.");
                return false;
            }

            string stdout = stdoutTask.GetAwaiter().GetResult().Trim();
            string stderr = stderrTask.GetAwaiter().GetResult().Trim();
            if (!string.IsNullOrEmpty(stdout))
            {
                log($"Python stdout: {stdout}");
            }
            if (!string.IsNullOrEmpty(stderr))
            {
                log($"Python stderr: {stderr}");
            }
            log($"Python --apply-pending exited with code {proc.ExitCode}.");
            return proc.ExitCode == 0;
        }
        catch (Exception ex)
        {
            log($"Python execution threw {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool HasUnconsumedPendingOps(string? pendingOpsPath, string? gameDir)
    {
        if (!string.IsNullOrWhiteSpace(pendingOpsPath) && File.Exists(pendingOpsPath))
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            string localMirror = Path.Combine(gameDir, "BepInEx", "config", "FanChenModManager.pending_ops.json");
            if (File.Exists(localMirror))
            {
                return true;
            }
        }
        return false;
    }

    private static void FlushLog(string? restartHelperDir, string? bridgePath, List<string> lines)
    {
        try
        {
            string? targetDir = restartHelperDir;
            if (string.IsNullOrWhiteSpace(targetDir) && !string.IsNullOrWhiteSpace(bridgePath))
            {
                targetDir = Path.GetDirectoryName(Path.GetFullPath(bridgePath));
            }
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                return;
            }
            Directory.CreateDirectory(targetDir);
            string logFile = Path.Combine(targetDir, "FanChenRestartHelper.log");
            File.WriteAllLines(logFile, lines, new UTF8Encoding(false));
        }
        catch
        {
            // Never fail helper exit due to log file write
        }
    }
}
