using System.Text.Json.Nodes;
using CubaseCompleteMcp.Broker;
using CubaseCompleteMcp.Core;
using CubaseCompleteMcp.Tests.Fakes;

namespace CubaseCompleteMcp.Tests;

public sealed class EffectLedgerTests
{
    private static JsonObject Child(string id, string operation, JsonObject arguments) => new()
    {
        ["id"] = id, ["operation"] = operation, ["arguments"] = arguments
    };

    private static JsonObject Batch(params JsonObject[] children) => new()
    {
        ["operations"] = new JsonArray(children.Select(child => (JsonNode?)child).ToArray())
    };

    private static JsonObject CreateDocument(string name = "Ledger song") => new()
    {
        ["action"] = "create_document", ["name"] = name
    };

    private static int DocumentCount(ControllerHarness harness) =>
        harness.Compositions.Execute("list_documents", new JsonObject(), "session-a")["count"]!.GetValue<int>();

    [Fact]
    public async Task LocalBatch_CommittedEffectIsAppliedWithoutHostDispatch_AndReplays()
    {
        using var harness = new ControllerHarness();
        var operationId = Guid.NewGuid().ToString();
        var request = Batch(Child("doc", "midi.compose", CreateDocument()));

        var response = await harness.SendAsync("batch", request, operationId: operationId);

        Assert.Equal(ResultStatus.Ok, response.Status);
        Assert.Equal(ExecutionState.Applied, response.ExecutionState);
        Assert.Equal("verified", response.Data!["outcome"]!.GetValue<string>());
        Assert.Equal(1, response.Data["applied_count"]!.GetValue<int>());
        Assert.Equal(1, response.Data["effect_applied_count"]!.GetValue<int>());
        Assert.Equal(1, response.Data["local_effect_count"]!.GetValue<int>());
        Assert.Equal(0, response.Data["dispatched_count"]!.GetValue<int>());
        Assert.Equal(0, response.Data["host_dispatched_count"]!.GetValue<int>());
        Assert.Equal(1, DocumentCount(harness));
        Assert.Empty(harness.Driver.Writes);

        var journal = harness.Journal.Get("session-a", operationId)!;
        Assert.Equal(JournalState.Completed, journal.State);
        Assert.Equal(ExecutionState.Applied, journal.ExecutionState);
        var child = journal.Children!.AsArray().Single()!.AsObject();
        Assert.Equal("document", child["effect_kind"]!.GetValue<string>());
        Assert.False(child["in_flight"]!.GetValue<bool>());
        Assert.False(child["mutation_sent"]!.GetValue<bool>());

        var replay = await harness.SendAsync("batch", (JsonObject)request.DeepClone(), operationId: operationId);
        Assert.True(replay.Data!["replayed_from_journal"]!.GetValue<bool>());
        Assert.Equal(1, DocumentCount(harness));
        Assert.Empty(harness.Driver.Writes);
    }

    [Fact]
    public async Task LocalConsumerFailureAfterAppliedPrefix_IsPartiallyApplied_KeepsJournal_AndNeverReplays()
    {
        using var harness = new ControllerHarness();
        var operationId = Guid.NewGuid().ToString();
        var request = Batch(
            Child("doc", "midi.compose", CreateDocument()),
            Child("bad", "transport", new JsonObject
            {
                ["action"] = "position", ["position_text"] = "1", ["time_format"] = "Samples"
            }));

        var response = await harness.SendAsync("batch", request, operationId: operationId);

        Assert.Equal(ResultStatus.Error, response.Status);
        Assert.Equal(ExecutionState.PartiallyApplied, response.ExecutionState);
        Assert.Equal("partially_applied", response.Data!["outcome"]!.GetValue<string>());
        Assert.Equal(1, response.Data["applied_count"]!.GetValue<int>());
        Assert.Equal(1, response.Data["local_effect_count"]!.GetValue<int>());
        Assert.Equal(0, response.Data["not_started_count"]!.GetValue<int>());
        Assert.Equal(1, DocumentCount(harness));
        var journal = harness.Journal.Get("session-a", operationId)!;
        Assert.Equal(JournalState.Completed, journal.State);
        Assert.Equal(ExecutionState.PartiallyApplied, journal.ExecutionState);
        Assert.Equal(2, journal.Children!.AsArray().Count);

        var writes = harness.Driver.Writes.Count;
        var replay = await harness.SendAsync("batch", (JsonObject)request.DeepClone(), operationId: operationId);
        Assert.True(replay.Data!["replayed_from_journal"]!.GetValue<bool>());
        Assert.Equal(1, DocumentCount(harness));
        Assert.Equal(writes, harness.Driver.Writes.Count);
    }

    [Fact]
    public async Task LocalSuccessThenBatchTimeout_IsPartiallyApplied_NotNotStarted_AndReplays()
    {
        using var harness = new ControllerHarness();
        harness.Driver.Override = (operation, _) =>
        {
            if (operation == "transport.get") Thread.Sleep(200);
            return null;
        };
        var operationId = Guid.NewGuid().ToString();
        var request = Batch(
            Child("doc", "midi.compose", CreateDocument("Timed local")),
            Child("slow_read", "transport", new JsonObject { ["action"] = "get" }),
            Child("never", "transport", new JsonObject { ["action"] = "play" }));
        request["timeout_ms"] = 100;

        var response = await harness.SendAsync("batch", request, operationId: operationId);

        Assert.Equal(ResultStatus.Unverified, response.Status);
        Assert.Equal(ExecutionState.PartiallyApplied, response.ExecutionState);
        Assert.Equal("partially_applied", response.Data!["outcome"]!.GetValue<string>());
        Assert.Equal("timeout", response.Data["stop_reason"]!.GetValue<string>());
        Assert.Equal(1, response.Data["applied_count"]!.GetValue<int>());
        Assert.Equal(1, response.Data["local_effect_count"]!.GetValue<int>());
        Assert.Equal(2, response.Data["evaluated_count"]!.GetValue<int>());
        Assert.Equal(1, response.Data["not_started_count"]!.GetValue<int>());
        Assert.Equal(1, DocumentCount(harness));
        Assert.Equal(ExecutionState.PartiallyApplied, harness.Journal.Get("session-a", operationId)!.ExecutionState);
        Assert.Empty(harness.Driver.Writes);

        var replay = await harness.SendAsync("batch", (JsonObject)request.DeepClone(), operationId: operationId);
        Assert.True(replay.Data!["replayed_from_journal"]!.GetValue<bool>());
        Assert.Equal(ExecutionState.PartiallyApplied, replay.ExecutionState);
        Assert.Equal(1, DocumentCount(harness));
        Assert.Empty(harness.Driver.Writes);
    }

    [Fact]
    public async Task ConfirmedDocumentOnlyBatch_ConsumesApprovalOnce_AndReplaysByOperationId()
    {
        using var harness = new ControllerHarness();
        var created = harness.Compositions.Execute("create_document", new JsonObject { ["name"] = "Doomed" }, "session-a");
        var documentId = created["document"]!["id"]!.GetValue<string>();
        var request = Batch(Child("delete", "midi.compose", new JsonObject
        {
            ["action"] = "delete_document", ["document_id"] = documentId
        }));

        var proposal = await harness.SendAsync("batch", (JsonObject)request.DeepClone());
        Assert.Equal(ResultStatus.RequiresConfirmation, proposal.Status);
        Assert.Equal(ExecutionState.NotStarted, proposal.ExecutionState);
        Assert.Equal(1, DocumentCount(harness));
        var confirmationId = proposal.Data!["confirmation_id"]!.GetValue<string>();
        var operationId = proposal.OperationId!;
        Assert.False(string.IsNullOrWhiteSpace(operationId));

        var commit = await harness.SendAsync("batch", (JsonObject)request.DeepClone(), confirmationId);
        Assert.Equal(ResultStatus.Ok, commit.Status);
        Assert.Equal(ExecutionState.Applied, commit.ExecutionState);
        Assert.Equal(operationId, commit.OperationId);
        Assert.Equal(1, commit.Data!["applied_count"]!.GetValue<int>());
        Assert.Equal(0, commit.Data["host_dispatched_count"]!.GetValue<int>());
        Assert.Equal(0, DocumentCount(harness));
        Assert.Empty(harness.Driver.Writes);

        var reused = await harness.SendAsync("batch", (JsonObject)request.DeepClone(), confirmationId);
        Assert.NotEqual(ResultStatus.Ok, reused.Status);
        Assert.Equal(ErrorCodes.ConfirmationUnavailable, reused.Error!.Code);

        var replay = await harness.SendAsync("batch", (JsonObject)request.DeepClone(), operationId: operationId);
        Assert.True(replay.Data!["replayed_from_journal"]!.GetValue<bool>());
        Assert.Equal(ResultStatus.Ok, replay.Status);
        Assert.Equal(ExecutionState.Applied, replay.ExecutionState);
    }

    [Fact]
    public async Task StandaloneDocumentWrites_AreJournaled_AndOperationIdIsIdempotent()
    {
        using var harness = new ControllerHarness();
        var operationId = Guid.NewGuid().ToString();
        var arguments = CreateDocument("Idempotent");

        var first = await harness.SendAsync("midi.compose", (JsonObject)arguments.DeepClone(), operationId: operationId);
        Assert.Equal(ResultStatus.Ok, first.Status);
        Assert.Equal(ExecutionState.Applied, first.ExecutionState);
        Assert.Equal(operationId, first.OperationId);
        Assert.Equal(1, DocumentCount(harness));

        var second = await harness.SendAsync("midi.compose", (JsonObject)arguments.DeepClone(), operationId: operationId);
        Assert.True(second.Data!["replayed_from_journal"]!.GetValue<bool>());
        Assert.Equal(ExecutionState.Applied, second.ExecutionState);
        Assert.Equal(1, DocumentCount(harness));

        var changed = CreateDocument("Different request");
        var conflict = await harness.SendAsync("midi.compose", changed, operationId: operationId);
        Assert.Equal(ErrorCodes.IdempotencyConflict, conflict.Error!.Code);
        Assert.Equal(ExecutionState.NotStarted, conflict.ExecutionState);
        Assert.Equal(1, DocumentCount(harness));

        var journal = harness.Journal.Get("session-a", operationId)!;
        Assert.Equal(JournalState.Completed, journal.State);
        Assert.Equal(ExecutionState.Applied, journal.ExecutionState);

        var documentId = first.Data!["document"]!["id"]!.GetValue<string>();
        var output = Path.Combine(harness.Root, "idempotent-export.mid");
        var exportId = Guid.NewGuid().ToString();
        var exportArgs = new JsonObject
        {
            ["action"] = "export_file", ["document_id"] = documentId, ["path"] = output
        };
        var exported = await harness.SendAsync("midi.compose", (JsonObject)exportArgs.DeepClone(), operationId: exportId);
        Assert.Equal(ResultStatus.Ok, exported.Status);
        Assert.True(File.Exists(output));
        var timestamp = new DateTime(2000, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(output, timestamp);

        var exportReplay = await harness.SendAsync("midi.compose", (JsonObject)exportArgs.DeepClone(), operationId: exportId);
        Assert.True(exportReplay.Data!["replayed_from_journal"]!.GetValue<bool>());
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(output));

        var otherOutput = Path.Combine(harness.Root, "must-not-exist.mid");
        exportArgs["path"] = otherOutput;
        var exportConflict = await harness.SendAsync("midi.compose", exportArgs, operationId: exportId);
        Assert.Equal(ErrorCodes.IdempotencyConflict, exportConflict.Error!.Code);
        Assert.False(File.Exists(otherOutput));
    }

    [Fact]
    public async Task AggregateState_UsesEffectsNotDispatchAttempts_ForReadOnlyNoOpAndRefusedBatches()
    {
        using var harness = new ControllerHarness();

        var readOnly = await harness.SendAsync("batch", Batch(
            Child("read", "transport", new JsonObject { ["action"] = "get" })));
        Assert.Equal(ResultStatus.Ok, readOnly.Status);
        Assert.Equal(ExecutionState.NotApplicable, readOnly.ExecutionState);
        Assert.Equal("verified", readOnly.Data!["outcome"]!.GetValue<string>());
        Assert.Equal(0, readOnly.Data["applied_count"]!.GetValue<int>());
        Assert.Equal(0, readOnly.Data["dispatched_count"]!.GetValue<int>());

        var noOp = await harness.SendAsync("batch", Batch(
            Child("noop", "transport", new JsonObject { ["action"] = "cycle", ["enabled"] = false })));
        Assert.Equal(ResultStatus.Ok, noOp.Status);
        Assert.Equal(ExecutionState.NotApplied, noOp.ExecutionState);
        Assert.Equal("verified", noOp.Data!["outcome"]!.GetValue<string>());
        Assert.Equal(0, noOp.Data["applied_count"]!.GetValue<int>());
        Assert.Equal(0, noOp.Data["effect_applied_count"]!.GetValue<int>());
        Assert.Equal(1, noOp.Data["dispatched_count"]!.GetValue<int>());

        var channel = harness.Driver.AddChannel("Refusal");
        var handle = await harness.HandleForAsync(channel);
        harness.Driver.BeforeWrite = (operation, _) =>
        {
            if (operation == "mixer.set") channel.Locked = true;
        };
        var refused = await harness.SendAsync("batch", Batch(
            Child("refused", "mixer", new JsonObject
            {
                ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["value"] = 0.9
            })));
        Assert.Equal(ResultStatus.Error, refused.Status);
        Assert.Equal(ExecutionState.NotStarted, refused.ExecutionState);
        Assert.Equal("failed", refused.Data!["outcome"]!.GetValue<string>());
        Assert.Equal(0, refused.Data["applied_count"]!.GetValue<int>());
        Assert.Equal(1, refused.Data["failed_count"]!.GetValue<int>());
        Assert.Equal(1, refused.Data["dispatched_count"]!.GetValue<int>());
        Assert.NotEqual(ExecutionState.PartiallyApplied, refused.ExecutionState);
    }

    [Fact]
    public async Task Batch_PersistsInFlightChildBeforeHostDispatch()
    {
        using var harness = new ControllerHarness();
        var channel = harness.Driver.AddChannel("Before dispatch");
        var handle = await harness.HandleForAsync(channel);
        var operationId = Guid.NewGuid().ToString();
        string? observedParentState = null;
        string? observedChildState = null;
        bool? observedInFlight = null;
        harness.Driver.BeforeWrite = (operation, _) =>
        {
            if (operation != "mixer.set") return;
            var journal = harness.Journal.Get("session-a", operationId)!;
            observedParentState = journal.State;
            var child = journal.Children!.AsArray().Last()!.AsObject();
            observedChildState = child["state"]!.GetValue<string>();
            observedInFlight = child["in_flight"]!.GetValue<bool>();
        };

        var response = await harness.SendAsync("batch", Batch(
            Child("mixer", "mixer", new JsonObject
            {
                ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["value"] = 0.25
            })), operationId: operationId);

        Assert.Equal(ResultStatus.Ok, response.Status);
        Assert.Equal(ExecutionState.Applied, response.ExecutionState);
        Assert.Equal(JournalState.Dispatching, observedParentState);
        Assert.Equal(JournalState.Dispatching, observedChildState);
        Assert.True(observedInFlight);
        var final = harness.Journal.Get("session-a", operationId)!;
        Assert.Equal(JournalState.Completed, final.State);
        Assert.False(final.Children!.AsArray().Last()!.AsObject()["in_flight"]!.GetValue<bool>());
    }

    [Fact]
    public void JournalRecovery_MarksInFlightChildUnknown_AndPreparedMarkerIsNotAnEffect()
    {
        var root = Path.Combine(Path.GetTempPath(), "cbmcp-effect-ledger-" + Guid.NewGuid().ToString("N"));
        try
        {
            var journal = new ExecutionJournal(root);
            var inFlight = new JsonObject
            {
                ["id"] = "local", ["state"] = JournalState.Dispatching, ["in_flight"] = true,
                ["execution_state"] = ExecutionState.NotStarted
            };
            var attemptedId = Guid.NewGuid().ToString();
            var begun = journal.Begin("session-a", attemptedId, "plan-a", "batch.run", null, false);
            journal.UpdateChildren(begun.Entry, new JsonArray(inFlight.DeepClone()));
            var dispatching = journal.MarkDispatching(begun.Entry);
            journal.UpdateChildren(dispatching, new JsonArray(inFlight.DeepClone()));

            var preparedId = Guid.NewGuid().ToString();
            var prepared = journal.Begin("session-a", preparedId, "plan-b", "batch.run", null, false);
            journal.UpdateChildren(prepared.Entry, new JsonArray(inFlight.DeepClone()));

            var recovered = new ExecutionJournal(root);
            var unknown = recovered.Get("session-a", attemptedId)!;
            Assert.Equal(JournalState.Unknown, unknown.State);
            Assert.Equal(ExecutionState.Unknown, unknown.ExecutionState);
            var child = unknown.Children!.AsArray().Single()!.AsObject();
            Assert.Equal(ExecutionState.Unknown, child["execution_state"]!.GetValue<string>());
            Assert.Equal(ErrorCodes.OutcomeUnknown, child["error_code"]!.GetValue<string>());
            Assert.False(child["in_flight"]!.GetValue<bool>());
            Assert.Equal(JournalBeginKind.OutcomeUnknown,
                recovered.Begin("session-a", attemptedId, "plan-a", "batch.run", null, false).Kind);

            var stillPrepared = recovered.Get("session-a", preparedId)!;
            Assert.Equal(JournalState.Prepared, stillPrepared.State);
            Assert.Empty(stillPrepared.Children!.AsArray());
            Assert.Equal(JournalBeginKind.Resume,
                recovered.Begin("session-a", preparedId, "plan-b", "batch.run", null, false).Kind);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ReplaceRange_InvalidArguments_AreRejectedBeforeConfirmationAndLeaveNoJournal()
    {
        using var harness = new ControllerHarness();
        var created = harness.Compositions.Execute("create_document", new JsonObject { ["name"] = " Range safety " }, "session-a");
        var documentId = created["document"]!["id"]!.GetValue<string>();
        var trackId = harness.Compositions.Execute("add_track", new JsonObject
        {
            ["document_id"] = documentId, ["name"] = "Track"
        }, "session-a")["target_id"]!.GetValue<string>();
        var baseArguments = new JsonObject
        {
            ["action"] = "replace_range", ["document_id"] = documentId, ["track_id"] = trackId,
            ["start_tick"] = 0, ["end_tick"] = 10, ["events"] = new JsonArray()
        };
        var invalidVariants = new List<JsonObject>();
        var missingStart = (JsonObject)baseArguments.DeepClone();
        missingStart.Remove("start_tick");
        invalidVariants.Add(missingStart);
        var missingEnd = (JsonObject)baseArguments.DeepClone();
        missingEnd.Remove("end_tick");
        invalidVariants.Add(missingEnd);
        var missingEvents = (JsonObject)baseArguments.DeepClone();
        missingEvents.Remove("events");
        invalidVariants.Add(missingEvents);
        var reversed = (JsonObject)baseArguments.DeepClone();
        reversed["start_tick"] = 10;
        reversed["end_tick"] = 5;
        invalidVariants.Add(reversed);
        var notInteger = (JsonObject)baseArguments.DeepClone();
        notInteger["start_tick"] = "zero";
        invalidVariants.Add(notInteger);

        foreach (var arguments in invalidVariants)
        {
            var operationId = Guid.NewGuid().ToString();
            var response = await harness.SendAsync("midi.compose", arguments, operationId: operationId);
            Assert.Equal(ResultStatus.Error, response.Status);
            Assert.Equal(ErrorCodes.InvalidArgument, response.Error!.Code);
            Assert.Equal(ExecutionState.NotStarted, response.ExecutionState);
            Assert.Null(harness.Journal.Get("session-a", operationId));
            Assert.Null(response.Data?["confirmation_id"]);
        }
        var stillThere = harness.Compositions.Execute("get_document", new JsonObject { ["document_id"] = documentId }, "session-a");
        Assert.Equal(" Range safety ", stillThere["document"]!["name"]!.GetValue<string>());
    }
}
