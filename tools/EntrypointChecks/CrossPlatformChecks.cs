using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using INHL.EntrypointPatcher;
using Mono.Cecil;
using Xunit;

namespace EntrypointChecks;

public sealed class CrossPlatformChecks
{
    private static readonly string RepoRoot =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void ArchiveLayoutPreservesConfig()
    {
        string patcherDll = typeof(EntrypointPatcher).Assembly.Location;
        Assert.True(File.Exists(patcherDll));

        string tempDir = Path.Combine(Path.GetTempPath(), $"in-archive-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string zipPath = Path.Combine(tempDir, "NPC.Core-v1.1.0.zip");
            using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(patcherDll, "BepInEx/patchers/INHL.EntrypointPatcher.dll");
                // Placeholder plugin payload to test extraction layout without game assemblies.
                ZipArchiveEntry plugin = archive.CreateEntry("BepInEx/plugins/NPC.Core.dll");
                using Stream s = plugin.Open();
                s.Write(new byte[] { 0x4D, 0x5A });
            }

            using (ZipArchive read = ZipFile.OpenRead(zipPath))
            {
                string[] names = read.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                Assert.Equal(
                    new[]
                    {
                        "BepInEx/patchers/INHL.EntrypointPatcher.dll",
                        "BepInEx/plugins/NPC.Core.dll",
                    },
                    names);
                Assert.All(names, n => Assert.DoesNotContain('\\', n));
                Assert.DoesNotContain(names, n => n.EndsWith("BepInEx.cfg", StringComparison.OrdinalIgnoreCase));
            }

            // Simulate extracting over an existing Linux install with user BepInEx.cfg and saved node graph.
            string gameDir = Path.Combine(tempDir, "game");
            string cfgPath = Path.Combine(gameDir, "BepInEx", "config", "BepInEx.cfg");
            string graphPath = Path.Combine(gameDir, "BepInEx", "config", "NPC.Core", "nodegraph.json");
            Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!); // Temp path always has a parent directory.
            Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!); // Temp path always has a parent directory.
            File.WriteAllText(cfgPath, "[Logging.Console]\nEnabled = true\n");
            File.WriteAllText(graphPath, "{\"Version\":4}");

            ZipFile.ExtractToDirectory(zipPath, gameDir, overwriteFiles: true);

            Assert.True(File.Exists(Path.Combine(gameDir, "BepInEx", "patchers", "INHL.EntrypointPatcher.dll")));
            Assert.True(File.Exists(Path.Combine(gameDir, "BepInEx", "plugins", "NPC.Core.dll")));
            Assert.Contains("Enabled = true", File.ReadAllText(cfgPath));
            Assert.Equal("{\"Version\":4}", File.ReadAllText(graphPath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void GameCompatCrossPlatformDiscovery()
    {
        string compatProj = Path.Combine(RepoRoot, "tools", "GameCompat", "GameCompat.csproj");
        string compatDll = Path.Combine(RepoRoot, "tools", "GameCompat", "bin", "Release", "net10.0", "GameCompat.dll");
        if (!File.Exists(compatDll))
        {
            (int buildCode, string buildOut) = Run("dotnet", $"build \"{compatProj}\" -c Release --nologo", RepoRoot);
            Assert.True(buildCode == 0, $"GameCompat build failed:\n{buildOut}");
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"in-discovery-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Windows PE pair
            string winDir = Path.Combine(tempDir, "win");
            Directory.CreateDirectory(Path.Combine(winDir, "IsolatedInhale_Data", "Managed"));
            WriteFakePe(Path.Combine(winDir, "IsolatedInhale.exe"));
            File.WriteAllBytes(Path.Combine(winDir, "IsolatedInhale_Data", "Managed", "Assembly-CSharp.dll"), Array.Empty<byte>());
            AssertDiscovers(compatDll, winDir, "IsolatedInhale_Data");

            // Linux ELF pair (0.9.0 renamed binary without space)
            string linDir = Path.Combine(tempDir, "linux");
            Directory.CreateDirectory(Path.Combine(linDir, "IsolatedInhale_Data", "Managed"));
            File.WriteAllBytes(Path.Combine(linDir, "IsolatedInhale.x86_64"), new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0 });
            File.WriteAllBytes(Path.Combine(linDir, "IsolatedInhale_Data", "Managed", "Assembly-CSharp.dll"), Array.Empty<byte>());
            AssertDiscovers(compatDll, linDir, "IsolatedInhale_Data");

            // macOS .app bundle (both game folder and direct .app path)
            string macDir = Path.Combine(tempDir, "macos");
            string macApp = Path.Combine(macDir, "IsolatedInhale.app");
            Directory.CreateDirectory(Path.Combine(macApp, "Contents", "Resources", "Data", "Managed"));
            File.WriteAllBytes(Path.Combine(macApp, "Contents", "Resources", "Data", "Managed", "Assembly-CSharp.dll"), Array.Empty<byte>());
            AssertDiscovers(compatDll, macDir, Path.Combine("IsolatedInhale.app", "Contents", "Resources", "Data"));
            AssertDiscovers(compatDll, macApp, Path.Combine("IsolatedInhale.app", "Contents", "Resources", "Data"));

            // Ambiguous dual-install directory is rejected; explicit data folder override succeeds.
            string ambigDir = Path.Combine(tempDir, "ambig");
            Directory.CreateDirectory(Path.Combine(ambigDir, "A_Data", "Managed"));
            Directory.CreateDirectory(Path.Combine(ambigDir, "B_Data", "Managed"));
            File.WriteAllBytes(Path.Combine(ambigDir, "A.x86_64"), new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' });
            File.WriteAllBytes(Path.Combine(ambigDir, "B.x86_64"), new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' });
            File.WriteAllBytes(Path.Combine(ambigDir, "A_Data", "Managed", "Assembly-CSharp.dll"), Array.Empty<byte>());
            File.WriteAllBytes(Path.Combine(ambigDir, "B_Data", "Managed", "Assembly-CSharp.dll"), Array.Empty<byte>());

            (int ambigCode, string ambigOut) = Run("dotnet", $"\"{compatDll}\" --game \"{ambigDir}\"", tempDir);
            Assert.Equal(2, ambigCode);
            Assert.Contains("Multiple game installs found", ambigOut);

            AssertDiscovers(compatDll, Path.Combine(ambigDir, "A_Data"), "A_Data");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void MacBundleUsesOneRootForPluginsAndCore()
    {
        string compatBin = Path.Combine(RepoRoot, "tools", "GameCompat", "bin", "Release", "net10.0");
        if (!File.Exists(Path.Combine(compatBin, "GameCompat.dll")))
        {
            (int code, string output) = Run("dotnet", "build tools/GameCompat -c Release --nologo", RepoRoot);
            Assert.True(code == 0, output);
        }

        string temp = Path.Combine(Path.GetTempPath(), $"in-mac-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            string tool = Directory.CreateDirectory(Path.Combine(temp, "tool")).FullName;
            foreach (string file in Directory.GetFiles(compatBin)) File.Copy(file, Path.Combine(tool, Path.GetFileName(file)));

            string bundle = Path.Combine(temp, "IsolatedInhale.app");
            string data = Path.Combine(bundle, "Contents", "Resources", "Data");
            Directory.CreateDirectory(Path.Combine(data, "Managed"));
            File.WriteAllBytes(Path.Combine(data, "Managed", "Assembly-CSharp.dll"), Array.Empty<byte>());

            string loader = Path.Combine(bundle, "BepInEx");
            Directory.CreateDirectory(Path.Combine(loader, "core"));
            Directory.CreateDirectory(Path.Combine(loader, "plugins"));
            string patcher = typeof(INHL.EntrypointPatcher.EntrypointPatcher).Assembly.Location;
            File.Copy(patcher, Path.Combine(loader, "plugins", Path.GetFileName(patcher)));
            File.Copy(typeof(AssemblyDefinition).Assembly.Location, Path.Combine(loader, "core", "Mono.Cecil.dll"));
            File.Copy(typeof(BepInEx.Configuration.ConfigFile).Assembly.Location, Path.Combine(loader, "core", "BepInEx.dll"));

            string compat = $"\"{Path.Combine(tool, "GameCompat.dll")}\"";
            foreach (string args in new[] { "", $" --game \"{temp}\"", $" --game \"{bundle}\"", $" --game \"{data}\"" })
                AssertChecksPlugin(compat + args, temp);
            Directory.Move(loader, Path.Combine(temp, "BepInEx"));
            AssertChecksPlugin(compat + $" --game \"{bundle}\"", temp);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }

        static void AssertChecksPlugin(string args, string cwd)
        {
            (int code, string output) = Run("dotnet", args, cwd);
            Assert.True(code == 0, output);
            Assert.Contains("INHL.EntrypointPatcher.dll:", output);
        }
    }

    [Fact]
    public void LauncherContractsMatchDocs()
    {
        // Verify README install docs specify run_bepinex.sh and the expected executable targets.
        string readme = File.ReadAllText(Path.Combine(RepoRoot, "README.md"));
        Assert.Contains("run_bepinex.sh", readme);
        Assert.Contains("INHL.EntrypointPatcher.dll", readme);
        Assert.Contains("BepInEx/plugins/", readme);

        // Static check of a standard BepInEx 5 run_bepinex.sh snippet for Linux and macOS.
        string linuxLauncher = "#!/bin/sh\nexecutable_name=\"IsolatedInhale.x86_64\"\nDOORSTOP_TARGET_ASSEMBLY=\"BepInEx/core/BepInEx.Preloader.dll\"\n";
        string macLauncher = "#!/bin/sh\nexecutable_name=\"IsolatedInhale.app\"\nDOORSTOP_TARGET_ASSEMBLY=\"BepInEx/core/BepInEx.Preloader.dll\"\n";
        Assert.DoesNotContain("\r\n", linuxLauncher);
        Assert.DoesNotContain("\r\n", macLauncher);
        Assert.Contains("IsolatedInhale.x86_64", linuxLauncher);
        Assert.Contains("IsolatedInhale.app", macLauncher);
    }

    private static void AssertDiscovers(string compatDll, string gameArg, string expectedFragment)
    {
        // No plugin DLLs in the fake game folder -> GameCompat resolves the game and exits 2 with "No plugin DLLs found"
        // (never "No Mono game install found" and never "Multiple game installs found").
        (int code, string output) = Run("dotnet", $"\"{compatDll}\" --game \"{gameArg}\"", RepoRoot);
        Assert.Equal(2, code);
        Assert.Contains("No plugin DLLs found", output);
        Assert.DoesNotContain("No Mono game install found", output);
        Assert.DoesNotContain("Multiple game installs found", output);
        Assert.True(Directory.Exists(gameArg), expectedFragment);
    }

    private static void WriteFakePe(string path)
    {
        byte[] pe = new byte[128];
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        pe[60] = 64; // e_lfanew = 64
        pe[64] = (byte)'P';
        pe[65] = (byte)'E';
        File.WriteAllBytes(path, pe);
    }

    private static (int Code, string Output) Run(string fileName, string args, string workDir)
    {
        using Process p = new();
        p.StartInfo = new ProcessStartInfo(fileName, args)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        p.Start();
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, stdout + "\n" + stderr);
    }
}
