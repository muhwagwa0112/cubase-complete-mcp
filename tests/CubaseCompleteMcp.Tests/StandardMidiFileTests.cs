using System.Buffers.Binary;
using System.Text;
using CubaseCompleteMcp.Core;

namespace CubaseCompleteMcp.Tests;

public sealed class StandardMidiFileTests
{
    [Fact]
    public void Writer_OrdersMetadataBankProgramAndStateBeforeNoteOn()
    {
        var document = Document(
            Note("lead", 0, 480, 60, 100),
            PolyPressure("poly", 0, 60, 55),
            Cc("cc7", 0, 7, 100),
            ChannelPressure("pressure", 0, 64),
            PitchBend("bend", 0, 0),
            Cc("bank-lsb", 0, 32, 1),
            Cc("bank-msb", 0, 0, 5),
            ProgramChange("program", 0, 12),
            Marker("marker", 0, "Start"));

        var atZero = ReadSingleTrack(StandardMidiFile.Write(document))
            .Where(message => message.Tick == 0)
            .Select(message => message.Label)
            .ToArray();

        Assert.Equal(new[]
        {
            "meta:03", "meta:06", "cc:0=5", "cc:32=1", "program=12", "cc:7=100",
            "channel_pressure=64", "pitch_bend=8192", "note_on=60:100", "poly_pressure=60:55"
        }, atZero);
    }

    [Fact]
    public void Writer_PreservesInputOrderWithinSameTickTieBucket()
    {
        var document = Document(
            Cc("cc7-first", 0, 7, 100),
            Cc("cc74", 0, 74, 5),
            Cc("cc7-second", 0, 7, 80),
            Note("c4", 0, 480, 60, 90),
            Note("e4", 0, 480, 64, 80));

        var first = StandardMidiFile.Write(document);
        var atZero = ReadSingleTrack(first).Where(message => message.Tick == 0)
            .Select(message => message.Label).ToArray();

        Assert.Equal(new[]
        {
            "meta:03", "cc:7=100", "cc:74=5", "cc:7=80", "note_on=60:90", "note_on=64:80"
        }, atZero);
        Assert.Equal(first, StandardMidiFile.Write(document));
    }

    [Fact]
    public void Writer_OrdersNoteOffBeforeBankProgramAndRetriggerNoteOn()
    {
        var document = Document(
            Note("first", 0, 480, 60, 100),
            Note("second", 480, 480, 60, 90),
            ProgramChange("program", 480, 3),
            Cc("bank-msb", 480, 0, 1),
            Cc("bank-lsb", 480, 32, 2));

        var at480 = ReadSingleTrack(StandardMidiFile.Write(document))
            .Where(message => message.Tick == 480)
            .Select(message => message.Label)
            .ToArray();

        Assert.Equal(new[]
        {
            "note_off=60:64", "cc:0=1", "cc:32=2", "program=3", "note_on=60:90"
        }, at480);
    }

    [Fact]
    public void Writer_RejectsUnrepresentableTempoInsteadOfTruncatingIt()
    {
        var document = Document(new MidiCompositionEvent { Id = "tempo-1", Type = "tempo", Tick = 0, Bpm = 1 });

        var error = Assert.Throws<InvalidDataException>(() => StandardMidiFile.Write(document));

        Assert.Contains("24-bit", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Reader_ImportedEventIdsAreUniqueAcrossTracks()
    {
        var document = new MidiCompositionDocument
        {
            Id = "midi_import_ids", Name = "Import IDs", Ppq = 480,
            Tracks =
            [
                new MidiCompositionTrack
                {
                    Id = "first", Name = "First", Channel = 0,
                    Events = [Note("original-first", 0, 480, 60, 100)]
                },
                new MidiCompositionTrack
                {
                    Id = "second", Name = "Second", Channel = 1,
                    Events = [Note("original-second", 0, 480, 67, 100), Note("original-second-2", 480, 480, 67, 90)]
                }
            ]
        };

        var imported = StandardMidiFile.Read(StandardMidiFile.Write(document));
        var ids = imported.Tracks.SelectMany(track => track.Events).Select(item => item.Id).ToArray();

        Assert.Equal(3, ids.Length);
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(ids, id => id.StartsWith("evt_import_t0000_", StringComparison.Ordinal));
        Assert.Contains(ids, id => id.StartsWith("evt_import_t0001_", StringComparison.Ordinal));
    }

    private static MidiCompositionDocument Document(params MidiCompositionEvent[] events) => new()
    {
        Id = "midi_wire_test", Name = "Wire Test", Ppq = 480,
        Tracks =
        [
            new MidiCompositionTrack
            {
                Id = "trk_wire_test", Name = "Wire Track", Channel = 0,
                Events = new List<MidiCompositionEvent>(events)
            }
        ]
    };

    private static MidiCompositionEvent Note(string id, long tick, long durationTicks, int note, int velocity) => new()
    {
        Id = id, Type = "note", Tick = tick, DurationTicks = durationTicks, Channel = 0,
        Note = note, Velocity = velocity, ReleaseVelocity = 64
    };

    private static MidiCompositionEvent Cc(string id, long tick, int controller, int value) => new()
    {
        Id = id, Type = "cc", Tick = tick, Channel = 0, Controller = controller, Value = value
    };

    private static MidiCompositionEvent PolyPressure(string id, long tick, int note, int pressure) => new()
    {
        Id = id, Type = "poly_pressure", Tick = tick, Channel = 0, Note = note, Pressure = pressure
    };

    private static MidiCompositionEvent ChannelPressure(string id, long tick, int pressure) => new()
    {
        Id = id, Type = "channel_pressure", Tick = tick, Channel = 0, Pressure = pressure
    };

    private static MidiCompositionEvent PitchBend(string id, long tick, int bend) => new()
    {
        Id = id, Type = "pitch_bend", Tick = tick, Channel = 0, Bend = bend
    };

    private static MidiCompositionEvent ProgramChange(string id, long tick, int program) => new()
    {
        Id = id, Type = "program_change", Tick = tick, Channel = 0, Program = program
    };

    private static MidiCompositionEvent Marker(string id, long tick, string text) => new()
    {
        Id = id, Type = "marker", Tick = tick, Text = text
    };

    private static List<WireMessage> ReadSingleTrack(byte[] bytes)
    {
        Assert.Equal("MThd", Encoding.ASCII.GetString(bytes, 0, 4));
        var headerLength = checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(8, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(10, 2)));
        var offset = 8 + headerLength;
        Assert.Equal("MTrk", Encoding.ASCII.GetString(bytes, offset, 4));
        var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + 4, 4)));
        offset += 8;
        var end = offset + length;
        Assert.Equal(bytes.Length, end);

        var messages = new List<WireMessage>();
        long tick = 0;
        while (offset < end)
        {
            tick += ReadVariable(bytes, ref offset);
            var status = bytes[offset++];
            if (status == 0xff)
            {
                var type = bytes[offset++];
                var payloadLength = checked((int)ReadVariable(bytes, ref offset));
                offset += payloadLength;
                messages.Add(new WireMessage(tick, $"meta:{type:x2}"));
                if (type == 0x2f) break;
                continue;
            }
            if (status is 0xf0 or 0xf7)
            {
                var payloadLength = checked((int)ReadVariable(bytes, ref offset));
                offset += payloadLength;
                messages.Add(new WireMessage(tick, $"sysex:{status:x2}"));
                continue;
            }
            if (status < 0x80 || status >= 0xf0) throw new InvalidOperationException("Unexpected MIDI status.");

            var family = status & 0xf0;
            var first = bytes[offset++];
            var second = family is 0xc0 or 0xd0 ? 0 : bytes[offset++];
            var label = family switch
            {
                0x80 => $"note_off={first}:{second}",
                0x90 => $"note_on={first}:{second}",
                0xa0 => $"poly_pressure={first}:{second}",
                0xb0 => $"cc:{first}={second}",
                0xc0 => $"program={first}",
                0xd0 => $"channel_pressure={first}",
                0xe0 => $"pitch_bend={first | (second << 7)}",
                _ => throw new InvalidOperationException("Unexpected MIDI status.")
            };
            messages.Add(new WireMessage(tick, label));
        }
        Assert.Equal(end, offset);
        return messages;
    }

    private static int ReadVariable(byte[] bytes, ref int offset)
    {
        var value = 0;
        for (var index = 0; index < 4; index++)
        {
            var item = bytes[offset++];
            value = (value << 7) | (item & 0x7f);
            if ((item & 0x80) == 0) return value;
        }
        throw new InvalidOperationException("MIDI variable-length value is too long.");
    }

    private sealed record WireMessage(long Tick, string Label);
}
