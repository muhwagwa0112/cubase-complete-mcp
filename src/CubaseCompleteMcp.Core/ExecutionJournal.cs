using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CubaseCompleteMcp.Core;

public static class JournalState
{
    public const string AwaitingConfirmation = "awaiting_confirmation";
    public const string Prepared = "prepared";
    public const string Dispatching = "dispatching";
    public const string Completed = "completed";
    public const string Unknown = "unknown";
}

public sealed record JournalEntry(
    int SchemaVersion,
    string OperationId,
    string OwnerHash,
    string PlanHash,
    string Operation,
    string State,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    JsonNode? ResolvedTargets = null,
    JsonNode? Result = null,
    string? ResultStatus = null,
    string? ExecutionState = null,
    JsonNode? Children = null,
    string? CandidateSource = null,
    string? RecoveryNote = null,
    string? RequestHash = null);

public enum JournalBeginKind { New, Resume, ReplayCompleted, OutcomeUnknown, Conflict, InProgress }

public sealed record JournalBeginResult(JournalBeginKind Kind, JournalEntry Entry);

/// <summary>
/// Per-user execution journal for business-level operation IDs. It records the canonical plan hash, the owning
/// client session (as a hash), resolved targets and the dispatch state, flushing <c>dispatching</c> to disk before
/// any external call. It lets the broker return the recorded result for an identical retry, reject a reused ID with
/// a different plan, and report crash-interrupted dispatches as unknown. It does not create exactly-once semantics
/// in Cubase, and nothing is ever re-dispatched from the journal.
/// </summary>
public sealed class ExecutionJournal
{
    public const int SchemaVersion = 1;
    private static readonly Regex WindowsPath = new(@"^(?:[A-Za-z]:[\\/]|\\\\)", RegexOptions.Compiled);
    private readonly string _root;
    private readonly object _gate = new();
    private readonly string? _candidateSource;

    public ExecutionJournal(string root, string? candidateSource = null)
    {
        _root = Path.GetFullPath(root);
        _candidateSource = candidateSource;
        Directory.CreateDirectory(_root);
        MigrateLegacyEntries();
        RecoverInterruptedDispatches();
    }

    public string Root => _root;

    public static string OwnerHash(string clientSessionId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("owner\n" + clientSessionId))).ToLowerInvariant()[..32];

    /// <summary>Registers an operation or classifies a repeat of it. Never overwrites a completed or unknown entry.</summary>
    public JournalBeginResult Begin(string clientSessionId, string operationId, string planHash, string operation,
        JsonNode? resolvedTargets, bool awaitingConfirmation, string? requestHash = null)
    {
        ValidateOperationId(operationId);
        operationId = operationId.ToLowerInvariant();
        lock (_gate)
        {
            var owner = OwnerHash(clientSessionId);
            var existing = ReadEntry(operationId);
            if (existing is not null)
            {
                var requestComparable = existing.RequestHash is not null && requestHash is not null;
                var requestMatches = requestComparable
                    && string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal);
                if (requestComparable && !requestMatches)
                    return new JournalBeginResult(JournalBeginKind.Conflict, existing);
                if (existing.State is JournalState.Dispatching or JournalState.Unknown)
                    return new JournalBeginResult(JournalBeginKind.OutcomeUnknown, existing);
                if (existing.State == JournalState.Completed)
                {
                    if (requestComparable || existing.PlanHash.Equals(planHash, StringComparison.Ordinal))
                        return new JournalBeginResult(JournalBeginKind.ReplayCompleted, existing);
                    return new JournalBeginResult(JournalBeginKind.Conflict, existing);
                }
                if (!existing.OwnerHash.Equals(owner, StringComparison.Ordinal))
                {
                    if (!requestComparable && !existing.PlanHash.Equals(planHash, StringComparison.Ordinal))
                        return new JournalBeginResult(JournalBeginKind.Conflict, existing);
                    return new JournalBeginResult(JournalBeginKind.InProgress, existing);
                }
                if (!existing.PlanHash.Equals(planHash, StringComparison.Ordinal))
                    return new JournalBeginResult(JournalBeginKind.Conflict, existing);
                return new JournalBeginResult(JournalBeginKind.Resume, Write(existing with
                {
                    State = awaitingConfirmation ? JournalState.AwaitingConfirmation : JournalState.Prepared,
                    ResolvedTargets = Redact(resolvedTargets), UpdatedAt = DateTimeOffset.UtcNow
                }));
            }
            var now = DateTimeOffset.UtcNow;
            var entry = new JournalEntry(SchemaVersion, operationId, owner, planHash, operation,
                awaitingConfirmation ? JournalState.AwaitingConfirmation : JournalState.Prepared, now, now,
                Redact(resolvedTargets), CandidateSource: _candidateSource, RequestHash: requestHash);
            return new JournalBeginResult(JournalBeginKind.New, Write(entry));
        }
    }

    /// <summary>
    /// Looks up an operation independently of its connection session and classifies terminal outcomes before the
    /// caller performs any session-bound planning (for example resolving a target handle). Null means the caller
    /// must continue through the normal plan/Begin path; it does not mean the operation is unknown.
    /// </summary>
    public JournalBeginResult? Peek(string clientSessionId, string operationId, string requestHash)
    {
        ValidateOperationId(operationId);
        operationId = operationId.ToLowerInvariant();
        lock (_gate)
        {
            var existing = ReadEntry(operationId);
            if (existing is null) return null;
            if (existing.RequestHash is not null)
            {
                if (!existing.RequestHash.Equals(requestHash, StringComparison.Ordinal))
                    return new JournalBeginResult(JournalBeginKind.Conflict, existing);
                return existing.State switch
                {
                    JournalState.Dispatching or JournalState.Unknown =>
                        new JournalBeginResult(JournalBeginKind.OutcomeUnknown, existing),
                    JournalState.Completed => new JournalBeginResult(JournalBeginKind.ReplayCompleted, existing),
                    _ when !existing.OwnerHash.Equals(OwnerHash(clientSessionId), StringComparison.Ordinal) =>
                        new JournalBeginResult(JournalBeginKind.InProgress, existing),
                    _ => null
                };
            }
            // Legacy entries have no durable request fingerprint. Unknown is still safe to report immediately;
            // Completed/active entries continue through live planning and their stored full plan hash.
            return existing.State is JournalState.Dispatching or JournalState.Unknown
                ? new JournalBeginResult(JournalBeginKind.OutcomeUnknown, existing)
                : null;
        }
    }

    /// <summary>Flushed to disk before the first external call so a crash is recovered as unknown, never replayed.</summary>
    public JournalEntry MarkDispatching(JournalEntry entry)
    {
        lock (_gate)
        {
            return Write(entry with { State = JournalState.Dispatching, UpdatedAt = DateTimeOffset.UtcNow });
        }
    }

    public JournalEntry Complete(JournalEntry entry, BrokerResponse response, JsonNode? children = null)
    {
        lock (_gate)
        {
            var state = response.ExecutionState == Core.ExecutionState.Unknown ? JournalState.Unknown : JournalState.Completed;
            return Write(entry with
            {
                State = state, UpdatedAt = DateTimeOffset.UtcNow,
                Result = Redact(JsonSerializer.SerializeToNode(response, PipeProtocol.JsonOptions)),
                ResultStatus = response.Status.ToString(), ExecutionState = response.ExecutionState,
                Children = Redact(children)
            });
        }
    }

    /// <summary>Records child progress of a batch without finishing it, so a completed prefix is fixed on disk.</summary>
    public JournalEntry UpdateChildren(JournalEntry entry, JsonNode children)
    {
        lock (_gate)
        {
            return Write(entry with { Children = Redact(children), UpdatedAt = DateTimeOffset.UtcNow });
        }
    }

    public JournalEntry? Get(string clientSessionId, string operationId)
    {
        ValidateOperationId(operationId);
        lock (_gate)
        {
            // The owner is audit metadata. Terminal outcomes and unknown dispatches must be discoverable after
            // a reconnect, when the pipe-derived client session necessarily has a new id.
            return ReadEntry(operationId.ToLowerInvariant());
        }
    }

    public JournalEntry? Get(string operationId)
    {
        ValidateOperationId(operationId);
        lock (_gate)
        {
            return ReadEntry(operationId.ToLowerInvariant());
        }
    }

    /// <summary>Abandons a plan that never dispatched (for example a refused preflight) so the ID can be re-planned.</summary>
    public void DiscardUndispatched(JournalEntry entry)
    {
        lock (_gate)
        {
            var current = ReadEntry(entry.OperationId);
            if (current is not null && current.OwnerHash == entry.OwnerHash
                && current.State is JournalState.Prepared or JournalState.AwaitingConfirmation)
                File.Delete(EntryPath(entry.OperationId));
        }
    }

    public static void ValidateOperationId(string operationId)
    {
        if (!Guid.TryParse(operationId, out _))
            throw new ArgumentException("operation_id must be a UUID string.");
    }

    /// <summary>Replaces local absolute paths with a short digest and bounds long free text before it is persisted.</summary>
    public static JsonNode? Redact(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var pair in obj) copy[pair.Key] = Redact(pair.Value);
                return copy;
            case JsonArray array:
                return new JsonArray(array.Select(Redact).ToArray());
            case JsonValue value when value.TryGetValue<string>(out var text):
                if (WindowsPath.IsMatch(text) || text.StartsWith('/'))
                    return JsonValue.Create("<path:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant()
                        + ":" + Path.GetFileName(text.TrimEnd('\\', '/')) + ">");
                return JsonValue.Create(text.Length > 512 ? text[..512] + "…" : text);
            default:
                return node.DeepClone();
        }
    }

    private void RecoverInterruptedDispatches()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*.json"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<JournalEntry>(File.ReadAllText(file), PipeProtocol.JsonOptions);
                if (entry is null) continue;
                if (entry.State == JournalState.Dispatching)
                {
                    Write(entry with
                    {
                        State = JournalState.Unknown, UpdatedAt = DateTimeOffset.UtcNow,
                        ExecutionState = Core.ExecutionState.Unknown,
                        Children = RecoverChildren(entry.Children, interrupted: true),
                        RecoveryNote = "The broker stopped while this operation was dispatching. Its outcome is unknown and it was not re-sent."
                    });
                }
                else if (entry.State is JournalState.Prepared or JournalState.AwaitingConfirmation
                         && HasInFlightChildren(entry.Children))
                {
                    // The in-flight marker is flushed before the approval-consumption/dispatching transition.
                    // A parent that never reached dispatching therefore cannot have started an external effect.
                    Write(entry with
                    {
                        Children = RecoverChildren(entry.Children, interrupted: false),
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
                }
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or FormatException) { }
        }
    }

    private static bool IsInFlightChild(JsonObject child) =>
        child["state"] is JsonValue state && state.TryGetValue<string>(out var text)
            && text == JournalState.Dispatching
        || child["in_flight"] is JsonValue flag && flag.TryGetValue<bool>(out var inFlight) && inFlight;

    private static bool HasInFlightChildren(JsonNode? children) =>
        children is JsonArray array && array.OfType<JsonObject>().Any(IsInFlightChild);

    private static JsonArray? RecoverChildren(JsonNode? children, bool interrupted)
    {
        if (children is not JsonArray array) return null;
        var result = new JsonArray();
        foreach (var node in array)
        {
            if (node is JsonObject child && IsInFlightChild(child))
            {
                if (!interrupted) continue;
                var recovered = (JsonObject)child.DeepClone();
                recovered["state"] = JournalState.Unknown;
                recovered["in_flight"] = false;
                recovered["execution_state"] = Core.ExecutionState.Unknown;
                recovered["error_code"] = ErrorCodes.OutcomeUnknown;
                result.Add(recovered);
            }
            else
            {
                result.Add(node?.DeepClone());
            }
        }
        return result;
    }

    private void MigrateLegacyEntries()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*.json"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<JournalEntry>(File.ReadAllText(file), PipeProtocol.JsonOptions);
                if (entry?.OperationId is null || !Guid.TryParse(entry.OperationId, out _)) continue;
                var canonical = EntryPath(entry.OperationId);
                if (string.Equals(Path.GetFullPath(file), canonical, StringComparison.OrdinalIgnoreCase)) continue;
                if (!File.Exists(canonical))
                {
                    File.Move(file, canonical);
                    continue;
                }
                var current = JsonSerializer.Deserialize<JournalEntry>(File.ReadAllText(canonical), PipeProtocol.JsonOptions);
                if (current is null || LegacyEntryHasPriority(entry, current)) Write(entry);
                File.Delete(file);
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or FormatException or UnauthorizedAccessException) { }
        }
    }

    private static bool LegacyEntryHasPriority(JournalEntry candidate, JournalEntry current)
    {
        static int Rank(JournalEntry entry) => entry.State switch
        {
            JournalState.Dispatching or JournalState.Unknown => 2,
            JournalState.Completed => 1,
            _ => 0
        };
        var candidateRank = Rank(candidate);
        var currentRank = Rank(current);
        return candidateRank > currentRank
            || candidateRank == currentRank && candidate.UpdatedAt > current.UpdatedAt;
    }

    private JournalEntry? ReadEntry(string operationId)
    {
        var path = EntryPath(operationId);
        if (!File.Exists(path)) return null;
        var entry = JsonSerializer.Deserialize<JournalEntry>(File.ReadAllText(path), PipeProtocol.JsonOptions);
        return entry is not null && string.Equals(entry.OperationId, operationId, StringComparison.OrdinalIgnoreCase) ? entry : null;
    }

    private JournalEntry Write(JournalEntry entry)
    {
        var path = EntryPath(entry.OperationId);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, PipeProtocol.JsonOptions);
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
        return entry;
    }

    private string EntryPath(string operationId) =>
        Path.Combine(_root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("operation\n" + operationId.ToLowerInvariant())))
            .ToLowerInvariant()[..40] + ".json");
}
