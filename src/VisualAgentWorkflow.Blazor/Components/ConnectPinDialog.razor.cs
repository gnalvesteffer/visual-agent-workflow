using System.Collections.Immutable;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace VisualAgentWorkflow.Blazor.Components;

/// <summary>The keyboard route to creating a wire (decision 0082): two native selects and a button in a modal dialog opened from the node menu.</summary>
public partial class ConnectPinDialog : IDisposable
{
    [Inject] private IJSRuntime JavaScript { get; set; } = default!;
    [Parameter] public bool Open { get; set; }
    [Parameter] public string NodeLabel { get; set; } = "";
    [Parameter] public ImmutableArray<ConnectPinOption> Pins { get; set; } = [];
    [Parameter] public int SourceIndex { get; set; }
    [Parameter] public ImmutableArray<ConnectTargetOption> Targets { get; set; } = [];
    [Parameter] public int TargetIndex { get; set; } = -1;
    [Parameter] public ImmutableArray<ConnectPinWire> Wires { get; set; } = [];
    [Parameter] public string? Error { get; set; }
    [Parameter] public bool Busy { get; set; }
    [Parameter] public EventCallback<int> SourceChanged { get; set; }
    [Parameter] public EventCallback<int> TargetChanged { get; set; }
    [Parameter] public EventCallback Connect { get; set; }
    [Parameter] public EventCallback<string> Disconnect { get; set; }
    [Parameter] public EventCallback Cancel { get; set; }

    private ElementReference dialog;
    private ModalDialogBridge? bridge;

    // The option text carries the same words, but a narrow select clips them, so the chosen target's risk is also shown in full.
    private string? SelectedRisk => TargetIndex >= 0 && TargetIndex < Targets.Length ? Targets[TargetIndex].Risk : null;

    private static int ParseIndex(ChangeEventArgs args) => int.TryParse(args.Value?.ToString(), out var index) ? index : -1;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Escape closes the native dialog without a Blazor event; the bridge reports it as Cancel so Open state matches the page.
        bridge ??= new ModalDialogBridge(() => Cancel.InvokeAsync());
        await bridge.SyncAsync(JavaScript, dialog, Open);
    }

    public void Dispose() => bridge?.Dispose();
}
