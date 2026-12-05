using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>One finding of <see cref="WorkflowChildExtraction"/>. <c>Code</c> is a stable contract; <c>Severity</c> is <c>error</c> or <c>info</c>.</summary>
public sealed record WorkflowChildExtractionDiagnostic(string Code, string Severity, string Path, string Message);

/// <summary>The child workflow's boundary and the parent identities the planner will rewire.</summary>
public sealed record WorkflowChildExtractionBoundary(
    string ChildWorkflowId,
    string ForEachNodeId,
    string CallNodeId,
    string InputDataType,
    string OutputDataType,
    PortReference? InputSource,
    PortReference? OutputSource,
    ImmutableArray<string> ParameterIds,
    ImmutableArray<string> RegionNodeIds)
{
    /// <summary>
    /// The outside values the child receives as fields of one shaped json Input, in field order; empty when the region reads at most one
    /// outside value (which then crosses as the plain string or json Input). Each field is read in the child by a <c>core.object.get</c>
    /// and filled in the parent by one pin of a <c>core.object.make</c>.
    /// </summary>
    public ImmutableArray<WorkflowChildExtractionPackedInput> PackedInputs { get; init; } = [];
    /// <summary>The closed shape of the packed child Input; null unless <see cref="PackedInputs"/> is non-empty.</summary>
    public JsonObjectShape? InputShape { get; init; }
    /// <summary>The Make object node <c>Bind</c> adds to the parent; null unless <see cref="PackedInputs"/> is non-empty.</summary>
    public string? PackNodeId { get; init; }
}

/// <summary>One outside value packed into the child's Input: the stable field ID, its display name, its scalar wire type and the parent port that feeds it.</summary>
public sealed record WorkflowChildExtractionPackedInput(string FieldId, string Name, string DataType, PortReference Source);

/// <summary>The outcome of <see cref="WorkflowChildExtractionPlan.Bind"/>; the definition and layout exist only when no error was raised.</summary>
public sealed record WorkflowChildExtractionBinding(
    WorkflowDefinition? Definition,
    WorkflowLayout? Layout,
    string? CallNodeId,
    ImmutableArray<WorkflowChildExtractionDiagnostic> Diagnostics)
{
    public bool IsBound => Definition is not null;
}

/// <summary>
/// Pure, deferred plan for turning one Sequence and its routes inside a For Each body into a pinned child workflow call
/// (Decision 0070, "Extract selection to child workflow: review outcome"). Nothing here publishes, saves or mutates.
/// </summary>
public sealed class WorkflowChildExtractionPlan
{
    internal sealed record State(WorkflowDefinition Source, WorkflowLayout Layout, ImmutableHashSet<string> Region,
        string SequenceNodeId, ConnectionDefinition Entry, ImmutableArray<string> ExitExecutionIds,
        ImmutableArray<string> CrossingDataIds, ImmutableArray<string> ExitDataIds);

    private readonly State? state;

    internal WorkflowChildExtractionPlan(ImmutableArray<WorkflowChildExtractionDiagnostic> diagnostics,
        WorkflowDefinition? childDraft = null, WorkflowLayout? childLayout = null,
        WorkflowChildExtractionBoundary? boundary = null, string? expectedContentHash = null, State? state = null)
    {
        Diagnostics = diagnostics;
        ChildDraft = childDraft;
        ChildLayout = childLayout;
        Boundary = boundary;
        ExpectedContentHash = expectedContentHash;
        this.state = state;
    }

    public ImmutableArray<WorkflowChildExtractionDiagnostic> Diagnostics { get; }
    public bool IsExtractable => ChildDraft is not null;
    /// <summary>A schema 2.0 child draft that already passes <see cref="WorkflowValidator.Validate"/>; publishing it is a separate, explicit step.</summary>
    public WorkflowDefinition? ChildDraft { get; }
    public WorkflowLayout? ChildLayout { get; }
    public WorkflowChildExtractionBoundary? Boundary { get; }
    /// <summary>The content hash the published child revision must have.</summary>
    public string? ExpectedContentHash { get; }

    /// <summary>
    /// Builds the pinned call from a published revision of <see cref="ChildDraft"/>, rewires the selection's entry and exit,
    /// and removes the selected nodes. Refuses (without throwing) a revision whose content hash or boundary differs from the
    /// plan, or a result that does not validate.
    /// </summary>
    public WorkflowChildExtractionBinding Bind(PublishedWorkflowRevision published) =>
        state is null || Boundary is null || ExpectedContentHash is null
            ? throw new InvalidOperationException("A refused plan cannot be bound; read Diagnostics.")
            : WorkflowChildExtraction.Bind(state, Boundary, ExpectedContentHash, published);
}

/// <summary>Stable refusal codes. A refused plan carries one or more of these as <c>error</c> diagnostics.</summary>
public static class WorkflowChildExtractionCodes
{
    public const string NotRegion = "extract.selection.not-region";
    public const string RouteLeavesRegion = "extract.route.leaves-region";
    public const string UnsupportedNode = "extract.node.unsupported";
    public const string VariableAccess = "extract.variable.access";
    public const string ShapedJson = "extract.json.shaped";
    public const string MultipleExits = "extract.exit.multiple";
    public const string CrossingType = "extract.crossing.type";
    /// <summary>The region reads several outside values and they cannot be packed into one object input (a json or array value, or more than 32 values).</summary>
    public const string MultipleCrossingInputs = "extract.crossing.multiple";
    public const string ChildId = "extract.child-id";
    public const string Limit = "extract.limit";
    public const string ChildInvalid = "extract.child.invalid";
    public const string BindHash = "extract.bind.hash";
    public const string BindBoundary = "extract.bind.boundary";
    public const string BindParentInvalid = "extract.bind.parent-invalid";
    public const string PreviewBudget = "extract.preview.budget";
    public const string PreviewPacking = "extract.preview.packing";
}

/// <summary>
/// Core-only planner. Slice 1: exactly one Sequence plus all of its routes inside a For Each body. There is no Studio action,
/// no publish and no state; the caller publishes <see cref="WorkflowChildExtractionPlan.ChildDraft"/> through the existing path
/// and passes the published revision to <see cref="WorkflowChildExtractionPlan.Bind"/>.
/// </summary>
public static class WorkflowChildExtraction
{
    public const int MaximumChildNodes = 256;
    public const int MaximumParameters = 64;

    private static readonly ImmutableHashSet<string> UnsupportedTypes = ImmutableHashSet.Create(StringComparer.Ordinal,
        NodeTypes.Input, NodeTypes.Output, NodeTypes.ForEach, NodeTypes.Loop, NodeTypes.LoopBody, NodeTypes.Break, NodeTypes.Wait,
        NodeTypes.ParallelFork, NodeTypes.ParallelBranch, NodeTypes.ParallelJoin, NodeTypes.ParallelRendezvous,
        NodeTypes.Condition, NodeTypes.BooleanBranch, NodeTypes.Merge, NodeTypes.Terminate,
        NodeTypes.FunctionInput, NodeTypes.FunctionOutput);

    public static WorkflowChildExtractionPlan Prepare(WorkflowDefinition source, WorkflowLayout layout,
        IEnumerable<string> selection, string childId)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(selection);
        WorkflowLayoutJson.Validate(layout, source);
        var selected = selection.ToImmutableHashSet(StringComparer.Ordinal);

        var refusal = CheckIdentity(source, selected, childId) ?? CheckNodes(source, selected);
        if (refusal is { } refused) return Refused(refused);

        var sequenceId = selected.Single(id => source.Nodes[id].Type == NodeTypes.Sequence);
        var routes = TraceRoutes(source, selected, sequenceId);
        if (routes.Issues is { Length: > 0 }) return Refused(routes.Issues);

        var wires = ClassifyData(source, layout, selected);
        if (wires.Issues is { Length: > 0 }) return Refused(wires.Issues);

        var inputId = Unique("input", selected);
        var outputId = Unique("output", selected);
        var callNodeId = Unique("call", source.Nodes.Keys.ToHashSet(StringComparer.Ordinal));
        var parameterIds = selected.SelectMany(id => ParameterIds(source.Nodes[id])).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToImmutableArray();
        if (selected.Count + 2 > MaximumChildNodes || parameterIds.Length > MaximumParameters)
            return Refused(Error(WorkflowChildExtractionCodes.Limit, "selection",
                selected.Count + 2 > MaximumChildNodes
                    ? $"The child would hold {selected.Count + 2} nodes; a workflow holds at most {MaximumChildNodes}."
                    : $"The region uses {parameterIds.Length} workflow parameters; a call maps at most {MaximumParameters}."));

        var packed = wires.PackedInputs;
        var inputType = packed.IsDefaultOrEmpty ? wires.InputType ?? WorkflowDataTypes.String : WorkflowDataTypes.Json;
        var outputType = wires.OutputType ?? inputType;
        var child = BuildChild(source, selected, childId, inputId, outputId, inputType, outputType, routes, wires, parameterIds);
        var childIssues = WorkflowValidator.Validate(child);
        if (!childIssues.IsEmpty)
            return Refused(Error(WorkflowChildExtractionCodes.ChildInvalid, "childDraft",
                "The extracted child does not validate: " + string.Join("; ", childIssues.Select(issue => $"{issue.Code} ({issue.Path})"))));

        var childLayout = BuildChildLayout(source, layout, child, selected, inputId, outputId);
        WorkflowLayoutJson.Validate(childLayout, child);
        var boundary = new WorkflowChildExtractionBoundary(childId, routes.OwnerId!, callNodeId, inputType, outputType,
            wires.InputSource, wires.OutputSource, parameterIds, [.. selected.Order(StringComparer.Ordinal)])
        {
            PackedInputs = packed.IsDefault ? [] : packed,
            InputShape = packed.IsDefaultOrEmpty ? null : PackedShape(packed),
            PackNodeId = packed.IsDefaultOrEmpty ? null : Unique("pack", source.Nodes.Keys.Append(callNodeId).ToHashSet(StringComparer.Ordinal))
        };
        var diagnostics = ImmutableArray.Create(new WorkflowChildExtractionDiagnostic(WorkflowChildExtractionCodes.PreviewBudget, "info",
            $"nodes.{routes.OwnerId}",
            $"Each item now runs the region as a pinned child call. The call still spends one body pass per item from the shared " +
            $"{WorkflowLoopLimits.MaximumTotalBodyPassesPerRun:N0}-pass run pool, and the child runs inside that same pool. Run evidence for the region " +
            $"now records under the call scope '{routes.OwnerId}/N/{callNodeId}' (one child run per item) instead of '{routes.OwnerId}/N'."));
        if (!packed.IsDefaultOrEmpty)
            diagnostics = diagnostics.Add(new(WorkflowChildExtractionCodes.PreviewPacking, "info", $"nodes.{routes.OwnerId}",
                $"The region reads {packed.Length} outside values. The child takes one object input: the parent gets a Make object node that packs " +
                $"{string.Join(", ", packed.Select(input => $"{input.Name} ({input.DataType})"))}, and the child reads each field back with a Get object field node."));
        return new(diagnostics, child, childLayout, boundary, ExpectedHash(child),
            new(source, layout, selected, sequenceId, routes.Entry!, routes.ExitExecutionIds, wires.CrossingIds, wires.ExitIds));
    }

    private static JsonObjectShape PackedShape(ImmutableArray<WorkflowChildExtractionPackedInput> packed) =>
        new([.. packed.Select(input => new JsonObjectFieldShape(input.FieldId, input.Name, input.DataType, true))]);

    private static WorkflowChildExtractionPlan Refused(ImmutableArray<WorkflowChildExtractionDiagnostic> issues) => new(issues);

    private static ImmutableArray<WorkflowChildExtractionDiagnostic> Error(string code, string path, string message) =>
        [new(code, "error", path, message)];

    private static string ExpectedHash(WorkflowDefinition draft) =>
        WorkflowJson.ComputeHash(WorkflowJson.Deserialize(WorkflowJson.Serialize(draft)));

    private static string Unique(string preferred, ISet<string> used)
    {
        var candidate = preferred;
        for (var suffix = 2; used.Contains(candidate); suffix++) candidate = $"{preferred}-{suffix}";
        return candidate;
    }

    private static bool ValidChildId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 128 &&
        char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static ImmutableArray<WorkflowChildExtractionDiagnostic>? CheckIdentity(WorkflowDefinition source,
        ImmutableHashSet<string> selected, string childId)
    {
        if (!ValidChildId(childId))
            return Error(WorkflowChildExtractionCodes.ChildId, "childId",
                "Choose a child workflow ID of at most 128 letters, digits, dots, dashes or underscores, starting with a letter or digit.");
        if (string.Equals(childId, source.WorkflowId, StringComparison.Ordinal) ||
            source.Nodes.Values.Any(node => string.Equals(node.WorkflowCall?.WorkflowId, childId, StringComparison.Ordinal)))
            return Error(WorkflowChildExtractionCodes.ChildId, "childId",
                $"The ID '{childId}' is already used by this workflow or one of its pinned calls; choose a new child workflow ID.");
        if (selected.Count == 0)
            return Error(WorkflowChildExtractionCodes.NotRegion, "selection", "Select one Sequence node and its routes.");
        if (selected.FirstOrDefault(id => !source.Nodes.ContainsKey(id)) is { } missing)
            return Error(WorkflowChildExtractionCodes.NotRegion, "selection", $"Selected node '{missing}' does not exist.");
        return selected.Count(id => source.Nodes[id].Type == NodeTypes.Sequence) == 1 ? null
            : Error(WorkflowChildExtractionCodes.NotRegion, "selection", "The selection must contain exactly one Sequence node.");
    }

    private static ImmutableArray<WorkflowChildExtractionDiagnostic>? CheckNodes(WorkflowDefinition source, ImmutableHashSet<string> selected)
    {
        var issues = ImmutableArray.CreateBuilder<WorkflowChildExtractionDiagnostic>();
        foreach (var id in selected.Order(StringComparer.Ordinal))
        {
            var type = source.Nodes[id].Type;
            if (type is NodeTypes.VariableGet or NodeTypes.VariableSet)
                issues.Add(new(WorkflowChildExtractionCodes.VariableAccess, "error", $"nodes.{id}",
                    "A region that reads or writes a workflow variable cannot move into a child: run-scoped variables are not shared with a called workflow."));
            else if (UnsupportedTypes.Contains(type))
                issues.Add(new(WorkflowChildExtractionCodes.UnsupportedNode, "error", $"nodes.{id}",
                    $"A '{type}' node cannot be extracted into a child workflow."));
        }
        return issues.Count == 0 ? null : issues.ToImmutable();
    }

    private sealed record Routes(ImmutableArray<WorkflowChildExtractionDiagnostic> Issues, ConnectionDefinition? Entry,
        ImmutableArray<string> ExitExecutionIds, string? OwnerId);

    private static Routes TraceRoutes(WorkflowDefinition source, ImmutableHashSet<string> selected, string sequenceId)
    {
        var execution = (source.ExecutionConnections ?? ImmutableSortedDictionary<string, ConnectionDefinition>.Empty).ToArray();
        Routes Fail(string code, string message) => new(Error(code, "selection", message), null, [], null);

        var entries = execution.Where(pair => selected.Contains(pair.Value.Target.NodeId) && !selected.Contains(pair.Value.Source.NodeId)).ToArray();
        if (entries.Length != 1 || entries[0].Value.Target != new PortReference(sequenceId, "execute"))
            return Fail(WorkflowChildExtractionCodes.NotRegion,
                "The region needs exactly one execution entry, into the Sequence's execute pin, and no other execution wire from outside.");

        var outgoing = execution.Where(pair => selected.Contains(pair.Value.Source.NodeId)).ToLookup(pair => pair.Value.Source.NodeId);
        foreach (var output in source.Nodes[sequenceId].Sequence?.Outputs ?? [])
            if (outgoing[sequenceId].Count(pair => pair.Value.Source.PortId == SequenceOutputLimits.PinId(output.Id)) != 1)
                return Fail(WorkflowChildExtractionCodes.RouteLeavesRegion, $"Sequence output '{output.Id}' must lead to exactly one route.");

        var reached = new HashSet<string>(StringComparer.Ordinal) { sequenceId };
        var arrivals = new Dictionary<string, int>(StringComparer.Ordinal);
        var exits = new List<KeyValuePair<string, ConnectionDefinition>>();
        var pending = new Queue<string>([sequenceId]);
        while (pending.Count > 0)
        {
            var node = pending.Dequeue();
            var edges = outgoing[node].ToArray();
            if (node != sequenceId && edges.Length != 1)
                return Fail(edges.Length == 0 ? WorkflowChildExtractionCodes.RouteLeavesRegion : WorkflowChildExtractionCodes.NotRegion,
                    edges.Length == 0
                        ? $"The route through '{node}' ends without returning to the For Each."
                        : $"Node '{node}' branches its execution, so the routes are ambiguous.");
            foreach (var pair in edges)
            {
                var target = pair.Value.Target;
                if (selected.Contains(target.NodeId))
                {
                    arrivals[target.NodeId] = arrivals.GetValueOrDefault(target.NodeId) + 1;
                    if (arrivals[target.NodeId] > 1)
                        return Fail(WorkflowChildExtractionCodes.NotRegion, $"Node '{target.NodeId}' is reached by more than one route, so the routes are ambiguous.");
                    if (reached.Add(target.NodeId)) pending.Enqueue(target.NodeId);
                }
                else if (source.Nodes.TryGetValue(target.NodeId, out var targetNode) && targetNode.Type == NodeTypes.ForEach && target.PortId == "feedback")
                    exits.Add(pair);
                else
                    return Fail(WorkflowChildExtractionCodes.RouteLeavesRegion,
                        $"A route continues to '{target.NodeId}', outside the selection and not back to a For Each; select the whole route or none of it.");
            }
        }
        if (selected.FirstOrDefault(id => !reached.Contains(id)) is { } stray)
            return Fail(WorkflowChildExtractionCodes.NotRegion, $"Selected node '{stray}' is not on a route of the Sequence.");
        var owners = exits.Select(pair => pair.Value.Target.NodeId).Distinct(StringComparer.Ordinal).ToArray();
        if (owners.Length != 1)
            return Fail(WorkflowChildExtractionCodes.RouteLeavesRegion, "The routes must all return to the feedback pin of one For Each.");
        if (!InBody(execution, owners[0], entries[0].Value.Source))
            return Fail(WorkflowChildExtractionCodes.NotRegion, $"The Sequence is not on the body path of For Each '{owners[0]}'.");
        return new([], entries[0].Value, [.. exits.Select(pair => pair.Key).Order(StringComparer.Ordinal)], owners[0]);
    }

    private static bool InBody(KeyValuePair<string, ConnectionDefinition>[] execution, string ownerId, PortReference entrySource)
    {
        if (entrySource == new PortReference(ownerId, "body")) return true;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>(execution.Where(pair => pair.Value.Source == new PortReference(ownerId, "body"))
            .Select(pair => pair.Value.Target.NodeId));
        while (pending.TryDequeue(out var node))
            if (visited.Add(node))
                foreach (var (_, edge) in execution.Where(pair => pair.Value.Source.NodeId == node && pair.Value.Target.NodeId != ownerId))
                    pending.Enqueue(edge.Target.NodeId);
        return visited.Contains(entrySource.NodeId);
    }

    private sealed record Wires(ImmutableArray<WorkflowChildExtractionDiagnostic> Issues, PortReference? InputSource, string? InputType,
        PortReference? OutputSource, string? OutputType, ImmutableArray<string> CrossingIds, ImmutableArray<string> ExitIds,
        ImmutableArray<WorkflowChildExtractionPackedInput> PackedInputs = default);

    private static Wires ClassifyData(WorkflowDefinition source, WorkflowLayout layout, ImmutableHashSet<string> selected)
    {
        Wires Fail(string code, string message) => new(Error(code, "selection", message), null, null, null, null, [], []);
        var crossing = source.Connections.Where(pair => !selected.Contains(pair.Value.Source.NodeId) && selected.Contains(pair.Value.Target.NodeId)).ToArray();
        var exiting = source.Connections.Where(pair => selected.Contains(pair.Value.Source.NodeId) && !selected.Contains(pair.Value.Target.NodeId)).ToArray();
        var inputs = crossing.Select(pair => pair.Value.Source).Distinct().ToArray();
        var packing = inputs.Length > 1;

        foreach (var (id, wire) in crossing.Concat(exiting))
        {
            if (GraphFunctionExtraction.CrossesShapedJson(source, wire))
                return Fail(WorkflowChildExtractionCodes.ShapedJson, $"Wire '{id}' carries a shaped JSON object across the selection boundary; shaped json crossings are not supported.");
            var type = SourceType(source, wire.Source);
            var isInput = !selected.Contains(wire.Source.NodeId);
            if (packing && isInput)
            {
                if (!JsonObjectShapes.IsFieldType(type))
                    return Fail(WorkflowChildExtractionCodes.MultipleCrossingInputs,
                        $"The region reads {inputs.Length} outside values, which would be packed into one object input, but wire '{id}' carries '{type ?? "an unknown type"}' and only string, integer, number and boolean values can be packed; route the values through text first.");
            }
            else if (type is not (WorkflowDataTypes.String or WorkflowDataTypes.Json))
                return Fail(WorkflowChildExtractionCodes.CrossingType,
                    $"Wire '{id}' carries '{type ?? "an unknown type"}' across the selection boundary; a child call carries only string or json.");
        }
        if (inputs.Length > JsonObjectShapeLimits.MaximumFields)
            return Fail(WorkflowChildExtractionCodes.MultipleCrossingInputs,
                $"The region reads {inputs.Length} outside values, but a packed object input holds at most {JsonObjectShapeLimits.MaximumFields}; combine some of them first.");
        var outputs = exiting.Select(pair => pair.Value.Source).Distinct().ToArray();
        if (outputs.Length > 1)
            return Fail(WorkflowChildExtractionCodes.MultipleExits, "The region sends more than one value to the rest of the graph, but a child call has a single output pin.");
        return new([], packing ? null : inputs.SingleOrDefault(), inputs.Length == 1 ? SourceType(source, inputs[0]) : null,
            outputs.SingleOrDefault(), outputs.Length == 1 ? SourceType(source, outputs[0]) : null,
            [.. crossing.Select(pair => pair.Key).Order(StringComparer.Ordinal)], [.. exiting.Select(pair => pair.Key).Order(StringComparer.Ordinal)],
            packing ? Pack(source, layout, inputs) : []);
    }

    /// <summary>Field IDs derive from the source port (never random) so the same region always plans the same child and a retry can reuse it.</summary>
    private static ImmutableArray<WorkflowChildExtractionPackedInput> Pack(WorkflowDefinition source, WorkflowLayout layout, PortReference[] inputs)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var packed = ImmutableArray.CreateBuilder<WorkflowChildExtractionPackedInput>();
        foreach (var port in inputs.OrderBy(port => port.NodeId, StringComparer.Ordinal).ThenBy(port => port.PortId, StringComparer.Ordinal))
        {
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(port.NodeId + "\n" + port.PortId))).ToLowerInvariant();
            var length = 8;
            while (!used.Add("field-" + digest[..length])) length++;
            var label = layout.Nodes.TryGetValue(port.NodeId, out var presentation) && !string.IsNullOrWhiteSpace(presentation.Label) ? presentation.Label.Trim() : port.NodeId;
            var name = port.PortId is "out" ? label : $"{label} {port.PortId}";
            packed.Add(new("field-" + digest[..length], name.Length > JsonObjectShapeLimits.MaximumNameCharacters ? name[..JsonObjectShapeLimits.MaximumNameCharacters] : name,
                SourceType(source, port)!, port));
        }
        return packed.ToImmutable();
    }

    private static string? SourceType(WorkflowDefinition source, PortReference port) =>
        source.Nodes.TryGetValue(port.NodeId, out var node)
            ? WorkflowPorts.Explicit(node).FirstOrDefault(candidate => candidate.Id == port.PortId &&
                candidate.Kind == WorkflowPortKind.Data && candidate.Direction == WorkflowPortDirection.Output)?.DataType
            : null;

    private static IEnumerable<string> ParameterIds(NodeDefinition node) =>
        new[] { node.ParameterId, node.Agent?.ReasoningEffortParameterId, node.Agent?.MaxOutputTokensParameterId, node.Agent?.MaxTotalTokensParameterId }
            .Concat((node.Agent?.UserMessage?.Parts ?? []).Where(part => part.Kind == "parameter").Select(part => part.Value))
            .Concat((node.TextTemplate?.Parts ?? []).Where(part => part.Kind == "parameter").Select(part => part.Value))
            .OfType<string>();

    private static WorkflowDefinition BuildChild(WorkflowDefinition source, ImmutableHashSet<string> selected, string childId,
        string inputId, string outputId, string inputType, string outputType, Routes routes, Wires wires, ImmutableArray<string> parameterIds)
    {
        var json = WorkflowDataTypes.Json;
        var packed = wires.PackedInputs.IsDefault ? [] : wires.PackedInputs;
        var nodes = selected.ToImmutableSortedDictionary(id => id, id => source.Nodes[id], StringComparer.Ordinal)
            .Add(inputId, new(NodeTypes.Input, "1.0.0") { InputDataType = inputType == json ? json : null, InputShape = packed.IsEmpty ? null : PackedShape(packed) })
            .Add(outputId, new(NodeTypes.Output, "1.0.0") { OutputDataType = outputType == json ? json : null });
        var data = source.Connections.Where(pair => selected.Contains(pair.Value.Source.NodeId) && selected.Contains(pair.Value.Target.NodeId))
            .ToImmutableSortedDictionary(StringComparer.Ordinal).ToBuilder();
        var readers = new Dictionary<PortReference, string>();
        var usedNodeIds = selected.Concat([inputId, outputId]).ToHashSet(StringComparer.Ordinal);
        foreach (var input in packed)
        {
            // One typed read per packed value; every crossing wire from that value now leaves the read.
            var readerId = Unique("pack-get", usedNodeIds);
            usedNodeIds.Add(readerId);
            readers[input.Source] = readerId;
            nodes = nodes.Add(readerId, new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(input.FieldId, input.DataType) });
            var readWire = Unique("child-pack-read", data.Keys.ToHashSet(StringComparer.Ordinal));
            data[readWire] = new(new(inputId, "out"), new(readerId, "in"), "data");
        }
        foreach (var id in wires.CrossingIds)
        {
            var origin = source.Connections[id].Source;
            data[id] = source.Connections[id] with { Source = readers.TryGetValue(origin, out var reader) ? new(reader, "out") : new(inputId, "out") };
        }
        if (wires.OutputSource is { } exit) data["child-output"] = new(exit, new(outputId, "in"), "data");
        else data["child-output"] = new(new(inputId, "out"), new(outputId, "in"), "data");
        var execution = (source.ExecutionConnections ?? ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
            .Where(pair => selected.Contains(pair.Value.Source.NodeId) && selected.Contains(pair.Value.Target.NodeId))
            .ToImmutableSortedDictionary(StringComparer.Ordinal).ToBuilder();
        execution["child-entry"] = new(new(inputId, "then"), new(routes.Entry!.Target.NodeId, routes.Entry.Target.PortId), "execution");
        foreach (var id in routes.ExitExecutionIds)
            execution[id] = source.ExecutionConnections![id] with { Target = new(outputId, "execute") };

        var skills = ImmutableSortedDictionary.CreateBuilder<string, WorkflowSkill>(StringComparer.Ordinal);
        var profiles = ImmutableSortedDictionary.CreateBuilder<string, AgentProfile>(StringComparer.Ordinal);
        void AddSkill(string key) { if (source.Skills?.TryGetValue(key, out var skill) == true) skills[key] = skill; }
        foreach (var agent in selected.Select(id => source.Nodes[id].Agent).OfType<AgentConfiguration>())
        {
            foreach (var reference in agent.Skills ?? []) AddSkill(reference.Id + "@" + reference.Version);
            foreach (var reference in agent.Delegates ?? [])
            {
                var key = reference.Id + "@" + reference.Version;
                if (source.AgentProfiles is null || !source.AgentProfiles.TryGetValue(key, out var profile)) continue;
                profiles[key] = profile;
                foreach (var skill in profile.Skills ?? []) AddSkill(skill.Id + "@" + skill.Version);
            }
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, childId, inputId, nodes, data.ToImmutable())
        {
            ExecutionConnections = execution.ToImmutable(),
            Parameters = parameterIds.Length == 0 ? null : parameterIds
                .Where(id => source.Parameters?.ContainsKey(id) == true)
                .ToImmutableSortedDictionary(id => id, id => source.Parameters![id], StringComparer.Ordinal),
            Skills = skills.Count == 0 ? null : skills.ToImmutable(),
            AgentProfiles = profiles.Count == 0 ? null : profiles.ToImmutable()
        };
    }

    private static WorkflowLayout BuildChildLayout(WorkflowDefinition source, WorkflowLayout layout, WorkflowDefinition child,
        ImmutableHashSet<string> selected, string inputId, string outputId)
    {
        var readers = child.Nodes.Where(pair => pair.Value.Type == NodeTypes.ObjectGet).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
        var shift = readers.Length == 0 ? 440 : 760; // packed reads sit between the Input and the region
        var points = selected.Select(id => layout.Nodes[id].Position).ToArray();
        var minX = points.Min(point => point.X);
        var minY = points.Min(point => point.Y);
        GraphPoint Move(GraphPoint point) => new(Math.Clamp(point.X - minX + shift, 0, WorkflowLayoutJson.MaximumCoordinate - shift),
            Math.Clamp(point.Y - minY + 160, 0, WorkflowLayoutJson.MaximumCoordinate));
        var created = WorkflowLayout.Create(child);
        var nodes = created.Nodes.ToBuilder();
        foreach (var id in selected) nodes[id] = layout.Nodes[id] with { Position = Move(layout.Nodes[id].Position) };
        var right = selected.Max(id => nodes[id].Position.X);
        nodes[inputId] = new(new(80, 160));
        for (var index = 0; index < readers.Length; index++) nodes[readers[index]] = new(new(420, 160 + index * 120));
        nodes[outputId] = new(new(Math.Min(WorkflowLayoutJson.MaximumCoordinate, right + 360), 160));
        var wires = ImmutableSortedDictionary.CreateBuilder<string, WirePresentation>(StringComparer.Ordinal);
        foreach (var (key, route) in layout.Wires)
        {
            var separator = key.IndexOf(':', StringComparison.Ordinal);
            var edges = key[..(separator + 1)] == "execution:" ? source.ExecutionConnections : source.Connections;
            if (separator > 0 && edges?.TryGetValue(key[(separator + 1)..], out var edge) == true &&
                selected.Contains(edge.Source.NodeId) && selected.Contains(edge.Target.NodeId))
                wires[key] = route with { Points = [.. route.Points.Select(point => point with { Position = Move(point.Position) })] };
        }
        var sections = layout.Sections.Values
            .Select(section => section with { NodeIds = [.. section.NodeIds.Where(selected.Contains)] })
            .Where(section => !section.NodeIds.IsEmpty)
            .Select((section, index) => KeyValuePair.Create($"extracted-section-{index + 1}", section))
            .ToImmutableSortedDictionary(StringComparer.Ordinal);
        return created with { Nodes = nodes.ToImmutable(), Wires = wires.ToImmutable(), Sections = sections };
    }

    internal static WorkflowChildExtractionBinding Bind(WorkflowChildExtractionPlan.State state, WorkflowChildExtractionBoundary boundary,
        string expectedHash, PublishedWorkflowRevision published)
    {
        ArgumentNullException.ThrowIfNull(published);
        var revision = published.Revision;
        var issues = ImmutableArray.CreateBuilder<WorkflowChildExtractionDiagnostic>();
        if (!string.Equals(revision.ContentHash, expectedHash, StringComparison.Ordinal))
            issues.Add(new(WorkflowChildExtractionCodes.BindHash, "error", "revision.contentHash",
                "The published revision's content hash differs from the extracted child draft; publish the planned draft unchanged."));
        if (!BoundaryMatches(boundary, revision.Definition))
            issues.Add(new(WorkflowChildExtractionCodes.BindBoundary, "error", "revision.definition",
                "The published revision's workflow ID, input or output type, or parameters differ from the planned child boundary."));
        if (issues.Count > 0) return new(null, null, null, issues.ToImmutable());

        var source = state.Source;
        var region = state.Region;
        var callId = boundary.CallNodeId;
        var call = new NodeDefinition(NodeTypes.WorkflowCall, "1.0.0")
        {
            WorkflowCall = new(boundary.ChildWorkflowId, revision.RevisionId, published.Version, revision.ContentHash, revision.Definition)
            {
                ParameterMappings = boundary.ParameterIds.Length == 0 ? null
                    : [.. boundary.ParameterIds.Select(id => new WorkflowCallParameterMapping(id, id))]
            }
        };
        var used = source.Connections.Keys.Concat(source.ExecutionConnections?.Keys ?? []).ToHashSet(StringComparer.Ordinal);
        string NewId(string baseId)
        {
            var id = Unique(baseId, used);
            used.Add(id);
            return id;
        }

        var data = source.Connections.Where(pair => !region.Contains(pair.Value.Source.NodeId) && !region.Contains(pair.Value.Target.NodeId))
            .ToImmutableSortedDictionary(StringComparer.Ordinal).ToBuilder();
        if (boundary.InputSource is { } input) data[NewId("extract-call-input")] = new(input, new(callId, "in"), "data");
        if (boundary.PackNodeId is { } packId)
        {
            foreach (var packedInput in boundary.PackedInputs)
                data[NewId("extract-pack-input")] = new(packedInput.Source, new(packId, packedInput.FieldId), "data");
            data[NewId("extract-call-input")] = new(new(packId, "out"), new(callId, "in"), "data");
        }
        foreach (var target in state.ExitDataIds.Select(id => source.Connections[id].Target).Distinct())
            data[NewId("extract-call-output")] = new(new(callId, "out"), target, "data");
        var execution = (source.ExecutionConnections ?? ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
            .Where(pair => !region.Contains(pair.Value.Source.NodeId) && !region.Contains(pair.Value.Target.NodeId))
            .ToImmutableSortedDictionary(StringComparer.Ordinal).ToBuilder();
        execution[NewId("extract-call-entry")] = new(state.Entry.Source, new(callId, "execute"), "execution");
        execution[NewId("extract-call-return")] = new(new(callId, "out"), new(boundary.ForEachNodeId, "feedback"), "execution");

        var parent = source with
        {
            Nodes = boundary.PackNodeId is { } makeId
                ? source.Nodes.RemoveRange(region).Add(callId, call).Add(makeId, new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = boundary.InputShape })
                : source.Nodes.RemoveRange(region).Add(callId, call),
            Connections = data.ToImmutable(),
            ExecutionConnections = execution.ToImmutable()
        };
        var parentIssues = WorkflowValidator.Validate(parent);
        if (!parentIssues.IsEmpty)
            return new(null, null, null, [new(WorkflowChildExtractionCodes.BindParentInvalid, "error", "definition",
                "The parent does not validate after the call replaces the region: " +
                string.Join("; ", parentIssues.Select(issue => $"{issue.Code} ({issue.Path})")))]);
        var parentLayout = ParentLayout(state, parent, callId, boundary.PackNodeId);
        WorkflowLayoutJson.Validate(parentLayout, parent);
        return new(parent, parentLayout, callId, []);
    }

    private static bool BoundaryMatches(WorkflowChildExtractionBoundary boundary, WorkflowDefinition revision)
    {
        if (!string.Equals(revision.WorkflowId, boundary.ChildWorkflowId, StringComparison.Ordinal) ||
            !revision.Nodes.TryGetValue(revision.EntryNodeId, out var input) || input.Type != NodeTypes.Input ||
            revision.Nodes.Values.Count(node => node.Type == NodeTypes.Output) != 1)
            return false;
        var output = revision.Nodes.Values.Single(node => node.Type == NodeTypes.Output);
        return WorkflowPorts.Outputs(input).SingleOrDefault()?.DataType == boundary.InputDataType &&
            Equals(input.InputShape, boundary.InputShape) &&
            WorkflowPorts.Inputs(output).SingleOrDefault()?.DataType == boundary.OutputDataType &&
            (revision.Parameters?.Keys ?? []).Order(StringComparer.Ordinal).SequenceEqual(boundary.ParameterIds);
    }

    private static WorkflowLayout ParentLayout(WorkflowChildExtractionPlan.State state, WorkflowDefinition parent, string callId, string? packId)
    {
        var region = state.Region;
        var layout = state.Layout;
        var points = region.Select(id => layout.Nodes[id].Position).ToArray();
        var sections = layout.Sections.ToBuilder();
        foreach (var (id, section) in layout.Sections)
            if (region.All(section.NodeIds.Contains))
                sections[id] = section with { NodeIds = [.. section.NodeIds.Where(member => !region.Contains(member)), callId] };
        var reconciled = (layout with { Sections = sections.ToImmutable() }).Reconcile(parent);
        var label = layout.Nodes[state.SequenceNodeId].Label;
        var position = new GraphPoint(points.Average(point => point.X), points.Average(point => point.Y));
        var nodes = reconciled.Nodes.SetItem(callId, reconciled.Nodes[callId] with { Position = position, Label = label });
        if (packId is not null)
            nodes = nodes.SetItem(packId, reconciled.Nodes[packId] with { Position = new(Math.Max(0, position.X - 300), position.Y), Label = "Pack inputs" });
        return reconciled with { Nodes = nodes };
    }
}
