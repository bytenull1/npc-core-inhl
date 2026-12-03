using System;
using System.Collections.Generic;
using System.Reflection;
using Mono.Cecil;

namespace INHL.EntrypointPatcher;

internal enum EntrypointConfigResult
{
    Updated,
    AlreadyConfigured,
    CustomPreserved,
    EntriesMissing
}

/// <summary>
/// BepInEx 5 preloader patcher that switches the default Unity entrypoint to
/// Assembly-CSharp.dll / SceneLoader.Awake before BepInEx selects its target assembly.
/// </summary>
public static class EntrypointPatcher
{
    internal const string Section = "Preloader.Entrypoint";
    internal const string AssemblyKey = "Assembly";
    internal const string TypeKey = "Type";
    internal const string MethodKey = "Method";

    internal const string TargetAssembly = "Assembly-CSharp.dll";
    internal const string TargetType = "SceneLoader";
    internal const string TargetMethod = "Awake";

    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static object? _logSource;
    private static bool _logResolved;

    public static IEnumerable<string> TargetDLLs { get; } = Array.Empty<string>();

    public static void Patch(AssemblyDefinition assembly) { }

    // Runs in AssemblyPatcher.InitializePatchers() before BepInEx reads TargetDLLs() or PatchEntrypoint().
    public static void Initialize()
    {
        try
        {
            object? coreConfig = FindCoreConfig();
            if (coreConfig == null)
            {
                LogWarning("BepInEx CoreConfig was not found; skipped automatic entrypoint setup.");
                return;
            }

            ConfigureCoreConfig(coreConfig, LogInfo, LogWarning);
        }
        catch (Exception ex)
        {
            LogWarning($"Automatic entrypoint setup failed: {ex.Message}");
        }
    }

    internal static EntrypointConfigResult ConfigureCoreConfig(
        object coreConfig,
        Action<string>? logInfo = null,
        Action<string>? logWarning = null)
    {
        Type configType = coreConfig.GetType();
        if (!TryGetStringEntry(coreConfig, configType, Section, AssemblyKey, out object? assemblyEntry) ||
            !TryGetStringEntry(coreConfig, configType, Section, TypeKey, out object? typeEntry) ||
            !TryGetStringEntry(coreConfig, configType, Section, MethodKey, out object? methodEntry) ||
            assemblyEntry == null || typeEntry == null || methodEntry == null)
        {
            logWarning?.Invoke("BepInEx [Preloader.Entrypoint] entries were not bound; skipped automatic setup.");
            return EntrypointConfigResult.EntriesMissing;
        }

        string currentAssembly = ReadEntryValue(assemblyEntry);
        string currentType = ReadEntryValue(typeEntry);
        string currentMethod = ReadEntryValue(methodEntry);

        if (IsTargetEntrypoint(currentAssembly, currentType, currentMethod))
            return EntrypointConfigResult.AlreadyConfigured;

        if (!IsDefaultEntrypoint(currentAssembly, currentType, currentMethod))
        {
            logInfo?.Invoke(
                $"Preserving custom [Preloader.Entrypoint] ({currentAssembly} / {currentType}.{currentMethod}).");
            return EntrypointConfigResult.CustomPreserved;
        }

        PropertyInfo? saveOnSet = configType.GetProperty("SaveOnConfigSet", AnyInstance);
        bool hadSaveOnSet = saveOnSet != null && saveOnSet.CanRead && saveOnSet.CanWrite &&
            saveOnSet.PropertyType == typeof(bool);
        bool previousSaveOnSet = hadSaveOnSet && saveOnSet != null && saveOnSet.GetValue(coreConfig) is true;

        try
        {
            if (hadSaveOnSet && saveOnSet != null)
                saveOnSet.SetValue(coreConfig, false);

            WriteEntryValue(assemblyEntry, TargetAssembly);
            WriteEntryValue(typeEntry, TargetType);
            WriteEntryValue(methodEntry, TargetMethod);
        }
        finally
        {
            if (hadSaveOnSet && saveOnSet != null)
                saveOnSet.SetValue(coreConfig, previousSaveOnSet);
        }

        MethodInfo? save = configType.GetMethod("Save", AnyInstance, null, Type.EmptyTypes, null);
        save?.Invoke(coreConfig, null);

        logInfo?.Invoke(
            $"Configured [Preloader.Entrypoint] to {TargetAssembly} / {TargetType}.{TargetMethod}.");
        return EntrypointConfigResult.Updated;
    }

    internal static bool IsTargetEntrypoint(string assembly, string type, string method)
    {
        return string.Equals(assembly, TargetAssembly, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(type, TargetType, StringComparison.Ordinal) &&
               string.Equals(method, TargetMethod, StringComparison.Ordinal);
    }

    internal static bool IsDefaultEntrypoint(string assembly, string type, string method)
    {
        bool defaultAssembly =
            string.Equals(assembly, "UnityEngine.CoreModule.dll", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(assembly, "UnityEngine.dll", StringComparison.OrdinalIgnoreCase);
        bool defaultType = string.Equals(type, "Application", StringComparison.Ordinal);
        bool defaultMethod = string.IsNullOrWhiteSpace(method) ||
                             string.Equals(method, ".cctor", StringComparison.Ordinal);
        return defaultAssembly && defaultType && defaultMethod;
    }

    private static bool TryGetStringEntry(
        object coreConfig, Type configType, string section, string key, out object? entry)
    {
        entry = null;
        MethodInfo? tryGet = null;
        foreach (MethodInfo candidate in configType.GetMethods(AnyInstance))
        {
            if (candidate.Name != "TryGetEntry" || !candidate.IsGenericMethodDefinition)
                continue;
            ParameterInfo[] parameters = candidate.GetParameters();
            if (parameters.Length == 3 &&
                parameters[0].ParameterType == typeof(string) &&
                parameters[1].ParameterType == typeof(string) &&
                parameters[2].IsOut)
            {
                tryGet = candidate;
                break;
            }
        }

        if (tryGet == null)
            return false;

        object?[] args = { section, key, null };
        object? ok = tryGet.MakeGenericMethod(typeof(string)).Invoke(coreConfig, args);
        if (ok is not true)
            return false;

        entry = args[2];
        return entry != null;
    }

    private static string ReadEntryValue(object entry)
    {
        PropertyInfo? prop = GetValueProperty(entry.GetType());
        return prop?.GetValue(entry) as string ?? string.Empty;
    }

    private static void WriteEntryValue(object entry, string value)
    {
        PropertyInfo? prop = GetValueProperty(entry.GetType());
        if (prop == null)
            throw new InvalidOperationException($"Config entry type {entry.GetType().FullName} has no writable value property.");
        prop.SetValue(entry, value);
    }

    private static PropertyInfo? GetValueProperty(Type entryType)
    {
        PropertyInfo? typed = entryType.GetProperty("Value", AnyInstance);
        if (typed != null && typed.CanRead && typed.CanWrite)
            return typed;

        PropertyInfo? boxed = entryType.GetProperty("BoxedValue", AnyInstance);
        if (boxed != null && boxed.CanRead && boxed.CanWrite)
            return boxed;

        return null;
    }

    private static object? FindCoreConfig()
    {
        Type? configFileType = FindType("BepInEx.Configuration.ConfigFile");
        PropertyInfo? coreConfigProp = configFileType?.GetProperty("CoreConfig", AnyStatic);
        return coreConfigProp?.GetValue(null);
    }

    private static Type? FindType(string fullName)
    {
        Type? direct = Type.GetType($"{fullName}, BepInEx", throwOnError: false);
        if (direct != null)
            return direct;

        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type? found = assembly.GetType(fullName, throwOnError: false);
            if (found != null)
                return found;
        }

        return null;
    }

    private static void LogInfo(string message) => WriteLog("LogInfo", message);

    private static void LogWarning(string message) => WriteLog("LogWarning", message);

    private static void WriteLog(string methodName, string message)
    {
        try
        {
            if (!_logResolved)
            {
                _logResolved = true;
                Type? loggerType = FindType("BepInEx.Logging.Logger");
                MethodInfo? create = loggerType?.GetMethod(
                    "CreateLogSource", AnyStatic, null, new[] { typeof(string) }, null);
                _logSource = create?.Invoke(null, new object[] { "INHL.Entrypoint" });
            }

            if (_logSource == null)
                return;

            MethodInfo? method = _logSource.GetType().GetMethod(
                methodName, AnyInstance, null, new[] { typeof(object) }, null);
            method?.Invoke(_logSource, new object[] { message });
        }
        catch
        {
            // Logging must never block preloader startup.
        }
    }
}
