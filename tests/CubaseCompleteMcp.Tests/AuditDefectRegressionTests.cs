using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CubaseCompleteMcp.Broker;
using CubaseCompleteMcp.Core;
using CubaseCompleteMcp.Tests.Fakes;

namespace CubaseCompleteMcp.Tests;

public sealed class AuditDefectRegressionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cbmcp-audit-reg-" + Guid.NewGuid().ToString("N"));

    public AuditDefectRegressionTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task Diagnostics_OperationStatus_ReturnsRecordedJournalEntry()
    {
        using var harness = new ControllerHarness();
        var operationId = Guid.NewGuid().ToString();
        var write = await harness.SendAsync("transport", new JsonObject { ["action"] = "play" }, operationId: operationId);
        Assert.Equal(ResultStatus.Ok, write.Status);

        var status = await harness.SendAsync("diagnostics", new JsonObject
        {
            ["action"] = "operation_status",
            ["operation_id"] = operationId
        });

        Assert.Equal(ResultStatus.Ok, status.Status);
        Assert.Equal(operationId, status.Data!["operation_id"]!.GetValue<string>());
        Assert.Equal(JournalState.Completed, status.Data["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Batch_TimeoutDuringReadAfterAppliedPrefix_FinalizesJournalAsPartiallyApplied()
    {
        using var harness = new ControllerHarness();
        harness.Driver.Override = (operation, _) =>
        {
            if (operation == "transport.get") throw new OperationCanceledException();
            return null;
        };
        var operationId = Guid.NewGuid().ToString();
        var request = new JsonObject
        {
            ["timeout_ms"] = 200,
            ["operations"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "doc",
                    ["operation"] = "midi.compose",
                    ["arguments"] = new JsonObject { ["action"] = "create_document", ["name"] = "Prefix" }
                },
                new JsonObject
                {
                    ["id"] = "read",
                    ["operation"] = "transport",
                    ["arguments"] = new JsonObject { ["action"] = "get" }
                })
        };

        var response = await harness.SendAsync("batch", request, operationId: operationId);

        Assert.Equal(ResultStatus.Unverified, response.Status);
        Assert.Equal(ExecutionState.PartiallyApplied, response.ExecutionState);
        Assert.Equal("timeout", response.Data!["stop_reason"]!.GetValue<string>());
        var entry = harness.Journal.Get("session-a", operationId)!;
        Assert.Equal(JournalState.Completed, entry.State);
        Assert.Equal(ExecutionState.PartiallyApplied, entry.ExecutionState);
    }

    [Fact]
    public void DriverFrameFilter_SameSessionHelloPreservesEpoch_AndDiscardsEchoedRequests()
    {
        var filter = new DriverFrameFilter();
        filter.AdoptSession(42);
        var epochAfterFirst = filter.Epoch;
        var (orphaned, changed) = filter.AdoptSessionDetailed(42);
        Assert.False(changed);
        Assert.Empty(orphaned);
        Assert.Equal(epochAfterFirst, filter.Epoch);

        filter.Register(new PendingDriverRequest(7, 42, epochAfterFirst, MidiOperations.GetOpcode("transport.get"),
            "transport.get", null, "hash", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(4)));
        var echoed = new MidiFrame(MidiFrameKind.Request, 42, 7, 1, MidiOperations.GetOpcode("transport.get"), 0, 1, []);
        var decision = filter.Evaluate(echoed, new JsonObject());
        Assert.Equal(FrameDisposition.Discard, decision.Disposition);
        Assert.Equal("echoed_request_frame", decision.Reason);
    }

    [Fact]
    public void MidiProtocolV2_RejectsMsbLengthWithoutOverflow_AndBoundsReassembler()
    {
        var raw = new byte[MidiProtocolV2.HeaderBytes + MidiProtocolV2.CrcBytes];
        "CB2"u8.CopyTo(raw);
        raw[3] = MidiProtocolV2.Version;
        raw[4] = (byte)MidiFrameKind.Response;
        BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(raw.AsSpan(24, 4), 0x80000000u);
        var packed = MidiProtocolV2.Pack7(raw);
        var wire = new byte[4 + packed.Length + 1];
        ((byte[])[0xF0, 0x7D, 0x43, 0x42]).CopyTo(wire, 0);
        packed.CopyTo(wire, 4);
        wire[^1] = 0xF7;

        Assert.Throws<InvalidDataException>(() => MidiProtocolV2.DecodeChunk(wire));

        var reassembler = new MidiFrameReassembler();
        var hugeChunk = new byte[MidiProtocolV2.MaximumLogicalPayloadBytes / 2 + 1024];
        Assert.Null(reassembler.Add(new MidiFrame(MidiFrameKind.Response, 1, 9, 1, 10, 0, 3, hugeChunk)));
        Assert.Throws<InvalidDataException>(() =>
            reassembler.Add(new MidiFrame(MidiFrameKind.Response, 1, 9, 2, 10, 1, 3, hugeChunk)));
    }

    [Fact]
    public void StandardMidiFile_MetaEventWithNullDataHex_WritesAndReadsCleanly()
    {
        var doc = new MidiCompositionDocument
        {
            Id = "midi_meta",
            Name = "Meta",
            Ppq = 480,
            Tracks =
            [
                new MidiCompositionTrack
                {
                    Id = "trk_0",
                    Name = "T1",
                    Events =
                    [
                        new MidiCompositionEvent { Id = "e1", Type = "meta", Tick = 0, MetaType = 33, DataHex = null }
                    ]
                }
            ]
        };

        var smf = StandardMidiFile.Write(doc);
        var parsed = StandardMidiFile.Read(smf);
        var meta = Assert.Single(parsed.Tracks[0].Events);
        Assert.Equal("meta", meta.Type);
        Assert.Equal(33, meta.MetaType);
        Assert.Equal(string.Empty, meta.DataHex);
    }

    [Fact]
    public async Task PluginAssign_DeferredRejectionWhenSlotAlreadyHasAnotherPlugin_ReportsRejectedNotMismatch()
    {
        using var harness = new ControllerHarness();
        const string oldUid = "5B38F28281144FFE80285FF7CCF20483";
        const string newUid = "946051208E29496E804F64A825C8A047";
        harness.Driver.DriverPluginCatalog =
        [
            new JsonObject { ["uid"] = oldUid, ["name"] = "Compressor" },
            new JsonObject { ["uid"] = newUid, ["name"] = "StudioEQ" }
        ];
        harness.Driver.SlotLoadedUid = oldUid;
        harness.Driver.DeferAssign = true;
        harness.Driver.AssignAccepted = false;
        harness.Driver.Select(harness.Driver.AddChannel("Bus"));

        var result = await harness.ConfirmAndCommitAsync("plugin", new JsonObject
        {
            ["action"] = "assign",
            ["target_scope"] = "selected",
            ["object_id"] = 7,
            ["plugin_uid"] = newUid.ToLowerInvariant()
        });

        Assert.Equal(ResultStatus.Error, result.Status);
        Assert.Equal("PLUGIN_ASSIGN_REJECTED", result.Error!.Code);
        Assert.Equal(ExecutionState.Rejected, result.ExecutionState);
        Assert.Equal(newUid, harness.Driver.Writes.Last(w => w.Operation == "plugin.set").Arguments["plugin_uid"]!.GetValue<string>());
    }

    [Fact]
    public async Task MixerGet_ForwardsObjectIdForParameterTag_AndCommandPinsExplicitSelector()
    {
        using var harness = new ControllerHarness();
        var channel = harness.Driver.AddChannel("Synth");
        harness.Driver.Select(channel);
        var handle = await harness.HandleForAsync(channel);

        var read = await harness.SendAsync("mixer", new JsonObject
        {
            ["action"] = "get",
            ["target_handle"] = handle,
            ["object_id"] = 2001,
            ["parameter_tag"] = 4
        });
        Assert.Equal(ResultStatus.Ok, read.Status);
        var sentRead = harness.Driver.ReadArguments.Last(r => r.Operation == "mixer.get").Arguments;
        Assert.Equal(2001, sentRead["object_id"]!.GetValue<int>());
        Assert.Equal(4, sentRead["parameter_tag"]!.GetValue<int>());

        var disableId = harness.CommandId("Audio", "Disable/Enable Track");
        var proposal = await harness.SendAsync("command", new JsonObject
        {
            ["action"] = "execute",
            ["id"] = disableId,
            ["target_handle"] = handle
        });
        Assert.Equal(ResultStatus.RequiresConfirmation, proposal.Status);
        var other = harness.Driver.AddChannel("Other");
        harness.Driver.Select(other);
        var commit = await harness.SendAsync("command", new JsonObject
        {
            ["action"] = "execute",
            ["id"] = disableId,
            ["target_handle"] = handle
        }, confirmationId: proposal.Data!["confirmation_id"]!.GetValue<string>());
        Assert.Equal(ErrorCodes.TargetNotSelected, commit.Error!.Code);
        Assert.Equal(0, harness.Driver.WriteCount("command.execute"));
    }

    [Theory]
    [InlineData("Cubase Pro\nDo you want to activate the project?\nActivate No", true)]
    [InlineData("Cubase Pro\n프로젝트를 활성화하시겠습니까?\n활성화 취소", true)]
    [InlineData("Cubase Pro\nDo you want to save this project?\nSave Don't Save Cancel", false)]
    [InlineData("Cubase Pro\nDo you want to activate the project without saving?\nYes No", false)]
    public void ActivationQuestion_HandlesLiveMultilineDialogWithTitleAndButtons(string text, bool expected)
    {
        Assert.Equal(expected, CubaseController.IsActivationQuestion(text));
    }

    [Fact]
    public void ExportDialogReading_AvoidsLabelHijacking_DetectsUnmatchedConflicts_RejectsRelativePaths()
    {
        static JsonObject Line(string text, double x, double y) => new()
        {
            ["text"] = text,
            ["words"] = new JsonArray(new JsonObject { ["text"] = text.Split(' ')[0], ["x"] = x, ["y"] = y, ["width"] = 40, ["height"] = 12 })
        };
        const string trickyDir = @"D:\Music\Preview\Depth\Mixdown";
        var dialog = new JsonArray(
            Line("Name", 377, 101), Line("path_test", 501, 101),
            Line("Path", 377, 130), Line(trickyDir, 501, 130),
            Line("Preview", 377, 161), Line("path_test.wav", 501, 161),
            Line("File Type", 377, 262), Line("Wave", 501, 263),
            Line("Sample Rate", 376, 292), Line("48.0 kHz", 501, 293),
            Line("8it Depth", 377, 322), Line("24 bit", 501, 323));

        var ok = ExportDialogReading.Verify(dialog, trickyDir, "path_test");
        Assert.True(ok.Ok, ok.Message);

        var pass1 = new JsonArray(
            Line("Path", 377, 130), Line(trickyDir, 501, 130),
            Line("Preview", 377, 161), Line("foo.wav", 501, 161),
            Line("File Type", 377, 262), Line("Wave", 501, 263),
            Line("Sample Rate", 376, 292), Line("48.0 kHz", 501, 293),
            Line("Bit Depth", 377, 322), Line("24 bit", 501, 323));
        var pass2 = new JsonArray(
            Line("Path", 377, 130), Line(trickyDir, 501, 130),
            Line("Preview", 377, 161), Line("f00.wav", 501, 161),
            Line("File Type", 377, 262), Line("Wave", 501, 263),
            Line("Sample Rate", 376, 292), Line("48.0 kHz", 501, 293),
            Line("Bit Depth", 377, 322), Line("24 bit", 501, 323));
        var conflicting = ExportDialogReading.Verify(new List<JsonArray> { pass1, pass2 }, trickyDir, "bar");
        Assert.False(conflicting.Ok);
        Assert.False(conflicting.OnlyNameDiffers);
        Assert.Equal(ExportDialogReading.SettingsConflictCode, conflicting.ErrorCode);

        var relativePass = new JsonArray(
            Line("Path", 377, 130), Line("Mixdown", 501, 130),
            Line("Preview", 377, 161), Line("bar.wav", 501, 161),
            Line("File Type", 377, 262), Line("Wave", 501, 263),
            Line("Sample Rate", 376, 292), Line("48.0 kHz", 501, 293),
            Line("Bit Depth", 377, 322), Line("24 bit", 501, 323));
        var relativeResult = ExportDialogReading.Verify(relativePass, Path.GetFullPath("Mixdown"), "bar");
        Assert.False(relativeResult.Ok);
        Assert.Equal(ExportDialogReading.PathUnverifiedCode, relativeResult.ErrorCode);
    }

    [Fact]
    public async Task ExportAudio_DoesNotAcceptStalePreexistingWavOnOverwrite_AndStreamingValidateFileWorks()
    {
        var wavPath = Path.Combine(_root, "stream.wav");
        File.WriteAllBytes(wavPath, G04WorkflowTests.Wav(2.0));
        Assert.True(WavFileValidator.ValidateFile(wavPath, 2.0).Valid);

        using var harness = new ControllerHarness();
        var stalePath = Path.Combine(harness.Root, "stale.wav");
        File.WriteAllBytes(stalePath, G04WorkflowTests.Wav(2.0));
        harness.Ui.ExportDialogName = "stale";
        harness.Ui.AvailableDialogs.Add(DialogKinds.ExportAudio);
        var perform = harness.Catalog.Find("Audio Export", "Perform Audio Export")!.Id;
        harness.Driver.Commands[perform] = (_, _) => true; // exporter fails silently without rewriting stalePath

        var result = await harness.ConfirmAndCommitAsync("project", new JsonObject
        {
            ["action"] = "export_audio",
            ["path"] = stalePath,
            ["expected_duration_seconds"] = 2.0,
            ["overwrite"] = true
        });

        Assert.Equal(ResultStatus.Unverified, result.Status);
        Assert.Equal(ErrorCodes.PostconditionTimeout, result.Error!.Code);
    }

    [Fact]
    public async Task MidiImport_DuplicateTrackNamesGetDisambiguatedAndVerified()
    {
        using var harness = new ControllerHarness();
        var created = await harness.SendAsync("midi.compose", new JsonObject { ["action"] = "create_document", ["name"] = "Dup" });
        var docId = created.Data!["document"]!["id"]!.GetValue<string>();
        await harness.SendAsync("midi.compose", new JsonObject { ["action"] = "add_track", ["document_id"] = docId, ["name"] = "Piano" });
        await harness.SendAsync("midi.compose", new JsonObject { ["action"] = "add_track", ["document_id"] = docId, ["name"] = "Piano" });
        harness.Ui.OnMidiSubmit = path =>
        {
            var document = StandardMidiFile.Read(File.ReadAllBytes(path));
            for (var index = 0; index < document.Tracks.Count; index++)
                if (!MidiImportCausality.IsConductor(document, index)) harness.Driver.AddChannel(document.Tracks[index].Name);
        };

        var result = await harness.SendAsync("midi.compose", new JsonObject { ["action"] = "import_to_cubase", ["document_id"] = docId });

        Assert.Equal(MidiVerificationLevels.TargetsObserved, result.Data!["verification_level"]!.GetValue<string>());
        var tracks = result.Data["created_tracks"]!.AsArray();
        Assert.Equal(2, tracks.Count);
        Assert.NotEqual(tracks[0]!["created_name"]!.GetValue<string>(), tracks[1]!["created_name"]!.GetValue<string>());
        Assert.NotEqual(tracks[0]!["created"]!["unique_id"]!.GetValue<string>(), tracks[1]!["created"]!["unique_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task TrackRename_ActivationFailureDoesNotPoisonJournal()
    {
        using var harness = new ControllerHarness();
        var channel = harness.Driver.AddChannel("Original");
        harness.Driver.Select(channel);
        harness.Ui.CubaseActivates = false;
        var opId = Guid.NewGuid().ToString();

        var failed = await harness.SendAsync("track", new JsonObject
        {
            ["action"] = "rename", ["target_scope"] = "selected", ["name"] = "Renamed"
        }, operationId: opId);

        Assert.Equal(ResultStatus.Error, failed.Status);
        Assert.Equal(ExecutionState.NotStarted, failed.ExecutionState);
        Assert.Null(harness.Journal.Get("session-a", opId));
    }

    [Fact]
    public async Task TransportStop_RecordingOnlyVerified_AndSecondsCanonicalTimePreservesDecimals()
    {
        Assert.NotEqual(
            PostconditionVerifier.CanonicalTimeText("0:00:01.050", "Seconds"),
            PostconditionVerifier.CanonicalTimeText("0:00:01.50", "Seconds"));
        Assert.Equal(
            PostconditionVerifier.CanonicalTimeText("0:00:01.5", "Seconds"),
            PostconditionVerifier.CanonicalTimeText("0:00:01.500", "Seconds"));

        using var harness = new ControllerHarness();
        harness.Driver.HostChange("playing", false);
        harness.Driver.HostChange("recording", true);
        var prevRev = harness.Driver.Revision;
        harness.Driver.Override = (op, args) =>
        {
            if (op == "transport.set" && args["action"]?.GetValue<string>() == "stop")
            {
                harness.Driver.HostChange("recording", false); // only recording changed; playing stayed false
                return new DriverReply(true, new JsonObject
                {
                    ["action"] = "stop", ["mutation_sent"] = true, ["no_op"] = false,
                    ["state_key"] = "playing", ["desired"] = false,
                    ["dispatch_revision"] = prevRev, ["session_id"] = harness.Driver.SessionId
                }, null, false, harness.Driver.Revision, true, harness.Driver.Epoch);
            }
            return null;
        };

        var stopped = await harness.ConfirmAndCommitAsync("transport", new JsonObject { ["action"] = "stop" });
        Assert.Equal(ResultStatus.Ok, stopped.Status);
        Assert.Equal(ExecutionState.Applied, stopped.ExecutionState);
    }

    [Fact]
    public void BackupService_RejectsExplicitCrossVersionRestore_AndDisambiguatesSameSecondBackups()
    {
        CubasePaths MakePaths(string folder)
        {
            var state = Path.Combine(_root, "state");
            var midi = Path.Combine(_root, "MIDI Remote");
            var drivers = Path.Combine(midi, "Driver Scripts");
            var prefs = Path.Combine(_root, folder);
            return new CubasePaths(_root, state, Path.Combine(state, "backups"), prefs,
                midi, drivers, Path.Combine(drivers, "Local"), Path.Combine(midi, "User Settings"),
                Path.Combine(drivers, "Local", "CBMCP", "CompleteBridge"), Path.Combine(prefs, "Key Commands.xml"));
        }

        var paths15 = MakePaths("Cubase 15_64");
        Directory.CreateDirectory(paths15.CubasePreferences);
        File.WriteAllText(Path.Combine(paths15.CubasePreferences, "Defaults.xml"), "v15");
        var svc15 = new BackupService(paths15, () => false);
        var b1 = svc15.Create("same");
        var b2 = svc15.Create("same");
        Assert.NotEqual(b1.Root, b2.Root);

        var paths16 = MakePaths("Cubase 16_64");
        Directory.CreateDirectory(paths16.CubasePreferences);
        File.WriteAllText(Path.Combine(paths16.CubasePreferences, "Defaults.xml"), "v16");
        var svc16 = new BackupService(paths16, () => false);

        Assert.Throws<InvalidDataException>(() => svc16.Restore(b1.Root, true));
        Assert.Equal("v16", File.ReadAllText(Path.Combine(paths16.CubasePreferences, "Defaults.xml")));
    }

    [Fact]
    public void ReleaseManifest_AndKeyCommandCatalog_RejectMalformedInputCleanly()
    {
        var badRelease = Path.Combine(_root, "bad-rel");
        Directory.CreateDirectory(badRelease);
        File.WriteAllText(Path.Combine(badRelease, ReleaseManifestService.ManifestFileName), """{"schema_version":2}""");
        Assert.Throws<InvalidDataException>(() => ReleaseManifestService.Validate(badRelease));

        var badXml = Path.Combine(_root, "Key Commands.xml");
        File.WriteAllText(badXml, "<preferences><broken");
        Assert.Throws<InvalidDataException>(() => KeyCommandCatalog.Load(badXml));
    }

    [Fact]
    public void BrokerCompatibility_AndReplayPolicy_HandleDevMismatchAndReadOnlyActions()
    {
        var releaseBroker = new BuildIdentity(2, "rel-1", "sha", "broker.exe");
        var devVsRelease = BrokerCompatibility.Evaluate(2, null, releaseBroker);
        Assert.True(devVsRelease.ProtocolCompatible);
        Assert.True(devVsRelease.ReleaseMismatch);

        Assert.True(OperationReplayPolicy.IsProvablyReadOnly(new BrokerRequest("1", "command", new JsonObject { ["action"] = "can_perform" })));
        Assert.True(OperationReplayPolicy.IsProvablyReadOnly(new BrokerRequest("2", "command", new JsonObject())));
        Assert.False(OperationReplayPolicy.IsProvablyReadOnly(new BrokerRequest("3", "command", new JsonObject { ["action"] = "execute" })));
        Assert.True(OperationReplayPolicy.IsProvablyReadOnly(new BrokerRequest("4", "midi.compose", new JsonObject { ["action"] = "compare_file" })));
        Assert.False(OperationReplayPolicy.IsProvablyReadOnly(new BrokerRequest("5", "midi.compose", new JsonObject { ["action"] = 123 })));
    }

    [Fact]
    public void Cli_HelpSucceedsWithInvalidVersionOverride()
    {
        var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            ? "Debug" : "Release";
        var bin = Path.Combine(RepositoryPaths.Root, "src", "CubaseCompleteMcp.Cli", "bin", configuration);
        var cli = Directory.EnumerateFiles(bin, "CubaseCompleteMcp.Cli.dll", SearchOption.AllDirectories).First();
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(cli);
        start.ArgumentList.Add("--help");
        start.Environment[CubaseInstallationResolver.VersionEnvironmentVariable] = "not-a-version";
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(30_000));
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("Cubase Complete MCP CLI", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BrokerClient_OversizedRequest_PreservesLiveSessionAndReturnsRequestTooLarge()
    {
        var received = new List<BrokerRequest>();
        var connections = 0;
        var identity = new BuildIdentity(CubaseConstants.PipeProtocolVersion, "r1", "sha", "server.exe");
        await using var client = new BrokerClient(_ =>
        {
            connections++;
            return Task.FromResult<Stream>(new ScriptedBrokerStream(ScriptedBrokerStream.Mode.Respond, received));
        }, identity);

        var first = await client.SendAsync(new BrokerRequest("r1", "status"));
        Assert.Equal(ResultStatus.Ok, first.Status);
        Assert.Equal(1, client.ConnectionGeneration);
        Assert.Equal(1, connections);

        var huge = new string('x', PipeProtocol.MaximumMessageBytes + 1024);
        var oversized = await client.SendAsync(new BrokerRequest("r2", "midi.compose",
            new JsonObject { ["action"] = "create_document", ["name"] = huge }, OperationId: Guid.NewGuid().ToString()));
        Assert.Equal(ResultStatus.Error, oversized.Status);
        Assert.Equal("REQUEST_TOO_LARGE", oversized.Error!.Code);
        Assert.Equal(ExecutionState.NotStarted, oversized.ExecutionState);
        Assert.Equal(1, client.ConnectionGeneration);
        Assert.Equal(1, connections);
        Assert.Single(received);

        var followUp = await client.SendAsync(new BrokerRequest("r3", "status"));
        Assert.Equal(ResultStatus.Ok, followUp.Status);
        Assert.Equal(1, client.ConnectionGeneration);
        Assert.Equal(1, connections);
        Assert.Equal(2, received.Count);
    }

    [Fact]
    public void DriverFrameFilter_DeactivatedDriverOfflineNack_CompletesHelloAndPendingRequests()
    {
        var filter = new DriverFrameFilter();
        filter.Register(new PendingDriverRequest(10, 0, 0, MidiOperations.GetOpcode("system.hello"),
            "system.hello", "nonce-abc", "hash", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(1)));

        var wrongNonce = filter.Evaluate(
            new MidiFrame(MidiFrameKind.Nack, 0, 10, 1, MidiOperations.GetOpcode("system.hello"), 0, 1, []),
            new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = ErrorCodes.DriverOffline, ["details"] = new JsonObject { ["client_nonce"] = "wrong" } } });
        Assert.Equal(FrameDisposition.Discard, wrongNonce.Disposition);

        var matchingHelloOffline = filter.Evaluate(
            new MidiFrame(MidiFrameKind.Nack, 0, 10, 2, MidiOperations.GetOpcode("system.hello"), 0, 1, []),
            new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = ErrorCodes.DriverOffline, ["details"] = new JsonObject { ["client_nonce"] = "nonce-abc" } } });
        Assert.Equal(FrameDisposition.CompletePending, matchingHelloOffline.Disposition);
        Assert.Equal("hello_driver_offline", matchingHelloOffline.Reason);

        filter.Remove(10);
        filter.AdoptSession(77);
        filter.Register(new PendingDriverRequest(11, 77, filter.Epoch, MidiOperations.GetOpcode("transport.get"),
            "transport.get", null, "hash", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(1)));
        var pendingOffline = filter.Evaluate(
            new MidiFrame(MidiFrameKind.Nack, 0, 11, 3, MidiOperations.GetOpcode("transport.get"), 0, 1, []),
            new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = ErrorCodes.DriverOffline } });
        Assert.Equal(FrameDisposition.CompletePending, pendingOffline.Disposition);
        Assert.Equal("driver_offline_refusal", pendingOffline.Reason);
    }

    [Fact]
    public void CanonicalTimeText_Seconds_MatchesWholeSecondsAndFractionalZeroes()
    {
        var whole = PostconditionVerifier.CanonicalTimeText("0:00:05", "Seconds");
        Assert.Equal(whole, PostconditionVerifier.CanonicalTimeText("0:00:05.0", "Seconds"));
        Assert.Equal(whole, PostconditionVerifier.CanonicalTimeText("0:00:05.000", "Seconds"));
        Assert.NotEqual(
            PostconditionVerifier.CanonicalTimeText("0:00:01.050", "Seconds"),
            PostconditionVerifier.CanonicalTimeText("0:00:01.50", "Seconds"));
    }

    [Fact]
    public async Task MidiFrameReassembler_ConcurrentCompletionAndInvalidCoordinates_AreSafe()
    {
        var reassembler = new MidiFrameReassembler();
        Assert.Throws<InvalidDataException>(() =>
            reassembler.Add(new MidiFrame(MidiFrameKind.Response, 1, 1, 1, 10, 0, 0, [1])));
        Assert.Throws<InvalidDataException>(() =>
            reassembler.Add(new MidiFrame(MidiFrameKind.Response, 1, 1, 1, 10, 2, 2, [1])));

        var completions = 0;
        for (uint req = 1; req <= 40; req++)
        {
            var c0 = new MidiFrame(MidiFrameKind.Response, 1, req, 1, 10, 0, 2, [1, 2, 3]);
            var c1 = new MidiFrame(MidiFrameKind.Response, 1, req, 2, 10, 1, 2, [4, 5, 6]);
            Assert.Null(reassembler.Add(c0));
            var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                if (reassembler.Add(c1) is not null) Interlocked.Increment(ref completions);
            })).ToArray();
            await Task.WhenAll(tasks);
        }
        Assert.Equal(40, completions);

        // Enforce MaximumPendingFrames strictly without overshoot, then prune after timeout.
        var bounded = new MidiFrameReassembler(TimeSpan.FromMilliseconds(40));
        for (uint req = 1; req <= MidiFrameReassembler.MaximumPendingFrames; req++)
            Assert.Null(bounded.Add(new MidiFrame(MidiFrameKind.Response, 1, req, 1, 10, 0, 2, [1])));
        Assert.Throws<InvalidDataException>(() =>
            bounded.Add(new MidiFrame(MidiFrameKind.Response, 1, 9999, 1, 10, 0, 2, [1])));
        await Task.Delay(80);
        Assert.Null(bounded.Add(new MidiFrame(MidiFrameKind.Response, 1, 9999, 1, 10, 0, 2, [1])));
    }

    [Fact]
    public void WavFileValidator_RejectsTruncatedLargeFmtAndUintWrap_AndMidiImportDisambiguatesCaseInsensitiveNames()
    {
        // Valid data chunk followed by a fmt chunk claiming 100 bytes but truncated to 40 bytes at EOF.
        var baseWav = G04WorkflowTests.Wav(0.1);
        var dataChunk = baseWav.AsSpan(36).ToArray();
        var fmt40 = new byte[48];
        "fmt "u8.CopyTo(fmt40);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt40.AsSpan(4), 100); // claims 100 bytes, only 40 present
        baseWav.AsSpan(20, 16).CopyTo(fmt40.AsSpan(8));
        var malformed = new byte[12 + dataChunk.Length + fmt40.Length];
        "RIFF"u8.CopyTo(malformed);
        BinaryPrimitives.WriteUInt32LittleEndian(malformed.AsSpan(4), (uint)(malformed.Length - 8));
        "WAVE"u8.CopyTo(malformed.AsSpan(8));
        dataChunk.CopyTo(malformed, 12);
        fmt40.CopyTo(malformed, 12 + dataChunk.Length);
        var path = Path.Combine(_root, "trunc-fmt.wav");
        File.WriteAllBytes(path, malformed);

        Assert.Equal("fmt_chunk_truncated", WavFileValidator.Read(malformed).Error);
        Assert.Equal("fmt_chunk_truncated", WavFileValidator.ReadFile(path).Error);

        // JUNK chunk with size=0xFFFFFFFF must not wrap uint advance back to 0.
        var wrap = new byte[12 + 8 + 40];
        "RIFF"u8.CopyTo(wrap);
        BinaryPrimitives.WriteUInt32LittleEndian(wrap.AsSpan(4), (uint)(wrap.Length - 8));
        "WAVE"u8.CopyTo(wrap.AsSpan(8));
        "JUNK"u8.CopyTo(wrap.AsSpan(12));
        BinaryPrimitives.WriteUInt32LittleEndian(wrap.AsSpan(16), 0xFFFFFFFFu);
        Assert.False(WavFileValidator.Read(wrap).Valid);

        // Case-insensitive duplicate track names ("Piano" vs "piano") must both be disambiguated.
        var doc = new MidiCompositionDocument
        {
            Id = "doc_ci",
            Name = "CI",
            Ppq = 480,
            Tracks =
            [
                new MidiCompositionTrack
                {
                    Id = "t0", Name = "Piano",
                    Events = [new MidiCompositionEvent { Id = "n1", Type = "note", Tick = 0, DurationTicks = 480, Note = 60, Velocity = 100 }]
                },
                new MidiCompositionTrack
                {
                    Id = "t1", Name = "piano",
                    Events = [new MidiCompositionEvent { Id = "n2", Type = "note", Tick = 0, DurationTicks = 480, Note = 64, Velocity = 100 }]
                }
            ]
        };
        var plan = MidiImportCausality.Plan(doc, Guid.NewGuid().ToString());
        Assert.Equal(2, plan.Tracks.Count);
        Assert.NotEqual(plan.Tracks[0].ImportedName, plan.Tracks[1].ImportedName, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void BackupService_RejectsMalformedManifestSchemaAndComponents()
    {
        var state = Path.Combine(_root, "state-bad");
        var midi = Path.Combine(_root, "MIDI Remote-bad");
        var drivers = Path.Combine(midi, "Driver Scripts");
        var prefs = Path.Combine(_root, "Cubase 15_64-bad");
        var paths = new CubasePaths(_root, state, Path.Combine(state, "backups"), prefs,
            midi, drivers, Path.Combine(drivers, "Local"), Path.Combine(midi, "User Settings"),
            Path.Combine(drivers, "Local", "CBMCP", "CompleteBridge"), Path.Combine(prefs, "Key Commands.xml"));
        var svc = new BackupService(paths, () => false);

        var badSchemaDir = Path.Combine(_root, "bad-schema");
        Directory.CreateDirectory(badSchemaDir);
        File.WriteAllText(Path.Combine(badSchemaDir, "manifest.json"), """{"schema_version":"2","components":{},"files":[]}""");
        Assert.Throws<InvalidDataException>(() => svc.Restore(badSchemaDir, true));

        var badComponentsDir = Path.Combine(_root, "bad-components");
        Directory.CreateDirectory(badComponentsDir);
        File.WriteAllText(Path.Combine(badComponentsDir, "manifest.json"), """{"schema_version":2,"components":null,"files":[]}""");
        Assert.Throws<InvalidDataException>(() => svc.Restore(badComponentsDir, true));
    }

    [Theory]
    [InlineData(@"C:\Projects\Song\Mixdown...")]
    [InlineData(@"C:\Projects\Song\Mixdown.")]
    [InlineData(@"C:\Projects\Song\..\Song\Mixdown")]
    [InlineData(@" C:\Projects\Song\Mixdown ")]
    public void ExportDialogReading_RejectsEllipsizedDotTrimmedAndRelativePaths(string badPath)
    {
        static JsonObject Line(string text, double x, double y) => new()
        {
            ["text"] = text,
            ["words"] = new JsonArray(new JsonObject { ["text"] = text.Split(' ')[0], ["x"] = x, ["y"] = y, ["width"] = 40, ["height"] = 12 })
        };
        var pass = new JsonArray(
            Line("Path", 377, 130), Line(badPath, 501, 130),
            Line("Preview", 377, 161), Line("take1.wav", 501, 161),
            Line("File Type", 377, 262), Line("Wave", 501, 263),
            Line("Sample Rate", 376, 292), Line("48.0 kHz", 501, 293),
            Line("Bit Depth", 377, 322), Line("24 bit", 501, 323));

        var result = ExportDialogReading.Verify(pass, @"C:\Projects\Song\Mixdown", "take1");
        Assert.False(result.Ok);
        Assert.Equal(ExportDialogReading.PathUnverifiedCode, result.ErrorCode);
    }

    [Theory]
    [InlineData("Cubase Pro Project - Album Project - Mix 1", @"D:\Songs\Album Project - Mix 1.cpr", true)]
    [InlineData("Cubase Pro 프로젝트 - Artist - Song 1", @"D:\Songs\Artist - Song 1.cpr", true)]
    [InlineData("Cubase Pro Project - Song2", @"D:\Songs\Song.cpr", false)]
    public void ProjectTitleMatchesFile_HandlesHyphensAndProjectMarkerInFilenames(string title, string filePath, bool expected)
    {
        Assert.Equal(expected, CubaseController.ProjectTitleMatchesFile(title, filePath));
    }

    [Fact]
    public async Task MidiImport_ForeignFileDialogRefusesBeforeStop_AndCommandFailureAfterStopReportsPartiallyApplied()
    {
        using var harness = new ControllerHarness();
        var created = await harness.SendAsync("midi.compose", new JsonObject { ["action"] = "create_document", ["name"] = "Imp" });
        var docId = created.Data!["document"]!["id"]!.GetValue<string>();
        await harness.SendAsync("midi.compose", new JsonObject { ["action"] = "add_track", ["document_id"] = docId, ["name"] = "Lead" });
        harness.Driver.HostChange("playing", true);
        harness.Ui.OpenExistingDialog(DialogKinds.FileOpen, "User Open");

        var blocked = await harness.ConfirmAndCommitAsync("midi.compose", new JsonObject
        {
            ["action"] = "import_to_cubase",
            ["document_id"] = docId,
            ["stop_transport"] = true
        });
        Assert.Equal(ResultStatus.Error, blocked.Status);
        Assert.Equal("FOREIGN_FILE_DIALOG_OPEN", blocked.Error!.Code);
        Assert.Equal(ExecutionState.NotStarted, blocked.ExecutionState);
        Assert.Equal(0, harness.Driver.WriteCount("transport.set"));

        using var harness2 = new ControllerHarness();
        var created2 = await harness2.SendAsync("midi.compose", new JsonObject { ["action"] = "create_document", ["name"] = "Imp2" });
        var docId2 = created2.Data!["document"]!["id"]!.GetValue<string>();
        await harness2.SendAsync("midi.compose", new JsonObject { ["action"] = "add_track", ["document_id"] = docId2, ["name"] = "Lead" });
        harness2.Driver.HostChange("playing", true);
        var importCmd = harness2.Catalog.Find("File", "Import MIDI File")!.Id;
        harness2.Driver.Override = (op, args) =>
        {
            if (op == "command.execute" && args["id"]?.GetValue<string>() == importCmd)
                return new DriverReply(false, null, new BrokerError("COMMAND_NOT_PERFORMABLE", "blocked"), false, harness2.Driver.Revision, false, harness2.Driver.Epoch);
            return null;
        };

        var partial = await harness2.ConfirmAndCommitAsync("midi.compose", new JsonObject
        {
            ["action"] = "import_to_cubase",
            ["document_id"] = docId2,
            ["stop_transport"] = true
        });
        Assert.Equal(ResultStatus.Error, partial.Status);
        Assert.Equal("COMMAND_NOT_PERFORMABLE", partial.Error!.Code);
        Assert.Equal(ExecutionState.PartiallyApplied, partial.ExecutionState);
        Assert.Equal(1, harness2.Driver.WriteCount("transport.set"));
    }

    [Fact]
    public async Task UiInvoke_ValidatesSetValueStringAndScrollDeltaBeforeDispatch()
    {
        using var harness = new ControllerHarness();
        var badSetValueOp = Guid.NewGuid().ToString();
        var badSetValue = await harness.SendAsync("ui.invoke", new JsonObject
        {
            ["action"] = "set_value",
            ["element_token"] = "tok-1",
            ["value"] = 123
        }, operationId: badSetValueOp);
        Assert.Equal(ResultStatus.Error, badSetValue.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, badSetValue.Error!.Code);
        Assert.Equal(ExecutionState.NotStarted, badSetValue.ExecutionState);
        Assert.Null(harness.Journal.Get("session-a", badSetValueOp));

        var badScrollOp = Guid.NewGuid().ToString();
        var badScroll = await harness.SendAsync("ui.invoke", new JsonObject
        {
            ["action"] = "scroll",
            ["snapshot_id"] = "snap",
            ["x"] = 10,
            ["y"] = 10,
            ["delta"] = "up"
        }, operationId: badScrollOp);
        Assert.Equal(ResultStatus.Error, badScroll.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, badScroll.Error!.Code);
        Assert.Equal(ExecutionState.NotStarted, badScroll.ExecutionState);
        Assert.Null(harness.Journal.Get("session-a", badScrollOp));
    }

    [Fact]
    public async Task Batch_PreDispatchTimeoutInHostChild_AndCallerCancellation_FinalizeCorrectly()
    {
        using var harness = new ControllerHarness();
        var channel = harness.Driver.AddChannel("Orig");
        harness.Driver.Select(channel);
        var listCalls = 0;
        harness.Driver.Override = (op, _) =>
        {
            if (op == "track.list" && Interlocked.Increment(ref listCalls) >= 4)
                throw new OperationCanceledException();
            return null;
        };
        var batchOp = Guid.NewGuid().ToString();
        var timedOut = await harness.SendAsync("batch", new JsonObject
        {
            ["timeout_ms"] = 200,
            ["operations"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "doc",
                    ["operation"] = "midi.compose",
                    ["arguments"] = new JsonObject { ["action"] = "create_document", ["name"] = "Pre" }
                },
                new JsonObject
                {
                    ["id"] = "rename",
                    ["operation"] = "track",
                    ["arguments"] = new JsonObject { ["action"] = "rename", ["target_scope"] = "selected", ["name"] = "New" }
                })
        }, operationId: batchOp);

        Assert.Equal(ResultStatus.Unverified, timedOut.Status);
        Assert.Equal(ExecutionState.PartiallyApplied, timedOut.ExecutionState);
        Assert.Equal("timeout", timedOut.Data!["stop_reason"]!.GetValue<string>());
        Assert.Equal(1, timedOut.Data["not_started_count"]!.GetValue<int>());

        using var harness2 = new ControllerHarness();
        using var cts = new CancellationTokenSource();
        harness2.Driver.Override = (op, _) =>
        {
            if (op == "transport.get")
            {
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            return null;
        };
        var cancelledOp = Guid.NewGuid().ToString();
        var cancelled = await harness2.SendAsync("batch", new JsonObject
        {
            ["operations"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "doc",
                    ["operation"] = "midi.compose",
                    ["arguments"] = new JsonObject { ["action"] = "create_document", ["name"] = "Pre2" }
                },
                new JsonObject
                {
                    ["id"] = "read",
                    ["operation"] = "transport",
                    ["arguments"] = new JsonObject { ["action"] = "get" }
                })
        }, operationId: cancelledOp, cancellationToken: cts.Token);

        Assert.Equal(ExecutionState.PartiallyApplied, cancelled.ExecutionState);
        Assert.Equal("cancelled", cancelled.Data!["stop_reason"]!.GetValue<string>());
        Assert.Equal(JournalState.Completed, harness2.Journal.Get("session-a", cancelledOp)!.State);
    }

    [Fact]
    public async Task LowRiskMutation_BusyDoesNotOrphanPreparedJournalEntry()
    {
        var coordinator = new MutationCoordinator(TimeSpan.FromMilliseconds(50));
        using var harness = new ControllerHarness(coordinator: coordinator);
        var holderReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = coordinator.RunExclusiveAsync("other", async () =>
        {
            holderReady.SetResult();
            await releaseHolder.Task;
            return "ok";
        }, _ => "busy", CancellationToken.None);
        await holderReady.Task;

        var opId = Guid.NewGuid().ToString();
        var busy = await harness.SendAsync("transport", new JsonObject { ["action"] = "play" }, operationId: opId);
        Assert.Equal(ErrorCodes.Busy, busy.Error!.Code);
        Assert.Equal(ExecutionState.NotStarted, busy.ExecutionState);
        Assert.Null(harness.Journal.Get("session-a", opId));

        releaseHolder.SetResult();
        await holder;

        var retry = await harness.SendAsync("transport", new JsonObject { ["action"] = "play" }, operationId: opId);
        Assert.Equal(ResultStatus.Ok, retry.Status);
        Assert.Equal(ExecutionState.Applied, retry.ExecutionState);
    }

    [Fact]
    public void CubaseInstallationResolver_InvalidVersionOverrideReturnsNull()
    {
        Assert.Null(CubaseInstallationResolver.FindLatestRunningProcess("Cubase 15"));
        Assert.Null(CubaseInstallationResolver.FindLatestRunningProcess("not-a-version"));
    }

    [Fact]
    public async Task WinMmMidiTransport_ConcurrentDisposeIsIdempotentAndRejectsSubsequentCalls()
    {
        var transport = new WinMmMidiTransport(Microsoft.Extensions.Logging.Abstractions.NullLogger<WinMmMidiTransport>.Instance);
        await Task.WhenAll(
            transport.DisposeAsync().AsTask(),
            transport.DisposeAsync().AsTask(),
            transport.DisposeAsync().AsTask());
        Assert.Throws<ObjectDisposedException>(() => transport.TryOpen("in", "out"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => transport.SendAsync(new byte[] { 0xF0, 0xF7 }));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
