using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using Mono.Cecil;

namespace INHL.EntrypointPatcher;

/// <summary>Adds game dependency paths for the standard Isolated Inhale entrypoint.</summary>
public static class GameAssemblyResolverPatcher
{
    /// <summary>Selects the game assembly after the preloader initializers configure the entrypoint.</summary>
    public static IEnumerable<string> TargetDLLs
    {
        get
        {
            ConfigFile config = ConfigFile.CoreConfig;
            if (config.TryGetEntry(EntrypointPatcher.Section, EntrypointPatcher.AssemblyKey, out ConfigEntry<string> assembly) &&
                config.TryGetEntry(EntrypointPatcher.Section, EntrypointPatcher.TypeKey, out ConfigEntry<string> type) &&
                config.TryGetEntry(EntrypointPatcher.Section, EntrypointPatcher.MethodKey, out ConfigEntry<string> method) &&
                EntrypointPatcher.IsTargetEntrypoint(assembly.Value, type.Value, method.Value))
                yield return EntrypointPatcher.TargetAssembly;
        }
    }

    /// <summary>Lets Cecil resolve dependencies when BepInEx serializes the in-memory patch.</summary>
    public static void Patch(AssemblyDefinition assembly)
    {
        ModuleDefinition module = assembly.MainModule;
        if (module.AssemblyResolver is not BaseAssemblyResolver resolver ||
            Path.GetDirectoryName(module.FileName) is not { Length: > 0 } managedDirectory)
            return;

        resolver.AddSearchDirectory(managedDirectory);
        foreach (string path in Paths.DllSearchPaths)
            resolver.AddSearchDirectory(path);
    }
}
