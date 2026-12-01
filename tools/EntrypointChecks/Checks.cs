using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using INHL.EntrypointPatcher;
using Mono.Cecil;
using Xunit;

namespace EntrypointChecks;

public sealed class Checks
{
    private sealed class FakeEntry<T>
    {
        private readonly FakeConfigFile _owner;
        private T _value;

        public FakeEntry(FakeConfigFile owner, T initial)
        {
            _owner = owner;
            _value = initial;
        }

        public T Value
        {
            get => _value;
            set
            {
                _value = value;
                if (_owner.SaveOnConfigSet)
                    _owner.SaveCount++;
            }
        }
    }

    private sealed class FakeConfigFile
    {
        private readonly Dictionary<(string Section, string Key), object> _entries = new();

        public bool SaveOnConfigSet { get; set; } = true;
        public int SaveCount { get; set; }

        public FakeEntry<string> Bind(string section, string key, string value)
        {
            FakeEntry<string> entry = new(this, value);
            _entries[(section, key)] = entry;
            return entry;
        }

        public bool TryGetEntry<T>(string section, string key, out FakeEntry<T>? entry)
        {
            if (_entries.TryGetValue((section, key), out object? raw) && raw is FakeEntry<T> typed)
            {
                entry = typed;
                return true;
            }
            entry = null;
            return false;
        }

        public void Save() => SaveCount++;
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
        foreach (string defaultAsm in new[] { "UnityEngine.CoreModule.dll", "UnityEngine.dll" })
        {
            FakeConfigFile cfg = new();
            FakeEntry<string> asm = cfg.Bind("Preloader.Entrypoint", "Assembly", defaultAsm);
            FakeEntry<string> type = cfg.Bind("Preloader.Entrypoint", "Type", "Application");
            FakeEntry<string> method = cfg.Bind("Preloader.Entrypoint", "Method", ".cctor");
            FakeEntry<string> console = cfg.Bind("Logging.Console", "Enabled", "true");

            List<string> infos = new();
            EntrypointConfigResult result = EntrypointPatcher.ConfigureCoreConfig(cfg, infos.Add);

            Assert.Equal(EntrypointConfigResult.Updated, result);
            Assert.Equal("Assembly-CSharp.dll", asm.Value);
            Assert.Equal("SceneLoader", type.Value);
            Assert.Equal("Awake", method.Value);
            Assert.Equal("true", console.Value);
            Assert.True(cfg.SaveOnConfigSet);
            Assert.Equal(1, cfg.SaveCount);
            Assert.Single(infos);
        }
    }

    [Fact]
    public void PreservesConfiguredAndCustom()
    {
        FakeConfigFile configured = new();
        configured.Bind("Preloader.Entrypoint", "Assembly", "Assembly-CSharp.dll");
        configured.Bind("Preloader.Entrypoint", "Type", "SceneLoader");
        configured.Bind("Preloader.Entrypoint", "Method", "Awake");

        Assert.Equal(EntrypointConfigResult.AlreadyConfigured, EntrypointPatcher.ConfigureCoreConfig(configured));
        Assert.Equal(0, configured.SaveCount);

        FakeConfigFile custom = new();
        FakeEntry<string> asm = custom.Bind("Preloader.Entrypoint", "Assembly", "Custom.dll");
        FakeEntry<string> type = custom.Bind("Preloader.Entrypoint", "Type", "Bootstrap");
        FakeEntry<string> method = custom.Bind("Preloader.Entrypoint", "Method", "Main");
        List<string> infos = new();

        Assert.Equal(EntrypointConfigResult.CustomPreserved, EntrypointPatcher.ConfigureCoreConfig(custom, infos.Add));
        Assert.Equal("Custom.dll", asm.Value);
        Assert.Equal("Bootstrap", type.Value);
        Assert.Equal("Main", method.Value);
        Assert.Equal(0, custom.SaveCount);
        Assert.Single(infos);
    }

    [Fact]
    public void MissingEntriesDegrade()
    {
        FakeConfigFile empty = new();
        List<string> warnings = new();
        EntrypointConfigResult result = EntrypointPatcher.ConfigureCoreConfig(empty, null, warnings.Add);

        Assert.Equal(EntrypointConfigResult.EntriesMissing, result);
        Assert.Single(warnings);
    }

    [Fact]
    public void RealConfigPreservesUpgrade()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string bepInExDll = Path.Combine(repoRoot, "NPC.Core", "lib", "BepInEx.dll");
        if (!File.Exists(bepInExDll))
            return;

        Assembly bepInEx = Assembly.LoadFrom(bepInExDll);
        Type? configFileType = bepInEx.GetType("BepInEx.Configuration.ConfigFile");
        Assert.NotNull(configFileType);

        string tempDir = Path.Combine(Path.GetTempPath(), $"in-entrypoint-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string cfgPath = Path.Combine(tempDir, "BepInEx.cfg");
            File.WriteAllText(cfgPath,
                "[Logging.Console]\n\nEnabled = true\n\n" +
                "[Logging.Disk]\n\nAppendLog = true\n\n" +
                "[Preloader.Entrypoint]\n\n" +
                "Assembly = UnityEngine.CoreModule.dll\n" +
                "Type = Application\n" +
                "Method = .cctor\n");

            object? cfg = Activator.CreateInstance(configFileType!, new object[] { cfgPath, true }); // Asserted non-null.
            Assert.NotNull(cfg);

            MethodInfo bind = configFileType!.GetMethods() // Asserted non-null.
                .First(m => m.Name == "Bind" && m.IsGenericMethodDefinition && m.GetParameters().Length == 4 &&
                            m.GetParameters()[0].ParameterType == typeof(string) &&
                            m.GetParameters()[3].ParameterType == typeof(string))
                .MakeGenericMethod(typeof(string));

            object? asmEntry = bind.Invoke(cfg, new object[] { "Preloader.Entrypoint", "Assembly", "UnityEngine.CoreModule.dll", "asm" });
            object? typeEntry = bind.Invoke(cfg, new object[] { "Preloader.Entrypoint", "Type", "Application", "type" });
            object? methodEntry = bind.Invoke(cfg, new object[] { "Preloader.Entrypoint", "Method", ".cctor", "method" });
            Assert.NotNull(asmEntry);
            Assert.NotNull(typeEntry);
            Assert.NotNull(methodEntry);

            EntrypointConfigResult result = EntrypointPatcher.ConfigureCoreConfig(cfg!); // Asserted non-null.
            Assert.Equal(EntrypointConfigResult.Updated, result);

            // Live ConfigEntry<string>.Value must be updated immediately for Preloader's TargetDLLs lambda.
            Assert.Equal("Assembly-CSharp.dll", asmEntry!.GetType().GetProperty("Value")!.GetValue(asmEntry)); // Verified BepInEx ConfigEntry<string>.
            Assert.Equal("SceneLoader", typeEntry!.GetType().GetProperty("Value")!.GetValue(typeEntry)); // Verified BepInEx ConfigEntry<string>.
            Assert.Equal("Awake", methodEntry!.GetType().GetProperty("Value")!.GetValue(methodEntry)); // Verified BepInEx ConfigEntry<string>.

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
            object? freshCfg = Activator.CreateInstance(configFileType!, new object[] { freshPath, true }); // Asserted non-null.
            bind.Invoke(freshCfg, new object[] { "Preloader.Entrypoint", "Assembly", "UnityEngine.CoreModule.dll", "asm" });
            bind.Invoke(freshCfg, new object[] { "Preloader.Entrypoint", "Type", "Application", "type" });
            bind.Invoke(freshCfg, new object[] { "Preloader.Entrypoint", "Method", ".cctor", "method" });

            Assert.Equal(EntrypointConfigResult.Updated, EntrypointPatcher.ConfigureCoreConfig(freshCfg!)); // Asserted non-null.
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
