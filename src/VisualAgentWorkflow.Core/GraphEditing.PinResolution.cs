using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>One candidate counterpart pin for a connection gesture, as accepted by <see cref="GraphEditing.ConnectPins"/>.</summary>
/// <param name="DataType">The counterpart pin's data type as ConnectPins would see it; for an Output node's data input this is the type it would adopt.</param>
/// <param name="IsOccupied">Whether connecting would replace at least one existing connection.</param>
/// <param name="ReplacedConnectionIds">Ids (in the data or execution connection table matching <paramref name="Kind"/>) that ConnectPins would remove.</param>
/// <param name="WouldCreateCycle">Whether the new edge would close a directed cycle in its channel (self-connection included). ConnectPins still accepts it as a draft.</param>
public sealed record CompatibleConnectionTarget(
    string NodeId,
    string PortId,
    string DisplayName,
    WorkflowPortKind Kind,
    WorkflowPortDirection Direction,
    string? DataType,
    bool IsOccupied,
    ImmutableArray<string> ReplacedConnectionIds,
    bool WouldCreateCycle);

public static partial class GraphEditing
{
    /// <summary>
    /// Enumerates the counterpart pins <see cref="ConnectPins"/> would accept for <paramref name="pin"/>: for an output pin the
    /// candidate inputs, for an input pin the candidate outputs. It uses the same resolver and predicate as ConnectPins, so the
    /// accepted set equals the enumerated set. Accepting means "does not throw": ConnectPins edits drafts and does not validate the
    /// result, so cyclic candidates are listed and flagged rather than hidden. The legacy (non-explicit) schemas mirror ConnectPins,
    /// including its self-connection rejection. Returns an empty list for an unknown node or pin.
    /// </summary>
    public static ImmutableArray<CompatibleConnectionTarget> CompatibleTargets(WorkflowDefinition definition, PortReference pin)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(pin);
        if (!definition.Nodes.TryGetValue(pin.NodeId, out var pinNode)) return [];
        var explicitGraph = WorkflowSchemaVersions.UsesExplicitGraph(definition);
        var cache = new PinCache(explicitGraph);
        var results = ImmutableArray.CreateBuilder<CompatibleConnectionTarget>();

        foreach (var direction in new[] { WorkflowPortDirection.Output, WorkflowPortDirection.Input })
        {
            if (!cache.Ports(pin.NodeId, pinNode).Any(port => port.Direction == direction && port.Id == pin.PortId)) continue;
            var counterpart = direction == WorkflowPortDirection.Output ? WorkflowPortDirection.Input : WorkflowPortDirection.Output;
            foreach (var (nodeId, node) in definition.Nodes)
            {
                foreach (var port in cache.Ports(nodeId, node).Where(port => port.Direction == counterpart).ToArray())
                {
                    var (source, target) = direction == WorkflowPortDirection.Output
                        ? (pin, new PortReference(nodeId, port.Id)) : (new PortReference(nodeId, port.Id), pin);
                    if (CanConnect(definition, source, target, cache) is not { } accepted) continue;
                    var resolved = direction == WorkflowPortDirection.Output ? accepted.Pins.TargetPort! : accepted.Pins.SourcePort!;
                    results.Add(new(nodeId, port.Id, port.DisplayName ?? port.Id, resolved.Kind, counterpart, resolved.DataType,
                        !accepted.Replaced.IsEmpty, accepted.Replaced, accepted.WouldCreateCycle));
                }
            }
        }
        return results.ToImmutable();
    }

    private sealed record ResolvedPins(NodeDefinition Source, NodeDefinition Target, WorkflowPortDescriptor? SourcePort, WorkflowPortDescriptor? TargetPort);
    private sealed record AcceptedConnection(ResolvedPins Pins, ImmutableArray<string> Replaced, bool WouldCreateCycle);

    /// <summary>Resolves each node's declared pins once; legacy schemas expose their data ports as descriptors.</summary>
    private sealed class PinCache(bool explicitGraph)
    {
        private readonly Dictionary<string, ImmutableArray<WorkflowPortDescriptor>> ports = new(StringComparer.Ordinal);

        public ImmutableArray<WorkflowPortDescriptor> Ports(string nodeId, NodeDefinition node)
        {
            if (!ports.TryGetValue(nodeId, out var resolved))
                ports[nodeId] = resolved = explicitGraph ? WorkflowPorts.Explicit(node) : LegacyPorts(node);
            return resolved;
        }
    }

    private static ImmutableArray<WorkflowPortDescriptor> LegacyPorts(NodeDefinition node) =>
    [
        .. WorkflowPorts.Inputs(node).Select(port => new WorkflowPortDescriptor(port.Id, WorkflowPortDirection.Input, WorkflowPortKind.Data, port.DataType)),
        .. WorkflowPorts.Outputs(node).Select(port => new WorkflowPortDescriptor(port.Id, WorkflowPortDirection.Output, WorkflowPortKind.Data, port.DataType))
    ];

    /// <summary>
    /// The one resolver behind ConnectPins and CompatibleTargets. Returns null when either node is missing. Explicit schemas let an
    /// Output node's data input adopt the source type (the retarget ConnectExplicitPins applies); legacy schemas synthesise Output's
    /// "in" as the source type. A missing pin is returned as null so callers can report it.
    /// </summary>
    private static ResolvedPins? ResolvePins(WorkflowDefinition definition, string sourceId, string sourcePortId, string targetId, string targetPortId, PinCache? cache = null)
    {
        if (!definition.Nodes.TryGetValue(sourceId, out var source) || !definition.Nodes.TryGetValue(targetId, out var target)) return null;
        var explicitGraph = WorkflowSchemaVersions.UsesExplicitGraph(definition);
        cache ??= new PinCache(explicitGraph);
        var sourcePort = cache.Ports(sourceId, source).SingleOrDefault(port => port.Direction == WorkflowPortDirection.Output && port.Id == sourcePortId);
        if (!explicitGraph)
        {
            var input = target.Type == NodeTypes.Output && targetPortId == "in"
                ? new WorkflowPortDescriptor("in", WorkflowPortDirection.Input, WorkflowPortKind.Data, sourcePort?.DataType ?? "")
                : cache.Ports(targetId, target).SingleOrDefault(port => port.Direction == WorkflowPortDirection.Input && port.Id == targetPortId);
            return new(source, target, sourcePort, input);
        }

        IEnumerable<WorkflowPortDescriptor> targetPorts;
        if (sourcePort is not null && target.Type == NodeTypes.Output &&
            (definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph))
        {
            target = target with { OutputDataType = sourcePort.Kind == WorkflowPortKind.Data ? sourcePort.DataType : target.OutputDataType };
            targetPorts = WorkflowPorts.Explicit(target);
        }
        else targetPorts = cache.Ports(targetId, target);
        return new(source, target, sourcePort, targetPorts.SingleOrDefault(port => port.Direction == WorkflowPortDirection.Input && port.Id == targetPortId));
    }

    /// <summary>The single compatibility rule: both pins exist, share a kind, and have exactly equal data types.</summary>
    private static bool IsCompatible(WorkflowPortDescriptor? source, WorkflowPortDescriptor? target) =>
        source is not null && target is not null && source.Kind == target.Kind && source.DataType == target.DataType;

    private static AcceptedConnection? CanConnect(WorkflowDefinition definition, PortReference source, PortReference target, PinCache cache)
    {
        if (ResolvePins(definition, source.NodeId, source.PortId, target.NodeId, target.PortId, cache) is not { } pins || !IsCompatible(pins.SourcePort, pins.TargetPort)) return null;
        var explicitGraph = WorkflowSchemaVersions.UsesExplicitGraph(definition);
        if (!explicitGraph && source.NodeId == target.NodeId) return null;
        var execution = explicitGraph && pins.SourcePort!.Kind == WorkflowPortKind.Execution;
        var replaced = !explicitGraph ? ReplacedLegacyConnectionIds(definition, pins.Target, source, target)
            : execution ? ReplacedExecutionConnectionIds(definition, pins.Target, source, target)
            : ReplacedDataConnectionIds(definition, target);
        var edges = execution ? definition.ExecutionConnections : definition.Connections;
        var remaining = (edges ?? ImmutableSortedDictionary<string, ConnectionDefinition>.Empty).Where(edge => !replaced.Contains(edge.Key)).Select(edge => edge.Value);
        return new(pins, replaced, Reaches(remaining, target.NodeId, source.NodeId));
    }

    /// <summary>Directed reachability, the same question the validator's data/execution acyclicity checks answer for a new edge.</summary>
    private static bool Reaches(IEnumerable<ConnectionDefinition> edges, string from, string to)
    {
        var adjacency = edges.Where(edge => edge?.Source is not null && edge.Target is not null)
            .ToLookup(edge => edge.Source.NodeId, edge => edge.Target.NodeId, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([from]);
        while (pending.TryPop(out var current))
        {
            if (current == to) return true;
            if (!seen.Add(current)) continue;
            foreach (var next in adjacency[current]) pending.Push(next);
        }
        return false;
    }

    private static ImmutableArray<string> ReplacedLegacyConnectionIds(WorkflowDefinition definition, NodeDefinition target, PortReference source, PortReference targetPin) =>
        [.. definition.Connections
            .Where(edge => target.Type is not (NodeTypes.Merge or NodeTypes.Output) && edge.Value.Target == targetPin || edge.Value.Source == source)
            .Select(edge => edge.Key)];

    private static ImmutableArray<string> ReplacedDataConnectionIds(WorkflowDefinition definition, PortReference targetPin) =>
        [.. definition.Connections.Where(edge => edge.Value.Target == targetPin).Select(edge => edge.Key)];

    private static ImmutableArray<string> ReplacedExecutionConnectionIds(WorkflowDefinition definition, NodeDefinition target, PortReference source, PortReference targetPin)
    {
        // Schema 1.26 treats incoming execution edges as mutually exclusive alternatives.
        // Each source pin still chooses only one destination; earlier schemas keep one edge per input.
        var allowsAlternativeInput = definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.BooleanTopologyGraph or WorkflowSchemaVersions.PureGraphFunctions or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph &&
            target.Type is NodeTypes.BooleanBranch or NodeTypes.Output or NodeTypes.Terminate;
        return [.. (definition.ExecutionConnections ?? ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
            .Where(edge => !allowsAlternativeInput && edge.Value.Target == targetPin || edge.Value.Source == source)
            .Select(edge => edge.Key)];
    }
}
