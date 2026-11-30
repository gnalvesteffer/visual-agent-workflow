using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisualAgentWorkflow.Core;

/// <summary>Versioned, passive evidence for a bounded Blueprint-style Sequence.</summary>
public sealed record SequenceLifecycleEvidence(
    Guid SequenceInvocationId,
    string SequenceNodeId,
    string? OutputId,
    int? Ordinal,
    Guid? ActivationId,
    string? ConnectionId,
    int Version = 1,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

/// <summary>Durable attribution for a Break accepted by a Sequence activation.</summary>
public sealed record SequenceBreakAcceptanceEvidence(Guid SequenceInvocationId, string SequenceNodeId,
    string SourceNodeId, Guid SourceFrameId, Guid TargetFrameId, string ScopeId, int Version = 1)
{
    public string Serialize() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    public static bool TryRead(ExecutionEvent executionEvent, out SequenceBreakAcceptanceEvidence? evidence)
    {
        ArgumentNullException.ThrowIfNull(executionEvent);
        evidence = null;
        if (executionEvent.Kind != ExecutionEventKinds.SequenceBreakAccepted ||
            string.IsNullOrWhiteSpace(executionEvent.Data)) return false;

        try
        {
            evidence = JsonSerializer.Deserialize<SequenceBreakAcceptanceEvidence>(executionEvent.Data,
                JsonSerializerOptions.Web);
            return evidence is { Version: 1 } && evidence.SequenceInvocationId != Guid.Empty &&
                !string.IsNullOrWhiteSpace(evidence.SequenceNodeId) &&
                !string.IsNullOrWhiteSpace(evidence.SourceNodeId) && evidence.SourceFrameId != Guid.Empty &&
                evidence.TargetFrameId != Guid.Empty && !string.IsNullOrWhiteSpace(evidence.ScopeId) &&
                executionEvent.NodeId == evidence.SequenceNodeId &&
                executionEvent.InvocationId == evidence.SequenceInvocationId &&
                executionEvent.ScopeId == evidence.ScopeId;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public static class SequenceEvidence
{
    private static readonly HashSet<string> LifecycleKinds = new(StringComparer.Ordinal)
    {
        ExecutionEventKinds.SequenceBreakAccepted,
        ExecutionEventKinds.SequenceStarted,
        ExecutionEventKinds.SequenceOutputDispatched,
        ExecutionEventKinds.SequenceOutputCompleted,
        ExecutionEventKinds.SequenceOutputFailed,
        ExecutionEventKinds.SequenceOutputCancelled,
        ExecutionEventKinds.SequenceOutputSkipped,
        ExecutionEventKinds.SequenceOutputAbandoned,
        ExecutionEventKinds.SequenceCompleted,
        ExecutionEventKinds.SequenceBreakCompleted,
        ExecutionEventKinds.SequenceFailed,
        ExecutionEventKinds.SequenceCancelled
    };

    public static string Serialize(SequenceLifecycleEvidence evidence) =>
        JsonSerializer.Serialize(evidence, JsonSerializerOptions.Web);

    public static bool TryRead(ExecutionEvent executionEvent, out SequenceLifecycleEvidence? evidence)
    {
        ArgumentNullException.ThrowIfNull(executionEvent);
        evidence = null;
        if (!LifecycleKinds.Contains(executionEvent.Kind) ||
            executionEvent.Kind == ExecutionEventKinds.SequenceBreakAccepted ||
            string.IsNullOrWhiteSpace(executionEvent.Data))
            return false;

        try
        {
            evidence = JsonSerializer.Deserialize<SequenceLifecycleEvidence>(executionEvent.Data, JsonSerializerOptions.Web);
            return evidence is { Version: 1 } && evidence.SequenceInvocationId != Guid.Empty &&
                !string.IsNullOrWhiteSpace(evidence.SequenceNodeId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool IsLifecycleEvent(string kind) => LifecycleKinds.Contains(kind);

    /// <summary>
    /// Reconstructs one snapshot per scoped Sequence invocation, for a Sequence that ran in iterator passes.
    /// Fails closed unless every lifecycle event carries a non-blank scope id and an invocation id, each invocation
    /// reconstructs on its own (so it holds exactly one scope), and no two invocations share a scope. Top-level
    /// (unscoped) Sequences are read by <see cref="TryReconstructPlayback"/> and are refused here. The scope id is
    /// opaque text; it is never parsed.
    /// </summary>
    public static bool TryReconstructScopedPlayback(IEnumerable<ExecutionEvent> executionEvents,
        out IReadOnlyList<SequencePlaybackSnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(executionEvents);
        snapshots = [];
        var events = executionEvents.Where(evt => IsLifecycleEvent(evt.Kind)).OrderBy(evt => evt.Sequence).ToArray();
        if (events.Length == 0 || events.Any(evt => evt.InvocationId is null || string.IsNullOrWhiteSpace(evt.ScopeId)))
            return false;

        var result = new List<SequencePlaybackSnapshot>();
        var scopes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in events.GroupBy(evt => evt.InvocationId!.Value))
        {
            if (!TryReconstructPlayback(group, out var snapshot) || snapshot is null ||
                snapshot.SequenceInvocationId != group.Key || snapshot.ScopeId is null || !scopes.Add(snapshot.ScopeId))
                return false;
            result.Add(snapshot);
        }

        snapshots = result;
        return true;
    }

    /// <summary>Reconstructs a Sequence prefix using recorded evidence only.</summary>
    public static bool TryReconstructPlayback(IEnumerable<ExecutionEvent> executionEvents,
        out SequencePlaybackSnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(executionEvents);
        snapshot = null;
        var events = executionEvents.Where(evt => IsLifecycleEvent(evt.Kind)).OrderBy(evt => evt.Sequence).ToArray();
        if (events.Length == 0) return false;

        SequenceLifecycleEvidence? identity = null;
        var outputs = new Dictionary<int, SequencePlaybackOutput>();
        var activeActivations = new Dictionary<Guid, int>();
        var nextDispatchOrdinal = 0;
        string? scopeId = null;
        var scopeInitialized = false;
        var started = false;
        var terminal = false;
        var status = "running";
        SequenceBreakAcceptanceEvidence? breakAcceptance = null;
        foreach (var executionEvent in events)
        {
            if (terminal) return false;
            if (executionEvent.Kind == ExecutionEventKinds.SequenceBreakAccepted)
            {
                if (!started || breakAcceptance is not null ||
                    outputs.Values.Any(output => output.State == "skipped") ||
                    !SequenceBreakAcceptanceEvidence.TryRead(executionEvent, out var accepted) || accepted is null ||
                    identity is null || identity.SequenceInvocationId != accepted.SequenceInvocationId ||
                    identity.SequenceNodeId != accepted.SequenceNodeId ||
                    !string.Equals(scopeId, accepted.ScopeId, StringComparison.Ordinal))
                    return false;
                breakAcceptance = accepted;
                continue;
            }

            if (!TryRead(executionEvent, out var evidence) || evidence is null) return false;
            if ((executionEvent.Kind == ExecutionEventKinds.SequenceBreakCompleted && evidence.Reason != "break") ||
                (executionEvent.Kind != ExecutionEventKinds.SequenceBreakCompleted && evidence.Reason is not null))
                return false;
            if (executionEvent.NodeId != evidence.SequenceNodeId ||
                executionEvent.InvocationId != evidence.SequenceInvocationId ||
                (evidence.ConnectionId is not null && executionEvent.ConnectionId != evidence.ConnectionId))
                return false;
            if (!scopeInitialized)
            {
                scopeId = executionEvent.ScopeId;
                scopeInitialized = true;
            }
            else if (!string.Equals(scopeId, executionEvent.ScopeId, StringComparison.Ordinal))
                return false;
            identity ??= evidence;
            if (identity.SequenceInvocationId != evidence.SequenceInvocationId || identity.SequenceNodeId != evidence.SequenceNodeId)
                return false;
            if (!started && executionEvent.Kind != ExecutionEventKinds.SequenceStarted)
                return false;

            switch (executionEvent.Kind)
            {
                case ExecutionEventKinds.SequenceStarted:
                    if (started || identity.OutputId is not null || outputs.Count != 0) return false;
                    started = true;
                    break;
                case ExecutionEventKinds.SequenceOutputDispatched:
                    if (breakAcceptance is not null || evidence.OutputId is null ||
                        evidence.Ordinal is not { } ordinal || ordinal != nextDispatchOrdinal ||
                        evidence.ActivationId is not { } activation || evidence.ConnectionId is null ||
                        outputs.ContainsKey(ordinal) || activeActivations.ContainsKey(activation))
                        return false;
                    outputs.Add(ordinal, new(evidence.OutputId, ordinal, activation, evidence.ConnectionId, "dispatched"));
                    activeActivations.Add(activation, ordinal);
                    nextDispatchOrdinal++;
                    break;
                case ExecutionEventKinds.SequenceOutputCompleted:
                case ExecutionEventKinds.SequenceOutputFailed:
                case ExecutionEventKinds.SequenceOutputCancelled:
                case ExecutionEventKinds.SequenceOutputAbandoned:
                    if (evidence.ActivationId is not { } terminalActivation ||
                        !activeActivations.TryGetValue(terminalActivation, out var terminalOrdinal) ||
                        evidence.OutputId is null || evidence.Ordinal != terminalOrdinal ||
                        !outputs.TryGetValue(terminalOrdinal, out var dispatched) || dispatched.OutputId != evidence.OutputId ||
                        dispatched.State != "dispatched") return false;
                    var outputState = executionEvent.Kind switch
                    {
                        ExecutionEventKinds.SequenceOutputCompleted => "completed",
                        ExecutionEventKinds.SequenceOutputFailed => "failed",
                        ExecutionEventKinds.SequenceOutputAbandoned => "abandoned",
                        _ => "cancelled"
                    };
                    outputs[terminalOrdinal] = dispatched with { State = outputState };
                    activeActivations.Remove(terminalActivation);
                    break;
                case ExecutionEventKinds.SequenceOutputSkipped:
                    if (evidence.OutputId is null || evidence.Ordinal is not { } skippedOrdinal ||
                        evidence.ConnectionId is null || outputs.ContainsKey(skippedOrdinal) || skippedOrdinal < nextDispatchOrdinal)
                        return false;
                    outputs.Add(skippedOrdinal, new(evidence.OutputId, skippedOrdinal, null, evidence.ConnectionId, "skipped"));
                    break;
                case ExecutionEventKinds.SequenceCompleted:
                    if (breakAcceptance is not null || activeActivations.Count != 0 || outputs.Count == 0 ||
                        outputs.Values.Any(output => output.State != "completed"))
                        return false;
                    status = "completed";
                    terminal = true;
                    break;
                case ExecutionEventKinds.SequenceBreakCompleted:
                    if (activeActivations.Count != 0 || outputs.Count == 0 ||
                        outputs.Values.Any(output => output.State is not ("completed" or "skipped")) ||
                        (!outputs.Values.Any(output => output.State == "skipped") && breakAcceptance is null))
                        return false;
                    var orderedOutputs = outputs.Values.OrderBy(output => output.Ordinal).ToArray();
                    var skippedSeen = false;
                    for (var index = 0; index < orderedOutputs.Length; index++)
                    {
                        var output = orderedOutputs[index];
                        if (output.Ordinal != index) return false;
                        if (output.State == "skipped") skippedSeen = true;
                        else if (skippedSeen) return false;
                    }
                    status = "break-completed";
                    terminal = true;
                    break;
                case ExecutionEventKinds.SequenceFailed:
                    // An abandoned output's outcome is unknown, so it can end a Sequence only as failed.
                    if (activeActivations.Count != 0 ||
                        !outputs.Values.Any(output => output.State is "failed" or "abandoned")) return false;
                    status = "failed";
                    terminal = true;
                    break;
                case ExecutionEventKinds.SequenceCancelled:
                    if (activeActivations.Count != 0 || outputs.Values.Any(output => output.State == "abandoned") ||
                        !outputs.Values.Any(output => output.State is "cancelled" or "skipped")) return false;
                    status = "cancelled";
                    terminal = true;
                    break;
                default:
                    return false;
            }
        }

        if (identity is null) return false;
        snapshot = new(identity.SequenceInvocationId, identity.SequenceNodeId, status,
            outputs.Values.OrderBy(output => output.Ordinal).ToArray())
        {
            ScopeId = scopeId,
            BreakAcceptance = breakAcceptance
        };
        return true;
    }
}

public sealed record SequencePlaybackSnapshot(Guid SequenceInvocationId, string SequenceNodeId, string Status,
    IReadOnlyList<SequencePlaybackOutput> Outputs)
{
    /// <summary>The activation scope that owns this Sequence invocation, when recorded.</summary>
    public string? ScopeId { get; init; }

    /// <summary>The accepted Break attribution, when present in the recorded prefix.</summary>
    public SequenceBreakAcceptanceEvidence? BreakAcceptance { get; init; }
}

public sealed record SequencePlaybackOutput(string OutputId, int Ordinal, Guid? ActivationId,
    string ConnectionId, string State);
