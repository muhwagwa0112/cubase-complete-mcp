using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace CubaseCompleteMcp.Broker;

/// <summary>
/// Reads back Cubase's Export Audio Mixdown settings from OCR lines of the dialog. The dialog exposes no controls, so
/// the values are recognized text: each label ("File Type", "Sample Rate", "Bit Depth", "Preview", "Path") is paired
/// with the value on the same row to its right. Labels may tolerate common OCR lookalikes; displayed values do not.
/// A value must be read in full and agree with the request (and with every other pass that read it) before an export
/// is started. Truncated, partial, or conflicting OCR is not evidence of the destination or profile.
/// </summary>
public static class ExportDialogReading
{
    /// <param name="OnlyNameDiffers">Every setting matches except the file name shown in Preview.</param>
    public sealed record Result(bool Ok, string? Message, JsonObject Evidence, bool OnlyNameDiffers = false,
        string? ErrorCode = null);

    public const string PathUnverifiedCode = "PATH_UNVERIFIED";
    public const string SettingsMismatchCode = "EXPORT_SETTINGS_MISMATCH";
    public const string SettingsConflictCode = "EXPORT_SETTINGS_CONFLICT";

    private const double RowTolerance = 8;
    private const double MinimumValueOffset = 60;

    /// <summary>Label matching only. Never apply this lossy folding to a requested path, file name, or setting value.</summary>
    private static string NormalizeLabel(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var raw in text.ToLowerInvariant())
        {
            if (char.IsWhiteSpace(raw)) continue;
            builder.Append(raw switch
            {
                'i' or '1' or '|' or '!' => 'l',
                '0' => 'o',
                '₩' or '/' => '\\',
                _ => raw
            });
        }
        return builder.ToString();
    }

    private sealed record Line(string Text, double X, double Y);

    private static List<Line> Lines(JsonArray ocr) =>
        ocr.OfType<JsonObject>()
            .Select(line => (Text: line["text"]?.GetValue<string>(), First: (line["words"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()))
            .Where(item => !string.IsNullOrWhiteSpace(item.Text) && item.First is not null)
            .Select(item => new Line(item.Text!, item.First!["x"]!.GetValue<double>(), item.First["y"]!.GetValue<double>()))
            .ToList();

    /// <summary>
    /// The recognized value on the row of the matching label. Labels must match strictly (allowing OCR prefix confusion
    /// on "Bit Depth" such as "8it Depth") AND have a value to their right on the same row, so file paths, preview names,
    /// or channel titles containing words like "path", "preview", or "depth" never hijack label lookup.
    /// </summary>
    private static string? ValueFor(IReadOnlyList<Line> lines, string labelKey, bool allowShortPrefix = false)
    {
        var key = NormalizeLabel(labelKey);
        foreach (var candidate in lines)
        {
            var normalized = NormalizeLabel(candidate.Text);
            var labelMatches = string.Equals(normalized, key, StringComparison.Ordinal)
                || (allowShortPrefix && normalized.EndsWith(key, StringComparison.Ordinal)
                    && normalized.Length <= key.Length + 4);
            if (!labelMatches) continue;
            var value = lines
                .Where(line => !ReferenceEquals(line, candidate)
                    && Math.Abs(line.Y - candidate.Y) <= RowTolerance
                    && line.X >= candidate.X + MinimumValueOffset)
                .OrderBy(line => line.X)
                .FirstOrDefault()?.Text;
            if (value is not null) return value;
        }
        return null;
    }

    public static Result Verify(JsonArray ocr, string directory, string fileName) => Verify(new List<JsonArray> { ocr }, directory, fileName);

    /// <summary>
    /// Verifies against several OCR passes of the same capture (different upscales recognize different words). A field
    /// is read only when at least one pass has a value and every pass that has one agrees and matches the request.
    /// A missing read is allowed when another pass supplies the full value; contradictory reads are never outvoted.
    /// </summary>
    public static Result Verify(IReadOnlyList<JsonArray> passes, string directory, string fileName)
    {
        var passLines = passes.Select(Lines).ToList();
        var evidence = new JsonObject();
        var problems = new List<string>();
        var differing = new List<string>();
        var unread = new List<string>();
        var conflicting = new List<string>();
        void Expect(string field, string labelKey, Func<string, bool> matches, string expected, bool allowShortPrefix = false)
        {
            var reads = passLines.Select(lines => ValueFor(lines, labelKey, allowShortPrefix)).ToList();
            var present = reads.Where(read => read is not null).Select(read => read!).ToList();
            var matching = present.Where(matches).ToList();
            var unmatched = present.Where(value => !matches(value)).ToList();
            var conflict = (matching.Count > 0 && unmatched.Count > 0)
                || (unmatched.Count > 0 && present.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1);
            var matched = matching.Count > 0 && unmatched.Count == 0;
            var value = matched ? matching[0] : present.FirstOrDefault();
            evidence[field] = new JsonObject
            {
                ["read"] = value, ["expected"] = expected,
                ["pass"] = matched ? reads.IndexOf(matching[0]) : null,
                ["conflict"] = conflict,
                ["reads"] = new JsonArray(reads.Select(read => (JsonNode?)read).ToArray())
            };
            if (matched) return;
            if (present.Count == 0)
            {
                problems.Add($"{field} could not be read");
                unread.Add(field);
            }
            else if (conflict)
            {
                problems.Add($"{field} OCR passes conflict: {string.Join(" | ", present.Distinct(StringComparer.Ordinal))}");
                conflicting.Add(field);
            }
            else
            {
                problems.Add(field == "path" && LooksTruncated(value!)
                    ? $"path is truncated or only partially readable ('{value}'); a complete path is required, expected {expected}"
                    : $"{field} reads '{value}', expected {expected}");
                differing.Add(field);
            }
        }
        Expect("file_type", "File Type", value => SameText(value, "Wave"), "Wave");
        Expect("sample_rate", "Sample Rate",
            value => SameText(value, "48.0 kHz") || SameText(value, "48 kHz"), "48.0 kHz");
        Expect("bit_depth", "Depth", value => SameText(value, "24 bit"), "24 bit", allowShortPrefix: true);
        Expect("preview", "Preview", value => SameText(value, fileName + ".wav"), fileName + ".wav");
        Expect("path", "Path", value => SameDirectory(value, directory), directory);
        evidence["ocr_line_count"] = passLines.Sum(lines => lines.Count);
        evidence["ocr_passes"] = passLines.Count;
        evidence["conflicting_fields"] = new JsonArray(conflicting.Select(field => (JsonNode?)JsonValue.Create(field)).ToArray());
        var onlyName = problems.Count == 1 && differing.SequenceEqual(["preview"]);
        evidence["only_name_differs"] = onlyName;
        var errorCode = differing.Contains("path") || unread.Contains("path") || conflicting.Contains("path")
            ? PathUnverifiedCode
            : conflicting.Count > 0 ? SettingsConflictCode : SettingsMismatchCode;
        if (problems.Count > 0) evidence["error_code"] = errorCode;
        return problems.Count == 0
            ? new Result(true, null, evidence)
            : new Result(false, "The Export Audio Mixdown settings do not match a 48 kHz/24-bit WAV at the requested path: " + string.Join("; ", problems) + ".",
                evidence, onlyName, errorCode);
    }

    private static bool SameText(string actual, string expected) =>
        string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>Windows lexical path comparison only; no OCR folding or whitespace removal is applied.</summary>
    private static bool SameDirectory(string actual, string expected)
    {
        if (string.IsNullOrWhiteSpace(actual) || LooksTruncated(actual)) return false;
        if (!string.Equals(actual, actual.Trim(), StringComparison.Ordinal)) return false;
        if (!Path.IsPathFullyQualified(actual)) return false;
        // Win32 GetFullPathNameW silently strips trailing dots (including "...") and collapses ".." segments;
        // reject them before Path.GetFullPath so an ellipsized OCR path can never match an un-truncated prefix.
        if (actual.Split(['\\', '/']).Any(segment => segment is "." or ".." || segment.EndsWith('.')))
            return false;
        try
        {
            var left = Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual));
            var right = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected));
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool LooksTruncated(string value) =>
        value.Contains("...", StringComparison.Ordinal) || value.Contains('…');
}
