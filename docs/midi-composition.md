# MIDI composition

`cubase_midi` is the structured composition surface for Cubase Complete MCP. It manages a session-isolated document, renders a standards-compliant MIDI file, and can submit that file through Cubase's `File / Import MIDI File` command. It never edits a `.cpr` file.

## Calling `cubase_midi`

The common fields are top-level tool arguments: `action`, `document_id`, `track_id`, `part_id`, `name`, `path`, `stop_transport`, `accept_import_options`, `operation_id`, `confirmation_id`, and `options`. When `action` is omitted from both the top level and `options`, it defaults to `list_documents`. `action` may be supplied in either place; if both are present, the top-level value wins.

`options` is a JSON object for action-specific fields. Values such as `events`, `overwrite`, `ppq`, `tempo_bpm`, `numerator`, `denominator`, `channel`, `start_tick`, `end_tick`, `length_ticks`, `grid_ticks`, `strength`, `swing`, `quantize_duration`, `semitones`, `timing_ticks`, `velocity`, and `seed` belong inside `options`, not at the top level. A common field may also be repeated inside `options`, but a non-null top-level value overrides the same-named options field. The JSON examples below are complete `cubase_midi` argument objects; their IDs are illustrative.

## Actions

- Documents: `create_document`, `list_documents`, `get_document`, `delete_document`.
- Tracks and parts: `add_track`, `remove_track`, `rename_track`, `create_part`, `remove_part`.
- Generators: `add_notes`, `add_chords`, `add_drum_pattern`.
- Channel events: `add_cc`, `add_pitch_bend`, `add_channel_pressure`, `add_poly_pressure`, `add_program_change`.
- Maps and text: `add_tempo`, `add_time_signature`, `add_key_signature`, `add_marker`, `add_lyrics`.
- Generic events: `add_events` also accepts `text`, `sysex`, and raw `meta` events.
- Transforms: `quantize`, `transpose`, `humanize`, `replace_range`.
- Files and Cubase: `render_file`, `export_file`, `inspect_file`, `import_file`, `compare_file`, `import_to_cubase`.

Document IDs, track IDs and part IDs are opaque. Always use IDs returned by the preceding call. Composition documents are scoped to one MCP broker client session; render a `.mid` file for durable interchange.

## Event schema

All events require `tick`. Channel events accept `channel` 0–15 and inherit the track channel when omitted. Put the event objects in the top-level `options.events` array.

```json
{
  "action": "add_notes",
  "document_id": "midi_...",
  "track_id": "trk_...",
  "part_id": "part_...",
  "options": {
    "events": [
      { "tick": 0, "duration_ticks": 480, "note": 60, "velocity": 100, "release_velocity": 64 },
      { "tick": 480, "duration_ticks": 480, "note": 64, "velocity": 96 }
    ]
  }
}
```

Chord generation accepts an array of pitches per event:

```json
{
  "action": "add_chords",
  "document_id": "midi_...",
  "track_id": "trk_...",
  "options": {
    "events": [
      { "tick": 0, "duration_ticks": 960, "notes": [60, 64, 67], "velocity": 96 },
      { "tick": 960, "duration_ticks": 960, "notes": [62, 65, 69], "velocity": 92 }
    ]
  }
}
```

Drum generation expands each lane's step indices. MIDI channel 10 is JSON channel `9`:

```json
{
  "action": "add_drum_pattern",
  "document_id": "midi_...",
  "track_id": "trk_...",
  "options": {
    "events": [
      { "note": 36, "steps": [0, 4, 8, 12], "step_ticks": 120, "velocity": 110 },
      { "note": 38, "steps": [4, 12], "step_ticks": 120, "velocity": 104 }
    ]
  }
}
```

Other event fields:

| Type | Required fields |
|---|---|
| `cc` | `controller` 0–127, `value` 0–127 |
| `pitch_bend` | `bend` -8192–8191 |
| `channel_pressure` | `pressure` 0–127 |
| `poly_pressure` | `note`, `pressure` |
| `program_change` | `program` 0–127 |
| `tempo` | `bpm` 1–1000, and representable as a 24-bit SMF microseconds-per-quarter value (about 3.576–1000 BPM); values below that range are rejected, never rounded down |
| `time_signature` | `numerator`, power-of-two `denominator` |
| `key_signature` | `key_sharps_flats` -7–7, optional `minor` |
| `marker`, `lyric`, `text` | `text` |
| `sysex` | `data_hex` without `F0/F7` framing |
| `meta` | `meta_type` 0–127, `data_hex` |

## Transforms

- `quantize`: in `options`, `grid_ticks`, optional `strength` 0–1, `swing` -1–1 and `quantize_duration`.
- `transpose`: in `options`, `semitones`; pitches are clamped to 0–127.
- `humanize`: in `options`, optional `timing_ticks`, `velocity`, and deterministic `seed`.
- `replace_range`: in `options`, `start_tick`, `end_tick`, and replacement `events` are all required. Both bounds must be integers in range with `end_tick > start_tick`; a missing or invalid field is rejected before any mutation. There is no implicit whole-target rewrite: to replace everything, pass the whole range explicitly. Empty `events` deletes the range. Requires confirmation because existing events are removed.

Pass `document_id` and `track_id` at the top level. Every transform can target a whole track or one top-level `part_id`, plus an optional tick range supplied in `options`.

## File behavior and limits

- SMF format 0 and 1 with PPQ division are read and written.
- Notes, overlapping notes, running status, channel events, tempo/signature/key meta events, UTF-8 text, raw meta and SysEx are supported.
- Same-tick messages are written in a deterministic order: meta events, note-offs, bank select, program change, other channel state, note-ons, then polyphonic pressure. Input order is retained within each group.
- Maximums: 256 tracks, 1,000,000 events, 64 MiB input file and MIDI tick `0x0fffffff`.
- Explicit overwrite requires `overwrite=true` inside `options` and the confirmation flow.
- SMPTE-division MIDI files are rejected because tick transforms require a PPQ grid.
- Cubase-specific VST Note Expression, Expression Maps and Chord Track metadata are not part of Standard MIDI Files; use commands/DirectAccess/UI for those proprietary features.

## Importing into Cubase (`import_to_cubase`)

The import is causal: it must prove that *this* import created the tracks it reports.

1. The plan records the canonical source digest, the transport state and the mixer-bank channel identities that already exist. If Cubase is playing or recording, the request is refused with `TRANSPORT_ACTIVE` unless the top-level `stop_transport=true`, which makes the stop part of a confirmed plan.
2. A temporary render copy names every importable track `<original name> [CBMCP-xxxxxxxx]`, where the tag comes from the `operation_id`. The stored composition is not renamed. Track 0 is treated as a conductor only when the file has more than one track and track 0 contains no channel events; the reason is reported (`conductor_reason`).
3. The Import MIDI File command is sent once; at most one File > Import > MIDI File menu fallback is used; the whole workflow is bounded to 30 seconds. With `accept_import_options=false` the options dialog is left for the user (`IMPORT_OPTIONS_PENDING`).
4. Only new channel identities with the exact tagged titles count. Pre-existing tracks with the original names are never adopted.

MCP-reported import levels are `submitted` (file handed to Cubase, tagged targets not all observed) and
`targets_observed` (every tagged track observed as a new identity with handles). Both remain `Unverified` with
`IMPORT_CAUSALITY_UNPROVEN`: MIDI Remote cannot read parts or events, and no later step promotes an import to a
verified content round trip.

`compare_file` (top-level `document_id`, `path`) is an advisory local comparison of the current document with a
caller-supplied file. It returns `comparison_scope=local_file_only`, `host_verified=false`, `causal_evidence=false`,
`events_equal`, `track_count_equal`, per-track counts/examples, and `unverified_dimensions` (host provenance,
track-identity binding, same-tick message order, SysEx framing, time-signature clocks). Track indexes and empty tracks
are preserved; timing is compared as exact rational quarter notes (not rounded to 480 PPQ); release velocity, tempo
microseconds, key signatures, text/marker/meta and SysEx payloads are included. It has no `level` or `content_equal`
verification claim.

Re-sending the same `operation_id` after completion returns the recorded result; an import whose outcome is unknown is never re-imported automatically.
