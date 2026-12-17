using System.Text.Json.Nodes;
using CubaseCompleteMcp.Broker;

namespace CubaseCompleteMcp.Tests;

/// <summary>
/// Read-back of Cubase 15's Export Audio Mixdown settings from OCR lines. The fixture models Windows OCR (Korean
/// profile): labels retain common l/I confusions, while accepted values must be complete and exact.
/// </summary>
public sealed class ExportDialogReadingTests
{
    private const string Directory = @"C:\Users\lufth\AppData\Local\CubaseCompleteMCP\Acceptance\fx-b2ab6e4c8c03364d\Mixdown";
    private const string TruncatedDirectory = @"C:\Users\lufth\AppData\Local\CubaseCompleteMCP\Acceptance\fx-b2...";
    private const string OriginalLiveOcrPath = @"C:\Users\I ufth\App Data\Loca l\CubaseCom pIeteM CP\Acceptance\fx- b2...";

    private static JsonObject Line(string text, double x, double y) =>
        new() { ["text"] = text, ["words"] = new JsonArray(new JsonObject { ["text"] = text.Split(' ')[0], ["x"] = x, ["y"] = y, ["width"] = 40, ["height"] = 12 }) };

    private static JsonArray ExactDialog(string fileType = "Wave", string rate = "48.0 kHz", string bits = "24 bit", string preview = "acceptance.wav",
        string path = Directory) => new(
        Line("Name", 377, 101), Line("acceptance", 501, 101),
        Line("Path", 377, 130), Line(path, 501, 130),
        Line("Prevlew", 377, 161), Line(preview, 501, 161),
        Line("File Type", 377, 262), Line(fileType, 501, 263),
        Line("Sample Rate", 376, 292), Line(rate, 501, 293),
        Line("8it Depth", 377, 322), Line(bits, 501, 323),
        Line("lnsert Broadcast Wave Chunk", 677, 263), Line("Left Locator Position", 54, 550));

    /// <summary>Verbatim OCR fixture recovered from 1a76371: a truncated path and spaces inserted into the preview.</summary>
    private static JsonArray LiveDialog(string fileType = "Wave", string rate = "48.0 kHz", string bits = "24 bit", string preview = "accepta nce.wav",
        string path = OriginalLiveOcrPath) => new(
        Line("Name", 377, 101), Line("acceptance", 501, 101),
        Line("Path", 377, 130), Line(path, 501, 130),
        Line("Prevlew", 377, 161), Line(preview, 501, 161),
        Line("File Type", 377, 262), Line(fileType, 501, 263),
        Line("Sample Rate", 376, 292), Line(rate, 501, 293),
        Line("8it Depth", 377, 322), Line(bits, 501, 323),
        Line("lnsert Broadcast Wave Chunk", 677, 263), Line("Left Locator Position", 54, 550));

    [Fact]
    public void FullExactOcrOfAMatchingDialog_IsAccepted()
    {
        var result = ExportDialogReading.Verify(ExactDialog(), Directory, "acceptance");
        Assert.True(result.Ok, result.Message);
        Assert.Equal("acceptance.wav", result.Evidence["preview"]!["read"]!.GetValue<string>());
        Assert.Equal("Wave", result.Evidence["file_type"]!["read"]!.GetValue<string>()); // not the "Insert Broadcast Wave Chunk" label
        Assert.Null(result.ErrorCode);
    }

    [Fact]
    public void OriginalLiveOcrCapture_IsRefusedRatherThanNormalizedIntoApproval()
    {
        // Preserve the genuinely observed noisy capture: do not replace it with the ideal fixture strings above.
        var result = ExportDialogReading.Verify(LiveDialog(), Directory, "acceptance");
        Assert.False(result.Ok);
        Assert.Equal(ExportDialogReading.PathUnverifiedCode, result.ErrorCode);
        Assert.Equal("accepta nce.wav", result.Evidence["preview"]!["read"]!.GetValue<string>());
        Assert.Equal(OriginalLiveOcrPath, result.Evidence["path"]!["read"]!.GetValue<string>());
        Assert.Contains("truncated", result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("preview", result.Message!, StringComparison.Ordinal);
        Assert.False(result.OnlyNameDiffers);
    }

    [Fact]
    public void TruncatedPath_IsRefusedBeforeExport()
    {
        var result = ExportDialogReading.Verify(ExactDialog(path: TruncatedDirectory), Directory, "acceptance");
        Assert.False(result.Ok);
        Assert.Equal(ExportDialogReading.PathUnverifiedCode, result.ErrorCode);
        Assert.Equal(ExportDialogReading.PathUnverifiedCode, result.Evidence["error_code"]!.GetValue<string>());
        Assert.Contains("path", result.Message!, StringComparison.Ordinal);
        Assert.Contains("truncated", result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.OnlyNameDiffers);
    }

    [Fact]
    public void FullSiblingDirectoryWithTheSamePrefix_IsNotApproved()
    {
        var result = ExportDialogReading.Verify(ExactDialog(path: @"C:\Mixdown\Mix_B"), @"C:\Mixdown\Mix_A", "acceptance");
        Assert.False(result.Ok);
        Assert.Equal(ExportDialogReading.PathUnverifiedCode, result.ErrorCode);
        Assert.Contains("path", result.Message!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"C:\Mixdown\Mix1", @"C:\Mixdown\Mixl")]
    [InlineData(@"C:\Mixdown\Mix0", @"C:\Mixdown\MixO")]
    [InlineData(@"C:\Mixdown\Mix A", @"C:\Mixdown\MixA")]
    public void ConfusableOrWhitespaceOnlyPath_IsNotApproved(string requestedDirectory, string shownDirectory)
    {
        var result = ExportDialogReading.Verify(ExactDialog(path: shownDirectory), requestedDirectory, "acceptance");
        Assert.False(result.Ok);
        Assert.Equal(ExportDialogReading.PathUnverifiedCode, result.ErrorCode);
        Assert.Contains("path", result.Message!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Mix1", "Mixl")]
    [InlineData("Mix0", "MixO")]
    [InlineData("Mix A", "MixA")]
    [InlineData("acceptance", "accepta nce")]
    public void ConfusableOrSpacedPreview_IsNotApproved(string requestedName, string shownName)
    {
        var result = ExportDialogReading.Verify(ExactDialog(preview: shownName + ".wav"), Directory, requestedName);
        Assert.False(result.Ok);
        Assert.Contains("preview", result.Message!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Waveform", "48.0 kHz", "24 bit", "acceptance.wav", "file_type")]
    [InlineData("Wave", "48.0 kHz (resampled)", "24 bit", "acceptance.wav", "sample_rate")]
    [InlineData("Wave", "48.0 kHz", "24 b1t", "acceptance.wav", "bit_depth")]
    public void OCRTolerantSettingVariants_AreRefusedAndNamed(string fileType, string rate, string bits, string preview, string field)
    {
        var result = ExportDialogReading.Verify(ExactDialog(fileType, rate, bits, preview), Directory, "acceptance");
        Assert.False(result.Ok);
        Assert.Equal(ExportDialogReading.SettingsMismatchCode, result.ErrorCode);
        Assert.Contains(field, result.Message!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MPEG 1 Layer 3", "48.0 kHz", "24 bit", "acceptance.wav", "file_type")]
    [InlineData("Wave", "44.1 kHz", "24 bit", "acceptance.wav", "sample_rate")]
    [InlineData("Wave", "48.0 kHz", "32 bit float", "acceptance.wav", "bit_depth")]
    [InlineData("Wave", "48.0 kHz", "24 bit", "other.wav", "preview")]
    public void AnyDifferingSetting_IsRefusedAndNamed(string fileType, string rate, string bits, string preview, string field)
    {
        var result = ExportDialogReading.Verify(ExactDialog(fileType, rate, bits, preview), Directory, "acceptance");
        Assert.False(result.Ok);
        Assert.Contains(field, result.Message!, StringComparison.Ordinal);
    }

    [Fact]
    public void AFieldMissedInOnePass_IsAcceptedOnlyWhenEveryOtherReadAgrees()
    {
        // Live 2026-10-16: at 2x the preview was not recognized at all, at 2.5x it was. A missing read is not a
        // contradiction; only exact agreement among all non-missing reads is accepted.
        var missed = ExactDialog();
        missed.Remove(missed.Single(line => line!["text"]!.GetValue<string>() == "acceptance.wav"));
        Assert.False(ExportDialogReading.Verify(missed, Directory, "acceptance").Ok);
        var result = ExportDialogReading.Verify(new List<JsonArray> { missed, ExactDialog() }, Directory, "acceptance");
        Assert.True(result.Ok, result.Message);
        Assert.Equal(1, result.Evidence["preview"]!["pass"]!.GetValue<int>());
        Assert.False(ExportDialogReading.Verify(new List<JsonArray> { missed, ExactDialog(preview: "other.wav") }, Directory, "acceptance").Ok);
    }

    [Fact]
    public void ConflictingPathPasses_AreRefusedWithPathUnverified()
    {
        var result = ExportDialogReading.Verify(
            new List<JsonArray> { ExactDialog(), ExactDialog(path: @"C:\Other\Mixdown") }, Directory, "acceptance");
        Assert.False(result.Ok);
        Assert.Equal(ExportDialogReading.PathUnverifiedCode, result.ErrorCode);
        Assert.True(result.Evidence["path"]!["conflict"]!.GetValue<bool>());
        Assert.Contains("path", result.Message!, StringComparison.Ordinal);
        Assert.Contains("conflict", result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.OnlyNameDiffers);
    }

    [Fact]
    public void ConflictingSettingPasses_AreRefusedInsteadOfBeingOutvoted()
    {
        var result = ExportDialogReading.Verify(
            new List<JsonArray> { ExactDialog(), ExactDialog(fileType: "MPEG 1 Layer 3") }, Directory, "acceptance");
        Assert.False(result.Ok);
        Assert.Equal(ExportDialogReading.SettingsConflictCode, result.ErrorCode);
        Assert.True(result.Evidence["file_type"]!["conflict"]!.GetValue<bool>());
        Assert.Contains("file_type", result.Message!, StringComparison.Ordinal);
        Assert.Contains("conflict", result.Message!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OnlyAnotherFileName_IsReportedSoTheNameCanBeSet()
    {
        var other = ExportDialogReading.Verify(ExactDialog(preview: "other.wav"), Directory, "acceptance");
        Assert.False(other.Ok);
        Assert.True(other.OnlyNameDiffers);
        Assert.False(ExportDialogReading.Verify(ExactDialog(rate: "44.1 kHz", preview: "other.wav"), Directory, "acceptance").OnlyNameDiffers);
        Assert.False(ExportDialogReading.Verify(ExactDialog(), Directory, "acceptance").OnlyNameDiffers);
        // One pass reading the requested name and another a different name is a conflict, not permission to rename.
        Assert.False(ExportDialogReading.Verify(
            new List<JsonArray> { ExactDialog(), ExactDialog(preview: "other.wav") }, Directory, "acceptance").OnlyNameDiffers);
    }

    [Fact]
    public void APathOutsideTheRequestedDirectory_IsRefused()
    {
        var result = ExportDialogReading.Verify(ExactDialog(path: @"C:\Users\lufth\Desktop\New York"), Directory, "acceptance");
        Assert.False(result.Ok);
        Assert.Equal(ExportDialogReading.PathUnverifiedCode, result.ErrorCode);
        Assert.Contains("path", result.Message!, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnreadableSetting_IsRefused()
    {
        var lines = ExactDialog();
        lines.Remove(lines.Single(line => line!["text"]!.GetValue<string>() == "24 bit")); // the Bit Depth value was not recognized
        var result = ExportDialogReading.Verify(lines, Directory, "acceptance");
        Assert.False(result.Ok);
        Assert.Equal(ExportDialogReading.SettingsMismatchCode, result.ErrorCode);
        Assert.Contains("bit_depth could not be read", result.Message!, StringComparison.Ordinal);
    }
}
