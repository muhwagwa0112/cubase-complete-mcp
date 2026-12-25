// See https://aka.ms/new-console-template for more information
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CubaseCompleteMcp.Core;

var command = args.FirstOrDefault()?.ToLowerInvariant() ?? "help";
CubasePaths paths = null!;
try
{
    if (command is "help" or "--help" or "-h")
    {
        Console.WriteLine("Cubase Complete MCP CLI\n\n  generate [directory] [--catalog <Key Commands.xml>] [--source-sha <sha>]\n  release-manifest <payload-dir> --release-id <id> --candidate-sha <sha> --source-dirty <true|false> --dotnet-sdk <v> --node-version <v> --catalog <xml>\n  validate-release <release-dir> [--manifest-sha256 <hash>] [--allow-dirty]\n  backup [label]\n  restore <backup-directory> --confirm\n  setup [--deactivate-legacy]\n  doctor [--release <release-dir>]\n  cleanup-sessions --older-than-days <N> [--confirmation-id <ID>]\n  register-codex --release <release-dir> [--manifest-sha256 <hash>] [--validate-only] | --debug-server <dll>\n  unregister-codex");
        return;
    }
    paths = CubasePaths.Discover(FindRepositoryRoot());
    if (Environment.GetEnvironmentVariable("CUBASE_COMPLETE_MCP_LOCAL_STATE") is { Length: > 0 } stateOverride)
    {
        var state = Path.GetFullPath(stateOverride);
        paths = paths with { LocalStateRoot = state, BackupsRoot = Path.Combine(state, "backups") };
    }
    switch (command)
    {
        case "generate":
            Print(Generate(args.Skip(1).FirstOrDefault(value => !value.StartsWith("--", StringComparison.Ordinal))
                    ?? Path.Combine(paths.RepositoryRoot, "artifacts", "driver"),
                OptionValue(args, "--catalog"), OptionValue(args, "--source-sha")));
            break;
        case "release-manifest":
            Print(WriteReleaseManifest(args));
            break;
        case "validate-release":
            RequireArgument(args, 1, "validate-release <release-directory> [--manifest-sha256 <hash>] [--allow-dirty]");
            Print(DescribeRelease(ReleaseManifestService.Validate(args[1], new ReleaseValidationOptions(
                args.Contains("--allow-dirty", StringComparer.OrdinalIgnoreCase), OptionValue(args, "--manifest-sha256")))));
            break;
        case "backup":
            Print(new BackupService(paths).Create(args.Skip(1).FirstOrDefault() ?? "manual"));
            break;
        case "restore":
            RequireArgument(args, 1, "restore <backup-directory> --confirm");
            new BackupService(paths).Restore(args[1], args.Contains("--confirm", StringComparer.OrdinalIgnoreCase));
            Print(new { restored = Path.GetFullPath(args[1]) });
            break;
        case "setup":
            Print(Setup(args));
            break;
        case "doctor":
            Print(await DoctorAsync());
            break;
        case "cleanup-sessions":
            Print(CleanupSessions(args));
            break;
        case "register-codex":
            Print(RegisterCodex(false, args));
            break;
        case "unregister-codex":
            Print(RegisterCodex(true, args));
            break;
        default:
            throw new ArgumentException($"Unknown command '{command}'. Run with --help.");
    }
}
catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
    or ArgumentException or JsonException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "error", message = error.Message }, JsonOptions()));
    Environment.ExitCode = 1;
}

DriverGenerationResult Generate(string output, string? catalogPath = null, string? sourceSha = null)
{
    var catalog = KeyCommandCatalog.Load(catalogPath ?? paths.KeyCommandsFile);
    var identity = BuildIdentityService.Current();
    return new MidiRemoteDriverGenerator().Generate(catalog, Path.GetFullPath(output),
        sourceSha ?? identity.GitSha ?? "unversioned");
}

object WriteReleaseManifest(string[] input)
{
    RequireArgument(input, 1, "release-manifest <payload-dir> --release-id <id> --candidate-sha <sha> --source-dirty <true|false> --dotnet-sdk <v> --node-version <v> --catalog <xml>");
    string Required(string name) => OptionValue(input, name) ?? throw new ArgumentException($"{name} is required.");
    var payload = Path.GetFullPath(input[1]);
    var candidate = Required("--candidate-sha");
    // The source release carries a driver generated from the repository reference catalog, so its build ID is
    // reproducible; a user's local catalog is only used at installation time (see the installation receipt).
    var generated = Generate(Path.Combine(payload, "driver"), Required("--catalog"), candidate);
    var manifest = ReleaseManifestService.Build(payload, Required("--release-id"), candidate,
        bool.Parse(Required("--source-dirty")), "Release", Required("--dotnet-sdk"), Required("--node-version"),
        generated.DriverBuildId, generated.CatalogInputSha256, generated.GeneratorSourceSha);
    var path = ReleaseManifestService.Write(payload, manifest);
    return new
    {
        manifest = path, manifest_sha256 = ReleaseManifestService.HashFile(path), manifest.ReleaseId, manifest.CandidateGitSha,
        manifest.SourceDirty, file_count = manifest.Files.Count, manifest.DriverBuildId, manifest.CatalogInputSha256
    };
}

object DescribeRelease(ValidatedRelease release) => new
{
    status = "valid", release.Root, release.ManifestSha256, release.ServerPath, release.Manifest.ReleaseId,
    release.Manifest.CandidateGitSha, release.Manifest.SourceDirty, file_count = release.Manifest.Files.Count,
    release.Manifest.DriverBuildId, release.Manifest.PipeProtocolVersion, release.Manifest.DriverContractVersion
};

object Setup(string[] input)
{
    EnsureCubaseClosed("setup");
    var backup = new BackupService(paths).Create("pre-setup");
    var staging = Path.Combine(paths.LocalStateRoot, "staging", DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss"));
    var generated = Generate(staging);
    string? receipt = null;
    try
    {
        new BackupService(paths).InstallActiveDriver(staging);
        string? disabledLegacy = null;
        if (input.Contains("--deactivate-legacy", StringComparer.OrdinalIgnoreCase))
        {
            var legacy = Path.Combine(paths.LocalDriverRoot, "FIGStudio");
            if (Directory.Exists(legacy))
            {
                disabledLegacy = Path.Combine(paths.LocalStateRoot, "disabled", $"FIGStudio-{DateTimeOffset.Now:yyyyMMdd-HHmmss}");
                MoveDirectoryAcrossVolumes(legacy, disabledLegacy);
            }
        }
        receipt = WriteInstallationReceipt(generated, backup.Root);
        return new { installed = paths.ActiveDriverDirectory, backup, generated, installation_receipt = receipt, disabled_legacy = disabledLegacy,
            next_step = "Restart Cubase so MIDI Remote loads the new driver, then run doctor to compare the loaded driver build ID with this receipt." };
    }
    catch
    {
        if (receipt is not null && File.Exists(receipt))
        {
            try { File.Delete(receipt); } catch (IOException) { }
        }
        new BackupService(paths).Restore(backup.Root, true);
        throw;
    }
}

static void MoveDirectoryAcrossVolumes(string source, string destination)
{
    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    var sourceRoot = Path.GetPathRoot(Path.GetFullPath(source));
    var destinationRoot = Path.GetPathRoot(Path.GetFullPath(destination));
    if (string.Equals(sourceRoot, destinationRoot, StringComparison.OrdinalIgnoreCase))
    {
        try
        {
            Directory.Move(source, destination);
            return;
        }
        catch (IOException error) when (error.HResult == unchecked((int)0x80070011)) // ERROR_NOT_SAME_DEVICE (e.g. NTFS mount point)
        {
        }
    }
    try
    {
        BackupService.CopyDirectory(source, destination, overwrite: false);
    }
    catch
    {
        if (Directory.Exists(destination))
        {
            try { Directory.Delete(destination, true); } catch (IOException) { }
        }
        throw;
    }
    Directory.Delete(source, true);
}

string WriteInstallationReceipt(DriverGenerationResult generated, string backupRoot)
{
    var identity = BuildIdentityService.Current();
    var manifestPath = Path.Combine(AppContext.BaseDirectory, ReleaseManifestService.ManifestFileName);
    var installedDriver = Path.Combine(paths.ActiveDriverDirectory, MidiRemoteDriverGenerator.DriverFileName);
    var installedCatalog = Path.Combine(paths.ActiveDriverDirectory, MidiRemoteDriverGenerator.CatalogFileName);
    var receipt = new InstallationReceipt(1, identity.GitSha ?? "unversioned",
        File.Exists(manifestPath) ? ReleaseManifestService.HashFile(manifestPath) : "development-build",
        DateTimeOffset.UtcNow, generated.CatalogInputSha256, HashFile(installedDriver) ?? string.Empty,
        HashFile(installedCatalog) ?? string.Empty, generated.DriverBuildId, null,
        "%USERPROFILE%/Documents/Steinberg/Cubase/MIDI Remote/Driver Scripts/Local/CBMCP/CompleteBridge",
        Path.GetFileName(backupRoot));
    var directory = Path.Combine(paths.LocalStateRoot, "installation-receipts");
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{generated.DriverBuildId[..12]}.json");
    File.WriteAllText(path, JsonSerializer.Serialize(receipt, JsonOptions()));
    return path;
}

async Task<object> DoctorAsync()
{
    BrokerResponse? brokerStatus = null;
    string? brokerError = null;
    try
    {
        await using var client = new BrokerClient();
        brokerStatus = await client.SendAsync(new BrokerRequest(Guid.NewGuid().ToString("N"), "diagnostics"));
    }
    catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException)
    {
        brokerError = error.Message;
    }
    var versionOverride = Environment.GetEnvironmentVariable(CubaseInstallationResolver.VersionEnvironmentVariable);
    var process = CubaseInstallationResolver.FindLatestRunningProcess(versionOverride);
    using (process)
    {
        KeyCommandCatalog? catalog = null;
        string? keyCommandsError = null;
        if (File.Exists(paths.KeyCommandsFile))
        {
            try { catalog = KeyCommandCatalog.Load(paths.KeyCommandsFile); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                keyCommandsError = error.Message;
            }
        }
        ValidatedRelease? release = null;
        string? releaseError = null;
        var releaseOption = OptionValue(args, "--release");
        if (releaseOption is null) releaseError = "No --release <directory> was given; releases are never auto-selected by timestamp.";
        else
        {
            try { release = ReleaseManifestService.Validate(releaseOption); }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException) { releaseError = error.Message; }
        }
        var registeredCommand = GetRegisteredCodexCommand();
        var activeDriverScript = Path.Combine(paths.ActiveDriverDirectory, "CBMCP_CompleteBridge.js");
        var activeDriverHash = HashFile(activeDriverScript);
        var releaseReferenceDriver = release?.Manifest.Files.FirstOrDefault(file => file.Role == ReleaseRoles.DriverScript);
        var latestReceipt = LatestInstallationReceipt();
        var installationCheck = InstallationCheckFor(latestReceipt, activeDriverHash, brokerStatus, release);
        var serverProcesses = RuntimeProcesses("CubaseCompleteMcp.Server", release?.Manifest.ReleaseId);
        var brokerProcesses = RuntimeProcesses("CubaseCompleteMcp.Broker", release?.Manifest.ReleaseId);
        var clientIdentity = BuildIdentityService.Current();
        return new
        {
            product = CubaseConstants.ProductName,
            cubase_running = process is not null,
            cubase_version = process is null ? null : CubaseInstallationResolver.TryReadProcessVersion(process),
            key_commands = catalog?.Commands.Count ?? 0,
            key_command_categories = catalog?.CategoryCount ?? 0,
            key_commands_error = keyCommandsError,
            active_driver = Directory.Exists(paths.ActiveDriverDirectory),
            active_driver_sha256 = activeDriverHash,
            driver_comparison_basis = "installation_receipt",
            expected_installed_driver_sha256 = latestReceipt?.InstalledDriverSha256,
            active_driver_matches_receipt = installationCheck.DriverFileMatches,
            selected_release_reference_driver_sha256 = releaseReferenceDriver?.Sha256,
            legacy_driver = Directory.Exists(Path.Combine(paths.LocalDriverRoot, "FIGStudio")),
            selected_release_id = release?.Manifest.ReleaseId,
            selected_release_git_sha = release?.Manifest.GitSha,
            selected_release_source_dirty = release?.Manifest.SourceDirty,
            selected_release_server = release?.ServerPath,
            release_error = releaseError,
            codex_registered_server = registeredCommand,
            codex_registration_matches_release = release is not null && PathsEqualSafe(registeredCommand, release.ServerPath),
            selected_release_manifest_sha256 = release?.ManifestSha256,
            requesting_client_release_id = clientIdentity.ReleaseId,
            active_broker_release_id = brokerStatus?.Data?["broker_release_id"]?.GetValue<string>(),
            active_broker_path = brokerStatus?.Data?["broker_executable_path"]?.GetValue<string>(),
            running_server_processes = serverProcesses,
            running_broker_processes = brokerProcesses,
            stale_server_processes = serverProcesses.Where(item => item.IsStale).ToArray(),
            latest_installation_receipt = latestReceipt,
            installation_check = installationCheck,
            loaded_driver_build_id = brokerStatus?.Data?["status"]?["data"]?["driver_build_id"]?.GetValue<string>(),
            loaded_driver_contract_version = brokerStatus?.Data?["status"]?["data"]?["driver_contract_version"]?.ToJsonString(),
            paths,
            broker_status = brokerStatus,
            broker_error = brokerError
        };
    }
}

InstallationCheckResult InstallationCheckFor(InstallationReceipt? receipt, string? activeDriverHash,
    BrokerResponse? brokerStatus, ValidatedRelease? release)
{
    if (receipt is null)
        return new InstallationCheckResult(false, false, false, false, ["No installation receipt exists; run setup."]);
    var status = brokerStatus?.Data?["status"]?["data"];
    var contract = status?["driver_contract_version"] is { } node && int.TryParse(node.ToJsonString(), out var parsed) ? (int?)parsed : null;
    return InstallationCheck.Evaluate(receipt, activeDriverHash, status?["driver_build_id"]?.GetValue<string>(), contract,
        release?.ManifestSha256, release?.Manifest.CandidateGitSha);
}

InstallationReceipt? LatestInstallationReceipt()
{
    var directory = Path.Combine(paths.LocalStateRoot, "installation-receipts");
    if (!Directory.Exists(directory)) return null;
    var latest = Directory.EnumerateFiles(directory, "*.json").OrderByDescending(path => path, StringComparer.Ordinal).FirstOrDefault();
    return latest is null ? null : JsonSerializer.Deserialize<InstallationReceipt>(File.ReadAllText(latest), JsonOptions());
}

object CleanupSessions(string[] input)
{
    var daysText = OptionValue(input, "--older-than-days")
        ?? throw new ArgumentException("Usage: cleanup-sessions --older-than-days <N> [--confirmation-id <ID>]");
    if (!int.TryParse(daysText, out var days)) throw new ArgumentException("--older-than-days must be an integer.");
    var confirmationId = OptionValue(input, "--confirmation-id");
    var service = new SessionCleanupService(paths.LocalStateRoot);
    if (confirmationId is null)
    {
        var proposal = service.Preview(days);
        return new
        {
            status = "requires_confirmation",
            proposal.ConfirmationId,
            proposal.Cutoff,
            proposal.ExpiresAt,
            session_count = proposal.Candidates.Length,
            file_count = proposal.Candidates.Sum(candidate => candidate.FileCount),
            total_bytes = proposal.Candidates.Sum(candidate => candidate.Bytes),
            proposal.Candidates,
            warning = "Only session-scoped composition documents and their renders are permanently deleted. Re-run with the same older-than-days and confirmation-id within five minutes."
        };
    }
    var result = service.Commit(days, confirmationId);
    return new { status = "deleted", result.ConfirmationId, result.DeletedSessions, result.DeletedFiles, result.DeletedBytes };
}

object RegisterCodex(bool remove, string[] input)
{
    if (!remove && input.Contains("--validate-only", StringComparer.OrdinalIgnoreCase))
    {
        // Validation only: no Codex call and no configuration write.
        var releaseRoot = OptionValue(input, "--release") ?? throw new ArgumentException("--release <release-directory> is required.");
        var validated = ReleaseManifestService.Validate(releaseRoot, new ReleaseValidationOptions(false, OptionValue(input, "--manifest-sha256")));
        return new { action = "validated_only", configuration_written = false, release = DescribeRelease(validated) };
    }
    var codex = FindExecutable("codex.cmd") ?? FindExecutable("codex.exe")
        ?? throw new FileNotFoundException("codex command was not found on PATH.");
    var previous = RunCodex(codex, ["mcp", "get", CubaseConstants.ServerName], allowFailure: true);
    var backupDirectory = Path.Combine(paths.LocalStateRoot, "registration-backups");
    Directory.CreateDirectory(backupDirectory);
    var backupPath = Path.Combine(backupDirectory, $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{CubaseConstants.ServerName}.txt");
    File.WriteAllText(backupPath, previous.ExitCode == 0 ? previous.Output : "(no previous registration)");
    if (remove)
    {
        var snapshot = CaptureCodexConfig();
        var removed = RunCodex(codex, ["mcp", "remove", CubaseConstants.ServerName], allowFailure: true);
        if (CodexReportedFailure(removed))
        {
            var failure = new InvalidOperationException($"Codex did not unregister '{CubaseConstants.ServerName}': {DescribeCodexResult(removed)}");
            throw RestoreCodexAfterFailure(snapshot, failure);
        }
        return new { action = "unregistered", name = CubaseConstants.ServerName, previous_registration_backup = backupPath, output = removed.Output.Trim() };
    }

    string server;
    ValidatedRelease? release = null;
    if (OptionValue(input, "--debug-server") is { } debugServer)
    {
        // Development registration: explicit build output only, reported as such.
        server = Path.GetFullPath(debugServer);
        if (!File.Exists(server)) throw new FileNotFoundException("The --debug-server file does not exist.", server);
    }
    else
    {
        var releaseRoot = OptionValue(input, "--release") ?? throw new ArgumentException(
            "--release <release-directory> is required; the newest timestamp is never selected automatically.");
        release = ReleaseManifestService.Validate(releaseRoot, new ReleaseValidationOptions(false, OptionValue(input, "--manifest-sha256")));
        server = release.ServerPath;
    }

    var previousConfig = CaptureCodexConfig();
    var removedExisting = RunCodex(codex, ["mcp", "remove", CubaseConstants.ServerName], allowFailure: true);
    if (previous.ExitCode == 0 && CodexReportedFailure(removedExisting))
    {
        var failure = new InvalidOperationException(
            $"Codex could not remove the previous '{CubaseConstants.ServerName}' registration: {DescribeCodexResult(removedExisting)}");
        throw RestoreCodexAfterFailure(previousConfig, failure);
    }
    var arguments = server.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
        ? new[] { "mcp", "add", CubaseConstants.ServerName, "--", "dotnet", server }
        : new[] { "mcp", "add", CubaseConstants.ServerName, "--", server };
    try
    {
        var added = RunCodex(codex, arguments);
        if (CodexReportedFailure(added))
            throw new InvalidOperationException($"Codex did not register '{CubaseConstants.ServerName}': {DescribeCodexResult(added)}");
        return new
        {
            action = release is null ? "registered_debug_build" : "registered", name = CubaseConstants.ServerName, server,
            release_id = release?.Manifest.ReleaseId, git_sha = release?.Manifest.CandidateGitSha, manifest_sha256 = release?.ManifestSha256,
            previous_registration_backup = backupPath, activation_pending_new_task = true,
            stale_server_processes = RuntimeProcesses("CubaseCompleteMcp.Server", release?.Manifest.ReleaseId)
                .Where(item => item.IsStale).ToArray(),
            output = added.Output.Trim()
        };
    }
    catch (Exception error)
    {
        throw RestoreCodexAfterFailure(previousConfig, error);
    }
}

(string Path, byte[]? Bytes) CaptureCodexConfig()
{
    var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
    if (string.IsNullOrWhiteSpace(codexHome))
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile))
            throw new InvalidOperationException("Cannot locate the Codex configuration directory. Set CODEX_HOME and retry.");
        codexHome = Path.Combine(profile, ".codex");
    }
    var path = Path.Combine(Path.GetFullPath(codexHome), "config.toml");
    return (path, File.Exists(path) ? File.ReadAllBytes(path) : null);
}

void RestoreCodexConfig((string Path, byte[]? Bytes) snapshot)
{
    if (snapshot.Bytes is null)
    {
        if (File.Exists(snapshot.Path)) File.Delete(snapshot.Path);
        return;
    }
    Directory.CreateDirectory(Path.GetDirectoryName(snapshot.Path)!);
    var temporary = snapshot.Path + ".cbmcp-restore-" + Guid.NewGuid().ToString("N");
    try
    {
        File.WriteAllBytes(temporary, snapshot.Bytes);
        File.Move(temporary, snapshot.Path, overwrite: true);
    }
    finally
    {
        if (File.Exists(temporary)) File.Delete(temporary);
    }
}

Exception RestoreCodexAfterFailure((string Path, byte[]? Bytes) snapshot, Exception failure)
{
    try
    {
        RestoreCodexConfig(snapshot);
        return new InvalidOperationException($"{failure.Message} The previous Codex configuration was restored.", failure);
    }
    catch (Exception restoreError)
    {
        return new InvalidOperationException(
            $"{failure.Message} The previous Codex configuration could not be restored: {restoreError.Message}",
            new AggregateException(failure, restoreError));
    }
}

static bool CodexReportedFailure((int ExitCode, string Output, string Error) result) =>
    result.ExitCode != 0;

static string DescribeCodexResult((int ExitCode, string Output, string Error) result)
{
    var detail = !string.IsNullOrWhiteSpace(result.Error) ? result.Error.Trim()
        : !string.IsNullOrWhiteSpace(result.Output) ? result.Output.Trim()
        : "no diagnostic output";
    return $"exit {result.ExitCode}: {detail}";
}

(int ExitCode, string Output, string Error) RunCodex(string executable, string[] arguments, bool allowFailure = false)
{
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Codex CLI.");
    var stdoutTask = process.StandardOutput.ReadToEndAsync();
    var stderrTask = process.StandardError.ReadToEndAsync();
    if (!process.WaitForExit(60_000))
    {
        process.Kill(entireProcessTree: true);
        throw new InvalidOperationException("The Codex CLI did not finish within 60 seconds.");
    }
    var stdout = stdoutTask.GetAwaiter().GetResult();
    var stderr = stderrTask.GetAwaiter().GetResult();
    if (!allowFailure && process.ExitCode != 0) throw new InvalidOperationException($"Codex command failed: {stderr.Trim()}");
    return (process.ExitCode, stdout, stderr);
}

string? GetRegisteredCodexCommand()
{
    var codex = FindExecutable("codex.cmd") ?? FindExecutable("codex.exe");
    if (codex is null) return null;
    var jsonResult = RunCodex(codex, ["mcp", "get", "--json", CubaseConstants.ServerName], allowFailure: true);
    if (jsonResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(jsonResult.Output))
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonResult.Output);
            var root = doc.RootElement;
            var transport = root.TryGetProperty("transport", out var t) && t.ValueKind == JsonValueKind.Object ? t : root;
            if (transport.TryGetProperty("command", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String)
            {
                var cmd = cmdProp.GetString()?.Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(cmd))
                {
                    var name = Path.GetFileName(cmd);
                    if ((name.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                         || name.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                        && transport.TryGetProperty("args", out var argsProp) && argsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var arg in argsProp.EnumerateArray())
                        {
                            if (arg.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(arg.GetString()))
                                return arg.GetString()!.Trim();
                        }
                    }
                    return cmd;
                }
            }
        }
        catch (JsonException) { }
    }
    var result = RunCodex(codex, ["mcp", "get", CubaseConstants.ServerName], allowFailure: true);
    if (result.ExitCode != 0) return null;
    var lines = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Trim())
        .ToArray();
    var commandLine = lines.FirstOrDefault(line => line.StartsWith("command:", StringComparison.OrdinalIgnoreCase))
        ?["command:".Length..].Trim().Trim('"');
    if (string.IsNullOrWhiteSpace(commandLine)) return null;
    var fileName = Path.GetFileName(commandLine);
    if (fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
    {
        var argsLine = lines.FirstOrDefault(line => line.StartsWith("args:", StringComparison.OrdinalIgnoreCase))
            ?["args:".Length..].Trim();
        var dll = ExtractServerArg(argsLine);
        if (!string.IsNullOrWhiteSpace(dll)) return dll;
    }
    return commandLine;
}

static string? ExtractServerArg(string? argsLine)
{
    if (string.IsNullOrWhiteSpace(argsLine)) return null;
    var trimmed = argsLine.Trim();
    if (trimmed == "-") return null;
    if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
    {
        try
        {
            var items = JsonSerializer.Deserialize<string[]>(trimmed);
            return items?.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item));
        }
        catch (JsonException) { }
    }
    if (trimmed.StartsWith('"'))
    {
        var closing = trimmed.IndexOf('"', 1);
        return closing > 1 ? trimmed[1..closing] : trimmed.Trim('"');
    }
    // Plain unquoted codex text output joins args with spaces; preserve spaces inside a .dll path when present.
    var dllIndex = trimmed.IndexOf(".dll", StringComparison.OrdinalIgnoreCase);
    if (dllIndex > 0)
    {
        var end = dllIndex + 4;
        if (end == trimmed.Length || char.IsWhiteSpace(trimmed[end]))
            return trimmed[..end].Trim();
    }
    return trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
}

static bool PathsEqualSafe(string? left, string? right)
{
    if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
    try
    {
        return Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    }
    catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
    {
        return false;
    }
}

static string? ReadReleaseIdBeside(string? executable)
{
    if (string.IsNullOrWhiteSpace(executable)) return null;
    var directory = Path.GetDirectoryName(executable);
    if (string.IsNullOrWhiteSpace(directory)) return null;
    var manifestPath = Path.Combine(directory, ReleaseManifestService.ManifestFileName);
    if (File.Exists(manifestPath))
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<ReleaseManifest>(File.ReadAllText(manifestPath).TrimStart('\uFEFF'), PipeProtocol.JsonOptions);
            if (!string.IsNullOrWhiteSpace(manifest?.ReleaseId)) return manifest.ReleaseId;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
    }
    return Path.GetFileName(directory);
}

static string? HashFile(string path)
{
    if (!File.Exists(path)) return null;
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
}

static RuntimeProcessInfo[] RuntimeProcesses(string processName, string? currentReleaseId)
{
    var output = new List<RuntimeProcessInfo>();
    foreach (var process in Process.GetProcessesByName(processName))
    {
        using (process)
        {
            string? executable = null;
            try { executable = process.MainModule?.FileName; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            var releaseId = ReadReleaseIdBeside(executable);
            var stale = !string.IsNullOrWhiteSpace(currentReleaseId)
                && !string.Equals(releaseId, currentReleaseId, StringComparison.Ordinal);
            output.Add(new RuntimeProcessInfo(process.Id, executable, releaseId, stale));
        }
    }
    return output.ToArray();
}

static string? OptionValue(string[] values, string name)
{
    var index = Array.FindIndex(values, value => value.Equals(name, StringComparison.OrdinalIgnoreCase));
    return index >= 0 && index + 1 < values.Length ? values[index + 1] : null;
}

void EnsureCubaseClosed(string operation)
{
    if (CubaseInstallationResolver.IsAnyProcessRunning())
        throw new InvalidOperationException($"Close Cubase before {operation}; its preferences and MIDI Remote scripts are preserved until then.");
}

static string? FindExecutable(string name)
{
    foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                 .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
    {
        var candidate = Path.Combine(directory.Trim('"'), name);
        if (File.Exists(candidate)) return candidate;
    }
    return null;
}

static string FindRepositoryRoot()
{
    var current = new DirectoryInfo(Environment.CurrentDirectory);
    while (current is not null)
    {
        if (File.Exists(Path.Combine(current.FullName, "CubaseCompleteMcp.sln"))) return current.FullName;
        current = current.Parent;
    }
    return Environment.CurrentDirectory;
}

static void RequireArgument(string[] values, int index, string usage)
{
    if (values.Length <= index) throw new ArgumentException($"Usage: {usage}");
}

static JsonSerializerOptions JsonOptions() => new(JsonSerializerDefaults.Web)
{
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    WriteIndented = true
};

static void Print<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, JsonOptions()));

sealed record RuntimeProcessInfo(int ProcessId, string? ExecutablePath, string? ReleaseId, bool IsStale);
