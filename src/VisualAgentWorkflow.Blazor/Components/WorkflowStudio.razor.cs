using Microsoft.AspNetCore.Components;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

public partial class WorkflowStudio
{
    [Parameter, EditorRequired] public IWorkflowClient Client { get; set; } = default!;
    [Parameter] public IWorkflowCatalog? Catalog { get; set; }
    [Parameter] public IToolBindingCatalog? ToolCatalog { get; set; }
    [Parameter] public IAgentProviderCatalog? AgentCatalog { get; set; }
    [Parameter] public ISkillLibrary? SkillLibrary { get; set; }
    [Parameter] public IAgentProfileLibrary? AgentProfileLibrary { get; set; }
    [Parameter] public IGraphFunctionCatalog? FunctionCatalog { get; set; }
    [Parameter] public IGraphTemplateCatalog? TemplateCatalog { get; set; }
    [Parameter] public IReadOnlyList<WorkflowInterfaceImplementationRevision> InterfaceImplementations { get; set; } = [];
    [Parameter] public string ProjectId { get; set; } = "default";
    [Parameter] public bool IdeMode { get; set; }
    /// <summary>Preview gate passed through to the editor: offers creating For each and Break. Host configuration, default off.</summary>
    [Parameter] public bool AllowIteratorAuthoring { get; set; } = true;
    [Parameter] public string? InitialWorkflowId { get; set; }
    [Parameter] public Func<Task>? DraftSaved { get; set; }
    [Parameter] public EventCallback<string> WorkflowSelected { get; set; }
    private string workspaceView = "designer";
    private string runFilter = "";
    private void ShowDesigner() => workspaceView = "designer";
    private void ShowRun() => workspaceView = "run";
    private bool MatchesRunFilter(RunSnapshot run) => string.IsNullOrWhiteSpace(runFilter) ||
        run.Header.Definition.WorkflowId.Contains(runFilter, StringComparison.OrdinalIgnoreCase) ||
        run.Status.Contains(runFilter, StringComparison.OrdinalIgnoreCase) || run.Header.RunId.ToString().Contains(runFilter, StringComparison.OrdinalIgnoreCase);
    private string operation = "uppercase-reverse";
    private string input = "Hello, workflows!";
    private IReadOnlyList<RunSnapshot> runs = [];
    private RunSnapshot? snapshot;
    private WorkflowLayout? runLayout;
    private IWorkflowCatalog? boundCatalog;
    private bool starting;
    private bool startPaused;
    private bool controllingRun;
    private bool historyLoading;
    private bool interactive;
    private bool disposed;
    private string? historyError;
    private string? skippedNotice;
    private string? actionError;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? contextLifetime;
    private CancellationToken contextToken;
    private IWorkflowClient? boundClient;
    private long clientVersion;
    private long selectionVersion;
    private Task? polling;

    protected override async Task OnParametersSetAsync()
    {
        if (disposed || ReferenceEquals(boundClient, Client) && ReferenceEquals(boundCatalog, Catalog)) return;
        boundCatalog = Catalog;
        boundClient = Client;
        clientVersion++;
        contextLifetime?.Cancel();
        contextLifetime?.Dispose();
        contextLifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        contextToken = contextLifetime.Token;
        historyLoading = true;
        selectionVersion++;
        runs = [];
        workspaceView = Catalog is not null && Client is IPublishedWorkflowClient ? "designer" : "run";
        runFilter = "";
        snapshot = null; runLayout = null;
        historyError = null;
        skippedNotice = null;
        actionError = null;
        starting = false; startPaused = false; controllingRun = false;
        operation = "uppercase-reverse";
        input = "Hello, workflows!";
        _ = LoadInitialHistoryAsync(Client, clientVersion);
    }

    private async Task LoadInitialHistoryAsync(IWorkflowClient client, long version)
    {
        try { await RefreshHistory(); }
        finally
        {
            if (Current(client, version))
            {
                historyLoading = false;
                try { await InvokeAsync(StateHasChanged); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    protected override void OnAfterRender(bool firstRender)
    {
        if (!firstRender || disposed) return;
        interactive = true;
        // Prerendering never starts a timer. Disposal cancels observation, not backend execution.
        polling = PollAsync();
        StateHasChanged();
    }

    private bool Current(IWorkflowClient client, long version) =>
        !disposed && ReferenceEquals(boundClient, client) && version == clientVersion;

    private async Task PollAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime.Token))
                await InvokeAsync(async () =>
                {
                    if (!historyLoading && await RefreshHistory()) StateHasChanged();
                });
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (ObjectDisposedException) when (disposed) { }
    }

    private async Task Refresh()
    {
        historyLoading = true;
        try { await RefreshHistory(); }
        finally { historyLoading = false; }
    }

    private async Task<bool> RefreshHistory()
    {
        var client = Client;
        var version = clientVersion;
        var selection = selectionVersion;
        var selectedId = snapshot?.Header.RunId;
        var token = contextToken;
        try
        {
            RunSnapshot[] latest;
            string? notice = null;
            if (client is IWorkflowRunListingClient listing)
            {
                var readable = await listing.ListReadableRunsAsync().WaitAsync(token);
                latest = readable.Runs.Take(50).ToArray();
                notice = RunListingText.Notice(readable.Skipped.Count);
            }
            else latest = (await client.ListRunsAsync().WaitAsync(token)).Take(50).ToArray();
            var selected = selectedId is { } id ? await client.GetRunAsync(id).WaitAsync(token) : null;
            if (!Current(client, version)) return false;
            var changed = historyError is not null || skippedNotice != notice || !runs.Select(Summary).SequenceEqual(latest.Select(Summary));
            if (changed) runs = latest;
            historyError = null;
            skippedNotice = notice;
            if (selection == selectionVersion && selectedId == snapshot?.Header.RunId && !SameSnapshot(snapshot, selected))
            {
                snapshot = selected;
                changed = true;
            }
            return changed;
        }
        catch (OperationCanceledException) when (disposed) { return false; }
        catch
        {
            if (!Current(client, version)) return false;
            const string message = "Could not load run history. Check the backend diagnostics.";
            var changed = historyError != message;
            historyError = message;
            return changed;
        }
    }

    private static (Guid Id, int Count, string Status) Summary(RunSnapshot run) =>
        (run.Header.RunId, run.Events.Length, run.Status);

    private static bool SameSnapshot(RunSnapshot? first, RunSnapshot? second) =>
        first is null ? second is null : second is not null && Summary(first) == Summary(second);

    private async Task StartRun()
    {
        var client = Client;
        var version = clientVersion;
        starting = true;
        actionError = null;
        try
        {
            var definition = WorkflowTemplates.Create(operation);
            var request = startPaused && client is IWorkflowRunControl controls
                ? controls.StartPausedRunAsync(definition, input) : client.StartRunAsync(definition, input);
            var run = await request.WaitAsync(contextToken);
            if (!Current(client, version)) return;
            selectionVersion++;
            snapshot = run; runLayout = null;
            workspaceView = "run";
            await LoadRunLayout(run, selectionVersion, client, version);
            await RefreshHistory();
        }
        catch (OperationCanceledException) when (disposed) { }
        catch
        {
            if (Current(client, version)) actionError = "The run could not be started. Check the definition, input limit, and backend diagnostics.";
        }
        finally { if (Current(client, version)) starting = false; }
    }

    private async Task SelectRun(Guid id)
    {
        var client = Client;
        var version = clientVersion;
        var selection = ++selectionVersion;
        actionError = null;
        try
        {
            var run = await client.GetRunAsync(id).WaitAsync(contextToken);
            if (Current(client, version) && selection == selectionVersion)
            {
                snapshot = run; runLayout = null;
                workspaceView = "run";
                await LoadRunLayout(run, selection, client, version);
            }
        }
        catch (OperationCanceledException) when (disposed) { }
        catch { if (Current(client, version)) actionError = "Could not load the selected run. Try refreshing history."; }
    }

    private EventCallback<RunSnapshot> PublishedCallback(IWorkflowClient client)
    {
        var version = clientVersion;
        return EventCallback.Factory.Create<RunSnapshot>(this, async run =>
        {
            if (!Current(client, version)) return;
            selectionVersion++;
            snapshot = run; runLayout = null;
            workspaceView = "run";
            await LoadRunLayout(run, selectionVersion, client, version);
            await RefreshHistory();
        });
    }

    private async Task LoadRunLayout(RunSnapshot? run, long selection, IWorkflowClient client, long version)
    {
        if (run?.Header.Layout is { } captured)
        {
            if (Current(client, version) && selection == selectionVersion) runLayout = captured;
            return;
        }
        var catalog = Catalog;
        if (run is null || catalog is not IWorkflowDesignCatalog designs) return;
        try
        {
            var presentation = await designs.GetRevisionLayoutAsync(run.Header.RevisionId).WaitAsync(contextToken);
            if (Current(client, version) && selection == selectionVersion && ReferenceEquals(catalog, Catalog)) runLayout = presentation;
        }
        catch (OperationCanceledException) when (disposed || contextToken.IsCancellationRequested) { }
        catch
        {
            if (Current(client, version) && selection == selectionVersion)
                actionError = "The recorded layout could not be loaded. Execution evidence is shown with default positions.";
        }
    }

    private async Task SetPause(bool pause)
    {
        if (snapshot is null || controllingRun || Client is not IWorkflowRunControl controls) return;
        var client = Client; var version = clientVersion; var id = snapshot.Header.RunId;
        controllingRun = true; actionError = null;
        try
        {
            var command = pause ? controls.PauseRunAsync(id) : controls.ResumeRunAsync(id);
            await command.WaitAsync(contextToken);
            if (Current(client, version)) await RefreshHistory();
        }
        catch (OperationCanceledException) when (disposed || contextToken.IsCancellationRequested) { }
        catch
        {
            if (Current(client, version) && snapshot?.Header.RunId == id)
                actionError = "The pause/resume request could not be applied. Refresh the run's recorded state before retrying.";
        }
        finally { if (Current(client, version)) controllingRun = false; }
    }

    private async Task Cancel()
    {
        if (snapshot is null) return;
        var client = Client;
        var version = clientVersion;
        var id = snapshot.Header.RunId;
        actionError = null;
        try
        {
            await client.CancelRunAsync(id).WaitAsync(contextToken);
            if (Current(client, version)) await RefreshHistory();
        }
        catch (OperationCanceledException) when (disposed) { }
        catch { if (Current(client, version)) actionError = "Could not request run cancellation. Check its recorded status before retrying."; }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        await lifetime.CancelAsync();
        if (polling is not null) await polling;
        contextLifetime?.Dispose();
        lifetime.Dispose();
    }
}
