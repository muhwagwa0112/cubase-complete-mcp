using System.Text.Json;
using System.Text.Json.Nodes;
using CubaseCompleteMcp.Core;
using CubaseCompleteMcp.Tests.Fakes;

namespace CubaseCompleteMcp.Tests;

public sealed class G03VerificationBatchTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(250)]
    [InlineData(1000)]
    public async Task VER01_DelayedTransportCallback_DispatchOnceOkOnlyAfterFreshObservation(int delayMs)
    {
        // The deadline leaves 4 s beyond the callback delay: on a loaded CI runner a 1 s callback plus scheduling
        // overran the shared fast deadline. The no-callback deadline is VER02's subject, not this test's.
        var timings = ControllerHarness.FastTimings with
        {
            TransportAndMixer = new ObservationTimings(TimeSpan.FromMilliseconds(delayMs + 4000), TimeSpan.FromMilliseconds(20))
        };
        using var harness = new ControllerHarness(timings: timings);
        harness.Driver.CallbackDelay = TimeSpan.FromMilliseconds(delayMs);
        var response = await harness.SendAsync("transport", new JsonObject { ["action"] = "play" });
        Assert.Equal(ResultStatus.Ok, response.Status);
        Assert.Equal(ExecutionState.Applied, response.ExecutionState);
        Assert.Equal(1, harness.Driver.WriteCount("transport.set"));
        var verification = response.Data!["verification"]!;
        Assert.True(verification["observed"]!["state_revision"]!.GetValue<long>() > verification["observed"]!["dispatch_revision"]!.GetValue<long>());
    }

    [Fact]
    public async Task VER02_NoCallback_UnverifiedWithinDeadlineAndNoRepeatedWrite()
    {
        using var harness = new ControllerHarness();
        harness.Driver.CallbackDelay = null;
        var started = DateTime.UtcNow;
        var response = await harness.SendAsync("transport", new JsonObject { ["action"] = "play" });
        Assert.Equal(ResultStatus.Unverified, response.Status);
        Assert.Equal(ErrorCodes.PostconditionTimeout, response.Error!.Code);
        Assert.Equal(1, harness.Driver.WriteCount("transport.set"));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4));

        var channel = harness.Driver.AddChannel("X");
        var handle = await harness.HandleForAsync(channel);
        var parameter = await harness.SendAsync("mixer", new JsonObject { ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["value"] = 0.9 });
        Assert.Equal(ResultStatus.Unverified, parameter.Status);
        Assert.Equal(1, harness.Driver.WriteCount("mixer.set"));
    }

    [Fact]
    public async Task VER03_MixerVerificationReadsTheWrittenTarget()
    {
        using var harness = new ControllerHarness();
        var a = harness.Driver.AddChannel("A");
        var b = harness.Driver.AddChannel("B");
        harness.Driver.Select(a);
        var handleB = await harness.HandleForAsync(b);
        var response = await harness.SendAsync("mixer", new JsonObject { ["action"] = "set", ["target_handle"] = handleB, ["parameter"] = "volume", ["value"] = 0.7 });
        Assert.Equal(ResultStatus.Ok, response.Status);
        var reads = harness.Driver.Reads.Where(read => read == "mixer.get").Count();
        Assert.True(reads >= 1);
        Assert.Equal(b.UniqueId, response.Data!["verification"]!["observed"]!["target"]!["unique_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task VER04_FreshNoOp_IsOkWithoutMutation()
    {
        using var harness = new ControllerHarness();
        var channel = harness.Driver.AddChannel("A");
        var handle = await harness.HandleForAsync(channel);
        var response = await harness.SendAsync("mixer", new JsonObject { ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["value"] = 0.5 });
        Assert.Equal(ResultStatus.Ok, response.Status);
        Assert.Equal(ExecutionState.NotApplied, response.ExecutionState);
        Assert.False(response.Data!["mutation_sent"]!.GetValue<bool>());
        var transport = await harness.SendAsync("transport", new JsonObject { ["action"] = "cycle", ["enabled"] = false });
        Assert.Equal(ResultStatus.Ok, transport.Status);
        Assert.Equal(ExecutionState.NotApplied, transport.ExecutionState);
    }

    [Fact]
    public async Task VER05_RecordStateUnknown_IsRefused_ExplicitStopPulsesAtMostOnce()
    {
        using var harness = new ControllerHarness();
        harness.Driver.Reconnect(); // new epoch: nothing reported yet
        var args = new JsonObject { ["action"] = "record_stop" };
        var proposal = await harness.SendAsync("transport", (JsonObject)args.DeepClone());
        Assert.Equal(ResultStatus.RequiresConfirmation, proposal.Status);
        var refused = await harness.SendAsync("transport", (JsonObject)args.DeepClone(), proposal.Data!["confirmation_id"]!.GetValue<string>());
        Assert.Equal(ErrorCodes.StateUnknown, refused.Error!.Code);
        Assert.Equal(ExecutionState.NotStarted, refused.ExecutionState);

        harness.Driver.HostChange("recording", true);
        var stop = await harness.ConfirmAndCommitAsync("transport", new JsonObject { ["action"] = "record_stop" });
        Assert.Equal(ResultStatus.Ok, stop.Status);
        Assert.False(harness.Driver.State["recording"]!.GetValue<bool>());
        Assert.Equal(2, harness.Driver.WriteCount("transport.set")); // one refused before dispatch, one pulse
    }

    [Fact]
    public async Task VER06_TempoToleranceAndTimeFormat()
    {
        using var harness = new ControllerHarness();
        var tempo = await harness.SendAsync("transport", new JsonObject { ["action"] = "tempo", ["bpm"] = 128.004 });
        Assert.Equal(ResultStatus.Ok, tempo.Status);
        Assert.Equal("abs(bpm) <= 0.01", tempo.Data!["verification"]!["tolerance"]!.GetValue<string>());
        var ambiguous = await harness.SendAsync("transport", new JsonObject { ["action"] = "position", ["value"] = 12.5 });
        Assert.Equal(ErrorCodes.InvalidArgument, ambiguous.Error!.Code);
        var wrongFormat = await harness.SendAsync("transport", new JsonObject { ["action"] = "position", ["position_text"] = "0:00:05.000", ["time_format"] = "Seconds" });
        Assert.Equal(ErrorCodes.UnsupportedTimeFormat, wrongFormat.Error!.Code);
        var position = await harness.SendAsync("transport", new JsonObject { ["action"] = "position", ["position_text"] = "005.001.01.000", ["time_format"] = "Bars+Beats" });
        Assert.Equal(ResultStatus.Ok, position.Status);
        Assert.Equal(PostconditionVerifier.CanonicalTimeText("5.1.1.0"), PostconditionVerifier.CanonicalTimeText("005.001.01.000"));
    }

    [Fact]
    public async Task VER06_LocatorAlreadyAtTargetInHostSpellingIsVerifiedWithoutACallback()
    {
        // Live on Cubase 15.0.10 (LIVE-07): the left locator read "1. 1. 1.  0", "1.1.1.0" was sent, Cubase reported
        // no change, and the broker timed out waiting for a callback newer than the dispatch.
        using var harness = new ControllerHarness();
        harness.Driver.HostChange("leftLocator", "1. 1. 1.  0");
        var left = await harness.SendAsync("transport", new JsonObject { ["action"] = "left_locator", ["position_text"] = "1.1.1.0", ["time_format"] = "Bars+Beats" });
        Assert.Equal(ResultStatus.Ok, left.Status);
        Assert.Equal(1, harness.Driver.WriteCount("transport.set"));
        Assert.Equal("1. 1. 1.  0", harness.Driver.State["leftLocator"]!.GetValue<string>());
        Assert.Equal(1, left.Data!["verification"]!["reads"]!.GetValue<int>());

        // A time that had to move still needs a newer host callback.
        harness.Driver.CallbackDelay = null;
        var right = await harness.SendAsync("transport", new JsonObject { ["action"] = "right_locator", ["position_text"] = "3.1.1.0", ["time_format"] = "Bars+Beats" });
        Assert.Equal(ResultStatus.Unverified, right.Status);
        Assert.Equal(ErrorCodes.PostconditionTimeout, right.Error!.Code);
        Assert.Equal(2, harness.Driver.WriteCount("transport.set"));
    }

    [Fact]
    public void MidiChannelValuesAreAcceptedWithinHalfASevenBitStep()
    {
        // Live on Cubase 15: pan 0.2 on a MIDI track reads back as 25/127.
        Assert.True(PostconditionVerifier.WithinMidiController(25.0 / 127, 0.2));
        Assert.True(PostconditionVerifier.WithinMidiController(102.0 / 127, 0.8));
        Assert.False(PostconditionVerifier.WithinMidiController(26.0 / 127, 0.2));
        Assert.False(PostconditionVerifier.WithinNormalized(25.0 / 127, 0.2));
    }

    private static JsonObject Op(string id, string operation, JsonObject arguments, params string[]? dependsOn)
    {
        var item = new JsonObject { ["id"] = id, ["operation"] = operation, ["arguments"] = arguments };
        if (dependsOn is not null) item["depends_on"] = new JsonArray(dependsOn.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
        return item;
    }

    [Theory]
    [InlineData("""{"operations":[]}""")]
    [InlineData("""{"operations":[{"operation":"batch","arguments":{}}]}""")]
    [InlineData("""{"operations":[{"id":"a","operation":"transport","arguments":{"action":"play"}},{"id":"a","operation":"transport","arguments":{"action":"stop"}}]}""")]
    [InlineData("""{"operations":[{"id":"a","operation":"transport","arguments":{"action":"play"},"depends_on":["b"]},{"id":"b","operation":"transport","arguments":{"action":"stop"}}]}""")]
    [InlineData("""{"operations":[{"operation":"nope","arguments":{}}]}""")]
    [InlineData("""{"operations":[{"operation":"transport","arguments":{"action":"play"}}],"timeout_ms":999999}""")]
    public async Task BAT02_InvalidBatches_AreRefusedWithZeroMutation(string json)
    {
        using var harness = new ControllerHarness();
        var response = await harness.SendAsync("batch", JsonNode.Parse(json)!.AsObject());
        Assert.NotEqual(ResultStatus.Ok, response.Status);
        Assert.Equal(ExecutionState.NotStarted, response.ExecutionState);
        Assert.Empty(harness.Driver.Writes);
        var big = new JsonArray(Enumerable.Range(0, 33).Select(i => (JsonNode?)new JsonObject { ["operation"] = "transport", ["arguments"] = new JsonObject { ["action"] = "get" } }).ToArray());
        Assert.Throws<PlanException>(() => BatchPlanner.Plan(new JsonObject { ["operations"] = big }));
    }

    [Fact]
    public async Task BAT03_AppliedButUnverifiedChild_StopsByDefault()
    {
        using var harness = new ControllerHarness();
        var a = harness.Driver.AddChannel("A");
        var handle = await harness.HandleForAsync(a);
        harness.Driver.Override = (operation, args) => operation == "mixer.set" && args["display_value"] is not null
            ? new CubaseCompleteMcp.Broker.DriverReply(true, new JsonObject
            {
                ["mutation_sent"] = true, ["before"] = 0.5, ["after"] = 0.6, ["requested_display_value"] = "-3 dB", ["parameter_tag"] = 0
            }, null, false, 5, true, harness.Driver.Epoch)
            : null;
        var response = await harness.SendAsync("batch", new JsonObject
        {
            ["operations"] = new JsonArray(
                Op("disp", "mixer", new JsonObject { ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["display_value"] = "-3 dB" }, null),
                Op("next", "transport", new JsonObject { ["action"] = "tempo", ["bpm"] = 90 }, []))
        });
        Assert.Equal(ResultStatus.Unverified, response.Status);
        Assert.Equal("unverified_predecessor", response.Data!["stop_reason"]!.GetValue<string>());
        Assert.Equal(0, harness.Driver.WriteCount("transport.set")); // even an independent child does not run by default
        Assert.Equal(1, response.Data["not_started_count"]!.GetValue<int>());
    }

    [Fact]
    public async Task BAT04_ContinueOnUnverified_OnlyRunsIndependentChildren()
    {
        using var harness = new ControllerHarness();
        var a = harness.Driver.AddChannel("A");
        var b = harness.Driver.AddChannel("B");
        var handleA = await harness.HandleForAsync(a);
        var handleB = await harness.HandleForAsync(b);
        // A display_value write that the host formats differently is applied but not verifiable.
        harness.Driver.Override = (operation, args) => operation == "mixer.set" && args["display_value"] is not null
            ? new CubaseCompleteMcp.Broker.DriverReply(true, new JsonObject
            {
                ["mutation_sent"] = true, ["before"] = 0.5, ["after"] = 0.6, ["requested_display_value"] = "-3 dB", ["parameter_tag"] = 0,
                ["target"] = new JsonObject { ["unique_id"] = a.UniqueId }
            }, null, false, 5, true, harness.Driver.Epoch)
            : null;
        var response = await harness.SendAsync("batch", new JsonObject
        {
            ["continue_on_unverified"] = true,
            ["operations"] = new JsonArray(
                Op("disp", "mixer", new JsonObject { ["action"] = "set", ["target_handle"] = handleA, ["parameter"] = "volume", ["display_value"] = "-3 dB" }, null),
                Op("dependent", "mixer", new JsonObject { ["action"] = "set", ["target_handle"] = handleA, ["parameter"] = "pan", ["value"] = 0.2 }, null),
                Op("independent", "mixer", new JsonObject { ["action"] = "set", ["target_handle"] = handleB, ["parameter"] = "pan", ["value"] = 0.3 }))
        });
        Assert.Equal(ResultStatus.Unverified, response.Status);
        Assert.Equal(0.5, a.Parameters["pan"], 6); // dependent child never ran
        Assert.Equal(0.3, b.Parameters["pan"], 6); // independent child ran
        Assert.Contains(response.Data!["responses"]!.AsArray(), node => node!["skipped"]?.GetValue<string>() == "dependency_not_verified");
    }

    [Fact]
    public async Task BAT05_UnknownChild_AlwaysStopsEvenWithContinue()
    {
        using var harness = new ControllerHarness();
        harness.Driver.LoseReplyAfterApply = true;
        var response = await harness.SendAsync("batch", new JsonObject
        {
            ["continue_on_unverified"] = true,
            ["operations"] = new JsonArray(Op("play", "transport", new JsonObject { ["action"] = "play" }, null),
                Op("other", "transport", new JsonObject { ["action"] = "tempo", ["bpm"] = 100 }))
        });
        Assert.Equal("outcome_unknown", response.Data!["outcome"]!.GetValue<string>());
        Assert.Equal("outcome_unknown", response.Data["stop_reason"]!.GetValue<string>());
        Assert.Equal(1, harness.Driver.WriteCount("transport.set"));
    }

    [Fact]
    public async Task BAT06_FailureAfterAppliedPrefix_IsErrorPartiallyAppliedWithExactCounts()
    {
        using var harness = new ControllerHarness();
        var a = harness.Driver.AddChannel("A");
        var handle = await harness.HandleForAsync(a);
        var response = await harness.SendAsync("batch", new JsonObject
        {
            ["operations"] = new JsonArray(
                Op("v", "mixer", new JsonObject { ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["value"] = 0.1 }, null),
                Op("bad", "transport", new JsonObject { ["action"] = "position", ["position_text"] = "1", ["time_format"] = "Samples" }, null),
                Op("never", "transport", new JsonObject { ["action"] = "play" }, null))
        });
        Assert.Equal(ResultStatus.Error, response.Status);
        Assert.Equal("partially_applied", response.Data!["outcome"]!.GetValue<string>());
        Assert.Equal(3, response.Data["requested_count"]!.GetValue<int>());
        Assert.Equal(2, response.Data["dispatched_count"]!.GetValue<int>());
        Assert.Equal(1, response.Data["verified_count"]!.GetValue<int>());
        Assert.Equal(1, response.Data["failed_count"]!.GetValue<int>());
        Assert.Equal(1, response.Data["not_started_count"]!.GetValue<int>());
        Assert.Equal(1, response.Data["stopped_after_index"]!.GetValue<int>());
    }

    [Fact]
    public async Task BAT07_ResubmittingAFinishedBatch_NeverReappliesThePrefix_UnknownBlocksResume()
    {
        using var harness = new ControllerHarness();
        var a = harness.Driver.AddChannel("A");
        var handle = await harness.HandleForAsync(a);
        var id = Guid.NewGuid().ToString();
        JsonObject Batch() => new()
        {
            ["operations"] = new JsonArray(
                Op("v", "mixer", new JsonObject { ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["value"] = 0.1 }, null),
                Op("bad", "transport", new JsonObject { ["action"] = "position", ["position_text"] = "1", ["time_format"] = "Samples" }, null))
        };
        await harness.SendAsync("batch", Batch(), operationId: id);
        var writes = harness.Driver.Writes.Count;
        var again = await harness.SendAsync("batch", Batch(), operationId: id);
        Assert.True(again.Data!["replayed_from_journal"]!.GetValue<bool>());
        Assert.Equal(writes, harness.Driver.Writes.Count);
        var resume = await harness.SendAsync("batch", new JsonObject { ["resume_operation_id"] = id });
        Assert.Equal(ResultStatus.Ok, resume.Status);
        Assert.False(resume.Data!["resume_supported"]!.GetValue<bool>());
        Assert.Contains("v", resume.Data["completed_children"]!.ToJsonString(), StringComparison.Ordinal);

        harness.Driver.LoseReplyAfterApply = true;
        var unknownId = Guid.NewGuid().ToString();
        await harness.SendAsync("batch", new JsonObject
        {
            ["operations"] = new JsonArray(Op("p", "transport", new JsonObject { ["action"] = "play" }, null), Op("q", "transport", new JsonObject { ["action"] = "tempo", ["bpm"] = 99 }, null))
        }, operationId: unknownId);
        var blocked = await harness.SendAsync("batch", new JsonObject { ["resume_operation_id"] = unknownId });
        Assert.NotEmpty(blocked.Data!["blocked_by_unknown_children"]!.AsArray());
        Assert.Empty(blocked.Data["next_operations"]!.AsArray());
        Assert.Contains(blocked.Data["blocked_children"]!.AsArray(),
            item => item!["id"]!.GetValue<string>() == "p" && item["reason"]!.GetValue<string>() == "OUTCOME_UNKNOWN");
        Assert.Contains(blocked.Data["blocked_children"]!.AsArray(), item =>
            item!["id"]!.GetValue<string>() == "q" && item["reason"]!.GetValue<string>() == "PARENT_STATE_UNKNOWN");
        Assert.Empty(blocked.Data["retry_candidates"]!.AsArray());
    }

    [Fact]
    public async Task BAT09_ApprovedChildPreconditionChangeMidBatch_IsRefusedBeforeDispatch()
    {
        using var harness = new ControllerHarness();
        const string pluginUid = "946051208E29496E804F64A825C8A047";
        harness.Driver.DriverPluginCatalog =
        [
            new JsonObject { ["uid"] = pluginUid, ["name"] = "StudioEQ", ["vendor"] = "Steinberg" }
        ];
        var channel = harness.Driver.AddChannel("Bus");
        harness.Driver.Select(channel);
        var handle = await harness.HandleForAsync(channel);
        harness.Driver.SlotUid = "slot-before-batch";
        var request = new JsonObject
        {
            ["operations"] = new JsonArray(
                Op("vol", "mixer", new JsonObject
                {
                    ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["value"] = 0.2
                }),
                Op("assign", "plugin", new JsonObject
                {
                    ["action"] = "assign", ["target_scope"] = "selected", ["object_id"] = 7, ["plugin_uid"] = pluginUid
                }))
        };
        var proposal = await harness.SendAsync("batch", (JsonObject)request.DeepClone());
        Assert.Equal(ResultStatus.RequiresConfirmation, proposal.Status);
        Assert.Empty(harness.Driver.Writes);
        harness.Driver.BeforeWrite = (operation, _) =>
        {
            if (operation == "mixer.set") harness.Driver.SlotUid = "slot-during-batch";
        };

        var commit = await harness.SendAsync("batch", (JsonObject)request.DeepClone(),
            proposal.Data!["confirmation_id"]!.GetValue<string>());

        Assert.Equal(ResultStatus.Error, commit.Status);
        Assert.Equal(ErrorCodes.TargetChanged, commit.Error!.Code);
        Assert.Equal(ExecutionState.PartiallyApplied, commit.ExecutionState);
        Assert.Equal("partially_applied", commit.Data!["outcome"]!.GetValue<string>());
        Assert.Equal("context_changed", commit.Data["stop_reason"]!.GetValue<string>());
        Assert.Equal(1, harness.Driver.WriteCount("mixer.set"));
        Assert.Equal(0, harness.Driver.WriteCount("plugin.set"));
        Assert.Equal("slot-during-batch", harness.Driver.SlotUid);
        var child = commit.Data["responses"]!.AsArray().Last()!.AsObject();
        Assert.Equal("assign", child["id"]!.GetValue<string>());
        Assert.Equal(ErrorCodes.TargetChanged, child["response"]!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task BAT10_RiskEscalationMidBatch_IsRefusedBeforeDispatch()
    {
        using var harness = new ControllerHarness();
        var channel = harness.Driver.AddChannel("Risk");
        var handle = await harness.HandleForAsync(channel);
        harness.Driver.BeforeWrite = (operation, _) =>
        {
            if (operation == "mixer.set") harness.Driver.HostChange("recording", true);
        };
        var request = new JsonObject
        {
            ["operations"] = new JsonArray(
                Op("vol", "mixer", new JsonObject
                {
                    ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["value"] = 0.2
                }),
                Op("stop", "transport", new JsonObject { ["action"] = "stop" }))
        };

        var response = await harness.SendAsync("batch", request);

        Assert.Equal(ResultStatus.Error, response.Status);
        Assert.Equal(ErrorCodes.TargetChanged, response.Error!.Code);
        Assert.Equal(ExecutionState.PartiallyApplied, response.ExecutionState);
        Assert.Equal("partially_applied", response.Data!["outcome"]!.GetValue<string>());
        Assert.Equal("context_changed", response.Data["stop_reason"]!.GetValue<string>());
        Assert.Equal(1, harness.Driver.WriteCount("mixer.set"));
        Assert.Equal(0, harness.Driver.WriteCount("transport.set"));
        Assert.True(harness.Driver.State["recording"]!.GetValue<bool>());
        var child = response.Data["responses"]!.AsArray().Last()!.AsObject();
        Assert.Equal("stop", child["id"]!.GetValue<string>());
        Assert.Equal(ErrorCodes.TargetChanged, child["response"]!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task BAT11_ResumePlan_AfterTransientFailure_IsAnExecutableRewrittenBatch()
    {
        using var harness = new ControllerHarness();
        var channelA = harness.Driver.AddChannel("A");
        var channelB = harness.Driver.AddChannel("B");
        var handleA = await harness.HandleForAsync(channelA);
        var handleB = await harness.HandleForAsync(channelB);
        var failFirstAttempt = true;
        harness.Driver.BeforeWrite = (operation, arguments) =>
        {
            if (operation == "mixer.set" && failFirstAttempt
                && arguments["target"]?["unique_id"]?.GetValue<string>() == channelB.UniqueId)
            {
                failFirstAttempt = false;
                channelB.Locked = true; // refuse B before applying it
            }
        };
        var id = Guid.NewGuid().ToString();
        var request = new JsonObject
        {
            ["operations"] = new JsonArray(
                Op("a", "mixer", new JsonObject
                {
                    ["action"] = "set", ["target_handle"] = handleA, ["parameter"] = "volume", ["value"] = 0.1
                }, []),
                Op("b", "mixer", new JsonObject
                {
                    ["action"] = "set", ["target_handle"] = handleB, ["parameter"] = "volume", ["value"] = 0.2
                }, ["a"]),
                Op("c", "mixer", new JsonObject
                {
                    ["action"] = "set", ["target_handle"] = handleB, ["parameter"] = "pan", ["value"] = 0.3
                }, ["b"]))
        };

        var first = await harness.SendAsync("batch", request, operationId: id);
        Assert.Equal(ResultStatus.Error, first.Status);
        Assert.Equal(ExecutionState.PartiallyApplied, first.ExecutionState);
        Assert.Equal(2, harness.Driver.WriteCount("mixer.set")); // A applied; B was refused before mutation
        Assert.Equal(0.1, channelA.Parameters["volume"], 6);

        var resume = await harness.SendAsync("batch", new JsonObject { ["resume_operation_id"] = id });
        Assert.Equal(ResultStatus.Ok, resume.Status);
        var next = resume.Data!["next_operations"]!.AsArray();
        Assert.Equal(2, next.Count);
        Assert.Equal("b", next[0]!["id"]!.GetValue<string>());
        Assert.Equal("mixer", next[0]!["operation"]!.GetValue<string>());
        Assert.Empty(next[0]!["depends_on"]!.AsArray());
        Assert.Equal("c", next[1]!["id"]!.GetValue<string>());
        Assert.Equal(new[] { "b" }, next[1]!["depends_on"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray());
        Assert.DoesNotContain("\"a\"", next.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(next.ToJsonString(), resume.Data["remaining_children"]!.ToJsonString());
        Assert.Equal(new[] { "a" }, resume.Data["completed_children"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray());
        Assert.Empty(resume.Data["blocked_children"]!.AsArray());
        Assert.Empty(resume.Data["retry_candidates"]!.AsArray());
        Assert.Contains("new batch", resume.Data["instructions"]!.GetValue<string>());

        channelB.Locked = false;
        var resumed = await harness.SendAsync("batch", new JsonObject
        {
            ["operations"] = resume.Data["next_operations"]!.DeepClone()
        });
        Assert.Equal(ResultStatus.Ok, resumed.Status);
        Assert.Equal(ExecutionState.Applied, resumed.ExecutionState);
        Assert.Equal(0.2, channelB.Parameters["volume"], 6);
        Assert.Equal(0.3, channelB.Parameters["pan"], 6);
        Assert.Equal(new[] { "b", "c" }, resumed.Data!["responses"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task BAT12_ResumePlan_BlocksKnownAppliedUnverifiedChild_AndItsDependent()
    {
        using var harness = new ControllerHarness();
        var channel = harness.Driver.AddChannel("Applied");
        var handle = await harness.HandleForAsync(channel);
        harness.Driver.Override = (operation, arguments) => operation == "mixer.set" && arguments["display_value"] is not null
            ? new CubaseCompleteMcp.Broker.DriverReply(true, new JsonObject
            {
                ["mutation_sent"] = true, ["before"] = 0.5, ["after"] = 0.6,
                ["requested_display_value"] = "-3 dB", ["parameter_tag"] = 0
            }, null, false, 5, true, harness.Driver.Epoch)
            : null;
        var id = Guid.NewGuid().ToString();
        var response = await harness.SendAsync("batch", new JsonObject
        {
            ["operations"] = new JsonArray(
                Op("unverified", "mixer", new JsonObject
                {
                    ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["display_value"] = "-3 dB"
                }, []),
                Op("dependent", "mixer", new JsonObject
                {
                    ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "pan", ["value"] = 0.2
                }, ["unverified"]))
        }, operationId: id);
        Assert.Equal(ResultStatus.Unverified, response.Status);
        Assert.Equal(ExecutionState.Applied, response.ExecutionState);

        var resume = await harness.SendAsync("batch", new JsonObject { ["resume_operation_id"] = id });
        Assert.Empty(resume.Data!["next_operations"]!.AsArray());
        Assert.Contains(resume.Data["blocked_children"]!.AsArray(), item =>
            item!["id"]!.GetValue<string>() == "unverified"
            && item["reason"]!.GetValue<string>() == "APPLIED_NOT_VERIFIED");
        Assert.Contains(resume.Data["retry_candidates"]!.AsArray(), item =>
            item!["id"]!.GetValue<string>() == "dependent"
            && item["unresolved_dependencies"]!.AsArray().Any(dep => dep!.GetValue<string>() == "unverified"));
        Assert.Contains("not retryable", resume.Data["instructions"]!.GetValue<string>());
    }

    [Fact]
    public async Task BAT13_ResumePlan_RefusesLegacyPersistedPlanWithoutDependencyMetadata()
    {
        using var harness = new ControllerHarness();
        var id = Guid.NewGuid().ToString();
        var legacyPlan = new JsonObject
        {
            ["children"] = new JsonArray(new JsonObject
            {
                ["id"] = "legacy", ["operation"] = "mixer.set",
                ["arguments"] = new JsonObject { ["action"] = "set", ["parameter"] = "volume", ["value"] = 0.1 }
                // Pre-fix journal entries omitted depends_on entirely; identity as [] would be unsafe.
            })
        };
        harness.Journal.Begin("session-a", id, "legacy-plan", "batch.run", legacyPlan, false);

        var resume = await harness.SendAsync("batch", new JsonObject { ["resume_operation_id"] = id });

        Assert.Empty(resume.Data!["next_operations"]!.AsArray());
        Assert.Empty(resume.Data["remaining_children"]!.AsArray());
        Assert.Contains(resume.Data["blocked_children"]!.AsArray(), item =>
            item!["id"]!.GetValue<string>() == "legacy"
            && item["reason"]!.GetValue<string>() == "MISSING_DEPENDENCY_METADATA_REPLAN_REQUIRED");
    }

    [Fact]
    public async Task BAT14_ResumePlan_BlocksPersistedInFlightChildAndParentDispatchingWork()
    {
        using var harness = new ControllerHarness();
        var id = Guid.NewGuid().ToString();
        var plan = new JsonObject
        {
            ["children"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = "local", ["operation"] = "midi.compose.add_track", ["operation_family"] = "midi.compose",
                    ["arguments"] = new JsonObject
                    {
                        ["action"] = "add_track", ["document_id"] = "midi-test", ["name"] = "In flight"
                    },
                    ["depends_on"] = new JsonArray()
                },
                new JsonObject
                {
                    ["id"] = "tail", ["operation"] = "transport.set", ["operation_family"] = "transport",
                    ["arguments"] = new JsonObject { ["action"] = "play" },
                    ["depends_on"] = new JsonArray()
                })
        };
        var begun = harness.Journal.Begin("session-a", id, "in-flight-plan", "batch.run", plan, false);
        var dispatching = harness.Journal.MarkDispatching(begun.Entry);
        harness.Journal.UpdateChildren(dispatching, new JsonArray(new JsonObject
        {
            ["id"] = "local", ["index"] = 0, ["operation"] = "midi.compose.add_track",
            ["effect_kind"] = "document", ["state"] = JournalState.Dispatching, ["in_flight"] = true,
            ["execution_state"] = null, ["mutation_sent"] = false, ["host_dispatched"] = false, ["response"] = null
        }));

        var resume = await harness.SendAsync("batch", new JsonObject { ["resume_operation_id"] = id });

        Assert.Equal(JournalState.Dispatching, resume.Data!["journal_state"]!.GetValue<string>());
        Assert.Empty(resume.Data["next_operations"]!.AsArray());
        Assert.Empty(resume.Data["remaining_children"]!.AsArray());
        Assert.Empty(resume.Data["retry_candidates"]!.AsArray());
        Assert.Contains(resume.Data["blocked_by_unknown_children"]!.AsArray(),
            item => item!.GetValue<string>() == "local");
        Assert.Contains(resume.Data["blocked_children"]!.AsArray(), item =>
            item!["id"]!.GetValue<string>() == "local"
            && item["reason"]!.GetValue<string>() == "OUTCOME_UNKNOWN"
            && item["in_flight"]!.GetValue<bool>());
        Assert.Contains(resume.Data["blocked_children"]!.AsArray(), item =>
            item!["id"]!.GetValue<string>() == "tail"
            && item["reason"]!.GetValue<string>() == "PARENT_STATE_DISPATCHING");
    }

    [Fact]
    public async Task BAT08_ProtocolMismatchIsRefusedBeforeDispatch_TimeoutStopsTheBatch()
    {
        using var harness = new ControllerHarness();
        var mismatch = await harness.SendAsync("batch", new JsonObject
        {
            ["operations"] = new JsonArray(Op("p", "transport", new JsonObject { ["action"] = "play" }, null))
        }, protocol: 1);
        Assert.Equal(ErrorCodes.BrokerProtocolMismatch, mismatch.Error!.Code);
        harness.Driver.ContractVersion = 1;
        var oldDriver = await harness.SendAsync("transport", new JsonObject { ["action"] = "play" });
        Assert.Equal(ErrorCodes.DriverContractMismatch, oldDriver.Error!.Code);
        harness.Driver.ContractVersion = CubaseConstants.DriverContractVersion;
        Assert.Equal(0, harness.Driver.WriteCount("transport.set"));

        harness.Driver.CallbackDelay = TimeSpan.FromMilliseconds(400);
        var timed = await harness.SendAsync("batch", new JsonObject
        {
            ["timeout_ms"] = 200,
            ["operations"] = new JsonArray(Op("p", "transport", new JsonObject { ["action"] = "play" }, null),
                Op("t", "transport", new JsonObject { ["action"] = "tempo", ["bpm"] = 99 }, null))
        });
        Assert.NotEqual(ResultStatus.Ok, timed.Status);
        Assert.Equal(1, harness.Driver.WriteCount("transport.set"));
    }

    [Fact]
    public void BatchReducer_StatusTable()
    {
        BatchChildResult Result(int index, ResultStatus status, string state, bool sent, string? code = null) =>
            new("c" + index, index, status, state, code, sent, null);
        Assert.Equal(ResultStatus.Ok, BatchOutcomeReducer.Summarize(1, [Result(0, ResultStatus.Ok, ExecutionState.Applied, true)], "completed").Status);
        var unknown = BatchOutcomeReducer.Summarize(2, [Result(0, ResultStatus.Unverified, ExecutionState.Unknown, true)], "outcome_unknown");
        Assert.Equal("outcome_unknown", unknown.Outcome);
        var failedClean = BatchOutcomeReducer.Summarize(1, [Result(0, ResultStatus.Offline, ExecutionState.NotStarted, false, ErrorCodes.DriverOffline)], "failed");
        Assert.Equal(ResultStatus.Offline, failedClean.Status);
        Assert.Equal("failed", failedClean.Outcome);
        Assert.Equal((BatchOutcomeReducer.Next.Stop, "unverified_predecessor"),
            BatchOutcomeReducer.AfterChild(Result(0, ResultStatus.Unverified, ExecutionState.Applied, true), false));
        Assert.Equal((BatchOutcomeReducer.Next.Continue, (string?)null),
            BatchOutcomeReducer.AfterChild(Result(0, ResultStatus.Unverified, ExecutionState.Applied, true), true));
        Assert.Equal((BatchOutcomeReducer.Next.Stop, "outcome_unknown"),
            BatchOutcomeReducer.AfterChild(Result(0, ResultStatus.Unverified, ExecutionState.Unknown, true), true));
    }

    [Fact]
    public async Task API01_TopStatusAndExecutionStateAreConsistent()
    {
        using var harness = new ControllerHarness();
        var channel = harness.Driver.AddChannel("A");
        harness.Driver.Select(channel);
        var handle = await harness.HandleForAsync(channel);
        var responses = new List<BrokerResponse>
        {
            await harness.SendAsync("status"),
            await harness.SendAsync("transport", new JsonObject { ["action"] = "play" }),
            await harness.SendAsync("transport", new JsonObject { ["action"] = "cycle", ["enabled"] = false }),
            await harness.SendAsync("track", new JsonObject { ["action"] = "delete", ["target_scope"] = "selected" }),
            await harness.SendAsync("mixer", new JsonObject { ["action"] = "set", ["target_handle"] = "tgt_unknown", ["parameter"] = "volume", ["value"] = 0.1 }),
            await harness.SendAsync("mixer", new JsonObject { ["action"] = "set", ["target_handle"] = handle, ["parameter"] = "volume", ["value"] = 0.9 })
        };
        harness.Driver.LoseReplyAfterApply = true;
        responses.Add(await harness.SendAsync("transport", new JsonObject { ["action"] = "stop" }));
        foreach (var response in responses)
        {
            Assert.False(string.IsNullOrEmpty(response.ExecutionState));
            switch (response.Status)
            {
                case ResultStatus.Ok:
                    Assert.Contains(response.ExecutionState, new[] { ExecutionState.Applied, ExecutionState.NotApplied, ExecutionState.NotApplicable });
                    Assert.Null(response.Error);
                    break;
                case ResultStatus.RequiresConfirmation:
                    Assert.Equal(ExecutionState.NotStarted, response.ExecutionState);
                    break;
                case ResultStatus.Unverified:
                    Assert.Contains(response.ExecutionState, new[] { ExecutionState.Applied, ExecutionState.Unknown, ExecutionState.NotApplied });
                    if (response.Error?.Code == ErrorCodes.OutcomeUnknown) Assert.False(response.Error.Retryable);
                    break;
                default:
                    Assert.NotNull(response.Error);
                    Assert.NotEqual(ExecutionState.Applied, response.ExecutionState);
                    break;
            }
        }
        Assert.Contains(responses, response => response.Error?.Code == ErrorCodes.OutcomeUnknown);
    }
}
