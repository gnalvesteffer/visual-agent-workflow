using System.Collections.Immutable;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

/// <summary>
/// The keyboard route to creating and removing wires (decision 0082): the node menu's "Connect pin…" dialog. It commits through the same
/// ConnectFromCanvas / DisconnectFromCanvas path as a pointer drag, so a refused edit and undo behave identically, and announces through the canvas's live regions.
/// </summary>
public partial class WorkflowEditor
{
    private string? connectPinNodeId;
    private int connectPinSource, connectPinTarget = -1;
    private string? connectPinError;
    private bool connectPinBusy;
    private string? pendingNodeFocus;
    private WorkflowDefinition? lastCommitted;
    private (WorkflowDefinition Before, WorkflowDefinition After)? lastConnection;
    private bool announceConnectionUndo;
    private GraphPinReference? connectPinOpenedFrom;
    private GraphPinReference? pendingPinFocus;

    private async Task OpenConnectPin(GraphContextRequest context, string nodeId)
    {
        await CloseMenu(context);
        if (ReadOnly || Disabled || !Definition.Nodes.ContainsKey(nodeId)) return;
        connectPinNodeId = nodeId;
        connectPinSource = 0;
        connectPinTarget = -1;
        connectPinError = null;
        connectPinBusy = false;
        connectPinOpenedFrom = null;
    }

    /// <summary>Enter or Space on a focused pin: the same dialog as the node menu, with that pin already chosen and focus returning to it on close.</summary>
    private Task OpenConnectPinAt(GraphPinReference pin)
    {
        if (ReadOnly || Disabled || !Definition.Nodes.ContainsKey(pin.NodeId)) return Task.CompletedTask;
        var pins = ConnectPinOptions(pin.NodeId);
        var index = pins.ToList().FindIndex(option => option.PortId == pin.PortId && option.Direction == pin.Direction);
        if (index < 0) return Task.CompletedTask;
        connectPinNodeId = pin.NodeId;
        connectPinSource = index;
        connectPinTarget = -1;
        connectPinError = null;
        connectPinBusy = false;
        connectPinOpenedFrom = pin;
        return Task.CompletedTask;
    }

    private string ConnectPinNodeLabel(string nodeId) =>
        ConnectPinChoices.NodeLabel(Definition, EffectiveLayout, ConnectPinChoices.NodeNames(Definition, EffectiveLayout), nodeId);

    private ImmutableArray<ConnectPinOption> ConnectPinOptions(string nodeId) => ConnectPinChoices.Pins(Definition, CanvasPorts, nodeId);

    private ConnectPinOption? ChosenConnectPin(string nodeId) => ConnectPinOptions(nodeId) is { Length: > 0 } pins ? pins[Math.Clamp(connectPinSource, 0, pins.Length - 1)] : null;

    private ImmutableArray<ConnectTargetOption> ConnectPinTargets(string nodeId) =>
        ChosenConnectPin(nodeId) is { } pin ? ConnectPinChoices.Targets(Definition, EffectiveLayout, CanvasPorts, nodeId, pin) : [];

    private ImmutableArray<ConnectPinWire> ConnectPinWires(string nodeId) =>
        ChosenConnectPin(nodeId) is { } pin ? ConnectPinChoices.Wires(Definition, EffectiveLayout, CanvasPorts, nodeId, pin) : [];

    private void ConnectPinSourceChanged(int index)
    {
        connectPinSource = index;
        connectPinTarget = -1;
        connectPinError = null;
    }

    private void CloseConnectPin()
    {
        pendingPinFocus = connectPinOpenedFrom;
        pendingNodeFocus = connectPinOpenedFrom is null ? connectPinNodeId : null;
        connectPinOpenedFrom = null;
        connectPinNodeId = null;
        connectPinError = null;
        connectPinBusy = false;
    }

    private Task CancelConnectPin()
    {
        CloseConnectPin();
        return Task.CompletedTask;
    }

    private async Task ApplyConnectPin()
    {
        if (connectPinNodeId is not { } nodeId || connectPinBusy || ReadOnly || Disabled || ChosenConnectPin(nodeId) is not { } pin) return;
        var targets = ConnectPinTargets(nodeId);
        if (connectPinTarget < 0 || connectPinTarget >= targets.Length)
        {
            // Connect stays enabled: a disabled button leaves the Tab order, so a quick Tab-Tab-Enter after choosing a target could land on Cancel.
            connectPinError = targets.IsEmpty ? "This pin has no compatible pin to connect to." : "Choose a target pin first.";
            return;
        }
        var target = targets[connectPinTarget];
        var names = ConnectPinChoices.NodeNames(Definition, EffectiveLayout);
        var chosen = $"{names[nodeId]} {ConnectPinChoices.PinDisplayName(Definition, CanvasPorts, nodeId, pin.PortId, pin.Direction)}";
        var (source, sink) = pin.Direction == WorkflowPortDirection.Output ? (chosen, target.PinName) : (target.PinName, chosen);
        var pins = pin.Direction == WorkflowPortDirection.Output
            ? (nodeId, pin.PortId, target.NodeId, target.PortId) : (target.NodeId, target.PortId, nodeId, pin.PortId);
        connectPinBusy = true;
        connectPinError = null;
        try
        {
            await ConnectFromCanvas(pins);
            await AnnounceConnection(ConnectPinChoices.Connected(source, sink, target.Replaced), failure: false);
            CloseConnectPin();
        }
        catch (ArgumentException exception)
        {
            // The dialog shows the refusal; the editor banner would repeat it behind the modal.
            error = null;
            connectPinError = IssueLocation.Humanize(ArgumentGuidance.Of(exception), Definition, EffectiveLayout);
            if (canvas is not null) await canvas.AnnounceConnectionFailureAsync(exception);
            connectPinBusy = false;
        }
    }

    private async Task ApplyDisconnectPin(string connectionId)
    {
        if (connectPinNodeId is not { } nodeId || connectPinBusy || ReadOnly || Disabled || ChosenConnectPin(nodeId) is not { } pin) return;
        var wire = ConnectPinWires(nodeId).FirstOrDefault(item => item.ConnectionId == connectionId);
        if (wire is null) return;
        connectPinBusy = true;
        connectPinError = null;
        try
        {
            await DisconnectFromCanvas(connectionId);
            await AnnounceConnection($"Disconnected {wire.Summary}.", failure: false);
            CloseConnectPin();
        }
        catch (ArgumentException exception)
        {
            error = null;
            connectPinError = IssueLocation.Humanize(ArgumentGuidance.Of(exception), Definition, EffectiveLayout);
            if (canvas is not null) await canvas.AnnounceConnectionFailureAsync(exception);
            connectPinBusy = false;
        }
    }

    private Task AnnounceConnection(string message, bool failure) => canvas is null ? Task.CompletedTask : canvas.AnnounceConnectionAsync(message, failure);

    /// <summary>
    /// Undo hands the editor the exact definition that preceded the last connection (the designer's history keeps references), so reference
    /// equality distinguishes "the connection was undone" from any other change without a second source of truth.
    /// </summary>
    private void NoteConnectionUndo()
    {
        if (lastConnection is { } connection && ReferenceEquals(orderedDefinition, connection.After) && ReferenceEquals(Definition, connection.Before))
            announceConnectionUndo = true;
    }

    private async Task AfterConnectPinRenderAsync()
    {
        if (announceConnectionUndo)
        {
            announceConnectionUndo = false;
            await AnnounceConnection("Undid connection.", failure: false);
        }
        if (pendingPinFocus is { } pin && connectPinNodeId is null)
        {
            pendingPinFocus = null;
            await InteractionModuleCall<bool>("focusPin", pin.NodeId, pin.PortId, pin.Direction == WorkflowPortDirection.Input ? "input" : "output");
        }
        if (pendingNodeFocus is { } nodeId && connectPinNodeId is null)
        {
            pendingNodeFocus = null;
            await InteractionModuleCall<bool>("focusNode", nodeId);
        }
    }
}
