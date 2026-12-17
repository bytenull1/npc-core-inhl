using System;
using System.Diagnostics;
using System.IO;
using INHL.EntrypointPatcher;
using Mono.Cecil;
using Xunit;

namespace EntrypointChecks;

public sealed class CrossPlatformChecks
{
    private static readonly string RepoRoot =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    [Fact]
    public void DiscoversCrossPlatformLayouts()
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
    public void MacBundleResolvesPluginsAndCore()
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
