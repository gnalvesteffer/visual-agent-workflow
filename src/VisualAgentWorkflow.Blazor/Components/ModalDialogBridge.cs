using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace VisualAgentWorkflow.Blazor.Components;

/// <summary>
/// The one way a component shows a native modal <c>&lt;dialog&gt;</c>. The browser closes a dialog on Escape (and on a form or script close)
/// by raising a non-bubbling <c>close</c> event that Blazor's <c>@onclose</c> and <c>@oncancel</c> never receive, so an owner that relied on
/// them kept believing the dialog was open and could not reopen it. The bridge subscribes in JavaScript and calls back into the owner, so
/// Escape, the Close button and a programmatic close all end the same way. A close the owner asked for (<see cref="CloseAsync"/>) does not
/// call back. Keyboard focus returns to the control that opened the dialog when it is still on the page.
/// </summary>
public sealed class ModalDialogBridge : IDisposable
{
    private readonly Func<Task> closedByUser;
    private DotNetObjectReference<ModalDialogBridge>? self;

    /// <param name="closedByUser">Called when the dialog was closed from the browser (Escape); the owner clears its open state here.</param>
    public ModalDialogBridge(Func<Task> closedByUser) => this.closedByUser = closedByUser;

    /// <summary>True from the moment the dialog was shown until it is closed by either side.</summary>
    public bool Shown { get; private set; }

    /// <summary>Shows the dialog when <paramref name="open"/> and it is not yet shown, and closes it in the opposite case.</summary>
    public async Task SyncAsync(IJSRuntime javaScript, ElementReference dialog, bool open)
    {
        if (open == Shown) return;
        if (open) await ShowAsync(javaScript, dialog);
        else await CloseAsync(javaScript, dialog);
    }

    public async Task ShowAsync(IJSRuntime javaScript, ElementReference dialog)
    {
        if (Shown) return;
        await using var module = await ImportAsync(javaScript);
        await module.InvokeVoidAsync("showModalDialogNotifyClose", dialog, self ??= DotNetObjectReference.Create(this));
        Shown = true;
    }

    public async Task CloseAsync(IJSRuntime javaScript, ElementReference dialog)
    {
        if (!Shown) return;
        Shown = false;
        try
        {
            await using var module = await ImportAsync(javaScript);
            await module.InvokeVoidAsync("closeModalDialog", dialog);
        }
        catch (JSException) { }
        catch (JSDisconnectedException) { }
    }

    /// <summary>Forgets a dialog whose element was removed from the page; there is nothing left to close.</summary>
    public void Detached() => Shown = false;

    [JSInvokable]
    public Task NotifyClosed()
    {
        if (!Shown) return Task.CompletedTask;
        Shown = false;
        return closedByUser();
    }

    public void Dispose() => self?.Dispose();

    private static ValueTask<IJSObjectReference> ImportAsync(IJSRuntime javaScript) =>
        javaScript.InvokeAsync<IJSObjectReference>("import",
            $"./_content/VisualAgentWorkflow.Blazor/tabInteractions.js?v={typeof(ModalDialogBridge).Assembly.ManifestModule.ModuleVersionId:N}");
}
