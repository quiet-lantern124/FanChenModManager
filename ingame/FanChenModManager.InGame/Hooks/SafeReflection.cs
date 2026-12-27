using System.Reflection;
using BepInEx;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using TMPro;
using UnityEngine;

namespace FanChenModManager.InGame.Hooks;

/// <summary>
/// ReflectionTypeLoadException-safe IL2CPP soft reflection helpers.
/// Never calls assembly.GetTypes() blindly on UnityEngine.CoreModule, and loads interop assemblies on demand.
/// </summary>
public static class SafeReflection
{
    private static readonly Dictionary<string, Type?> TypeCache = new(StringComparer.Ordinal);
    private static readonly HashSet<string> ProbedInteropAssemblies = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] UiButtonDelegateNames =
    {
        "OnClick",
        "OnDoubleClick",
        "OnClickPointerPos",
        "OnBtnDown",
        "OnBtnUp",
        "OnRightClick",
        "OnMouseHover",
    };

    public static Type? FindType(string fullName, params string[] interopAssemblyHints)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return null;
        }

        if (TypeCache.TryGetValue(fullName, out Type? cached) && cached != null)
        {
            return cached;
        }

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type? found = TryGetTypeFromAssembly(asm, fullName);
            if (found != null)
            {
                TypeCache[fullName] = found;
                return found;
            }
        }

        string? bepRoot = Paths.BepInExRootPath;
        if (string.IsNullOrWhiteSpace(bepRoot))
        {
            return null;
        }
        string interopDir = Path.Combine(bepRoot, "interop");
        foreach (string hint in interopAssemblyHints)
        {
            if (string.IsNullOrWhiteSpace(hint))
            {
                continue;
            }
            if (ProbedInteropAssemblies.Add(hint))
            {
                string dllPath = Path.Combine(interopDir, hint + ".dll");
                if (File.Exists(dllPath))
                {
                    try
                    {
                        Assembly loaded = Assembly.LoadFrom(dllPath);
                        Type? found = TryGetTypeFromAssembly(loaded, fullName);
                        if (found != null)
                        {
                            TypeCache[fullName] = found;
                            return found;
                        }
                    }
                    catch
                    {
                        // Ignore optional interop assembly load failure
                    }
                }
            }
        }

        return null;
    }

    private static Type? TryGetTypeFromAssembly(Assembly asm, string fullName)
    {
        try
        {
            return asm.GetType(fullName, throwOnError: false, ignoreCase: false);
        }
        catch (ReflectionTypeLoadException rtle)
        {
            foreach (Type? t in rtle.Types)
            {
                if (t != null && string.Equals(t.FullName, fullName, StringComparison.Ordinal))
                {
                    return t;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static object? WrapIl2CppObject(Il2CppObjectBase? rawObj, Type? targetClrType)
    {
        if (rawObj == null || rawObj.Pointer == IntPtr.Zero || targetClrType == null)
        {
            return null;
        }

        if (targetClrType.IsInstanceOfType(rawObj))
        {
            return rawObj;
        }

        try
        {
            ConstructorInfo? ptrCtor = targetClrType.GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null,
                new[] { typeof(IntPtr) },
                modifiers: null);

            return ptrCtor?.Invoke(new object[] { rawObj.Pointer });
        }
        catch
        {
            return null;
        }
    }

    public static object? GetIl2CppComponent(GameObject? go, Type? targetClrType)
    {
        if (go == null || targetClrType == null)
        {
            return null;
        }

        try
        {
            Il2CppSystem.Type? il2cppType = Il2CppType.From(targetClrType, throwOnFailure: false);
            if (il2cppType == null)
            {
                return null;
            }
            Component? comp = go.GetComponent(il2cppType);
            return WrapIl2CppObject(comp, targetClrType);
        }
        catch
        {
            return null;
        }
    }

    public static List<object> GetIl2CppComponentsInChildren(GameObject? root, Type? targetClrType, bool includeInactive = true)
    {
        var list = new List<object>();
        if (root == null || targetClrType == null)
        {
            return list;
        }

        try
        {
            Il2CppSystem.Type? il2cppType = Il2CppType.From(targetClrType, throwOnFailure: false);
            if (il2cppType == null)
            {
                return list;
            }

            var comps = root.GetComponentsInChildren(il2cppType, includeInactive);
            if (comps == null)
            {
                return list;
            }

            foreach (Component? comp in comps)
            {
                object? wrapped = WrapIl2CppObject(comp, targetClrType);
                if (wrapped != null)
                {
                    list.Add(wrapped);
                }
            }
        }
        catch
        {
            // Ignore reflection traversal failure
        }

        return list;
    }

    /// <summary>
    /// Resets Atom.UI.Runtime.Components.UIText.m_LocalizationId = 0 on all child text components
    /// so RefreshLocalization / OnEnable never overwrites cloned button labels back to "创意工坊" or "设置".
    /// </summary>
    public static void ResetLocalizationIds(GameObject? root)
    {
        if (root == null)
        {
            return;
        }

        Type? uiTextType = FindType("Atom.UI.Runtime.Components.UIText", "Atom.UI.Runtime", "A1GUI", "Game");
        if (uiTextType != null)
        {
            List<object> uiTexts = GetIl2CppComponentsInChildren(root, uiTextType, includeInactive: true);
            foreach (object uiText in uiTexts)
            {
                TrySetMemberValue(uiText, "m_LocalizationId", 0);
                TrySetMemberValue(uiText, "LocalizationId", 0);
            }
        }

        // Secondary sweep across TMP_Text instances in case UIText is already the runtime wrapper
        try
        {
            var tmpTexts = root.GetComponentsInChildren<TMP_Text>(true);
            if (tmpTexts != null)
            {
                foreach (TMP_Text? tmp in tmpTexts)
                {
                    if (tmp == null)
                    {
                        continue;
                    }
                    TrySetMemberValue(tmp, "m_LocalizationId", 0);
                    if (uiTextType != null && !uiTextType.IsInstanceOfType(tmp))
                    {
                        object? asUiText = WrapIl2CppObject(tmp, uiTextType);
                        if (asUiText != null)
                        {
                            TrySetMemberValue(asUiText, "m_LocalizationId", 0);
                        }
                    }
                }
            }
        }
        catch
        {
            // Safe fallback
        }
    }

    public static void ClearAtomUiButtonDelegates(object? uiButton)
    {
        if (uiButton == null)
        {
            return;
        }

        foreach (string memberName in UiButtonDelegateNames)
        {
            TrySetMemberValue(uiButton, memberName, null);
        }
    }

    public static object? TryGetMemberValue(object? target, params string[] candidateNames)
    {
        if (target == null)
        {
            return null;
        }

        Type type = target.GetType();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        foreach (string name in candidateNames)
        {
            PropertyInfo? prop = type.GetProperty(name, flags);
            if (prop != null && prop.CanRead)
            {
                try
                {
                    return prop.GetValue(target);
                }
                catch
                {
                    // Try next
                }
            }

            FieldInfo? field = type.GetField(name, flags);
            if (field != null)
            {
                try
                {
                    return field.GetValue(target);
                }
                catch
                {
                    // Try next
                }
            }
        }

        return null;
    }

    public static bool TrySetMemberValue(object? target, string memberName, object? value)
    {
        if (target == null)
        {
            return false;
        }

        Type type = target.GetType();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        PropertyInfo? prop = type.GetProperty(memberName, flags);
        if (prop != null && prop.CanWrite)
        {
            try
            {
                prop.SetValue(target, value);
                return true;
            }
            catch
            {
                // Fall through to field
            }
        }

        FieldInfo? field = type.GetField(memberName, flags);
        if (field != null)
        {
            try
            {
                field.SetValue(target, value);
                return true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    public static object? TryInvokeMethod(object? target, string methodName, params object?[] args)
    {
        if (target == null)
        {
            return null;
        }

        Type type = target.GetType();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        foreach (MethodInfo method in type.GetMethods(flags))
        {
            if (!string.Equals(method.Name, methodName, StringComparison.Ordinal))
            {
                continue;
            }
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != args.Length)
            {
                continue;
            }

            try
            {
                return method.Invoke(target, args);
            }
            catch
            {
                // Try overload
            }
        }

        return null;
    }
}
