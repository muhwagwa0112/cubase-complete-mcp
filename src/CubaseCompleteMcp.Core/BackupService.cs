using System.Security.Cryptography;
using System.Text.Json;

namespace CubaseCompleteMcp.Core;

public sealed record BackupResult(string Root, int FileCount, long TotalBytes, string ManifestPath);

public sealed class BackupService
{
    private readonly CubasePaths paths;
    private readonly Func<bool> _isCubaseRunning;

    public BackupService(CubasePaths paths, Func<bool>? isCubaseRunning = null)
    {
        this.paths = paths;
        _isCubaseRunning = isCubaseRunning ?? CubaseInstallationResolver.IsAnyProcessRunning;
    }

    public BackupResult Create(string label = "manual")
    {
        var safeLabel = new string(label.Where(character => char.IsLetterOrDigit(character) || character is '-' or '_').ToArray());
        if (string.IsNullOrWhiteSpace(safeLabel))
        {
            safeLabel = "manual";
        }

        var baseRoot = Path.Combine(paths.BackupsRoot, $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{safeLabel}");
        var root = baseRoot;
        for (var suffix = 1; Directory.Exists(root); suffix++)
        {
            root = $"{baseRoot}-{suffix}";
        }
        Directory.CreateDirectory(root);
        var preferencesFolder = PreferencesFolderName(paths.CubasePreferences);
        var legacyRoot = Path.GetFullPath(Path.Combine(paths.LocalDriverRoot, "FIGStudio"));
        var components = new
        {
            cubase_preferences = Directory.Exists(paths.CubasePreferences),
            complete_driver = Directory.Exists(paths.ActiveDriverDirectory),
            legacy_driver = Directory.Exists(legacyRoot),
            user_settings = Directory.Exists(paths.UserSettingsRoot)
        };
        CopyDirectory(paths.CubasePreferences, Path.Combine(root, preferencesFolder));
        CopyDirectory(paths.ActiveDriverDirectory, Path.Combine(root, "MIDI Remote", "Local", CubaseConstants.DeviceVendor, CubaseConstants.DeviceName));
        CopyDirectory(legacyRoot, Path.Combine(root, "MIDI Remote", "Local", "FIGStudio"));
        CopyDirectory(paths.UserSettingsRoot, Path.Combine(root, "MIDI Remote", "User Settings"));

        var manifestPath = Path.Combine(root, "manifest.json");
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !Path.GetFullPath(path).Equals(manifestPath, StringComparison.OrdinalIgnoreCase))
            .Select(path => new
            {
                path = Path.GetRelativePath(root, path).Replace('\\', '/'),
                bytes = new FileInfo(path).Length,
                sha256 = HashFile(path)
            })
            .OrderBy(item => item.path, StringComparer.Ordinal)
            .ToArray();
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            schema_version = 2,
            created_at = DateTimeOffset.Now,
            machine = Environment.MachineName,
            user = Environment.UserName,
            components,
            cubase_preferences_folder = preferencesFolder,
            files
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        using (ValidateManifest(root, manifestPath))
        {
            // Creation is not complete unless the written manifest covers exactly the files in this backup.
        }

        return new BackupResult(root, files.Length, files.Sum(static file => file.bytes), manifestPath);
    }

    public void Restore(string backupRoot, bool confirmed)
    {
        if (!confirmed)
        {
            throw new InvalidOperationException("Restore requires explicit confirmation.");
        }

        backupRoot = Path.GetFullPath(backupRoot);
        var manifest = Path.Combine(backupRoot, "manifest.json");
        if (!File.Exists(manifest))
        {
            throw new InvalidDataException("Backup manifest.json is missing.");
        }

        using var manifestDocument = ValidateManifest(backupRoot, manifest);
        if (!manifestDocument.RootElement.TryGetProperty("schema_version", out var schemaVersion)
            || schemaVersion.ValueKind != JsonValueKind.Number
            || !schemaVersion.TryGetInt32(out var version)
            || version < 2
            || !manifestDocument.RootElement.TryGetProperty("components", out var components)
            || components.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Backup schema v2 with component presence metadata is required for an exact restore.");
        }

        var preferencesFolder = ResolvePreferencesBackupFolder(backupRoot, manifestDocument.RootElement, paths.CubasePreferences);
        var plan = new (string Source, string Destination, bool Existed)[]
        {
            (Path.Combine(backupRoot, preferencesFolder), paths.CubasePreferences, ReadComponentFlag(components, "cubase_preferences")),
            (Path.Combine(backupRoot, "MIDI Remote", "Local", "FIGStudio"), Path.Combine(paths.LocalDriverRoot, "FIGStudio"), ReadComponentFlag(components, "legacy_driver")),
            (Path.Combine(backupRoot, "MIDI Remote", "Local", CubaseConstants.DeviceVendor, CubaseConstants.DeviceName), paths.ActiveDriverDirectory, ReadComponentFlag(components, "complete_driver")),
            (Path.Combine(backupRoot, "MIDI Remote", "User Settings"), paths.UserSettingsRoot, ReadComponentFlag(components, "user_settings"))
        };
        foreach (var (source, destination, existed) in plan)
        {
            EnsureKnownRestoreTarget(Path.GetFullPath(destination));
            if (existed && !Directory.Exists(source))
                throw new InvalidDataException($"Backup component is missing: {source}");
        }
        if (_isCubaseRunning())
        {
            throw new InvalidOperationException("Close Cubase before restoring its preferences or MIDI Remote scripts.");
        }

        RestoreComponentsAtomically(plan);
    }

    public void InstallActiveDriver(string sourceDirectory)
    {
        if (_isCubaseRunning())
            throw new InvalidOperationException("Close Cubase before installing the MIDI Remote driver.");
        sourceDirectory = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(sourceDirectory))
            throw new DirectoryNotFoundException($"Generated driver directory is missing: {sourceDirectory}");
        RestoreComponent(sourceDirectory, paths.ActiveDriverDirectory, true);
    }

    private static string PreferencesFolderName(string preferencesPath)
    {
        var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(preferencesPath)));
        if (string.IsNullOrWhiteSpace(folder))
            throw new InvalidOperationException("The selected Cubase preferences path has no folder name to record in the backup.");
        return folder;
    }

    private static string ResolvePreferencesBackupFolder(string backupRoot, JsonElement manifest, string destinationPreferences)
    {
        var preferred = PreferencesFolderName(destinationPreferences);
        if (manifest.TryGetProperty("cubase_preferences_folder", out var stored))
        {
            if (stored.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Backup manifest has a non-string cubase_preferences_folder.");
            var name = stored.GetString();
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || Path.IsPathRooted(name)
                || Path.GetFileName(name) != name)
                throw new InvalidDataException("Backup manifest has an invalid cubase_preferences_folder.");
            if (!string.Equals(name, preferred, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Backup targets preferences folder '{name}', which does not match active target '{preferred}'. " +
                    $"Set {CubaseInstallationResolver.VersionEnvironmentVariable} to restore into the matching version.");
            return name;
        }

        // Backups made before version-neutral paths stored the selected preferences under a version-named directory
        // without a manifest field. Prefer that exact name, then the numerically newest such directory.
        var candidates = new List<CubaseVersionInfo>();
        foreach (var directory in Directory.EnumerateDirectories(backupRoot, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(directory);
            if (!string.IsNullOrWhiteSpace(name)
                && CubaseInstallationResolver.TryParsePreferencesFolderName(name, out var version))
                candidates.Add(version);
        }
        var exact = candidates.FirstOrDefault(version => version.PreferencesFolderName.Equals(preferred, StringComparison.OrdinalIgnoreCase));
        return (exact ?? candidates.OrderByDescending(version => version).FirstOrDefault())?.PreferencesFolderName
            ?? preferred;
    }

    private static JsonDocument ValidateManifest(string root, string manifestPath)
    {
        root = Path.GetFullPath(root);
        manifestPath = Path.GetFullPath(manifestPath);
        RejectReparse(root, root);
        RejectReparse(root, manifestPath);
        var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        try
        {
            if (!document.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Backup manifest does not contain a files array.");
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var item in files.EnumerateArray())
            {
                var relative = item.GetProperty("path").GetString() ?? throw new InvalidDataException("Manifest file path is null.");
                var normalized = relative.Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(normalized) || !listed.Add(normalized))
                    throw new InvalidDataException($"Backup manifest has an empty or duplicate file path: {relative}");
                var candidate = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
                if (candidate.Equals(manifestPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Backup manifest must not list itself.");
                if (!candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
                    throw new InvalidDataException($"Backup file is missing or escapes the backup root: {relative}");
                RejectReparse(root, candidate);
                var expected = item.GetProperty("sha256").GetString() ?? throw new InvalidDataException("Manifest hash is null.");
                var actual = HashFile(candidate);
                if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(actual),
                        System.Text.Encoding.ASCII.GetBytes(expected.ToLowerInvariant())))
                    throw new InvalidDataException($"Backup hash mismatch: {relative}");
            }

            var actualFiles = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(path => !Path.GetFullPath(path).Equals(manifestPath, StringComparison.OrdinalIgnoreCase))
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unlisted = actualFiles.Except(listed, StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.Ordinal).ToArray();
            if (unlisted.Length > 0)
                throw new InvalidDataException($"Backup contains files the manifest does not list: {string.Join(", ", unlisted.Take(5))}");
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static bool ReadComponentFlag(JsonElement components, string name)
    {
        if (!components.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException($"Backup manifest components.{name} is missing or not a boolean.");
        return value.GetBoolean();
    }

    private static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void RejectReparse(string root, string path)
    {
        var current = File.Exists(path) ? (FileSystemInfo)new FileInfo(path) : new DirectoryInfo(path);
        var normalizedRoot = root.TrimEnd('\\', '/');
        while (current is not null)
        {
            if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"Backup paths must not be symbolic links or reparse points: {current.FullName}");
            if (string.Equals(current.FullName.TrimEnd('\\', '/'), normalizedRoot, StringComparison.OrdinalIgnoreCase)) break;
            current = current is FileInfo file ? file.Directory : ((DirectoryInfo)current).Parent;
        }
    }

    private void RestoreComponentsAtomically(IReadOnlyList<(string Source, string Destination, bool Existed)> components)
    {
        var displaced = new List<(string Destination, string? DisplacedPath)>(components.Count);
        try
        {
            foreach (var (source, rawDestination, existed) in components)
            {
                var destination = Path.GetFullPath(rawDestination);
                EnsureKnownRestoreTarget(destination);
                string? displacedPath = null;
                if (Directory.Exists(destination))
                {
                    displacedPath = destination + ".cbmcp-restore-" + Guid.NewGuid().ToString("N");
                    Directory.Move(destination, displacedPath);
                }
                displaced.Add((destination, displacedPath));
                if (existed)
                {
                    if (!Directory.Exists(source)) throw new InvalidDataException($"Backup component is missing: {source}");
                    CopyDirectory(source, destination, overwrite: false);
                }
            }
        }
        catch (Exception originalError)
        {
            var rollbackErrors = new List<Exception>();
            for (var index = displaced.Count - 1; index >= 0; index--)
            {
                var (destination, displacedPath) = displaced[index];
                try
                {
                    if (Directory.Exists(destination)) Directory.Delete(destination, true);
                    if (displacedPath is not null && Directory.Exists(displacedPath)) Directory.Move(displacedPath, destination);
                }
                catch (Exception rollbackError)
                {
                    rollbackErrors.Add(rollbackError);
                }
            }
            if (rollbackErrors.Count > 0)
            {
                rollbackErrors.Insert(0, originalError);
                throw new AggregateException("Restore failed and one or more rollback steps could not complete.", rollbackErrors);
            }
            throw;
        }

        // Post-commit cleanup runs outside the rollback try/catch: once all components are restored,
        // a locked displaced directory must never trigger rollback or wipe the newly restored target.
        foreach (var (_, displacedPath) in displaced)
        {
            if (displacedPath is null || !Directory.Exists(displacedPath)) continue;
            try { Directory.Delete(displacedPath, true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private void RestoreComponent(string source, string destination, bool existed) =>
        RestoreComponentsAtomically([(source, destination, existed)]);

    private void EnsureKnownRestoreTarget(string target)
    {
        var allowed = new[]
        {
            paths.CubasePreferences,
            paths.ActiveDriverDirectory,
            Path.Combine(paths.LocalDriverRoot, "FIGStudio"),
            paths.UserSettingsRoot
        }.Select(Path.GetFullPath);
        if (!allowed.Contains(target, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Refusing to restore an unknown target: {target}");
    }

    public static void CopyDirectory(string source, string destination, bool overwrite = false)
    {
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        if (!Directory.Exists(source))
        {
            return;
        }

        Directory.CreateDirectory(destination);
        RejectReparse(source, source);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            RejectReparse(source, directory);
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            RejectReparse(source, file);
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite);
        }
    }
}
