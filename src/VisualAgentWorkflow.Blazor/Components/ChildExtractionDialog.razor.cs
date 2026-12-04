using System.Collections.Immutable;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

public partial class ChildExtractionDialog : IDisposable
{
    [Inject] private IJSRuntime JavaScript { get; set; } = default!;
    [Parameter] public bool Open { get; set; }
    [Parameter] public WorkflowChildExtractionPreview? Preview { get; set; }
    [Parameter, EditorRequired] public WorkflowDefinition Definition { get; set; } = default!;
    [Parameter] public WorkflowLayout? Layout { get; set; }
    [Parameter] public string Name { get; set; } = "";
    [Parameter] public string ChildId { get; set; } = "";
    [Parameter] public string? OperationError { get; set; }
    [Parameter] public bool OperationBusy { get; set; }
    [Parameter] public EventCallback<string> NameChanged { get; set; }
    [Parameter] public EventCallback<string> ChildIdChanged { get; set; }
    [Parameter] public EventCallback Apply { get; set; }
    [Parameter] public EventCallback Cancel { get; set; }

    private ElementReference dialog;
    private ModalDialogBridge? bridge;

    private ImmutableArray<WorkflowChildExtractionDiagnostic> Errors =>
        Preview is null ? [] : [.. Preview.Diagnostics.Where(diagnostic => diagnostic.Severity == "error")];
    private WorkflowChildExtractionBoundary? Boundary => Preview?.Plan?.Boundary;
    private WorkflowChildExtractionDiagnostic? Budget =>
        Preview?.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Code == WorkflowChildExtractionCodes.PreviewBudget);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Escape closes the native dialog without a Blazor event; the bridge reports it as Cancel so Open state matches the page.
        bridge ??= new ModalDialogBridge(() => Cancel.InvokeAsync());
        await bridge.SyncAsync(JavaScript, dialog, Open);
    }

    public void Dispose() => bridge?.Dispose();
}
