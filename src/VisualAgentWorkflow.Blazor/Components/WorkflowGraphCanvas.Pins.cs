using System.Collections.Immutable;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

/// <summary>One pin on a canvas node, named by the node it sits on and its port id and direction.</summary>
public sealed record GraphPinReference(string NodeId, string PortId, WorkflowPortDirection Direction);

/// <summary>
/// Per-pin keyboard focus (decision 0082). Each node's pins form one roving-tabindex group: a single Tab stop, arrow keys move between the pins in the
/// browser (graphCanvas.js), and Enter or Space and Delete come back here so a connection or disconnection takes the same guarded path as a pointer drag
/// and is announced through the canvas's live regions. The pointer path is untouched: the sockets stay the drag handles.
/// </summary>
public partial class WorkflowGraphCanvas
{
    /// <summary>Raised when Enter or Space is pressed on a pin of an editable canvas; the host opens its connect-pin surface on that pin.</summary>
    [Parameter] public EventCallback<GraphPinReference> PinConnectRequested { get; set; }

    private const string PinHelpText = "Use Up and Down arrow keys to move between pins. Press Enter to connect this pin, or Delete to disconnect it.";

    private sealed record PinWire(string ConnectionId, string OtherNodeId, string OtherPortId);

    private sealed record PinIndex(ImmutableDictionary<string, string> Names, ImmutableDictionary<GraphPinReference, ImmutableArray<PinWire>> Wires);

    private WorkflowDefinition? pinIndexDefinition;
    private WorkflowLayout? pinIndexLayout;
    private PinIndex pinIndex = new(ImmutableDictionary<string, string>.Empty, ImmutableDictionary<GraphPinReference, ImmutableArray<PinWire>>.Empty);

    /// <summary>A compact read-only preview is a thumbnail, not a place to move through pins.</summary>
    private bool PinsFocusable => !(CompactReadOnly && ReadOnly);

    private static string PinHelpId(string nodeId) => $"vaw-pins-help-{nodeId}";

    private static string DirectionWord(WorkflowPortDirection direction) => direction == WorkflowPortDirection.Input ? "input" : "output";

    private PinIndex Pins()
    {
        if (ReferenceEquals(pinIndexDefinition, Definition) && ReferenceEquals(pinIndexLayout, Layout)) return pinIndex;
        var wires = new Dictionary<GraphPinReference, List<PinWire>>();
        void Add(GraphPinReference pin, PinWire wire)
        {
            if (!wires.TryGetValue(pin, out var list)) wires[pin] = list = [];
            list.Add(wire);
        }
        foreach (var (id, edge) in CanvasConnections.Select(connection => (connection.Id, connection.Definition)))
        {
            Add(new(edge.Source.NodeId, edge.Source.PortId, WorkflowPortDirection.Output), new(id, edge.Target.NodeId, edge.Target.PortId));
            Add(new(edge.Target.NodeId, edge.Target.PortId, WorkflowPortDirection.Input), new(id, edge.Source.NodeId, edge.Source.PortId));
        }
        pinIndex = new(ConnectPinChoices.NodeNames(Definition, Layout),
            wires.ToImmutableDictionary(pair => pair.Key, pair => pair.Value.ToImmutableArray()));
        pinIndexDefinition = Definition;
        pinIndexLayout = Layout;
        return pinIndex;
    }

    private Dictionary<string, object> PinGroupAttributes(string nodeId, ImmutableArray<WorkflowPortDescriptor> ports) =>
        !PinsFocusable || ports.IsEmpty ? [] : new()
        {
            ["role"] = "group",
            ["aria-label"] = $"{Pins().Names[nodeId]} pins",
            ["aria-describedby"] = PinHelpId(nodeId)
        };

    /// <summary>
    /// Roving tabindex: the node's first pin is the Tab stop until the browser moves it (focusin in graphCanvas.js), which Blazor's diff does not undo
    /// because the rendered value never changes. Sync repairs a group whose current stop was removed.
    /// </summary>
    private Dictionary<string, object> PinAttributes(string nodeId, WorkflowPortDescriptor port, WorkflowPortDescriptor? firstPin)
    {
        if (!PinsFocusable) return [];
        var attributes = new Dictionary<string, object>
        {
            ["role"] = "button",
            ["tabindex"] = firstPin is not null && firstPin.Id == port.Id && firstPin.Direction == port.Direction ? "0" : "-1",
            ["aria-label"] = PinAccessibleName(nodeId, port),
            ["data-pin-item"] = "",
            ["data-pin-node"] = nodeId,
            ["data-pin-port"] = port.Id,
            ["data-pin-direction"] = DirectionWord(port.Direction),
            ["data-pin-connected"] = Pins().Wires.ContainsKey(new(nodeId, port.Id, port.Direction)) ? "true" : "false"
        };
        if (CanEdit) attributes["aria-haspopup"] = "dialog";
        else attributes["aria-disabled"] = "true";
        return attributes;
    }

    /// <summary>"Uppercase 1, input pin in, string, connected to Input out", or "…, not connected".</summary>
    private string PinAccessibleName(string nodeId, WorkflowPortDescriptor port)
    {
        var index = Pins();
        var wires = index.Wires.GetValueOrDefault(new(nodeId, port.Id, port.Direction), []);
        var others = wires.Take(3).Select(wire => $"{index.Names.GetValueOrDefault(wire.OtherNodeId, "a step")} " +
            ConnectPinChoices.PinDisplayName(Definition, Ports, wire.OtherNodeId, wire.OtherPortId,
                port.Direction == WorkflowPortDirection.Input ? WorkflowPortDirection.Output : WorkflowPortDirection.Input));
        var state = wires.IsEmpty ? "not connected"
            : $"connected to {string.Join(", ", others)}{(wires.Length > 3 ? $" and {wires.Length - 3} more" : "")}";
        return $"{index.Names[nodeId]}, {DirectionWord(port.Direction)} pin {port.DisplayName ?? port.Id}, {(Definition.Nodes.TryGetValue(nodeId, out var node) ? PortTypeText(node, port) : port.DataType ?? "execution")}, {state}";
    }

    private bool TryPin(string nodeId, string portId, string direction, out GraphPinReference pin)
    {
        var kind = direction == "input" ? WorkflowPortDirection.Input : direction == "output" ? WorkflowPortDirection.Output : (WorkflowPortDirection?)null;
        pin = new(nodeId, portId, kind ?? WorkflowPortDirection.Input);
        return kind is not null && Definition.Nodes.TryGetValue(nodeId, out var node) && Ports(node).Any(port => port.Id == portId && port.Direction == kind);
    }

    /// <summary>Enter or Space on a pin: the host opens its connect-pin surface preselected on this pin.</summary>
    [JSInvokable]
    public async Task ActivatePin(string nodeId, string portId, string direction)
    {
        if (disposed || !TryPin(nodeId, portId, direction, out var pin)) return;
        if (!CanEdit || !PinConnectRequested.HasDelegate)
        {
            Announce($"{PinLabel(nodeId, portId)} cannot be connected here{(CanEdit ? "" : ": the graph is read-only")}.", failure: false);
            await InvokeAsync(StateHasChanged);
            return;
        }
        await PinConnectRequested.InvokeAsync(pin);
    }

    /// <summary>
    /// Delete or Backspace on a pin: disconnect its one wire through the same guarded path as the wire menu. With several wires it never guesses;
    /// the Connect pin dialog lists them so the user chooses.
    /// </summary>
    [JSInvokable]
    public async Task DisconnectPin(string nodeId, string portId, string direction)
    {
        if (disposed || !TryPin(nodeId, portId, direction, out var pin)) return;
        var wires = Pins().Wires.GetValueOrDefault(pin, []);
        var name = PinLabel(nodeId, portId);
        if (!CanEdit) Announce($"{name} cannot be disconnected: the graph is read-only.", failure: false);
        else if (wires.IsEmpty) Announce($"{name} is not connected.", failure: false);
        else if (wires.Length > 1) Announce($"{name} has {wires.Length} wires. Press Enter to choose which one to disconnect.", failure: false);
        else
        {
            await DisconnectWire(wires[0].ConnectionId);
            return;
        }
        await InvokeAsync(StateHasChanged);
    }
}
