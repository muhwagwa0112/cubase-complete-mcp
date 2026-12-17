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

        var root = Path.Combine(paths.BackupsRoot, $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{safeLabel}");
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
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()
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
            || schemaVersion.GetInt32() < 2
            || !manifestDocument.RootElement.TryGetProperty("components", out var components))
        {
            throw new InvalidDataException("Backup schema v2 with component presence metadata is required for an exact restore.");
        }

        var preferencesFolder = ResolvePreferencesBackupFolder(backupRoot, manifestDocument.RootElement, paths.CubasePreferences);
        if (_isCubaseRunning())
        {
            throw new InvalidOperationException("Close Cubase before restoring its preferences or MIDI Remote scripts.");
        }

        RestoreComponent(Path.Combine(backupRoot, preferencesFolder), paths.CubasePreferences,
            components.GetProperty("cubase_preferences").GetBoolean());
        RestoreComponent(Path.Combine(backupRoot, "MIDI Remote", "Local", "FIGStudio"),
            Path.Combine(paths.LocalDriverRoot, "FIGStudio"), components.GetProperty("legacy_driver").GetBoolean());
        RestoreComponent(Path.Combine(backupRoot, "MIDI Remote", "Local", CubaseConstants.DeviceVendor, CubaseConstants.DeviceName),
            paths.ActiveDriverDirectory, components.GetProperty("complete_driver").GetBoolean());
        RestoreComponent(Path.Combine(backupRoot, "MIDI Remote", "User Settings"), paths.UserSettingsRoot,
            components.GetProperty("user_settings").GetBoolean());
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
        if (manifest.TryGetProperty("cubase_preferences_folder", out var stored))
        {
            if (stored.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Backup manifest has a non-string cubase_preferences_folder.");
            var name = stored.GetString();
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || Path.IsPathRooted(name)
                || Path.GetFileName(name) != name)
                throw new InvalidDataException("Backup manifest has an invalid cubase_preferences_folder.");
            return name;
        }

        // Backups made before version-neutral paths stored the selected preferences under a version-named directory
        // without a manifest field. Prefer that exact name, then the numerically newest such directory.
        var preferred = PreferencesFolderName(destinationPreferences);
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
                var expected = item.GetProperty("sha256").GetString() ?? throw new InvalidDataException("Manifest hash is null.");
                var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(candidate))).ToLowerInvariant();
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

    private void RestoreComponent(string source, string destination, bool existed)
    {
        destination = Path.GetFullPath(destination);
        EnsureKnownRestoreTarget(destination);
        var displaced = destination + ".cbmcp-restore-" + Guid.NewGuid().ToString("N");
        if (Directory.Exists(destination)) Directory.Move(destination, displaced);
        try
        {
            if (existed)
            {
                if (!Directory.Exists(source)) throw new InvalidDataException($"Backup component is missing: {source}");
                CopyDirectory(source, destination, overwrite: false);
            }
            if (Directory.Exists(displaced)) Directory.Delete(displaced, true);
        }
        catch
        {
            if (Directory.Exists(destination)) Directory.Delete(destination, true);
            if (Directory.Exists(displaced)) Directory.Move(displaced, destination);
            throw;
        }
    }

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
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite);
        }
    }
}
