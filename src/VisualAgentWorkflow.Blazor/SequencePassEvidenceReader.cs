using System.Globalization;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor;

/// <summary>One For Each pass of a marked inline Sequence: the pass scope, its one-based item number, and the reconstructed run (null when unreadable).</summary>
internal sealed record SequencePassRun(string ScopeId, int? Item, SequencePlaybackSnapshot? Snapshot)
{
    /// <summary>True when an output was abandoned: the host stopped waiting, so the output's outcome is unknown.</summary>
    public bool HasUnknownOutcome => Snapshot?.Outputs.Any(output => output.State == "abandoned") == true;
}

/// <summary>
/// Read-only per-item grouping of a marked For Each's Sequence evidence (Decision 0070 increment 3). The Sequence lifecycle events sit on the Sequence node
/// in the pass scope <c>iteratorId/N</c> (N the one-based item number), including each output's settlement (<c>sequence.output.completed|failed|cancelled|abandoned</c>).
/// Each scope is reconstructed on its own with the public <see cref="SequenceEvidence.TryReconstructPlayback"/>, so one unreadable pass does not hide the others.
/// Nothing here infers an outcome the events do not record.
/// </summary>
internal static class SequencePassEvidenceReader
{
    public const string UnknownOutcomeGuidance =
        "The host stopped waiting for an abandoned output after the abandon grace, so its work may still be running or may already have taken effect. " +
        "Read run reconciliation, not run status.";

    public static IReadOnlyList<SequencePassRun> Read(WorkflowDefinition definition, IEnumerable<ExecutionEvent> events, string sequenceNodeId) =>
        [.. events
            .Where(evt => evt.NodeId == sequenceNodeId && SequenceEvidence.IsLifecycleEvent(evt.Kind) &&
                RunEventAttribution.IsRootPassScope(evt.ScopeId) && IsForEachPass(definition, evt.ScopeId!))
            .GroupBy(evt => evt.ScopeId!, StringComparer.Ordinal)
            .Select(group => new SequencePassRun(group.Key, ItemNumber(group.Key),
                SequenceEvidence.TryReconstructPlayback(group.OrderBy(evt => evt.Sequence), out var snapshot) && snapshot is not null &&
                    string.Equals(snapshot.ScopeId, group.Key, StringComparison.Ordinal) ? snapshot : null))
            .OrderBy(run => run.Item ?? int.MaxValue).ThenBy(run => run.ScopeId, StringComparer.Ordinal)];

    /// <summary>True when the scope's innermost iterator is a For Each of the definition.</summary>
    public static bool IsForEachPass(WorkflowDefinition definition, string scopeId)
    {
        var segments = scopeId.Split('/');
        return segments.Length >= 2 && definition.Nodes.GetValueOrDefault(segments[^2])?.Type == NodeTypes.ForEach;
    }

    public static int? ItemNumber(string scopeId) =>
        int.TryParse(scopeId[(scopeId.LastIndexOf('/') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : null;

    public static string OutputLabel(string state) => state switch
    {
        "completed" => "Completed",
        "failed" => "Failed",
        "cancelled" => "Cancelled",
        "skipped" => "Skipped",
        "abandoned" => "Outcome unknown",
        _ => "Dispatched"
    };

    /// <summary>The pass's status: an abandoned output makes the whole pass outcome-unknown, never a plain failure.</summary>
    public static string PassLabel(SequencePassRun run) => run switch
    {
        { Snapshot: null } => "Unreadable",
        { HasUnknownOutcome: true } => "Outcome unknown",
        { Snapshot.Status: "completed" } => "Completed",
        { Snapshot.Status: "failed" } => "Failed",
        { Snapshot.Status: "cancelled" } => "Cancelled",
        _ => "In progress"
    };

    public static string CssState(string state) => state is "abandoned" ? "abandoned" : state;
}
