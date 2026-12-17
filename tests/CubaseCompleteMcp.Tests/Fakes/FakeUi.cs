using System.Text.Json.Nodes;
using CubaseCompleteMcp.Broker;

namespace CubaseCompleteMcp.Tests.Fakes;

/// <summary>
/// Scripted UI state machine for workflow tests. Each dialog kind can be made to appear or not; actions are
/// counted so tests can prove that no key/click reached a window the workflow did not own.
/// </summary>
public sealed class FakeUi : IWorkflowUi
{
    public HashSet<string> AvailableDialogs { get; } = new(StringComparer.Ordinal);
    public List<string> Actions { get; } = [];
    public Func<string, string, bool>? OnSubmitPath { get; set; }
    public Func<string, bool>? OnFillAddTrack { get; set; }
    public Func<string, bool>? OnRenameText { get; set; }
    public bool OverwritePromptOnSave { get; set; }
    public bool? LastPromptAnswer { get; private set; }
    public string MidiStageAfterCommand { get; set; } = "midi_file_dialog";
    public string MidiStageAfterSubmit { get; set; } = "none";
    public Action<string>? OnMidiSubmit { get; set; }
    public int MenuFallbacks { get; private set; }
    public int MidiSubmissions { get; private set; }
    public int OptionsAccepted { get; private set; }
    private readonly Dictionary<string, UiDialogRef> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IntPtr> _dialogHandles = new(StringComparer.Ordinal);
    private long _nextHandle;

    public Task<JsonObject> InspectAsync(JsonObject? arguments, string clientSessionId) =>
        Task.FromResult(new JsonObject { ["snapshot_id"] = "snap" });

    public HashSet<string> LiveSnapshots { get; } = new(StringComparer.Ordinal) { "snap" };

    public bool IsInputTargetValid(JsonObject arguments, string clientSessionId, out string reason)
    {
        var ok = arguments["snapshot_id"]?.GetValue<string>() is { } id && LiveSnapshots.Contains(id);
        reason = ok ? string.Empty : "expired";
        return ok;
    }

    public JsonObject Invoke(JsonObject arguments, string clientSessionId)
    {
        Actions.Add("invoke:" + arguments["action"]);
        return new JsonObject { ["invoked"] = true };
    }

    public Task<JsonObject> ObserveProjectTextAsync(CancellationToken cancellationToken) => Task.FromResult(new JsonObject { ["text"] = "" });
    public bool HasOpenFileDialog() => _open.Values.Any(dialog =>
        dialog.Kind is DialogKinds.FileOpen or DialogKinds.FileSave or DialogKinds.ExportAudio or DialogKinds.OverwritePrompt);
    public bool HasOpenMidiImportFileDialog() => _open.Values.Any(dialog => dialog.Kind == "midi_import");

    private IntPtr HandleFor(string dialogId)
    {
        if (!_dialogHandles.TryGetValue(dialogId, out var handle))
        {
            handle = new IntPtr(++_nextHandle);
            _dialogHandles[dialogId] = handle;
        }
        return handle;
    }

    /// <summary>Simulates a user dialog that is already visible before a workflow captures its baseline.</summary>
    public UiDialogRef OpenExistingDialog(string kind, string? title = null)
    {
        var dialog = new UiDialogRef("dlg-existing-" + (_nextHandle + 1), kind, title ?? kind);
        HandleFor(dialog.Id);
        _open[dialog.Id] = dialog;
        return dialog;
    }

    public UiDialogBaseline CaptureDialogBaseline() =>
        new(_open.Keys.Select(HandleFor).ToHashSet());

    public Task<JsonObject> OpenMidiImportDialogViaMenuAsync(UiDialogBaseline baseline, CancellationToken cancellationToken)
    {
        MenuFallbacks++;
        Actions.Add("menu_fallback");
        return Task.FromResult(new JsonObject { ["opened"] = true });
    }

    private bool _submittedThisImport;

    /// <summary>Called at the start of every import workflow; resets the per-import stage script.</summary>
    public Task<JsonObject?> DismissProjectFolderDialogAsync(UiDialogBaseline baseline, CancellationToken cancellationToken)
    {
        _submittedThisImport = false;
        // Only a folder dialog that was already present at baseline is stale recovery material.
        var stale = _open.Values.FirstOrDefault(dialog => dialog.Kind == "project_folder"
            && baseline.Contains(HandleFor(dialog.Id)));
        if (stale is null) return Task.FromResult<JsonObject?>(null);
        _open.Remove(stale.Id);
        Actions.Add("dismiss:" + stale.Id);
        return Task.FromResult<JsonObject?>(new JsonObject { ["dialog_title"] = stale.Title, ["dismissed"] = true });
    }

    public TimeSpan SubmitDelay { get; set; }

    public async Task<JsonObject> SubmitFileDialogAsync(string absolutePath, UiDialogBaseline baseline, CancellationToken cancellationToken)
    {
        MidiSubmissions++;
        if (SubmitDelay > TimeSpan.Zero) await Task.Delay(SubmitDelay, cancellationToken);
        _submittedThisImport = true;
        Actions.Add("midi_submit");
        OnMidiSubmit?.Invoke(absolutePath);
        return new JsonObject { ["dialog_closed"] = true, ["path"] = absolutePath };
    }

    public Task<JsonObject?> ChooseExistingProjectForMidiImportAsync(UiDialogBaseline baseline, CancellationToken cancellationToken) =>
        Task.FromResult<JsonObject?>(new JsonObject { ["existing_project_selected"] = true });

    public Task<JsonObject> WaitForMidiImportStageAsync(int timeoutMilliseconds, UiDialogBaseline baseline, CancellationToken cancellationToken)
    {
        var stage = _submittedThisImport ? MidiStageAfterSubmit : MidiStageAfterCommand;
        return Task.FromResult(new JsonObject { ["stage"] = stage });
    }

    public Task<JsonObject?> AcceptImportOptionsAsync(UiDialogBaseline baseline, CancellationToken cancellationToken)
    {
        OptionsAccepted++;
        Actions.Add("accept_options");
        MidiStageAfterSubmit = "none";
        return Task.FromResult<JsonObject?>(new JsonObject { ["accepted"] = true });
    }

    public Task<UiDialogRef?> WaitForDialogAsync(string kind, TimeSpan timeout, UiDialogBaseline baseline,
        CancellationToken cancellationToken)
    {
        if (kind == DialogKinds.OverwritePrompt && OverwritePromptOnSave && Actions.Contains("submit:" + DialogKinds.FileSave))
        {
            OverwritePromptOnSave = false;
            var prompt = new UiDialogRef("dlg-prompt", kind, "Replace?");
            HandleFor(prompt.Id);
            _open[prompt.Id] = prompt;
            return Task.FromResult<UiDialogRef?>(prompt);
        }
        if (AvailableDialogs.Remove(kind))
        {
            var dialog = new UiDialogRef("dlg-" + kind + "-" + (_nextHandle + 1), kind, kind);
            HandleFor(dialog.Id);
            _open[dialog.Id] = dialog;
            return Task.FromResult<UiDialogRef?>(baseline.Contains(HandleFor(dialog.Id)) ? null : dialog);
        }
        var existing = _open.Values.FirstOrDefault(dialog => dialog.Kind == kind && !baseline.Contains(HandleFor(dialog.Id)));
        return Task.FromResult(existing);
    }

    public bool IsDialogOpen(UiDialogRef dialog) => _open.ContainsKey(dialog.Id);

    public Task<UiStageResult> SubmitPathAsync(UiDialogRef dialog, string absolutePath, CancellationToken cancellationToken)
    {
        if (!_open.ContainsKey(dialog.Id)) return Task.FromResult(UiStageResult.Failure("submit_path", "WORKFLOW_DIALOG_LOST", "not owned"));
        Actions.Add("submit:" + dialog.Kind);
        var ok = OnSubmitPath?.Invoke(dialog.Kind, absolutePath) ?? true;
        if (!OverwritePromptOnSave) _open.Remove(dialog.Id);
        return Task.FromResult(ok ? UiStageResult.Success("submit_path", new JsonObject { ["path"] = absolutePath })
            : UiStageResult.Failure("submit_path", "WORKFLOW_CONTROL_MISSING", "no field"));
    }

    public Task<UiStageResult> AnswerPromptAsync(UiDialogRef prompt, bool accept, CancellationToken cancellationToken)
    {
        Actions.Add("prompt:" + accept);
        LastPromptAnswer = accept;
        _open.Remove(prompt.Id);
        return Task.FromResult(UiStageResult.Success("answer_prompt"));
    }

    public Task<UiStageResult> FillAddTrackDialogAsync(UiDialogRef dialog, string name, CancellationToken cancellationToken)
    {
        Actions.Add("fill_add_track");
        _open.Remove(dialog.Id);
        return Task.FromResult(OnFillAddTrack?.Invoke(name) != false ? UiStageResult.Success("add_track")
            : UiStageResult.Failure("add_track", "WORKFLOW_CONTROL_MISSING", "no name field"));
    }

    public bool CubaseActivates { get; set; } = true;

    public Task<UiStageResult> ActivateCubaseAsync(CancellationToken cancellationToken)
    {
        Actions.Add("activate_cubase");
        return Task.FromResult(CubaseActivates ? UiStageResult.Success("activate")
            : UiStageResult.Failure("activate", "FOREGROUND_NOT_CUBASE", "not foreground"));
    }

    public Task<UiStageResult> TypeRenameTextAsync(string name, CancellationToken cancellationToken)
    {
        Actions.Add("rename_text");
        return Task.FromResult(OnRenameText?.Invoke(name) != false ? UiStageResult.Success("rename_text")
            : UiStageResult.Failure("rename_text", "FOREGROUND_NOT_CUBASE", "not foreground"));
    }

    /// <summary>File name the fake Export dialog currently shows; Cubase keeps a typed name only when the dialog closes.</summary>
    public string ExportDialogName { get; set; } = "acceptance";
    /// <summary>False models format, rate, depth or path that differ from the request.</summary>
    public bool ExportFormatMatches { get; set; } = true;
    /// <summary>The directory actually selected in the dialog; null means it equals the requested directory.</summary>
    public string? ExportDirectoryOverride { get; set; }
    public Func<UiStageResult?>? OnExportRead { get; set; }
    public Action? AfterExportRead { get; set; }
    /// <summary>Optional raw OCR passes supplied to the real adapter's multi-scale aggregation loop.</summary>
    public IReadOnlyList<JsonArray>? ExportOcrPasses { get; set; }
    public List<double> ExportOcrScales { get; } = [];
    public string? ExportDirectory { get; private set; }

    public async Task<UiStageResult> ReadExportSettingsAsync(UiDialogRef dialog, string directory, string fileName, CancellationToken cancellationToken)
    {
        Actions.Add("export_read:" + ExportDialogName);
        var actualDirectory = ExportDirectoryOverride ?? directory;
        ExportDirectory = actualDirectory;
        var pathMatches = SameDirectory(actualDirectory, directory);
        var nameMatches = string.Equals(ExportDialogName + ".wav", fileName + ".wav", StringComparison.OrdinalIgnoreCase);
        UiStageResult result;
        if (ExportOcrPasses is { Count: > 0 } plannedPasses)
        {
            var passIndex = 0;
            result = await CubaseUiAutomation.ReadExportSettingsFromCaptureAsync("fake-export-capture", directory, fileName,
                (_, scale) =>
                {
                    ExportOcrScales.Add(scale);
                    return Task.FromResult(plannedPasses[Math.Min(passIndex++, plannedPasses.Count - 1)]);
                });
        }
        else if (ExportFormatMatches && pathMatches && nameMatches)
        {
            result = UiStageResult.Success("export_read");
        }
        else
        {
            var code = pathMatches ? ExportDialogReading.SettingsMismatchCode : ExportDialogReading.PathUnverifiedCode;
            result = UiStageResult.Failure("export_read", code, "settings differ",
                new JsonObject
                {
                    ["only_name_differs"] = ExportFormatMatches && pathMatches && !nameMatches,
                    ["error_code"] = code
                });
        }
        if (OnExportRead?.Invoke() is { } overridden) result = overridden;
        AfterExportRead?.Invoke();
        return result;
    }

    private static bool SameDirectory(string actual, string expected)
    {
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

    public Task<UiStageResult> CommitExportNameAsync(UiDialogRef dialog, string fileName, CancellationToken cancellationToken)
    {
        Actions.Add("export_name:" + fileName);
        ExportDialogName = fileName;
        _open.Remove(dialog.Id);
        AvailableDialogs.Add(DialogKinds.ExportAudio); // the export command opens it again
        return Task.FromResult(UiStageResult.Success("export_name"));
    }

    public string? PromptText { get; set; }

    public Task<string?> ReadDialogTextAsync(UiDialogRef dialog, CancellationToken cancellationToken) => Task.FromResult(PromptText);

    public Task<UiStageResult> PressDefaultButtonAsync(UiDialogRef dialog, CancellationToken cancellationToken)
    {
        Actions.Add("default_button:" + PromptText);
        _open.Remove(dialog.Id);
        OnDefaultButton?.Invoke();
        return Task.FromResult(UiStageResult.Success("default_button"));
    }

    public Action? OnDefaultButton { get; set; }

    public Task<UiStageResult> CancelDialogAsync(UiDialogRef dialog, CancellationToken cancellationToken)
    {
        if (!_open.Remove(dialog.Id)) return Task.FromResult(UiStageResult.Failure("cancel", "WORKFLOW_DIALOG_LOST", "not owned"));
        Actions.Add("cancel:" + dialog.Kind);
        return Task.FromResult(UiStageResult.Success("cancel"));
    }
}
