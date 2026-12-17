using System.Text.Json;
using System.Text.Json.Nodes;
using CubaseCompleteMcp.Core;

namespace CubaseCompleteMcp.Tests;

public sealed class BackupServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cbmcp-backup-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void DiscoveredPaths_KeepDriverAndUserSettingsSeparate()
    {
        var paths = CubasePaths.Discover();
        Assert.EndsWith(Path.Combine("Driver Scripts", "Local", "CBMCP", "CompleteBridge"),
            paths.ActiveDriverDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(Path.Combine("MIDI Remote", "User Settings"), paths.UserSettingsRoot,
            StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(paths.ActiveDriverDirectory, paths.UserSettingsRoot);
    }

    [Fact]
    public void BackupAndRestore_PreservesPresenceAndRemovesStaleFiles()
    {
        var paths = CreatePaths();
        Write(Path.Combine(paths.CubasePreferences, "Defaults.xml"), "original-preferences");
        Write(Path.Combine(paths.LocalDriverRoot, "FIGStudio", "legacy.js"), "original-legacy");
        Write(Path.Combine(paths.UserSettingsRoot, "mapping.json"), "original-settings");
        var service = new BackupService(paths, () => false);
        var backup = service.Create("test");

        Write(Path.Combine(paths.CubasePreferences, "stale.xml"), "stale");
        Write(Path.Combine(paths.LocalDriverRoot, "FIGStudio", "legacy.js"), "modified");
        Write(Path.Combine(paths.ActiveDriverDirectory, "new-driver.js"), "new");
        service.Restore(backup.Root, true);

        Assert.Equal("original-preferences", File.ReadAllText(Path.Combine(paths.CubasePreferences, "Defaults.xml")));
        Assert.False(File.Exists(Path.Combine(paths.CubasePreferences, "stale.xml")));
        Assert.Equal("original-legacy", File.ReadAllText(Path.Combine(paths.LocalDriverRoot, "FIGStudio", "legacy.js")));
        Assert.False(Directory.Exists(paths.ActiveDriverDirectory));
        Assert.Equal("original-settings", File.ReadAllText(Path.Combine(paths.UserSettingsRoot, "mapping.json")));
        using var manifest = JsonDocument.Parse(File.ReadAllText(backup.ManifestPath));
        Assert.Equal(2, manifest.RootElement.GetProperty("schema_version").GetInt32());
        Assert.False(manifest.RootElement.GetProperty("components").GetProperty("complete_driver").GetBoolean());

        var generated = Path.Combine(_root, "generated");
        Write(Path.Combine(generated, "bridge.js"), "v2");
        service.InstallActiveDriver(generated);
        Write(Path.Combine(paths.ActiveDriverDirectory, "stale.js"), "stale");
        service.InstallActiveDriver(generated);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(paths.ActiveDriverDirectory, "bridge.js")));
        Assert.False(File.Exists(Path.Combine(paths.ActiveDriverDirectory, "stale.js")));
    }

    [Fact]
    public void BackupManifest_IncludesNestedManifestAndRestoreRejectsUnlistedFiles()
    {
        var paths = CreatePaths();
        Write(Path.Combine(paths.CubasePreferences, "Defaults.xml"), "original-preferences");
        Write(Path.Combine(paths.CubasePreferences, "manifest.json"), "a preference file named manifest.json");
        var service = new BackupService(paths, () => false);
        var backup = service.Create("integrity");

        using (var manifest = JsonDocument.Parse(File.ReadAllText(backup.ManifestPath)))
        {
            var listed = manifest.RootElement.GetProperty("files").EnumerateArray()
                .Select(item => item.GetProperty("path").GetString()).ToArray();
            Assert.Contains("Cubase 15_64/manifest.json", listed);
            Assert.DoesNotContain("manifest.json", listed);
        }

        var extra = Path.Combine(backup.Root, "Cubase 15_64", "injected.txt");
        Write(extra, "not listed in the backup manifest");
        Write(Path.Combine(paths.CubasePreferences, "Defaults.xml"), "current-preferences");
        var rejected = Assert.Throws<InvalidDataException>(() => service.Restore(backup.Root, true));
        Assert.Contains("does not list", rejected.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("current-preferences", File.ReadAllText(Path.Combine(paths.CubasePreferences, "Defaults.xml")));

        File.Delete(extra);
        service.Restore(backup.Root, true);
        Assert.Equal("a preference file named manifest.json",
            File.ReadAllText(Path.Combine(paths.CubasePreferences, "manifest.json")));
        Assert.Equal("original-preferences", File.ReadAllText(Path.Combine(paths.CubasePreferences, "Defaults.xml")));
    }

    [Fact]
    public void BackupRoundTrip_UsesTheSelectedCubase16PreferencesFolderName()
    {
        var paths = CreatePaths("Cubase 16_64");
        Write(Path.Combine(paths.CubasePreferences, "Defaults.xml"), "cubase16-preferences");
        var service = new BackupService(paths, () => false);

        var backup = service.Create("v16");
        using (var manifest = JsonDocument.Parse(File.ReadAllText(backup.ManifestPath)))
        {
            Assert.Equal("Cubase 16_64",
                manifest.RootElement.GetProperty("cubase_preferences_folder").GetString());
        }
        Assert.True(File.Exists(Path.Combine(backup.Root, "Cubase 16_64", "Defaults.xml")));
        Assert.False(Directory.Exists(Path.Combine(backup.Root, "Cubase 15_64")));

        Write(Path.Combine(paths.CubasePreferences, "Defaults.xml"), "mutated");
        service.Restore(backup.Root, true);
        Assert.Equal("cubase16-preferences", File.ReadAllText(Path.Combine(paths.CubasePreferences, "Defaults.xml")));
    }

    [Fact]
    public void Restore_AcceptsALegacyCubase15BackupWithoutTheNewManifestField()
    {
        var paths15 = CreatePaths("Cubase 15_64");
        Write(Path.Combine(paths15.CubasePreferences, "Defaults.xml"), "legacy-cubase15-preferences");
        var legacy = new BackupService(paths15, () => false).Create("legacy");
        var manifest = JsonNode.Parse(File.ReadAllText(legacy.ManifestPath))!.AsObject();
        Assert.True(manifest.Remove("cubase_preferences_folder"));
        File.WriteAllText(legacy.ManifestPath, manifest.ToJsonString());

        var paths16 = CreatePaths("Cubase 16_64");
        Write(Path.Combine(paths16.CubasePreferences, "Defaults.xml"), "current-cubase16-preferences");
        new BackupService(paths16, () => false).Restore(legacy.Root, true);

        Assert.Equal("legacy-cubase15-preferences",
            File.ReadAllText(Path.Combine(paths16.CubasePreferences, "Defaults.xml")));
    }

    private CubasePaths CreatePaths(string preferencesFolder = "Cubase 15_64")
    {
        var state = Path.Combine(_root, "state");
        var midi = Path.Combine(_root, "MIDI Remote");
        var drivers = Path.Combine(midi, "Driver Scripts");
        var preferences = Path.Combine(_root, preferencesFolder);
        return new CubasePaths(_root, state, Path.Combine(state, "backups"), preferences,
            midi, drivers, Path.Combine(drivers, "Local"), Path.Combine(midi, "User Settings"),
            Path.Combine(drivers, "Local", "CBMCP", "CompleteBridge"), Path.Combine(preferences, "Key Commands.xml"));
    }

    private static void Write(string path, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
