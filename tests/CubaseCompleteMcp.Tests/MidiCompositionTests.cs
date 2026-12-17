using System.Text.Json.Nodes;
using CubaseCompleteMcp.Core;

namespace CubaseCompleteMcp.Tests;

public sealed class MidiCompositionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cbmcp-midi-tests-" + Guid.NewGuid().ToString("N"));
    private readonly MidiCompositionService _service;

    public MidiCompositionTests()
    {
        Directory.CreateDirectory(_root);
        _service = new MidiCompositionService(_root);
    }

    [Fact]
    public void CompleteComposition_RendersAndRoundTripsStandardMidi()
    {
        const string session = "test-session";
        var created = _service.Execute("create_document", new JsonObject
        {
            ["name"] = "Complete Song", ["ppq"] = 960, ["tempo_bpm"] = 128.5,
            ["numerator"] = 7, ["denominator"] = 8
        }, session);
        var documentId = created["summary"]!["id"]!.GetValue<string>();
        var track = _service.Execute("add_track", new JsonObject
        {
            ["document_id"] = documentId, ["name"] = "Piano", ["channel"] = 2
        }, session);
        var trackId = track["target_id"]!.GetValue<string>();
        var part = _service.Execute("create_part", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["name"] = "Verse",
            ["start_tick"] = 1920, ["length_ticks"] = 7680
        }, session);
        var partId = part["target_id"]!.GetValue<string>();

        _service.Execute("add_notes", WithTarget(documentId, trackId, partId, new JsonArray
        {
            new JsonObject { ["tick"] = 0, ["duration_ticks"] = 960, ["note"] = 60, ["velocity"] = 101 },
            new JsonObject { ["tick"] = 960, ["duration_ticks"] = 480, ["note"] = 62, ["velocity"] = 99 }
        }), session);
        _service.Execute("add_chords", WithTarget(documentId, trackId, partId, new JsonArray
        {
            new JsonObject { ["tick"] = 1920, ["duration_ticks"] = 960, ["notes"] = new JsonArray(60, 64, 67), ["velocity"] = 90 }
        }), session);
        _service.Execute("add_drum_pattern", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId,
            ["events"] = new JsonArray
            {
                new JsonObject { ["note"] = 36, ["steps"] = new JsonArray(0, 4, 8, 12), ["step_ticks"] = 240, ["velocity"] = 110 }
            }
        }, session);
        AddEvent(documentId, trackId, "add_cc", new JsonObject { ["tick"] = 0, ["controller"] = 1, ["value"] = 64 }, session);
        AddEvent(documentId, trackId, "add_pitch_bend", new JsonObject { ["tick"] = 120, ["bend"] = -2048 }, session);
        AddEvent(documentId, trackId, "add_channel_pressure", new JsonObject { ["tick"] = 240, ["pressure"] = 77 }, session);
        AddEvent(documentId, trackId, "add_poly_pressure", new JsonObject { ["tick"] = 360, ["note"] = 60, ["pressure"] = 55 }, session);
        AddEvent(documentId, trackId, "add_program_change", new JsonObject { ["tick"] = 0, ["program"] = 12 }, session);
        AddEvent(documentId, trackId, "add_tempo", new JsonObject { ["tick"] = 3840, ["bpm"] = 96.0 }, session);
        AddEvent(documentId, trackId, "add_time_signature", new JsonObject { ["tick"] = 7680, ["numerator"] = 4, ["denominator"] = 4 }, session);
        AddEvent(documentId, trackId, "add_key_signature", new JsonObject { ["tick"] = 0, ["key_sharps_flats"] = -3, ["minor"] = true }, session);
        AddEvent(documentId, trackId, "add_marker", new JsonObject { ["tick"] = 1920, ["text"] = "Verse" }, session);
        AddEvent(documentId, trackId, "add_lyrics", new JsonObject { ["tick"] = 1920, ["text"] = "Hello" }, session);
        AddEvent(documentId, trackId, "add_events", new JsonObject { ["type"] = "sysex", ["tick"] = 0, ["data_hex"] = "7d 01 02" }, session);

        var rendered = _service.Execute("render_file", new JsonObject { ["document_id"] = documentId }, session);
        var path = rendered["path"]!.GetValue<string>();
        Assert.True(File.Exists(path));
        var bytes = File.ReadAllBytes(path);
        Assert.Equal("MThd", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));

        var decoded = StandardMidiFile.Read(bytes, "Decoded");
        Assert.Equal(960, decoded.Ppq);
        Assert.Equal(2, decoded.Tracks.Count);
        Assert.Contains(decoded.Tracks.SelectMany(item => item.Events), item => item.Type == "note" && item.Note == 60 && item.Tick == 1920);
        Assert.Contains(decoded.Tracks.SelectMany(item => item.Events), item => item.Type == "cc" && item.Controller == 1 && item.Value == 64);
        Assert.Contains(decoded.Tracks.SelectMany(item => item.Events), item => item.Type == "pitch_bend" && item.Bend == -2048);
        Assert.Contains(decoded.Tracks.SelectMany(item => item.Events), item => item.Type == "tempo" && Math.Abs(item.Bpm!.Value - 96) < 0.01);
        Assert.Contains(decoded.Tracks.SelectMany(item => item.Events), item => item.Type == "marker" && item.Text == "Verse");
        Assert.Contains(decoded.Tracks.SelectMany(item => item.Events), item => item.Type == "sysex" && item.DataHex == "7d0102");

        var imported = _service.Execute("import_file", new JsonObject { ["path"] = path, ["name"] = "Imported Copy" }, session);
        Assert.Equal("Imported Copy", imported["document"]!["name"]!.GetValue<string>());
        Assert.True(imported["summary"]!["notes"]!.GetValue<int>() >= 9);
    }

    [Fact]
    public void Transformations_AreBoundedDeterministicAndReplaceIsExact()
    {
        const string session = "transform-session";
        var created = _service.Execute("create", new JsonObject { ["name"] = "Transforms", ["ppq"] = 480 }, session);
        var documentId = created["summary"]!["id"]!.GetValue<string>();
        var trackId = _service.Execute("add_track", new JsonObject
        {
            ["document_id"] = documentId, ["name"] = "Lead", ["channel"] = 0
        }, session)["target_id"]!.GetValue<string>();
        _service.Execute("add_notes", WithTarget(documentId, trackId, null, new JsonArray
        {
            new JsonObject { ["tick"] = 117, ["duration_ticks"] = 111, ["note"] = 125, ["velocity"] = 126 },
            new JsonObject { ["tick"] = 360, ["duration_ticks"] = 120, ["note"] = 2, ["velocity"] = 2 }
        }), session);
        var quantized = _service.Execute("quantize", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["grid_ticks"] = 120,
            ["strength"] = 1.0, ["quantize_duration"] = true
        }, session);
        Assert.Equal(1, quantized["affected_events"]!.GetValue<int>());
        _service.Execute("transpose", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["semitones"] = 12
        }, session);
        _service.Execute("humanize", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["timing_ticks"] = 5,
            ["velocity"] = 8, ["seed"] = 42
        }, session);
        var first = _service.Execute("get", new JsonObject { ["document_id"] = documentId }, session);
        var notes = first["document"]!["tracks"]![1]!["events"]!.AsArray();
        Assert.All(notes, note => Assert.InRange(note!["note"]!.GetValue<int>(), 0, 127));
        Assert.All(notes, note => Assert.InRange(note!["velocity"]!.GetValue<int>(), 1, 127));

        var replaced = _service.Execute("replace_range", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["start_tick"] = 0, ["end_tick"] = 1000,
            ["events"] = new JsonArray { new JsonObject { ["type"] = "note", ["tick"] = 240, ["duration_ticks"] = 240, ["note"] = 64, ["velocity"] = 80 } }
        }, session);
        Assert.Equal(2, replaced["removed"]!.GetValue<int>());
        Assert.Equal(1, replaced["affected_events"]!.GetValue<int>());
    }

    [Fact]
    public void ReplaceRange_RequiresExplicitIntegerBoundsAndEvents_WithoutChangingDocument()
    {
        const string session = "replace-required";
        var created = _service.Execute("create_document", new JsonObject { ["name"] = "Explicit Range" }, session);
        var documentId = created["summary"]!["id"]!.GetValue<string>();
        var trackId = _service.Execute("add_track", new JsonObject
        {
            ["document_id"] = documentId, ["name"] = "Lead", ["channel"] = 0
        }, session)["target_id"]!.GetValue<string>();
        _service.Execute("add_notes", WithTarget(documentId, trackId, null, new JsonArray
        {
            NoteJson(0), NoteJson(100), NoteJson(200)
        }), session);
        var before = GetJson(documentId, session);

        void Reject(Action<JsonObject> invalidate, string expectedField)
        {
            var arguments = ReplaceArgs();
            invalidate(arguments);
            var error = Assert.Throws<PlanException>(() => _service.Execute("replace_range", arguments, session));
            Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
            Assert.Contains(expectedField, error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, GetJson(documentId, session));
        }

        JsonObject ReplaceArgs() => new()
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["start_tick"] = 0, ["end_tick"] = 200,
            ["events"] = new JsonArray()
        };

        Reject(arguments => arguments.Remove("start_tick"), "start_tick");
        Reject(arguments => arguments.Remove("end_tick"), "end_tick");
        Reject(arguments => arguments.Remove("events"), "events");
        Reject(arguments => arguments["start_tick"] = 1.5, "start_tick");
        Reject(arguments => arguments["end_tick"] = "200", "end_tick");
        Reject(arguments =>
        {
            arguments["start_tick"] = 200;
            arguments["end_tick"] = 100;
        }, "end_tick");
        Reject(arguments =>
        {
            arguments["start_tick"] = 200;
            arguments["end_tick"] = 200;
        }, "end_tick");
    }

    [Fact]
    public void ReplaceRange_ReplacesOnlyEventsStartingInsideExplicitHalfOpenRange()
    {
        const string session = "replace-boundaries";
        var created = _service.Execute("create_document", new JsonObject { ["name"] = "Range Boundaries" }, session);
        var documentId = created["summary"]!["id"]!.GetValue<string>();
        var trackId = _service.Execute("add_track", new JsonObject
        {
            ["document_id"] = documentId, ["name"] = "Lead", ["channel"] = 0
        }, session)["target_id"]!.GetValue<string>();
        _service.Execute("add_notes", WithTarget(documentId, trackId, null, new JsonArray
        {
            NoteJson(0, durationTicks: 300), NoteJson(100), NoteJson(199), NoteJson(200), NoteJson(300)
        }), session);

        var replaced = _service.Execute("replace_range", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["start_tick"] = 100, ["end_tick"] = 200,
            ["events"] = new JsonArray { NoteJson(150, durationTicks: 20, note: 72) }
        }, session);
        Assert.Equal(2, replaced["removed"]!.GetValue<int>());
        Assert.Equal(1, replaced["affected_events"]!.GetValue<int>());

        var notes = _service.Execute("get", new JsonObject { ["document_id"] = documentId }, session)["document"]!
            ["tracks"]![1]!["events"]!.AsArray().Select(node => node!.AsObject())
            .OrderBy(node => node["tick"]!.GetValue<long>()).ToArray();
        Assert.Equal(new long[] { 0, 150, 200, 300 }, notes.Select(node => node["tick"]!.GetValue<long>()).ToArray());
        var crossing = notes.Single(node => node["tick"]!.GetValue<long>() == 0);
        Assert.Equal(300, crossing["duration_ticks"]!.GetValue<long>());
        Assert.Equal(60, crossing["note"]!.GetValue<int>());
        Assert.Equal(72, notes.Single(node => node["tick"]!.GetValue<long>() == 150)["note"]!.GetValue<int>());

        var entire = _service.Execute("replace_range", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["start_tick"] = 0,
            ["end_tick"] = MidiCompositionService.MaximumTick, ["events"] = new JsonArray()
        }, session);
        Assert.Equal(4, entire["removed"]!.GetValue<int>());
        Assert.Empty(_service.Execute("get", new JsonObject { ["document_id"] = documentId }, session)["document"]!
            ["tracks"]![1]!["events"]!.AsArray());
    }

    [Fact]
    public void TempoValidation_RejectsUnrepresentable24BitValuesWithoutChangingDocument()
    {
        const string session = "tempo-representable";
        var created = _service.Execute("create_document", new JsonObject { ["name"] = "Tempo Range" }, session);
        var documentId = created["summary"]!["id"]!.GetValue<string>();
        var trackId = created["document"]!["tracks"]![0]!["id"]!.GetValue<string>();
        var before = GetJson(documentId, session);

        foreach (var bpm in new[] { 1d, 3.57d })
        {
            var error = Assert.Throws<InvalidDataException>(() => AddEvent(documentId, trackId, "add_tempo",
                new JsonObject { ["tick"] = 480, ["bpm"] = bpm }, session));
            Assert.Contains("24-bit", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, GetJson(documentId, session));
        }

        var accepted = AddEvent(documentId, trackId, "add_tempo", new JsonObject { ["tick"] = 480, ["bpm"] = 3.6 }, session);
        Assert.Equal(1, accepted["affected_events"]!.GetValue<int>());
        var rendered = _service.Execute("render_file", new JsonObject { ["document_id"] = documentId }, session);
        var decoded = StandardMidiFile.Read(File.ReadAllBytes(rendered["path"]!.GetValue<string>()));
        var tempo = decoded.Tracks.SelectMany(track => track.Events).Single(item => item.Type == "tempo" && item.Tick == 480);
        Assert.Equal(60_000_000d / 16_666_667d, tempo.Bpm!.Value, precision: 12);
    }

    [Fact]
    public void Humanize_IsPerEventDeterministicAndStaysInsideOwnerBounds()
    {
        const string baselineSession = "humanize-baseline";
        const string earlierSession = "humanize-earlier";
        var baseline = CreateHumanizeScenario(baselineSession, includeEarlierEvent: false);
        var withEarlier = CreateHumanizeScenario(earlierSession, includeEarlierEvent: true);
        HumanizeScenario(baseline, baselineSession);
        HumanizeScenario(withEarlier, earlierSession);

        var baselineDocument = _service.Execute("get", new JsonObject { ["document_id"] = baseline.DocumentId }, baselineSession)["document"]!;
        var earlierDocument = _service.Execute("get", new JsonObject { ["document_id"] = withEarlier.DocumentId }, earlierSession)["document"]!;
        foreach (var id in new[] { "stable-direct", "direct-edge-5", "stable-part", "part-edge" })
        {
            var before = FindEvent(baselineDocument, id);
            var after = FindEvent(earlierDocument, id);
            Assert.Equal(before["tick"]!.GetValue<long>(), after["tick"]!.GetValue<long>());
            Assert.Equal(before["velocity"]!.GetValue<int>(), after["velocity"]!.GetValue<int>());
            Assert.Equal(before["duration_ticks"]!.GetValue<long>(), after["duration_ticks"]!.GetValue<long>());
        }

        var stableDirect = FindEvent(baselineDocument, "stable-direct");
        Assert.Equal(0, stableDirect["tick"]!.GetValue<long>());
        Assert.Equal(100, stableDirect["duration_ticks"]!.GetValue<long>());
        var directEdge = FindEvent(baselineDocument, "direct-edge-5");
        Assert.Equal(MidiCompositionService.MaximumTick - 100, directEdge["tick"]!.GetValue<long>());
        Assert.Equal(100, directEdge["duration_ticks"]!.GetValue<long>());
        var stablePart = FindEvent(baselineDocument, "stable-part");
        Assert.Equal(798, stablePart["tick"]!.GetValue<long>());
        Assert.Equal(100, stablePart["duration_ticks"]!.GetValue<long>());
        var partEdge = FindEvent(baselineDocument, "part-edge");
        Assert.Equal(860, partEdge["tick"]!.GetValue<long>());
        Assert.Equal(100, partEdge["duration_ticks"]!.GetValue<long>());
        Assert.All(new[] { stableDirect, directEdge, stablePart, partEdge },
            item => Assert.InRange(item["velocity"]!.GetValue<int>(), 1, 127));
    }

    [Fact]
    public void Quantize_ClampsOnsetToOwnerAndRejectsDurationThatExceedsIt()
    {
        const string session = "quantize-owner-boundary";
        var created = _service.Execute("create_document", new JsonObject { ["name"] = "Quantize Boundary" }, session);
        var documentId = created["summary"]!["id"]!.GetValue<string>();
        var trackId = _service.Execute("add_track", new JsonObject
        {
            ["document_id"] = documentId, ["name"] = "Lead", ["channel"] = 0
        }, session)["target_id"]!.GetValue<string>();
        var partId = _service.Execute("create_part", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["name"] = "Phrase",
            ["start_tick"] = 480, ["length_ticks"] = 960
        }, session)["target_id"]!.GetValue<string>();
        _service.Execute("add_notes", WithTarget(documentId, trackId, partId, new JsonArray
        {
            NoteJson(850, 100, 60, 90, "edge"),
            NoteJson(0, 900, 62, 90, "long")
        }), session);

        var quantized = _service.Execute("quantize", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["part_id"] = partId,
            ["grid_ticks"] = 1200, ["strength"] = 1.0
        }, session);
        Assert.Equal(1, quantized["affected_events"]!.GetValue<int>());
        var afterValid = _service.Execute("get", new JsonObject { ["document_id"] = documentId }, session)["document"]!;
        Assert.Equal(860, FindEvent(afterValid, "edge")["tick"]!.GetValue<long>());
        Assert.Equal(100, FindEvent(afterValid, "edge")["duration_ticks"]!.GetValue<long>());

        var beforeInvalid = GetJson(documentId, session);
        var error = Assert.Throws<PlanException>(() => _service.Execute("quantize", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["part_id"] = partId,
            ["grid_ticks"] = 1200, ["strength"] = 1.0, ["quantize_duration"] = true
        }, session));
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
        Assert.Contains("owner length", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(beforeInvalid, GetJson(documentId, session));
    }

    [Fact]
    public void Documents_AreSessionIsolated_AndOverwriteRequiresExplicitFlag()
    {
        var created = _service.Execute("create", new JsonObject { ["name"] = "Private" }, "session-a");
        var id = created["summary"]!["id"]!.GetValue<string>();
        Assert.Throws<FileNotFoundException>(() => _service.Execute("get", new JsonObject { ["document_id"] = id }, "session-b"));
        Assert.Equal(0, _service.Execute("list", new JsonObject(), "session-b")["count"]!.GetValue<int>());

        var output = Path.Combine(_root, "output.mid");
        _service.Execute("render", new JsonObject { ["document_id"] = id, ["path"] = output }, "session-a");
        Assert.Throws<IOException>(() => _service.Execute("render", new JsonObject { ["document_id"] = id, ["path"] = output }, "session-a"));
        var overwritten = _service.Execute("render", new JsonObject
        {
            ["document_id"] = id, ["path"] = output, ["overwrite"] = true
        }, "session-a");
        Assert.True(overwritten["verified"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("", "Missing MIDI MThd header")]
    [InlineData("4d546864000000060002000101e0", "format 2")]
    [InlineData("4d5468640000000600010001e728", "SMPTE")]
    public void Reader_RejectsMalformedOrUnsupportedFiles(string hex, string expected)
    {
        var error = Assert.Throws<InvalidDataException>(() => StandardMidiFile.Read(Convert.FromHexString(hex)));
        Assert.Contains(expected, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RawMeta_RejectsExplicitEndOfTrack()
    {
        const string session = "meta-session";
        var created = _service.Execute("create_document", new JsonObject { ["name"] = "Meta Guard" }, session);
        var documentId = created["summary"]!["id"]!.GetValue<string>();
        var trackId = created["document"]!["tracks"]![0]!["id"]!.GetValue<string>();
        var error = Assert.Throws<InvalidDataException>(() => AddEvent(documentId, trackId, "add_events",
            new JsonObject { ["type"] = "meta", ["tick"] = 0, ["meta_type"] = 0x2F, ["data_hex"] = "" }, session));
        Assert.Contains("End of Track", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BeforeEffectHook_RunsOnlyWhenAValidatedLocalMutationIsAboutToCommit()
    {
        const string session = "before-effect-hook";
        var invalidCreateCalls = 0;
        Assert.Throws<ArgumentOutOfRangeException>(() => _service.Execute("create_document",
            new JsonObject { ["name"] = "Invalid PPQ", ["ppq"] = 1 }, session, () => invalidCreateCalls++));
        Assert.Equal(0, invalidCreateCalls);
        Assert.Equal(0, _service.Execute("list_documents", new JsonObject(), session)["count"]!.GetValue<int>());

        var createCalls = 0;
        var documentsAtCommit = -1;
        var created = _service.Execute("create_document", new JsonObject { ["name"] = "Hook document" }, session, () =>
        {
            createCalls++;
            documentsAtCommit = _service.Execute("list_documents", new JsonObject(), session)["count"]!.GetValue<int>();
        });
        Assert.Equal(1, createCalls);
        Assert.Equal(0, documentsAtCommit);
        var documentId = created["document"]!["id"]!.GetValue<string>();
        var trackId = _service.Execute("add_track", new JsonObject
        {
            ["document_id"] = documentId, ["name"] = "Lead"
        }, session)["target_id"]!.GetValue<string>();
        var beforeInvalidNote = GetJson(documentId, session);
        var invalidNoteCalls = 0;
        Assert.Throws<InvalidDataException>(() => _service.Execute("add_notes",
            WithTarget(documentId, trackId, null, new JsonArray(new JsonObject())), session, () => invalidNoteCalls++));
        Assert.Equal(0, invalidNoteCalls);
        Assert.Equal(beforeInvalidNote, GetJson(documentId, session));

        var output = Path.Combine(_root, "hook-output.mid");
        var fileExistedAtCommit = true;
        var renderCalls = 0;
        _service.Execute("render_file", new JsonObject { ["document_id"] = documentId, ["path"] = output }, session, () =>
        {
            renderCalls++;
            fileExistedAtCommit = File.Exists(output);
        });
        Assert.Equal(1, renderCalls);
        Assert.False(fileExistedAtCommit);
        Assert.True(File.Exists(output));
        var originalBytes = File.ReadAllBytes(output);

        var refusedCalls = 0;
        Assert.Throws<IOException>(() => _service.Execute("render_file",
            new JsonObject { ["document_id"] = documentId, ["path"] = output }, session, () => refusedCalls++));
        Assert.Equal(0, refusedCalls);
        Assert.Equal(originalBytes, File.ReadAllBytes(output));

        var overwriteCalls = 0;
        _service.Execute("render_file", new JsonObject
        {
            ["document_id"] = documentId, ["path"] = output, ["overwrite"] = true
        }, session, () => overwriteCalls++);
        Assert.Equal(1, overwriteCalls);
    }

    [Fact]
    public void CapabilityRegistry_ListsEveryCompositionAction()
    {
        var actions = CapabilityRegistry.MidiCompositionActions();
        Assert.Equal(actions.Length, actions.Select(item => item.Action).Distinct(StringComparer.Ordinal).Count());
        Assert.True(actions.Length >= 31);
        Assert.Contains(actions, item => item.Action == "import_to_cubase" && item.SupportLevel == "command_and_ui");
        Assert.Contains(actions, item => item.Action == "replace_range" && item.Risk == RiskLevel.Confirm);
    }

    private JsonObject AddEvent(string documentId, string trackId, string action, JsonObject item, string session) =>
        _service.Execute(action, new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["events"] = new JsonArray(item)
        }, session);

    private string GetJson(string documentId, string session) =>
        _service.Execute("get", new JsonObject { ["document_id"] = documentId }, session).ToJsonString();

    private static JsonObject NoteJson(long tick, long durationTicks = 10, int note = 60, int velocity = 90,
        string? id = null)
    {
        var item = new JsonObject
        {
            ["type"] = "note", ["tick"] = tick, ["duration_ticks"] = durationTicks, ["note"] = note, ["velocity"] = velocity
        };
        if (id is not null) item["id"] = id;
        return item;
    }

    private (string DocumentId, string TrackId, string PartId) CreateHumanizeScenario(string session, bool includeEarlierEvent)
    {
        var created = _service.Execute("create_document", new JsonObject { ["name"] = "Humanize Determinism" }, session);
        var documentId = created["summary"]!["id"]!.GetValue<string>();
        var trackId = _service.Execute("add_track", new JsonObject
        {
            ["document_id"] = documentId, ["name"] = "Lead", ["channel"] = 0
        }, session)["target_id"]!.GetValue<string>();
        var partId = _service.Execute("create_part", new JsonObject
        {
            ["document_id"] = documentId, ["track_id"] = trackId, ["name"] = "Phrase",
            ["start_tick"] = 480, ["length_ticks"] = 960
        }, session)["target_id"]!.GetValue<string>();

        var direct = new JsonArray();
        if (includeEarlierEvent) direct.Add(NoteJson(0, 10, 50, 80, "earlier-extra"));
        direct.Add(NoteJson(200, 100, 60, 90, "stable-direct"));
        direct.Add(NoteJson(MidiCompositionService.MaximumTick - 100, 100, 62, 90, "direct-edge-5"));
        _service.Execute("add_notes", WithTarget(documentId, trackId, null, direct), session);
        _service.Execute("add_notes", WithTarget(documentId, trackId, partId, new JsonArray
        {
            NoteJson(100, 100, 64, 90, "stable-part"),
            NoteJson(860, 100, 67, 90, "part-edge")
        }), session);
        return (documentId, trackId, partId);
    }

    private void HumanizeScenario((string DocumentId, string TrackId, string PartId) scenario, string session)
    {
        _service.Execute("humanize", new JsonObject
        {
            ["document_id"] = scenario.DocumentId, ["track_id"] = scenario.TrackId,
            ["timing_ticks"] = 1000, ["velocity"] = 20, ["seed"] = 42
        }, session);
        _service.Execute("humanize", new JsonObject
        {
            ["document_id"] = scenario.DocumentId, ["track_id"] = scenario.TrackId, ["part_id"] = scenario.PartId,
            ["timing_ticks"] = 1000, ["velocity"] = 20, ["seed"] = 42
        }, session);
    }

    private static JsonObject FindEvent(JsonNode document, string id)
    {
        var track = document["tracks"]![1]!;
        return track["events"]!.AsArray()
            .Concat(track["parts"]![0]!["events"]!.AsArray())
            .Select(node => node!.AsObject())
            .Single(item => item["id"]!.GetValue<string>() == id);
    }

    private static JsonObject WithTarget(string documentId, string trackId, string? partId, JsonArray events)
    {
        var value = new JsonObject { ["document_id"] = documentId, ["track_id"] = trackId, ["events"] = events };
        if (partId is not null) value["part_id"] = partId;
        return value;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
