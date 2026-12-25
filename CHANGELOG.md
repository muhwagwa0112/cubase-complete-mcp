# Changelog

## Unreleased

Offline validation only so far: these changes were checked against the fake host, generated driver and unit tests; a
new live Cubase acceptance run is still required before treating them as live-validated.

### Fixes

- Batch accounting now follows committed effects instead of host dispatch attempts. Document/file-only batches report
  `applied` and a real `applied_count`; `host_dispatched_count` and `local_effect_count` are separate. Local effects
  are journaled in flight before they start, partial effects survive later failure or timeout, confirmed local-only
  batches consume their approval, and `operation_id` replay applies to standalone MIDI document/file
  writes too. Validation that fails before the first durable local write returns a known error without consuming the
  approval or recording a false unknown; only failures after that point are uncertain. Journal child progress now
  records in-flight children as unknown after a crash instead of leaving them replayable.
- `export_audio` no longer accepts partial/truncated OCR paths or lossy lookalike folding. OCR passes that conflict
  are refused (`EXPORT_SETTINGS_CONFLICT`), incomplete paths return `PATH_UNVERIFIED`, and the final target identity
  is checked again immediately before Perform Audio Export.
- `cubase_status` reads the loopMIDI process, configured ports and observed MIDI ports freshly even when Cubase is
  closed, and reports `cubase_not_running` instead of a bogus handshake timeout or stale `ports_missing`.
- `cubase_midi` now honours `options.action` when the top-level action is omitted. The tool description and
  [MIDI composition](docs/midi-composition.md) examples use the actual schema: common fields at top level, additional
  action-specific fields in `options`.
- `replace_range` requires explicit `start_tick`, `end_tick` and `events` (validated before confirmation); there is no
  implicit whole-target rewrite. Tempo values that cannot be represented in the 24-bit SMF microseconds field are
  rejected instead of truncated. Same-tick rendering is deterministic and orders bank/program changes before notes.
- Operation idempotency is durable across reconnects: the journal is keyed by `operation_id` with a request
  fingerprint, completed same-request replay and unknown blocking work from a new connection, and another session's
  in-progress entry is refused. Approval consumption atomically rechecks expiry/session/operation/arguments at the
  effect boundary.
- UI automation binds only dialogs that newly appear after dispatch (visible-window baseline), rejects moved/resized,
  restarted or refocused snapshots and removes the unchecked coordinate/keyboard fallback. Project-activation OCR
  requires anchored affirmative phrases across agreeing passes; ambiguous prompts stay open. WAV validation now
  requires consistent RIFF size, byte rate, block alignment and frame-aligned data.
- `compare_file` is advisory local file comparison, not a verification level: no `content_equal` or
  `content_roundtrip_verified` claim. It compares actual track indexes (including empty tracks), exact rational
  timing, release velocity and modeled tempo/key/text/meta/SysEx payloads, returning `host_verified=false`,
  `causal_evidence=false` and `unverified_dimensions`. Humanize uses per-event deterministic deltas within the owner
  boundary; imported event IDs are unique across tracks.
- Codex registration rolls back a failed add, `unregister-codex` propagates remove failures, `doctor` validates the
  selected release's receipt/manifest and installed-root diagnostics, and backups reject unlisted files while
  preserving nested `manifest.json` entries.
- Capability search now includes `compare_file`, reports per-section totals/returned/has_more truncation counts and
  accurate support levels; conditional confirmation requirements for overwrite/stop-import are described.
- Selected fixes from the previously unmerged PR #7 are now integrated: DirectAccess/plug-in snapshots have a
  parameter/time budget with target scoping and continuation offsets; plug-in assignment for heavy instruments is
  queued to the next idle callback, polled up to 45 s and reports `ASSIGNMENT_PENDING` instead of losing the script;
  early time-format reports before activation are retained. The old export-preview hunk was deliberately not taken;
  the stricter strict-OCR contract above remains.
- Cubase process/preferences discovery is no longer hardcoded to 15: numeric `Cubase <version>_64` preferences
  folders and `Cubase15`/`Cubase16` process names are resolved, the newest installed candidate is selected unless
  `CUBASE_COMPLETE_MCP_CUBASE_VERSION` overrides it, and backup/restore uses the selected preferences folder name
  (legacy 15 backups remain restorable). Cubase 16 is a best-effort candidate only and has not been live-tested.
- Batch execution now enforces a monotonic `Stopwatch` deadline alongside `CancellationTokenSource.CancelAfter`,
  propagates pre-dispatch batch-child cancellation so timeouts/cancellations finalize applied prefixes as
  `PartiallyApplied` instead of stranding the journal, and defers non-confirm `Prepared` journal entries until inside
  the mutation lease. `cubase_diagnostics(action="operation_status")` preserves `operation_id` through normalization,
  `HostMutationAsync` journals post-dispatch UIA/COM/Win32 exceptions as `OutcomeUnknown`, and
  `CubaseProcessInspector` safely handles elevated/exited Cubase processes and honours `CUBASE_COMPLETE_MCP_CUBASE_VERSION`.
- WinMM MIDI transport moves `midiInAddBuffer` re-queuing and message dispatch off `MidiInProc` onto a pooled-buffer
  worker loop, serializes lifecycle teardown with disposal cancellation and without native use-after-free, pairs
  `(sessionId, epoch)` atomically in `CubaseMidiSession`, propagates read/hello cancellation without poisoning live
  sessions, preserves driver epoch/pending requests on same-session liveness refreshes, and accepts `DRIVER_OFFLINE`
  NACKs while discarding echoed request frames. `MidiProtocolV2` rejects high-bit lengths without overflow and
  synchronizes bounded pending reassembly frames/bytes. Generated ES5 driver checks active page before session ID,
  enforces unconditional `time_budget_ms` checks and forward-progress pagination, enforces strict finite-number
  checks without JS coercion, scopes plug-in assignment keys by `root:channel_uid:object_id` with idle-time
  re-validation, and supports `process_value` (including explicit `value: null`) on selected-track `mixer.set`.
- UI automation and workflows harden foreground activation (`AttachThreadInput` + restore + poll), exclude minimized
  windows from coordinate-bound snapshots/clicks and re-verify bounds after activation, clamp OCR upscaling to
  `OcrEngine.MaxImageDimension`, require cross-scale token agreement on live multi-line project-activation prompts
  while preserving line segmentation, reject ellipsized/dot-trimmed OCR export paths before `Path.GetFullPath`,
  reject stale pre-existing WAVs on overwrite with streaming header validation (`WavFileValidator.ValidateFile`),
  disambiguate case-insensitive duplicate MIDI import track names, refuse open foreign file dialogs before stopping
  transport, match whole and fractional `Seconds` timestamps, verify recording-only transport stops, match exact
  project window titles containing hyphens, and validate `ui.invoke` argument types before dispatch.
- Named-pipe client enforces `PipeOptions.CurrentUserOnly`, keeps the active session intact on oversized local
  requests (`REQUEST_TOO_LARGE`), preserves `execution_state` and `operation_id` on `RESPONSE_TOO_LARGE`, fixes
  broker launch/retry/socket leaks, and runs the broker host synchronously on the mutex-owning thread with bounded
  startup waits. `BackupService` performs atomic cross-version-checked restores with post-commit cleanup outside the
  rollback block, streaming SHA-256, and reparse-point rejection on backup root/manifest/files; CLI uses
  `codex mcp get --json` with space-safe `.dll` fallback and NTFS mount-point fallback on `--deactivate-legacy`;
  `CubaseTools` exposes `time_budget_ms`, fixes read-only replay classification for `can_perform`/`compare_file`, and
  rejects non-object `options`; `Directory.Packages.props` pins transitive `Microsoft.Extensions.*` abstractions to
  `10.0.7` so flat published `Broker` and `Server` share matching assemblies; `scripts/publish.ps1` and CI/release
  workflows handle PowerShell 5.1 stderr, `git status` exit codes, test failure counts, and anchored changelog extraction.

## 1.0.0 (2026-10-16)

First public release. Pipe protocol 2, driver contract 2. Validated live on Cubase 15.0.30 (MIDI Remote API 1.3): all
15 live acceptance cases pass and the gate evaluator reports `CODE_RC_READY` 67/67 and `WORKFLOW_RELEASE_READY` 82/82
(candidate `895b582`).

### Features

- 14 MCP tools over a single per-user broker: status, capability search, transport, tracks, mixer, plug-ins,
  DirectAccess, MIDI composition, project, Key Commands, batch, UI inspection/invocation and diagnostics.
- MIDI Remote driver generated from the local Key Commands (every command of the installation is addressable),
  installed by `setup` with a backup and an installation receipt; `doctor` compares the loaded build with it.
- Target handles bound to channel identity, driver epoch and project epoch; approvals bound to targets and files;
  one dispatch per operation with an execution journal and idempotent `operation_id`.
- Observed postconditions: a change is `Ok` only when a fresh host read shows it.
- Plug-ins (API 1.3): installed catalog with class UIDs, slot assignment verified by the loaded UID.
- MIDI composition documents (notes, chords, drums, CC, pitch bend, tempo, markers, ...), SMF import/export, causal
  import into Cubase with tagged tracks, and content comparison with Cubase's own SMF.
- Project open, save, save as with file identities; WAV mixdown (48 kHz/24-bit) of the locator range, verified by its
  header and length.
- Batch with one approval, dependency-aware stopping and a read-only resume plan.

### Safety

- Nothing listens on the network; the broker pipe is current-user only.
- Unclassified Key Commands, deletions, overwrites, recording and plug-in replacement require confirmation.
- A change whose outcome is unknown is never re-sent automatically.
- Cubase-owned dialogs are driven only when they belong to the identity-verified Cubase process; keyboard input is
  sent only while the target window is in the foreground.

### Requirements

Windows 10/11 x64, Cubase 15 (15.0.30 or later for plug-in tools), .NET 8 Desktop Runtime, loopMIDI.
