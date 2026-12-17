using System.Buffers.Binary;
using System.Text.Json.Nodes;
using CubaseCompleteMcp.Broker;
using CubaseCompleteMcp.Core;
using CubaseCompleteMcp.Tests.Fakes;

namespace CubaseCompleteMcp.Tests;

public sealed class UiSafetyTests
{
    [Fact]
    public async Task PreexistingSaveDialog_IsNeverAdopted_AndReceivesNoInput()
    {
        using var harness = new ControllerHarness();
        var directory = Path.Combine(harness.Root, "ui-provenance-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "never.cpr");
        var userDialog = harness.Ui.OpenExistingDialog(DialogKinds.FileSave, "Save As");

        var result = await harness.SendAsync("project", new JsonObject { ["action"] = "save_as", ["path"] = target });

        Assert.Equal(ErrorCodes.StageTimeout, result.Error!.Code);
        Assert.True(harness.Ui.IsDialogOpen(userDialog));
        Assert.DoesNotContain(harness.Ui.Actions, action => action.StartsWith("submit:", StringComparison.Ordinal));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task PreexistingAddTrackDialog_IsNeverFilledOrCancelled()
    {
        using var harness = new ControllerHarness();
        var userDialog = harness.Ui.OpenExistingDialog(DialogKinds.AddTrack, "Add Track");

        var result = await harness.SendAsync("track", new JsonObject
        {
            ["action"] = "create", ["track_type"] = "midi", ["name"] = "Not for the user's dialog"
        });

        Assert.NotEqual(ResultStatus.Ok, result.Status);
        Assert.True(harness.Ui.IsDialogOpen(userDialog));
        Assert.DoesNotContain("fill_add_track", harness.Ui.Actions);
    }

    [Fact]
    public async Task DialogBaseline_AdmitsOnlyNewDialogs()
    {
        var ui = new FakeUi();
        var existing = ui.OpenExistingDialog(DialogKinds.FileOpen, "Open Project");
        var baseline = ui.CaptureDialogBaseline();

        Assert.True(baseline.Contains(new IntPtr(1)));
        Assert.Null(await ui.WaitForDialogAsync(DialogKinds.FileOpen, TimeSpan.Zero, baseline, CancellationToken.None));
        Assert.True(ui.IsDialogOpen(existing));

        ui.AvailableDialogs.Add(DialogKinds.FileOpen);
        var opened = await ui.WaitForDialogAsync(DialogKinds.FileOpen, TimeSpan.Zero, baseline, CancellationToken.None);
        Assert.NotNull(opened);
        Assert.NotEqual(existing, opened);
    }

    [Fact]
    public async Task ProjectFolderDismissal_IsLimitedToBaselineDialogs()
    {
        var ui = new FakeUi();
        var baseline = ui.CaptureDialogBaseline();
        var newer = ui.OpenExistingDialog("project_folder", "Set Project Folder");
        Assert.Null(await ui.DismissProjectFolderDialogAsync(baseline, CancellationToken.None));
        Assert.True(ui.IsDialogOpen(newer));

        var oldUi = new FakeUi();
        var stale = oldUi.OpenExistingDialog("project_folder", "Set Project Folder");
        var staleBaseline = oldUi.CaptureDialogBaseline();
        var result = await oldUi.DismissProjectFolderDialogAsync(staleBaseline, CancellationToken.None);
        Assert.NotNull(result);
        Assert.False(oldUi.IsDialogOpen(stale));
    }

    [Fact]
    public void ExactForegroundAndControlGuards_RejectLostFocus()
    {
        var dialog = new IntPtr(0x100);
        var edit = new IntPtr(0x101);
        var other = new IntPtr(0x200);

        Assert.True(UiInputGuard.IsExactForeground(dialog, dialog));
        Assert.False(UiInputGuard.IsExactForeground(dialog, other));
        Assert.False(UiInputGuard.IsExactForeground(dialog, IntPtr.Zero));
        Assert.True(UiInputGuard.IsExpectedControl(edit, edit));
        Assert.False(UiInputGuard.IsExpectedControl(edit, other));
        Assert.False(UiInputGuard.IsExpectedControl(edit, IntPtr.Zero));
    }

    [Fact]
    public void SnapshotFreshness_ExpiresAtTheBoundary()
    {
        var now = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
        Assert.True(UiInputFreshness.IsLive(now.AddSeconds(30), now));
        Assert.True(UiInputFreshness.IsLive(now, now));
        Assert.False(UiInputFreshness.IsLive(now.AddTicks(-1), now));
    }

    [Fact]
    public void WindowFingerprint_RejectsProcessMoveTitleClassAndAutomationIdentity()
    {
        var started = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
        var original = new UiWindowFingerprint(42, started, new IntPtr(0x100), 10, 20, 810, 620,
            "Project - Cubase", "#32770", "42.256");

        Assert.Null(UiWindowFingerprintPolicy.Mismatch(original, original));
        Assert.Equal("process_changed", UiWindowFingerprintPolicy.Mismatch(original, original with { ProcessStartTime = started.AddSeconds(1) }));
        Assert.Equal("geometry_changed", UiWindowFingerprintPolicy.Mismatch(original, original with { Left = 11 }));
        Assert.Equal("window_identity_changed", UiWindowFingerprintPolicy.Mismatch(original, original with { Title = "Another dialog" }));
        Assert.Equal("window_identity_changed", UiWindowFingerprintPolicy.Mismatch(original, original with { ClassName = "OtherClass" }));
        Assert.Equal("automation_identity_changed", UiWindowFingerprintPolicy.Mismatch(original, original with { RuntimeId = "42.257" }));
    }

    [Fact]
    public void WavHeader_InconsistentBlockAlignByteRateRiffAndDataAreRejected()
    {
        Assert.True(WavFileValidator.Validate(G04WorkflowTests.Wav(2.0), 2.0).Valid);

        var blockAlign = G04WorkflowTests.Wav(2.0);
        BinaryPrimitives.WriteUInt16LittleEndian(blockAlign.AsSpan(32), 12);
        Assert.Equal("block_align_mismatch", WavFileValidator.Validate(blockAlign, 2.0).Error);

        var byteRate = G04WorkflowTests.Wav(2.0);
        BinaryPrimitives.WriteUInt32LittleEndian(byteRate.AsSpan(28), 48_000 * 4);
        Assert.Equal("byte_rate_mismatch", WavFileValidator.Validate(byteRate, 2.0).Error);

        var riffSize = G04WorkflowTests.Wav(2.0);
        BinaryPrimitives.WriteUInt32LittleEndian(riffSize.AsSpan(4), (uint)(riffSize.Length - 9));
        Assert.Equal("riff_size_mismatch", WavFileValidator.Validate(riffSize, 2.0).Error);

        var unaligned = G04WorkflowTests.Wav(2.0);
        var dataSize = BinaryPrimitives.ReadUInt32LittleEndian(unaligned.AsSpan(40));
        BinaryPrimitives.WriteUInt32LittleEndian(unaligned.AsSpan(40), dataSize - 1);
        Assert.Equal("data_not_frame_aligned", WavFileValidator.Validate(unaligned, 2.0).Error);
    }
}
