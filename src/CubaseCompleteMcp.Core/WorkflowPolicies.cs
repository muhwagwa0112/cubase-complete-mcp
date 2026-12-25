using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CubaseCompleteMcp.Core;

/// <summary>Identity of a file bound into an approval so the commit can detect a change (TOCTOU).</summary>
public sealed record FileIdentity(string Path, bool Exists, long? Bytes, DateTimeOffset? LastWriteUtc, string? Sha256)
{
    public static FileIdentity Capture(string path, bool includeHash = true)
    {
        var full = System.IO.Path.GetFullPath(path);
        var info = new FileInfo(full);
        if (!info.Exists) return new FileIdentity(full, false, null, null, null);
        string? hash = null;
        if (includeHash && info.Length <= 512L * 1024 * 1024)
        {
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        return new FileIdentity(full, true, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero), hash);
    }

    public JsonObject ToJson() => new()
    {
        ["path"] = Path, ["exists"] = Exists, ["bytes"] = Bytes,
        ["last_write_utc"] = LastWriteUtc?.ToString("O"), ["sha256"] = Sha256
    };
}

/// <summary>Validation for explicit absolute workflow paths (project and export files).</summary>
public static class WorkflowPathPolicy
{
    public static string RequireAbsolute(string? path, string extension, bool mustExist)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new PlanException(ErrorCodes.InvalidArgument, "path is required.");
        if (!Path.IsPathFullyQualified(path)) throw new PlanException(ErrorCodes.InvalidArgument, "path must be an absolute path.");
        var full = Path.GetFullPath(path);
        if (!full.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            throw new PlanException(ErrorCodes.InvalidArgument, $"path must end with {extension}.");
        if (Path.GetFileNameWithoutExtension(full).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.GetFileNameWithoutExtension(full).Length == 0)
            throw new PlanException(ErrorCodes.InvalidArgument, "path has an invalid file name.");
        var parent = Path.GetDirectoryName(full);
        if (parent is null || !Directory.Exists(parent))
            throw new PlanException(ErrorCodes.InvalidArgument, "The parent directory of path must already exist.");
        if (mustExist && !File.Exists(full)) throw new PlanException(ErrorCodes.InvalidArgument, $"The file does not exist: {full}");
        return full;
    }

    /// <summary>Applies the overwrite policy at planning time and returns the identity to bind into the plan.</summary>
    public static FileIdentity PlanOutput(string fullPath, bool overwrite)
    {
        var identity = FileIdentity.Capture(fullPath);
        if (identity.Exists && !overwrite)
            throw new PlanException(ErrorCodes.FileExists, $"The file already exists and overwrite=false: {fullPath}");
        return identity;
    }

    /// <summary>Re-checks an approved overwrite target immediately before dispatch.</summary>
    public static bool IsUnchanged(FileIdentity planned)
    {
        var current = FileIdentity.Capture(planned.Path, planned.Sha256 is not null);
        return current.Exists == planned.Exists && current.Bytes == planned.Bytes
            && current.LastWriteUtc == planned.LastWriteUtc && current.Sha256 == planned.Sha256;
    }
}

public sealed record WavValidation(bool Valid, string? Error, int Channels, int SampleRate, int BitsPerSample,
    long DataBytes, double DurationSeconds, string Format)
{
    public JsonObject ToJson() => new()
    {
        ["valid"] = Valid, ["error"] = Error, ["channels"] = Channels, ["sample_rate"] = SampleRate,
        ["bits_per_sample"] = BitsPerSample, ["data_bytes"] = DataBytes, ["duration_seconds"] = DurationSeconds,
        ["format"] = Format
    };
}

/// <summary>
/// RIFF/WAVE header and data check for the required mixdown profile (PCM, stereo, 48 kHz, 24-bit) and length.
/// A file that merely exists and stopped growing is not accepted.
/// </summary>
public static class WavFileValidator
{
    public static WavValidation Read(ReadOnlySpan<byte> bytes)
    {
        static WavValidation Fail(string error) => new(false, error, 0, 0, 0, 0, 0, "unknown");
        if (bytes.Length < 12 || !bytes[..4].SequenceEqual("RIFF"u8) || !bytes.Slice(8, 4).SequenceEqual("WAVE"u8))
            return Fail("not_riff_wave");
        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4));
        if ((long)riffSize + 8 != bytes.Length) return Fail("riff_size_mismatch");
        var offset = 12;
        int channels = 0, rate = 0, bits = 0, blockAlign = 0;
        uint byteRate = 0;
        ushort formatTag = 0;
        long dataBytes = -1;
        var format = "unknown";
        while (offset + 8 <= bytes.Length)
        {
            var id = bytes.Slice(offset, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset + 4, 4));
            var body = offset + 8;
            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16 || body + (long)size > bytes.Length) return Fail("fmt_chunk_truncated");
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(body, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(body + 2, 2));
                var sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(body + 4, 4));
                if (sampleRate > int.MaxValue) return Fail("invalid_block_align_or_rate");
                rate = (int)sampleRate;
                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(body + 8, 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(body + 12, 2));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(body + 14, 2));
                format = formatTag switch { 1 => "pcm", 3 => "ieee_float", 0xFFFE => "extensible", _ => $"tag_{formatTag}" };
                if (formatTag == 0xFFFE && size >= 40 && body + 40 <= bytes.Length)
                {
                    // WAVE_FORMAT_EXTENSIBLE: the first two bytes of the sub-format GUID carry the real format tag.
                    var subFormat = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(body + 24, 2));
                    format = subFormat == 1 ? "pcm" : subFormat == 3 ? "ieee_float" : $"extensible_{subFormat}";
                }
            }
            else if (id.SequenceEqual("data"u8))
            {
                dataBytes = size;
                if (body + (long)size > bytes.Length) return Fail("data_chunk_truncated");
            }
            var advance = (long)size + (size & 1);
            if (advance < 0 || body + advance > bytes.Length + 1) break;
            offset = (int)(body + advance);
            if (dataBytes >= 0 && formatTag != 0) break;
        }
        if (formatTag == 0) return Fail("fmt_chunk_missing");
        if (dataBytes < 0) return Fail("data_chunk_missing");
        if (blockAlign <= 0 || rate <= 0) return Fail("invalid_block_align_or_rate");
        if (channels <= 0 || bits <= 0 || (long)blockAlign * 8 != (long)channels * bits)
            return Fail("block_align_mismatch");
        if ((long)byteRate != (long)rate * blockAlign) return Fail("byte_rate_mismatch");
        if (dataBytes % blockAlign != 0) return Fail("data_not_frame_aligned");
        var duration = dataBytes / (double)blockAlign / rate;
        return new WavValidation(true, null, channels, rate, bits, dataBytes, duration, format);
    }

    /// <summary>Streams RIFF/WAVE headers without loading sample data into RAM, supporting valid 2-4 GB WAVs.</summary>
    public static WavValidation ReadFile(string path)
    {
        static WavValidation Fail(string error) => new(false, error, 0, 0, 0, 0, 0, "unknown");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var fileLength = stream.Length;
        if (fileLength < 12) return Fail("not_riff_wave");
        Span<byte> header = stackalloc byte[12];
        if (!ReadExact(stream, header) || !header[..4].SequenceEqual("RIFF"u8) || !header.Slice(8, 4).SequenceEqual("WAVE"u8))
            return Fail("not_riff_wave");
        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
        if ((long)riffSize + 8 != fileLength) return Fail("riff_size_mismatch");

        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> fmtBuffer = stackalloc byte[40];
        long offset = 12;
        int channels = 0, rate = 0, bits = 0, blockAlign = 0;
        uint byteRate = 0;
        ushort formatTag = 0;
        long dataBytes = -1;
        var format = "unknown";
        while (offset + 8 <= fileLength)
        {
            stream.Position = offset;
            if (!ReadExact(stream, chunkHeader)) break;
            var id = chunkHeader[..4];
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.Slice(4, 4));
            var body = offset + 8;
            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16 || body + (long)size > fileLength) return Fail("fmt_chunk_truncated");
                var toRead = (int)Math.Min(size, 40u);
                if (body + toRead > fileLength || !ReadExact(stream, fmtBuffer[..toRead])) return Fail("fmt_chunk_truncated");
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuffer.Slice(0, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuffer.Slice(2, 2));
                var sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(fmtBuffer.Slice(4, 4));
                if (sampleRate > int.MaxValue) return Fail("invalid_block_align_or_rate");
                rate = (int)sampleRate;
                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(fmtBuffer.Slice(8, 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuffer.Slice(12, 2));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuffer.Slice(14, 2));
                format = formatTag switch { 1 => "pcm", 3 => "ieee_float", 0xFFFE => "extensible", _ => $"tag_{formatTag}" };
                if (formatTag == 0xFFFE && toRead >= 40)
                {
                    var subFormat = BinaryPrimitives.ReadUInt16LittleEndian(fmtBuffer.Slice(24, 2));
                    format = subFormat == 1 ? "pcm" : subFormat == 3 ? "ieee_float" : $"extensible_{subFormat}";
                }
            }
            else if (id.SequenceEqual("data"u8))
            {
                dataBytes = size;
                if (body + (long)size > fileLength) return Fail("data_chunk_truncated");
            }
            var advance = (long)size + (size & 1);
            if (advance < 0 || body + advance > fileLength + 1) break;
            offset = body + advance;
            if (dataBytes >= 0 && formatTag != 0) break;
        }
        return FinishValidation(formatTag, dataBytes, channels, rate, bits, blockAlign, byteRate, format);
    }

    public static WavValidation ValidateFile(string path, double expectedSeconds, double hostLatencySeconds = 0) =>
        ValidateProfile(ReadFile(path), expectedSeconds, hostLatencySeconds);

    private static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0) return false;
            total += read;
        }
        return true;
    }

    private static WavValidation FinishValidation(ushort formatTag, long dataBytes, int channels, int rate, int bits,
        int blockAlign, uint byteRate, string format)
    {
        static WavValidation Fail(string error) => new(false, error, 0, 0, 0, 0, 0, "unknown");
        if (formatTag == 0) return Fail("fmt_chunk_missing");
        if (dataBytes < 0) return Fail("data_chunk_missing");
        if (blockAlign <= 0 || rate <= 0) return Fail("invalid_block_align_or_rate");
        if (channels <= 0 || bits <= 0 || (long)blockAlign * 8 != (long)channels * bits)
            return Fail("block_align_mismatch");
        if ((long)byteRate != (long)rate * blockAlign) return Fail("byte_rate_mismatch");
        if (dataBytes % blockAlign != 0) return Fail("data_not_frame_aligned");
        var duration = dataBytes / (double)blockAlign / rate;
        return new WavValidation(true, null, channels, rate, bits, dataBytes, duration, format);
    }

    /// <summary>Checks the required profile and the requested length (tolerance: max(20 ms, stated host latency)).</summary>
    public static WavValidation Validate(ReadOnlySpan<byte> bytes, double expectedSeconds, double hostLatencySeconds = 0) =>
        ValidateProfile(Read(bytes), expectedSeconds, hostLatencySeconds);

    private static WavValidation ValidateProfile(WavValidation read, double expectedSeconds, double hostLatencySeconds)
    {
        if (!read.Valid) return read;
        string? error = null;
        if (read.Format != "pcm") error = "format_not_pcm";
        else if (read.Channels != 2) error = "not_stereo";
        else if (read.SampleRate != 48000) error = "sample_rate_not_48000";
        else if (read.BitsPerSample != 24) error = "bit_depth_not_24";
        else if (read.DataBytes == 0) error = "empty_data";
        else if (Math.Abs(read.DurationSeconds - expectedSeconds) > Math.Max(0.020, hostLatencySeconds))
            error = "duration_out_of_tolerance";
        return read with { Valid = error is null, Error = error };
    }
}

public sealed record ImportTrackExpectation(int SourceIndex, string OriginalName, string ImportedName, int Channel,
    int EventCount);

public sealed record ImportExpectation(string VerificationTag, IReadOnlyList<ImportTrackExpectation> Tracks,
    bool ConductorSkipped, string ConductorReason, string SourceDigest);

public static class MidiVerificationLevels
{
    public const string Submitted = "submitted";
    public const string TargetsObserved = "targets_observed";
    public const string PartsObserved = "parts_observed";
    public const string ContentRoundtripVerified = "content_roundtrip_verified";
}

/// <summary>
/// Causal MIDI import planning. Each import gets a unique verification tag in the created track names (on a
/// temporary render copy only), so pre-existing tracks with the same name can never be adopted as this import's
/// result. Only a track 0 that contains no channel events in a multi-track file is treated as the conductor.
/// </summary>
public static class MidiImportCausality
{
    public static string VerificationTag(string operationId) => "CBMCP-" + operationId.Replace("-", "", StringComparison.Ordinal)[..8];

    public static bool IsConductor(MidiCompositionDocument document, int index)
    {
        if (index != 0 || document.Tracks.Count < 2) return false;
        var track = document.Tracks[0];
        return !track.Events.Concat(track.Parts.SelectMany(part => part.Events)).Any(IsChannelEvent);
    }

    public static bool IsChannelEvent(MidiCompositionEvent item) => IsChannelType(item.Type);

    private static bool IsChannelType(string type) => type.ToLowerInvariant() is "note" or "cc"
        or "control_change" or "program" or "program_change" or "pitch_bend" or "channel_pressure" or "poly_pressure";

    public static ImportExpectation Plan(MidiCompositionDocument document, string operationId)
    {
        var tag = VerificationTag(operationId);
        var conductor = IsConductor(document, 0);
        var startIndex = conductor ? 1 : 0;
        var baseNames = new List<(int Index, MidiCompositionTrack Track, string BaseName)>();
        var nameTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = startIndex; index < document.Tracks.Count; index++)
        {
            var track = document.Tracks[index];
            var baseName = string.IsNullOrWhiteSpace(track.Name) ? $"Track {index + 1}" : track.Name.Trim();
            baseNames.Add((index, track, baseName));
            nameTotals[baseName] = nameTotals.GetValueOrDefault(baseName) + 1;
        }
        var seenCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tracks = new List<ImportTrackExpectation>();
        foreach (var (index, track, baseName) in baseNames)
        {
            var occurrence = seenCounts.GetValueOrDefault(baseName) + 1;
            seenCounts[baseName] = occurrence;
            var importedName = nameTotals[baseName] > 1
                ? $"{baseName} [{tag}-{occurrence}]"
                : $"{baseName} [{tag}]";
            tracks.Add(new ImportTrackExpectation(index, track.Name, importedName, track.Channel,
                track.Events.Count + track.Parts.Sum(part => part.Events.Count)));
        }
        var reason = document.Tracks.Count < 2 ? "single_track_file_has_no_conductor"
            : conductor ? "track0_has_no_channel_events" : "track0_contains_channel_events";
        return new ImportExpectation(tag, tracks, conductor, reason, CanonicalDigest(document));
    }

    /// <summary>Returns a copy whose importable tracks carry the verification tag. The source document is untouched.</summary>
    public static MidiCompositionDocument TaggedCopy(MidiCompositionDocument document, ImportExpectation expectation)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(document);
        var copy = System.Text.Json.JsonSerializer.Deserialize<MidiCompositionDocument>(json)!;
        foreach (var track in expectation.Tracks) copy.Tracks[track.SourceIndex].Name = track.ImportedName;
        return copy;
    }

    /// <summary>Order-independent digest of modeled musical events, indexed by track (track names excluded).</summary>
    public static string CanonicalDigest(MidiCompositionDocument document) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n",
            CanonicalEvents(document).Select(line => line))))).ToLowerInvariant();

    public static IReadOnlyList<string> CanonicalEvents(MidiCompositionDocument document)
    {
        var lines = new List<string>();
        for (var index = 0; index < document.Tracks.Count; index++)
        {
            var events = CanonicalTrackEvents(document, document.Tracks[index]);
            lines.Add(JsonSerializer.Serialize(new object?[] { "track", index, events.Length }));
            lines.AddRange(events);
        }
        return lines;
    }

    /// <summary>
    /// Advisory, caller-supplied-file comparison only. It never establishes host import/export causality, track
    /// identity assignment, or same-tick message order, and therefore never returns a verification level.
    /// </summary>
    public static JsonObject Compare(MidiCompositionDocument source, MidiCompositionDocument exported)
    {
        var trackCountEqual = source.Tracks.Count == exported.Tracks.Count;
        var expectedTotal = 0;
        var actualTotal = 0;
        var tracksEqual = true;
        var missing = new List<string>();
        var extra = new List<string>();
        var perTrack = new JsonArray();
        for (var index = 0; index < Math.Max(source.Tracks.Count, exported.Tracks.Count); index++)
        {
            var expected = index < source.Tracks.Count ? CanonicalTrackEvents(source, source.Tracks[index]) : [];
            var actual = index < exported.Tracks.Count ? CanonicalTrackEvents(exported, exported.Tracks[index]) : [];
            expectedTotal += expected.Length;
            actualTotal += actual.Length;
            var equal = expected.SequenceEqual(actual, StringComparer.Ordinal);
            tracksEqual &= equal;
            var trackMissing = MissingFrom(expected, actual);
            var trackExtra = MissingFrom(actual, expected);
            missing.AddRange(trackMissing.Take(20).Select(line => $"track {index}: {line}"));
            extra.AddRange(trackExtra.Take(20).Select(line => $"track {index}: {line}"));
            perTrack.Add(new JsonObject
            {
                ["track_index"] = index,
                ["expected_event_count"] = expected.Length,
                ["actual_event_count"] = actual.Length,
                ["equal"] = equal,
                ["missing_examples"] = StringArray(trackMissing.Take(20)),
                ["unexpected_examples"] = StringArray(trackExtra.Take(20))
            });
        }
        var eventsEqual = trackCountEqual && tracksEqual;
        return new JsonObject
        {
            ["comparison_scope"] = "local_file_only",
            ["host_verified"] = false,
            ["causal_evidence"] = false,
            ["events_equal"] = eventsEqual,
            ["track_count_equal"] = trackCountEqual,
            ["track_structure_equal"] = trackCountEqual,
            ["message_order"] = "unknown",
            ["timing_precision"] = "exact_rational_quarters",
            ["expected_event_count"] = expectedTotal,
            ["actual_event_count"] = actualTotal,
            ["missing_examples"] = StringArray(missing.Take(20)),
            ["unexpected_examples"] = StringArray(extra.Take(20)),
            ["per_track"] = perTrack,
            ["unverified_dimensions"] = StringArray(
            [
                "host_import_causality", "host_project_and_export_provenance", "track_identity_assignment",
                "same_tick_message_order", "sysex_framing", "time_signature_clocks_and_32nds"
            ]),
            ["normalization"] =
                "actual track indexes and empty tracks preserved; track names and part boundaries ignored; " +
                "exact rational quarter-note ticks and durations; order-independent multiset per track; " +
                "release velocity and modeled tempo/key/text/meta/SysEx payloads compared"
        };
    }

    private static string[] CanonicalTrackEvents(MidiCompositionDocument document, MidiCompositionTrack track) =>
        track.Events.Select(item => (Item: item, Offset: 0L))
            .Concat(track.Parts.SelectMany(part => part.Events.Select(item => (Item: item, Offset: part.StartTick))))
            .Where(pair => IsComparable(pair.Item.Type))
            .Select(pair => Canonical(pair.Item, pair.Offset, track.Channel, document.Ppq))
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToArray();

    private static bool IsComparable(string type) =>
        IsChannelType(type)
        || type.ToLowerInvariant() is "tempo" or "time_signature" or "key_signature" or "marker" or "lyric"
            or "text" or "sysex" or "meta";

    private static string Canonical(MidiCompositionEvent item, long offset, int trackChannel, int ppq)
    {
        var type = item.Type.ToLowerInvariant();
        var channel = item.Channel ?? trackChannel;
        var tick = ExactQuarter(checked(item.Tick + offset), ppq);
        object?[] fields = type switch
        {
            "note" =>
            [
                "note", tick, ExactQuarter(item.DurationTicks, ppq), channel, item.Note,
                item.Velocity ?? 100, item.ReleaseVelocity ?? 64
            ],
            "cc" or "control_change" => ["cc", tick, channel, item.Controller, item.Value],
            "program" or "program_change" => ["program", tick, channel, item.Program],
            "pitch_bend" => ["pitch_bend", tick, channel, item.Bend],
            "channel_pressure" => ["channel_pressure", tick, channel, item.Pressure],
            "poly_pressure" => ["poly_pressure", tick, channel, item.Note, item.Pressure],
            "tempo" => ["tempo", tick, MidiCompositionService.TempoMicrosecondsPerQuarter(item.Bpm)],
            "time_signature" => ["time_signature", tick, item.Numerator, item.Denominator],
            "key_signature" => ["key_signature", tick, item.KeySharpsFlats ?? 0, item.Minor ?? false],
            "marker" or "lyric" or "text" => [type, tick, item.Text ?? string.Empty],
            "sysex" => ["sysex", tick, Hex(item.DataHex)],
            "meta" => ["meta", tick, item.MetaType, Hex(item.DataHex)],
            _ => [type, tick]
        };
        return JsonSerializer.Serialize(fields);
    }

    private static string ExactQuarter(long ticks, int ppq)
    {
        if (ticks == 0) return "0/1";
        var divisor = Gcd(Math.Abs(ticks), ppq);
        return $"{ticks / divisor}/{ppq / divisor}";
    }

    private static long Gcd(long left, long right)
    {
        while (right != 0)
        {
            var remainder = left % right;
            left = right;
            right = remainder;
        }
        return left;
    }

    private static string Hex(string? value) =>
        Convert.ToHexString(MidiCompositionService.ParseHex(value ?? string.Empty)).ToLowerInvariant();

    private static List<string> MissingFrom(string[] expected, string[] actual)
    {
        var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in actual) remaining[line] = remaining.GetValueOrDefault(line) + 1;
        var missing = new List<string>();
        foreach (var line in expected)
        {
            if (remaining.TryGetValue(line, out var count) && count > 0) remaining[line] = count - 1;
            else missing.Add(line);
        }
        return missing;
    }

    private static JsonArray StringArray(IEnumerable<string> values) =>
        new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
}
