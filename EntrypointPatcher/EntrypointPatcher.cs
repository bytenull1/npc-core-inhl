using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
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

    // ConfigFile.CoreConfig is internal, so bind its getter once instead of rediscovering it.
    private static readonly PropertyInfo? CoreConfigProperty =
        typeof(ConfigFile).GetProperty("CoreConfig", AnyStatic);

    private static ManualLogSource? _logSource;

    /// <summary>Requests no assembly rewrites because initialization configures the entrypoint.</summary>
    public static IEnumerable<string> TargetDLLs { get; } = Array.Empty<string>();

    /// <summary>Provides the callback required by BepInEx even with an empty target list.</summary>
    public static void Patch(AssemblyDefinition assembly) { }

    /// <summary>Configures the entrypoint before BepInEx selects its target assembly.</summary>
    public static void Initialize()
    {
        try
        {
            ConfigFile? coreConfig = ReadCoreConfig();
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
        ConfigFile coreConfig,
        Action<string>? logInfo = null,
        Action<string>? logWarning = null)
    {
        if (!coreConfig.TryGetEntry(Section, AssemblyKey, out ConfigEntry<string>? assemblyEntry) ||
            assemblyEntry == null ||
            !coreConfig.TryGetEntry(Section, TypeKey, out ConfigEntry<string>? typeEntry) ||
            typeEntry == null ||
            !coreConfig.TryGetEntry(Section, MethodKey, out ConfigEntry<string>? methodEntry) ||
            methodEntry == null)
        {
            logWarning?.Invoke("BepInEx [Preloader.Entrypoint] entries were not bound; skipped automatic setup.");
            return EntrypointConfigResult.EntriesMissing;
        }

        string currentAssembly = assemblyEntry.Value;
        string currentType = typeEntry.Value;
        string currentMethod = methodEntry.Value;

        if (IsTargetEntrypoint(currentAssembly, currentType, currentMethod))
            return EntrypointConfigResult.AlreadyConfigured;

        if (!IsDefaultEntrypoint(currentAssembly, currentType, currentMethod))
        {
            logInfo?.Invoke(
                $"Preserving custom [Preloader.Entrypoint] ({currentAssembly} / {currentType}.{currentMethod}).");
            return EntrypointConfigResult.CustomPreserved;
        }

        bool previousSaveOnSet = coreConfig.SaveOnConfigSet;

        try
        {
            coreConfig.SaveOnConfigSet = false;
            assemblyEntry.Value = TargetAssembly;
            typeEntry.Value = TargetType;
            methodEntry.Value = TargetMethod;
        }
        finally
        {
            coreConfig.SaveOnConfigSet = previousSaveOnSet;
        }

        coreConfig.Save();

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

    private static ConfigFile? ReadCoreConfig()
    {
        return CoreConfigProperty?.GetValue(null) as ConfigFile;
    }

    private static void LogInfo(string message)
    {
        try
        {
            (_logSource ??= Logger.CreateLogSource("INHL.Entrypoint")).LogInfo(message);
        }
        catch
        {
            // Logging must never block preloader startup.
        }
    }

    private static void LogWarning(string message)
    {
        try
        {
            (_logSource ??= Logger.CreateLogSource("INHL.Entrypoint")).LogWarning(message);
        }
        catch
        {
            // Logging must never block preloader startup.
        }
    }
}
