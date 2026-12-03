using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0070, public For Each gate increment D: Break, failure, cancellation, pause/resume and unknown-outcome races of
/// the typed For Each through the production local host, persisted in BOTH the file journal and SQLite and reopened by a
/// fresh store instance. Every test is a labelled characterization of verified behavior unless it says otherwise.
/// Scenario 8 of the plan (Break in a Fork branch) is not reachable here: the validator rejects a Fork in a workflow with
/// two loops and the single-loop Fork Break is covered by <c>ForEachBreakDrainTests</c>.
/// </summary>
public sealed class ForEachFailureRaceMatrixTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-foreach-matrix-" + Guid.NewGuid());
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    public static TheoryData<string> Stores => new() { "file", "sqlite" };

    /// <summary>Each store repeated, to exercise the race-sensitive tests more than once per run.</summary>
    public static TheoryData<string, int> RepeatedStores()
    {
        var data = new TheoryData<string, int>();
        foreach (var store in new[] { "file", "sqlite" })
            for (var attempt = 1; attempt <= 5; attempt++) data.Add(store, attempt);
        return data;
    }

    private IWorkflowRunStore OpenStore(string kind) => kind == "sqlite"
        ? new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3"))
        : new FileRunJournal(Path.Combine(directory, "runs"));

    /// <summary>Scripted agent: records "node:input" calls; blocked keys wait for Release or for the run token.</summary>
    private sealed class ScriptedAgent : IAgentNodeExecutor
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> started = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> released = new();
        public ConcurrentQueue<string> Calls { get; } = new();
        public HashSet<string> Blocked { get; } = [];
        public HashSet<string> Failing { get; } = [];

        private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started(string key) => started.GetOrAdd(key, _ => Signal()).Task.WaitAsync(Patience);
        public void Release(string key) => released.GetOrAdd(key, _ => Signal()).TrySetResult();

        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([]);

        public async Task<string> ExecuteAsync(NodeInvocationContext invocation, string input, CancellationToken cancellationToken = default)
        {
            var key = $"{invocation.NodeId}:{input}";
            Calls.Enqueue(key);
            if (Failing.Contains(key)) throw new InvalidOperationException("scripted body failure " + key);
            if (Blocked.Contains(key))
            {
                started.GetOrAdd(key, _ => Signal()).TrySetResult();
                await released.GetOrAdd(key, _ => Signal()).Task.WaitAsync(cancellationToken);
            }
            return input;
        }
    }

    private static ConnectionDefinition Edge(string from, string fromPort, string to, string toPort, string kind) =>
        new(new(from, fromPort), new(to, toPort), kind);

    /// <summary>input → For Each over [a,b,c] → body → (Break on "b" | agent) → feedback; completed → [after agent →] output.</summary>
    private static WorkflowDefinition Workflow(bool withBreak = false, bool withAfter = false, bool mcpBody = false)
    {
        var nodes = new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"a\",\"b\",\"c\"]") },
            ["each"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String },
            ["body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["agent"] = mcpBody
                ? new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest("test.matrix", new string('a', 64)))
                {
                    McpArgumentsJson = "{\"value\":\"\"}",
                    McpInputPorts = [new McpInputPortDefinition("arg.value", "value", WorkflowDataTypes.String, true)]
                }
                : new(NodeTypes.Agent, "1.0.0", Agent: new("controlled-test", null, "Process input", [])),
            ["done"] = new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("done") },
            ["output"] = new(NodeTypes.Output, "1.0.0")
        };
        var data = new Dictionary<string, ConnectionDefinition>
        {
            ["items-each"] = Edge("items", "out", "each", "array", "data"),
            ["item-agent"] = Edge("each", "item", "agent", mcpBody ? "arg.value" : "in", "data"),
            ["result"] = withAfter ? Edge("after", "out", "output", "in", "data") : Edge("done", "out", "output", "in", "data")
        };
        var execution = new Dictionary<string, ConnectionDefinition>
        {
            ["start"] = Edge("input", "then", "each", "execute", "execution"),
            ["body-start"] = Edge("each", "body", "body", "execute", "execution"),
            ["return"] = Edge("agent", mcpBody ? "then" : "out", "each", "feedback", "execution"),
            ["complete"] = Edge("each", "completed", withAfter ? "after" : "output", "execute", "execution")
        };
        if (withAfter)
        {
            nodes["after"] = new(NodeTypes.Agent, "1.0.0", Agent: new("controlled-test", null, "After", []));
            data["done-after"] = Edge("done", "out", "after", "in", "data");
            execution["after-output"] = Edge("after", "out", "output", "execute", "execution");
        }
        if (withBreak)
        {
            nodes["cond"] = new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", "b") };
            nodes["break"] = new(NodeTypes.Break, "1.0.0");
            data["item-cond"] = Edge("each", "item", "cond", "in", "data");
            execution["body-cond"] = Edge("body", "then", "cond", "execute", "execution");
            execution["cond-break"] = Edge("cond", "true", "break", "execute", "execution");
            execution["cond-agent"] = Edge("cond", "false", "agent", "execute", "execution");
        }
        else execution["process"] = Edge("body", "then", "agent", "execute", "execution");
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "for-each-matrix", "input",
            nodes.ToImmutableSortedDictionary(), data.ToImmutableSortedDictionary())
        { ExecutionConnections = execution.ToImmutableSortedDictionary() };
        WorkflowValidator.ThrowIfInvalid(definition);
        return definition;
    }

    /// <summary>Outer For Each over [x,y]; each pass runs an inner For Each over [1,2] that breaks at "2".</summary>
    private static WorkflowDefinition NestedBreakWorkflow()
    {
        var nodes = new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["outer-items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"x\",\"y\"]") },
            ["inner-items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"1\",\"2\"]") },
            ["outer"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String },
            ["inner"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String },
            ["outer-body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["inner-body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["cond"] = new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", "2") },
            ["break"] = new(NodeTypes.Break, "1.0.0"),
            ["agent"] = new(NodeTypes.Agent, "1.0.0", Agent: new("controlled-test", null, "Process input", [])),
            ["done"] = new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("done") },
            ["output"] = new(NodeTypes.Output, "1.0.0")
        };
        var data = new Dictionary<string, ConnectionDefinition>
        {
            ["outer-array"] = Edge("outer-items", "out", "outer", "array", "data"),
            ["inner-array"] = Edge("inner-items", "out", "inner", "array", "data"),
            ["inner-cond"] = Edge("inner", "item", "cond", "in", "data"),
            ["inner-agent"] = Edge("inner", "item", "agent", "in", "data"),
            ["result"] = Edge("done", "out", "output", "in", "data")
        };
        var execution = new Dictionary<string, ConnectionDefinition>
        {
            ["start"] = Edge("input", "then", "outer", "execute", "execution"),
            ["outer-start"] = Edge("outer", "body", "outer-body", "execute", "execution"),
            ["enter-inner"] = Edge("outer-body", "then", "inner", "execute", "execution"),
            ["inner-start"] = Edge("inner", "body", "inner-body", "execute", "execution"),
            ["body-cond"] = Edge("inner-body", "then", "cond", "execute", "execution"),
            ["cond-break"] = Edge("cond", "true", "break", "execute", "execution"),
            ["cond-agent"] = Edge("cond", "false", "agent", "execute", "execution"),
            ["inner-return"] = Edge("agent", "out", "inner", "feedback", "execution"),
            ["outer-return"] = Edge("inner", "completed", "outer", "feedback", "execution"),
            ["complete"] = Edge("outer", "completed", "output", "execute", "execution")
        };
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "for-each-matrix-nested", "input",
            nodes.ToImmutableSortedDictionary(), data.ToImmutableSortedDictionary())
        { ExecutionConnections = execution.ToImmutableSortedDictionary() };
        WorkflowValidator.ThrowIfInvalid(definition);
        return definition;
    }

    /// <summary>MCP fixture: "b" records request/authorization then a post-dispatch timeout (outcome unknown); other values echo.</summary>
    private sealed class UnknownOutcomeBroker : INodeToolBroker
    {
        public ConcurrentQueue<string> Dispatched { get; } = new();
        public Task<IReadOnlyList<ToolBindingDescriptor>> ListBindingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
        public INodeToolScope OpenScope(NodeInvocationContext invocation) => new Scope(this, invocation);

        private sealed class Scope(UnknownOutcomeBroker owner, NodeInvocationContext invocation) : INodeToolScope
        {
            public Task<IReadOnlyList<ToolBindingDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
            public Task<string> InvokeAsync(string bindingId, string input, CancellationToken cancellationToken = default) =>
                Task.FromException<string>(new NotSupportedException("Typed JSON arguments only."));

            public async Task<string> InvokeJsonAsync(string bindingId, JsonElement arguments, CancellationToken cancellationToken = default)
            {
                var value = arguments.GetProperty("value").GetString()!;
                owner.Dispatched.Enqueue(value);
                var toolCallId = Guid.NewGuid();
                await invocation.RecordEventAsync(ExecutionEventKinds.ToolRequested, JsonSerializer.Serialize(new { toolCallId, bindingId }));
                await invocation.RecordEventAsync(ExecutionEventKinds.ToolAuthorized, JsonSerializer.Serialize(new { toolCallId, bindingId, input = arguments }));
                if (value != "b")
                {
                    await invocation.RecordEventAsync(ExecutionEventKinds.ToolCompleted, JsonSerializer.Serialize(new { toolCallId, bindingId }));
                    return value;
                }
                const string reason = "The tool timed out after dispatch; its outcome may be unknown.";
                await invocation.RecordEventAsync(ExecutionEventKinds.ToolUncertain, JsonSerializer.Serialize(new
                {
                    toolCallId, bindingId, failureCode = "tool.outcome_unknown",
                    disposition = ToolInvocationFailureDisposition.OutcomeUnknown.ToString(), reason
                }));
                throw new ToolInvocationException(reason, ToolInvocationFailureDisposition.OutcomeUnknown);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private async Task<(LocalWorkflowRuntime Runtime, IWorkflowRunStore Store)> StartHostAsync(string kind, ScriptedAgent? agent, INodeToolBroker? tools = null)
    {
        var store = OpenStore(kind);
        var runtime = new LocalWorkflowRuntime(store, NullLogger<LocalWorkflowRuntime>.Instance, tools, agent);
        await runtime.StartAsync(CancellationToken.None);
        return (runtime, store);
    }

    private static async Task<RunSnapshot> WaitFor(LocalWorkflowRuntime runtime, Guid id, Func<RunSnapshot, bool> condition)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (true)
        {
            var snapshot = (await runtime.GetRunAsync(id))!;
            if (condition(snapshot)) return snapshot;
            await Task.Delay(5, timeout.Token);
        }
    }

    private static IEnumerable<string?> AgentScopes(RunSnapshot run) =>
        run.Events.Where(e => e.Kind == ExecutionEventKinds.NodeStarted && e.NodeId == "agent").Select(e => e.ScopeId);

    /// <summary>Reopens with a fresh store instance: identical status and identical, gapless events.</summary>
    private RunSnapshot AssertReopenedIdentical(string kind, RunSnapshot live)
    {
        var reopened = OpenStore(kind).Get(live.Header.RunId)!;
        Assert.Equal(live.Status, reopened.Status);
        Assert.Equal(live.Events.ToArray(), reopened.Events.ToArray());
        Assert.Equal(Enumerable.Range(1, reopened.Events.Length).Select(i => (long)i), reopened.Events.Select(e => e.Sequence));
        return reopened;
    }

    private async Task<RunReconciliation> ReconcileAsync(string kind, Guid id) =>
        (await JournalRunObserver.FromStore(OpenStore(kind)).GetReconciliationAsync(id))!;

    private async Task AssertSettledTerminalAsync(string kind, RunSnapshot run)
    {
        var report = await ReconcileAsync(kind, run.Header.RunId);
        Assert.Equal(RunRecoveryDisposition.Terminal, report.Disposition);
        Assert.Equal(0, report.TotalUnresolvedWork);
        Assert.Empty(report.UnresolvedWork);
        Assert.False(report.HasIncompleteCorrelation);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Break_at_item_k_stops_remaining_items_completes_and_reopens_identically(string kind)
    {
        var agent = new ScriptedAgent();
        var (runtime, _) = await StartHostAsync(kind, agent);
        try
        {
            var run = await runtime.StartRunAsync(Workflow(withBreak: true), "start");
            var final = await WaitFor(runtime, run.Header.RunId, r => r.IsTerminal);

            Assert.Equal("completed", final.Status);
            Assert.Equal(["agent:a"], agent.Calls); // "c" never started, "b" broke before its agent.
            var stopped = Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.LoopStopped);
            Assert.Equal("{\"reason\":\"break\",\"iterations\":2}", stopped.Data);
            Assert.Equal(["each/1"], AgentScopes(final));
            Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.NodeCompleted && e.NodeId == "output");
            Assert.Equal(Enumerable.Range(1, final.Events.Length).Select(i => (long)i), final.Events.Select(e => e.Sequence));
            AssertReopenedIdentical(kind, final);
            await AssertSettledTerminalAsync(kind, final);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task A_failing_item_fails_the_run_never_starts_later_items_and_reopens_identically(string kind)
    {
        var agent = new ScriptedAgent { Failing = { "agent:b" } };
        var (runtime, _) = await StartHostAsync(kind, agent);
        try
        {
            var run = await runtime.StartRunAsync(Workflow(), "start");
            var final = await WaitFor(runtime, run.Header.RunId, r => r.IsTerminal);

            Assert.Equal("failed", final.Status);
            Assert.Equal(["agent:a", "agent:b"], agent.Calls);
            var failed = Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.NodeFailed);
            Assert.Equal(("agent", "each/2"), (failed.NodeId, failed.ScopeId));
            Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.Failed && e.NodeId is null);
            Assert.DoesNotContain(final.Events, e => e.Kind is ExecutionEventKinds.LoopStopped or ExecutionEventKinds.Completed);
            Assert.DoesNotContain(final.Events, e => e.ScopeId == "each/3");
            Assert.DoesNotContain(final.Events, e => e.Kind == ExecutionEventKinds.NodeStarted && e.NodeId == "output");
            AssertReopenedIdentical(kind, final);
            await AssertSettledTerminalAsync(kind, final);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory, MemberData(nameof(RepeatedStores))]
    public async Task Host_cancel_while_an_item_body_runs_cancels_it_and_never_starts_the_next_item(string kind, int attempt)
    {
        _ = attempt;
        var agent = new ScriptedAgent { Blocked = { "agent:b" } };
        var (runtime, _) = await StartHostAsync(kind, agent);
        try
        {
            var run = await runtime.StartRunAsync(Workflow(), "start");
            await agent.Started("agent:b");

            await runtime.CancelRunAsync(run.Header.RunId);
            var final = await WaitFor(runtime, run.Header.RunId, r => r.IsTerminal);

            Assert.Equal("cancelled", final.Status);
            Assert.Equal(["agent:a", "agent:b"], agent.Calls);
            var cancelled = Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.NodeCancelled);
            Assert.Equal(("agent", "each/2"), (cancelled.NodeId, cancelled.ScopeId));
            Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.Cancelled && e.NodeId is null);
            Assert.DoesNotContain(final.Events, e => e.Kind is ExecutionEventKinds.LoopStopped or ExecutionEventKinds.Completed);
            Assert.DoesNotContain(final.Events, e => e.ScopeId == "each/3");
            AssertReopenedIdentical(kind, final);
            await AssertSettledTerminalAsync(kind, final);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory, MemberData(nameof(RepeatedStores))]
    public async Task Stop_after_a_pause_request_during_an_item_cancels_without_acknowledging_the_pause(string kind, int attempt)
    {
        _ = attempt;
        var agent = new ScriptedAgent { Blocked = { "agent:b" } };
        var (runtime, _) = await StartHostAsync(kind, agent);
        try
        {
            var run = await runtime.StartRunAsync(Workflow(), "start");
            await agent.Started("agent:b");
            await runtime.PauseRunAsync(run.Header.RunId);
            Assert.DoesNotContain((await runtime.GetRunAsync(run.Header.RunId))!.Events, e => e.Kind == ExecutionEventKinds.Paused);

            await runtime.CancelRunAsync(run.Header.RunId);
            var final = await WaitFor(runtime, run.Header.RunId, r => r.IsTerminal);

            Assert.Equal("cancelled", final.Status);
            Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.PauseRequested);
            Assert.DoesNotContain(final.Events, e => e.Kind == ExecutionEventKinds.Paused);
            Assert.Equal(["agent:a", "agent:b"], agent.Calls);
            AssertReopenedIdentical(kind, final);
            await AssertSettledTerminalAsync(kind, final);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory, MemberData(nameof(RepeatedStores))]
    public async Task Cancel_while_paused_at_an_item_boundary_ends_the_run_without_starting_the_next_item(string kind, int attempt)
    {
        _ = attempt;
        var agent = new ScriptedAgent { Blocked = { "agent:b" } };
        var (runtime, _) = await StartHostAsync(kind, agent);
        try
        {
            var run = await runtime.StartRunAsync(Workflow(), "start");
            await agent.Started("agent:b");
            await runtime.PauseRunAsync(run.Header.RunId);
            agent.Release("agent:b");
            await WaitFor(runtime, run.Header.RunId, r => r.Status == "paused");

            await runtime.CancelRunAsync(run.Header.RunId);
            var final = await WaitFor(runtime, run.Header.RunId, r => r.IsTerminal);

            Assert.Equal("cancelled", final.Status);
            Assert.Equal(["agent:a", "agent:b"], agent.Calls);
            Assert.Equal(["each/1", "each/2"], AgentScopes(final));
            AssertReopenedIdentical(kind, final);
            await AssertSettledTerminalAsync(kind, final);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory, MemberData(nameof(RepeatedStores))]
    public async Task Pause_during_an_item_body_is_acknowledged_at_the_item_boundary_and_resume_continues_with_the_next_item(string kind, int attempt)
    {
        _ = attempt;
        var agent = new ScriptedAgent { Blocked = { "agent:b" } };
        var (runtime, _) = await StartHostAsync(kind, agent);
        try
        {
            var run = await runtime.StartRunAsync(Workflow(), "start");
            var id = run.Header.RunId;
            await agent.Started("agent:b");
            await runtime.PauseRunAsync(id);
            Assert.DoesNotContain((await runtime.GetRunAsync(id))!.Events, e => e.Kind == ExecutionEventKinds.Paused);

            agent.Release("agent:b");
            var paused = await WaitFor(runtime, id, r => r.Status == "paused");

            // The running body finishes; the pause is acknowledged at the iterator's feedback boundary, before item c.
            var boundary = Assert.Single(paused.Events, e => e.Kind == ExecutionEventKinds.Paused);
            Assert.Equal("each", boundary.NodeId);
            Assert.Equal(["agent:a", "agent:b"], agent.Calls);
            Assert.Contains(paused.Events, e => e.Kind == ExecutionEventKinds.NodeCompleted && e.NodeId == "agent" && e.ScopeId == "each/2");

            await runtime.ResumeRunAsync(id);
            var final = await WaitFor(runtime, id, r => r.IsTerminal);

            Assert.Equal("completed", final.Status);
            Assert.Equal(["agent:a", "agent:b", "agent:c"], agent.Calls); // no duplicate, no skipped item
            Assert.Equal(["each/1", "each/2", "each/3"], AgentScopes(final));
            Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.PauseRequested);
            Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.Resumed);
            Assert.Contains("array-exhausted", Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.LoopStopped).Data);
            AssertReopenedIdentical(kind, final);
            await AssertSettledTerminalAsync(kind, final);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory, MemberData(nameof(RepeatedStores))]
    public async Task Pause_during_the_last_item_is_acknowledged_after_it_and_resume_takes_the_completed_path_once(string kind, int attempt)
    {
        _ = attempt;
        var agent = new ScriptedAgent { Blocked = { "agent:c" } };
        var (runtime, _) = await StartHostAsync(kind, agent);
        try
        {
            var run = await runtime.StartRunAsync(Workflow(), "start");
            var id = run.Header.RunId;
            await agent.Started("agent:c");
            await runtime.PauseRunAsync(id);
            agent.Release("agent:c");
            var paused = await WaitFor(runtime, id, r => r.Status == "paused");

            var boundary = Assert.Single(paused.Events, e => e.Kind == ExecutionEventKinds.Paused);
            Assert.Equal("each", boundary.NodeId);
            Assert.DoesNotContain(paused.Events, e => e.Kind == ExecutionEventKinds.LoopStopped);
            Assert.DoesNotContain(paused.Events, e => e.Kind == ExecutionEventKinds.NodeStarted && e.NodeId == "output");

            await runtime.ResumeRunAsync(id);
            var final = await WaitFor(runtime, id, r => r.IsTerminal);

            Assert.Equal("completed", final.Status);
            Assert.Equal(["agent:a", "agent:b", "agent:c"], agent.Calls);
            Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.LoopStopped);
            Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.NodeCompleted && e.NodeId == "output");
            AssertReopenedIdentical(kind, final);
            await AssertSettledTerminalAsync(kind, final);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory, MemberData(nameof(RepeatedStores))]
    public async Task Pause_during_the_completed_path_after_the_loop_is_acknowledged_at_the_next_boundary_and_resumes_once(string kind, int attempt)
    {
        _ = attempt;
        var agent = new ScriptedAgent { Blocked = { "after:done" } };
        var (runtime, _) = await StartHostAsync(kind, agent);
        try
        {
            var run = await runtime.StartRunAsync(Workflow(withAfter: true), "start");
            var id = run.Header.RunId;
            await agent.Started("after:done");
            await runtime.PauseRunAsync(id);
            agent.Release("after:done");
            var paused = await WaitFor(runtime, id, r => r.Status == "paused");

            Assert.Single(paused.Events, e => e.Kind == ExecutionEventKinds.LoopStopped);
            Assert.Equal("output", Assert.Single(paused.Events, e => e.Kind == ExecutionEventKinds.Paused).NodeId);
            Assert.DoesNotContain(paused.Events, e => e.Kind == ExecutionEventKinds.NodeStarted && e.NodeId == "output");

            await runtime.ResumeRunAsync(id);
            var final = await WaitFor(runtime, id, r => r.IsTerminal);

            Assert.Equal("completed", final.Status);
            Assert.Equal(["agent:a", "agent:b", "agent:c", "after:done"], agent.Calls);
            Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.LoopStopped);
            Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.NodeCompleted && e.NodeId == "output");
            AssertReopenedIdentical(kind, final);
            await AssertSettledTerminalAsync(kind, final);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory, MemberData(nameof(RepeatedStores))]
    public async Task Pause_during_an_item_before_a_Break_resumes_and_still_breaks_at_the_same_item(string kind, int attempt)
    {
        _ = attempt;
        var agent = new ScriptedAgent { Blocked = { "agent:a" } };
        var (runtime, _) = await StartHostAsync(kind, agent);
        try
        {
            var run = await runtime.StartRunAsync(Workflow(withBreak: true), "start");
            var id = run.Header.RunId;
            await agent.Started("agent:a");
            await runtime.PauseRunAsync(id);
            agent.Release("agent:a");
            var paused = await WaitFor(runtime, id, r => r.Status == "paused");
            Assert.DoesNotContain(paused.Events, e => e.Kind == ExecutionEventKinds.LoopStopped);

            await runtime.ResumeRunAsync(id);
            var final = await WaitFor(runtime, id, r => r.IsTerminal);

            Assert.Equal("completed", final.Status);
            Assert.Equal(["agent:a"], agent.Calls);
            Assert.Equal("{\"reason\":\"break\",\"iterations\":2}", Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.LoopStopped).Data);
            AssertReopenedIdentical(kind, final);
            await AssertSettledTerminalAsync(kind, final);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task An_mcp_post_dispatch_timeout_in_a_body_fails_the_run_but_keeps_the_unknown_item_identifiable_by_scope(string kind)
    {
        var broker = new UnknownOutcomeBroker();
        var (runtime, _) = await StartHostAsync(kind, null, broker);
        try
        {
            var run = await runtime.StartRunAsync(Workflow(mcpBody: true), "start");
            var final = await WaitFor(runtime, run.Header.RunId, r => r.IsTerminal);

            // Characterization: only the Sequence route (and private proof entries) opt into the run-level
            // `run.outcome-unknown` terminal. The ordinary dispatcher that runs a For Each reports "failed"; the
            // uncertainty survives as correlated tool evidence and in the reconciliation report below.
            Assert.Equal("failed", final.Status);
            Assert.DoesNotContain(final.Events, e => e.Kind == ExecutionEventKinds.OutcomeUnknown);
            Assert.Equal(["a", "b"], broker.Dispatched); // item c is never dispatched after an unknown outcome
            var uncertain = Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.ToolUncertain);
            Assert.Equal(("agent", "each/2"), (uncertain.NodeId, uncertain.ScopeId));
            Assert.Single(final.Events, e => e.Kind == ExecutionEventKinds.Failed && e.NodeId is null);
            Assert.DoesNotContain(final.Events, e => e.Kind is ExecutionEventKinds.Completed or ExecutionEventKinds.LoopStopped);
            Assert.DoesNotContain(final.Events, e => e.ScopeId == "each/3");
            AssertReopenedIdentical(kind, final);

            var report = await ReconcileAsync(kind, final.Header.RunId);
            Assert.Equal(RunRecoveryDisposition.UnresolvedWork, report.Disposition);
            Assert.False(report.CanResume);
            var unresolved = Assert.Single(report.UnresolvedWork, w => w.Kind == UnresolvedWorkKind.Tool);
            Assert.Equal(UnresolvedWorkState.OutcomeUnknown, unresolved.State);
            Assert.Equal("agent", unresolved.NodeId);
            Assert.Equal(uncertain.InvocationId, unresolved.InvocationId);
            Assert.Equal("each/2", final.Events.First(e => e.InvocationId == unresolved.InvocationId && e.ScopeId is not null).ScopeId);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task A_break_in_the_inner_for_each_only_persists_and_reopens_with_the_outer_loop_intact(string kind)
    {
        var agent = new ScriptedAgent();
        var (runtime, _) = await StartHostAsync(kind, agent);
        try
        {
            var run = await runtime.StartRunAsync(NestedBreakWorkflow(), "start");
            var final = await WaitFor(runtime, run.Header.RunId, r => r.IsTerminal);

            Assert.Equal("completed", final.Status);
            Assert.Equal(["agent:1", "agent:1"], agent.Calls);
            var stops = final.Events.Where(e => e.Kind == ExecutionEventKinds.LoopStopped).ToArray();
            Assert.Equal(2, stops.Count(e => e.NodeId == "inner" && e.Data!.Contains("\"reason\":\"break\"", StringComparison.Ordinal)));
            Assert.Contains("array-exhausted", Assert.Single(stops, e => e.NodeId == "outer").Data);
            Assert.Equal(["outer/1/inner/1", "outer/2/inner/1"], AgentScopes(final).Select(s => s!.Replace("each/", "")));
            AssertReopenedIdentical(kind, final);
            await AssertSettledTerminalAsync(kind, final);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
