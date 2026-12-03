using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace VisualAgentWorkflow.Blazor.Components;

/// <summary>
/// Base for the shared shape editors. Reordering or removing a keyed field moves or recreates its buttons, so the editor names the
/// control that should hold focus (<c>data-shape-control</c>) and restores it after the next render.
/// </summary>
public abstract class ShapeControlComponent : ComponentBase
{
    private string? pendingFocus;

    [Inject] private IJSRuntime JavaScript { get; set; } = default!;

    /// <summary>Distinguishes the focus targets of several editors on one page (for example one per function port); empty for a single editor.</summary>
    [Parameter] public string KeyPrefix { get; set; } = "";

    protected string AddKey => KeyPrefix + "add";
    protected string AdoptKey => KeyPrefix + "adopt";
    protected string OutputCopyKey => KeyPrefix + "output-copy";
    protected string UpKey(string fieldId) => KeyPrefix + "up:" + fieldId;
    protected string DownKey(string fieldId) => KeyPrefix + "down:" + fieldId;
    protected string RemoveKey(string fieldId) => KeyPrefix + "remove:" + fieldId;

    /// <summary>Runs an edit and then focuses the named control once the edited definition has rendered.</summary>
    protected Task EditThenFocus(EventCallback callback, string focusKey)
    {
        pendingFocus = focusKey;
        return callback.InvokeAsync();
    }

    protected Task EditThenFocus<T>(EventCallback<T> callback, T argument, string focusKey)
    {
        pendingFocus = focusKey;
        return callback.InvokeAsync(argument);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (pendingFocus is not { } key) return;
        pendingFocus = null;
        try
        {
            var assetVersion = typeof(ShapeControlComponent).Assembly.ManifestModule.ModuleVersionId.ToString("N");
            await using var module = await JavaScript.InvokeAsync<IJSObjectReference>("import", $"./_content/VisualAgentWorkflow.Blazor/tabInteractions.js?v={assetVersion}");
            if (module is not null) await module.InvokeAsync<bool>("focusShapeControl", key);
        }
        catch (Exception exception) when (exception is JSException or InvalidOperationException or JSDisconnectedException) { }
    }
}
