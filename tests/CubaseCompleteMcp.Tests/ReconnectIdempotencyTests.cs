using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CubaseCompleteMcp.Core;
using CubaseCompleteMcp.Tests.Fakes;

namespace CubaseCompleteMcp.Tests;

public sealed class ReconnectIdempotencyTests
{
    [Fact]
    public async Task CompletedHostWrite_ReplaysAcrossSessions_WithoutSecondEffect()
    {
        using var harness = new ControllerHarness();
        var channel = harness.Driver.AddChannel("Reconnect target");
        var handle = await harness.HandleForAsync(channel, "session-a");
        var operationId = Guid.NewGuid().ToString();
        var arguments = new JsonObject
        {
            ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["value"] = 0.25
        };
        var first = await harness.SendAsync("mixer", (JsonObject)arguments.DeepClone(),
            operationId: operationId, session: "session-a");
        Assert.Equal(ResultStatus.Ok, first.Status);
        Assert.Equal(1, harness.Driver.WriteCount("mixer.set"));

        var replay = await harness.SendAsync("mixer", (JsonObject)arguments.DeepClone(),
            operationId: operationId, session: "session-b");

        Assert.Equal(ResultStatus.Ok, replay.Status);
        Assert.Equal(ExecutionState.Applied, replay.ExecutionState);
        Assert.True(replay.Data!["replayed_from_journal"]!.GetValue<bool>());
        Assert.Equal(operationId, replay.OperationId);
        Assert.Equal(1, harness.Driver.WriteCount("mixer.set"));
        var entry = harness.Journal.Get("session-b", operationId)!;
        Assert.Equal(ExecutionJournal.OwnerHash("session-a"), entry.OwnerHash);
        Assert.Equal(JournalState.Completed, entry.State);

        arguments["value"] = 0.75;
        var conflict = await harness.SendAsync("mixer", (JsonObject)arguments.DeepClone(),
            operationId: operationId, session: "session-b");
        Assert.Equal(ErrorCodes.IdempotencyConflict, conflict.Error!.Code);
        Assert.Equal(1, harness.Driver.WriteCount("mixer.set"));
    }

    [Fact]
    public async Task UnknownHostWrite_StaysUnknownAcrossSessions_AndIsNeverExecutedAgain()
    {
        using var harness = new ControllerHarness();
        var operationId = Guid.NewGuid().ToString();
        var arguments = new JsonObject { ["action"] = "play" };
        harness.Driver.LoseReplyAfterApply = true;
        var first = await harness.SendAsync("transport", (JsonObject)arguments.DeepClone(),
            operationId: operationId, session: "session-a");
        Assert.Equal(ExecutionState.Unknown, first.ExecutionState);
        Assert.Equal(1, harness.Driver.WriteCount("transport.set"));

        var retry = await harness.SendAsync("transport", (JsonObject)arguments.DeepClone(),
            operationId: operationId, session: "session-b");

        Assert.Equal(ResultStatus.Unverified, retry.Status);
        Assert.Equal(ExecutionState.Unknown, retry.ExecutionState);
        Assert.Equal(ErrorCodes.OutcomeUnknown, retry.Error!.Code);
        Assert.Equal(1, harness.Driver.WriteCount("transport.set"));
        var entry = harness.Journal.Get("session-b", operationId)!;
        Assert.Equal(ExecutionJournal.OwnerHash("session-a"), entry.OwnerHash);
        Assert.Equal(JournalState.Unknown, entry.State);
    }

    [Fact]
    public async Task CompletedDocumentWrite_ReplaysAcrossSessions_AndConflictsOnDifferentArguments()
    {
        using var harness = new ControllerHarness();
        var operationId = Guid.NewGuid().ToString();
        var arguments = new JsonObject { ["action"] = "create_document", ["name"] = "Reconnect document" };
        var first = await harness.SendAsync("midi.compose", (JsonObject)arguments.DeepClone(),
            operationId: operationId, session: "session-a");
        Assert.Equal(ResultStatus.Ok, first.Status);
        Assert.Equal(1, harness.Compositions.Execute("list_documents", new JsonObject(), "session-a")["count"]!.GetValue<int>());

        var replay = await harness.SendAsync("midi.compose", (JsonObject)arguments.DeepClone(),
            operationId: operationId, session: "session-b");

        Assert.Equal(ResultStatus.Ok, replay.Status);
        Assert.Equal(ExecutionState.Applied, replay.ExecutionState);
        Assert.True(replay.Data!["replayed_from_journal"]!.GetValue<bool>());
        Assert.Equal(1, harness.Compositions.Execute("list_documents", new JsonObject(), "session-a")["count"]!.GetValue<int>());
        Assert.Equal(0, harness.Compositions.Execute("list_documents", new JsonObject(), "session-b")["count"]!.GetValue<int>());
        Assert.Equal(ExecutionJournal.OwnerHash("session-a"), harness.Journal.Get(operationId)!.OwnerHash);

        arguments["name"] = "Different document";
        var conflict = await harness.SendAsync("midi.compose", (JsonObject)arguments.DeepClone(),
            operationId: operationId, session: "session-b");
        Assert.Equal(ErrorCodes.IdempotencyConflict, conflict.Error!.Code);
        Assert.Equal(0, harness.Compositions.Execute("list_documents", new JsonObject(), "session-b")["count"]!.GetValue<int>());
    }

    [Fact]
    public async Task AnotherSessionsAwaitingApproval_IsInProgressAndNotExecuted()
    {
        using var harness = new ControllerHarness();
        var channel = harness.Driver.AddChannel("Delete me");
        harness.Driver.Select(channel);
        var arguments = new JsonObject { ["action"] = "delete", ["target_scope"] = "selected" };
        var proposal = await harness.SendAsync("track", (JsonObject)arguments.DeepClone(), session: "session-a");
        Assert.Equal(ResultStatus.RequiresConfirmation, proposal.Status);
        var operationId = proposal.OperationId!;
        Assert.Empty(harness.Driver.Writes);

        var otherSession = await harness.SendAsync("track", (JsonObject)arguments.DeepClone(),
            operationId: operationId, session: "session-b");

        Assert.Equal(ResultStatus.Error, otherSession.Status);
        Assert.Equal(ErrorCodes.Busy, otherSession.Error!.Code);
        Assert.Equal(ExecutionState.NotStarted, otherSession.ExecutionState);
        Assert.Empty(harness.Driver.Writes);
        Assert.Contains(harness.Driver.Channels, item => item.UniqueId == channel.UniqueId);
        var entry = harness.Journal.Get("session-b", operationId)!;
        Assert.Equal(JournalState.AwaitingConfirmation, entry.State);
        Assert.Equal(ExecutionJournal.OwnerHash("session-a"), entry.OwnerHash);
    }

    [Fact]
    public async Task AnotherSessionsPreparedOperation_IsInProgressAndNotExecuted()
    {
        using var harness = new ControllerHarness();
        var operationId = Guid.NewGuid().ToString();
        var arguments = new JsonObject { ["action"] = "play" };
        var requestHash = CanonicalJson.Hash("request", new JsonObject
        {
            ["operation"] = "transport.play", ["arguments"] = arguments.DeepClone()
        });
        harness.Journal.Begin("session-a", operationId, "prepared-plan", "transport.play", null, false, requestHash);

        var otherSession = await harness.SendAsync("transport", (JsonObject)arguments.DeepClone(),
            operationId: operationId, session: "session-b");

        Assert.Equal(ResultStatus.Error, otherSession.Status);
        Assert.Equal(ErrorCodes.Busy, otherSession.Error!.Code);
        Assert.Equal(ExecutionState.NotStarted, otherSession.ExecutionState);
        Assert.Empty(harness.Driver.Writes);
        var entry = harness.Journal.Get(otherSession.OperationId ?? operationId)!;
        Assert.Equal(JournalState.Prepared, entry.State);
        Assert.Equal(ExecutionJournal.OwnerHash("session-a"), entry.OwnerHash);
    }

    [Fact]
    public void LegacyOwnerScopedJournal_MigratesToDurableOperationKey()
    {
        var root = Path.Combine(Path.GetTempPath(), "cbmcp-reconnect-legacy-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var completedId = Guid.NewGuid().ToString();
            var completedOwner = ExecutionJournal.OwnerHash("legacy-session");
            var now = DateTimeOffset.UtcNow;
            var completed = new JournalEntry(ExecutionJournal.SchemaVersion, completedId, completedOwner,
                "legacy-plan", "mixer.set", JournalState.Completed, now, now,
                ResultStatus: nameof(ResultStatus.Ok), ExecutionState: ExecutionState.Applied);
            var legacyCompleted = LegacyPath(root, completedOwner, completedId);
            File.WriteAllText(legacyCompleted, JsonSerializer.Serialize(completed, PipeProtocol.JsonOptions));

            var unknownId = Guid.NewGuid().ToString();
            var unknownOwner = ExecutionJournal.OwnerHash("legacy-dispatch-session");
            var dispatching = new JournalEntry(ExecutionJournal.SchemaVersion, unknownId, unknownOwner,
                "legacy-unknown-plan", "mixer.set", JournalState.Dispatching, now, now);
            var legacyDispatching = LegacyPath(root, unknownOwner, unknownId);
            File.WriteAllText(legacyDispatching, JsonSerializer.Serialize(dispatching, PipeProtocol.JsonOptions));

            var journal = new ExecutionJournal(root);
            var replay = journal.Begin("fresh-session", completedId, "legacy-plan", "mixer.set", null, false);
            Assert.Equal(JournalBeginKind.ReplayCompleted, replay.Kind);
            Assert.Equal(completedOwner, replay.Entry.OwnerHash);
            Assert.Equal(ExecutionState.Applied, replay.Entry.ExecutionState);
            Assert.NotNull(journal.Get("fresh-session", completedId));
            Assert.False(File.Exists(legacyCompleted));

            var unknown = journal.Begin("another-session", unknownId, "legacy-unknown-plan", "mixer.set", null, false);
            Assert.Equal(JournalBeginKind.OutcomeUnknown, unknown.Kind);
            Assert.Equal(JournalState.Unknown, unknown.Entry.State);
            Assert.Equal(unknownOwner, unknown.Entry.OwnerHash);
            Assert.False(File.Exists(legacyDispatching));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static string LegacyPath(string root, string ownerHash, string operationId)
    {
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ownerHash + "\n" + operationId)))
            .ToLowerInvariant()[..40] + ".json";
        return Path.Combine(root, name);
    }

}
