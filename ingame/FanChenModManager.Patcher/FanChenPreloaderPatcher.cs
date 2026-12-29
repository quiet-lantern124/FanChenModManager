using BepInEx;
using BepInEx.Preloader.Core.Patching;
using FanChenModManager.Shared;

namespace FanChenModManager.Patcher;

[PatcherPluginInfo("com.fanchen.modmanager.patcher", "FanChenModManager.Patcher", "1.4.2")]
public sealed class FanChenPreloaderPatcher : BasePatcher
{
    public override void Initialize()
    {
        try
        {
            PendingOpsResult res = PendingOpsApplier.ApplyForGameRoot(
                gameRootPath: Paths.GameRootPath,
                bepinexConfigDir: Paths.ConfigPath,
                logInfo: msg => Log.LogInfo(msg),
                logWarn: msg => Log.LogWarning(msg));

            if (res.AppliedCount > 0 || res.PreservedCount > 0)
            {
                Log.LogInfo($"Applied {res.AppliedCount} pending operation(s) before Chainloader scan (preserved {res.PreservedCount}).");
            }
        }
        catch (Exception ex)
        {
            Log.LogError($"Preloader pending_ops execution encountered an unexpected error: {ex}");
        }

        // v1.4.1: Manifest-scoped one-shot boot self-heal for legacy root clutter (never touches player files)
        try
        {
            StandalonePaths sp = StandalonePaths.FromGameRoot(Paths.GameRootPath);
            StandaloneFullDeployer.CleanupLegacyRootClutterFromManifest(
                sp,
                logInfo: msg => Log.LogInfo(msg));
        }
        catch (Exception ex)
        {
            Log.LogWarning($"Preloader legacy root clutter cleanup skipped safely: {ex.Message}");
        }
    }
}
