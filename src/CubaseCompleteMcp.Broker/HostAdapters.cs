using System.Text.Json.Nodes;
using CubaseCompleteMcp.Core;

namespace CubaseCompleteMcp.Broker;

public interface IHostProcessProbe
{
    CubaseProcessState Inspect();
}

public static class DialogKinds
{
    public const string FileOpen = "file_open";
    public const string FileSave = "file_save";
    public const string ExportAudio = "export_audio";
    public const string AddTrack = "add_track";
    public const string OverwritePrompt = "overwrite_prompt";
    /// <summary>A Cubase-rendered question box (title "Cubase Pro"); its text is read by OCR before any answer.</summary>
    public const string CubasePrompt = "cubase_prompt";
}

/// <summary>A dialog found for a workflow stage. The ID is bound to that native window; it is not a coordinate.</summary>
public sealed record UiDialogRef(string Id, string Kind, string Title);

/// <summary>
/// Handles of visible top-level windows that already existed when a workflow took its pre-dispatch baseline.
/// A workflow may interact only with a dialog handle that is absent from this set. The baseline is deliberately
/// only an exclusion set: it does not grant ownership to any window.
/// </summary>
public sealed record UiDialogBaseline(IReadOnlySet<IntPtr> Handles)
{
    public static UiDialogBaseline Empty { get; } = new(new HashSet<IntPtr>());
    public bool Contains(IntPtr handle) => handle != IntPtr.Zero && Handles.Contains(handle);
}

/// <summary>Single-use UI tokens and snapshots are valid only until their absolute UTC expiry.</summary>
public static class UiInputFreshness
{
    public static bool IsLive(DateTimeOffset expiresAt, DateTimeOffset now) => expiresAt >= now;
}

/// <summary>Exact, non-authorizing guards applied immediately before a keyboard stage or dialog action.</summary>
public static class UiInputGuard
{
    public static bool IsExactForeground(IntPtr expectedWindow, IntPtr actualForeground) =>
        expectedWindow != IntPtr.Zero && expectedWindow == actualForeground;

    public static bool IsExpectedControl(IntPtr expectedControl, IntPtr actualFocus) =>
        expectedControl != IntPtr.Zero && expectedControl == actualFocus;
}

/// <summary>Identity of a captured top-level window, including process incarnation and captured geometry.</summary>
public sealed record UiWindowFingerprint(
    int ProcessId, DateTimeOffset? ProcessStartTime, IntPtr Handle,
    int Left, int Top, int Right, int Bottom, string Title, string ClassName, string RuntimeId);

public static class UiWindowFingerprintPolicy
{
    public static string? Mismatch(UiWindowFingerprint expected, UiWindowFingerprint current)
    {
        if (expected.ProcessId != current.ProcessId || expected.ProcessStartTime is null
            || expected.ProcessStartTime != current.ProcessStartTime) return "process_changed";
        if (expected.Handle == IntPtr.Zero || expected.Handle != current.Handle) return "window_replaced";
        if (expected.Left != current.Left || expected.Top != current.Top
            || expected.Right != current.Right || expected.Bottom != current.Bottom) return "geometry_changed";
        if (!string.Equals(expected.Title, current.Title, StringComparison.Ordinal)
            || !string.Equals(expected.ClassName, current.ClassName, StringComparison.Ordinal)) return "window_identity_changed";
        if (string.IsNullOrEmpty(expected.RuntimeId)
            || !string.Equals(expected.RuntimeId, current.RuntimeId, StringComparison.Ordinal)) return "automation_identity_changed";
        return null;
    }
}

public sealed record UiStageResult(bool Ok, string Stage, string? ErrorCode = null, string? Message = null,
    JsonObject? Evidence = null)
{
    public static UiStageResult Success(string stage, JsonObject? evidence = null) => new(true, stage, null, null, evidence);
    public static UiStageResult Failure(string stage, string code, string message, JsonObject? evidence = null) =>
        new(false, stage, code, message, evidence);
}

/// <summary>
/// Cubase-owned UI used by workflows. Every implementation must apply the window ownership policy (verified Cubase
/// PID and start time, owner chain, stage role) and must never act on a window it did not find for the declared stage.
/// </summary>
public interface IWorkflowUi
{
    Task<JsonObject> InspectAsync(JsonObject? arguments, string clientSessionId);
    JsonObject Invoke(JsonObject arguments, string clientSessionId);
    /// <summary>Checks, without consuming anything, that the token/snapshot of a UI input is live and owned by the caller.</summary>
    bool IsInputTargetValid(JsonObject arguments, string clientSessionId, out string reason);
    Task<JsonObject> ObserveProjectTextAsync(CancellationToken cancellationToken);

    bool HasOpenFileDialog();
    bool HasOpenMidiImportFileDialog();
    /// <summary>Captures existing top-level window handles before a command is dispatched.</summary>
    UiDialogBaseline CaptureDialogBaseline();
    Task<JsonObject> OpenMidiImportDialogViaMenuAsync(UiDialogBaseline baseline, CancellationToken cancellationToken);
    /// <summary>Dismisses only a project-folder dialog whose handle already existed in the pre-dispatch baseline.</summary>
    Task<JsonObject?> DismissProjectFolderDialogAsync(UiDialogBaseline baseline, CancellationToken cancellationToken);
    Task<JsonObject> SubmitFileDialogAsync(string absolutePath, UiDialogBaseline baseline, CancellationToken cancellationToken);
    Task<JsonObject?> ChooseExistingProjectForMidiImportAsync(UiDialogBaseline baseline, CancellationToken cancellationToken);
    Task<JsonObject> WaitForMidiImportStageAsync(int timeoutMilliseconds, UiDialogBaseline baseline, CancellationToken cancellationToken);
    Task<JsonObject?> AcceptImportOptionsAsync(UiDialogBaseline baseline, CancellationToken cancellationToken);

    /// <summary>Finds only a dialog absent from the pre-dispatch baseline; a pre-existing user dialog is never adopted.</summary>
    Task<UiDialogRef?> WaitForDialogAsync(string kind, TimeSpan timeout, UiDialogBaseline baseline, CancellationToken cancellationToken);
    bool IsDialogOpen(UiDialogRef dialog);
    Task<UiStageResult> SubmitPathAsync(UiDialogRef dialog, string absolutePath, CancellationToken cancellationToken);
    Task<UiStageResult> AnswerPromptAsync(UiDialogRef prompt, bool accept, CancellationToken cancellationToken);
    Task<UiStageResult> FillAddTrackDialogAsync(UiDialogRef dialog, string name, CancellationToken cancellationToken);
    Task<UiStageResult> TypeRenameTextAsync(string name, CancellationToken cancellationToken);
    /// <summary>Brings the verified Cubase main window to the foreground; sends no keys.</summary>
    Task<UiStageResult> ActivateCubaseAsync(CancellationToken cancellationToken);
    /// <summary>Reads the export dialog's settings back and compares them with the request; starts nothing.</summary>
    Task<UiStageResult> ReadExportSettingsAsync(UiDialogRef dialog, string directory, string fileName,
        CancellationToken cancellationToken);
    /// <summary>Types the export file name and closes the dialog, which is when Cubase keeps the name; starts nothing.</summary>
    Task<UiStageResult> CommitExportNameAsync(UiDialogRef dialog, string fileName, CancellationToken cancellationToken);
    Task<UiStageResult> CancelDialogAsync(UiDialogRef dialog, CancellationToken cancellationToken);
    /// <summary>Recognized text of a bound dialog (PrintWindow + agreeing multi-scale Windows OCR); null when uncertain.</summary>
    Task<string?> ReadDialogTextAsync(UiDialogRef dialog, CancellationToken cancellationToken);
    /// <summary>Presses the default button (Enter) of a bound dialog while it is the verified foreground window.</summary>
    Task<UiStageResult> PressDefaultButtonAsync(UiDialogRef dialog, CancellationToken cancellationToken);
}

public sealed record PluginCatalogEntry(string Uid, string Name, string? Vendor, string? Category, bool Available);

public sealed record PluginCatalogSnapshot(bool Available, string Source, IReadOnlyList<PluginCatalogEntry> Entries,
    string? UnavailableReason, long? SlotObjectId = null);

/// <summary>
/// Installed plug-in UIDs and slot identity read-back. The production provider reports the catalog as unavailable:
/// the installed MIDI Remote API declares no plug-in enumeration member, and UIDs are never derived from names.
/// </summary>
public interface IPluginCatalogProvider
{
    Task<PluginCatalogSnapshot> GetCatalogAsync(CancellationToken cancellationToken);
    /// <summary>The UID actually loaded in a slot, or null when the host offers no way to read it back.</summary>
    Task<string?> ObserveSlotPluginUidAsync(TargetIdentity target, long slotObjectId, CancellationToken cancellationToken);
}

public sealed class UnavailablePluginCatalogProvider : IPluginCatalogProvider
{
    public Task<PluginCatalogSnapshot> GetCatalogAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new PluginCatalogSnapshot(false, "midi_remote_api", [],
            "The installed MIDI Remote API declares no plug-in enumeration member, so installed plug-in UIDs cannot be listed or verified."));

    public Task<string?> ObserveSlotPluginUidAsync(TargetIdentity target, long slotObjectId, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);
}

/// <summary>Timing policy (D08). Tests shorten these; production uses the defaults.</summary>
public sealed record ControllerTimings(
    ObservationTimings TransportAndMixer,
    ObservationTimings TrackAndPlugin,
    ObservationTimings Project,
    ObservationTimings Export,
    TimeSpan DialogStage,
    TimeSpan MidiImportTotal,
    ObservationTimings? PluginLoad = null)
{
    /// <summary>Observation of a plug-in assignment; a heavy instrument can keep the driver busy while it loads.</summary>
    public ObservationTimings PluginLoadTimings => PluginLoad ?? ObservationTimings.PluginLoad;

    public static readonly ControllerTimings Default = new(ObservationTimings.TransportAndMixer,
        ObservationTimings.TrackAndPlugin, ObservationTimings.Project, ObservationTimings.Export,
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
}
