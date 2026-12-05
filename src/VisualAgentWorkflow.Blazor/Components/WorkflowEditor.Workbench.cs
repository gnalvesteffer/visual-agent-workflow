using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

public partial class WorkflowEditor
{
    private static WorkflowPortDescriptor LegacyDataPort(WorkflowPort port, WorkflowPortDirection direction) =>
        new(port.Id, direction, WorkflowPortKind.Data, port.DataType)
        {
            Required = direction == WorkflowPortDirection.Input,
            Cardinality = direction == WorkflowPortDirection.Input
                ? WorkflowPortCardinality.ExactlyOne
                : WorkflowPortCardinality.Many
        };

    private static WorkflowNodeLibraryEntry ContractEntry(string type, bool enabled, string? description = null)
    {
        var contract = WorkflowNodeContractCatalog.Get(type);
        return new(type, contract.DisplayName, contract.Category, description ?? contract.Description, enabled)
        {
            Effects = contract.Effects,
            Authoring = contract.Authoring
        };
    }

    private string? insertionConnection;
    private bool UseGraphRemoval => WorkflowSchemaVersions.UsesExplicitGraph(Definition) || UsesGraphEditing || WorkflowValidator.Validate(Definition).Any(issue =>
        issue.Code is "graph.degree" or "workflow.degree" or "graph.unreachable" or "graph.cycle" or "workflow.terminals");
    private ImmutableArray<WorkflowPort> SelectedOutputs => selectedNode is { } id && Definition.Nodes.TryGetValue(id, out var node)
        ? [.. CanvasPorts(node).Where(port => port.Direction == WorkflowPortDirection.Output)
            .Select(port => new WorkflowPort(port.Id, port.DataType ?? "execution"))]
        : [];
    private Task ConnectionSelected(string id)
    {
        var connectionId = id.StartsWith("execution:", StringComparison.Ordinal) ? id["execution:".Length..] :
            id.StartsWith("data:", StringComparison.Ordinal) ? id["data:".Length..] : id;
        var edge = id.StartsWith("execution:", StringComparison.Ordinal)
            ? Definition.ExecutionConnections?.GetValueOrDefault(connectionId)
            : Definition.Connections.GetValueOrDefault(connectionId);
        if (edge is not null)
        {
            insertionConnection = WorkflowSchemaVersions.UsesExplicitGraph(Definition) ? null : id;
            selectedNode = edge.Source.NodeId;
            selectedPort = edge.Source.PortId;
        }
        return Task.CompletedTask;
    }

    private PortReference? Insertion(GraphContextRequest? context)
    {
        // Only a command opened directly on a wire is an explicit insert operation.
        // A selected node or previously selected wire must never make a library click auto-connect.
        var connection = WorkflowSchemaVersions.UsesExplicitGraph(Definition) ? null : context?.ConnectionId;
        if (connection is not null && Definition.Connections.TryGetValue(connection, out var edge)) return edge.Source;
        return null;
    }

    private string InsertionDescription(GraphContextRequest? context)
    {
        if (context is { ConnectionId: not null, SourceNodeId: { } wireSourceNodeId, SourcePortId: { } wireSourcePortId,
            TargetNodeId: { } wireTargetNodeId, TargetPortId: { } wireTargetPortId })
            return $"Insert a compatible pure node between {NodeLabel(wireSourceNodeId)} · {wireSourcePortId} and {NodeLabel(wireTargetNodeId)} · {wireTargetPortId}.";

        if (context is { SourceNodeId: { } sourceNodeId, SourcePortId: { } sourcePortId } &&
            Definition.Nodes.TryGetValue(sourceNodeId, out var sourceNode))
        {
            var sourcePort = CanvasPorts(sourceNode).FirstOrDefault(port => port.Direction == WorkflowPortDirection.Output &&
                port.Id == sourcePortId && (context.SourcePortKind is null ||
                    string.Equals(port.Kind.ToString(), context.SourcePortKind, StringComparison.OrdinalIgnoreCase)));
            var sourceType = sourcePort?.DataType ?? (sourcePort?.Kind == WorkflowPortKind.Execution ? "execution" : "unknown");
            return $"Create from {NodeLabel(sourceNodeId)} · {sourcePortId}. Showing nodes with a compatible {sourceType} input.";
        }

        return Insertion(context) is { } source
            ? $"Insert after {(string.IsNullOrWhiteSpace(EffectiveLayout.Nodes[source.NodeId].Label) ? WorkflowGraphCanvas.FriendlyName(Definition.Nodes[source.NodeId]) : EffectiveLayout.Nodes[source.NodeId].Label)} · {source.PortId}"
            : "Select an insertion path.";
    }

    private string NodeLabel(string id) => string.IsNullOrWhiteSpace(EffectiveLayout.Nodes.GetValueOrDefault(id)?.Label)
        ? WorkflowGraphCanvas.FriendlyName(Definition.Nodes[id])
        : EffectiveLayout.Nodes[id].Label;

    private string ContextualLibraryEmptyMessage(GraphContextRequest context) =>
        context.SourceNodeId is not null
            ? "No node in this graph accepts that output directly. Add an explicit conversion node, or drag to a compatible input pin."
            : "No matching actions. Try another name.";

    private bool CanInsertStringIntegerConversion(GraphContextRequest context)
    {
        if (context.SourceNodeId is null || context.SourcePortId is null ||
            context.TargetNodeId is null || context.TargetPortId is null ||
            Definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.StringIntegerConversionGraph))
            return false;
        try
        {
            GraphEditing.InsertStringIntegerConversion(Definition, context.SourceNodeId, context.SourcePortId,
                context.TargetNodeId, context.TargetPortId);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    private async Task InsertStringIntegerConversion(GraphContextRequest context)
    {
        if (!CanInsertStringIntegerConversion(context)) return;
        await CloseMenu(context);
        await Edit(() => GraphEditing.InsertStringIntegerConversion(Definition, context.SourceNodeId!, context.SourcePortId!,
            context.TargetNodeId!, context.TargetPortId!), context);
    }

    private bool CanInsertIntegerStringConversion(GraphContextRequest context)
    {
        if (context.SourceNodeId is null || context.SourcePortId is null ||
            context.TargetNodeId is null || context.TargetPortId is null ||
            Definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.IntegerStringConversionGraph))
            return false;
        try
        {
            GraphEditing.InsertIntegerStringConversion(Definition, context.SourceNodeId, context.SourcePortId,
                context.TargetNodeId, context.TargetPortId);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    private async Task InsertIntegerStringConversion(GraphContextRequest context)
    {
        if (!CanInsertIntegerStringConversion(context)) return;
        await CloseMenu(context);
        await Edit(() => GraphEditing.InsertIntegerStringConversion(Definition, context.SourceNodeId!, context.SourcePortId!,
            context.TargetNodeId!, context.TargetPortId!), context);
    }

    private IReadOnlyList<WorkflowNodeLibraryEntry> FilterBySourcePin(IReadOnlyList<WorkflowNodeLibraryEntry> entries, GraphContextRequest? context)
    {
        if (!WorkflowSchemaVersions.UsesExplicitGraph(Definition) || context?.SourceNodeId is not { } sourceNodeId ||
            context.SourcePortId is not { } sourcePortId || !Definition.Nodes.TryGetValue(sourceNodeId, out var sourceNode))
            return entries;

        if (TryGetDataConnectionId(context.ConnectionId, out var connectionId) &&
            context.TargetNodeId is { } targetNodeId && context.TargetPortId is { } targetPortId &&
            Definition.Nodes.ContainsKey(targetNodeId))
        {
            return entries.Where(entry =>
            {
                if (entry.Key.StartsWith("template:", StringComparison.Ordinal)) return false;
                try
                {
                    // The Core operation is the authoritative candidate filter:
                    // the picker must never advertise a node the atomic edit will reject.
                    _ = GraphEditing.InsertPureNodeBetween(Definition, connectionId, FromSelection(entry.Key));
                    return true;
                }
                catch (ArgumentException) { return false; }
            }).ToArray();
        }

        var sourcePort = CanvasPorts(sourceNode).FirstOrDefault(port => port.Direction == WorkflowPortDirection.Output &&
            port.Id == sourcePortId && (context.SourcePortKind is null ||
                string.Equals(port.Kind.ToString(), context.SourcePortKind, StringComparison.OrdinalIgnoreCase)));
        if (sourcePort is null) return entries;

        return entries.Where(entry =>
        {
            if (entry.Key.StartsWith("template:", StringComparison.Ordinal)) return true;
            NodeDefinition candidate;
            try { candidate = FromSelection(entry.Key); }
            catch (ArgumentException) { return false; }
            return CanvasPorts(candidate).Any(port => port.Direction == WorkflowPortDirection.Input &&
                port.Kind == sourcePort.Kind && port.DataType == sourcePort.DataType);
        }).ToArray();
    }

    private int configurableParallelBranchCount = 3;
    private bool CanCreateConfigurableParallelGraph
    {
        get
        {
            if (ReadOnly || Disabled || Definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.IntegerGraph) ||
                Definition.Nodes.Count > 256 - configurableParallelBranchCount - 2 ||
                !Definition.Nodes.TryGetValue(Definition.EntryNodeId, out var input) || input.Type != NodeTypes.Input ||
                Definition.Nodes.Values.Count(node => node.Type == NodeTypes.Output) != 1 ||
                Definition.ExecutionConnections is not { } execution ||
                Definition.Nodes.Values.Any(node => node.Type is NodeTypes.ParallelFork or NodeTypes.Loop) ||
                !WorkflowValidator.Validate(Definition).IsEmpty)
                return false;

            var output = Definition.Nodes.Single(entry => entry.Value.Type == NodeTypes.Output).Key;
            var outputConnection = Definition.Connections.Values.SingleOrDefault(edge =>
                edge.Target.NodeId == output && edge.Target.PortId == "in");
            return execution.Values.Count(edge => edge.Source.NodeId == Definition.EntryNodeId) == 1 &&
                outputConnection is not null &&
                outputConnection.Source == new PortReference(Definition.EntryNodeId, "out");
        }
    }
    private Task CreateConfigurableParallelGraph() => Edit(() =>
        GraphEditing.CreateConfigurableParallelGraph(Definition, configurableParallelBranchCount));
    private Task AddConfigurableParallelBranch(string forkNodeId) => Edit(() =>
        GraphEditing.AddConfigurableParallelBranch(Definition, forkNodeId), preserveSelection: forkNodeId);
    private Task MoveConfigurableParallelBranch(string forkNodeId, string branchId, int offset) => Edit(() =>
        GraphEditing.MoveConfigurableParallelBranch(Definition, forkNodeId, branchId, offset));
    private Task RemoveEmptyConfigurableParallelBranch(string forkNodeId, string branchId) => Edit(() =>
        GraphEditing.RemoveEmptyConfigurableParallelBranch(Definition, forkNodeId, branchId));
    private bool CanRemoveEmptyConfigurableParallelBranch(string forkNodeId, ParallelBranchDescriptor branch)
    {
            if (Definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph) ||
            !Definition.Nodes.TryGetValue(forkNodeId, out var fork) || fork.ParallelFork is not { } configuration ||
            configuration.Branches.Length <= ParallelBranchLimits.MinimumBranches || Definition.ExecutionConnections is not { } execution)
            return false;
        var joins = Definition.Nodes.Where(entry => entry.Value.Type == NodeTypes.ParallelJoin &&
            entry.Value.ParallelJoin?.ForkNodeId == forkNodeId).Take(2).ToArray();
        if (joins.Length != 1) return false;
        var join = joins[0];
        var routes = execution.Values.Where(edge => edge.Source.NodeId == branch.AnchorNodeId).ToArray();
        return routes.Length == 1 && routes[0].Target.NodeId == join.Key &&
            routes[0].Target.PortId == ParallelBranchLimits.PinId(branch.Id);
    }

    private IReadOnlyList<WorkflowNodeLibraryEntry> LibraryEntries(GraphContextRequest? context = null)
    {
        return FilterBySourcePin(UnifiedLibraryEntries(), context);
    }

    private static bool TryGetDataConnectionId(string? canvasConnectionId, out string connectionId)
    {
        const string prefix = "data:";
        if (canvasConnectionId is not null && canvasConnectionId.StartsWith(prefix, StringComparison.Ordinal) &&
            canvasConnectionId.Length > prefix.Length)
        {
            connectionId = canvasConnectionId[prefix.Length..];
            return true;
        }

        connectionId = string.Empty;
        return false;
    }

    private static bool TryGetExecutionConnectionId(string? canvasConnectionId, out string connectionId)
    {
        const string prefix = "execution:";
        if (canvasConnectionId is not null && canvasConnectionId.StartsWith(prefix, StringComparison.Ordinal) &&
            canvasConnectionId.Length > prefix.Length)
        {
            connectionId = canvasConnectionId[prefix.Length..];
            return true;
        }

        connectionId = string.Empty;
        return false;
    }

    private bool CanInsertParallelRegion(GraphContextRequest context)
    {
        if (!IsUnifiedGraph || !TryGetExecutionConnectionId(context.ConnectionId, out var connectionId)) return false;
        try
        {
            _ = GraphEditing.InsertParallelRegionAtExecutionConnection(Definition, connectionId);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    private async Task InsertParallelRegion(GraphContextRequest context)
    {
        if (!CanInsertParallelRegion(context) || !TryGetExecutionConnectionId(context.ConnectionId, out var connectionId)) return;
        await CloseMenu(context);
        if (ReadOnly || Disabled) return;
        try
        {
            var next = GraphEditing.InsertParallelRegionAtExecutionConnection(Definition, connectionId);
            var added = next.Nodes.Keys.Where(id => !Definition.Nodes.ContainsKey(id)).ToArray();
            var forkId = added.Single(id => next.Nodes[id].Type == NodeTypes.ParallelFork);
            var firstBranch = added.Where(id => next.Nodes[id].Type == NodeTypes.ParallelBranch)
                .OrderBy(id => next.Nodes[id].ParallelBranch!.BranchId, StringComparer.Ordinal).ToArray();
            var joinId = added.Single(id => next.Nodes[id].Type == NodeTypes.ParallelJoin);
            var layout = PlaceParallelRegion(EffectiveLayout.Reconcile(next), context.Position,
                forkId, firstBranch, joinId);
            canvas?.FitAfterNextRender();
            await CommitEdit(next, layout, forkId);
        }
        catch (ArgumentException exception) { error = $"The graph edit is invalid: {IssueLocation.Humanize(exception.Message, Definition, EffectiveLayout)}"; }
    }

    private bool CanInsertForEachRegion(GraphContextRequest context) => ForEachRegionProblem(context) is null;

    /// <summary>Why a For each region cannot be inserted on the clicked execution wire, or null when it can. Null also for non-execution targets.</summary>
    private string? ForEachRegionProblem(GraphContextRequest context)
    {
        if (!IsUnifiedGraph || !TryGetExecutionConnectionId(context.ConnectionId, out var connectionId)) return "This is not an execution wire in a schema 2.0 workflow.";
        try
        {
            _ = GraphEditing.InsertForEachAtExecutionConnection(Definition, connectionId);
            return null;
        }
        catch (ArgumentException exception) { return ForEachProblemText(exception.Message); }
    }

    // The loop validator names its rule by code; say what the author can do instead. Other messages are shown, bounded.
    private static string ForEachProblemText(string message) =>
        message.Contains("loop.feedback.", StringComparison.Ordinal) || message.Contains("foreach.", StringComparison.Ordinal)
            ? "a For each can currently start only on the wire leaving Input (or the Input to Agent prefix), not after other nodes, and a workflow may enter one root loop."
            : message.Contains("Select an execution edge entering", StringComparison.Ordinal)
                ? "a For each is inserted on a wire that enters a node's execute pin, not one that enters a loop body, a branch or a feedback input."
                : WithoutParameterSuffix(message) is { Length: > 240 } text ? text[..240] + "…" : WithoutParameterSuffix(message);

    private bool ShowsForEachRegionAction(GraphContextRequest context) => AllowIteratorAuthoring && IsUnifiedGraph && TryGetExecutionConnectionId(context.ConnectionId, out _);

    private async Task InsertForEachRegion(GraphContextRequest context)
    {
        if (!AllowIteratorAuthoring || !CanInsertForEachRegion(context) || !TryGetExecutionConnectionId(context.ConnectionId, out var connectionId)) return;
        await CloseMenu(context);
        if (ReadOnly || Disabled) return;
        try
        {
            var next = GraphEditing.InsertForEachAtExecutionConnection(Definition, connectionId);
            var added = next.Nodes.Keys.Where(id => !Definition.Nodes.ContainsKey(id)).ToArray();
            var eachId = added.Single(id => next.Nodes[id].Type == NodeTypes.ForEach);
            var layout = PlaceForEachRegion(EffectiveLayout.Reconcile(next), context.Position, eachId,
                added.Single(id => next.Nodes[id].Type == NodeTypes.ArrayLiteral),
                added.Single(id => next.Nodes[id].Type == NodeTypes.LoopBody));
            canvas?.FitAfterNextRender();
            await CommitEdit(next, layout, eachId);
        }
        catch (ArgumentException exception) { error = $"The graph edit is invalid: {IssueLocation.Humanize(exception.Message, Definition, EffectiveLayout)}"; }
    }

    private WorkflowLayout PlaceForEachRegion(WorkflowLayout layout, GraphPoint pointer, string eachId, string arrayId, string bodyId)
    {
        const double step = 360;
        const double collisionWidth = 320;
        const double collisionHeight = 300;
        var existingPositions = Definition.Nodes.Keys.Select(id => layout.Nodes[id].Position).ToArray();
        var origin = new GraphPoint(Math.Max(step, pointer.X), Math.Max(0, pointer.Y));
        var positions = new GraphPoint[3];
        var found = false;
        for (var attempt = 0; attempt < 512 && !found; attempt++)
        {
            var candidate = new GraphPoint(
                Math.Min(WorkflowLayoutJson.MaximumCoordinate - step * 2, origin.X + attempt / 16 * collisionWidth),
                Math.Min(WorkflowLayoutJson.MaximumCoordinate - collisionHeight, origin.Y + attempt % 16 * collisionHeight));
            positions = [candidate, new(candidate.X - step, candidate.Y + collisionHeight / 2), new(candidate.X + step, candidate.Y + collisionHeight / 2)];
            found = positions.All(position => existingPositions.All(existing =>
                Math.Abs(position.X - existing.X) >= collisionWidth || Math.Abs(position.Y - existing.Y) >= collisionHeight / 2));
        }

        if (!found) throw new ArgumentException("No clear canvas space is available for the For each region.");
        return layout with
        {
            Nodes = layout.Nodes
                .SetItem(eachId, layout.Nodes[eachId] with { Position = positions[0] })
                .SetItem(arrayId, layout.Nodes[arrayId] with { Position = positions[1] })
                .SetItem(bodyId, layout.Nodes[bodyId] with { Position = positions[2] })
        };
    }

    private WorkflowLayout PlaceParallelRegion(WorkflowLayout layout, GraphPoint pointer,
        string forkId, string[] branchIds, string joinId)
    {
        const double horizontalStep = 360;
        const double verticalStep = 180;
        const double collisionWidth = 320;
        const double collisionHeight = 440;
        var existingPositions = Definition.Nodes.Keys.Select(id => layout.Nodes[id].Position).ToArray();
        var fork = new GraphPoint(Math.Max(0, pointer.X - horizontalStep), Math.Max(verticalStep, pointer.Y));
        var positions = new GraphPoint[4];
        var found = false;
        for (var attempt = 0; attempt < 512 && !found; attempt++)
        {
            var rowOffset = attempt % 16;
            var columnOffset = attempt / 16;
            var candidate = new GraphPoint(
                Math.Min(WorkflowLayoutJson.MaximumCoordinate - horizontalStep * 2,
                    fork.X + columnOffset * collisionWidth),
                Math.Min(WorkflowLayoutJson.MaximumCoordinate - verticalStep,
                    fork.Y + rowOffset * collisionHeight));
            positions =
            [
                candidate,
                new(candidate.X + horizontalStep, candidate.Y - verticalStep),
                new(candidate.X + horizontalStep, candidate.Y + verticalStep),
                new(candidate.X + horizontalStep * 2, candidate.Y)
            ];
            found = positions.All(position => existingPositions.All(existing =>
                Math.Abs(position.X - existing.X) >= collisionWidth || Math.Abs(position.Y - existing.Y) >= collisionHeight));
        }

        if (!found) throw new ArgumentException("No clear canvas space is available for the parallel region.");
        var nodes = layout.Nodes
            .SetItem(forkId, layout.Nodes[forkId] with { Position = positions[0] })
            .SetItem(branchIds[0], layout.Nodes[branchIds[0]] with { Position = positions[1] })
            .SetItem(branchIds[1], layout.Nodes[branchIds[1]] with { Position = positions[2] })
            .SetItem(joinId, layout.Nodes[joinId] with { Position = positions[3] });
        return layout with { Nodes = nodes };
    }

    private IReadOnlyList<WorkflowNodeLibraryEntry> UnifiedLibraryEntries()
    {
        var canAdd = !ReadOnly && !Disabled && Definition.Nodes.Count < 256;
        var entries = new List<WorkflowNodeLibraryEntry>
        {
            ContractEntry(NodeTypes.Uppercase, canAdd),
            ContractEntry(NodeTypes.Reverse, canAdd),
            ContractEntry(NodeTypes.TextTemplate, canAdd),
            ContractEntry(NodeTypes.WorkflowValue, canAdd && ParameterDefinitions.Count > 0),
            ContractEntry(NodeTypes.JsonSelectString, canAdd),
            ContractEntry(NodeTypes.JsonProject, canAdd),
            ContractEntry(NodeTypes.JsonMerge, canAdd),
            ContractEntry(NodeTypes.ObjectGet, canAdd, "Read one field of a shaped JSON Input by its stable field ID. Wire it to the Input, then pick the field in the inspector."),
            ContractEntry(NodeTypes.ObjectMake, canAdd, "Build one closed JSON object from typed values. Declare text, number, Boolean or list fields in the inspector; each field becomes an input pin. Wire it to a Get object field or a shaped Output."),
            ContractEntry(NodeTypes.Approval, canAdd),
            ContractEntry(NodeTypes.WorkflowInterfaceCall, canAdd, "Call one typed operation from a pinned workflow interface implementation."),
            ContractEntry(NodeTypes.Condition, canAdd),
            ContractEntry(NodeTypes.Merge, canAdd),
            ContractEntry(NodeTypes.Loop, canAdd),
            ContractEntry(NodeTypes.Wait, canAdd, "Hold the run for a bounded duration (milliseconds). On a main path, in a loop body, in a sub-workflow, or on a straight Sequence output path (outputs then currently run one at a time); not in a Fork branch. In-process, so a restart interrupts the run."),
            ContractEntry(NodeTypes.LoopBody, canAdd),
            ContractEntry(NodeTypes.StringConstant, canAdd),
            ContractEntry(NodeTypes.TextConcat, canAdd),
            ContractEntry(NodeTypes.StringEquals, canAdd),
            ContractEntry(NodeTypes.BooleanConstant, canAdd),
            ContractEntry(NodeTypes.BooleanNot, canAdd),
            ContractEntry(NodeTypes.BooleanBranch, canAdd),
            ContractEntry(NodeTypes.Terminate, canAdd),
            ContractEntry(NodeTypes.IntegerConstant, canAdd),
            ContractEntry(NodeTypes.IntegerAdd, canAdd),
            ContractEntry(NodeTypes.IntegerEquals, canAdd),
            ContractEntry(NodeTypes.StringToInteger, canAdd),
            ContractEntry(NodeTypes.IntegerToString, canAdd),
            ContractEntry(NodeTypes.NumberConstant, canAdd),
            ContractEntry(NodeTypes.NumberAdd, canAdd),
            ContractEntry(NodeTypes.JsonToArray, canAdd, "Refine a JSON array root into a bounded immutable array value."),
            ContractEntry(NodeTypes.ArrayLiteral, canAdd, "Construct a bounded homogeneous primitive or JSON-valued array."),
            ContractEntry(NodeTypes.ArrayLength, canAdd, "Count the items in a bounded immutable array."),
            ContractEntry(NodeTypes.ArrayGet, canAdd, "Select one typed value by its zero-based index."),
            ContractEntry(NodeTypes.ArrayAppend, canAdd, "Return a new typed array with one matching item appended."),
            ContractEntry(NodeTypes.ArrayInsert, canAdd, "Insert one item at an index from zero through the array length."),
            ContractEntry(NodeTypes.ArrayReplace, canAdd, "Replace one item at a zero-based index."),
            ContractEntry(NodeTypes.ArrayRemove, canAdd, "Remove one item at a zero-based index."),
            ContractEntry(NodeTypes.ArrayConcatenate, canAdd, "Combine two arrays with the same element type."),
            ContractEntry(NodeTypes.ArrayContains, canAdd, "Check whether a primitive array contains a matching typed value."),
            ContractEntry(NodeTypes.Sequence, canAdd, "Fan out ordered execution pins; each output must be connected exactly once."),
            ContractEntry(NodeTypes.SequenceUppercase, canAdd),
            ContractEntry(NodeTypes.SequenceReverse, canAdd),
            ContractEntry(NodeTypes.ParallelFork, canAdd),
            ContractEntry(NodeTypes.ParallelBranch, canAdd),
            ContractEntry(NodeTypes.ParallelJoin, canAdd),
            ContractEntry(NodeTypes.ParallelRendezvous, canAdd),
            ContractEntry(NodeTypes.VariableGet, canAdd, "Read a declared run-scoped value at this execution point."),
            ContractEntry(NodeTypes.VariableSet, canAdd, "Replace a declared run-scoped value at this execution point.")
        };
        if (AllowIteratorAuthoring)
        {
            // Preview gate: the entries are withheld, not disabled, because a host option (not the author) controls them.
            var index = entries.FindIndex(entry => entry.Key == NodeTypes.Wait) + 1;
            entries.Insert(index, ContractEntry(NodeTypes.Break, canAdd, "End the enclosing For each early. Add it after a Condition or Boolean Branch output inside a For each body; a Break placed elsewhere is refused. One per For each; rejected after a Sequence or nested loop; inside a Fork branch only as a Boolean Branch outcome."));
            entries.Insert(index + 1, ContractEntry(NodeTypes.ForEach, canAdd, "Run the body once per item of a typed array, in order."));
        }
        entries.AddRange((FunctionCatalog?.List() ?? []).Select(entry => new WorkflowNodeLibraryEntry(
            FunctionKey(entry.Function), $"Function · {entry.Function.Definition.DisplayName} v{entry.Function.Definition.Version}",
            "Functions", $"{entry.Function.Definition.Inputs.Count} inputs · {entry.Function.Definition.Outputs.Count} outputs · snapshot pinned on insert", canAdd)));
        entries.AddRange(Providers.Select(provider => new WorkflowNodeLibraryEntry(
            ProviderKey(provider), provider.DisplayName, "Agents", $"Agent node · {provider.ModelId}", canAdd)));
        entries.InsertRange(0, Bindings.Select(binding => new WorkflowNodeLibraryEntry(
            ToolKey(binding), binding.DisplayName, "MCP tools", "Direct deterministic call; node grants and the pinned tool contract still apply", canAdd)));
        entries.AddRange(TemplateEntries());
        return entries;
    }

    private IReadOnlyList<WorkflowNodeLibraryEntry> TemplateEntries() =>
        TemplateCatalog?.List().Select(entry => new WorkflowNodeLibraryEntry(
            TemplateKey(entry.Template.Definition),
            $"Template · {entry.Template.Definition.DisplayName} v{entry.Template.Definition.Version}",
            "Templates",
            $"Pure graph copy · {entry.Template.Definition.Body.Inputs.Count} inputs · {entry.Template.Definition.Body.Outputs.Count} outputs",
            !ReadOnly && !Disabled && Definition.Nodes.Count < 256)).ToArray() ?? [];

    private bool IsParallelBranchPath(PortReference? insertion)
    {
        if (insertion is null) return false;
        var fork = Definition.Nodes.FirstOrDefault(entry => entry.Value.Type == NodeTypes.ParallelFork);
        if (fork.Value is null) return false;
        var joinId = Definition.Nodes.FirstOrDefault(entry => entry.Value.Type == NodeTypes.ParallelJoin).Key;
        if (joinId is null) return false;
        var pending = new Queue<string>();
        foreach (var edge in Definition.Connections.Values.Where(edge => edge.Source.NodeId == fork.Key)) pending.Enqueue(edge.Target.NodeId);
        var pathNodes = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryDequeue(out var id))
        {
            if (id == joinId || !pathNodes.Add(id)) continue;
            foreach (var edge in Definition.Connections.Values.Where(edge => edge.Source.NodeId == id)) pending.Enqueue(edge.Target.NodeId);
        }
        return pathNodes.Contains(insertion.NodeId);
    }

    private async Task AddLibraryNode(string key, GraphContextRequest? context = null)
    {
        if (!LibraryEntries(context).Any(e => e.Key == key && e.Enabled)) return;
        var insertion = Insertion(context);
        await CloseMenu(context);
        if (TryGetDataConnectionId(context?.ConnectionId, out var connectionId) && context?.TargetNodeId is not null &&
            WorkflowSchemaVersions.UsesExplicitGraph(Definition))
        {
            try
            {
                var node = FromSelection(key);
                await Edit(() => GraphEditing.InsertPureNodeBetween(Definition, connectionId, node), context);
            }
            catch (ArgumentException exception) { error = $"The pure node could not be inserted: {exception.Message}"; }
            insertionConnection = null;
            return;
        }
        if (key.StartsWith("template:", StringComparison.Ordinal))
        {
            OpenTemplateDialog(key, context);
            return;
        }
        if (key == NodeTypes.Approval)
            await Edit(() => GraphEditing.AddUnconnectedNode(Definition,
                new(NodeTypes.Approval, "1.0.0") { Approval = new("Review this tool invocation before continuing.") }), context);
        else if (key == NodeTypes.Condition)
            await Edit(() => GraphEditing.AddUnconnectedNode(Definition, new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", "yes") }), context, insertion);
        else if (key == NodeTypes.Merge)
            await Edit(() => GraphEditing.AddUnconnectedNode(Definition, new(NodeTypes.Merge, "1.0.0")), context, insertion);
        else if (key == NodeTypes.Terminate)
            await Edit(() => GraphEditing.AddUnconnectedNode(Definition, new(NodeTypes.Terminate, "1.0.0")), context, insertion);
        else if (key == NodeTypes.ParallelRendezvous)
            await Edit(() => GraphEditing.AddUnconnectedNode(Definition, new(NodeTypes.ParallelRendezvous, "1.0.0")), context);
        else if (key == "json-selector" && insertion is { } jsonInsertion)
            await Edit(() => GraphEditing.InsertJsonSelectorAfterJson(Definition, jsonInsertion.NodeId, jsonInsertion.PortId), context, jsonInsertion);
        else if (insertion is not null)
            await Edit(() =>
            {
                var node = FromSelection(key);
                var inserted = UsesGraphEditing ? GraphEditing.InsertNodeAfter(Definition, insertion.NodeId, insertion.PortId, node) :
                    WorkflowEditing.InsertNodeAfter(Definition, insertion.NodeId, node);
                return inserted;
            }, context, insertion);
        else
            await Edit(() =>
            {
                var node = FromSelection(key);
                var added = GraphEditing.AddUnconnectedNode(Definition, node);
                return added;
            }, context);
        insertionConnection = null;
    }

    private Task SetTerminationOutcome(string id, ChangeEventArgs args) => Edit(() =>
        WorkflowTerminationEditing.SetOutcome(Definition, id, args.Value?.ToString() ?? string.Empty));

    private Task AddConditionNode() => Edit(() => GraphEditing.AddUnconnectedNode(Definition,
        new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", "yes") }));

    private bool CanRemove(string id) => !ReadOnly && !Disabled && Definition.Nodes.TryGetValue(id, out var node) &&
        node.Type is not (NodeTypes.Input or NodeTypes.Output or NodeTypes.Condition or NodeTypes.LoopBody) && !GuardedTool(id);
    private bool CanDuplicate(string id) => CanRemove(id) && Definition.Nodes[id].Type is not
        (NodeTypes.Loop or NodeTypes.ForEach or NodeTypes.Approval or NodeTypes.Merge or NodeTypes.ParallelFork or NodeTypes.ParallelBranch or NodeTypes.ParallelJoin or NodeTypes.ParallelRendezvous);
    private async Task RemoveSelected(string id, GraphContextRequest? context = null)
    {
        await CloseMenu(context);
        if (!ReadOnly && !Disabled && Definition.Nodes.TryGetValue(id, out var node) && node.Type == NodeTypes.Condition)
        { await RequestBlockRemoval(id); return; }
        if (!ReadOnly && !Disabled && Definition.Nodes.TryGetValue(id, out node) &&
            node.Type is NodeTypes.ParallelFork or NodeTypes.ParallelBranch or NodeTypes.ParallelJoin)
        { await RequestParallelBlockRemoval(id); return; }
        if (!CanRemove(id)) { error = "This node cannot be deleted independently. Input/output and branch boundaries are required; remove an approval before its guarded tool."; return; }
        await Edit(() => Definition.Nodes[id].Type == NodeTypes.Approval ? GraphEditing.RemoveApproval(Definition, id) :
            Definition.Nodes[id].Type == NodeTypes.ParallelRendezvous ? RemoveRendezvous(Definition, id) :
            UseGraphRemoval ? GraphEditing.RemoveNode(Definition, id) : WorkflowEditing.Remove(Definition, id));
    }

    private static WorkflowDefinition RemoveRendezvous(WorkflowDefinition definition, string id)
    {
        var region = definition.ParallelCollaborationRegions?.GetValueOrDefault(id) ??
            definition.ParallelCollaborationRegions?.Values.FirstOrDefault(item => item.SecondRendezvousNodeId == id);
        var removeIds = definition.SchemaVersion == WorkflowSchemaVersions.PhasedCollaborativeParallelGraph
            ? definition.Nodes.Where(entry => entry.Value.Type == NodeTypes.ParallelRendezvous).Select(entry => entry.Key).Distinct(StringComparer.Ordinal).ToArray()
            : region?.SecondRendezvousNodeId is { } secondId
                ? new[] { region.RendezvousNodeId, secondId }
                : [id];
        var next = removeIds.Where(definition.Nodes.ContainsKey)
            .Aggregate(definition, (current, nodeId) => GraphEditing.RemoveNode(current, nodeId));
        return next with
        {
            SchemaVersion = definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph ? definition.SchemaVersion : WorkflowSchemaVersions.ConfigurableParallelGraph,
            ParallelCollaborationRegions = null
        };
    }

    private string? pendingBlockRemoval;
    private ImmutableArray<string> pendingBlockNodes = [];
    private string? pendingParallelBlockRemoval;
    private ImmutableArray<string> pendingParallelBlockNodes = [];
    private ImmutableArray<string> pendingParallelBlockDataConsumers = [];
    private string? PendingParallelBlockJoinId => pendingParallelBlockRemoval is { } forkId
        ? Definition.Nodes.FirstOrDefault(entry => entry.Value.Type == NodeTypes.ParallelJoin &&
            entry.Value.ParallelJoin?.ForkNodeId == forkId).Key
        : null;
    private async Task RequestBlockRemoval(string id, GraphContextRequest? context = null)
    {
        if (ReadOnly || Disabled) return;
        await CloseMenu(context);
        CancelBlockRemoval();
        try
        {
            // A newly added condition is intentionally allowed to be an invalid,
            // unconnected draft. Block removal requires a valid topology, so remove
            // this incomplete node directly and let the Problems pane report any
            // remaining issues.
            if (!WorkflowValidator.Validate(Definition).IsEmpty)
            {
                await Edit(() => GraphEditing.RemoveNode(Definition, id));
                return;
            }
            pendingBlockNodes = ConditionalBlockEditing.Nodes(Definition, id);
            pendingBlockRemoval = id;
            await SelectNode(id);
            error = null;
        }
        catch (ArgumentException exception) { error = exception.Message; }
    }

    private void CancelBlockRemoval() { pendingBlockRemoval = null; pendingBlockNodes = []; }

    private async Task RequestParallelBlockRemoval(string id, GraphContextRequest? context = null)
    {
        if (ReadOnly || Disabled) return;
        await CloseMenu(context);
        CancelBlockRemoval();
        try
        {
            pendingParallelBlockNodes = ParallelBlockEditing.Nodes(Definition, id);
            pendingParallelBlockRemoval = pendingParallelBlockNodes.Single(nodeId => Definition.Nodes[nodeId].Type == NodeTypes.ParallelFork);
            var removed = pendingParallelBlockNodes.ToHashSet(StringComparer.Ordinal);
            pendingParallelBlockDataConsumers = Definition.Connections.Values
                .Where(edge => removed.Contains(edge.Source.NodeId) && !removed.Contains(edge.Target.NodeId))
                .Select(edge => edge.Target.NodeId)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToImmutableArray();
            await SelectNode(pendingParallelBlockRemoval);
            error = null;
        }
        catch (ArgumentException exception) { error = exception.Message; }
    }

    private void CancelParallelBlockRemoval()
    {
        pendingParallelBlockRemoval = null;
        pendingParallelBlockNodes = [];
        pendingParallelBlockDataConsumers = [];
    }

    private async Task ConfirmParallelBlockRemoval()
    {
        if (pendingParallelBlockRemoval is not { } id || ReadOnly || Disabled) return;
        await Edit(() => ParallelBlockEditing.Remove(Definition, id));
        CancelParallelBlockRemoval();
    }

    private async Task ConfirmBlockRemoval()
    {
        if (pendingBlockRemoval is not { } id || ReadOnly || Disabled) return;
        await Edit(() => ConditionalBlockEditing.Remove(Definition, id));
        CancelBlockRemoval();
    }

    private async Task Duplicate(string id, GraphContextRequest context)
    {
        if (!CanDuplicate(id)) return;
        await CloseMenu(context);
        await Edit(() => GraphEditing.DuplicateNode(Definition, id).Definition, context, copyPresentationFrom: id);
    }

    private bool CanCopyClipboardNode(string id)
    {
        if (ReadOnly || Disabled || !WorkflowSchemaVersions.UsesExplicitGraph(Definition) ||
            !Definition.Nodes.TryGetValue(id, out var node) ||
            !WorkflowNodeContractCatalog.TryGet(node.Type, out var contract)) return false;
        return contract.IsPure && contract.Effects == WorkflowNodeEffectFlags.None &&
            contract.State == WorkflowNodeStateKind.Stateless && !contract.HasDynamicPins &&
            !contract.HasExecutionPins && node.Origin is null;
    }

    private bool CanExtractFunctionNode(string id) => FunctionAuthoringCatalog is not null &&
        !ReadOnly && !Disabled && Definition.Nodes.TryGetValue(id, out var node) &&
        WorkflowNodeContractCatalog.TryGet(node.Type, out var contract) && contract.IsPure &&
        contract.Effects == WorkflowNodeEffectFlags.None && contract.State == WorkflowNodeStateKind.Stateless &&
        !contract.HasDynamicPins && !contract.HasExecutionPins;

    private bool functionExtractionOpen;
    private bool functionExtractionBusy;
    private string? functionExtractionNotice;
    private string? functionExtractionNoticeHash;
    private string functionExtractionName = "";
    private string functionExtractionDescription = "";
    private string? functionExtractionPreparationError;
    private string? functionExtractionOperationError;
    private GraphFunctionExtractionPlan? functionExtractionPlan;
    private string[] functionExtractionNodeIds = [];
    private string? functionExtractionDefinitionHash;
    private string? functionExtractionLayoutHash;

    private async Task OpenFunctionExtraction(GraphContextRequest context, string contextNodeId)
    {
        if (!CanExtractFunctionNode(contextNodeId)) return;
        var selected = canvas is null ? [] : await canvas.SelectedNodeIds();
        functionExtractionNodeIds = selected.Contains(contextNodeId, StringComparer.Ordinal) ? selected : [contextNodeId];
        functionExtractionName = "Extracted function";
        functionExtractionDescription = "";
        functionExtractionOperationError = null;
        functionExtractionPreparationError = null;
        functionExtractionNotice = null;
        functionExtractionPlan = null;
        functionExtractionDefinitionHash = WorkflowJson.ComputeDraftHash(Definition);
        functionExtractionLayoutHash = WorkflowLayoutJson.ComputeHash(EffectiveLayout, Definition);
        functionExtractionOpen = true;
        try
        {
            functionExtractionPlan = PrepareFunctionExtraction("extracted.preview", 1, "extract-preview-call");
        }
        catch (ArgumentException exception)
        {
            functionExtractionPreparationError = exception.Message;
        }
        await CloseMenu(context);
    }

    private GraphFunctionExtractionPlan PrepareFunctionExtraction(string functionId, int version, string callNodeId) =>
        GraphFunctionExtraction.Prepare(Definition, EffectiveLayout, functionExtractionNodeIds, functionId,
            version, functionExtractionName.Trim(), functionExtractionDescription.Trim(), callNodeId);

    private async Task ApplyFunctionExtraction()
    {
        if (!functionExtractionOpen || functionExtractionBusy || functionExtractionPlan is null ||
            FunctionAuthoringCatalog is null || string.IsNullOrWhiteSpace(functionExtractionName)) return;
        functionExtractionBusy = true;
        functionExtractionOperationError = null;
        var functionSaved = false;
        try
        {
            if (WorkflowJson.ComputeDraftHash(Definition) != functionExtractionDefinitionHash ||
                WorkflowLayoutJson.ComputeHash(EffectiveLayout, Definition) != functionExtractionLayoutHash)
                throw new InvalidOperationException("The workflow changed while extraction was open. Cancel and open the dialog again.");

            var displayName = functionExtractionName.Trim();
            if (displayName.Length > GraphFunctionLimits.MaximumDisplayNameLength)
                throw new ArgumentException($"Function names must be {GraphFunctionLimits.MaximumDisplayNameLength} characters or fewer.");
            if (functionExtractionDescription.Length > GraphFunctionLimits.MaximumDescriptionLength)
                throw new ArgumentException($"Function descriptions must be {GraphFunctionLimits.MaximumDescriptionLength} characters or fewer.");

            var functionId = FunctionId(displayName);
            var existingVersions = FunctionAuthoringCatalog.List().Where(entry =>
                entry.Function.Definition.FunctionId == functionId).Select(entry => entry.Function.Definition.Version).ToArray();
            var version = existingVersions.Length == 0 ? 1 : checked(existingVersions.Max() + 1);
            var callNodeId = "extract-call-" + Guid.NewGuid().ToString("N");
            var plan = PrepareFunctionExtraction(functionId, version, callNodeId);
            var saved = FunctionAuthoringCatalog.SaveNewVersion(plan.Function.Definition, "", plan.FunctionLayout);
            functionSaved = true;
            if (saved.Function.ContentHash != plan.Function.ContentHash ||
                GraphFunctionJson.ComputeHash(saved.Function.Definition) != plan.Function.ContentHash)
                throw new InvalidOperationException("The catalog saved a different function revision than the one prepared for this graph.");

            await CommitEdit(plan.Definition, plan.Layout, plan.CallNodeId);
            functionExtractionOpen = false;
            functionExtractionPlan = null;
            functionExtractionNoticeHash = WorkflowJson.ComputeDraftHash(plan.Definition);
            functionExtractionNotice = "Saved the immutable function revision and replaced the selected nodes. Save the workflow draft to persist the graph edit.";
        }
        catch (ArgumentException exception)
        {
            functionExtractionOperationError = functionSaved
                ? $"The function revision was saved, but the workflow graph was not updated: {exception.Message}"
                : exception.Message;
        }
        catch (InvalidOperationException exception)
        {
            functionExtractionOperationError = functionSaved
                ? $"The function revision was saved, but the workflow graph was not updated: {exception.Message}"
                : exception.Message;
        }
        catch (IOException exception)
        {
            functionExtractionOperationError = exception.Message;
        }
        catch (Exception exception)
        {
            functionExtractionOperationError = functionSaved
                ? $"The function revision was saved, but the workflow graph was not updated: {exception.Message}"
                : $"The function could not be saved: {exception.Message}";
        }
        finally
        {
            functionExtractionBusy = false;
        }
    }

    private static string FunctionId(string displayName)
    {
        var slug = new string(displayName.Trim().ToLowerInvariant()
            .Select(character => char.IsAsciiLetterOrDigit(character) ? character : '-')
            .ToArray());
        while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-", StringComparison.Ordinal);
        slug = slug.Trim('-');
        if (slug.Length == 0) slug = "extracted-function";
        if (slug.Length > GraphFunctionLimits.MaximumIdLength) slug = slug[..GraphFunctionLimits.MaximumIdLength].TrimEnd('-');
        return slug;
    }

    private Task CancelFunctionExtraction()
    {
        if (functionExtractionBusy) return Task.CompletedTask;
        functionExtractionOpen = false;
        functionExtractionPlan = null;
        functionExtractionPreparationError = null;
        functionExtractionOperationError = null;
        return Task.CompletedTask;
    }

    private bool childExtractionOpen;
    private bool childExtractionBusy;
    private bool childExtractionIdEdited;
    private string? childExtractionNotice;
    private string? childExtractionNoticeHash;
    private string? childExtractionError;
    private string childExtractionName = "";
    private string childExtractionId = "";
    private string childExtractionSequenceId = "";
    private string? childExtractionDefinitionHash;
    private string? childExtractionLayoutHash;
    private WorkflowChildExtractionPreview? childExtractionPreview;

    /// <summary>The child workflow an extraction created in this editor session; offered for removal while the graph no longer calls it.</summary>
    private sealed record ChildLeftover(string ChildId, int Version, string ContentHash);
    private ChildLeftover? childLeftover;
    private bool childLeftoverAsking;
    private bool childLeftoverBusy;
    private bool focusLeftoverKeep;
    private ElementReference leftoverKeepButton;
    private string? childLeftoverNotice;
    private string? childLeftoverNoticeHash;
    private string? childLeftoverError;

    /// <summary>
    /// The unused-child offer: shown only while the current graph has no call to the child, so it appears after Undo, hides after Redo and
    /// returns after the next Undo. It never mentions a child that a graph still uses.
    /// </summary>
    private bool ShowsChildLeftover => childLeftover is { } leftover && !WorkflowChildExtractionFlow.CallsWorkflow(Definition, leftover.ChildId);

    private Task AskDiscardUnusedChild()
    {
        if (!ShowsChildLeftover || childLeftoverBusy) return Task.CompletedTask;
        childLeftoverAsking = true;
        childLeftoverError = null;
        focusLeftoverKeep = true;
        return Task.CompletedTask;
    }

    private Task KeepUnusedChild()
    {
        if (childLeftoverBusy) return Task.CompletedTask;
        childLeftover = null;
        childLeftoverAsking = false;
        childLeftoverError = null;
        return Task.CompletedTask;
    }

    private async Task ConfirmDiscardUnusedChild()
    {
        if (!ShowsChildLeftover || !childLeftoverAsking || childLeftoverBusy || ChildExtraction is null || childLeftover is not { } leftover) return;
        childLeftoverBusy = true;
        childLeftoverError = null;
        try
        {
            var outcome = await ChildExtraction.DiscardUnusedChildAsync(leftover.ChildId, leftover.ContentHash);
            childLeftoverAsking = false;
            if (!outcome.Succeeded)
            {
                childLeftoverError = outcome.Message;
                if (outcome.Status is WorkflowChildDiscardStatus.Changed or WorkflowChildDiscardStatus.NotFound) childLeftover = null;
                return;
            }
            childLeftover = null;
            childLeftoverNotice = outcome.Message;
            childLeftoverNoticeHash = WorkflowJson.ComputeDraftHash(Definition);
            if (ChildWorkflowCreated.HasDelegate) await ChildWorkflowCreated.InvokeAsync(leftover.ChildId);
        }
        catch (Exception exception)
        {
            childLeftoverAsking = false;
            childLeftoverError = $"Workflow {leftover.ChildId} could not be removed and was left as it is: {exception.Message}";
        }
        finally
        {
            childLeftoverBusy = false;
        }
    }

    /// <summary>
    /// A success notice describes one edit, so it is shown only while the document is the one that edit produced. Undo, redo or any
    /// later definition change clears it, so it never claims a replacement the graph no longer shows.
    /// </summary>
    private void ClearStaleEditNotices()
    {
        if (childExtractionNotice is null && functionExtractionNotice is null && childLeftoverNotice is null) return;
        var current = WorkflowJson.ComputeDraftHash(Definition);
        if (childLeftoverNotice is not null && childLeftoverNoticeHash != current) childLeftoverNotice = null;
        if (childExtractionNotice is not null && childExtractionNoticeHash != current) childExtractionNotice = null;
        if (functionExtractionNotice is not null && functionExtractionNoticeHash != current) functionExtractionNotice = null;
    }

    private bool ShowsChildExtraction(string nodeId) =>
        IsUnifiedGraph && WorkflowChildExtractionFlow.FindForEachOwner(Definition, nodeId) is not null;

    private async Task OpenChildExtraction(GraphContextRequest context, string sequenceNodeId)
    {
        await CloseMenu(context);
        OpenChildExtractionDialog(sequenceNodeId);
    }

    /// <summary>Opens the extraction dialog for the single Sequence in a For each's body; used by the Problems row action.</summary>
    public bool OpenChildExtractionForIterator(string forEachNodeId)
    {
        var sequences = Definition.Nodes.Where(pair => pair.Value.Type == NodeTypes.Sequence &&
            WorkflowChildExtractionFlow.FindForEachOwner(Definition, pair.Key) == forEachNodeId).Select(pair => pair.Key).ToArray();
        if (sequences.Length != 1 || ChildExtraction is null || ReadOnly || Disabled) return false;
        OpenChildExtractionDialog(sequences[0]);
        StateHasChanged();
        return true;
    }

    private void OpenChildExtractionDialog(string sequenceNodeId)
    {
        if (ChildExtraction is null || ReadOnly || Disabled || !ShowsChildExtraction(sequenceNodeId)) return;
        childExtractionSequenceId = sequenceNodeId;
        var label = EffectiveLayout.Nodes.GetValueOrDefault(sequenceNodeId)?.Label;
        childExtractionName = string.IsNullOrWhiteSpace(label) ? "Item workflow" : label.Trim();
        childExtractionId = ChildWorkflowSlug(childExtractionName);
        childExtractionIdEdited = false;
        childExtractionError = null;
        childExtractionNotice = null;
        childExtractionDefinitionHash = WorkflowJson.ComputeDraftHash(Definition);
        childExtractionLayoutHash = WorkflowLayoutJson.ComputeHash(EffectiveLayout, Definition);
        RefreshChildExtractionPreview();
        childExtractionOpen = true;
    }

    private void RefreshChildExtractionPreview() =>
        childExtractionPreview = WorkflowChildExtractionFlow.Preview(Definition, EffectiveLayout, childExtractionSequenceId, childExtractionId.Trim());

    private void ChildExtractionNameChanged(string value)
    {
        childExtractionName = value;
        if (!childExtractionIdEdited) childExtractionId = ChildWorkflowSlug(value);
        RefreshChildExtractionPreview();
    }

    private void ChildExtractionIdChanged(string value)
    {
        childExtractionId = value;
        childExtractionIdEdited = true;
        RefreshChildExtractionPreview();
    }

    private async Task ApplyChildExtraction()
    {
        if (!childExtractionOpen || childExtractionBusy || ChildExtraction is null || childExtractionPreview is not { CanExtract: true } ||
            string.IsNullOrWhiteSpace(childExtractionName) || childExtractionDefinitionHash is null || childExtractionLayoutHash is null) return;
        childExtractionBusy = true;
        childExtractionError = null;
        WorkflowChildExtractionOutcome? outcome = null;
        try
        {
            outcome = await ChildExtraction.ExtractAsync(new(Definition, EffectiveLayout, childExtractionSequenceId,
                childExtractionId.Trim(), childExtractionName.Trim(), childExtractionDefinitionHash, childExtractionLayoutHash));
            if (!outcome.Succeeded)
            {
                childExtractionError = outcome.Message;
                if (outcome.SuggestedChildId is { } suggestion)
                {
                    childExtractionId = suggestion;
                    childExtractionIdEdited = true;
                    childExtractionError += $" The ID '{suggestion}' is free and has been filled in; review it and try again.";
                    RefreshChildExtractionPreview();
                }
                return;
            }
            // One edit, one undo step. The child stays in the catalog when the graph edit is undone.
            await CommitEdit(outcome.Definition!, outcome.Layout!, outcome.CallNodeId);
            childExtractionOpen = false;
            childExtractionPreview = null;
            childExtractionNoticeHash = WorkflowJson.ComputeDraftHash(outcome.Definition!);
            childLeftoverNotice = null;
            childLeftoverAsking = false;
            childLeftoverError = null;
            // A reused child may predate this extraction (a retry after a failure), so only a child this call created is offered for removal.
            childLeftover = outcome is { ReusedChild: false, ChildContentHash: { } contentHash } ? new(outcome.ChildWorkflowId!, outcome.Version ?? 1, contentHash) : null;
            childExtractionNotice = $"Created and published workflow {outcome.ChildWorkflowId} (version {outcome.Version}) and replaced the Sequence routes with a call to it. " +
                $"Undo restores this graph and then offers to delete the unused workflow {outcome.ChildWorkflowId}. Save the workflow draft to keep the change.";
            if (ChildWorkflowCreated.HasDelegate) await ChildWorkflowCreated.InvokeAsync(outcome.ChildWorkflowId!);
        }
        catch (Exception exception)
        {
            childExtractionError = outcome is { Succeeded: true }
                ? $"Workflow {outcome.ChildWorkflowId} version {outcome.Version} was published but your graph was not updated: {exception.Message}"
                : $"The extraction failed: {exception.Message}";
        }
        finally
        {
            childExtractionBusy = false;
        }
    }

    private Task CancelChildExtraction()
    {
        if (childExtractionBusy) return Task.CompletedTask;
        childExtractionOpen = false;
        childExtractionPreview = null;
        childExtractionError = null;
        return Task.CompletedTask;
    }

    private static string ChildWorkflowSlug(string displayName)
    {
        var slug = new string(displayName.Trim().ToLowerInvariant().Select(character => char.IsAsciiLetterOrDigit(character) ? character : '-').ToArray());
        while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-", StringComparison.Ordinal);
        slug = slug.Trim('-');
        if (slug.Length == 0) slug = "item-workflow";
        return slug.Length > 120 ? slug[..120].TrimEnd('-') : slug;
    }

    private async Task CopyClipboardSelection(string[] ids, GraphContextRequest? context)
    {
        var id = ids.FirstOrDefault() ?? context?.NodeId;
        if (id is null) return;
        if (!CanCopyClipboardNode(id)) return;
        try
        {
            var selected = ids.Length > 0 ? ids : canvas is null ? [] : await canvas.SelectedNodeIds();
            var nodeIds = selected.Length > 0 && selected.Contains(id, StringComparer.Ordinal) ? selected : [id];
            if (nodeIds.Any(nodeId => !CanCopyClipboardNode(nodeId)))
                throw new ArgumentException("Every selected node must be a stateless pure data node without execution pins.");
            var selectedSet = nodeIds.ToHashSet(StringComparer.Ordinal);
            var incoming = Definition.Connections.Values
                .Where(edge => !selectedSet.Contains(edge.Source.NodeId) && selectedSet.Contains(edge.Target.NodeId))
                .Select(edge => new GraphClipboardInputBoundary(
                    ClipboardBoundaryId("input", edge.Target.NodeId, edge.Target.PortId),
                    DataPortType(edge.Source.NodeId, edge.Source.PortId, WorkflowPortDirection.Output),
                    edge.Target.NodeId, edge.Target.PortId))
                .ToArray();
            var outgoing = Definition.Connections.Values
                .Where(edge => selectedSet.Contains(edge.Source.NodeId) && !selectedSet.Contains(edge.Target.NodeId))
                .Select(edge => new GraphClipboardOutputBoundary(
                    ClipboardBoundaryId("output", edge.Source.NodeId, edge.Source.PortId),
                    DataPortType(edge.Target.NodeId, edge.Target.PortId, WorkflowPortDirection.Input),
                    edge.Source.NodeId, edge.Source.PortId))
                .ToArray();
            var fragment = GraphClipboardEditing.Extract(Definition, EffectiveLayout, nodeIds, incoming, outgoing);
            await JavaScript.InvokeVoidAsync("navigator.clipboard.writeText", GraphClipboardJson.Serialize(fragment));
            error = null;
            await CloseMenu(context);
        }
        catch (JSException)
        {
            error = "The browser blocked clipboard access. Allow clipboard access for this Studio tab and try again.";
        }
        catch (ArgumentException exception)
        {
            error = $"This node cannot be copied: {exception.Message}";
        }
    }

    private Task PasteClipboardNode(GraphContextRequest context) => PasteClipboardNodeAt(context.Position, context);

    private Task PasteClipboardNodeAt(GraphPoint position) => PasteClipboardNodeAt(position, null);

    private async Task PasteClipboardNodeAt(GraphPoint position, GraphContextRequest? context)
    {
        if (ReadOnly || Disabled) return;
        try
        {
            var fragment = GraphClipboardJson.Deserialize(await JavaScript.InvokeAsync<string>("navigator.clipboard.readText"));
            var inputBindings = fragment.Inputs.Select(boundary =>
            {
                if (boundary.SourceNodeId is null || boundary.SourcePortId is null ||
                    !Definition.Nodes.ContainsKey(boundary.SourceNodeId))
                    throw new ArgumentException("The copied node has an incoming wire that cannot be bound in this workflow.");
                return new GraphClipboardInputBinding(boundary.Id, boundary.SourceNodeId, boundary.SourcePortId);
            }).ToArray();
            var outputBindings = fragment.Outputs.Select(boundary =>
            {
                if (boundary.TargetNodeId is null || boundary.TargetPortId is null ||
                    !Definition.Nodes.ContainsKey(boundary.TargetNodeId))
                    throw new ArgumentException("The copied node has an outgoing wire that cannot be bound in this workflow.");
                return new GraphClipboardOutputBinding(boundary.Id, boundary.TargetNodeId, boundary.TargetPortId);
            }).ToArray();
            var pasted = GraphClipboardEditing.Paste(Definition, EffectiveLayout, fragment, inputBindings, outputBindings, position);
            await CloseMenu(context);
            await CommitEdit(pasted.Definition, pasted.Layout, pasted.NodeIdMap.Values.FirstOrDefault());
            error = null;
        }
        catch (JSException)
        {
            error = "The browser blocked clipboard access. Allow clipboard access for this Studio tab and try again.";
        }
        catch (JsonException)
        {
            error = "The clipboard does not contain a Visual Agent Workflow pure-data node.";
        }
        catch (ArgumentException exception)
        {
            error = $"The node could not be pasted: {exception.Message}";
        }
    }

    private string DataPortType(string nodeId, string portId, WorkflowPortDirection direction) =>
        Definition.Nodes.TryGetValue(nodeId, out var node)
            ? CanvasPorts(node).Single(port => port.Direction == direction && port.Id == portId).DataType ?? "string"
            : "string";

    private static string ClipboardBoundaryId(string prefix, string nodeId, string portId) =>
        $"{prefix}-{SanitizeClipboardId(nodeId)}-{SanitizeClipboardId(portId)}";

    private static string SanitizeClipboardId(string value) =>
        new(value.Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '-').ToArray());

    private Task CloseMenu(GraphContextRequest? context) => context is not null && canvas is not null ? canvas.CloseContextMenu(context.Id) : Task.CompletedTask;
    private async Task Reroute(GraphContextRequest context)
    {
        if (canvas is null || context.ConnectionId is null) return;
        await canvas.AddWaypoint(context.ConnectionId, context.Segment, context.Position.X, context.Position.Y);
        await CloseMenu(context);
    }

    private async Task Disconnect(string connectionId, GraphContextRequest context)
    {
        await CloseMenu(context);
        if (canvas is not null) await canvas.DisconnectWire(connectionId);
        else await Edit(() => GraphEditing.Disconnect(Definition, connectionId));
    }

    // Edit reports a rejected edit through the editor error banner and does not throw, so the canvas would announce success.
    // These wrappers rethrow the rejection so the canvas announces a failure instead.
    private async Task ConnectFromCanvas((string SourceId, string SourcePort, string TargetId, string TargetPort) pins)
    {
        var before = Definition;
        lastCommitted = null;
        await Edit(() => GraphEditing.ConnectPins(Definition, pins.SourceId, pins.SourcePort, pins.TargetId, pins.TargetPort));
        if (error is not null) throw new ArgumentException(error);
        if (lastCommitted is { } after) lastConnection = (before, after);
    }

    private async Task DisconnectFromCanvas(string connectionId)
    {
        await Edit(() => GraphEditing.Disconnect(Definition, connectionId));
        if (error is not null) throw new ArgumentException(error);
    }

    private WorkflowLayout PlaceAddedNodes(WorkflowDefinition next, WorkflowLayout presentation, string[] added, GraphContextRequest? context, PortReference? insertion)
    {
        if (added.Length == 0) return presentation;
        var anchor = selectedNode is { } id && added.Contains(id) ? id : added[0];
        var original = presentation.Nodes[anchor].Position;
        var desired = context?.Position ?? (insertion is not null
            ? new GraphPoint(EffectiveLayout.Nodes[insertion.NodeId].Position.X + 360, EffectiveLayout.Nodes[insertion.NodeId].Position.Y)
            : DefaultNodePosition(presentation, added));
        var minimumX = added.Min(nodeId => presentation.Nodes[nodeId].Position.X - original.X);
        var minimumY = added.Min(nodeId => presentation.Nodes[nodeId].Position.Y - original.Y);
        var maximumX = added.Max(nodeId => presentation.Nodes[nodeId].Position.X - original.X);
        var maximumY = added.Max(nodeId => presentation.Nodes[nodeId].Position.Y - original.Y);
        var x = Math.Clamp(desired.X, Math.Max(0, -minimumX), WorkflowLayoutJson.MaximumCoordinate - Math.Max(0, maximumX));
        var y = Math.Clamp(desired.Y, Math.Max(0, -minimumY), WorkflowLayoutJson.MaximumCoordinate - Math.Max(0, maximumY));
        var nodes = presentation.Nodes;
        foreach (var nodeId in added)
        {
            var previous = nodes[nodeId];
            nodes = nodes.SetItem(nodeId, previous with { Position = new(x + previous.Position.X - original.X, y + previous.Position.Y - original.Y) });
        }
        var wires = presentation.Wires;
        if (context is null && insertion is not null)
        {
            // Clicking the library opens space on the chosen path; dropping preserves the user's exact placement.
            var edge = Definition.Connections.Values.Single(e => e.Source == insertion);
            var downstream = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>(); queue.Enqueue(edge.Target.NodeId);
            while (queue.TryDequeue(out var target))
                if (downstream.Add(target)) foreach (var outgoing in Definition.Connections.Values.Where(e => e.Source.NodeId == target)) queue.Enqueue(outgoing.Target.NodeId);
            var shift = maximumX - minimumX + 360;
            if (downstream.All(target => nodes[target].Position.X + shift <= WorkflowLayoutJson.MaximumCoordinate))
            {
                foreach (var target in downstream)
                    nodes = nodes.SetItem(target, nodes[target] with { Position = new(nodes[target].Position.X + shift, nodes[target].Position.Y) });
                foreach (var wire in wires.Keys.Where(wireId => downstream.Contains(next.Connections[wireId].Source.NodeId) || downstream.Contains(next.Connections[wireId].Target.NodeId)).ToArray())
                    wires = wires.Remove(wire);
            }
        }
        return presentation with { Nodes = nodes, Wires = wires };
    }

    private GraphPoint DefaultNodePosition(WorkflowLayout presentation, string[] added)
    {
        var existing = Definition.Nodes.Keys.Where(id => !added.Contains(id, StringComparer.Ordinal))
            .Select(id => presentation.Nodes[id].Position).ToArray();
        if (existing.Length == 0) return new(320, 240);
        var left = existing.Min(point => point.X);
        var top = existing.Min(point => point.Y);
        var right = existing.Max(point => point.X);
        if (right <= WorkflowLayoutJson.MaximumCoordinate - 720) return new(right + 360, top);
        var bottom = existing.Max(point => point.Y);
        return new(left, Math.Min(bottom + 240, WorkflowLayoutJson.MaximumCoordinate - 320));
    }

    private GraphTemplateDefinition? templateDialog;
    private GraphContextRequest? templatePlacement;
    private readonly Dictionary<string, string> templateInputBindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> templateOutputBindings = new(StringComparer.Ordinal);
    private GraphTemplateInsertionResult? templatePreview;
    private string? templatePreviewMessage;

    private static string TemplateKey(GraphTemplateDefinition template) => $"template:{template.TemplateId}:{template.Version}";
    private static string TemplateBindingValue(string templatePortId, string nodeId, string portId) =>
        string.Join('\u001f', templatePortId, nodeId, portId);

    private static bool TryParseTemplateBinding(string value, string expectedPortId, out PortReference reference)
    {
        var parts = value.Split('\u001f');
        if (parts.Length == 3 && parts[0] == expectedPortId && parts[1].Length > 0 && parts[2].Length > 0)
        {
            reference = new(parts[1], parts[2]);
            return true;
        }
        reference = null!;
        return false;
    }

    private void OpenTemplateDialog(string key, GraphContextRequest? context)
    {
        if (TemplateCatalog is null) return;
        var identity = key["template:".Length..];
        var separator = identity.LastIndexOf(':');
        if (separator <= 0 || !int.TryParse(identity[(separator + 1)..], out var version)) return;
        var templateId = identity[..separator];
        var entry = TemplateCatalog.Get(templateId, version);
        if (entry is null) return;
        templateDialog = entry.Template.Definition;
        templatePlacement = context;
        templateInputBindings.Clear();
        templateOutputBindings.Clear();
        templatePreview = null;
        templatePreviewMessage = null;
        if (context?.SourceNodeId is { } sourceNodeId && context.SourcePortId is { } sourcePortId &&
            templateDialog.Body.Inputs.Count == 1 &&
            templateDialog.Body.Inputs.Values.Single().DataType == DataTypeOf(sourceNodeId, sourcePortId, output: true))
            templateInputBindings[templateDialog.Body.Inputs.Keys.Single()] = TemplateBindingValue(
                templateDialog.Body.Inputs.Keys.Single(), sourceNodeId, sourcePortId);
        if (context?.TargetNodeId is { } targetNodeId && context.TargetPortId is { } targetPortId &&
            templateDialog.Body.Outputs.Count == 1 &&
            templateDialog.Body.Outputs.Values.Single().DataType == DataTypeOf(targetNodeId, targetPortId, output: false))
            templateOutputBindings[templateDialog.Body.Outputs.Keys.Single()] = TemplateBindingValue(
                templateDialog.Body.Outputs.Keys.Single(), targetNodeId, targetPortId);
        PrepareTemplatePreview();
    }

    private string? DataTypeOf(string nodeId, string portId, bool output)
    {
        if (!Definition.Nodes.TryGetValue(nodeId, out var node)) return null;
        return CanvasPorts(node).FirstOrDefault(port => port.Id == portId && port.Kind == WorkflowPortKind.Data &&
            port.Direction == (output ? WorkflowPortDirection.Output : WorkflowPortDirection.Input))?.DataType;
    }

    private IReadOnlyList<GraphTemplatePortOption> TemplateInputOptions => templateDialog is null ? [] :
        [.. templateDialog.Body.Inputs.SelectMany(input => Definition.Nodes.SelectMany(node =>
            CanvasPorts(node.Value).Where(port => port.Direction == WorkflowPortDirection.Output && port.Kind == WorkflowPortKind.Data &&
                port.DataType == input.Value.DataType).Select(port => new GraphTemplatePortOption(
                    TemplateBindingValue(input.Key, node.Key, port.Id), $"{NodeLabel(node.Key)} · {port.Id}"))))];

    private IReadOnlyList<GraphTemplatePortOption> TemplateOutputOptions => templateDialog is null ? [] :
        [.. templateDialog.Body.Outputs.SelectMany(output => Definition.Nodes.SelectMany(node =>
            CanvasPorts(node.Value).Where(port => port.Direction == WorkflowPortDirection.Input && port.Kind == WorkflowPortKind.Data &&
                port.DataType == output.Value.DataType && port.Cardinality != WorkflowPortCardinality.Many &&
                !(node.Value.Type == NodeTypes.McpTool && !string.IsNullOrWhiteSpace(node.Value.McpArgumentsJson))).Select(port =>
            {
                var incoming = Definition.Connections.Values.Count(edge => edge.Kind == "data" && edge.Target == new PortReference(node.Key, port.Id));
                return new GraphTemplatePortOption(TemplateBindingValue(output.Key, node.Key, port.Id),
                    $"{NodeLabel(node.Key)} · {port.Id}", incoming == 1);
            })) )];

    private Task TemplateBindingChanged(GraphTemplateBindingChange change)
    {
        var bindings = change.IsInput ? templateInputBindings : templateOutputBindings;
        if (string.IsNullOrEmpty(change.Value)) bindings.Remove(change.TemplatePortId);
        else bindings[change.TemplatePortId] = change.Value;
        PrepareTemplatePreview();
        return Task.CompletedTask;
    }

    private void PrepareTemplatePreview()
    {
        templatePreview = null;
        templatePreviewMessage = null;
        if (templateDialog is null) return;
        if (templateDialog.Body.Inputs.Keys.Any(id => !templateInputBindings.TryGetValue(id, out var value) ||
            !TryParseTemplateBinding(value, id, out _)) ||
            templateDialog.Body.Outputs.Keys.Any(id => !templateOutputBindings.TryGetValue(id, out var value) ||
            !TryParseTemplateBinding(value, id, out _)))
        {
            templatePreviewMessage = "Choose a compatible source and destination for every template boundary.";
            return;
        }
        try
        {
            var request = CreateTemplateInsertionRequest();
            templatePreview = GraphTemplateEditing.Insert(Definition, templateDialog, request,
                _ => "template-node-" + Guid.NewGuid().ToString("N"),
                _ => "template-edge-" + Guid.NewGuid().ToString("N"));
        }
        catch (ArgumentException exception) { templatePreviewMessage = exception.Message; }
    }

    private GraphTemplateInsertionRequest CreateTemplateInsertionRequest() => new(
        [.. templateDialog!.Body.Inputs.Keys.Select(id => new GraphTemplateInputBinding(id,
            TryParseTemplateBinding(templateInputBindings[id], id, out var source) ? source : throw new ArgumentException("Choose every template input binding.")))],
        [.. templateDialog!.Body.Outputs.Keys.Select(id => new GraphTemplateOutputBinding(id,
            TryParseTemplateBinding(templateOutputBindings[id], id, out var target) ? target : throw new ArgumentException("Choose every template output binding.")))]);

    private async Task ApplyTemplate()
    {
        if (templateDialog is null) return;
        try
        {
            var result = GraphTemplateEditing.Insert(Definition, templateDialog, CreateTemplateInsertionRequest(),
                _ => "template-node-" + Guid.NewGuid().ToString("N"),
                _ => "template-edge-" + Guid.NewGuid().ToString("N"));
            var placement = templatePlacement;
            templateDialog = null;
            templatePlacement = null;
            await Edit(() => result.Definition, placement, preserveSelection: result.AddedNodeIds.FirstOrDefault());
        }
        catch (ArgumentException exception) { templatePreviewMessage = exception.Message; }
    }

    private void CancelTemplate()
    {
        templateDialog = null;
        templatePlacement = null;
        templatePreview = null;
        templatePreviewMessage = null;
    }
}
