using System.Text.Json;
using System.Text.Json.Nodes;
using CubaseCompleteMcp.Core;

namespace CubaseCompleteMcp.Tests;

public sealed class MidiImportComparerTests
{
    [Fact]
    public void Compare_IsTrackAwareIncludingEmptyTracksAndIgnoresOnlyTrackNames()
    {
        var first = Track("first", Note("first-note", 0, 480, 60, 90, 64));
        var second = Track("second", Note("second-note", 0, 480, 67, 80, 64));
        var source = Document(480, first, second);

        var renamed = Compare(source, Document(480, Track("renamed", Note("other-id", 0, 480, 60, 90, 64)), second));
        Assert.True(renamed["events_equal"]!.GetValue<bool>());

        var swapped = Compare(source, Document(480, second, first));
        Assert.False(swapped["events_equal"]!.GetValue<bool>());
        Assert.True(swapped["track_count_equal"]!.GetValue<bool>());
        var swappedTracks = swapped["per_track"]!.AsArray();
        Assert.Equal(2, swappedTracks.Count);
        Assert.All(swappedTracks, track => Assert.False(track!["equal"]!.GetValue<bool>()));

        var missingTrack = Compare(source, Document(480, first));
        Assert.False(missingTrack["events_equal"]!.GetValue<bool>());
        Assert.False(missingTrack["track_count_equal"]!.GetValue<bool>());

        var withEmpty = Document(480, first, second, Track("empty"));
        Assert.True(Compare(withEmpty, Document(480, first, second, Track("empty")))["events_equal"]!.GetValue<bool>());
        var emptyMoved = Compare(withEmpty, Document(480, first, Track("empty"), second));
        Assert.False(emptyMoved["events_equal"]!.GetValue<bool>());
        Assert.True(emptyMoved["track_count_equal"]!.GetValue<bool>());
    }

    [Fact]
    public void Compare_UsesExactRationalTimingAndPartOrigins()
    {
        var atOne480 = Document(480, Track("track", Note("note", 1, 1, 60, 90, 64)));
        var atTwo960 = Document(960, Track("track", Note("note", 2, 2, 60, 90, 64)));
        Assert.True(Compare(atOne480, atTwo960)["events_equal"]!.GetValue<bool>());

        var tickOffByOne = Document(960, Track("track", Note("note", 1, 2, 60, 90, 64)));
        Assert.False(Compare(atOne480, tickOffByOne)["events_equal"]!.GetValue<bool>());
        var durationOffByOne = Document(960, Track("track", Note("note", 2, 1, 60, 90, 64)));
        Assert.False(Compare(atOne480, durationOffByOne)["events_equal"]!.GetValue<bool>());

        var inPart = Document(480, new MidiCompositionTrack
        {
            Id = "part-track", Name = "Part Track", Channel = 0,
            Parts =
            [
                new MidiCompositionPart
                {
                    Id = "part", Name = "Part", StartTick = 960, LengthTicks = 1920,
                    Events = [Note("part-note", 0, 480, 60, 90, 64)]
                }
            ]
        });
        var atDocumentTick = Document(480, Track("track", Note("note", 960, 480, 60, 90, 64)));
        Assert.True(Compare(inPart, atDocumentTick)["events_equal"]!.GetValue<bool>());
    }

    [Fact]
    public void Compare_DetectsReleaseVelocityAndModeledMetadataDifferences()
    {
        var source = RichDocument();
        Assert.True(Compare(source, Clone(source))["events_equal"]!.GetValue<bool>());

        var mutations = new (string Name, Action<MidiCompositionDocument> Mutate)[]
        {
            ("release velocity", document =>
                document.Tracks[0].Events.Single(item => item.Id == "note").ReleaseVelocity = 65),
            ("tempo microseconds", document =>
                document.Tracks[0].Events.Single(item => item.Id == "tempo").Bpm = 121),
            ("key signature", document =>
                document.Tracks[0].Events.Single(item => item.Id == "key").Minor = false),
            ("marker text", document =>
                document.Tracks[0].Events.Single(item => item.Id == "marker").Text = "Chorus"),
            ("lyric text", document =>
                document.Tracks[0].Events.Single(item => item.Id == "lyric").Text = "changed lyric"),
            ("text with delimiters", document =>
                document.Tracks[0].Events.Single(item => item.Id == "text").Text = "line one\nline two, t=0"),
            ("raw meta payload", document =>
                document.Tracks[0].Events.Single(item => item.Id == "meta").DataHex = "0103"),
            ("SysEx payload", document =>
                document.Tracks[0].Events.Single(item => item.Id == "sysex").DataHex = "7d0103"),
            ("time signature", document =>
                document.Tracks[0].Events.Single(item => item.Id == "meter").Numerator = 3)
        };
        foreach (var (name, mutate) in mutations)
        {
            var changed = Clone(source);
            mutate(changed);
            var result = Compare(source, changed);
            Assert.False(result["events_equal"]!.GetValue<bool>(), name);
            Assert.NotEmpty(result["missing_examples"]!.AsArray());
            Assert.NotEmpty(result["unexpected_examples"]!.AsArray());
        }
    }

    [Fact]
    public void Compare_UsesMultisetCountsAndLeavesMessageOrderUnverified()
    {
        var twice = Document(480, Track("track",
            Note("first", 0, 480, 60, 90, 64), Note("second", 0, 480, 60, 90, 64)));
        var once = Document(480, Track("track", Note("only", 0, 480, 60, 90, 64)));
        var missingDuplicate = Compare(twice, once);
        Assert.False(missingDuplicate["events_equal"]!.GetValue<bool>());
        Assert.NotEmpty(missingDuplicate["missing_examples"]!.AsArray());

        var ordered = Document(480, Track("track",
            new MidiCompositionEvent { Id = "cc", Type = "cc", Tick = 0, Channel = 0, Controller = 7, Value = 100 },
            Note("note", 0, 480, 60, 90, 64)));
        var reordered = Document(480, Track("track",
            Note("note", 0, 480, 60, 90, 64),
            new MidiCompositionEvent { Id = "cc", Type = "cc", Tick = 0, Channel = 0, Controller = 7, Value = 100 }));
        var result = Compare(ordered, reordered);
        Assert.True(result["events_equal"]!.GetValue<bool>());
        Assert.Equal("unknown", result["message_order"]!.GetValue<string>());
        Assert.Contains(result["unverified_dimensions"]!.AsArray(),
            value => value!.GetValue<string>() == "same_tick_message_order");
    }

    [Fact]
    public void Compare_EqualAndDifferentResultsBothDisclaimHostVerification()
    {
        var source = Document(480, Track("track", Note("note", 0, 480, 60, 90, 64)));
        var different = Document(480, Track("track", Note("note", 0, 480, 61, 90, 64)));
        foreach (var result in new[] { MidiImportCausality.Compare(source, Clone(source)), MidiImportCausality.Compare(source, different) })
        {
            Assert.Equal("local_file_only", result["comparison_scope"]!.GetValue<string>());
            Assert.False(result["host_verified"]!.GetValue<bool>());
            Assert.False(result["causal_evidence"]!.GetValue<bool>());
            Assert.Equal("unknown", result["message_order"]!.GetValue<string>());
            Assert.False(result.ContainsKey("level"));
            Assert.False(result.ContainsKey("content_equal"));
            Assert.Contains(result["unverified_dimensions"]!.AsArray(),
                value => value!.GetValue<string>() == "host_import_causality");
        }
    }

    private static JsonObject Compare(MidiCompositionDocument source, MidiCompositionDocument exported) =>
        MidiImportCausality.Compare(source, exported);

    private static MidiCompositionDocument RichDocument() => Document(480, Track("track",
        Note("note", 0, 480, 60, 90, 64),
        new MidiCompositionEvent { Id = "cc", Type = "cc", Tick = 1, Controller = 7, Value = 100 },
        new MidiCompositionEvent { Id = "program", Type = "program_change", Tick = 2, Program = 12 },
        new MidiCompositionEvent { Id = "bend", Type = "pitch_bend", Tick = 3, Bend = -2048 },
        new MidiCompositionEvent { Id = "pressure", Type = "channel_pressure", Tick = 4, Pressure = 64 },
        new MidiCompositionEvent { Id = "poly", Type = "poly_pressure", Tick = 5, Note = 60, Pressure = 55 },
        new MidiCompositionEvent { Id = "tempo", Type = "tempo", Tick = 0, Bpm = 120 },
        new MidiCompositionEvent { Id = "meter", Type = "time_signature", Tick = 0, Numerator = 4, Denominator = 4 },
        new MidiCompositionEvent { Id = "key", Type = "key_signature", Tick = 0, KeySharpsFlats = -3, Minor = true },
        new MidiCompositionEvent { Id = "marker", Type = "marker", Tick = 0, Text = "Verse" },
        new MidiCompositionEvent { Id = "lyric", Type = "lyric", Tick = 0, Text = "la" },
        new MidiCompositionEvent { Id = "text", Type = "text", Tick = 0, Text = "original" },
        new MidiCompositionEvent { Id = "meta", Type = "meta", Tick = 0, MetaType = 0x09, DataHex = "0102" },
        new MidiCompositionEvent { Id = "sysex", Type = "sysex", Tick = 0, DataHex = "7D 01 02" }));

    private static MidiCompositionDocument Clone(MidiCompositionDocument document) =>
        JsonSerializer.Deserialize<MidiCompositionDocument>(JsonSerializer.Serialize(document))!;

    private static MidiCompositionDocument Document(int ppq, params MidiCompositionTrack[] tracks) => new()
    {
        Id = "midi_compare_test", Name = "Compare Test", Ppq = ppq,
        Tracks = new List<MidiCompositionTrack>(tracks)
    };

    private static MidiCompositionTrack Track(string id, params MidiCompositionEvent[] events) => new()
    {
        Id = id, Name = id, Channel = 0, Events = new List<MidiCompositionEvent>(events)
    };

    private static MidiCompositionEvent Note(string id, long tick, long durationTicks, int note, int velocity,
        int releaseVelocity) => new()
    {
        Id = id, Type = "note", Tick = tick, DurationTicks = durationTicks, Note = note,
        Velocity = velocity, ReleaseVelocity = releaseVelocity
    };
}
