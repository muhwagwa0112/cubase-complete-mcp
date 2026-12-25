using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace CubaseCompleteMcp.Broker;

/// <summary>
/// Workflow dialog stages for tracks, projects and export, driven through native window handles.
/// Live findings on Cubase 15.0.10 (Korean Windows): the Windows common file dialogs expose their file-name field and
/// Save/Open/Cancel buttons to UI Automation only as unnamed/localized panes, and Cubase's own dialogs (Add Track,
/// Export Audio Mixdown) expose no controls at all. Common dialogs are therefore driven by their stable Win32 control IDs
/// (file name 1001/1148, IDOK 1, IDCANCEL 2, IDYES 6, IDNO 7) with WM_SETTEXT/WM_COMMAND, which needs no focus; Cubase
/// dialogs are driven by keyboard only while they are the verified foreground window. A dialog is accepted only when
/// it belongs to the identity-verified Cubase process and its title matches the stage; it is then bound to an opaque ID.
/// </summary>
public sealed partial class CubaseUiAutomation
{
    private readonly ConcurrentDictionary<string, OwnedDialog> _dialogs = new(StringComparer.Ordinal);

    private sealed record OwnedDialog(string Id, string Kind, IntPtr Handle, CubaseWindowTarget Target, string Title);

    private sealed record DialogSignature(string[] TitleFragments, bool CommonDialog, Func<IntPtr, bool> Structure);

    private const int IdOk = 1, IdCancel = 2, IdYes = 6, IdNo = 7;

    private static DialogSignature SignatureFor(string kind) => kind switch
    {
        DialogKinds.FileOpen => new(["Open Project", "프로젝트 열기", "Open", "열기"], true, handle => FileNameEdit(handle) != IntPtr.Zero && HasControl(handle, IdOk)),
        DialogKinds.FileSave => new(["Save As", "다른 이름으로 저장", "Save Project", "프로젝트 저장"], true, handle => FileNameEdit(handle) != IntPtr.Zero && HasControl(handle, IdOk)),
        DialogKinds.OverwritePrompt => new(["Confirm Save As", "다른 이름으로 저장 확인", "Save As", "다른 이름으로 저장", "Replace", "바꾸"], true,
            handle => FileNameEdit(handle) == IntPtr.Zero && HasControl(handle, IdYes) && HasControl(handle, IdNo)),
        DialogKinds.ExportAudio => new(["Export Audio Mixdown", "오디오 믹스다운 내보내기"], false, _ => true),
        DialogKinds.AddTrack => new(["Add Track", "트랙 추가"], false, _ => true),
        DialogKinds.CubasePrompt => new(["Cubase Pro", "Cubase"], false, handle => ClassName(handle) != "#32770"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown workflow dialog kind.")
    };

    public async Task<UiDialogRef?> WaitForDialogAsync(string kind, TimeSpan timeout, UiDialogBaseline baseline,
        CancellationToken cancellationToken)
    {
        var signature = SignatureFor(kind);
        var process = processInspector.Inspect();
        if (!process.Running || process.ProcessId is null) return null;
        var target = CreateTarget(process);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = RefreshTarget(target);
            if (current.IdentityVerified)
            {
                foreach (var (handle, title) in ProcessWindows(current.ProcessId))
                {
                    if (baseline.Contains(handle)) continue;
                    if (!TitleMatches(kind, title, signature) || !signature.Structure(handle)) continue;
                    if (signature.CommonDialog && ClassName(handle) != "#32770") continue;
                    var id = "dlg_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
                    _dialogs[id] = new OwnedDialog(id, kind, handle, current, title);
                    return new UiDialogRef(id, kind, title);
                }
            }
            if (clock.Elapsed >= timeout) return null;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool TitleMatches(string kind, string title, DialogSignature signature) => kind == DialogKinds.CubasePrompt
        ? signature.TitleFragments.Any(fragment => title.Equals(fragment, StringComparison.Ordinal))
        : signature.TitleFragments.Any(fragment => title.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    public bool IsDialogOpen(UiDialogRef dialog) =>
        _dialogs.TryGetValue(dialog.Id, out var owned) && IsWindow(owned.Handle) && IsWindowVisible(owned.Handle);

    /// <summary>Re-validates that the bound window is still the same live dialog of the same Cubase process.</summary>
    private OwnedDialog? Revalidate(UiDialogRef dialog)
    {
        if (!_dialogs.TryGetValue(dialog.Id, out var owned) || owned.Kind != dialog.Kind) return null;
        if (!IsWindow(owned.Handle) || !IsWindowVisible(owned.Handle) || !RefreshTarget(owned.Target).IdentityVerified)
        {
            _dialogs.TryRemove(dialog.Id, out _);
            return null;
        }
        _ = GetWindowThreadProcessId(owned.Handle, out var pid);
        if (pid != owned.Target.ProcessId)
        {
            _dialogs.TryRemove(dialog.Id, out _);
            return null;
        }
        return owned;
    }

    private void PruneDialogs()
    {
        foreach (var pair in _dialogs)
        {
            if (!IsWindow(pair.Value.Handle) || !IsWindowVisible(pair.Value.Handle))
                _dialogs.TryRemove(pair.Key, out _);
        }
    }

    private static bool TryActivateWindowOnce(IntPtr handle, bool allowRestore = true)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle) || !IsWindowVisible(handle)) return false;
        if (!allowRestore && IsIconic(handle)) return false;
        if (IsExactForeground(handle)) return true;
        var foreground = GetForegroundWindow();
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        var current = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != current && AttachThreadInput(current, foregroundThread, true);
        try
        {
            if (allowRestore && IsIconic(handle)) _ = ShowWindow(handle, 9 /* SW_RESTORE */);
            _ = BringWindowToTop(handle);
            _ = SetForegroundWindow(handle);
        }
        finally
        {
            if (attached) _ = AttachThreadInput(current, foregroundThread, false);
        }
        return IsExactForeground(handle);
    }

    private static async Task<(bool Ok, int Attempts)> EnsureWindowForegroundAsync(IntPtr handle,
        CancellationToken cancellationToken, int maxAttempts = 10, bool allowRestore = true)
    {
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryActivateWindowOnce(handle, allowRestore)) return (true, attempt);
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        return (IsExactForeground(handle), maxAttempts);
    }

    private static bool EnsureWindowForegroundSync(IntPtr handle, int maxAttempts = 10, bool allowRestore = true)
    {
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (TryActivateWindowOnce(handle, allowRestore)) return true;
            Thread.Sleep(50);
        }
        return IsExactForeground(handle);
    }

    public async Task<UiStageResult> SubmitPathAsync(UiDialogRef dialog, string absolutePath, CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(absolutePath)) return UiStageResult.Failure("submit_path", "INVALID_ARGUMENT", "Path must be absolute.");
        var owned = Revalidate(dialog);
        if (owned is null) return UiStageResult.Failure("submit_path", "WORKFLOW_DIALOG_LOST", "The bound file dialog is no longer open.");
        var edit = FileNameEdit(owned.Handle);
        if (edit == IntPtr.Zero || !HasControl(owned.Handle, IdOk))
            return UiStageResult.Failure("submit_path", "WORKFLOW_CONTROL_MISSING", "The file dialog has no file-name field (1001/1148) or accept button (IDOK).");
        var full = Path.GetFullPath(absolutePath);
        // Live on Cubase 15.0.10 the Save As item dialog ignores text set with WM_SETTEXT and saves under its prefilled
        // name, so the path is typed while the file-name field itself has keyboard focus, then read back before IDOK.
        var (activated, _) = await EnsureWindowForegroundAsync(owned.Handle, cancellationToken).ConfigureAwait(false);
        if (!activated)
            return UiStageResult.Failure("submit_path", "FOREGROUND_NOT_DIALOG", "The file dialog is not the foreground window; nothing was typed or submitted.");
        if (!UiInputGuard.IsExpectedControl(edit, FocusedWindow(owned.Handle)))
            return UiStageResult.Failure("submit_path", "FILE_NAME_NOT_FOCUSED", "The file-name field does not have keyboard focus; nothing was typed or submitted.");
        SendKeyChord("ctrl+a");
        if (!IsExactForeground(owned.Handle) || !UiInputGuard.IsExpectedControl(edit, FocusedWindow(owned.Handle)))
            return UiStageResult.Failure("submit_path", "FOREGROUND_NOT_DIALOG", "The file dialog or file-name focus changed before text was typed; nothing was submitted.");
        SendUnicodeText(full);
        string echoed = string.Empty;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            echoed = WindowText(edit);
            if (string.Equals(echoed, full, StringComparison.Ordinal)) break;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
        if (!string.Equals(echoed, full, StringComparison.Ordinal))
            return UiStageResult.Failure("submit_path", "WORKFLOW_CONTROL_MISSING", "The file-name field did not show the typed path; it was not submitted.",
                new JsonObject { ["field_text"] = echoed });
        PressDialogButton(owned.Handle, IdOk);
        for (var attempt = 0; attempt < 50; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsWindow(owned.Handle) || !IsWindowVisible(owned.Handle))
            {
                _dialogs.TryRemove(dialog.Id, out _);
                return UiStageResult.Success("submit_path", new JsonObject { ["dialog_closed"] = true, ["path"] = full });
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        return UiStageResult.Success("submit_path", new JsonObject { ["dialog_closed"] = false, ["path"] = full });
    }

    public Task<UiStageResult> AnswerPromptAsync(UiDialogRef prompt, bool accept, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var owned = Revalidate(prompt);
        if (owned is null) return Task.FromResult(UiStageResult.Failure("answer_prompt", "WORKFLOW_DIALOG_LOST", "The prompt is no longer open."));
        var button = accept ? IdYes : IdNo;
        if (!HasControl(owned.Handle, button))
            return Task.FromResult(UiStageResult.Failure("answer_prompt", "WORKFLOW_CONTROL_MISSING", "The prompt does not have the expected Yes/No buttons."));
        PressDialogButton(owned.Handle, button);
        _dialogs.TryRemove(prompt.Id, out _);
        return Task.FromResult(UiStageResult.Success("answer_prompt", new JsonObject { ["button_id"] = button, ["accepted"] = accept }));
    }

    public async Task<UiStageResult> FillAddTrackDialogAsync(UiDialogRef dialog, string name, CancellationToken cancellationToken)
    {
        var owned = Revalidate(dialog);
        if (owned is null) return UiStageResult.Failure("add_track", "WORKFLOW_DIALOG_LOST", "The Add Track dialog is no longer open.");
        // Cubase focuses the Name field when the dialog opens; Enter triggers the default Add Track button.
        var typed = await TypeIntoForegroundAsync(owned.Handle, name, pressEnter: true, cancellationToken).ConfigureAwait(false);
        if (!typed.Ok) return typed;
        for (var attempt = 0; attempt < 50 && IsWindow(owned.Handle) && IsWindowVisible(owned.Handle); attempt++)
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        var closed = !IsWindow(owned.Handle) || !IsWindowVisible(owned.Handle);
        if (closed) _dialogs.TryRemove(dialog.Id, out _);
        return UiStageResult.Success("add_track", new JsonObject { ["dialog_closed"] = closed });
    }

    /// <summary>
    /// Types into the rename field opened by the guarded rename command. Keys are sent only while the foreground
    /// window belongs to the identity-verified Cubase process.
    /// </summary>
    public async Task<UiStageResult> TypeRenameTextAsync(string name, CancellationToken cancellationToken)
    {
        await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        var process = processInspector.Inspect();
        if (!process.Running || process.ProcessId is null) return UiStageResult.Failure("rename_text", "CUBASE_NOT_RUNNING", "Cubase is not running.");
        var target = CreateTarget(process);
        if (!target.IdentityVerified || !IsExactForeground(process.WindowHandle))
            return UiStageResult.Failure("rename_text", "FOREGROUND_NOT_CUBASE",
                "The verified Cubase main window is not the exact foreground window; no keys were sent.");
        SendKeyChord("ctrl+a");
        SendUnicodeText(name);
        SendKeyChord("enter");
        return UiStageResult.Success("rename_text", new JsonObject { ["characters"] = name.Length });
    }

    /// <summary>
    /// Brings the identity-verified Cubase main window to the foreground before a keyboard stage. Windows refuses
    /// SetForegroundWindow to a background process, so the broker briefly attaches its input queue to the current
    /// foreground thread; no keystrokes are sent. Fails when Cubase is still not in front afterwards.
    /// </summary>
    public async Task<UiStageResult> ActivateCubaseAsync(CancellationToken cancellationToken)
    {
        var process = processInspector.Inspect();
        if (!process.Running || process.ProcessId is null) return UiStageResult.Failure("activate", "CUBASE_NOT_RUNNING", "Cubase is not running.");
        if (!CreateTarget(process).IdentityVerified || process.WindowHandle == IntPtr.Zero)
            return UiStageResult.Failure("activate", "FOREGROUND_NOT_CUBASE", "The Cubase main window could not be identified; no focus change was attempted.");
        var (ok, attempts) = await EnsureWindowForegroundAsync(process.WindowHandle, cancellationToken).ConfigureAwait(false);
        return ok
            ? UiStageResult.Success("activate", new JsonObject { ["attempts"] = attempts })
            : UiStageResult.Failure("activate", "FOREGROUND_NOT_CUBASE", "Cubase did not become the foreground window; no keys were sent.");
    }

    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command);

    private static readonly double[] ExportOcrScales = [2.0, 2.5, 3.0, 4.0];

    /// <summary>
    /// Reads every scale pass, even after an earlier pass would have been sufficient on its own. A later pass can
    /// contradict an earlier one, so no intermediate success is allowed to stop collection before the final decision.
    /// This pure OCR-pass stage is called by the bound-dialog adapter and can be tested with a fake recognizer.
    /// </summary>
    public static async Task<UiStageResult> ReadExportSettingsFromCaptureAsync(string capture, string directory,
        string fileName, Func<string, double, Task<JsonArray>> recognize)
    {
        var passes = new List<JsonArray>();
        foreach (var scale in ExportOcrScales)
            passes.Add(await recognize(capture, scale).ConfigureAwait(false));
        var reading = ExportDialogReading.Verify(passes, directory, fileName);
        reading.Evidence["capture"] = capture;
        return reading.Ok
            ? UiStageResult.Success("export_read", reading.Evidence)
            : UiStageResult.Failure("export_read", reading.ErrorCode ?? ExportDialogReading.SettingsMismatchCode,
                reading.Message!, reading.Evidence);
    }

    /// <summary>
    /// Cubase's Export Audio Mixdown dialog exposes no controls to UI Automation or Win32, so its settings are read back
    /// by OCR of the dialog and compared with a 48 kHz/24-bit WAV at the requested directory (Path follows "Use Project
    /// Mixdown Folder"). Evidence carries only_name_differs when everything but the file name matches.
    /// </summary>
    public async Task<UiStageResult> ReadExportSettingsAsync(UiDialogRef dialog, string directory, string fileName,
        CancellationToken cancellationToken)
    {
        var owned = Revalidate(dialog);
        if (owned is null) return UiStageResult.Failure("export_read", "WORKFLOW_DIALOG_LOST", "The export dialog is no longer open.");
        await Task.Delay(300, cancellationToken).ConfigureAwait(false); // let the dialog finish painting
        var capture = CaptureWindow(owned.Handle, "export-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant());
        if (capture is null) return UiStageResult.Failure("export_read", "EXPORT_SETTINGS_UNREADABLE", "The export dialog could not be captured for read-back.");
        // Short English words on Cubase's grey fields are recognized at some upscales and missed at others.
        return await ReadExportSettingsFromCaptureAsync(capture, directory, fileName, RecognizeTextAsync).ConfigureAwait(false);
    }

    /// <summary>
    /// Live on Cubase 15.0.30: the dialog opens with its Name field focused and selected, but a typed name takes effect
    /// only when the dialog closes (Enter and Tab do not commit it while the dialog is open). The name is therefore
    /// typed while the dialog is the verified foreground window and the dialog is closed; the caller reopens it and
    /// reads the settings back before anything is exported.
    /// </summary>
    public async Task<UiStageResult> CommitExportNameAsync(UiDialogRef dialog, string fileName, CancellationToken cancellationToken)
    {
        var owned = Revalidate(dialog);
        if (owned is null) return UiStageResult.Failure("export_name", "WORKFLOW_DIALOG_LOST", "The export dialog is no longer open.");
        var typed = await TypeIntoForegroundAsync(owned.Handle, fileName, pressEnter: false, cancellationToken).ConfigureAwait(false);
        if (!typed.Ok) return typed;
        await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        var closed = await CloseOwnedDialogAsync(owned, cancellationToken).ConfigureAwait(false);
        if (closed) _dialogs.TryRemove(dialog.Id, out _);
        return closed
            ? UiStageResult.Success("export_name", new JsonObject { ["characters"] = fileName.Length })
            : UiStageResult.Failure("export_name", "WORKFLOW_DIALOG_LEFT_OPEN", "The export dialog did not close after the name was typed.");
    }

    /// <summary>Closes a Cubase-drawn dialog with WM_CLOSE and waits until its window is gone.</summary>
    private static async Task<bool> CloseOwnedDialogAsync(OwnedDialog owned, CancellationToken cancellationToken)
    {
        _ = PostMessage(owned.Handle, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        for (var attempt = 0; attempt < 30 && IsWindow(owned.Handle) && IsWindowVisible(owned.Handle); attempt++)
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        return !IsWindow(owned.Handle) || !IsWindowVisible(owned.Handle);
    }

    /// <summary>Cancels a dialog this workflow bound earlier. Any other window is refused.</summary>
    public async Task<UiStageResult> CancelDialogAsync(UiDialogRef dialog, CancellationToken cancellationToken)
    {
        var owned = Revalidate(dialog);
        if (owned is null) return UiStageResult.Failure("cancel", "WORKFLOW_DIALOG_LOST", "The bound dialog is no longer open.");
        if (ClassName(owned.Handle) == "#32770" && HasControl(owned.Handle, IdCancel)) PressDialogButton(owned.Handle, IdCancel);
        // Escape only abandons a text edit in Cubase's own dialogs; WM_CLOSE closes them without running their action.
        else if (!await CloseOwnedDialogAsync(owned, cancellationToken).ConfigureAwait(false))
            return UiStageResult.Failure("cancel", "WORKFLOW_DIALOG_LEFT_OPEN", "The dialog did not close.");
        _dialogs.TryRemove(dialog.Id, out _);
        return UiStageResult.Success("cancel");
    }

    public async Task<string?> ReadDialogTextAsync(UiDialogRef dialog, CancellationToken cancellationToken)
    {
        var owned = Revalidate(dialog);
        if (owned is null) return null;
        await Task.Delay(250, cancellationToken).ConfigureAwait(false); // let a newly opened prompt finish painting
        owned = Revalidate(dialog);
        if (owned is null) return null;
        var path = CaptureWindow(owned.Handle, "prompt-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant());
        if (path is null) return null;
        cancellationToken.ThrowIfCancellationRequested();
        var readings = new List<(string Multiline, string Collapsed, int LineCount)>();
        foreach (var scale in new[] { 1.0, 2.0, 3.0 })
        {
            var lines = await RecognizeTextAsync(path, scale).ConfigureAwait(false);
            var normalizedLines = lines.OfType<JsonObject>()
                .Select(line => line["text"]?.GetValue<string>())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => string.Join(" ", value!.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
                .Where(value => value.Length > 0)
                .ToArray();
            if (normalizedLines.Length > 0)
            {
                readings.Add((string.Join("\n", normalizedLines), string.Join(" ", normalizedLines), normalizedLines.Length));
            }
        }
        if (readings.Count < 2) return null;
        var firstCollapsed = readings[0].Collapsed;
        // Prompt text is safety-relevant. Every OCR pass must agree on the exact token sequence (ignoring line
        // breaks across scale factors), and we return the finest line-segmented reading so title/button rows stay
        // separable for IsActivationQuestion.
        return readings.All(reading => string.Equals(reading.Collapsed, firstCollapsed, StringComparison.OrdinalIgnoreCase))
            ? readings.OrderByDescending(reading => reading.LineCount).First().Multiline
            : null;
    }

    public async Task<UiStageResult> PressDefaultButtonAsync(UiDialogRef dialog, CancellationToken cancellationToken)
    {
        var owned = Revalidate(dialog);
        if (owned is null) return UiStageResult.Failure("default_button", "WORKFLOW_DIALOG_LOST", "The bound dialog is no longer open.");
        var (activated, _) = await EnsureWindowForegroundAsync(owned.Handle, cancellationToken).ConfigureAwait(false);
        if (!activated)
            return UiStageResult.Failure("default_button", "FOREGROUND_NOT_DIALOG", "The owned dialog is not the foreground window; no key was sent.");
        SendKeyChord("enter");
        _dialogs.TryRemove(dialog.Id, out _);
        return UiStageResult.Success("default_button");
    }

    private async Task<UiStageResult> TypeIntoForegroundAsync(IntPtr dialog, string? text, bool pressEnter, CancellationToken cancellationToken,
        bool escape = false)
    {
        var (activated, _) = await EnsureWindowForegroundAsync(dialog, cancellationToken).ConfigureAwait(false);
        if (!activated)
            return UiStageResult.Failure("keyboard", "FOREGROUND_NOT_DIALOG", "The owned dialog is not the foreground window; no keys were sent.");
        if (escape) { SendKeyChord("escape"); return UiStageResult.Success("keyboard"); }
        SendKeyChord("ctrl+a");
        if (!IsExactForeground(dialog))
            return UiStageResult.Failure("keyboard", "FOREGROUND_NOT_DIALOG", "The owned dialog lost foreground after Ctrl+A; no text or Enter was sent.");
        if (!string.IsNullOrEmpty(text)) SendUnicodeText(text);
        if (pressEnter)
        {
            if (!IsExactForeground(dialog))
                return UiStageResult.Failure("keyboard", "FOREGROUND_NOT_DIALOG", "The owned dialog lost foreground before Enter; Enter was not sent.");
            SendKeyChord("enter");
        }
        return UiStageResult.Success("keyboard", new JsonObject { ["characters"] = text?.Length ?? 0 });
    }

    /// <summary>
    /// Submits the MIDI import file dialog through its Win32 controls. Returns null when no such dialog is found,
    /// so the caller can fall back to UI Automation.
    /// </summary>
    private async Task<JsonObject?> SubmitMidiFileDialogNativeAsync(CubaseWindowTarget target, string absolutePath,
        UiDialogBaseline baseline, CancellationToken cancellationToken)
    {
        IntPtr dialog = IntPtr.Zero;
        string title = string.Empty;
        for (var attempt = 0; attempt < 30 && dialog == IntPtr.Zero; attempt++)
        {
            var current = RefreshTarget(target);
            if (!current.IdentityVerified) return null;
            (dialog, title) = NativeFileDialog(current.ProcessId, midiImportOnly: true, baseline);
            if (dialog == IntPtr.Zero) await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        if (dialog == IntPtr.Zero) return null;
        var full = Path.GetFullPath(absolutePath);
        var edit = FileNameEdit(dialog);
        _ = SendMessage(edit, 0x000C /* WM_SETTEXT */, IntPtr.Zero, full);
        if (!string.Equals(WindowText(edit), full, StringComparison.Ordinal)) return null;
        PressDialogButton(dialog, IdOk);
        var consecutiveAbsent = 0;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = RefreshTarget(target);
            if (!current.IdentityVerified)
            {
                consecutiveAbsent = 0;
                break;
            }
            var stillOpen = (IsWindow(dialog) && IsWindowVisible(dialog))
                || NativeFileDialog(current.ProcessId, midiImportOnly: true, baseline).Handle != IntPtr.Zero;
            consecutiveAbsent = stillOpen ? 0 : consecutiveAbsent + 1;
            if (Core.MidiImportWorkflowPolicy.IsFileDialogClosureStable(consecutiveAbsent)) break;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        var closed = Core.MidiImportWorkflowPolicy.IsFileDialogClosureStable(consecutiveAbsent);
        return new JsonObject
        {
            ["dialog_title"] = title, ["button"] = "IDOK", ["path"] = full, ["submitted"] = true, ["dialog_closed"] = closed,
            ["method"] = "win32_control_ids", ["unverified_reason"] = Core.MidiImportWorkflowPolicy.SubmissionUnverifiedReason(closed)
        };
    }

    /// <summary>
    /// A visible common file dialog of the process (class #32770 with a file-name Edit and IDOK), optionally only the
    /// MIDI import one. UI Automation does not list these dialogs on Cubase 15, so stage detection uses this.
    /// </summary>
    private static (IntPtr Handle, string Title) NativeFileDialog(int processId, bool midiImportOnly,
        UiDialogBaseline? baseline = null)
    {
        foreach (var (handle, windowTitle) in ProcessWindows(processId))
        {
            if (baseline?.Contains(handle) == true) continue;
            if (ClassName(handle) != "#32770" || FileNameEdit(handle) == IntPtr.Zero || !HasControl(handle, IdOk)) continue;
            if (midiImportOnly && !IsMidiImportDialogTitle(windowTitle)) continue;
            return (handle, windowTitle);
        }
        return (IntPtr.Zero, string.Empty);
    }

    // ---- native helpers ----------------------------------------------------------------------------------------

    private static List<(IntPtr Handle, string Title)> ProcessWindows(int processId)
    {
        var windows = new List<(IntPtr, string)>();
        _ = EnumWindows((handle, parameter) =>
        {
            _ = GetWindowThreadProcessId(handle, out var owner);
            if (owner == processId && IsWindowVisible(handle)) windows.Add((handle, WindowText(handle)));
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static List<IntPtr> ChildWindows(IntPtr parent)
    {
        var children = new List<IntPtr>();
        _ = EnumChildWindows(parent, (handle, _) => { children.Add(handle); return true; }, IntPtr.Zero);
        return children;
    }

    private static bool HasControl(IntPtr dialog, int id) => ChildWindows(dialog).Any(child => GetDlgCtrlID(child) == id && IsWindowVisible(child));

    /// <summary>The Edit control of the common dialog file-name box (1001 in the item dialog, 1148 in the legacy one).</summary>
    private static IntPtr FileNameEdit(IntPtr dialog)
    {
        var children = ChildWindows(dialog);
        var direct = children.FirstOrDefault(child => ClassName(child) == "Edit" && GetDlgCtrlID(child) is 1001 or 1148 && IsWindowVisible(child));
        if (direct != IntPtr.Zero) return direct;
        foreach (var box in children.Where(child => GetDlgCtrlID(child) is 1001 or 1148 && ClassName(child).StartsWith("ComboBox", StringComparison.Ordinal)))
        {
            var edit = ChildWindows(box).FirstOrDefault(child => ClassName(child) == "Edit");
            if (edit != IntPtr.Zero) return edit;
        }
        return IntPtr.Zero;
    }

    private static void PressDialogButton(IntPtr dialog, int id)
    {
        var button = ChildWindows(dialog).FirstOrDefault(child => GetDlgCtrlID(child) == id);
        _ = PostMessage(dialog, 0x0111 /* WM_COMMAND */, new IntPtr(id), button); // BN_CLICKED (0) in the high word
    }

    private static string ClassName(IntPtr handle)
    {
        var builder = new StringBuilder(256);
        _ = GetClassName(handle, builder, builder.Capacity);
        return builder.ToString();
    }

    private static string WindowText(IntPtr handle)
    {
        var length = (int)SendMessage(handle, 0x000E /* WM_GETTEXTLENGTH */, IntPtr.Zero, IntPtr.Zero);
        var builder = new StringBuilder(Math.Max(length + 1, 256));
        _ = SendMessage(handle, 0x000D /* WM_GETTEXT */, new IntPtr(builder.Capacity), builder);
        return builder.ToString();
    }

    /// <summary>The window with keyboard focus in the dialog's GUI thread, or zero.</summary>
    private static IntPtr FocusedWindow(IntPtr dialog)
    {
        var thread = GetWindowThreadProcessId(dialog, out _);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(thread, ref info) ? info.Focus : IntPtr.Zero;
    }

    private static bool IsExactForeground(IntPtr handle) =>
        handle != IntPtr.Zero && IsWindow(handle) && IsWindowVisible(handle)
        && UiInputGuard.IsExactForeground(handle, GetForegroundWindow());

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Active;
        public IntPtr Focus;
        public IntPtr Capture;
        public IntPtr MenuOwner;
        public IntPtr MoveSize;
        public IntPtr Caret;
        public int CaretLeft, CaretTop, CaretRight, CaretBottom;
    }

    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
    private delegate bool EnumChildCallback(IntPtr handle, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumChildCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder name, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr handle, uint message, IntPtr wParam, StringBuilder lParam);
}
