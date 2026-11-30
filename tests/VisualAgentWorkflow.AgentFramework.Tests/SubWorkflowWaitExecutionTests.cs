using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0081, "Sub-workflow Wait (2026-11-30)": a <c>core.wait</c> inside a pinned child of a WorkflowCall runs through the
/// production runner, the child runner, and <see cref="ControlledRun"/>. Every duration is driven by
/// <see cref="ManualTimeProvider"/>; the tests await recorded journal events and never sleep for a wait.
/// </summary>
public sealed class SubWorkflowWaitExecutionTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-subwait-" + Guid.NewGuid());
    private readonly ManualTimeProvider clock = new(Start);

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) => new(new(from, fromPin), new(to, toPin), "execution");

    private static NodeDefinition Wait(long milliseconds) => new(NodeTypes.Wait, "1.0.0") { Wait = new(milliseconds) };

    /// <summary>input -> wait -> output; the text reaches the output by a data edge.</summary>
    private static WorkflowDefinition WaitChild(long milliseconds, string id = "child-wait") => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, id, "input",
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["wait"] = Wait(milliseconds),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        }.ToImmutableSortedDictionary(),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("value", new(new("input", "out"), new("output", "in"), "data")))
    {
        ExecutionConnections = new Dictionary<string, ConnectionDefinition>
        {
            ["a"] = Exec("input", "then", "wait", "execute"),
            ["b"] = Exec("wait", "then", "output", "execute")
        }.ToImmutableSortedDictionary()
    };

    /// <summary>input -> loop; body -> wait -> set -> get -> feedback; done -> output, so the child waits once per iteration.</summary>
    private static WorkflowDefinition LoopingWaitChild(long milliseconds, int iterations) => new(WorkflowSchemaVersions.CurrentAuthoringSchema, "child-loop", "input",
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["loop"] = new(NodeTypes.Loop, "1.0.0") { Loop = new(new("contains", "continue"), iterations) },
            ["body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["wait"] = Wait(milliseconds),
            ["set"] = new(NodeTypes.VariableSet, "1.0.0") { VariableId = "message", InputDataType = WorkflowDataTypes.String },
            ["get"] = new(NodeTypes.VariableGet, "1.0.0") { VariableId = "message", OutputDataType = WorkflowDataTypes.String },
            ["output"] = new(NodeTypes.Output, "1.0.0") { OutputDataType = WorkflowDataTypes.String }
        }.ToImmutableSortedDictionary(),
        new Dictionary<string, ConnectionDefinition>
        {
            ["set-value"] = new(new("input", "out"), new("set", "value"), "data"),
            ["output-value"] = new(new("get", "out"), new("output", "in"), "data")
        }.ToImmutableSortedDictionary())
    {
        Variables = ImmutableSortedDictionary<string, WorkflowVariableDefinition>.Empty.Add("message", new("Message", "default")),
        ExecutionConnections = new Dictionary<string, ConnectionDefinition>
        {
            ["input-loop"] = Exec("input", "then", "loop", "execute"),
            ["loop-body"] = Exec("loop", "body", "body", "execute"),
            ["body-wait"] = Exec("body", "then", "wait", "execute"),
            ["wait-set"] = Exec("wait", "then", "set", "execute"),
            ["set-get"] = Exec("set", "then", "get", "execute"),
            ["get-loop"] = Exec("get", "then", "loop", "feedback"),
            ["loop-output"] = Exec("loop", "done", "output", "execute")
        }.ToImmutableSortedDictionary()
    };

    private static NodeDefinition Call(WorkflowDefinition child)
    {
        var revision = WorkflowRevision.Create(child, "test");
        return new(NodeTypes.WorkflowCall, "1.0.0")
        {
            WorkflowCall = new(child.WorkflowId, revision.RevisionId, 1, revision.ContentHash, revision.Definition)
        };
    }

    /// <summary>input -> call -> output, the call on the main path.</summary>
    private static WorkflowDefinition ParentCalling(WorkflowDefinition child, string id = "parent") => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, id, "input",
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["call"] = Call(child),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        }.ToImmutableSortedDictionary(),
        new Dictionary<string, ConnectionDefinition>
        {
            ["in"] = new(new("input", "out"), new("call", "in"), "data"),
            ["out"] = new(new("call", "out"), new("output", "in"), "data")
        }.ToImmutableSortedDictionary())
    {
        ExecutionConnections = new Dictionary<string, ConnectionDefinition>
        {
            ["a"] = Exec("input", "then", "call", "execute"),
            ["b"] = Exec("call", "out", "output", "execute")
        }.ToImmutableSortedDictionary()
    };

    private static readonly WorkflowDefinition PlainWorkflow = WorkflowTemplates.Create("uppercase");

    // ---- harness ---------------------------------------------------------------------------------------------------

    private sealed class SignalingStore(IWorkflowRunStore inner) : IWorkflowRunStore
    {
        private readonly object gate = new();
        private readonly List<(Guid RunId, Func<RunSnapshot, bool> Condition, TaskCompletionSource<RunSnapshot> Signal)> waiters = [];

        public RunSnapshot Create(WorkflowRevision revision, string input) => inner.Create(revision, input);
        public RunSnapshot? Get(Guid runId) => inner.Get(runId);
        public IReadOnlyList<RunSnapshot> List() => inner.List();

        public RunSnapshot Append(Guid runId, long expectedSequence, IReadOnlyList<ExecutionEvent> events)
        {
            var snapshot = inner.Append(runId, expectedSequence, events);
            lock (gate)
                foreach (var waiter in waiters.Where(waiter => waiter.RunId == runId && waiter.Condition(snapshot)).ToArray())
                {
                    waiters.Remove(waiter);
                    waiter.Signal.TrySetResult(snapshot);
                }
            return snapshot;
        }

        public Task<RunSnapshot> WhenAsync(Guid runId, Func<RunSnapshot, bool> condition)
        {
            var signal = new TaskCompletionSource<RunSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (inner.Get(runId) is { } current && condition(current)) return Task.FromResult(current);
                waiters.Add((runId, condition, signal));
            }
            return signal.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private SignalingStore? store;
    private SignalingStore Store => store ??= new(new FileRunJournal(directory));

    private static readonly WorkflowWaitOptions Generous = new(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 2);

    private LocalWorkflowRuntime Runtime(WorkflowWaitOptions? options = null) =>
        new(Store, NullLogger<LocalWorkflowRuntime>.Instance, null, null, null, null, options ?? Generous, clock);

    private Task<RunSnapshot> When(Guid runId, Func<RunSnapshot, bool> condition) => Store.WhenAsync(runId, condition);

    private static int Count(RunSnapshot run, string kind) => run.Events.Count(evt => evt.Kind == kind);

    private Task<RunSnapshot> Requested(Guid runId, int count = 1) => When(runId, run => Count(run, ExecutionEventKinds.WaitRequested) >= count);

    private static JsonElement Payload(ExecutionEvent evt) => JsonDocument.Parse(evt.Data!).RootElement;

    private static ExecutionEvent ChildNodeStarted(RunSnapshot run, string scope, string node) =>
        run.Events.Single(evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.NodeId == node && evt.ScopeId == scope);

    // ---- run: elapse -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_parent_calling_a_child_that_waits_releases_the_slot_waits_and_completes_with_attributable_evidence()
    {
        using var runtime = Runtime();
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var run = await runtime.StartRunAsync(ParentCalling(WaitChild(60_000)), "abc");
            var waiting = await Requested(run.Header.RunId);

            // The waiting run released the shared execution slot, so an ordinary run finishes meanwhile.
            var other = await runtime.StartRunAsync(PlainWorkflow, "other");
            Assert.Equal("completed", (await When(other.Header.RunId, snapshot => snapshot.IsTerminal)).Status);

            var requested = Assert.Single(waiting.Events, evt => evt.Kind == ExecutionEventKinds.WaitRequested);
            Assert.Equal("wait", requested.NodeId);
            Assert.Equal("call", requested.ScopeId);
            var childWait = ChildNodeStarted(waiting, "call", "wait");
            Assert.Equal(childWait.InvocationId, requested.InvocationId);
            var callStarted = waiting.Events.Single(evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.NodeId == "call" && evt.ScopeId is null);
            Assert.Equal(callStarted.InvocationId, Payload(requested).GetProperty("callInvocationId").GetGuid());

            clock.Advance(TimeSpan.FromMinutes(1));
            var finished = await When(run.Header.RunId, snapshot => snapshot.IsTerminal);

            Assert.Equal("completed", finished.Status);
            Assert.Equal("abc", finished.Events[^1].Data);
            var elapsed = Assert.Single(finished.Events, evt => evt.Kind == ExecutionEventKinds.WaitElapsed);
            Assert.Equal("call", elapsed.ScopeId);
            Assert.Equal(requested.InvocationId, elapsed.InvocationId);
            Assert.Equal(Payload(requested).GetProperty("waitId").GetGuid(), Payload(elapsed).GetProperty("waitId").GetGuid());
            Assert.Equal(callStarted.InvocationId, Payload(elapsed).GetProperty("callInvocationId").GetGuid());
            Assert.Empty(WorkflowWorkEvidence.Read(finished).UnresolvedWork);
            Assert.False(WorkflowWorkEvidence.Read(finished).HasIncompleteCorrelation);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task A_wait_in_a_child_loop_records_the_nested_scope_and_the_child_iteration()
    {
        using var runtime = Runtime();
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var run = await runtime.StartRunAsync(ParentCalling(LoopingWaitChild(60_000, 2)), "continue");
            for (var iteration = 1; iteration <= 2; iteration++)
            {
                await Requested(run.Header.RunId, iteration);
                clock.Advance(TimeSpan.FromMinutes(1));
            }
            var finished = await When(run.Header.RunId, snapshot => snapshot.IsTerminal);

            Assert.Equal("completed", finished.Status);
            var requests = finished.Events.Where(evt => evt.Kind == ExecutionEventKinds.WaitRequested).ToArray();
            Assert.Equal(["call/loop/1", "call/loop/2"], requests.Select(evt => evt.ScopeId));
            Assert.Equal([1, 2], requests.Select(evt => Payload(evt).GetProperty("loopIteration").GetInt32()));
            // The wait scope is the scope the child node's own events use, so playback can join them.
            foreach (var request in requests)
                Assert.Contains(finished.Events, evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.InvocationId == request.InvocationId && evt.ScopeId == request.ScopeId);
            Assert.Equal([60_000L, 120_000L], requests.Select(evt => Payload(evt).GetProperty("bound").GetProperty("cumulativeRequestedMilliseconds").GetInt64()));
            Assert.Empty(WorkflowWorkEvidence.Read(finished).UnresolvedWork);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task A_parent_loop_around_a_waiting_call_charges_the_product_of_both_bounds_at_admission_and_runs_within_it()
    {
        var parent = ParentLoopCalling(WaitChild(60_000), iterations: 2);
        using var runtime = Runtime(new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), 2));
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var over = await Assert.ThrowsAsync<WorkflowWaitAdmissionException>(() => runtime.StartRunAsync(ParentLoopCalling(WaitChild(60_000), iterations: 3), "continue"));
            Assert.Contains(over.Issues, issue => issue.Code == "wait.budget");

            var run = await runtime.StartRunAsync(parent, "continue");
            for (var iteration = 1; iteration <= 2; iteration++)
            {
                await Requested(run.Header.RunId, iteration);
                clock.Advance(TimeSpan.FromMinutes(1));
            }
            var finished = await When(run.Header.RunId, snapshot => snapshot.IsTerminal);

            Assert.Equal("completed", finished.Status);
            var requests = finished.Events.Where(evt => evt.Kind == ExecutionEventKinds.WaitRequested).ToArray();
            Assert.Equal(["loop/1/call", "loop/2/call"], requests.Select(evt => evt.ScopeId));
            Assert.Empty(WorkflowWorkEvidence.Read(finished).UnresolvedWork);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    /// <summary>input -> loop; body -> call -> feedback; done -> output. The call's child holds one Wait.</summary>
    private static WorkflowDefinition ParentLoopCalling(WorkflowDefinition child, int iterations) => new(WorkflowSchemaVersions.CurrentAuthoringSchema, "parent-loop", "input",
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["loop"] = new(NodeTypes.Loop, "1.0.0") { Loop = new(new("contains", "continue"), iterations) },
            ["body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["call"] = Call(child),
            ["set"] = new(NodeTypes.VariableSet, "1.0.0") { VariableId = "message", InputDataType = WorkflowDataTypes.String },
            ["get"] = new(NodeTypes.VariableGet, "1.0.0") { VariableId = "message", OutputDataType = WorkflowDataTypes.String },
            ["output"] = new(NodeTypes.Output, "1.0.0") { OutputDataType = WorkflowDataTypes.String }
        }.ToImmutableSortedDictionary(),
        new Dictionary<string, ConnectionDefinition>
        {
            ["in"] = new(new("input", "out"), new("call", "in"), "data"),
            ["set-value"] = new(new("call", "out"), new("set", "value"), "data"),
            ["output-value"] = new(new("get", "out"), new("output", "in"), "data")
        }.ToImmutableSortedDictionary())
    {
        Variables = ImmutableSortedDictionary<string, WorkflowVariableDefinition>.Empty.Add("message", new("Message", "default")),
        ExecutionConnections = new Dictionary<string, ConnectionDefinition>
        {
            ["input-loop"] = Exec("input", "then", "loop", "execute"),
            ["loop-body"] = Exec("loop", "body", "body", "execute"),
            ["body-call"] = Exec("body", "then", "call", "execute"),
            ["call-set"] = Exec("call", "out", "set", "execute"),
            ["set-get"] = Exec("set", "then", "get", "execute"),
            ["get-loop"] = Exec("get", "then", "loop", "feedback"),
            ["loop-output"] = Exec("loop", "done", "output", "execute")
        }.ToImmutableSortedDictionary()
    };

    // ---- run: pause / resume / cancel / shutdown -------------------------------------------------------------------

    [Fact]
    public async Task Pausing_during_a_child_wait_is_acknowledged_at_once_never_stops_the_clock_and_resume_completes_the_run()
    {
        using var runtime = Runtime();
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var run = await runtime.StartRunAsync(ParentCalling(WaitChild(30_000)), "abc");
            await Requested(run.Header.RunId);

            await runtime.PauseRunAsync(run.Header.RunId);
            var paused = await When(run.Header.RunId, snapshot => snapshot.Events.Any(evt => evt.Kind == ExecutionEventKinds.Paused));
            Assert.Equal("wait", Assert.Single(paused.Events, evt => evt.Kind == ExecutionEventKinds.Paused).NodeId);

            clock.Advance(TimeSpan.FromSeconds(30));
            var held = await When(run.Header.RunId, snapshot => snapshot.Events.Any(evt => evt.Kind == ExecutionEventKinds.WaitElapsed));
            Assert.False(held.IsTerminal);

            await runtime.ResumeRunAsync(run.Header.RunId);
            var finished = await When(run.Header.RunId, snapshot => snapshot.IsTerminal);

            Assert.Equal("completed", finished.Status);
            Assert.Equal(1, Count(finished, ExecutionEventKinds.WaitElapsed));
            Assert.Equal(1, Count(finished, ExecutionEventKinds.Paused));
            Assert.Empty(WorkflowWorkEvidence.Read(finished).UnresolvedWork);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task Cancelling_a_run_during_a_child_wait_settles_the_wait_as_cancelled_exactly_once()
    {
        using var runtime = Runtime();
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var run = await runtime.StartRunAsync(ParentCalling(WaitChild(60_000)), "abc");
            await Requested(run.Header.RunId);

            await runtime.CancelRunAsync(run.Header.RunId);
            var finished = await When(run.Header.RunId, snapshot => snapshot.IsTerminal);

            Assert.Equal("cancelled", finished.Status);
            var cancelled = Assert.Single(finished.Events, evt => evt.Kind == ExecutionEventKinds.WaitCancelled);
            Assert.Equal("call", cancelled.ScopeId);
            Assert.DoesNotContain(finished.Events, evt => evt.Kind is ExecutionEventKinds.WaitElapsed or ExecutionEventKinds.WaitInterrupted);
            Assert.Empty(WorkflowWorkEvidence.Read(finished).UnresolvedWork.Where(work => work.CallId is not null));
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task Cancelling_a_paused_run_during_a_child_wait_settles_as_cancelled()
    {
        using var runtime = Runtime();
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var run = await runtime.StartRunAsync(ParentCalling(WaitChild(60_000)), "abc");
            await Requested(run.Header.RunId);
            await runtime.PauseRunAsync(run.Header.RunId);
            await When(run.Header.RunId, snapshot => snapshot.Events.Any(evt => evt.Kind == ExecutionEventKinds.Paused));

            await runtime.CancelRunAsync(run.Header.RunId);
            var finished = await When(run.Header.RunId, snapshot => snapshot.IsTerminal);

            Assert.Equal("cancelled", finished.Status);
            Assert.Equal(1, Count(finished, ExecutionEventKinds.WaitCancelled));
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task A_clean_host_shutdown_during_a_child_wait_records_wait_interrupted_and_leaves_no_unresolved_wait()
    {
        var runtime = Runtime();
        await runtime.StartAsync(CancellationToken.None);
        var run = await runtime.StartRunAsync(ParentCalling(WaitChild(60_000)), "abc");
        await Requested(run.Header.RunId);

        await runtime.StopAsync(CancellationToken.None);
        runtime.Dispose();

        var stored = new FileRunJournal(directory).Get(run.Header.RunId)!;
        var interrupted = Assert.Single(stored.Events, evt => evt.Kind == ExecutionEventKinds.WaitInterrupted);
        Assert.Equal("call", interrupted.ScopeId);
        Assert.DoesNotContain(stored.Events, evt => evt.Kind == ExecutionEventKinds.WaitCancelled);
        Assert.DoesNotContain(WorkflowWorkEvidence.Read(stored).UnresolvedWork, work => work.CallId is not null);
    }

    // ---- bounds ("timeout"): admission, per-wait maximum, runtime backstop -------------------------------------------

    [Fact]
    public async Task A_child_wait_over_the_host_bound_is_rejected_at_admission_with_the_child_path_and_creates_no_run()
    {
        using var runtime = Runtime(new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), 2));
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var perWait = await Assert.ThrowsAsync<WorkflowWaitAdmissionException>(() => runtime.StartRunAsync(ParentCalling(WaitChild(61_000)), "abc"));

            Assert.Contains(perWait.Issues, issue => issue.Code == "wait.bound" && issue.Path.StartsWith("nodes.call.workflowCall.definition.nodes.wait", StringComparison.Ordinal));
            Assert.Empty(await runtime.ListRunsAsync());
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task A_child_wait_shares_the_per_run_budget_with_the_parents_own_waits()
    {
        var parent = ParentCalling(WaitChild(60_000)) with { };
        var withOwnWait = parent with
        {
            Nodes = parent.Nodes.Add("own", Wait(60_000)),
            ExecutionConnections = parent.ExecutionConnections!.Remove("b")
                .Add("b", Exec("call", "out", "own", "execute")).Add("c", Exec("own", "then", "output", "execute"))
        };
        using var runtime = Runtime(new(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(90), 2));
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var error = await Assert.ThrowsAsync<WorkflowWaitAdmissionException>(() => runtime.StartRunAsync(withOwnWait, "abc"));

            Assert.Contains(error.Issues, issue => issue.Code == "wait.budget" && issue.Path == "nodes");
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    // ---- the waiting-run cap must see child waits --------------------------------------------------------------------

    [Fact]
    public async Task The_waiting_run_cap_counts_a_run_whose_only_wait_is_in_a_child_and_frees_on_completion()
    {
        using var runtime = Runtime(new(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 1));
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var first = await runtime.StartRunAsync(ParentCalling(WaitChild(60_000)), "one");
            await Requested(first.Header.RunId);

            var refused = await runtime.StartRunAsync(ParentCalling(WaitChild(60_000), "parent-two"), "two");
            Assert.Equal("failed", refused.Status);
            Assert.Contains("at most 1 concurrent runs that contain a Wait node", refused.Events[^1].Data);
            var plain = await runtime.StartRunAsync(PlainWorkflow, "plain");
            Assert.Equal("completed", (await When(plain.Header.RunId, snapshot => snapshot.IsTerminal)).Status);

            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal("completed", (await When(first.Header.RunId, snapshot => snapshot.IsTerminal)).Status);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task A_top_level_wait_run_and_a_child_wait_run_share_the_same_cap()
    {
        using var runtime = Runtime(new(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 1));
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var top = ParentCalling(WaitChild(60_000), "top") with { };
            var direct = WaitChild(60_000, "direct-wait");
            var first = await runtime.StartRunAsync(direct, "one");
            await Requested(first.Header.RunId);

            var refused = await runtime.StartRunAsync(top, "two");

            Assert.Equal("failed", refused.Status);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    // ---- ControlledRun validates the node against the owning definition ----------------------------------------------

    private sealed class Harness : IDisposable
    {
        public required SignalingStore Store { get; init; }
        public required RunHeader Header { get; init; }
        public required SemaphoreSlim Slot { get; init; }
        public required ControlledRun Run { get; init; }
        public IReadOnlyList<ExecutionEvent> Events => Store.Get(Header.RunId)!.Events;
        public void Dispose() { Run.Dispose(); Slot.Dispose(); }
    }

    private Harness Create(WorkflowDefinition definition)
    {
        var inner = new SignalingStore(new FileRunJournal(Path.Combine(directory, "direct-" + Guid.NewGuid().ToString("N"))));
        var header = inner.Create(WorkflowRevision.Create(definition, "test"), "abc").Header;
        var slot = new SemaphoreSlim(1, 1);
        return new() { Store = inner, Header = header, Slot = slot, Run = new(inner, header, slot, clock, Generous) };
    }

    private static ImmutableArray<WorkflowApprovalScope> PathTo(WorkflowDefinition parent, string callId)
    {
        var call = parent.Nodes[callId].WorkflowCall!;
        return [new(callId, call.RevisionId, call.ContentHash)];
    }

    private static WorkflowWaitRequest ChildRequest(WorkflowDefinition parent, string node = "wait", long milliseconds = 60_000,
        ImmutableArray<WorkflowApprovalScope>? path = null, string? scope = "call") =>
        new(node, Guid.NewGuid(), TimeSpan.FromMilliseconds(milliseconds), ScopeId: scope, WorkflowPath: path ?? PathTo(parent, "call"), CallInvocationId: Guid.NewGuid());

    [Fact]
    public async Task The_host_accepts_a_wait_named_by_its_call_path_and_records_the_nested_scope()
    {
        var parent = ParentCalling(WaitChild(60_000));
        using var harness = Create(parent);
        await harness.Run.WaitForBoundaryAsync("wait", harness.Run.Cancellation.Token);
        var request = ChildRequest(parent);

        var wait = harness.Run.WaitAsync(request, harness.Run.Cancellation.Token).AsTask();

        var recorded = Assert.Single(harness.Events, evt => evt.Kind == ExecutionEventKinds.WaitRequested);
        Assert.Equal("call", recorded.ScopeId);
        Assert.Equal(request.CallInvocationId, Payload(recorded).GetProperty("callInvocationId").GetGuid());
        clock.Advance(TimeSpan.FromMinutes(1));
        await wait.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task The_host_rejects_a_child_node_id_named_without_its_call_path_even_though_the_child_defines_it()
    {
        var parent = ParentCalling(WaitChild(60_000));
        using var harness = Create(parent);
        await harness.Run.WaitForBoundaryAsync("wait", harness.Run.Cancellation.Token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Run.WaitAsync(new("wait", Guid.NewGuid(), TimeSpan.FromMinutes(1)), harness.Run.Cancellation.Token).AsTask());

        Assert.Contains("does not match", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(harness.Events, evt => evt.Kind == ExecutionEventKinds.WaitRequested);
    }

    [Fact]
    public async Task The_host_rejects_a_forged_path_a_wrong_node_a_wrong_duration_and_a_scope_that_omits_the_call()
    {
        var parent = ParentCalling(WaitChild(60_000));
        using var harness = Create(parent);
        await harness.Run.WaitForBoundaryAsync("wait", harness.Run.Cancellation.Token);
        var good = PathTo(parent, "call")[0];

        foreach (var request in new[]
        {
            ChildRequest(parent, path: [good with { ContentHash = new string('0', 64) }]),
            ChildRequest(parent, path: [good with { RevisionId = Guid.NewGuid() }]),
            ChildRequest(parent, path: [good with { CallNodeId = "output" }]),
            ChildRequest(parent, node: "input"),
            ChildRequest(parent, node: "missing"),
            ChildRequest(parent, milliseconds: 1_000),
            ChildRequest(parent, scope: null),
            ChildRequest(parent, scope: "somewhere-else"),
            ChildRequest(parent, scope: "stray/call"),
            ChildRequest(parent, scope: "call/stray"),
            ChildRequest(parent, scope: "call/call"),
            ChildRequest(parent) with { CallInvocationId = null }
        })
            await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Run.WaitAsync(request, harness.Run.Cancellation.Token).AsTask());

        Assert.DoesNotContain(harness.Events, evt => evt.Kind == ExecutionEventKinds.WaitRequested);
    }

    [Fact]
    public async Task A_call_invocation_without_a_call_path_is_refused_and_a_scoped_loop_frame_around_the_call_is_accepted()
    {
        var parent = ParentCalling(WaitChild(60_000));
        using var harness = Create(parent);
        await harness.Run.WaitForBoundaryAsync("wait", harness.Run.Cancellation.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Run.WaitAsync(
            new("wait", Guid.NewGuid(), TimeSpan.FromMinutes(1), CallInvocationId: Guid.NewGuid()), harness.Run.Cancellation.Token).AsTask());
        var accepted = harness.Run.WaitAsync(ChildRequest(parent, scope: "loop/1/call/loop/2"), harness.Run.Cancellation.Token).AsTask();
        clock.Advance(TimeSpan.FromMinutes(1));
        await accepted.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_child_wait_does_not_consume_the_breakpoint_skip_of_a_root_node_with_the_same_id()
    {
        var child = WaitChild(60_000);
        var parent = ParentCalling(child) with { };
        parent = parent with
        {
            Nodes = parent.Nodes.Add("wait", Wait(60_000)),
            ExecutionConnections = parent.ExecutionConnections!.Remove("b")
                .Add("b", Exec("call", "out", "wait", "execute")).Add("c", Exec("wait", "then", "output", "execute"))
        };
        using var harness = Create(parent);
        harness.Run.SetBreakpoints(["wait"]);
        var rootBoundary = harness.Run.WaitForBoundaryAsync("wait", harness.Run.Cancellation.Token).AsTask();
        Assert.Single(harness.Events, evt => evt.Kind == ExecutionEventKinds.BreakpointHit);
        harness.Run.Resume();
        await rootBoundary.WaitAsync(TimeSpan.FromSeconds(10));
        harness.Run.SetBreakpoints([]);
        await harness.Run.WaitForBoundaryAsync(new WorkflowBoundary("wait", "call"), harness.Run.Cancellation.Token);
        var wait = harness.Run.WaitAsync(ChildRequest(parent), harness.Run.Cancellation.Token).AsTask();
        clock.Advance(TimeSpan.FromMinutes(1));
        await wait.WaitAsync(TimeSpan.FromSeconds(10));

        harness.Run.SetBreakpoints(["wait"]);
        var again = harness.Run.WaitForBoundaryAsync("wait", harness.Run.Cancellation.Token).AsTask();

        Assert.True(again.IsCompleted, "The root node's one-time breakpoint skip must survive a child wait of the same node ID.");
        Assert.Single(harness.Events, evt => evt.Kind == ExecutionEventKinds.BreakpointHit);
    }

    [Fact]
    public async Task The_runtime_backstop_still_applies_to_a_child_wait_that_bypasses_admission()
    {
        var parent = ParentCalling(WaitChild(60_000));
        var inner = new SignalingStore(new FileRunJournal(Path.Combine(directory, "backstop")));
        var header = inner.Create(WorkflowRevision.Create(parent, "test"), "abc").Header;
        using var slot = new SemaphoreSlim(1, 1);
        using var run = new ControlledRun(inner, header, slot, clock, new WorkflowWaitOptions(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 1));
        await run.WaitForBoundaryAsync("wait", run.Cancellation.Token);
        var first = run.WaitAsync(ChildRequest(parent), run.Cancellation.Token).AsTask();
        clock.Advance(TimeSpan.FromMinutes(1));
        await first.WaitAsync(TimeSpan.FromSeconds(10));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(ChildRequest(parent), run.Cancellation.Token).AsTask());

        Assert.Contains("budget", error.Message, StringComparison.Ordinal);
        Assert.Single(inner.Get(header.RunId)!.Events, evt => evt.Kind == ExecutionEventKinds.WaitRequested);
    }

    [Fact]
    public void The_run_control_counts_a_child_wait_toward_the_waiting_run_capacity()
    {
        var parent = ParentCalling(WaitChild(60_000));
        using var harness = Create(parent);
        using var plain = Create(ParentCalling(PlainChildWorkflow()));

        Assert.True(harness.Run.HoldsWaitCapacity);
        Assert.False(plain.Run.HoldsWaitCapacity);
    }

    private static WorkflowDefinition PlainChildWorkflow() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "child-plain", "input",
        new Dictionary<string, NodeDefinition> { ["input"] = new(NodeTypes.Input, "1.0.0"), ["output"] = new(NodeTypes.Output, "1.0.0") }.ToImmutableSortedDictionary(),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("value", new(new("input", "out"), new("output", "in"), "data")))
    {
        ExecutionConnections = new Dictionary<string, ConnectionDefinition> { ["a"] = Exec("input", "then", "output", "execute") }.ToImmutableSortedDictionary()
    };

    // ---- reopen and reconcile ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_process_restart_with_an_unsettled_child_wait_reconciles_as_unresolved_non_resumable_work_with_complete_correlation()
    {
        var parent = ParentCalling(WaitChild(60_000));
        Guid runId;
        ImmutableArray<ExecutionEvent> evidence;
        var runtime = Runtime();
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var run = await runtime.StartRunAsync(parent, "abc");
            runId = run.Header.RunId;
            evidence = (await Requested(runId)).Events;
        }
        finally
        {
            // Not a clean shutdown for the copy below: only the events recorded up to the pending wait are carried over.
            await runtime.StopAsync(CancellationToken.None);
            runtime.Dispose();
        }

        // Simulate process loss: a new journal holds exactly the evidence recorded up to the unsettled request.
        var crashDirectory = Path.Combine(directory, "crashed");
        var crashed = new FileRunJournal(crashDirectory);
        var revision = WorkflowRevision.Create(parent, "test");
        var copy = crashed.Create(revision, "abc");
        long sequence = 0;
        foreach (var evt in evidence)
            crashed.Append(evt with { RunId = copy.Header.RunId, RevisionId = revision.RevisionId, Sequence = ++sequence });

        using var restarted = new LocalWorkflowRuntime(crashed, NullLogger<LocalWorkflowRuntime>.Instance, null, null, null, null, Generous, clock);
        await restarted.StartAsync(CancellationToken.None);
        await restarted.StopAsync(CancellationToken.None);

        var reopened = new FileRunJournal(crashDirectory).Get(copy.Header.RunId)!;
        Assert.Equal("interrupted", reopened.Status);
        Assert.DoesNotContain(reopened.Events, evt => evt.Kind is ExecutionEventKinds.WaitElapsed or ExecutionEventKinds.WaitCancelled or ExecutionEventKinds.WaitInterrupted);
        var requested = Assert.Single(reopened.Events, evt => evt.Kind == ExecutionEventKinds.WaitRequested);
        var waitId = Payload(requested).GetProperty("waitId").GetGuid();
        var reconciliation = WorkflowRunReconciliation.Assess(reopened, null);
        Assert.Equal(RunRecoveryDisposition.UnresolvedWork, reconciliation.Disposition);
        Assert.False(reconciliation.CanResume);
        Assert.False(reconciliation.HasIncompleteCorrelation);
        // The child node ID is deliberately not exposed (the public item has no scope), but the wait is still unresolved by its ID.
        Assert.Contains(reconciliation.UnresolvedWork, work => work.Kind == UnresolvedWorkKind.Node && work.CallId == waitId &&
            work.NodeId is null && work.InvocationId == requested.InvocationId);
        Assert.All(reconciliation.UnresolvedWork, work => Assert.True(Enum.IsDefined(work.Kind)));
    }

    [Fact]
    public void A_parent_that_calls_a_waiting_child_is_rejected_by_the_checkpoint_allowlist_and_stepping()
    {
        var parent = ParentCalling(WaitChild(1_000));

        Assert.Throws<InvalidOperationException>(() => WorkflowRunner.ValidateCheckpointGraph(parent));
        Assert.False(WorkflowDebugging.SupportsNodeStepping(parent));
    }

    // ---- fail closed in the runner ---------------------------------------------------------------------------------------

    private sealed class PlainGate : IWorkflowExecutionGate
    {
        public ValueTask WaitForBoundaryAsync(string? nextNodeId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_runner_without_a_wait_capable_gate_fails_closed_for_a_workflow_whose_only_wait_is_in_a_child()
    {
        var revision = WorkflowRevision.Create(ParentCalling(WaitChild(1_000)), "test");
        var events = new List<ExecutionEvent>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new WorkflowRunner().ExecuteControlledAsync(Guid.NewGuid(), revision, "abc", evt => { events.Add(evt); return ValueTask.CompletedTask; }, new PlainGate()));

        Assert.Contains("IWorkflowWaitGate", error.Message, StringComparison.Ordinal);
        Assert.Empty(events);
    }
}
