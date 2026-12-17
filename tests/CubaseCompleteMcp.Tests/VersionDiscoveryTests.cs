using CubaseCompleteMcp.Core;

namespace CubaseCompleteMcp.Tests;

public sealed class VersionDiscoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cbmcp-versions-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("Cubase 15_64", 15, 0)]
    [InlineData("Cubase 16_64", 16, 0)]
    [InlineData("Cubase 17.5_64", 17, 5)]
    public void PreferencesFolder_ParsesNumericVersion(string folder, int major, int minor)
    {
        Assert.True(CubaseInstallationResolver.TryParsePreferencesFolderName(folder, out var version));
        Assert.Equal(major, version.Major);
        Assert.Equal(minor, version.Minor);
        Assert.Equal(folder, version.PreferencesFolderName);
    }

    [Theory]
    [InlineData("Cubase 15")]
    [InlineData("Cubase 15_32")]
    [InlineData("Cubase Complete MCP 16_64")]
    [InlineData("Steinberg Cubase 16_64")]
    [InlineData("")]
    public void PreferencesFolder_RejectsUnrelatedNames(string folder) =>
        Assert.False(CubaseInstallationResolver.TryParsePreferencesFolderName(folder, out _));

    [Fact]
    public void DiscoverPreferences_SortsByVersionNumberNotLexicographically()
    {
        foreach (var folder in new[] { "Cubase 9_64", "Cubase 10_64", "Cubase 16_64", "Cubase 15.5_64", "Cubase 15_64", "Unrelated" })
            Directory.CreateDirectory(Path.Combine(_root, "appdata", "Steinberg", folder));

        var found = CubaseInstallationResolver.DiscoverPreferences(Path.Combine(_root, "appdata"));

        Assert.Equal(["Cubase 16_64", "Cubase 15.5_64", "Cubase 15_64", "Cubase 10_64", "Cubase 9_64"],
            found.Select(version => version.PreferencesFolderName).ToArray());
    }

    [Fact]
    public void DiscoverPaths_SelectsNewestInstalledVersionAndHonorsOverride()
    {
        var appData = Path.Combine(_root, "appdata");
        var documents = Path.Combine(_root, "documents");
        var localAppData = Path.Combine(_root, "localappdata");
        Directory.CreateDirectory(Path.Combine(appData, "Steinberg", "Cubase 15_64"));
        Directory.CreateDirectory(Path.Combine(appData, "Steinberg", "Cubase 16_64"));
        Directory.CreateDirectory(documents);
        Directory.CreateDirectory(localAppData);

        var latest = CubasePaths.Discover(_root, appData, documents, localAppData, cubaseVersionOverride: "");
        Assert.Equal(Path.Combine(appData, "Steinberg", "Cubase 16_64"), latest.CubasePreferences);
        Assert.Equal(Path.Combine(appData, "Steinberg", "Cubase 16_64", "Key Commands.xml"), latest.KeyCommandsFile);
        Assert.Equal(Path.Combine(documents, "Steinberg", "Cubase", "MIDI Remote"), latest.MidiRemoteRoot);

        var pinned15 = CubasePaths.Discover(_root, appData, documents, localAppData, cubaseVersionOverride: "15");
        Assert.Equal(Path.Combine(appData, "Steinberg", "Cubase 15_64"), pinned15.CubasePreferences);
        Assert.Equal(Path.Combine(appData, "Steinberg", "Cubase 15_64", "Key Commands.xml"), pinned15.KeyCommandsFile);

        var emptyAppData = Path.Combine(_root, "empty-appdata");
        var fallback = CubasePaths.Discover(_root, emptyAppData, documents, localAppData, cubaseVersionOverride: "");
        Assert.Equal(Path.Combine(emptyAppData, "Steinberg", "Cubase 15_64"), fallback.CubasePreferences);
    }

    [Fact]
    public void ProcessNames_AreDerivedFromVersionCandidatesAndAcceptArchitectureSuffixes()
    {
        Assert.Equal("Cubase16", CubaseInstallationResolver.ProcessNameForVersion(16));
        Assert.Equal(["Cubase16", "Cubase15"], CubaseInstallationResolver.ProcessNameCandidates([15, 16, 15]));

        foreach (var (name, expected) in new[]
                 {
                     ("Cubase15", 15), ("Cubase16", 16), ("Cubase16_64", 16),
                     ("Cubase16.x64", 16), ("Cubase 16", 16)
                 })
        {
            Assert.True(CubaseInstallationResolver.TryParseProcessName(name, out var version), name);
            Assert.Equal(expected, version);
        }
        foreach (var name in new[] { "Cubase", "CubaseCompleteMcp.Broker", "Cubase15Backup", "MyCubase16" })
            Assert.False(CubaseInstallationResolver.TryParseProcessName(name, out _), name);
    }

    [Fact]
    public void CliBrokerAndBackupSource_DoNotHardcodeCubase15()
    {
        foreach (var relative in new[]
                 {
                     "src/CubaseCompleteMcp.Cli/Program.cs",
                     "src/CubaseCompleteMcp.Broker/CubaseProcessInspector.cs",
                     "src/CubaseCompleteMcp.Core/BackupService.cs"
                 })
        {
            var source = File.ReadAllText(RepositoryPaths.Combine(relative.Split('/')));
            Assert.DoesNotContain("Cubase15", source, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Cubase 15_64", source, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
