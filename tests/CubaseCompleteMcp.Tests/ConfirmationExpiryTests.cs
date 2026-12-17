using System.Text.Json.Nodes;
using CubaseCompleteMcp.Broker;
using CubaseCompleteMcp.Core;
using CubaseCompleteMcp.Tests.Fakes;

namespace CubaseCompleteMcp.Tests;

public sealed class ConfirmationExpiryTests
{
    [Fact]
    public void ValidateThenExpire_AtomicConsumeRejectsAndRemovesApproval()
    {
        var now = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
        var store = new ConfirmationStore(TimeSpan.FromMinutes(5), () => now);
        var arguments = new JsonObject { ["action"] = "delete", ["target_scope"] = "selected" };
        var proposal = store.Prepare("session-a", "track.delete", arguments, "Delete one track");
        Assert.True(store.Validate(proposal.ConfirmationId, "session-a", "track.delete", arguments).Ok);

        now = now.AddMinutes(5);

        Assert.False(store.TryConsume(proposal.ConfirmationId, "session-a", "track.delete", arguments));
        Assert.False(store.Validate(proposal.ConfirmationId, "session-a", "track.delete", arguments).Ok);
        Assert.False(store.TryConsume(proposal.ConfirmationId, "session-a", "track.delete", arguments));
    }

    [Fact]
    public void AtomicConsume_RejectsMismatchesWithoutSpendingTheValidApproval()
    {
        var store = new ConfirmationStore();
        var arguments = new JsonObject { ["action"] = "delete", ["target_scope"] = "selected" };
        var proposal = store.Prepare("session-a", "track.delete", arguments, "Delete one track");

        Assert.False(store.TryConsume(proposal.ConfirmationId, "session-b", "track.delete", arguments));
        Assert.False(store.TryConsume(proposal.ConfirmationId, "session-a", "project.close", arguments));
        Assert.False(store.TryConsume(proposal.ConfirmationId, "session-a", "track.delete",
            new JsonObject { ["action"] = "delete", ["target_scope"] = "selected", ["extra"] = true }));
        Assert.True(store.Validate(proposal.ConfirmationId, "session-a", "track.delete", arguments).Ok);
        Assert.True(store.TryConsume(proposal.ConfirmationId, "session-a", "track.delete", arguments));
        Assert.False(store.TryConsume(proposal.ConfirmationId, "session-a", "track.delete", arguments));
    }

    [Fact]
    public async Task AtomicConsume_ConcurrentCallers_OnlyOneWins()
    {
        var store = new ConfirmationStore();
        var arguments = new JsonObject { ["action"] = "delete", ["target_scope"] = "selected" };
        var proposal = store.Prepare("session-a", "track.delete", arguments, "Delete one track");
        using var start = new ManualResetEventSlim(false);
        var attempts = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            start.Wait();
            return store.TryConsume(proposal.ConfirmationId, "session-a", "track.delete", arguments);
        })).ToArray();

        start.Set();
        var results = await Task.WhenAll(attempts);

        Assert.Equal(1, results.Count(consumed => consumed));
        Assert.False(store.Validate(proposal.ConfirmationId, "session-a", "track.delete", arguments).Ok);
    }

    [Fact]
    public async Task ApprovalExpiringAfterInitialValidation_IsNotDispatched()
    {
        using var harness = new ControllerHarness();
        var now = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
        var confirmations = new ConfirmationStore(TimeSpan.FromMinutes(5), () => now);
        var catalogPath = Path.Combine(harness.Root, "Key Commands.xml");
        var paths = new CubasePaths(harness.Root, Path.Combine(harness.Root, "state"),
            Path.Combine(harness.Root, "backups"), harness.Root, harness.Root, harness.Root,
            harness.Root, harness.Root, harness.Root, catalogPath);
        var controller = new CubaseController(paths, confirmations, harness.Process, harness.Driver, harness.Ui,
            harness.Compositions, new BuildIdentity(CubaseConstants.PipeProtocolVersion, null, "test-sha", "broker.exe"),
            harness.Journal, harness.Targets, harness.Coordinator, harness.Plugins, ControllerHarness.FastTimings, harness.Catalog);
        var arguments = new JsonObject { ["action"] = "record_start" };
        var proposal = await controller.HandleAsync(new BrokerRequest("proposal", "transport",
            (JsonObject)arguments.DeepClone(), null, "session-a", CubaseConstants.PipeProtocolVersion), CancellationToken.None);
        Assert.Equal(ResultStatus.RequiresConfirmation, proposal.Status);
        var confirmationId = proposal.Data!["confirmation_id"]!.GetValue<string>();
        var advanced = false;
        harness.Driver.Override = (operation, _) =>
        {
            if (operation == "transport.get" && !advanced)
            {
                advanced = true;
                now = now.AddMinutes(6);
            }
            return null;
        };

        var commit = await controller.HandleAsync(new BrokerRequest("commit", "transport",
            (JsonObject)arguments.DeepClone(), confirmationId, "session-a", CubaseConstants.PipeProtocolVersion), CancellationToken.None);

        Assert.True(advanced);
        Assert.Equal(ResultStatus.Error, commit.Status);
        Assert.Equal(ErrorCodes.ConfirmationUnavailable, commit.Error!.Code);
        Assert.Equal(ExecutionState.NotStarted, commit.ExecutionState);
        Assert.Equal(0, harness.Driver.WriteCount("transport.set"));
        Assert.Null(harness.Journal.Get("session-a", proposal.OperationId!));
    }
}
