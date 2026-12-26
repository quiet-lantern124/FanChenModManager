using BepInEx;
using BepInEx.Preloader.Core.Patching;

namespace FanChenModManager.Patcher;

[PatcherPluginInfo("com.fanchen.modmanager.patcher", "FanChenModManager.Patcher", "2.0.0")]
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
    }
}
