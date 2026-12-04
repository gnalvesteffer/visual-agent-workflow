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
    private bool dialogShown;

    private ImmutableArray<WorkflowChildExtractionDiagnostic> Errors =>
        Preview is null ? [] : [.. Preview.Diagnostics.Where(diagnostic => diagnostic.Severity == "error")];
    private WorkflowChildExtractionBoundary? Boundary => Preview?.Plan?.Boundary;
    private WorkflowChildExtractionDiagnostic? Budget =>
        Preview?.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Code == WorkflowChildExtractionCodes.PreviewBudget);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (Open == dialogShown) return;
        var assetVersion = typeof(ChildExtractionDialog).Assembly.ManifestModule.ModuleVersionId.ToString("N");
        await using var module = await JavaScript.InvokeAsync<IJSObjectReference>("import", $"./_content/VisualAgentWorkflow.Blazor/tabInteractions.js?v={assetVersion}");
        if (Open) await module.InvokeVoidAsync("showModalDialogNotifyClose", dialog, self ??= DotNetObjectReference.Create(this));
        else await module.InvokeVoidAsync("closeModalDialog", dialog);
        dialogShown = Open;
    }

    private DotNetObjectReference<ChildExtractionDialog>? self;

    /// <summary>Escape closes the native dialog without a Blazor event; this tells the owner so its state matches.</summary>
    [JSInvokable]
    public Task NotifyClosed() => Open && dialogShown ? Cancel.InvokeAsync() : Task.CompletedTask;

    public void Dispose() => self?.Dispose();
}
