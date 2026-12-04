using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using VisualAgentWorkflow.Blazor.Components;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// The native dialog's close event (Escape) never reaches Blazor, so every dialog goes through <see cref="ModalDialogBridge"/>.
/// The JavaScript wiring is driven in the browser; these tests pin the owner-side contract and that no component relies on the
/// Blazor handlers that cannot fire.
/// </summary>
public sealed class ModalDialogBridgeTests
{
    private sealed class RecordingJs : IJSRuntime
    {
        public List<string> Calls { get; } = [];
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add(identifier == "import" ? "import" : identifier);
            return identifier == "import" ? ValueTask.FromResult((TValue)(object)new Module(Calls)) : ValueTask.FromResult(default(TValue)!);
        }
    }

    private sealed class Module(List<string> calls) : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) { calls.Add(identifier); return ValueTask.FromResult(default(TValue)!); }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<TValue>(identifier, args);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Escape_is_reported_once_and_the_dialog_can_be_shown_again()
    {
        var closed = 0;
        using var bridge = new ModalDialogBridge(() => { closed++; return Task.CompletedTask; });
        var js = new RecordingJs();

        await bridge.ShowAsync(js, default);
        Assert.True(bridge.Shown);
        Assert.Contains("showModalDialogNotifyClose", js.Calls);

        await bridge.NotifyClosed(); // the JavaScript close subscription
        await bridge.NotifyClosed(); // a duplicate is ignored
        Assert.Equal(1, closed);
        Assert.False(bridge.Shown);

        await bridge.ShowAsync(js, default);
        Assert.True(bridge.Shown);
        Assert.Equal(2, js.Calls.Count(call => call == "showModalDialogNotifyClose"));
    }

    [Fact]
    public async Task A_close_the_owner_asked_for_does_not_call_the_owner_back()
    {
        var closed = 0;
        using var bridge = new ModalDialogBridge(() => { closed++; return Task.CompletedTask; });
        var js = new RecordingJs();
        await bridge.ShowAsync(js, default);

        await bridge.CloseAsync(js, default);
        await bridge.NotifyClosed();

        Assert.Equal(0, closed);
        Assert.Contains("closeModalDialog", js.Calls);
    }

    [Fact]
    public async Task Sync_follows_the_open_flag_and_is_idempotent()
    {
        using var bridge = new ModalDialogBridge(() => Task.CompletedTask);
        var js = new RecordingJs();

        await bridge.SyncAsync(js, default, false);
        await bridge.SyncAsync(js, default, true);
        await bridge.SyncAsync(js, default, true);
        await bridge.SyncAsync(js, default, false);

        Assert.Equal(["import", "showModalDialogNotifyClose", "import", "closeModalDialog"], js.Calls);
    }

    [Fact]
    public void No_component_depends_on_the_blazor_dialog_close_or_cancel_handlers_that_never_fire()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !root.GetFiles("*.slnx").Any()) root = root.Parent;
        Assert.NotNull(root);
        var offenders = new[] { "VisualAgentWorkflow.Blazor", "VisualAgentWorkflow.Studio" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(root.FullName, "src", project), "*.razor", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                           System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(path), @"<dialog\b[^>]*@on(close|cancel)\b"))
            .Select(path => Path.GetRelativePath(root.FullName, path)).ToArray();
        Assert.Empty(offenders);
    }

    [Fact]
    public void No_component_calls_the_native_showModal_outside_the_bridge()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !root.GetFiles("*.slnx").Any()) root = root.Parent;
        Assert.NotNull(root);
        var offenders = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.*", SearchOption.AllDirectories)
            .Where(path => (path.EndsWith(".razor") || path.EndsWith(".cs")) && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                           !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path => File.ReadAllText(path).Contains("\"showModalDialog\"", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root.FullName, path)).ToArray();
        Assert.Empty(offenders);
    }
}
