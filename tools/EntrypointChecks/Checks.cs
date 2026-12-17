using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using INHL.EntrypointPatcher;
using Mono.Cecil;
using Xunit;

namespace EntrypointChecks;

public sealed partial class Checks(Checks.CoreConfigFixture core) : IClassFixture<Checks.CoreConfigFixture>
{
    private static ConfigFile CreateTempConfig(string tempDir, string fileName, string? initialContent = null)
    {
        string path = Path.Combine(tempDir, fileName);
        if (initialContent != null)
            File.WriteAllText(path, initialContent);
        return new ConfigFile(path, saveOnInit: true);
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"in-entrypoint-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void PreloaderContract()
    {
        string patcherPath = typeof(EntrypointPatcher).Assembly.Location;
        Assert.True(File.Exists(patcherPath), $"Expected compiled patcher at {patcherPath}");

        using AssemblyDefinition asm = AssemblyDefinition.ReadAssembly(patcherPath);

        // No game or Unity references so the patcher runs before game assemblies load and builds anywhere.
        foreach (AssemblyNameReference reference in asm.MainModule.AssemblyReferences)
        {
            Assert.DoesNotContain("Assembly-CSharp", reference.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("UnityEngine", reference.Name, StringComparison.OrdinalIgnoreCase);
        }

        // Exact discovery predicates from BepInEx.Preloader.Patching.AssemblyPatcher.ToPatcherPlugin.
        TypeDefinition? patcherType = asm.MainModule.Types.FirstOrDefault(
            t => t.FullName == "INHL.EntrypointPatcher.EntrypointPatcher");
        Assert.NotNull(patcherType);
        Assert.False(patcherType!.IsInterface); // Asserted non-null on the line above.
        Assert.True(!patcherType.IsAbstract || patcherType.IsSealed);

        MethodDefinition? targetGetter = patcherType.Methods.FirstOrDefault(
            m => m.Name.Equals("get_TargetDLLs", StringComparison.OrdinalIgnoreCase) &&
                 m.IsPublic && m.IsStatic);
        Assert.NotNull(targetGetter);
        Assert.Equal("System.Collections.Generic.IEnumerable`1<System.String>", targetGetter!.ReturnType.FullName); // Asserted non-null.

        MethodDefinition? patchMethod = patcherType.Methods.FirstOrDefault(
            m => m.Name == "Patch" && m.IsPublic && m.IsStatic &&
                 m.ReturnType.FullName == "System.Void" &&
                 m.Parameters.Count == 1 &&
                 (m.Parameters[0].ParameterType.FullName == "Mono.Cecil.AssemblyDefinition" ||
                  m.Parameters[0].ParameterType.FullName == "Mono.Cecil.AssemblyDefinition&"));
        Assert.NotNull(patchMethod);

        MethodDefinition? initMethod = patcherType.Methods.FirstOrDefault(
            m => m.Name.Equals("Initialize", StringComparison.OrdinalIgnoreCase) &&
                 m.IsStatic && m.Parameters.Count == 0 && m.ReturnType.FullName == "System.Void");
        Assert.NotNull(initMethod);

        Assert.Empty(EntrypointPatcher.TargetDLLs);
    }

    [Fact]
    public void UpdatesStockDefaults()
    {
        string tempDir = CreateTempDir();
        try
        {
            int index = 0;
            foreach (string defaultAsm in new[] { "UnityEngine.CoreModule.dll", "UnityEngine.dll" })
            {
                ConfigFile cfg = CreateTempConfig(tempDir, $"stock-{index++}.cfg");
                ConfigEntry<string> asm = cfg.Bind("Preloader.Entrypoint", "Assembly", defaultAsm, "asm");
                ConfigEntry<string> type = cfg.Bind("Preloader.Entrypoint", "Type", "Application", "type");
                ConfigEntry<string> method = cfg.Bind("Preloader.Entrypoint", "Method", ".cctor", "method");
                ConfigEntry<string> console = cfg.Bind("Logging.Console", "Enabled", "true", "console");

                List<string> infos = new();
                EntrypointConfigResult result = EntrypointPatcher.ConfigureCoreConfig(cfg, infos.Add);

                Assert.Equal(EntrypointConfigResult.Updated, result);
                Assert.Equal("Assembly-CSharp.dll", asm.Value);
                Assert.Equal("SceneLoader", type.Value);
                Assert.Equal("Awake", method.Value);
                Assert.Equal("true", console.Value);
                Assert.True(cfg.SaveOnConfigSet);
                Assert.Single(infos);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PreservesConfiguredAndCustom()
    {
        string tempDir = CreateTempDir();
        try
        {
            ConfigFile configured = CreateTempConfig(tempDir, "configured.cfg");
            configured.Bind("Preloader.Entrypoint", "Assembly", "Assembly-CSharp.dll", "asm");
            configured.Bind("Preloader.Entrypoint", "Type", "SceneLoader", "type");
            configured.Bind("Preloader.Entrypoint", "Method", "Awake", "method");

            Assert.Equal(EntrypointConfigResult.AlreadyConfigured, EntrypointPatcher.ConfigureCoreConfig(configured));

            ConfigFile custom = CreateTempConfig(tempDir, "custom.cfg");
            ConfigEntry<string> asm = custom.Bind("Preloader.Entrypoint", "Assembly", "Custom.dll", "asm");
            ConfigEntry<string> type = custom.Bind("Preloader.Entrypoint", "Type", "Bootstrap", "type");
            ConfigEntry<string> method = custom.Bind("Preloader.Entrypoint", "Method", "Main", "method");
            List<string> infos = new();

            Assert.Equal(EntrypointConfigResult.CustomPreserved, EntrypointPatcher.ConfigureCoreConfig(custom, infos.Add));
            Assert.Equal("Custom.dll", asm.Value);
            Assert.Equal("Bootstrap", type.Value);
            Assert.Equal("Main", method.Value);
            Assert.Single(infos);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MissingEntriesDegrade()
    {
        string tempDir = CreateTempDir();
        try
        {
            ConfigFile empty = CreateTempConfig(tempDir, "empty.cfg");
            List<string> warnings = new();
            EntrypointConfigResult result = EntrypointPatcher.ConfigureCoreConfig(empty, null, warnings.Add);

            Assert.Equal(EntrypointConfigResult.EntriesMissing, result);
            Assert.Single(warnings);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RealConfigPreservesUpgrade()
    {
        string tempDir = CreateTempDir();
        try
        {
            string cfgPath = Path.Combine(tempDir, "BepInEx.cfg");
            ConfigFile cfg = CreateTempConfig(tempDir, "BepInEx.cfg",
                "[Logging.Console]\n\nEnabled = true\n\n" +
                "[Logging.Disk]\n\nAppendLog = true\n\n" +
                "[Preloader.Entrypoint]\n\n" +
                "Assembly = UnityEngine.CoreModule.dll\n" +
                "Type = Application\n" +
                "Method = .cctor\n");

            ConfigEntry<string> asmEntry = cfg.Bind("Preloader.Entrypoint", "Assembly", "UnityEngine.CoreModule.dll", "asm");
            ConfigEntry<string> typeEntry = cfg.Bind("Preloader.Entrypoint", "Type", "Application", "type");
            ConfigEntry<string> methodEntry = cfg.Bind("Preloader.Entrypoint", "Method", ".cctor", "method");

            EntrypointConfigResult result = EntrypointPatcher.ConfigureCoreConfig(cfg);
            Assert.Equal(EntrypointConfigResult.Updated, result);

            // Live ConfigEntry<string>.Value must be updated immediately for Preloader's TargetDLLs lambda.
            Assert.Equal("Assembly-CSharp.dll", asmEntry.Value);
            Assert.Equal("SceneLoader", typeEntry.Value);
            Assert.Equal("Awake", methodEntry.Value);

            string written = File.ReadAllText(cfgPath);
            Assert.Contains("[Preloader.Entrypoint]", written);
            Assert.Contains("Assembly = Assembly-CSharp.dll", written);
            Assert.Contains("Type = SceneLoader", written);
            Assert.Contains("Method = Awake", written);
            // Existing user settings (including unbound sections) must survive the upgrade.
            Assert.Contains("Enabled = true", written);
            Assert.Contains("AppendLog = true", written);

            // Fresh config (file absent before ConfigFile creates it).
            string freshPath = Path.Combine(tempDir, "Fresh.cfg");
            ConfigFile freshCfg = CreateTempConfig(tempDir, "Fresh.cfg");
            freshCfg.Bind("Preloader.Entrypoint", "Assembly", "UnityEngine.CoreModule.dll", "asm");
            freshCfg.Bind("Preloader.Entrypoint", "Type", "Application", "type");
            freshCfg.Bind("Preloader.Entrypoint", "Method", ".cctor", "method");

            Assert.Equal(EntrypointConfigResult.Updated, EntrypointPatcher.ConfigureCoreConfig(freshCfg));
            string freshWritten = File.ReadAllText(freshPath);
            Assert.Contains("Assembly = Assembly-CSharp.dll", freshWritten);
            Assert.Contains("Type = SceneLoader", freshWritten);
            Assert.Contains("Method = Awake", freshWritten);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
