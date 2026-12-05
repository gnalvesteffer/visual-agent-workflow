using System.Collections.Immutable;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

/// <summary>One pin of the node the Connect pin dialog was opened on.</summary>
public sealed record ConnectPinOption(string PortId, WorkflowPortDirection Direction, string Name, string Label);

/// <summary>An existing wire the connection would remove. <see cref="Moved"/> is a wire leaving the chosen source pin for another target; otherwise it occupied the target pin.</summary>
public sealed record ReplacedWire(string ConnectionId, bool Moved, string From, string To);

/// <summary>One counterpart pin offered by the dialog. Every kind-and-type-matched pin is offered; risks are only labelled.</summary>
public sealed record ConnectTargetOption(string NodeId, string PortId, string PinName, string Label, bool CreatesLoop, ImmutableArray<ReplacedWire> Replaced, string? Risk = null);

/// <summary>An existing wire on the chosen pin, offered for disconnecting.</summary>
public sealed record ConnectPinWire(string ConnectionId, string Label, string Summary);

/// <summary>
/// The pure naming and wording behind the keyboard "Connect pin…" dialog (decision 0082). Node names are "&lt;display name&gt; (&lt;type label&gt;)"; several nodes
/// that share a display name get an ordinal ("Uppercase 2") ordered by canvas position then id, so the number does not move when a list is reordered.
/// Ids never appear in the text; pins are named by display name, falling back to the port id as the canvas does.
/// </summary>
internal static class ConnectPinChoices
{
    public static string DisplayName(WorkflowDefinition definition, WorkflowLayout layout, string nodeId) =>
        layout.Nodes.TryGetValue(nodeId, out var presentation) && !string.IsNullOrWhiteSpace(presentation.Label)
            ? presentation.Label.Trim()
            : WorkflowGraphCanvas.FriendlyName(definition.Nodes[nodeId]);

    /// <summary>Node id to name, with an ordinal when the display name is shared.</summary>
    public static ImmutableDictionary<string, string> NodeNames(WorkflowDefinition definition, WorkflowLayout layout)
    {
        var names = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var group in definition.Nodes.Keys.GroupBy(id => DisplayName(definition, layout, id), StringComparer.OrdinalIgnoreCase))
        {
            var members = group.OrderBy(id => layout.Nodes.TryGetValue(id, out var node) ? node.Position.X : 0)
                .ThenBy(id => layout.Nodes.TryGetValue(id, out var node) ? node.Position.Y : 0)
                .ThenBy(id => id, StringComparer.Ordinal).ToArray();
            for (var index = 0; index < members.Length; index++)
                names[members[index]] = members.Length == 1 ? DisplayName(definition, layout, members[index]) : $"{DisplayName(definition, layout, members[index])} {index + 1}";
        }
        return names.ToImmutable();
    }

    /// <summary>"Name (type label)"; the type label is dropped when it only repeats the name.</summary>
    public static string NodeLabel(WorkflowDefinition definition, WorkflowLayout layout, ImmutableDictionary<string, string> names, string nodeId)
    {
        var type = WorkflowGraphCanvas.FriendlyName(definition.Nodes[nodeId]);
        return string.Equals(DisplayName(definition, layout, nodeId), type, StringComparison.OrdinalIgnoreCase) ? names[nodeId] : $"{names[nodeId]} ({type})";
    }

    public static string PinDisplayName(WorkflowDefinition definition, Func<NodeDefinition, ImmutableArray<WorkflowPortDescriptor>> ports, string nodeId, string portId, WorkflowPortDirection? direction = null) =>
        definition.Nodes.TryGetValue(nodeId, out var node)
            ? ports(node).FirstOrDefault(port => port.Id == portId && (direction is null || port.Direction == direction))?.DisplayName ?? portId
            : portId;

    public static ImmutableArray<ConnectPinOption> Pins(WorkflowDefinition definition, Func<NodeDefinition, ImmutableArray<WorkflowPortDescriptor>> ports, string nodeId) =>
        !definition.Nodes.TryGetValue(nodeId, out var node) ? [] :
        [.. ports(node).OrderBy(port => port.Direction == WorkflowPortDirection.Input ? 0 : 1).Select(port =>
            new ConnectPinOption(port.Id, port.Direction, port.DisplayName ?? port.Id,
                $"{port.DisplayName ?? port.Id} · {WorkflowGraphCanvas.PortTypeText(node, port)} {(port.Direction == WorkflowPortDirection.Input ? "input" : "output")}"))];

    /// <summary>The counterpart pins <see cref="GraphEditing.CompatibleTargets"/> returns for the chosen pin, labelled with their risks.</summary>
    public static ImmutableArray<ConnectTargetOption> Targets(WorkflowDefinition definition, WorkflowLayout layout,
        Func<NodeDefinition, ImmutableArray<WorkflowPortDescriptor>> ports, string nodeId, ConnectPinOption pin)
    {
        var names = NodeNames(definition, layout);
        string Pin(string id, string port) => $"{names.GetValueOrDefault(id, "a step")} {PinDisplayName(definition, ports, id, port)}";
        var chosen = new PortReference(nodeId, pin.PortId);
        var choosesSource = pin.Direction == WorkflowPortDirection.Output;
        var results = ImmutableArray.CreateBuilder<ConnectTargetOption>();
        foreach (var candidate in GraphEditing.CompatibleTargets(definition, chosen))
        {
            var (source, target) = choosesSource ? (chosen, new PortReference(candidate.NodeId, candidate.PortId)) : (new PortReference(candidate.NodeId, candidate.PortId), chosen);
            var table = candidate.Kind == WorkflowPortKind.Execution ? definition.ExecutionConnections : definition.Connections;
            var replaced = ImmutableArray.CreateBuilder<ReplacedWire>();
            foreach (var id in candidate.ReplacedConnectionIds)
            {
                if (table is null || !table.TryGetValue(id, out var edge)) continue;
                replaced.Add(new(id, edge.Target != target, Pin(edge.Source.NodeId, edge.Source.PortId), Pin(edge.Target.NodeId, edge.Target.PortId)));
            }
            var risks = new List<string>();
            risks.AddRange(replaced.Select(wire => wire.Moved ? $"Moves wire from {wire.From} to {wire.To}" : $"Replaces wire from {wire.From}"));
            if (candidate.WouldCreateCycle) risks.Add("Creates a loop");
            var pinName = Pin(candidate.NodeId, candidate.PortId);
            var label = $"{NodeLabel(definition, layout, names, candidate.NodeId)} · {candidate.DisplayName}{(risks.Count == 0 ? "" : " — " + string.Join("; ", risks))}";
            results.Add(new(candidate.NodeId, candidate.PortId, pinName, label, candidate.WouldCreateCycle, replaced.ToImmutable(), risks.Count == 0 ? null : string.Join("; ", risks) + "."));
        }
        return results.OrderBy(option => names[option.NodeId], StringComparer.OrdinalIgnoreCase).ThenBy(option => option.PinName, StringComparer.OrdinalIgnoreCase).ToImmutableArray();
    }

    /// <summary>Wires attached to the chosen pin, each with the Disconnect wording.</summary>
    public static ImmutableArray<ConnectPinWire> Wires(WorkflowDefinition definition, WorkflowLayout layout,
        Func<NodeDefinition, ImmutableArray<WorkflowPortDescriptor>> ports, string nodeId, ConnectPinOption pin)
    {
        var names = NodeNames(definition, layout);
        string Pin(string id, string port) => $"{names.GetValueOrDefault(id, "a step")} {PinDisplayName(definition, ports, id, port)}";
        var chosen = new PortReference(nodeId, pin.PortId);
        return [.. definition.Connections.Concat(definition.ExecutionConnections ?? ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
            .Where(pair => pin.Direction == WorkflowPortDirection.Output ? pair.Value.Source == chosen : pair.Value.Target == chosen)
            .Select(pair => new ConnectPinWire(pair.Key,
                pin.Direction == WorkflowPortDirection.Output ? Pin(pair.Value.Target.NodeId, pair.Value.Target.PortId) : Pin(pair.Value.Source.NodeId, pair.Value.Source.PortId),
                $"{Pin(pair.Value.Source.NodeId, pair.Value.Source.PortId)} from {Pin(pair.Value.Target.NodeId, pair.Value.Target.PortId)}"))
            .OrderBy(wire => wire.Label, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>"Connected A out to B in. Replaced wire from C out." The replaced part is present whenever a wire was removed or moved.</summary>
    public static string Connected(string source, string target, ImmutableArray<ReplacedWire> replaced) =>
        string.Join(" ", [$"Connected {source} to {target}.", .. replaced.Select(wire => wire.Moved
            ? $"Moved wire from {wire.From}; it no longer goes to {wire.To}."
            : $"Replaced wire from {wire.From}.")]);
}
