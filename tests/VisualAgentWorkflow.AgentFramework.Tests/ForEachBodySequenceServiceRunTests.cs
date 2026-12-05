using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, inline Sequence in For Each, increment 2c: the SERVICE entry. A marked definition started through
/// <see cref="LocalWorkflowRuntime"/> (what Studio and hosted runs use) runs with the real <see cref="AgentNodeExecutor"/> over a scripted
/// model when the host supplied a nonzero abandon grace, on the File and SQLite stores. Pause, step and breakpoints are refused by name.
/// </summary>
public sealed class ForEachBodySequenceServiceRunTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(250);
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"vaw-fe-seq-svc-{Guid.NewGuid():N}");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private sealed class Model(Func<string, CancellationToken, Task<ChatResponse>> script) : IChatClient
    {
        public ConcurrentQueue<string> Items { get; } = new();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var item = messages.First(message => message.Role == ChatRole.User).Text;
            Items.Enqueue(item);
            return script(item, cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static Task<ChatResponse> Text(string text) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
    {
        FinishReason = ChatFinishReason.Stop,
        Usage = new() { InputTokenCount = 3, OutputTokenCount = 1, TotalTokenCount = 4 }
    });

    private sealed class NoToolBroker : INodeToolBroker
    {
        public Task<IReadOnlyList<ToolBindingDescriptor>> ListBindingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
        public INodeToolScope OpenScope(NodeInvocationContext invocation) => new Scope();

        private sealed class Scope : INodeToolScope
        {
            public Task<IReadOnlyList<ToolBindingDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
            public Task<string> InvokeAsync(string bindingId, string input, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class TokenIgnoringAgents(IAgentNodeExecutor inner) : IAgentNodeExecutor
    {
        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() => inner.ListProvidersAsync();
        public Task<string> ExecuteAsync(NodeInvocationContext invocation, string input, CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(invocation, input, CancellationToken.None);
    }

    private static AgentNodeExecutor Real(Model model) => new([new AgentProviderRegistration(
        new("pass-proof", "Proof", "scripted-text-v1", true), () => model)], new NoToolBroker());

    private IWorkflowRunStore Open(bool sqlite) => sqlite
        ? new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3"))
        : new FileRunJournal(Path.Combine(directory, "runs"));

    private static async Task<RunSnapshot> Settled(IWorkflowRunStore store, Guid runId)
    {
        var until = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < until)
        {
            if (store.Get(runId) is { IsTerminal: true } snapshot) return snapshot;
            await Task.Delay(20);
        }
        throw new TimeoutException(string.Join(" | ", store.Get(runId)!.Events.Select(e => $"{e.Kind}:{e.NodeId}:{e.ScopeId}")));
    }

    private static async Task<LocalWorkflowRuntime> Started(IWorkflowRunStore store, IAgentNodeExecutor agents, TimeSpan? grace)
    {
        Directory.CreateDirectory(Path.GetTempPath());
        var runtime = grace is { } g
            ? new LocalWorkflowRuntime(store, NullLogger<LocalWorkflowRuntime>.Instance, null, agents, null, null, new SequenceDrainOptions(g))
            : new LocalWorkflowRuntime(store, NullLogger<LocalWorkflowRuntime>.Instance, null, agents);
        await runtime.StartAsync(CancellationToken.None);
        return runtime;
    }

    private static string[] Shape(IEnumerable<ExecutionEvent> events) =>
        events.Select(evt => $"{evt.Kind}|{evt.NodeId}|{evt.ScopeId}").Order(StringComparer.Ordinal).ToArray();

    private static string[] Terminals(RunSnapshot run, params string[] kinds) =>
        run.Events.Where(evt => kinds.Contains(evt.Kind)).Select(evt => $"{evt.Kind}|{evt.ScopeId}").Order(StringComparer.Ordinal).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_marked_workflow_started_through_the_service_with_a_grace_runs_to_completion_and_reconciles_terminal(bool sqlite)
    {
        var model = new Model((item, _) => Text(item));
        var store = Open(sqlite);
        using var runtime = await Started(store, Real(model), Grace);
        try
        {
            var started = await runtime.StartRevisionAsync(WorkflowRevision.Create(ForEachBodySequenceProductionRunTests.Marked(), "author"), "input");
            var run = await Settled(store, started.Header.RunId);

            Assert.True(run.Status == "completed", $"{run.Status} {string.Join(" | ", run.Events.Select(e => $"{e.Kind}:{e.NodeId}:{e.ScopeId}"))}");
            Assert.Equal(["ab", "cd", "ef"], model.Items.Order(StringComparer.Ordinal));
            Assert.Equal(3, run.Events.Count(evt => evt.Kind == ExecutionEventKinds.SequenceCompleted));
            Assert.Equal(6, run.Events.Count(evt => evt.Kind == ExecutionEventKinds.SequenceOutputCompleted));
            Assert.Equal(ExecutionEventKinds.Completed, run.Events[^1].Kind);
            var reopened = Open(sqlite).Get(started.Header.RunId)!;
            Assert.Equal(run.Events.Length, reopened.Events.Length);
            for (var i = 0; i < run.Events.Length; i++)
                Assert.True(run.Events[i] == reopened.Events[i], $"#{i}: {run.Events[i]} <> {reopened.Events[i]}");
            var reconciliation = WorkflowRunReconciliation.Assess(reopened, null);
            Assert.Equal(RunRecoveryDisposition.Terminal, reconciliation.Disposition);
            Assert.Equal(0, reconciliation.TotalUnresolvedWork);
            Assert.False(reconciliation.HasIncompleteCorrelation);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task Every_service_start_path_runs_a_marked_workflow_with_a_grace()
    {
        var model = new Model((item, _) => Text(item));
        var store = Open(false);
        using var runtime = await Started(store, Real(model), Grace);
        try
        {
            var revision = WorkflowRevision.Create(ForEachBodySequenceProductionRunTests.Marked(), "author");
            var runs = new[]
            {
                await runtime.StartRunAsync(ForEachBodySequenceProductionRunTests.Marked(), "input"),
                await runtime.StartRunWithParametersAsync(ForEachBodySequenceProductionRunTests.Marked(), "input", null),
                await runtime.StartRevisionWithParametersAsync(revision, "input", null),
                await runtime.StartRevisionWithStartContextAsync(revision, "input", null, null)
            };
            foreach (var started in runs)
                Assert.Equal("completed", (await Settled(store, started.Header.RunId)).Status);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task The_service_run_has_the_same_event_shape_as_the_runner_level_run()
    {
        var runnerEvents = new ConcurrentQueue<ExecutionEvent>();
        var runnerModel = new Model((item, _) => Text(item));
        var revision = WorkflowRevision.Create(ForEachBodySequenceProductionRunTests.Marked(), "author");
        var sequence = 0;
        await new WorkflowRunner(null, Real(runnerModel)) { SequenceAbandonGrace = Grace }.ExecuteWithOutcomeAsync(
            Guid.NewGuid(), revision, "input", null, evt => { runnerEvents.Enqueue(evt); Interlocked.Increment(ref sequence); return ValueTask.CompletedTask; });

        var store = Open(false);
        using var runtime = await Started(store, Real(new Model((item, _) => Text(item))), Grace);
        try
        {
            var started = await runtime.StartRevisionAsync(revision, "input");
            var run = await Settled(store, started.Header.RunId);

            Assert.Equal(Shape(runnerEvents), Shape(run.Events));
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failing_pass_through_the_service_fails_the_run_and_reconciliation_reports_unresolved_work(bool sqlite)
    {
        var model = new Model((item, _) => item == "cd"
            ? Task.FromException<ChatResponse>(new InvalidOperationException("scripted provider failure")) : Text(item));
        var store = Open(sqlite);
        using var runtime = await Started(store, Real(model), Grace);
        try
        {
            var started = await runtime.StartRevisionAsync(WorkflowRevision.Create(ForEachBodySequenceProductionRunTests.Marked(), "author"), "input");
            var run = await Settled(store, started.Header.RunId);

            Assert.Equal("failed", run.Status);
            Assert.Equal(["ab", "cd"], model.Items.Order(StringComparer.Ordinal));
            Assert.DoesNotContain(run.Events, evt => evt.ScopeId == "each/3");
            var reconciliation = WorkflowRunReconciliation.Assess(Open(sqlite).Get(started.Header.RunId)!, null);
            Assert.Equal(RunRecoveryDisposition.UnresolvedWork, reconciliation.Disposition);
            Assert.False(reconciliation.CanResume);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_a_service_run_within_the_grace_is_an_ordinary_cancel(bool sqlite)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model(async (item, token) =>
        {
            if (item != "cd") return await Text(item);
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return await Text(item);
        });
        var store = Open(sqlite);
        using var runtime = await Started(store, Real(model), TimeSpan.FromSeconds(20));
        try
        {
            var snapshot = await runtime.StartRevisionAsync(WorkflowRevision.Create(ForEachBodySequenceProductionRunTests.Marked(), "author"), "input");
            await started.Task.WaitAsync(Wait);

            await runtime.CancelRunAsync(snapshot.Header.RunId);
            var run = await Settled(store, snapshot.Header.RunId);

            Assert.Equal("cancelled", run.Status);
            Assert.DoesNotContain(run.Events, evt => evt.Kind == ExecutionEventKinds.OutcomeUnknown);
            var reconciliation = WorkflowRunReconciliation.Assess(Open(sqlite).Get(snapshot.Header.RunId)!, null);
            Assert.Equal(RunRecoveryDisposition.UnresolvedWork, reconciliation.Disposition);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_token_ignoring_executor_is_abandoned_through_the_service_and_the_run_ends_outcome_unknown_with_unresolved_work(bool sqlite)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model(async (item, _) =>
        {
            if (item != "cd") return await Text(item);
            started.TrySetResult();
            await release.Task;
            return await Text(item);
        });
        var store = Open(sqlite);
        using var runtime = await Started(store, new TokenIgnoringAgents(Real(model)), Grace);
        try
        {
            var snapshot = await runtime.StartRevisionAsync(WorkflowRevision.Create(ForEachBodySequenceProductionRunTests.Marked(), "author"), "input");
            await started.Task.WaitAsync(Wait);

            await runtime.CancelRunAsync(snapshot.Header.RunId);
            var run = await Settled(store, snapshot.Header.RunId);

            Assert.Equal("outcome-unknown", run.Status);
            Assert.Equal(ExecutionEventKinds.OutcomeUnknown, run.Events[^1].Kind);
            Assert.Contains(run.Events, evt => evt.Kind == ExecutionEventKinds.SequenceOutputAbandoned);
            Assert.DoesNotContain(run.Events, evt => evt.ScopeId == "each/3");
            var reopened = Open(sqlite).Get(snapshot.Header.RunId)!;
            Assert.Equal("outcome-unknown", reopened.Status);
            var reconciliation = WorkflowRunReconciliation.Assess(reopened, null);
            Assert.Equal(RunRecoveryDisposition.UnresolvedWork, reconciliation.Disposition);
            Assert.False(reconciliation.CanResume);
            Assert.Contains(reconciliation.UnresolvedWork, work => work.State == UnresolvedWorkState.OutcomeUnknown);
        }
        finally
        {
            release.TrySetResult();
            await runtime.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Pause_step_and_breakpoints_are_refused_by_name_for_a_running_marked_run_and_the_run_still_completes()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model(async (item, _) =>
        {
            if (item == "cd") { started.TrySetResult(); await release.Task; }
            return await Text(item);
        });
        var store = Open(false);
        using var runtime = await Started(store, Real(model), Grace);
        try
        {
            var snapshot = await runtime.StartRevisionAsync(WorkflowRevision.Create(ForEachBodySequenceProductionRunTests.Marked(), "author"), "input");
            await started.Task.WaitAsync(Wait);

            var pause = await Assert.ThrowsAsync<WorkflowExecutionRefusedException>(() => runtime.PauseRunAsync(snapshot.Header.RunId));
            var step = await Assert.ThrowsAsync<WorkflowExecutionRefusedException>(() => runtime.StepRunAsync(snapshot.Header.RunId));
            var breakpoints = await Assert.ThrowsAsync<WorkflowExecutionRefusedException>(() => runtime.SetBreakpointsAsync(snapshot.Header.RunId, ["each"]));
            Assert.All(new[] { pause, step, breakpoints }, refusal => Assert.Equal("foreach.sequence.control", refusal.Issue.Code));
            Assert.DoesNotContain(store.Get(snapshot.Header.RunId)!.Events, evt => evt.Kind is ExecutionEventKinds.PauseRequested or ExecutionEventKinds.Paused);

            release.SetResult();
            Assert.Equal("completed", (await Settled(store, snapshot.Header.RunId)).Status);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task An_unmarked_workflow_still_starts_paused_and_pauses_through_the_service()
    {
        // The control refusal keys on the marker only: every other workflow keeps its pause behaviour.
        var store = Open(false);
        using var runtime = await Started(store, Real(new Model((item, _) => Text(item))), Grace);
        try
        {
            var snapshot = await runtime.StartPausedRunAsync(WorkflowTemplates.Create("uppercase"), "input");
            await runtime.ResumeRunAsync(snapshot.Header.RunId);
            Assert.Equal("completed", (await Settled(store, snapshot.Header.RunId)).Status);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }
}
