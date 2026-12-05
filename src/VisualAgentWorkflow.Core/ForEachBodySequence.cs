using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>
/// Decision 0070, inline Sequence in For Each, increment 1: the persisted marker (<see cref="NodeDefinition.ForEach"/>) and the
/// marker-keyed validation carve-out. A marked For Each admits exactly one body-local Sequence barrier. This increment is persisted shape
/// and validation only: nothing in this build executes a marked definition, and <see cref="ExecutionRefusal"/> names the refusal.
/// </summary>
internal static class ForEachBodySequence
{
    public const string UnknownValueCode = "foreach.bodySequence.unknown";
    public const string NodeCode = "foreach.bodySequence.node";
    public const string SchemaCode = "foreach.bodySequence.schema";
    public const string BudgetCode = "foreach.sequence.budget";
    public const string RouteCode = "foreach.sequence.route";
    public const string ShapeCode = "foreach.sequence.shape";
    public const string EntryCode = "foreach.sequence.entry";

    /// <summary>Refusal text for a marked definition at publish and run entries until the runtime increment ships.</summary>
    public const string NotEnabledMessage =
        "An inline Sequence in a For Each body (forEach.bodySequence) is not enabled in this build: the marker is accepted for editing and saving, but a definition that carries it cannot be published or run. Put the per-item work in a pinned child workflow to run it.";

    /// <summary>Total body passes one run may charge, shared by every iterator and pinned child (Decision 0070 pool).</summary>
    public const int PassPool = WorkflowLoopLimits.MaximumTotalBodyPassesPerRun;

    public const int MinimumOutputs = 2;
    public const int MaximumOutputs = 4;

    /// <summary>Whether the definition declares a valid marker on a For Each node of the unified schema; the validator carve-out keys on this.</summary>
    public static bool IsMarked(WorkflowDefinition definition) =>
        definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
        definition.Nodes.Values.Any(node => node is { Type: NodeTypes.ForEach, ForEach.BodySequence: ForEachBodySequenceModes.PerItemBarrier });

    /// <summary>Whether any node carries the persisted member, whatever its value or node type.</summary>
    public static bool CarriesMember(WorkflowDefinition definition) =>
        definition.Nodes.Values.Any(node => node?.ForEach is not null);

    /// <summary>True when the static bound items x (1 + outputs) cannot be charged to <paramref name="pool"/> in one run.</summary>
    public static bool ExceedsPool(int maximumItems, int outputs, int pool) => (long)maximumItems * (1 + outputs) > pool;

    /// <summary>The run-time refusal for a definition carrying the marker, or null. Every publish and run entry applies it.</summary>
    public static ValidationIssue? ExecutionRefusal(WorkflowDefinition definition)
    {
        var (nodeId, _) = definition.Nodes.FirstOrDefault(pair => pair.Value?.ForEach is not null);
        return nodeId is null ? null : new(EntryCode, $"nodes.{nodeId}.forEach", NotEnabledMessage);
    }

    /// <summary>Member checks that hold on every schema: the value, the node type and the schema family.</summary>
    public static void ValidateMember(WorkflowDefinition definition, Action<string, string, string> error)
    {
        foreach (var (id, node) in definition.Nodes)
        {
            if (node?.ForEach is not { } marker) continue;
            var path = $"nodes.{id}.forEach";
            if (node.Type != NodeTypes.ForEach)
                error(NodeCode, path, "The forEach configuration is valid only on a For Each node.");
            else if (definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph)
                error(SchemaCode, path, "The forEach configuration requires schema 2.0.");
            if (marker.BodySequence != ForEachBodySequenceModes.PerItemBarrier)
                error(UnknownValueCode, $"{path}.bodySequence",
                    $"forEach.bodySequence must be '{ForEachBodySequenceModes.PerItemBarrier}'.");
        }
    }

    /// <summary>
    /// Whole-definition counts of the admitted shape: one iterator (the marked For Each) and one Sequence of two to four outputs.
    /// Needs no topology, so it reports even when the loop topology proof fails.
    /// </summary>
    public static void ValidateCounts(WorkflowDefinition definition, Action<string, string, string> error)
    {
        var iterators = definition.Nodes.Where(pair => pair.Value?.Type is NodeTypes.ForEach or NodeTypes.Loop).ToArray();
        var marked = iterators.Where(pair => pair.Value.Type == NodeTypes.ForEach && pair.Value.ForEach?.BodySequence == ForEachBodySequenceModes.PerItemBarrier).ToArray();
        foreach (var (id, node) in iterators.Where(pair => marked.Length != 1 || marked[0].Key != pair.Key))
            error(ShapeCode, $"nodes.{id}", node.Type == NodeTypes.Loop
                ? "A definition with an inline For Each Sequence has exactly one iterator; a Loop is not allowed beside it."
                : "A definition with an inline For Each Sequence has exactly one iterator; a second or nested For Each is not allowed.");
        var sequences = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.Sequence).ToArray();
        if (sequences.Length == 0)
            foreach (var (id, _) in marked)
                error(ShapeCode, $"nodes.{id}.forEach", "A marked For Each requires one Sequence in its body; remove the marker or add the Sequence.");
        foreach (var (id, node) in sequences.Skip(1))
            error(ShapeCode, $"nodes.{id}", "A marked For Each admits exactly one Sequence in the whole definition.");
        foreach (var (id, node) in sequences)
            if (node.Sequence is { Outputs.IsDefault: false } configuration &&
                configuration.Outputs.Length is < MinimumOutputs or > MaximumOutputs)
                error(ShapeCode, $"nodes.{id}.sequence", $"An inline For Each Sequence has {MinimumOutputs} to {MaximumOutputs} outputs.");
        if (sequences.Length >= 1 && marked.Length >= 1 && sequences[0].Value.Sequence is { Outputs.IsDefault: false } first &&
            ExceedsPool(WorkflowJsonArrayLimits.MaximumItems, first.Outputs.Length, PassPool))
            error(BudgetCode, $"nodes.{marked[0].Key}.forEach",
                $"Up to {WorkflowJsonArrayLimits.MaximumItems} items x (1 + {first.Outputs.Length} outputs) exceeds the run's {PassPool}-pass pool.");
    }

    /// <summary>Checks that need the proven topology: the Sequence is inside the body, and the body and routes hold only admitted nodes.</summary>
    public static void ValidateTopology(WorkflowDefinition definition, LoopFeedbackTopologyProof topology, Action<string, string, string> error)
    {
        foreach (var region in topology.Regions)
        {
            var iterator = definition.Nodes[region.LoopNodeId];
            if (iterator.ForEach?.BodySequence != ForEachBodySequenceModes.PerItemBarrier) continue;
            if (region.SequenceBarrier is not { } barrier)
            {
                if (definition.Nodes.Values.Any(node => node?.Type == NodeTypes.Sequence))
                    error(ShapeCode, $"nodes.{region.LoopNodeId}.forEach", "The Sequence must be in the marked For Each body, and every output must return to the For Each.");
                continue;
            }
            var routeNodes = barrier.RouteNodeIds.ToHashSet(StringComparer.Ordinal);
            foreach (var nodeId in region.BodyNodeIds)
                if (nodeId != region.BodyAnchorNodeId && nodeId != barrier.SequenceNodeId && !routeNodes.Contains(nodeId))
                    error(ShapeCode, $"nodes.{nodeId}", "The marked For Each body holds only its Sequence and the Sequence output routes.");
            foreach (var nodeId in barrier.RouteNodeIds)
            {
                var node = definition.Nodes[nodeId];
                if (node.Type is not (NodeTypes.Agent or NodeTypes.SequenceReverse or NodeTypes.SequenceUppercase))
                    error(RouteCode, $"nodes.{nodeId}", $"A '{node.Type}' node is not allowed on an inline For Each Sequence route; use an Agent, Sequence Reverse or Sequence Uppercase.");
                else if (node.Agent is { Tools.IsDefaultOrEmpty: false })
                    error(RouteCode, $"nodes.{nodeId}.agent.tools", "An Agent on an inline For Each Sequence route cannot bind tools in this build: tool approval is unproven there.");
            }
        }
    }
}
