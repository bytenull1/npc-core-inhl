using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using INHL.EntrypointPatcher;
using Xunit;

namespace EntrypointChecks;

public sealed partial class Checks
{
    [Fact]
    public void InitializeSavesEntrypoint()
    {
        ConfigFile config = core.Reset();
        const string section = "Preloader.Entrypoint";
        ConfigEntry<string> assembly = config.Bind(section, "Assembly", "UnityEngine.CoreModule.dll", "");
        ConfigEntry<string> type = config.Bind(section, "Type", "Application", "");
        ConfigEntry<string> method = config.Bind(section, "Method", ".cctor", "");
        using LogCapture log = new();

        EntrypointPatcher.Initialize();

        Assert.Equal("Assembly-CSharp.dll", assembly.Value);
        Assert.Equal("SceneLoader", type.Value);
        Assert.Equal("Awake", method.Value);
        ConfigFile saved = new(config.ConfigFilePath, saveOnInit: false);
        Assert.Equal("Assembly-CSharp.dll", saved.Bind(section, "Assembly", "").Value);
        Assert.Equal("SceneLoader", saved.Bind(section, "Type", "").Value);
        Assert.Equal("Awake", saved.Bind(section, "Method", "").Value);
        LogEventArgs info = Assert.Single(log.Events);
        Assert.Equal(LogLevel.Info, info.Level);
        Assert.Equal("INHL.Entrypoint", info.Source.SourceName);
        Assert.Contains("Assembly-CSharp.dll / SceneLoader.Awake", info.Data.ToString());
    }

    [Fact]
    public void InitializeWarnsForMissingEntries()
    {
        ConfigFile config = core.Reset();
        string before = File.ReadAllText(config.ConfigFilePath);
        using LogCapture log = new();

        EntrypointPatcher.Initialize();

        Assert.Empty(config.Keys);
        Assert.Equal(before, File.ReadAllText(config.ConfigFilePath));
        LogEventArgs warning = Assert.Single(log.Events);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal("INHL.Entrypoint", warning.Source.SourceName);
        Assert.Contains("entries were not bound", warning.Data.ToString());
    }

    public sealed class CoreConfigFixture : IDisposable
    {
        private readonly DirectoryInfo temp;
        private readonly ConfigFile config;

        public CoreConfigFixture()
        {
            temp = Directory.CreateTempSubdirectory("in-entrypoint-");
            string path = Path.Combine(temp.FullName, "BepInEx.cfg");
            try
            {
                // Redirect BepInEx's singleton before any config tests in this class run.
                PropertyInfo? configPath = typeof(Paths).GetProperty(nameof(Paths.BepInExConfigPath));
                Assert.NotNull(configPath);
                configPath.SetValue(null, path);
                PropertyInfo? coreConfig = typeof(ConfigFile).GetProperty("CoreConfig", BindingFlags.Static | BindingFlags.NonPublic);
                Assert.NotNull(coreConfig);
                config = Assert.IsType<ConfigFile>(coreConfig.GetValue(null));
                Assert.Equal(path, config.ConfigFilePath);
            }
            catch
            {
                temp.Delete(recursive: true);
                throw;
            }
        }

        internal ConfigFile Reset()
        {
            config.Clear();
            config.Save();
            return config;
        }

        public void Dispose() => temp.Delete(recursive: true);
    }

    private sealed class LogCapture : ILogListener
    {
        internal readonly List<LogEventArgs> Events = [];

        internal LogCapture() => Logger.Listeners.Add(this);

        public void LogEvent(object sender, LogEventArgs eventArgs) => Events.Add(eventArgs);

        public void Dispose() => Logger.Listeners.Remove(this);
    }
}
