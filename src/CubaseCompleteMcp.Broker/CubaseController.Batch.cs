using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CubaseCompleteMcp.Core;

namespace CubaseCompleteMcp.Broker;

public sealed partial class CubaseController
{
    private sealed record BatchChildApproval(string PlanHash, RiskLevel Risk, JsonNode Plan);

    /// <summary>Per-child execution context inside a batch that already holds the lease and the approval.</summary>
    private sealed class BatchChildContext(string operationId, BatchChildApproval? approval, Func<bool> onFirstDispatch)
    {
        public string OperationId { get; } = operationId;
        public string? ApprovedPlanHash => approval?.PlanHash;
        public RiskLevel? ApprovedRisk => approval?.Risk;
        public JsonNode? ApprovedPlan => approval?.Plan;
        public bool Dispatched { get; private set; }

        public bool MarkDispatched()
        {
            if (!onFirstDispatch()) return false;
            Dispatched = true;
            return true;
        }
    }

    private static string ChildOperationId(string batchOperationId, string childId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(batchOperationId + "/" + childId))[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true).ToString();
    }

    private async Task<(JsonObject Json, Dictionary<string, BatchChildApproval> HostApprovals, RiskLevel Risk)> PlanBatchChildrenAsync(
        BatchPlan batch, string session, string operationId, CancellationToken cancellationToken)
    {
        var children = new JsonArray();
        var approvals = new Dictionary<string, BatchChildApproval>(StringComparer.Ordinal);
        var risk = batch.Risk;
        foreach (var child in batch.Children)
        {
            var entry = new JsonObject
            {
                ["id"] = child.Id, ["operation"] = child.Operation.Key, ["operation_family"] = child.Operation.Family,
                ["arguments"] = child.Operation.Arguments.DeepClone(),
                ["depends_on"] = new JsonArray(child.DependsOn.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray())
            };
            if (child.Operation.IsHostMutation)
            {
                HostPlan plan;
                try
                {
                    plan = await BuildPlanAsync(child.Operation, session, ChildOperationId(operationId, child.Id), cancellationToken).ConfigureAwait(false);
                }
                catch (PlanException error)
                {
                    throw new PlanException(error.Code, $"operations[{child.Index}] ({child.Id}): {error.Message}");
                }
                if (plan.Risk == RiskLevel.Confirm) risk = RiskLevel.Confirm;
                approvals[child.Id] = new BatchChildApproval(plan.Hash(child.Operation), plan.Risk, plan.ToJson(child.Operation));
                entry["risk"] = plan.Risk.ToString();
                entry["impact"] = plan.Impact;
                entry["targets"] = plan.Targets.DeepClone();
                entry["preconditions"] = plan.Preconditions.DeepClone();
            }
            else
            {
                entry["risk"] = child.Operation.Risk.ToString();
                entry["impact"] = child.Operation.Impact;
            }
            children.Add(entry);
        }
        var json = batch.ToJson();
        json["children"] = children;
        return (json, approvals, risk);
    }

    private async Task<BrokerResponse> BatchAsync(BrokerRequest request, string session, CancellationToken cancellationToken)
    {
        var arguments = request.Arguments ?? new JsonObject();
        BatchPlan batch;
        try
        {
            batch = BatchPlanner.Plan(arguments, CommandLookup);
        }
        catch (PlanException error)
        {
            return NotStarted(request, error.Code, error.Message);
        }
        var canonicalArguments = (JsonObject)arguments.DeepClone();
        foreach (var key in CanonicalJson.ControlFields) canonicalArguments.Remove(key);
        var requestHash = RequestHash("batch.run", canonicalArguments);
        var durableReplay = EarlyJournalShortCircuit(request, session, requestHash);
        if (durableReplay is not null) return durableReplay;

        ConfirmationProposal? proposal = null;
        if (!string.IsNullOrWhiteSpace(request.ConfirmationId))
        {
            var check = _confirmations.Validate(request.ConfirmationId, session, "batch.run", canonicalArguments);
            if (!check.Ok) return NotStarted(request, check.ErrorCode!, check.Message!);
            proposal = check.Proposal;
        }
        var operationId = ResolveOperationId(request, proposal);
        request = request with { OperationId = operationId };

        var outer = await PlanBatchChildrenAsync(batch, session, operationId, cancellationToken).ConfigureAwait(false);
        var outerHash = CanonicalJson.Hash("batch-plan", outer.Json);
        if (proposal is null)
        {
            if (outer.Risk == RiskLevel.Confirm)
            {
                var begin = _journal.Begin(session, operationId, outerHash, "batch.run", outer.Json,
                    true, requestHash);
                var early = JournalShortCircuit(request, begin);
                if (early is not null) return early;
                var prepared = _confirmations.Prepare(session, "batch.run", canonicalArguments,
                    $"Run a batch of {batch.Children.Count} operations including confirm-required changes. No operation runs until this whole plan is confirmed.",
                    operationId, outerHash, outer.Json);
                return new BrokerResponse(request.Id, ResultStatus.RequiresConfirmation,
                    JsonSerializer.SerializeToNode(prepared, PipeProtocol.JsonOptions), null,
                    new OperationMetadata("batch_planner", false, null, null,
                        ["No operation was run. Every child was planned; commit the same batch with confirmation_id."], _driver.Revision),
                    ExecutionState.NotStarted, operationId);
            }
        }
        else if (!string.Equals(proposal.PlanHash, outerHash, StringComparison.Ordinal))
        {
            return NotStarted(request, ErrorCodes.TargetChanged,
                "A batch target or precondition changed after approval. No operation was run and the approval was kept.");
        }

        return await _coordinator.RunExclusiveAsync("batch", async () =>
        {
            var inner = await PlanBatchChildrenAsync(batch, session, operationId, cancellationToken).ConfigureAwait(false);
            var innerHash = CanonicalJson.Hash("batch-plan", inner.Json);
            if (proposal is not null && !string.Equals(proposal.PlanHash, innerHash, StringComparison.Ordinal))
                return NotStarted(request, ErrorCodes.TargetChanged,
                    "A batch target or precondition changed while waiting for the mutation lease. No operation was run.");
            if (proposal is null && inner.Risk == RiskLevel.Confirm)
                return NotStarted(request, ErrorCodes.TargetChanged,
                    "Cubase state changed so that this batch now needs confirmation. No operation was run; request it again.");
            var begin = _journal.Begin(session, operationId, proposal?.PlanHash ?? innerHash, "batch.run",
                inner.Json, false, requestHash);
            var early = JournalShortCircuit(request, begin);
            if (early is not null) return early;
            var entry = begin.Entry;
            var approvalConsumed = proposal is null;
            var journalDispatching = false;
            bool FirstDispatch()
            {
                if (!approvalConsumed)
                {
                    if (!_confirmations.TryConsume(proposal!.ConfirmationId, session, "batch.run", canonicalArguments))
                        return false;
                    approvalConsumed = true;
                }
                if (!journalDispatching)
                {
                    entry = _journal.MarkDispatching(entry);
                    journalDispatching = true;
                }
                return true;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(batch.TimeoutMs);
            var deadline = TimeSpan.FromMilliseconds(batch.TimeoutMs);
            var elapsed = Stopwatch.StartNew();
            bool TimedOut() => !cancellationToken.IsCancellationRequested
                && (timeout.IsCancellationRequested || elapsed.Elapsed >= deadline);
            var results = new List<BatchChildResult>();
            var byId = new Dictionary<string, BatchChildResult>(StringComparer.Ordinal);
            var responses = new JsonArray();
            string? stopReason = null;
            foreach (var child in batch.Children)
            {
                if (cancellationToken.IsCancellationRequested) { stopReason = "cancelled"; break; }
                if (TimedOut()) { stopReason = "timeout"; break; }
                if (!BatchOutcomeReducer.CanRun(child, byId))
                {
                    var skipped = new BatchChildResult(child.Id, child.Index, ResultStatus.Error, ExecutionState.NotStarted,
                        "DEPENDENCY_NOT_VERIFIED", false, null, "dependency_not_verified");
                    results.Add(skipped);
                    byId[child.Id] = skipped;
                    responses.Add(new JsonObject { ["id"] = child.Id, ["index"] = child.Index, ["skipped"] = "dependency_not_verified" });
                    if (journalDispatching) entry = _journal.UpdateChildren(entry, responses);
                    continue;
                }
                var childOperationId = ChildOperationId(operationId, child.Id);
                var childRequest = new BrokerRequest($"{request.Id}:{child.Id}", child.OperationName, child.Operation.Arguments,
                    null, session, request.ClientProtocolVersion, request.ClientReleaseId, childOperationId);
                var childContext = new BatchChildContext(childOperationId, inner.HostApprovals.GetValueOrDefault(child.Id), FirstDispatch);
                var effectKind = EffectKind(child.Operation);
                var hasEffect = child.Operation.Scope is OperationScope.Host or OperationScope.Document;
                var responseIndex = responses.Count;
                if (hasEffect)
                {
                    // Flush the child identity before any effect. If the process dies after the parent becomes
                    // dispatching, recovery changes this in-flight child to Unknown; a Prepared parent has not
                    // consumed the approval or started an effect, so recovery drops the marker instead.
                    responses.Add(new JsonObject
                    {
                        ["id"] = child.Id, ["index"] = child.Index, ["operation_id"] = childOperationId,
                        ["operation"] = child.Operation.Key, ["effect_kind"] = effectKind,
                        ["state"] = JournalState.Dispatching, ["in_flight"] = true,
                        ["execution_state"] = null, ["mutation_sent"] = false, ["host_dispatched"] = false,
                        ["response"] = null
                    });
                    entry = _journal.UpdateChildren(entry, responses);
                }
                BrokerResponse response;
                var hostDispatched = false;
                if (child.Operation.IsHostMutation)
                {
                    try
                    {
                        response = await HostMutationAsync(childRequest, child.Operation, session, childContext, timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!childContext.Dispatched)
                    {
                        responses.RemoveAt(responseIndex);
                        if (journalDispatching) entry = _journal.UpdateChildren(entry, responses);
                        stopReason = cancellationToken.IsCancellationRequested ? "cancelled" : "timeout";
                        break;
                    }
                    catch (PlanException error) when (!childContext.Dispatched)
                    {
                        response = NotStarted(childRequest, error.Code, error.Message);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        response = childContext.Dispatched
                            ? BrokerResponse.OutcomeUnknown(childRequest.Id,
                                $"The child operation failed after dispatch: {error.Message} ({Origin(error)})") with { OperationId = childOperationId }
                            : BrokerResponse.Failure(childRequest.Id, ResultStatus.Error, "OPERATION_FAILED", error.Message)
                                with { OperationId = childOperationId };
                    }
                    hostDispatched = childContext.Dispatched;
                }
                else if (child.Operation.Scope == OperationScope.Document)
                {
                    var localEffectStarted = false;
                    void BeforeLocalEffect()
                    {
                        if (!childContext.MarkDispatched())
                            throw new PlanException(ErrorCodes.ConfirmationUnavailable,
                                "The approval was already used by another request; no local effect was started.");
                        localEffectStarted = true;
                    }
                    try
                    {
                        var localData = _compositions.Execute(child.Operation.Action, child.Operation.Arguments, session, BeforeLocalEffect);
                        if (!localEffectStarted)
                            throw new InvalidOperationException("The local document action completed without invoking its effect hook.");
                        response = BrokerResponse.Success(childRequest.Id, localData, "midi_composition+smf", true,
                            executionState: ExecutionState.Applied,
                            warnings: ["Composition documents are session-scoped; render a .mid file for durable interchange."])
                            with { OperationId = childOperationId };
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        if (localEffectStarted)
                            response = BrokerResponse.OutcomeUnknown(childRequest.Id,
                                $"The local document effect failed after it was recorded as dispatching: {error.Message} ({Origin(error)})")
                                with { OperationId = childOperationId };
                        else
                            response = LocalDocumentFailure(childRequest, childOperationId, error);
                    }
                }
                else
                {
                    try
                    {
                        response = await ReadAsync(childRequest, child.Operation, session, timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        stopReason = cancellationToken.IsCancellationRequested ? "cancelled" : "timeout";
                        break;
                    }
                    catch (PlanException error)
                    {
                        response = NotStarted(childRequest, error.Code, error.Message);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        response = BrokerResponse.Failure(childRequest.Id, ResultStatus.Error, "OPERATION_FAILED", error.Message)
                            with { OperationId = childOperationId };
                    }
                }
                var result = new BatchChildResult(child.Id, child.Index, response.Status,
                    response.ExecutionState ?? ExecutionState.Unknown, response.Error?.Code, hostDispatched,
                    JsonSerializer.SerializeToNode(response, PipeProtocol.JsonOptions)) { EffectKind = effectKind };
                results.Add(result);
                byId[child.Id] = result;
                var childResult = new JsonObject
                {
                    ["id"] = child.Id, ["index"] = child.Index, ["operation_id"] = childOperationId,
                    ["operation"] = child.Operation.Key, ["effect_kind"] = effectKind, ["state"] = JournalState.Completed,
                    ["in_flight"] = false, ["execution_state"] = result.ExecutionState,
                    ["mutation_sent"] = result.MutationSent, ["host_dispatched"] = result.HostDispatched,
                    ["response"] = result.Response?.DeepClone()
                };
                if (hasEffect) responses[responseIndex] = childResult;
                else responses.Add(childResult);
                if (journalDispatching || hasEffect) entry = _journal.UpdateChildren(entry, responses);
                var (next, reason) = BatchOutcomeReducer.AfterChild(result, batch.ContinueOnUnverified);
                if (next == BatchOutcomeReducer.Next.Stop) { stopReason = reason; break; }
            }
            if (stopReason is null && TimedOut() && results.Count < batch.Children.Count) stopReason = "timeout";
            if (stopReason is null && cancellationToken.IsCancellationRequested && results.Count < batch.Children.Count) stopReason = "cancelled";

            var summary = BatchOutcomeReducer.Summarize(batch.Children.Count, results, stopReason ?? "completed");
            var executionState = BatchOutcomeReducer.AggregateExecutionState(results, summary.Outcome);
            var data = new JsonObject
            {
                ["responses"] = responses,
                ["outcome"] = summary.Outcome,
                ["stop_reason"] = summary.StopReason,
                ["stopped_after_index"] = summary.StoppedAfterIndex,
                ["requested_count"] = summary.Requested,
                ["evaluated_count"] = summary.Evaluated,
                ["dispatched_count"] = summary.Dispatched,
                ["applied_count"] = summary.Applied,
                ["effect_applied_count"] = summary.Applied,
                ["host_dispatched_count"] = summary.Dispatched,
                ["local_effect_count"] = results.Count(result => result.SkippedReason is null && result.AppliedEffect
                    && result.EffectKind is "document" or "file"),
                ["verified_count"] = summary.Verified,
                ["unverified_count"] = summary.Unverified,
                ["failed_count"] = summary.Failed,
                ["not_started_count"] = summary.NotStarted,
                ["executed"] = summary.Dispatched,
                ["executed_note"] = "executed is a legacy alias of dispatched_count.",
                ["continue_on_unverified"] = batch.ContinueOnUnverified,
                ["timeout_ms"] = batch.TimeoutMs
            };
            var warnings = new List<string>();
            if (summary.StopReason == "outcome_unknown")
                warnings.Add("A child's outcome is unknown, so the batch stopped. Nothing was re-sent and there is no automatic resume past an unknown child.");
            if (summary.StopReason == "unverified_predecessor")
                warnings.Add("A child applied a change that could not be verified; later children were not run. continue_on_unverified=true only lets independent children (depends_on=[]) run.");
            if (summary.StopReason is "failed" or "context_changed")
                warnings.Add("The batch stopped at a failed child. Completed children are recorded and are never re-run by re-submitting this operation_id; no automatic Undo was performed.");
            if (summary.StopReason == "timeout")
                warnings.Add($"The batch reached its {batch.TimeoutMs} ms limit; remaining children were not started.");
            if (summary.StopReason == "cancelled")
                warnings.Add("The batch was cancelled; remaining children were not started.");
            var failure = summary.Status is ResultStatus.Error or ResultStatus.Offline or ResultStatus.Unsupported
                ? new BrokerError(summary.StopReason == "cancelled"
                    ? ErrorCodes.Cancelled
                    : results.LastOrDefault(result => result.ErrorCode is not null)?.ErrorCode ?? "BATCH_FAILED",
                    $"Batch outcome: {summary.Outcome}; stop reason: {summary.StopReason}.")
                : summary.Status == ResultStatus.Unverified && summary.Outcome == "outcome_unknown"
                    ? new BrokerError(ErrorCodes.OutcomeUnknown, "A batch child's outcome is unknown.")
                    : null;
            var batchResponse = new BrokerResponse(request.Id, summary.Status, data, failure,
                new OperationMetadata("batch", summary.Status == ResultStatus.Ok, null, null, warnings, _driver.Revision),
                executionState, operationId);
            if (journalDispatching || summary.Status == ResultStatus.Ok) _journal.Complete(entry, batchResponse, responses);
            else _journal.DiscardUndispatched(entry);
            return batchResponse;
        }, refusal => NotStarted(request, refusal.ErrorCode, refusal.Message), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Read-only resume plan: remaining children of a recorded batch. Automatic resume is not supported.</summary>
    private BrokerResponse BatchResumePlan(BrokerRequest request, JsonObject args, string session)
    {
        var id = args["resume_operation_id"]?.GetValue<string>() ?? throw new PlanException(ErrorCodes.InvalidArgument, "resume_operation_id is required.");
        var entry = _journal.Get(session, id);
        if (entry is null) return NotStarted(request, "OPERATION_NOT_FOUND", "No batch with this operation_id is recorded.");
        if (!entry.OwnerHash.Equals(ExecutionJournal.OwnerHash(session), StringComparison.Ordinal)
            && entry.State is not (JournalState.Completed or JournalState.Unknown))
            return NotStarted(request, ErrorCodes.Busy,
                "This batch operation_id belongs to another client session and has not reached a terminal outcome. Its active work cannot be resumed by this session.");
        var planned = (entry.ResolvedTargets?["children"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var done = (entry.Children as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var doneById = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var child in done)
        {
            if (child["id"]?.GetValue<string>() is { Length: > 0 } childId) doneById[childId] = child;
        }

        static string? ChildState(JsonObject? child) =>
            child?["execution_state"] is JsonValue value && value.TryGetValue<string>(out var state) ? state : null;

        static string? ChildStatus(JsonObject? child) =>
            child?["response"]?["status"] is JsonValue value && value.TryGetValue<string>(out var status) ? status : null;

        static bool ChildInFlight(JsonObject? child) =>
            child?["in_flight"] is JsonValue value && value.TryGetValue<bool>(out var inFlight) && inFlight;

        static string? ChildErrorCode(JsonObject? child)
        {
            if (child?["error_code"] is JsonValue own && own.TryGetValue<string>(out var code)
                && !string.IsNullOrWhiteSpace(code)) return code;
            return child?["response"]?["error"]?["code"] is JsonValue nested
                && nested.TryGetValue<string>(out var responseCode) ? responseCode : null;
        }

        static string[] Dependencies(JsonObject child) =>
            (child["depends_on"] as JsonArray ?? []).OfType<JsonValue>()
                .Select(value => value.GetValue<string>()).ToArray();

        static JsonArray StringArray(IEnumerable<string> values) =>
            new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());

        var completed = new List<string>();
        var completedSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in planned)
        {
            var childId = child["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(childId)) continue;
            var previous = doneById.GetValueOrDefault(childId);
            var state = ChildState(previous);
            // Status Ok is the same predicate the live batch uses for dependencies, so a verified read or
            // no-op is a satisfied dependency just like an applied write.
            if (ChildStatus(previous) == nameof(ResultStatus.Ok)
                && state is not (ExecutionState.Unknown or ExecutionState.PartiallyApplied))
            {
                completed.Add(childId);
                completedSet.Add(childId);
            }
        }

        var unknown = new List<string>();
        var nextOperations = new JsonArray();
        var retryCandidates = new JsonArray();
        var blocked = new JsonArray();
        var allowed = new HashSet<string>(completedSet, StringComparer.Ordinal);
        var parentOutcomeUnknown = entry.State is JournalState.Dispatching or JournalState.Unknown;
        foreach (var child in planned)
        {
            var childId = child["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(childId) || completedSet.Contains(childId)) continue;
            var previous = doneById.GetValueOrDefault(childId);
            var state = ChildState(previous);
            var status = ChildStatus(previous);
            var detail = new JsonObject
            {
                ["id"] = childId, ["operation"] = child["operation"]?.DeepClone(),
                ["execution_state"] = state, ["status"] = status, ["error_code"] = ChildErrorCode(previous)
            };
            if (ChildInFlight(previous) || state == JournalState.Dispatching)
            {
                unknown.Add(childId);
                detail["reason"] = "OUTCOME_UNKNOWN";
                detail["in_flight"] = true;
                blocked.Add(detail);
                continue;
            }
            if (state == ExecutionState.Unknown)
            {
                unknown.Add(childId);
                detail["reason"] = "OUTCOME_UNKNOWN";
                blocked.Add(detail);
                continue;
            }
            if (state is ExecutionState.Applied or ExecutionState.PartiallyApplied)
            {
                detail["reason"] = "APPLIED_NOT_VERIFIED";
                blocked.Add(detail);
                continue;
            }
            if (ContainsRedactedPlanValue(child["arguments"]))
            {
                detail["reason"] = "REDACTED_ARGUMENTS_REPLAN_REQUIRED";
                blocked.Add(detail);
                continue;
            }
            if (child["depends_on"] is not JsonArray)
            {
                // Journal entries written before dependency metadata was persisted cannot prove that this
                // operation is independent. Never turn that missing evidence into an executable next batch.
                detail["reason"] = "MISSING_DEPENDENCY_METADATA_REPLAN_REQUIRED";
                blocked.Add(detail);
                continue;
            }
            if (parentOutcomeUnknown)
            {
                detail["reason"] = entry.State == JournalState.Dispatching
                    ? "PARENT_STATE_DISPATCHING" : "PARENT_STATE_UNKNOWN";
                blocked.Add(detail);
                continue;
            }

            var dependencies = Dependencies(child);
            var unresolved = dependencies.Where(dependency => !allowed.Contains(dependency)).ToArray();
            if (unresolved.Length > 0)
            {
                detail["reason"] = "DEPENDENCY_NOT_VERIFIED";
                detail["depends_on"] = StringArray(dependencies);
                detail["unresolved_dependencies"] = StringArray(unresolved);
                retryCandidates.Add(detail);
                continue;
            }

            var rewrittenDependencies = dependencies.Where(dependency => !completedSet.Contains(dependency)).ToArray();
            var next = new JsonObject
            {
                ["id"] = childId,
                ["operation"] = PlannedOperationFamily(child),
                ["arguments"] = child["arguments"]?.DeepClone() ?? new JsonObject(),
                ["depends_on"] = StringArray(rewrittenDependencies)
            };
            nextOperations.Add(next);
            allowed.Add(childId);
        }

        string instructions;
        if (nextOperations.Count > 0)
        {
            instructions = (unknown.Count > 0 || blocked.Count > 0)
                ? "Inspect blocked_children before continuing. To run only the safe remaining work, submit next_operations as the operations array of a new batch with a new operation_id. Their depends_on lists reference only completed-dependency-free ids included in next_operations. No unknown or already-applied-unverified child is included."
                : "Submit next_operations as the operations array of a new batch with a new operation_id. Completed dependencies have been removed; depends_on references only ids included in next_operations. Completed children are not repeated.";
        }
        else if (unknown.Count > 0)
        {
            instructions = "No child can be scheduled safely: at least one child has an unknown outcome. Inspect Cubase and the entries in blocked_children before planning anything else.";
        }
        else if (blocked.Count > 0)
        {
            instructions = "No child can be scheduled safely. Inspect blocked_children and re-plan the affected operations; already-applied-unverified children are not retryable.";
        }
        else if (retryCandidates.Count > 0)
        {
            instructions = "No child is currently runnable because its dependencies are unresolved. Resolve retry_candidates by re-planning the underlying operations after inspecting their current state.";
        }
        else
        {
            instructions = "No child remains; the recorded batch is complete.";
        }
        var nextCopy = (JsonArray)nextOperations.DeepClone();
        var data = new JsonObject
        {
            ["batch_operation_id"] = entry.OperationId,
            ["journal_state"] = entry.State,
            ["resume_supported"] = false,
            ["blocked_by_unknown_children"] = StringArray(unknown),
            ["blocked_children"] = blocked,
            ["retry_candidates"] = retryCandidates,
            ["completed_children"] = StringArray(completed),
            ["next_operations"] = nextOperations,
            ["remaining_children"] = nextCopy,
            ["remaining_children_note"] = "Deprecated compatibility alias of next_operations; the old unattempted list could contain invalid depends_on references.",
            ["instructions"] = instructions
        };
        return BrokerResponse.Success(request.Id, data, "execution_journal", true, executionState: ExecutionState.NotApplicable);
    }

    private static string? PlannedOperationFamily(JsonObject child)
    {
        if (child["operation_family"] is JsonValue familyValue && familyValue.TryGetValue<string>(out var family))
            return family;
        if (child["operation"] is not JsonValue keyValue || !keyValue.TryGetValue<string>(out var key)) return null;
        var separator = key.LastIndexOf('.');
        return separator > 0 ? key[..separator] : key;
    }

    private static bool ContainsRedactedPlanValue(JsonNode? node) => node switch
    {
        JsonObject obj => obj.Any(pair => ContainsRedactedPlanValue(pair.Value)),
        JsonArray array => array.Any(ContainsRedactedPlanValue),
        JsonValue value when value.TryGetValue<string>(out var text) =>
            (text.StartsWith("<path:", StringComparison.Ordinal) && text.EndsWith(">", StringComparison.Ordinal))
            || (text.Length == 513 && text.EndsWith('…')),
        _ => false
    };
}
