using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

public partial class GraphFunctionExtractionDialog : IDisposable
{
    [Inject] private IJSRuntime JavaScript { get; set; } = default!;
    [Parameter] public bool Open { get; set; }
    [Parameter] public GraphFunctionExtractionPlan? Plan { get; set; }
    [Parameter] public string Name { get; set; } = "";
    [Parameter] public string Description { get; set; } = "";
    [Parameter] public string? PreparationError { get; set; }
    [Parameter] public string? OperationError { get; set; }
    [Parameter] public bool OperationBusy { get; set; }
    [Parameter] public EventCallback<string> NameChanged { get; set; }
    [Parameter] public EventCallback<string> DescriptionChanged { get; set; }
    [Parameter] public EventCallback Apply { get; set; }
    [Parameter] public EventCallback Cancel { get; set; }

    private ElementReference dialog;
    private ModalDialogBridge? bridge;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Escape closes the native dialog without a Blazor event; the bridge reports it as Cancel so Open state matches the page.
        bridge ??= new ModalDialogBridge(() => Cancel.InvokeAsync());
        await bridge.SyncAsync(JavaScript, dialog, Open);
    }

    public void Dispose() => bridge?.Dispose();
}
