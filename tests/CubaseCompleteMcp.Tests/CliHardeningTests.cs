using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CubaseCompleteMcp.Core;

namespace CubaseCompleteMcp.Tests;

/// <summary>CLI upgrade/registration hardening: failures must not be reported as success or discard the previous setup.</summary>
public sealed class CliHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cbmcp-cli-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void UnregisterRemoveFailure_ReturnsNonZeroAndPreservesCodexConfig()
    {
        var (fakeDir, fakeEnv) = CreateFakeCodex();
        var codexHome = Path.Combine(_root, "codex-home");
        var stateRoot = Path.Combine(_root, "state");
        Directory.CreateDirectory(codexHome);
        var configPath = Path.Combine(codexHome, "config.toml");
        var original = new byte[] { 0x6f, 0x6c, 0x64, 0x0d, 0x0a };
        File.WriteAllBytes(configPath, original);
        fakeEnv["CODEX_HOME"] = codexHome;
        fakeEnv["CUBASE_COMPLETE_MCP_LOCAL_STATE"] = stateRoot;
        fakeEnv["FAKE_CODEX_REMOVE_FAIL"] = "1";

        var result = RunCli(fakeDir, fakeEnv, "unregister-codex");

        Assert.NotEqual(0, result.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(result.Stdout));
        Assert.Contains("simulated remove failure", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("did not unregister", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, File.ReadAllBytes(configPath));
        Assert.Single(Directory.GetFiles(Path.Combine(stateRoot, "registration-backups")));
    }

    [Fact]
    public void RegisterAddFailure_RestoresThePreviousCodexConfig()
    {
        var (fakeDir, fakeEnv) = CreateFakeCodex();
        var release = CreateRelease("next");
        var codexHome = Path.Combine(_root, "codex-home");
        var stateRoot = Path.Combine(_root, "state");
        Directory.CreateDirectory(codexHome);
        var configPath = Path.Combine(codexHome, "config.toml");
        var original = System.Text.Encoding.UTF8.GetBytes("old = \"cubase-complete\"\r\n");
        File.WriteAllBytes(configPath, original);
        fakeEnv["CODEX_HOME"] = codexHome;
        fakeEnv["CUBASE_COMPLETE_MCP_LOCAL_STATE"] = stateRoot;
        fakeEnv["FAKE_CODEX_ADD_FAIL"] = "1";
        fakeEnv["FAKE_CODEX_NEW_SERVER"] = Path.Combine(release, "CubaseCompleteMcp.Server.exe");

        var result = RunCli(fakeDir, fakeEnv, "register-codex", "--release", release);

        Assert.NotEqual(0, result.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(result.Stdout));
        Assert.Contains("simulated add failure", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("restored", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, File.ReadAllBytes(configPath));
        var log = File.ReadAllText(fakeEnv["FAKE_CODEX_LOG"]!);
        Assert.Contains("mcp get cubase-complete", log, StringComparison.Ordinal);
        Assert.Contains("mcp remove cubase-complete", log, StringComparison.Ordinal);
        Assert.Contains("mcp add cubase-complete", log, StringComparison.Ordinal);
    }

    [Fact]
    public void RegisterAddFailure_WhenNoPreviousConfigExisted_LeavesNoConfigBehind()
    {
        var (fakeDir, fakeEnv) = CreateFakeCodex();
        var release = CreateRelease("fresh");
        var codexHome = Path.Combine(_root, "codex-home");
        var stateRoot = Path.Combine(_root, "state");
        Directory.CreateDirectory(codexHome);
        fakeEnv["CODEX_HOME"] = codexHome;
        fakeEnv["CUBASE_COMPLETE_MCP_LOCAL_STATE"] = stateRoot;
        fakeEnv["FAKE_CODEX_ADD_FAIL"] = "1";
        fakeEnv["FAKE_CODEX_NEW_SERVER"] = Path.Combine(release, "CubaseCompleteMcp.Server.exe");

        var result = RunCli(fakeDir, fakeEnv, "register-codex", "--release", release);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("simulated add failure", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(codexHome, "config.toml")));
    }

    [Fact]
    public void RegisterSuccess_ReplacesTheRegistrationWithTheValidatedReleaseServer()
    {
        var (fakeDir, fakeEnv) = CreateFakeCodex();
        var release = CreateRelease("registered");
        var codexHome = Path.Combine(_root, "codex-home");
        var stateRoot = Path.Combine(_root, "state");
        Directory.CreateDirectory(codexHome);
        File.WriteAllText(Path.Combine(codexHome, "config.toml"), "old");
        var server = Path.Combine(release, "CubaseCompleteMcp.Server.exe");
        fakeEnv["CODEX_HOME"] = codexHome;
        fakeEnv["CUBASE_COMPLETE_MCP_LOCAL_STATE"] = stateRoot;
        fakeEnv["FAKE_CODEX_NEW_SERVER"] = server;

        var result = RunCli(fakeDir, fakeEnv, "register-codex", "--release", release);

        Assert.Equal(0, result.ExitCode);
        var json = JsonNode.Parse(result.Stdout)!;
        Assert.Equal("registered", json["action"]!.GetValue<string>());
        Assert.Contains(server, File.ReadAllText(Path.Combine(codexHome, "config.toml")), StringComparison.Ordinal);
    }

    [Fact]
    public void Doctor_UsesInstalledReceiptAndSelectedReleaseInsteadOfRepositoryArtifacts()
    {
        var release = CreateRelease("selected");
        var stateRoot = Path.Combine(_root, "state");
        var codexHome = Path.Combine(_root, "codex-home");
        Directory.CreateDirectory(codexHome);
        var receiptDriver = new string('a', 64);
        WriteReceipt(stateRoot, new string('d', 40), new string('e', 64), receiptDriver);

        var env = new Dictionary<string, string?>
        {
            ["CODEX_HOME"] = codexHome,
            ["CUBASE_COMPLETE_MCP_LOCAL_STATE"] = stateRoot
        };
        var result = RunCli(null, env, "doctor", "--release", release);

        Assert.Equal(0, result.ExitCode);
        var json = JsonNode.Parse(result.Stdout)!;
        Assert.Null(json["generated_driver_sha256"]);
        Assert.Null(json["active_driver_matches_generated"]);
        Assert.Equal("installation_receipt", json["driver_comparison_basis"]!.GetValue<string>());
        Assert.Equal(receiptDriver, json["expected_installed_driver_sha256"]!.GetValue<string>());
        Assert.NotNull(json["active_driver_matches_receipt"]);
        var expectedReleaseDriver = SHA256.HashData(File.ReadAllBytes(Path.Combine(release, "driver", "CBMCP_CompleteBridge.js")));
        Assert.Equal(Convert.ToHexString(expectedReleaseDriver).ToLowerInvariant(),
            json["selected_release_reference_driver_sha256"]!.GetValue<string>());
        var check = json["installation_check"]!;
        Assert.False(check["ok"]!.GetValue<bool>());
        Assert.False(check["release_identity_matches"]!.GetValue<bool>());
        Assert.NotNull(check["driver_file_matches"]);
        Assert.Contains(check["problems"]!.AsArray(),
            problem => problem!.GetValue<string>().Contains("REINSTALL_REQUIRED", StringComparison.Ordinal));
    }

    private (string Directory, Dictionary<string, string?> Environment) CreateFakeCodex()
    {
        var directory = Path.Combine(_root, "fake-bin");
        Directory.CreateDirectory(directory);
        var log = Path.Combine(_root, "fake-codex.log");
        var script = """
@echo off
setlocal EnableExtensions
echo %*>>"%FAKE_CODEX_LOG%"
if "%~1"=="mcp" if "%~2"=="get" goto get
if "%~1"=="mcp" if "%~2"=="remove" goto remove
if "%~1"=="mcp" if "%~2"=="add" goto add
goto bad

:get
if not exist "%CODEX_HOME%\config.toml" goto get_missing
type "%CODEX_HOME%\config.toml"
exit /b 0
:get_missing
>&2 echo no registration
exit /b 1

:remove
if defined FAKE_CODEX_REMOVE_FAIL goto remove_fail
if exist "%CODEX_HOME%\config.toml" del /q "%CODEX_HOME%\config.toml"
exit /b 0
:remove_fail
>&2 echo simulated remove failure
exit /b 1

:add
if defined FAKE_CODEX_ADD_FAIL goto add_fail
if not exist "%CODEX_HOME%" mkdir "%CODEX_HOME%"
>"%CODEX_HOME%\config.toml" echo %FAKE_CODEX_NEW_SERVER%
exit /b 0
:add_fail
>&2 echo simulated add failure
exit /b 1

:bad
>&2 echo unsupported fake codex command
exit /b 2
""";
        File.WriteAllText(Path.Combine(directory, "codex.cmd"), script.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        return (directory, new Dictionary<string, string?> { ["FAKE_CODEX_LOG"] = log });
    }

    private string CreateRelease(string name)
    {
        var release = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(release, "driver"));
        foreach (var file in new[] { "CubaseCompleteMcp.Server.dll", "CubaseCompleteMcp.Server.exe", "CubaseCompleteMcp.Broker.dll",
                     "CubaseCompleteMcp.Cli.dll", "CubaseCompleteMcp.Core.dll", "driver/CBMCP_CompleteBridge.js", "driver/command_catalog.json" })
            File.WriteAllText(Path.Combine(release, file.Replace('/', Path.DirectorySeparatorChar)), "content of " + file);
        ReleaseManifestService.Write(release, ReleaseManifestService.Build(release, "release-" + name, new string('b', 40), false,
            "Release", "8.0.301", "v24.11.1", "reference-build", new string('c', 64), new string('b', 40)));
        return release;
    }

    private static void WriteReceipt(string stateRoot, string candidate, string manifestSha, string driverSha)
    {
        var directory = Path.Combine(stateRoot, "installation-receipts");
        Directory.CreateDirectory(directory);
        var receipt = new InstallationReceipt(1, candidate, manifestSha, DateTimeOffset.UtcNow, new string('c', 64),
            driverSha, new string('d', 64), "receipt-driver-build", null, "redacted", "backup");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            WriteIndented = true
        };
        File.WriteAllText(Path.Combine(directory, "20261218-000000-receipt.json"), JsonSerializer.Serialize(receipt, options));
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(string? fakeCodexDirectory,
        IReadOnlyDictionary<string, string?> environment, params string[] arguments)
    {
        var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            ? "Debug" : "Release";
        var bin = Path.Combine(RepositoryPaths.Root, "src", "CubaseCompleteMcp.Cli", "bin", configuration);
        var cli = Directory.EnumerateFiles(bin, "CubaseCompleteMcp.Cli.dll", SearchOption.AllDirectories).First();
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (string.IsNullOrEmpty(dotnet) || !File.Exists(dotnet))
        {
            var candidate = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(directory => Path.Combine(directory.Trim('"'), "dotnet.exe"))
                .FirstOrDefault(File.Exists);
            dotnet = candidate ?? "dotnet";
        }
        var start = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(cli);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        var hostDirectory = Path.GetDirectoryName(dotnet) ?? string.Empty;
        start.Environment["PATH"] = fakeCodexDirectory is null ? hostDirectory
            : fakeCodexDirectory + Path.PathSeparator + hostDirectory;
        foreach (var name in new[] { "FAKE_CODEX_REMOVE_FAIL", "FAKE_CODEX_ADD_FAIL", "FAKE_CODEX_NEW_SERVER", "FAKE_CODEX_LOG" })
            start.Environment.Remove(name);
        foreach (var pair in environment)
        {
            if (pair.Value is null) start.Environment.Remove(pair.Key);
            else start.Environment[pair.Key] = pair.Value;
        }
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(60_000));
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
