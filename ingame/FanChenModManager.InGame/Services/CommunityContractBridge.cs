using System.Reflection;
using BepInEx;
using BepInEx.Unity.IL2CPP;

namespace FanChenModManager.InGame.Services;

public sealed class ManagedFeatureSnapshot
{
    public string PluginGuid { get; init; } = "";
    public string FeatureId { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Description { get; init; } = "";
    public string FeatureVersion { get; init; } = "";
    public bool DesiredEnabled { get; init; }
    public int StateCode { get; init; }
    public string StateBadgeText { get; init; } = "已停止";
    public string StatusMessage { get; init; } = "";

    internal object? TargetInstance { get; init; }
    internal MethodInfo? SetEnabledMethod { get; init; }

    public bool TrySetEnabled(bool enabled, out string error)
    {
        error = "";
        if (TargetInstance == null || SetEnabledMethod == null)
        {
            error = "该扩展当前未提供实时热开关接口";
            return false;
        }

        try
        {
            SetEnabledMethod.Invoke(TargetInstance, new object[] { enabled });
            return true;
        }
        catch (TargetInvocationException tie)
        {
            error = tie.InnerException?.Message ?? tie.Message;
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}

public sealed class BwfcStatusSnapshot
{
    public bool IsAvailable { get; init; }
    public string ApiVersion { get; init; } = "";
    public string HostVersion { get; init; } = "";
    public bool CardEnabled { get; init; }
    public string ApiHost { get; init; } = "";
    public string Model { get; init; } = "";
    public string OutputLanguage { get; init; } = "";
    public bool AllowNpcActing { get; init; }
    public int ReplyLenTotal { get; init; }

    public string FormatSummary()
    {
        if (!IsAvailable)
        {
            return "记忆增强扩展未加载或当前处于停用状态";
        }
        string cardText = CardEnabled ? "开启" : "关闭";
        string modelText = string.IsNullOrWhiteSpace(Model) ? "默认模型" : Model;
        string hostText = string.IsNullOrWhiteSpace(ApiHost) ? "未配置" : ApiHost;
        return $"记忆引擎 v{HostVersion} · 模型: {modelText} · 接口: {hostText} · 角色卡注入: {cardText}";
    }
}

/// <summary>
/// Zero-hard-dependency soft-reflection adapter for community contracts:
/// 1. LocalModManager.Abstractions.IManagedFeaturePlugin (live zero-restart hot toggle)
/// 2. BuWenFanChen.Contracts.BwfcApi (read-only memory engine diagnostics)
/// </summary>
public static class CommunityContractBridge
{
    private const string ManagedFeatureInterfaceName = "LocalModManager.Abstractions.IManagedFeaturePlugin";
    private const string BwfcContractsAssemblyName = "BuWenFanChen.Contracts";
    private const string BwfcApiTypeName = "BuWenFanChen.Contracts.BwfcApi";

    public static Dictionary<string, ManagedFeatureSnapshot> ScanManagedFeatures()
    {
        var result = new Dictionary<string, ManagedFeatureSnapshot>(StringComparer.OrdinalIgnoreCase);
        IL2CPPChainloader? chainloader = IL2CPPChainloader.Instance;
        if (chainloader?.Plugins == null)
        {
            return result;
        }

        foreach (PluginInfo? pluginInfo in chainloader.Plugins.Values)
        {
            if (pluginInfo?.Instance == null)
            {
                continue;
            }

            try
            {
                object instance = pluginInfo.Instance;
                Type instanceType = instance.GetType();
                Type? iface = null;
                foreach (Type candidate in instanceType.GetInterfaces())
                {
                    if (string.Equals(candidate.FullName, ManagedFeatureInterfaceName, StringComparison.Ordinal))
                    {
                        iface = candidate;
                        break;
                    }
                }

                if (iface == null)
                {
                    continue;
                }

                string guid = pluginInfo.Metadata?.GUID ?? "";
                string featureId = ReadStringProp(iface, instance, "FeatureId") ?? guid;
                string displayName = ReadStringProp(iface, instance, "DisplayName") ?? pluginInfo.Metadata?.Name ?? featureId;
                string desc = ReadStringProp(iface, instance, "Description") ?? "";
                string version = ReadStringProp(iface, instance, "FeatureVersion") ?? pluginInfo.Metadata?.Version?.ToString() ?? "";
                bool desired = ReadBoolProp(iface, instance, "DesiredEnabled");
                int stateCode = ReadEnumIntProp(iface, instance, "State");
                string statusMsg = ReadStringProp(iface, instance, "StatusMessage") ?? "";
                MethodInfo? setEnabledMethod = iface.GetMethod("SetEnabled", new[] { typeof(bool) })
                                               ?? instanceType.GetMethod("SetEnabled", new[] { typeof(bool) });

                string badge = stateCode switch
                {
                    2 => "运行中",
                    1 => "启动中",
                    3 => "停止中",
                    4 => "异常",
                    _ => "未启动",
                };

                var snap = new ManagedFeatureSnapshot
                {
                    PluginGuid = guid,
                    FeatureId = featureId,
                    DisplayName = displayName,
                    Description = desc,
                    FeatureVersion = version,
                    DesiredEnabled = desired,
                    StateCode = stateCode,
                    StateBadgeText = badge,
                    StatusMessage = statusMsg,
                    TargetInstance = instance,
                    SetEnabledMethod = setEnabledMethod,
                };

                if (!string.IsNullOrWhiteSpace(guid))
                {
                    result[guid] = snap;
                }
                if (!string.IsNullOrWhiteSpace(featureId))
                {
                    result[featureId] = snap;
                }
            }
            catch
            {
                // Isolate third-party plugin reflection errors
            }
        }

        return result;
    }

    public static BwfcStatusSnapshot QueryBwfcStatus()
    {
        try
        {
            Assembly? contractsAsm = AppDomain.CurrentDomain
                .GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, BwfcContractsAssemblyName, StringComparison.OrdinalIgnoreCase));

            if (contractsAsm == null)
            {
                return new BwfcStatusSnapshot { IsAvailable = false };
            }

            Type? apiType = contractsAsm.GetType(BwfcApiTypeName, throwOnError: false);
            if (apiType == null)
            {
                return new BwfcStatusSnapshot { IsAvailable = false };
            }

            PropertyInfo? currentProp = apiType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static);
            object? current = currentProp?.GetValue(null);
            if (current == null)
            {
                return new BwfcStatusSnapshot { IsAvailable = false };
            }

            Type implType = current.GetType();
            MethodInfo? compatMethod = implType.GetMethod("IsCompatible", new[] { typeof(string) });
            if (compatMethod != null)
            {
                object? okObj = compatMethod.Invoke(current, new object[] { "0.1" });
                if (okObj is bool compat && !compat)
                {
                    return new BwfcStatusSnapshot
                    {
                        IsAvailable = true,
                        HostVersion = ReadStringProp(implType, current, "HostVersion") ?? "未知版本",
                    };
                }
            }

            string apiVer = ReadStringProp(implType, current, "ApiVersion") ?? "0.1";
            string hostVer = ReadStringProp(implType, current, "HostVersion") ?? "1.5.0";

            bool cardEnabled = false;
            string apiHost = "";
            string model = "";
            string outLang = "";
            bool allowActing = false;
            int replyLen = 0;

            MethodInfo? getPromptMethod = implType.GetMethod("GetPromptConfig", Type.EmptyTypes);
            object? promptSnap = getPromptMethod?.Invoke(current, null);
            if (promptSnap != null)
            {
                Type snapType = promptSnap.GetType();
                cardEnabled = ReadBoolProp(snapType, promptSnap, "CardEnabled");
                apiHost = ReadStringProp(snapType, promptSnap, "ApiHost") ?? "";
                model = ReadStringProp(snapType, promptSnap, "Model") ?? "";
                outLang = ReadStringProp(snapType, promptSnap, "OutputLanguage") ?? "";
                allowActing = ReadBoolProp(snapType, promptSnap, "AllowNpcActing");
                replyLen = ReadEnumIntProp(snapType, promptSnap, "ReplyLenTotal");
            }

            return new BwfcStatusSnapshot
            {
                IsAvailable = true,
                ApiVersion = apiVer,
                HostVersion = hostVer,
                CardEnabled = cardEnabled,
                ApiHost = apiHost,
                Model = model,
                OutputLanguage = outLang,
                AllowNpcActing = allowActing,
                ReplyLenTotal = replyLen,
            };
        }
        catch
        {
            return new BwfcStatusSnapshot { IsAvailable = false };
        }
    }

    private static string? ReadStringProp(Type type, object instance, string propName)
    {
        PropertyInfo? p = type.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
        return p?.GetValue(instance)?.ToString();
    }

    private static bool ReadBoolProp(Type type, object instance, string propName)
    {
        PropertyInfo? p = type.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
        object? v = p?.GetValue(instance);
        return v is bool b && b;
    }

    private static int ReadEnumIntProp(Type type, object instance, string propName)
    {
        PropertyInfo? p = type.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
        object? v = p?.GetValue(instance);
        if (v == null)
        {
            return 0;
        }
        try
        {
            return Convert.ToInt32(v);
        }
        catch
        {
            return 0;
        }
    }
}
