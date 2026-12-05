using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>
/// Decision 0070, inline Sequence in For Each: the persisted marker (<see cref="NodeDefinition.ForEach"/>), the marker-keyed validation
/// carve-out (increment 1) and the run-entry rules (increment 2). A marked For Each admits exactly one body-local Sequence barrier.
/// <see cref="ExecutionRefusal"/> names which entries may run it: the ordinary top-level runner entry and the local service entry, each
/// with a nonzero abandon grace.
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
    /// <summary>Pause, step and breakpoint controls are refused for a marked run (the barrier's pause behaviour is unproven).</summary>
    public const string ControlCode = "foreach.sequence.control";

    private const string GraceAdvice = " The host must supply a nonzero abandon grace: register SequenceDrainOptions with an AbandonGrace before AddLocalWorkflowRuntime " +
        "(Studio: set WorkflowStudio:SequenceAbandonGrace, in seconds).";

    private const string PinnedChildAdvice = " Put the per-item work in a pinned child workflow to run it elsewhere.";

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

    /// <summary>Whether this definition, or a pinned child workflow embedded in it, carries the persisted member.</summary>
    public static bool CarriesMemberDeep(WorkflowDefinition definition) => CarriesMemberDeep(definition, 0);

    private static bool CarriesMemberDeep(WorkflowDefinition definition, int depth) =>
        CarriesMember(definition) || depth < 16 && definition.Nodes.Values.Any(node =>
            node?.WorkflowCall?.Definition is { } child && CarriesMemberDeep(child, depth + 1));

    /// <summary>
    /// The run-time refusal for a definition carrying the marker, or null when this entry may run it. Only
    /// <see cref="ForEachSequenceEntry.Ordinary"/> and <see cref="ForEachSequenceEntry.Service"/> with a nonzero <paramref name="abandonGrace"/> run a marked definition; every other
    /// entry is refused with its own named reason (Decision 0070, increment 2 entry rules).
    /// </summary>
    public static ValidationIssue? ExecutionRefusal(WorkflowDefinition definition, ForEachSequenceEntry entry, TimeSpan? abandonGrace)
    {
        // A pinned child that carries the marker cannot run: child runs never inherit the grace, and the parent would already be running.
        var (callId, _) = definition.Nodes.FirstOrDefault(pair => pair.Value?.WorkflowCall?.Definition is { } child && CarriesMemberDeep(child));
        if (callId is not null)
            return new(EntryCode, $"nodes.{callId}.workflowCall",
                "A pinned child workflow with an inline For Each Sequence (forEach.bodySequence) cannot run: child runs do not inherit the abandon grace." + PinnedChildAdvice);
        var (nodeId, _) = definition.Nodes.FirstOrDefault(pair => pair.Value?.ForEach is not null);
        if (nodeId is null) return null;
        var path = $"nodes.{nodeId}.forEach";
        var reason = entry switch
        {
            ForEachSequenceEntry.Controlled => "controlled runs (pause, step, breakpoints) are not supported for an inline For Each Sequence",
            ForEachSequenceEntry.Checkpoint => "checkpoint runs are not supported for an inline For Each Sequence",
            ForEachSequenceEntry.Resume => "resuming a run is not supported for an inline For Each Sequence",
            ForEachSequenceEntry.ChildCall => "a child workflow run cannot run an inline For Each Sequence: child runs do not inherit the abandon grace",
            ForEachSequenceEntry.Nested => "only a top-level run on the ordinary dispatcher can run an inline For Each Sequence",
            _ => abandonGrace is { } grace && grace > TimeSpan.Zero ? null : "a nonzero abandon grace is required to run an inline For Each Sequence (a hung executor would otherwise hang the run)"
        };
        var runsHere = entry is ForEachSequenceEntry.Ordinary or ForEachSequenceEntry.Service;
        return reason is null ? null : new(EntryCode, path, $"{char.ToUpperInvariant(reason[0])}{reason[1..]}." +
            (runsHere ? GraceAdvice : PinnedChildAdvice));
    }

    /// <summary>
    /// The refusal for pausing, stepping or setting breakpoints on a marked run (or starting one paused), or null for an unmarked
    /// definition. The barrier holds a pass open across several Sequence routes and no test shows a pause at a node boundary inside it
    /// resumes or steps correctly, so the controls are refused rather than offered unproven. Cancel is unaffected.
    /// </summary>
    public static ValidationIssue? ControlRefusal(WorkflowDefinition definition)
    {
        var (nodeId, _) = definition.Nodes.FirstOrDefault(pair => pair.Value?.ForEach is not null);
        return nodeId is null ? null : new(ControlCode, $"nodes.{nodeId}.forEach",
            "Pause, step, breakpoints and starting paused are not supported for an inline For Each Sequence; start the run normally and cancel it if needed.");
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

/// <summary>The kind of run entry asking to run a definition that carries the inline For Each Sequence marker (Decision 0070).</summary>
public enum ForEachSequenceEntry
{
    /// <summary>The public ordinary runner entry at the top level of a run. The only entry that may run a marked definition, and only with a nonzero abandon grace.</summary>
    Ordinary,
    /// <summary>A controlled run (gate, pause, step) started through a public controlled runner method. Refused: pause and step are unproven for the barrier.</summary>
    Controlled,
    /// <summary>
    /// The local workflow runtime service (<c>LocalWorkflowRuntime</c>, so Studio and hosted runs). It drives the runner through a gate like a
    /// controlled run but refuses pause, step and breakpoints for a marked definition itself, so it may run one with a nonzero abandon grace.
    /// </summary>
    Service,
    /// <summary>A checkpointed run.</summary>
    Checkpoint,
    /// <summary>A resumed run.</summary>
    Resume,
    /// <summary>A pinned child workflow run started by a Workflow Call.</summary>
    ChildCall,
    /// <summary>Anything else: a nested activation frame or an internal proof entry.</summary>
    Nested
}
