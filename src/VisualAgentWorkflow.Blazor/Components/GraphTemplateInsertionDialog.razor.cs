using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

public sealed record GraphTemplatePortOption(
    string Value,
    string Label,
    bool ReplacesExistingConnection = false);

public sealed record GraphTemplateBindingChange(string TemplatePortId, string Value, bool IsInput);

public partial class GraphTemplateInsertionDialog : IDisposable
{
    [Inject] private IJSRuntime JavaScript { get; set; } = default!;
    [Parameter] public bool Open { get; set; }
    [Parameter, EditorRequired] public GraphTemplateDefinition Template { get; set; } = default!;
    [Parameter] public IReadOnlyList<GraphTemplatePortOption> InputOptions { get; set; } = [];
    [Parameter] public IReadOnlyList<GraphTemplatePortOption> OutputOptions { get; set; } = [];
    [Parameter] public IReadOnlyDictionary<string, string> InputBindings { get; set; } = new Dictionary<string, string>();
    [Parameter] public IReadOnlyDictionary<string, string> OutputBindings { get; set; } = new Dictionary<string, string>();
    [Parameter] public string? PreviewMessage { get; set; }
    [Parameter] public int PreviewNodeCount { get; set; }
    [Parameter] public int PreviewConnectionCount { get; set; }
    [Parameter] public int PreviewReplacementCount { get; set; }
    [Parameter] public EventCallback<GraphTemplateBindingChange> BindingChanged { get; set; }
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

    private Task Changed(string portId, bool isInput, ChangeEventArgs args) =>
        BindingChanged.InvokeAsync(new GraphTemplateBindingChange(portId, args.Value?.ToString() ?? "", isInput));
}
