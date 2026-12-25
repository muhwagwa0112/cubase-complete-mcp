using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CubaseCompleteMcp.Core;

/// <summary>A numeric Cubase preference-folder version such as "Cubase 16_64".</summary>
public sealed record CubaseVersionInfo(int Major, int Minor, string PreferencesFolderName) : IComparable<CubaseVersionInfo>
{
    public string ProcessName => CubaseInstallationResolver.ProcessNameForVersion(Major);

    public int CompareTo(CubaseVersionInfo? other) => other is null ? 1
        : Major != other.Major ? Major.CompareTo(other.Major)
        : Minor != other.Minor ? Minor.CompareTo(other.Minor)
        : StringComparer.OrdinalIgnoreCase.Compare(PreferencesFolderName, other.PreferencesFolderName);
}

/// <summary>
/// Best-effort, version-neutral Cubase installation and process discovery. Preference-folder names and running
/// executable names are parsed numerically instead of assuming "Cubase 15". Cubase 16 is a candidate only until it is
/// exercised against a real installation.
/// </summary>
public static class CubaseInstallationResolver
{
    public const string VersionEnvironmentVariable = "CUBASE_COMPLETE_MCP_CUBASE_VERSION";
    public const int LegacyDefaultMajorVersion = 15;
    public static string LegacyDefaultPreferencesFolderName => $"Cubase {LegacyDefaultMajorVersion}_64";

    private static readonly Regex PreferencesFolderPattern = new(
        @"^Cubase\s+(?<major>\d+)(?:\.(?<minor>\d+))?_64$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RequestedVersionPattern = new(
        @"^(?<major>\d+)(?:\.(?<minor>\d+))?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ProcessNamePattern = new(
        @"^Cubase\s*(?<major>\d+)(?:[._-](?:64|x64))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool TryParsePreferencesFolderName(string folderName, out CubaseVersionInfo version)
    {
        version = default!;
        var match = PreferencesFolderPattern.Match(folderName);
        if (!match.Success
            || !int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major))
            return false;
        var minorText = match.Groups["minor"].Success ? match.Groups["minor"].Value : "0";
        if (!int.TryParse(minorText, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)) return false;
        version = new CubaseVersionInfo(major, minor, folderName);
        return true;
    }

    public static IReadOnlyList<CubaseVersionInfo> DiscoverPreferences(string appDataRoot)
    {
        var steinberg = Path.Combine(Path.GetFullPath(appDataRoot), "Steinberg");
        if (!Directory.Exists(steinberg)) return [];
        return Directory.EnumerateDirectories(steinberg, "*", SearchOption.TopDirectoryOnly)
            .Select(path => Path.GetFileName(path))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => TryParsePreferencesFolderName(name!, out var version) ? version : null)
            .Where(version => version is not null)
            .Select(version => version!)
            .OrderByDescending(version => version)
            .ThenBy(version => version.PreferencesFolderName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Selects the numerically newest installed preference folder. A version override selects a matching installed
    /// folder when one exists, otherwise targets the conventional folder for that version. With no candidates at all,
    /// the historical Cubase 15 folder remains the fallback so a first-run setup behaves as before.
    /// </summary>
    public static string ResolvePreferencesDirectory(string appDataRoot, string? versionOverride = null)
    {
        var steinberg = Path.Combine(Path.GetFullPath(appDataRoot), "Steinberg");
        var installed = DiscoverPreferences(appDataRoot);
        if (!string.IsNullOrWhiteSpace(versionOverride))
        {
            var match = RequestedVersionPattern.Match(versionOverride.Trim());
            if (!match.Success
                || !int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var requestedMajor))
                throw new InvalidOperationException($"{VersionEnvironmentVariable} must be a Cubase version such as '15' or '16.5'.");
            int? requestedMinor = match.Groups["minor"].Success
                ? int.Parse(match.Groups["minor"].Value, NumberStyles.None, CultureInfo.InvariantCulture) : null;
            var selected = installed.FirstOrDefault(version => version.Major == requestedMajor
                && (requestedMinor is null || version.Minor == requestedMinor.Value));
            var folder = selected?.PreferencesFolderName
                ?? FormatPreferencesFolderName(requestedMajor, requestedMinor ?? 0);
            return Path.Combine(steinberg, folder);
        }

        return installed.Count > 0
            ? Path.Combine(steinberg, installed[0].PreferencesFolderName)
            : Path.Combine(steinberg, LegacyDefaultPreferencesFolderName);
    }

    public static string ProcessNameForVersion(int majorVersion) =>
        $"Cubase{majorVersion.ToString(CultureInfo.InvariantCulture)}";

    public static IReadOnlyList<string> ProcessNameCandidates(IEnumerable<int> versions) => versions
        .Distinct()
        .OrderByDescending(version => version)
        .Select(ProcessNameForVersion)
        .ToArray();

    public static bool TryParseProcessName(string processName, out int majorVersion)
    {
        majorVersion = 0;
        var match = ProcessNamePattern.Match(processName.Trim());
        return match.Success
            && int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out majorVersion);
    }

    /// <summary>
    /// Returns the running Cubase process matching <paramref name="versionOverride"/> (when supplied) or the highest
    /// detected major version, then the latest start time. The caller owns and must dispose the returned <see cref="Process"/>.
    /// </summary>
    public static Process? FindLatestRunningProcess(string? versionOverride = null)
    {
        int? requestedMajor = null;
        if (!string.IsNullOrWhiteSpace(versionOverride))
        {
            var match = RequestedVersionPattern.Match(versionOverride.Trim());
            if (!match.Success
                || !int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedMajor))
                return null;
            requestedMajor = parsedMajor;
        }

        var candidates = new List<(Process Process, int Major, DateTimeOffset Started)>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (TryParseProcessName(process.ProcessName, out var major)
                    && (requestedMajor is null || major == requestedMajor.Value))
                    candidates.Add((process, major, TryReadStartTime(process)));
                else
                    process.Dispose();
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                process.Dispose();
            }
        }

        if (candidates.Count == 0) return null;
        var selected = candidates.OrderByDescending(candidate => candidate.Major)
            .ThenByDescending(candidate => candidate.Started)
            .First();
        foreach (var candidate in candidates)
            if (!ReferenceEquals(candidate.Process, selected.Process)) candidate.Process.Dispose();
        return selected.Process;
    }

    public static bool IsAnyProcessRunning()
    {
        using var process = FindLatestRunningProcess();
        return process is not null;
    }

    public static string? TryReadProcessVersion(Process process)
    {
        try
        {
            var info = process.MainModule?.FileVersionInfo;
            if (!string.IsNullOrWhiteSpace(info?.ProductVersion)) return info.ProductVersion;
            return !string.IsNullOrWhiteSpace(info?.FileVersion) ? info.FileVersion : null;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static string FormatPreferencesFolderName(int major, int minor) =>
        $"Cubase {major.ToString(CultureInfo.InvariantCulture)}"
        + (minor > 0 ? "." + minor.ToString(CultureInfo.InvariantCulture) : string.Empty) + "_64";

    private static DateTimeOffset TryReadStartTime(Process process)
    {
        try { return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return DateTimeOffset.MinValue;
        }
    }
}

public sealed record CubasePaths(
    string RepositoryRoot,
    string LocalStateRoot,
    string BackupsRoot,
    string CubasePreferences,
    string MidiRemoteRoot,
    string DriverScriptsRoot,
    string LocalDriverRoot,
    string UserSettingsRoot,
    string ActiveDriverDirectory,
    string KeyCommandsFile)
{
    public static CubasePaths Discover(string? repositoryRoot = null, string? appDataRoot = null,
        string? documentsRoot = null, string? localAppDataRoot = null, string? cubaseVersionOverride = null)
    {
        var documents = documentsRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var localAppData = localAppDataRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = appDataRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var midiRoot = Path.Combine(documents, "Steinberg", "Cubase", "MIDI Remote");
        var drivers = Path.Combine(midiRoot, "Driver Scripts");
        var requestedVersion = cubaseVersionOverride
            ?? Environment.GetEnvironmentVariable(CubaseInstallationResolver.VersionEnvironmentVariable);
        var cubasePreferences = CubaseInstallationResolver.ResolvePreferencesDirectory(appData, requestedVersion);
        var state = Path.Combine(localAppData, "CubaseCompleteMCP");

        return new CubasePaths(
            Path.GetFullPath(repositoryRoot ?? Environment.CurrentDirectory),
            state,
            Path.Combine(state, "backups"),
            cubasePreferences,
            midiRoot,
            drivers,
            Path.Combine(drivers, "Local"),
            Path.Combine(midiRoot, "User Settings"),
            Path.Combine(drivers, "Local", CubaseConstants.DeviceVendor, CubaseConstants.DeviceName),
            Path.Combine(cubasePreferences, "Key Commands.xml"));
    }
}
