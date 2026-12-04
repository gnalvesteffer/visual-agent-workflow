using System.Collections.Concurrent;
using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, "Slice (b) enablement review", increment 6 (tests and hardening only, internal test seam only): route
/// failure, host cancellation, pass abandonment, pass-pool exhaustion and route-completion races through a For Each whose
/// body holds a body-local Sequence barrier. Every Sequence invocation that starts must end with exactly one terminal
/// lifecycle event in its own pass scope. Production validation and the public runner still refuse the shape (see
/// <see cref="ForEachBodyLocalSequenceRunnerTests"/>); the production Validate allowlist is not part of this increment.
/// </summary>
public sealed class ForEachBodyLocalSequenceHardeningTests
{
    private static readonly string[] PassScopes = ["each/1", "each/2", "each/3"];
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static readonly string[] TerminalSequenceKinds =
    [
        ExecutionEventKinds.SequenceCompleted, ExecutionEventKinds.SequenceBreakCompleted,
        ExecutionEventKinds.SequenceFailed, ExecutionEventKinds.SequenceCancelled
    ];

    private static NodeDefinition Agent() => new(NodeTypes.Agent, "1.0.0")
    {
        Agent = new AgentConfiguration("pass-proof", null, "Return the item.", []) { MaxTurns = 2, MaxTotalTokens = 4000 }
    };

    /// <summary>
    /// The three-item barrier graph with an Agent at the head of the first route (Sequence → agent-a → Sequence Reverse)
    /// and, when <paramref name="agentOnSecondRoute"/> is set, of the second route too (Sequence → agent-b → Sequence
    /// Uppercase). Each Agent reads the pass item, so a scripted executor can hold, fail or release one pass's route.
    /// </summary>
    internal static WorkflowDefinition AgentRouteWorkflow(bool agentOnSecondRoute)
    {
        var definition = ForEachBodyLocalSequenceRunnerTests.ThreeItemBarrierWorkflow();
        definition = definition with
        {
            Nodes = definition.Nodes.Add("agent-a", Agent()),
            Connections = definition.Connections.Add("item-agent-a", new(new("each", "item"), new("agent-a", "in"), "data")),
            ExecutionConnections = definition.ExecutionConnections!
                .Remove("first-a")
                .Add("first-agent", new(new("sequence", "then.first"), new("agent-a", "execute"), "execution"))
                .Add("agent-a-step", new(new("agent-a", "out"), new("step-a", "execute"), "execution"))
        };
        if (!agentOnSecondRoute) return definition;
        return definition with
        {
            Nodes = definition.Nodes.Add("agent-b", Agent()),
            Connections = definition.Connections.Add("item-agent-b", new(new("each", "item"), new("agent-b", "in"), "data")),
            ExecutionConnections = definition.ExecutionConnections!
                .Remove("second-b")
                .Add("second-agent", new(new("sequence", "then.second"), new("agent-b", "execute"), "execution"))
                .Add("agent-b-step", new(new("agent-b", "out"), new("step-b", "execute"), "execution"))
        };
    }

    /// <summary>
    /// A scripted Agent keyed by "node:item". A held key waits for its release (observing cancellation unless told not
    /// to); a failing key throws; any other key returns the item at once.
    /// </summary>
    private sealed class ScriptedAgents(bool honorCancellation = true) : IAgentNodeExecutor
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> releases = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> started = new();
        public ConcurrentDictionary<string, byte> Held { get; } = new();
        public ConcurrentDictionary<string, byte> Failing { get; } = new();
        public ConcurrentDictionary<string, byte> ObservedCancellation { get; } = new();

        public TaskCompletionSource<string> ReleaseFor(string key) =>
            releases.GetOrAdd(key, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public TaskCompletionSource StartedFor(string key) =>
            started.GetOrAdd(key, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public void ReleaseAll()
        {
            foreach (var key in Held.Keys) ReleaseFor(key).TrySetResult(key);
        }

        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([new("pass-proof", "Proof", "proof", false)]);

        public async Task<string> ExecuteAsync(NodeInvocationContext invocation, string input,
            CancellationToken cancellationToken = default)
        {
            var key = $"{invocation.NodeId}:{input}";
            StartedFor(key).TrySetResult();
            if (Failing.ContainsKey(key)) throw new InvalidOperationException($"Scripted Agent failure for {key}.");
            if (!Held.ContainsKey(key)) return input;
            var release = ReleaseFor(key).Task;
            if (!honorCancellation) return await release;
            try { return await release.WaitAsync(cancellationToken); }
            catch (OperationCanceledException)
            {
                ObservedCancellation[key] = 0;
                throw;
            }
        }
    }

    private sealed class Seam
    {
        public ConcurrentQueue<ExecutionEvent> Events { get; } = new();
        public WorkflowDispatchAdmissionOwner? Admission { get; private set; }
        public WorkflowRunner.StructuredActivationFrameOwner? FrameOwner { get; private set; }

        public Task<WorkflowExecutionResult> Start(WorkflowRunner runner, WorkflowDefinition definition,
            CancellationToken token = default, int? maximumLoopPasses = null) =>
            runner.ExecuteBodyLocalSequenceBarrierProofAsync(Guid.NewGuid(),
                WorkflowRevision.CreateProofOnly(definition, "for-each-sequence-barrier-hardening"), "input",
                evt => { Events.Enqueue(evt); return ValueTask.CompletedTask; }, token,
                ownerProbe: owner => Admission = owner, frameOwnerProbe: owner => FrameOwner = owner,
                proofMaximumLoopPasses: maximumLoopPasses);

        public ExecutionEvent[] Ordered => Events.OrderBy(evt => evt.Sequence).ToArray();

        public string Trace => string.Join(" | ", Ordered.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.ScopeId}"));
    }

    private static async Task<(WorkflowExecutionResult? Result, Exception? Error)> Settle(Task<WorkflowExecutionResult> run)
    {
        try { return (await run.WaitAsync(Wait), null); }
        catch (TimeoutException) { throw; }
        catch (Exception exception) { return (null, exception); }
    }

    /// <summary>The scopes of every started Sequence invocation, in start order.</summary>
    internal static string[] StartedScopes(ExecutionEvent[] events) => events
        .Where(evt => evt.Kind == ExecutionEventKinds.SequenceStarted).Select(evt => evt.ScopeId ?? "<root>").ToArray();

    /// <summary>
    /// Asserts that every started Sequence invocation has exactly one terminal lifecycle event, as its last lifecycle
    /// event, with every lifecycle event in the invocation's own pass scope. Returns the terminal kind by pass scope.
    /// </summary>
    internal static Dictionary<string, string> AssertEveryInvocationTerminal(ExecutionEvent[] events, string trace)
    {
        var terminals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var started in events.Where(evt => evt.Kind == ExecutionEventKinds.SequenceStarted))
        {
            var lifecycle = events.Where(evt => evt.InvocationId == started.InvocationId &&
                evt.Kind.StartsWith("sequence.", StringComparison.Ordinal)).ToArray();
            Assert.All(lifecycle, evt => Assert.Equal(started.ScopeId, evt.ScopeId));
            var terminal = lifecycle.Where(evt => TerminalSequenceKinds.Contains(evt.Kind)).ToArray();
            Assert.True(terminal.Length == 1, $"invocation in {started.ScopeId} has {terminal.Length} terminal events: {trace}");
            Assert.Same(terminal[0], lifecycle[^1]);
            terminals[started.ScopeId!] = terminal[0].Kind;
        }
        return terminals;
    }

    internal static string? OutputTerminalKind(ExecutionEvent[] events, string scope, string connectionId) => events
        .LastOrDefault(evt => evt.ScopeId == scope && evt.ConnectionId == connectionId && evt.Kind is
            ExecutionEventKinds.SequenceOutputCompleted or ExecutionEventKinds.SequenceOutputFailed or
            ExecutionEventKinds.SequenceOutputCancelled or ExecutionEventKinds.SequenceOutputAbandoned)?.Kind;

    internal static bool HasIteration(ExecutionEvent[] events, string kind, string scope) =>
        events.Any(evt => evt.Kind == kind && evt.ScopeId == scope);

    [Fact]
    public async Task A_route_failing_in_pass_two_fails_its_invocation_in_its_pass_scope_and_pass_three_never_starts()
    {
        var agents = new ScriptedAgents();
        agents.Failing["agent-a:cd"] = 0;
        var seam = new Seam();

        var (result, error) = await Settle(seam.Start(new WorkflowRunner(null, agents), AgentRouteWorkflow(false)));
        var events = seam.Ordered;

        // The run and the For Each fail: no completed run, a root failure, and pass 2 never completes.
        Assert.True(error is not null || result is { Failed: true }, seam.Trace);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
        Assert.Contains(events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Failed);
        Assert.False(HasIteration(events, ExecutionEventKinds.LoopIterationCompleted, "each/2"), seam.Trace);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.LoopStopped);

        // Pass 3 never starts: no iteration, no Sequence invocation and no route work in its scope.
        Assert.Equal(["each/1", "each/2"], StartedScopes(events));
        Assert.DoesNotContain(events, evt => evt.ScopeId is { } scope &&
            (scope == "each/3" || scope.StartsWith("each/3/", StringComparison.Ordinal)));

        // Pass 2's invocation records the failed route and ends failed, in its own pass scope.
        var terminals = AssertEveryInvocationTerminal(events, seam.Trace);
        Assert.Equal(ExecutionEventKinds.SequenceCompleted, terminals["each/1"]);
        Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceOutputFailed, OutputTerminalKind(events, "each/2", "first-agent"));

        // Nothing is left admitted, and every dispatch ticket was returned to the run's pool.
        Assert.Empty(seam.Admission!.Outstanding());
        Assert.Equal(0, seam.FrameOwner!.RunBudget.Reservation.DispatchTicketsOutstanding);
        // Two passes were drawn at 1 + 2 outputs each; pass 3 drew nothing.
        Assert.Equal(6, seam.FrameOwner.RunBudget.Reservation.BodyPassesUsed);
    }

    [Fact]
    public async Task Cancelling_the_run_while_pass_two_routes_are_running_cancels_its_invocation_and_leaves_the_owner_quiescent()
    {
        var agents = new ScriptedAgents();
        agents.Held["agent-a:cd"] = 0;
        var seam = new Seam();
        using var cancel = new CancellationTokenSource();
        var run = seam.Start(new WorkflowRunner(null, agents), AgentRouteWorkflow(false), cancel.Token);
        await agents.StartedFor("agent-a:cd").Task.WaitAsync(Wait);

        cancel.Cancel();
        var (result, error) = await Settle(run);
        var events = seam.Ordered;

        Assert.True(agents.ObservedCancellation.ContainsKey("agent-a:cd"), seam.Trace);
        Assert.True(error is OperationCanceledException || result is { Cancelled: true }, $"{error} {seam.Trace}");
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
        Assert.Contains(events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Cancelled);
        Assert.Equal(["each/1", "each/2"], StartedScopes(events));
        Assert.False(HasIteration(events, ExecutionEventKinds.LoopIterationCompleted, "each/2"), seam.Trace);

        // The live pass coordinator gets its terminal cancelled event; the held route is recorded cancelled.
        var terminals = AssertEveryInvocationTerminal(events, seam.Trace);
        Assert.Equal(ExecutionEventKinds.SequenceCompleted, terminals["each/1"]);
        Assert.Equal(ExecutionEventKinds.SequenceCancelled, terminals["each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceOutputCancelled, OutputTerminalKind(events, "each/2", "first-agent"));
        Assert.Empty(seam.Admission!.Outstanding());
        Assert.Equal(0, seam.FrameOwner!.RunBudget.Reservation.DispatchTicketsOutstanding);
    }

    [Fact]
    public async Task An_abandoned_pass_with_a_token_ignoring_route_ends_unknown_and_fails_the_item_and_the_loop()
    {
        var agents = new ScriptedAgents(honorCancellation: false);
        agents.Held["agent-a:cd"] = 0;
        var seam = new Seam();
        using var cancel = new CancellationTokenSource();
        try
        {
            var run = seam.Start(new WorkflowRunner(null, agents) { SequenceAbandonGrace = TimeSpan.FromMilliseconds(200) },
                AgentRouteWorkflow(false), cancel.Token);
            await agents.StartedFor("agent-a:cd").Task.WaitAsync(Wait);

            // The pass frame is torn down and the host stops; the route never observes either.
            seam.FrameOwner!.CancelFrame("each/2");
            cancel.Cancel();
            var result = await run.WaitAsync(Wait);
            var events = seam.Ordered;

            // Abandoned: an unknown outcome, never a completed run, item 2 never completes and item 3 never starts.
            Assert.True(result.OutcomeUnknown, seam.Trace);
            Assert.True(result.Failed);
            Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
            Assert.Contains(events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.OutcomeUnknown);
            Assert.False(HasIteration(events, ExecutionEventKinds.LoopIterationCompleted, "each/2"), seam.Trace);
            Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.LoopStopped);
            Assert.Equal(["each/1", "each/2"], StartedScopes(events));

            // The abandoned route is recorded abandoned (outcome unknown) and the invocation ends failed.
            var terminals = AssertEveryInvocationTerminal(events, seam.Trace);
            Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/2"]);
            Assert.Equal(ExecutionEventKinds.SequenceOutputAbandoned, OutputTerminalKind(events, "each/2", "first-agent"));
            // The unsettled pass is not silently treated as settled.
            Assert.Throws<InvalidOperationException>(() => seam.FrameOwner.EnsureFrameSettled("each/2", null));
        }
        finally
        {
            agents.ReleaseAll();
        }
    }

    [Theory]
    [InlineData(9, 3)]
    [InlineData(8, 2)]
    [InlineData(5, 1)]
    public async Task A_pass_pool_smaller_than_items_times_one_plus_outputs_fails_closed_before_the_over_budget_pass(
        int maximumLoopPasses, int admittedPasses)
    {
        // Characterization (passed before any increment 6 change): the For Each draws 1 + 2 passes per item atomically
        // before it creates the pass, so the pass that does not fit never starts a Sequence.
        var seam = new Seam();
        var (result, error) = await Settle(seam.Start(new WorkflowRunner(), ForEachBodyLocalSequenceRunnerTests.ThreeItemBarrierWorkflow(),
            maximumLoopPasses: maximumLoopPasses));
        var events = seam.Ordered;

        Assert.Equal(PassScopes.Take(admittedPasses), StartedScopes(events));
        var terminals = AssertEveryInvocationTerminal(events, seam.Trace);
        Assert.All(terminals.Values, kind => Assert.Equal(ExecutionEventKinds.SequenceCompleted, kind));
        Assert.Equal(admittedPasses * 3, seam.FrameOwner!.RunBudget.Reservation.BodyPassesUsed);
        Assert.Empty(seam.Admission!.Outstanding());
        Assert.Equal(0, seam.FrameOwner.RunBudget.Reservation.DispatchTicketsOutstanding);
        if (admittedPasses == 3)
        {
            Assert.True(error is null && result is { Failed: false }, $"{error} {seam.Trace}");
            return;
        }

        // The existing budget diagnostic, and no iteration or route work for the pass that did not fit.
        Assert.True(error is not null || result is { Failed: true }, seam.Trace);
        var failed = Assert.Single(events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Failed);
        Assert.Contains("aggregate Loop body-pass limit", failed.Data, StringComparison.Ordinal);
        var refused = PassScopes[admittedPasses];
        Assert.DoesNotContain(events, evt => evt.ScopeId is { } scope &&
            (scope == refused || scope.StartsWith(refused + "/", StringComparison.Ordinal)));
    }

    public enum RouteOrder
    {
        FirstThenSecond,
        SecondThenFirst,
        Together
    }

    /// <summary>
    /// Agent Framework's concurrent runner advances route work in supersteps, so a route one step longer than its sibling
    /// returns to the collector one superstep later. The order is fixed by the graph, not by timing: an Agent on the
    /// second route only makes the first route return first, an Agent on the first route only makes the second return
    /// first (out of output order), and an Agent on both delivers both returns to the collector in the same superstep.
    /// </summary>
    private static WorkflowDefinition RaceWorkflow(RouteOrder order)
    {
        var definition = AgentRouteWorkflow(agentOnSecondRoute: order != RouteOrder.SecondThenFirst);
        if (order != RouteOrder.FirstThenSecond) return definition;
        return definition with
        {
            Nodes = definition.Nodes.Remove("agent-a"),
            Connections = definition.Connections.Remove("item-agent-a"),
            ExecutionConnections = definition.ExecutionConnections!
                .Remove("first-agent").Remove("agent-a-step")
                .Add("first-a", new(new("sequence", "then.first"), new("step-a", "execute"), "execution"))
        };
    }

    [Theory]
    [InlineData(RouteOrder.FirstThenSecond)]
    [InlineData(RouteOrder.SecondThenFirst)]
    [InlineData(RouteOrder.Together)]
    public async Task Routes_completing_in_either_order_or_together_join_exactly_once_per_pass(RouteOrder order)
    {
        // Characterization (passed before any increment 6 change): only the collector call that observes the terminal
        // invocation and removes it from the live set sends the pass's joined return. Repeated in-test because the
        // "together" case delivers both returns to the collector concurrently.
        var definition = RaceWorkflow(order);
        var (firstConnection, secondConnection) = (definition.ExecutionConnections!.ContainsKey("first-a") ? "first-a" : "first-agent",
            definition.ExecutionConnections.ContainsKey("second-b") ? "second-b" : "second-agent");
        for (var repeat = 0; repeat < 20; repeat++)
        {
            var seam = new Seam();
            var result = await seam.Start(new WorkflowRunner(null, new ScriptedAgents()), definition).WaitAsync(Wait);
            var events = seam.Ordered;

            Assert.False(result.Failed, seam.Trace);
            Assert.Equal("fe", result.Output);
            Assert.Equal(PassScopes, StartedScopes(events));
            var terminals = AssertEveryInvocationTerminal(events, seam.Trace);
            Assert.All(terminals.Values, kind => Assert.Equal(ExecutionEventKinds.SequenceCompleted, kind));
            foreach (var scope in PassScopes)
            {
                // Exactly one joined return reaches the For Each per pass, and the pass completes once.
                Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.ExecutionActivated && evt.NodeId == "each" &&
                    evt.ScopeId == scope && evt.Data?.Contains("sequenceBarrier", StringComparison.Ordinal) == true);
                Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.LoopIterationCompleted && evt.ScopeId == scope);
                var settled = events.Where(evt => evt.Kind == ExecutionEventKinds.SequenceOutputCompleted && evt.ScopeId == scope)
                    .Select(evt => evt.ConnectionId ?? "").ToArray();
                Assert.Equal(2, settled.Length);
                if (order == RouteOrder.FirstThenSecond) Assert.Equal([firstConnection, secondConnection], settled);
                if (order == RouteOrder.SecondThenFirst) Assert.Equal([secondConnection, firstConnection], settled);
            }
            Assert.Empty(seam.Admission!.Outstanding());
            Assert.Equal(0, seam.FrameOwner!.RunBudget.Reservation.DispatchTicketsOutstanding);
        }
    }
}
