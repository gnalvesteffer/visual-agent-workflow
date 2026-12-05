using System.Collections.Immutable;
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

    protected internal string AddKey => KeyPrefix + "add";
    protected internal string AdoptKey => KeyPrefix + "adopt";
    protected string OutputCopyKey => KeyPrefix + "output-copy";
    /// <summary>The add button of the object level at <paramref name="parentPath"/>: the root level's key is the plain add key, so a nested editor's key can never collide with it.</summary>
    protected internal string AddKeyAt(ImmutableArray<string> parentPath) => parentPath.IsDefaultOrEmpty ? AddKey : AddKey + ":" + PathKey(parentPath);
    protected internal string UpKey(ImmutableArray<string> fieldPath) => KeyPrefix + "up:" + PathKey(fieldPath);
    protected internal string DownKey(ImmutableArray<string> fieldPath) => KeyPrefix + "down:" + PathKey(fieldPath);
    protected internal string RemoveKey(ImmutableArray<string> fieldPath) => KeyPrefix + "remove:" + PathKey(fieldPath);
    protected internal string UpKey(string fieldId) => UpKey([fieldId]);
    protected internal string DownKey(string fieldId) => DownKey([fieldId]);
    protected internal string RemoveKey(string fieldId) => RemoveKey([fieldId]);

    /// <summary>A field's focus identity is its whole id path: ids are unique per level only, so two nested editors on one page reuse the same inner ids.</summary>
    private static string PathKey(ImmutableArray<string> path) => string.Join('/', path);

    /// <summary>Runs an edit and then focuses the named control once the edited definition has rendered.</summary>
    protected internal Task EditThenFocus(EventCallback callback, string focusKey)
    {
        pendingFocus = focusKey;
        return callback.InvokeAsync();
    }

    protected internal Task EditThenFocus<T>(EventCallback<T> callback, T argument, string focusKey)
    {
        pendingFocus = focusKey;
        return callback.InvokeAsync(argument);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (pendingFocus is not { } key) return;
        pendingFocus = null;
        await FocusControl(key);
    }

    /// <summary>Moves keyboard focus to the control carrying <c>data-shape-control</c> (or, with <paramref name="editField"/>, the field editor carrying <c>data-shape-edit</c>) <paramref name="key"/>.</summary>
    protected internal async Task FocusControl(string key, bool editField = false)
    {
        try
        {
            await using var module = await ImportInteractions();
            if (module is not null) await module.InvokeAsync<bool>(editField ? "focusShapeEdit" : "focusShapeControl", key);
        }
        catch (Exception exception) when (exception is JSException or InvalidOperationException or JSDisconnectedException) { }
    }

    /// <summary>Moves keyboard focus to the first field editor of the shape editor that uses this component's <see cref="KeyPrefix"/>, so a whole-shape insert lands where the author edits next.</summary>
    protected internal async Task FocusFirstField()
    {
        try
        {
            await using var module = await ImportInteractions();
            if (module is not null) await module.InvokeAsync<bool>("focusFirstShapeField", KeyPrefix);
        }
        catch (Exception exception) when (exception is JSException or InvalidOperationException or JSDisconnectedException) { }
    }

    /// <summary>True when the field editor carrying <c>data-shape-edit</c> <paramref name="key"/> holds keyboard focus now.</summary>
    protected internal async Task<bool> HasFocus(string key)
    {
        try
        {
            await using var module = await ImportInteractions();
            return module is not null && await module.InvokeAsync<bool>("shapeEditHasFocus", key);
        }
        catch (Exception exception) when (exception is JSException or InvalidOperationException or JSDisconnectedException) { return false; }
    }

    private async ValueTask<IJSObjectReference> ImportInteractions()
    {
        var assetVersion = typeof(ShapeControlComponent).Assembly.ManifestModule.ModuleVersionId.ToString("N");
        return await JavaScript.InvokeAsync<IJSObjectReference>("import", $"./_content/VisualAgentWorkflow.Blazor/tabInteractions.js?v={assetVersion}");
    }
}
