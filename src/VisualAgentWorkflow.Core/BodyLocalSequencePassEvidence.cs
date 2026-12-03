namespace VisualAgentWorkflow.Core;

/// <summary>
/// Decision 0070 slice (b) increment 5 (internal only): reads restored pass-scoped Sequence evidence against the plan
/// of the run that recorded it. <see cref="SequenceEvidence.TryReconstructScopedPlayback"/> treats a scope as opaque
/// text; this reader also refuses any lifecycle event whose Sequence is not a body-local barrier of the plan, or whose
/// scope is not one the owning For Each (and the iterators the plan nests it in) can produce.
/// </summary>
internal static class BodyLocalSequencePassEvidence
{
    /// <summary>Stable name for a pass scope that the run's plan does not own.</summary>
    public const string ForgedScopeCode = "foreach.sequence-barrier.forged-scope";

    public static bool TryReconstructPlannedPlayback(WorkflowDefinition definition, StructuredActivationGraphPlan plan,
        IEnumerable<ExecutionEvent> executionEvents, out IReadOnlyList<SequencePlaybackSnapshot> snapshots,
        out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(executionEvents);
        snapshots = [];
        var lifecycle = executionEvents.Where(evt => SequenceEvidence.IsLifecycleEvent(evt.Kind)).ToArray();
        foreach (var evt in lifecycle)
        {
            if (!IsPlannedPassScope(definition, plan, evt.NodeId, evt.ScopeId, out var reason))
            {
                refusal = $"{ForgedScopeCode}: event {evt.Sequence} ({evt.Kind}) {reason}.";
                return false;
            }
        }
        if (!SequenceEvidence.TryReconstructScopedPlayback(lifecycle, out var read))
        {
            refusal = "The pass-scoped Sequence evidence does not reconstruct as complete runs.";
            return false;
        }
        refusal = null;
        snapshots = read;
        return true;
    }

    private static bool IsPlannedPassScope(WorkflowDefinition definition, StructuredActivationGraphPlan plan,
        string? sequenceNodeId, string? scopeId, out string reason)
    {
        var barrier = plan.SequenceBarriersByLoopNodeId.Values.FirstOrDefault(entry => entry.SequenceNodeId == sequenceNodeId);
        if (barrier is null)
        {
            reason = $"names Sequence '{sequenceNodeId}', which the plan does not hold as a body-local barrier";
            return false;
        }
        reason = $"names pass scope '{scopeId ?? "<root>"}', which the plan does not give For Each '{barrier.LoopNodeId}'";
        if (scopeId is null) return false;

        // Outermost iterator first: "{outer}/{n}/.../{loop}/{n}", each index canonical and within its iterator's bound.
        var chain = new List<string>();
        for (string? loop = barrier.LoopNodeId; loop is not null;
             loop = plan.RegionsByLoopNodeId.TryGetValue(loop, out var region) ? region.ParentLoopNodeId : null)
            chain.Insert(0, loop);
        var segments = scopeId.Split('/');
        if (segments.Length != chain.Count * 2) return false;
        for (var depth = 0; depth < chain.Count; depth++)
        {
            if (segments[depth * 2] != chain[depth] ||
                !IsCanonicalIndex(segments[depth * 2 + 1], MaximumPasses(definition, chain[depth])))
                return false;
        }
        return true;
    }

    private static int MaximumPasses(WorkflowDefinition definition, string loopNodeId) =>
        definition.Nodes.TryGetValue(loopNodeId, out var node) && node?.Type == NodeTypes.Loop
            ? node.Loop?.MaximumIterations ?? 0
            : WorkflowJsonArrayLimits.MaximumItems;

    private static bool IsCanonicalIndex(string text, int maximum) =>
        text.Length is > 0 and <= 9 && text[0] != '0' && text.All(char.IsAsciiDigit) &&
        int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) <= maximum;
}
