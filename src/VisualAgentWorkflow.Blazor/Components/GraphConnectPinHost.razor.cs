using System.Collections.Immutable;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

/// <summary>
/// The keyboard Connect pin dialog for an editor that owns a bare <see cref="WorkflowGraphCanvas"/> (the function body editors; decision 0082). Wire
/// <see cref="WorkflowGraphCanvas.PinConnectRequested"/> to <see cref="OpenAtAsync"/>. A commit calls the host's own <see cref="Connect"/> and
/// <see cref="Disconnect"/> callbacks, the same guarded Core edits a pointer drag uses, and a refusal arrives as an <see cref="ArgumentException"/>
/// that the dialog shows in its alert and the canvas announces. Focus returns to the pin that opened the dialog.
/// </summary>
public sealed partial class GraphConnectPinHost : ComponentBase
{
    [Inject] private IJSRuntime JavaScript { get; set; } = default!;
    [Parameter, EditorRequired] public WorkflowDefinition Definition { get; set; } = default!;
    [Parameter, EditorRequired] public WorkflowLayout Layout { get; set; } = default!;
    /// <summary>The canvas whose pins open this dialog; it supplies the pin set and the live-region announcements.</summary>
    [Parameter, EditorRequired] public WorkflowGraphCanvas? Canvas { get; set; }
    [Parameter] public bool ReadOnly { get; set; }
    /// <summary>Connects source to target through the editor's guarded edit; throws <see cref="ArgumentException"/> when the edit is refused. An <see cref="EventCallback"/> so the owner re-renders with the new graph.</summary>
    [Parameter, EditorRequired] public EventCallback<(string SourceId, string SourcePort, string TargetId, string TargetPort)> Connect { get; set; }
    /// <summary>Removes a wire through the editor's guarded edit; throws <see cref="ArgumentException"/> when the edit is refused.</summary>
    [Parameter, EditorRequired] public EventCallback<string> Disconnect { get; set; }

    private string? nodeId;
    private int sourceIndex, targetIndex = -1;
    private string? error;
    private bool busy;
    private GraphPinReference? openedFrom, pendingFocus;

    private ImmutableArray<WorkflowPortDescriptor> Ports(NodeDefinition node) => Canvas?.PortsOf(node) ?? WorkflowPorts.Explicit(node);
    private string NodeLabel(string id) => ConnectPinChoices.NodeLabel(Definition, Layout, ConnectPinChoices.NodeNames(Definition, Layout), id);
    private ImmutableArray<ConnectPinOption> Options(string id) => ConnectPinChoices.Pins(Definition, Ports, id);
    private ConnectPinOption? Chosen(string id) => Options(id) is { Length: > 0 } pins ? pins[Math.Clamp(sourceIndex, 0, pins.Length - 1)] : null;
    private ImmutableArray<ConnectTargetOption> Targets(string id) => Chosen(id) is { } pin ? ConnectPinChoices.Targets(Definition, Layout, Ports, id, pin) : [];
    private ImmutableArray<ConnectPinWire> Wires(string id) => Chosen(id) is { } pin ? ConnectPinChoices.Wires(Definition, Layout, Ports, id, pin) : [];

    /// <summary>Opens the dialog on <paramref name="pin"/> (Enter or Space on a focused pin); focus returns to it on close.</summary>
    public Task OpenAtAsync(GraphPinReference pin)
    {
        if (ReadOnly || !Definition.Nodes.ContainsKey(pin.NodeId)) return Task.CompletedTask;
        var index = Options(pin.NodeId).ToList().FindIndex(option => option.PortId == pin.PortId && option.Direction == pin.Direction);
        if (index < 0) return Task.CompletedTask;
        (nodeId, sourceIndex, targetIndex, error, busy, openedFrom) = (pin.NodeId, index, -1, null, false, pin);
        StateHasChanged();
        return Task.CompletedTask;
    }

    private void SourceChanged(int index) => (sourceIndex, targetIndex, error) = (index, -1, null);

    private void Close()
    {
        pendingFocus = openedFrom;
        (nodeId, openedFrom, error, busy) = (null, null, null, false);
    }

    private Task CancelAsync()
    {
        Close();
        return Task.CompletedTask;
    }

    private async Task ApplyConnect()
    {
        if (nodeId is not { } id || busy || ReadOnly || Chosen(id) is not { } pin) return;
        var targets = Targets(id);
        if (targetIndex < 0 || targetIndex >= targets.Length)
        {
            error = targets.IsEmpty ? "This pin has no compatible pin to connect to." : "Choose a target pin first.";
            return;
        }
        var target = targets[targetIndex];
        var chosen = $"{ConnectPinChoices.NodeNames(Definition, Layout)[id]} {ConnectPinChoices.PinDisplayName(Definition, Ports, id, pin.PortId, pin.Direction)}";
        var (source, sink) = pin.Direction == WorkflowPortDirection.Output ? (chosen, target.PinName) : (target.PinName, chosen);
        var pins = pin.Direction == WorkflowPortDirection.Output ? (id, pin.PortId, target.NodeId, target.PortId) : (target.NodeId, target.PortId, id, pin.PortId);
        await Commit(() => Connect.InvokeAsync(pins), ConnectPinChoices.Connected(source, sink, target.Replaced));
    }

    private async Task ApplyDisconnect(string connectionId)
    {
        if (nodeId is not { } id || busy || ReadOnly || Chosen(id) is null) return;
        if (Wires(id).FirstOrDefault(item => item.ConnectionId == connectionId) is not { } wire) return;
        await Commit(() => Disconnect.InvokeAsync(connectionId), $"Disconnected {wire.Summary}.");
    }

    private async Task Commit(Func<Task> edit, string announcement)
    {
        (busy, error) = (true, null);
        try
        {
            await edit();
            if (Canvas is not null) await Canvas.AnnounceConnectionAsync(announcement, failure: false);
            Close();
        }
        catch (ArgumentException exception)
        {
            error = IssueLocation.Humanize(ArgumentGuidance.Of(exception), Definition, Layout);
            if (Canvas is not null) await Canvas.AnnounceConnectionFailureAsync(exception);
            busy = false;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (pendingFocus is not { } pin || nodeId is not null) return;
        pendingFocus = null;
        try
        {
            await using var module = await JavaScript.InvokeAsync<IJSObjectReference>("import",
                $"./_content/VisualAgentWorkflow.Blazor/tabInteractions.js?v={typeof(GraphConnectPinHost).Assembly.ManifestModule.ModuleVersionId:N}");
            await module.InvokeVoidAsync("focusPin", pin.NodeId, pin.PortId, pin.Direction == WorkflowPortDirection.Input ? "input" : "output");
        }
        catch (Exception exception) when (exception is JSException or InvalidOperationException or JSDisconnectedException) { }
    }
}
