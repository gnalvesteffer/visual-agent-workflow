using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>
/// The Studio toggle for the inline For Each Sequence marker (Decision 0070, increment 3). Pure like every <see cref="GraphEditing"/> operation: it
/// returns a new definition and throws <see cref="ArgumentException"/> on a rejected edit, so undo and redo stay snapshots of immutable definitions.
/// </summary>
public static partial class GraphEditing
{
    private static readonly string[] ForEachSequenceIssuePrefixes = ["foreach.sequence.", "foreach.bodySequence.", "foreach.break.", "loop."];

    /// <summary>
    /// Why <paramref name="nodeId"/> cannot take the per-item Sequence marker now, or <c>null</c> when marking it gives a graph the validator's
    /// carve-out accepts. The reason is the validator's own wording for the first marker-related issue the marked graph would have, so the
    /// toggle never promises a shape the validator would reject. An already marked For Each reports <c>null</c>.
    /// </summary>
    public static string? ForEachBodySequenceProblem(WorkflowDefinition definition, string nodeId) =>
        ForEachBodySequenceBlockingIssue(definition, nodeId)?.Message;

    /// <summary>The validator issue behind <see cref="ForEachBodySequenceProblem"/>, so a host can attach guidance for its code; <c>null</c> when marking is allowed.</summary>
    public static ValidationIssue? ForEachBodySequenceBlockingIssue(WorkflowDefinition definition, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(definition);
        const string Path = "nodes.";
        if (!definition.Nodes.TryGetValue(nodeId ?? "", out var node) || node is null) return new("foreach.bodySequence.node", Path, "Choose an existing For each node.");
        if (node.Type != NodeTypes.ForEach) return new("foreach.bodySequence.node", Path + nodeId, "Only a For each node can run a Sequence once per item.");
        if (definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph) return new("foreach.bodySequence.schema", Path + nodeId, "Running a Sequence once per item requires schema 2.0.");
        if (node.ForEach?.BodySequence == ForEachBodySequenceModes.PerItemBarrier) return null;
        var marked = definition with { Nodes = definition.Nodes.SetItem(nodeId!, node with { ForEach = new(ForEachBodySequenceModes.PerItemBarrier) }) };
        // A leftover "unsupported" issue means another iterator is still unmarked; report the specific shape issue first when there is one.
        return WorkflowValidator.Validate(marked)
            .Where(issue => ForEachSequenceIssuePrefixes.Any(prefix => issue.Code.StartsWith(prefix, StringComparison.Ordinal)))
            .OrderBy(issue => issue.Code.EndsWith(".unsupported", StringComparison.Ordinal))
            .Cast<ValidationIssue?>()
            .FirstOrDefault();
    }

    /// <summary>
    /// Writes (<paramref name="enabled"/>) or clears the persisted <c>forEach.bodySequence</c> marker on a For Each node. Enabling is refused when
    /// <see cref="ForEachBodySequenceProblem"/> names a problem. Disabling is always allowed, even for a marked graph the validator now rejects, so an
    /// author can back out; the unmarked graph then reports the draftable <c>foreach.sequence.unsupported</c> issue. Setting the state the node already
    /// has returns <paramref name="definition"/> unchanged.
    /// </summary>
    public static WorkflowDefinition SetForEachBodySequence(WorkflowDefinition definition, string nodeId, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!definition.Nodes.TryGetValue(nodeId ?? "", out var node) || node is null) throw new ArgumentException("Unknown node.", nameof(nodeId));
        if (node.Type != NodeTypes.ForEach) throw new ArgumentException("Only a For each node can run a Sequence once per item.", nameof(nodeId));
        var marked = node.ForEach?.BodySequence == ForEachBodySequenceModes.PerItemBarrier;
        if (enabled == marked && (enabled || node.ForEach is null)) return definition;
        if (!enabled)
            return definition with { Nodes = definition.Nodes.SetItem(nodeId!, node with { ForEach = null }) };
        if (ForEachBodySequenceProblem(definition, nodeId!) is { } problem) throw new ArgumentException(problem, nameof(nodeId));
        return ReplaceNode(definition, nodeId!, node with { ForEach = new(ForEachBodySequenceModes.PerItemBarrier) });
    }
}
