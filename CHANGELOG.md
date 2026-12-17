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
