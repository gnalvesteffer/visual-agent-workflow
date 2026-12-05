using System.Collections.Immutable;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.Logging.Abstractions;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;
using static VisualAgentWorkflow.AgentFramework.Tests.LatentWaitHarness;
using static VisualAgentWorkflow.AgentFramework.WorkflowRunner;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0081 increment 3b: stop, cancel and dispose of a latent run, the idle-with-parked guard, and the refusal predicate.
/// A host cancel flags the stop under its lock and cancels the token a moment later, so a loop that reads the stop in that window sees an
/// UNCANCELLED token: that stop must still end the run Cancelled (never Failed, never SiblingFailed). An owner dispose never cancels the token and
/// stays an interrupted, Failed run. Ordering is fixed with gates and journal conditions; the 200-iteration loop varies which side wins.
/// </summary>
public sealed class LatentWaitStopTests
{
    private static WorkflowLatentHalt H(Guid[] due, int pending, bool stopping, bool cancelled = false) => new(due, pending, stopping, cancelled);

    private static async IAsyncEnumerable<WorkflowEvent> Script(IEnumerable<WorkflowEvent> events)
    {
        foreach (var evt in events)
        {
            yield return evt;
            await Task.Yield();
        }
    }

    private sealed class FakeGate(params WorkflowLatentHalt[] halts) : IWorkflowLatentWaitGate
    {
        private readonly Queue<WorkflowLatentHalt> script = new(halts);
        public List<string> Calls { get; } = [];
        public int MaximumConcurrentWaits => 4;
        public Guid RegisterLatentWait(WorkflowWaitRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public WorkflowLatentHalt ReadQuiescentHalt()
        {
            lock (Calls) Calls.Add("halt");
            return script.Count > 0 ? script.Dequeue() : H([], 0, false);
        }
        public Task WhenLatentSignalAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask ResumeLatentWaitAsync(Guid waitId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void SettleLatentWaits(WorkflowLatentSettlement reason) { lock (Calls) Calls.Add("settle:" + reason); }
    }

    private static (LatentWaitRuntime Runtime, string Key, ExternalRequest Request) ParkedRuntime(FakeGate gate)
    {
        var runtime = new LatentWaitRuntime(gate, ["wait"]);
        var key = Guid.NewGuid().ToString("N");
        runtime.RegisterParked(key, "wait");
        return (runtime, key, ExternalRequest.Create(runtime.PortFor("wait"), new LatentWaitPortRequest(key), key));
    }

    // ---- Loop level: Stopping is a cancel outcome, whatever the token says ---------------------------------------------------

    [Fact]
    public async Task A_cancel_stop_read_while_the_host_token_is_not_cancelled_is_a_cancel_outcome_settled_cancelled_once_and_never_a_failure()
    {
        var gate = new FakeGate(H([], 1, stopping: true, cancelled: true));
        var (runtime, _, request) = ParkedRuntime(gate);
        var sends = 0;

        var error = await Assert.ThrowsAsync<LatentRunStoppedException>(async () => await ConsumeLatentSegmentsAsync(runtime,
            () => Script([new RequestInfoEvent(request)]), () => ValueTask.FromResult(RunStatus.PendingRequests),
            _ => { sends++; return ValueTask.CompletedTask; }, CancellationToken.None, CancellationToken.None));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(0, sends);
        Assert.Equal(0, runtime.SendCount);
        Assert.Equal(["halt", "settle:Cancelled"], gate.Calls);
    }

    [Fact]
    public async Task An_owner_dispose_stop_is_not_a_cancel_it_stays_a_plain_cancellation_the_runner_fails_and_settles_once()
    {
        var gate = new FakeGate(H([], 0, stopping: true, cancelled: false));
        var (runtime, _, request) = ParkedRuntime(gate);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ConsumeLatentSegmentsAsync(runtime,
            () => Script([new RequestInfoEvent(request)]), () => ValueTask.FromResult(RunStatus.PendingRequests),
            _ => ValueTask.CompletedTask, CancellationToken.None, CancellationToken.None));

        Assert.IsNotType<LatentRunStoppedException>(error);
        Assert.Equal(["halt", "settle:SiblingFailed"], gate.Calls);
    }

    // ---- Idle with a parked wait is a loud named fault ------------------------------------------------------------------------

    [Fact]
    public async Task An_idle_halt_with_a_parked_wait_is_a_named_fault_never_a_silent_success()
    {
        var gate = new FakeGate();
        var (runtime, _, request) = ParkedRuntime(gate); // registered as parked and never consumed

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await ConsumeLatentSegmentsAsync(runtime,
            () => Script([new RequestInfoEvent(request), new WorkflowOutputEvent(new GraphMessage("out", "node", "out"), "node")]),
            () => ValueTask.FromResult(RunStatus.Idle), _ => throw new InvalidOperationException("nothing may be sent"),
            CancellationToken.None, CancellationToken.None));

        Assert.Contains("latent.parked-at-idle", error.Message, StringComparison.Ordinal);
        Assert.Equal(["settle:SiblingFailed"], gate.Calls);
    }

    [Fact]
    public async Task A_response_nothing_consumed_faults_at_the_next_pending_halt_before_anything_else_is_sent()
    {
        var id = Guid.NewGuid();
        var gate = new FakeGate(H([id], 1, false));
        var runtime = new LatentWaitRuntime(gate, ["wait"]);
        var key = id.ToString("N");
        runtime.RegisterParked(key, "wait");
        var request = ExternalRequest.Create(runtime.PortFor("wait"), new LatentWaitPortRequest(key), key);
        var sent = new List<string>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await ConsumeLatentSegmentsAsync(runtime,
            () => Script([new RequestInfoEvent(request)]), () => ValueTask.FromResult(RunStatus.PendingRequests),
            response => { sent.Add(response.RequestId); return ValueTask.CompletedTask; }, CancellationToken.None, CancellationToken.None));

        Assert.Contains("no continuation consumed it", error.Message, StringComparison.Ordinal);
        Assert.Equal([key], sent);                    // sent once at the first halt, never again
        Assert.Equal(["halt", "settle:SiblingFailed"], gate.Calls); // the second halt faulted before the gate was read again
    }

    // ---- Concurrency of the sent-unconsumed set ------------------------------------------------------------------------------

    [Fact]
    public async Task The_sent_unconsumed_set_stays_consistent_when_continuations_consume_while_the_loop_keeps_sending()
    {
        const int count = 3000;
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        var gate = new FakeGate([.. ids.Select(id => H([id], 0, false))]);
        var runtime = new LatentWaitRuntime(gate, ["wait"]);
        foreach (var id in ids)
        {
            var key = id.ToString("N");
            runtime.RegisterParked(key, "wait");
            runtime.ObserveRequest(ExternalRequest.Create(runtime.PortFor("wait"), new LatentWaitPortRequest(key), key));
        }
        var queue = new System.Collections.Concurrent.BlockingCollection<string>();
        var consumer = Task.Run(() =>
        {
            foreach (var key in queue.GetConsumingEnumerable()) runtime.Consume(key);
        });

        for (var i = 0; i < count; i++)
            Assert.True(await runtime.SendDueAsync(response => { queue.Add(response.RequestId); return ValueTask.CompletedTask; }, CancellationToken.None, CancellationToken.None));
        queue.CompleteAdding();
        await consumer.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(runtime.SentUnconsumed);
        runtime.ThrowIfSentUnconsumed();
        runtime.ThrowIfParked();
    }

    // ---- Real ControlledRun: cancel, dispose --------------------------------------------------------------------------------------

    private static async Task<RunSnapshot> TerminalAsync(Host host)
    {
        await host.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        return await host.Store.WhenAsync(host.RunId, run => run.IsTerminal);
    }

    private static void AssertCancelledOnce(RunSnapshot run, string context)
    {
        Assert.True(run.Status == "cancelled", context + Environment.NewLine + Dump(run));
        Assert.Equal(0, Count(run, ExecutionEventKinds.Failed));
        Assert.Equal(1, Count(run, ExecutionEventKinds.Cancelled));
        Assert.Equal(0, Count(run, ExecutionEventKinds.WaitInterrupted));
        AssertSettledExactlyOnce(run);
    }

    [Fact]
    public async Task A_stop_read_before_the_host_cancels_its_token_ends_the_run_cancelled_with_the_wait_settled_once()
    {
        using var harness = new LatentWaitHarness();
        var pair = harness.NewControl(Graph());
        var runner = new WorkflowRunner(Instant()) { Clock = harness.Clock };
        // The runner is given a token the host never cancels: this is the window where the stop is flagged but the token is not yet cancelled.
        var execution = Task.Run(async () =>
        {
            try { return (await runner.ExecuteControlledWithParametersAndOutcomeAsync(pair.Header.RunId, pair.Revision, "hello", null, pair.Control.RecordAsync, pair.Control, CancellationToken.None)).Output; }
            catch (OperationCanceledException) { return "cancelled"; }
        });
        await pair.Store.WhenAsync(pair.Header.RunId, run => Count(run, ExecutionEventKinds.WaitRequested) >= 1);

        pair.Control.Cancel();

        Assert.Equal("cancelled", await execution.WaitAsync(TimeSpan.FromSeconds(30)));
        var run = await pair.Store.WhenAsync(pair.Header.RunId, snapshot => snapshot.IsTerminal);
        AssertCancelledOnce(run, "uncancelled-token window");
        Assert.Equal(1, Count(run, ExecutionEventKinds.WaitCancelled));
        Assert.Equal("The run was stopped or cancelled.", Payload(run.Events.Single(evt => evt.Kind == ExecutionEventKinds.WaitCancelled)).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Cancel_cancels_the_token_before_it_wakes_the_latent_loop()
    {
        using var harness = new LatentWaitHarness();
        var pair = harness.NewControl(Graph());
        var waiter = pair.Control.WhenLatentSignalAsync(CancellationToken.None);
        var signalledBeforeCancel = false;
        using var registration = pair.Control.Cancellation.Token.Register(() =>
        {
            // The callback runs synchronously inside Cancel(). If the loop had already been woken, its signal task completes within moments.
            try { waiter.Wait(TimeSpan.FromMilliseconds(250)); } catch (Exception) { }
            signalledBeforeCancel = waiter.IsCompleted;
        });

        pair.Control.Cancel();

        await waiter.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(signalledBeforeCancel, "The latent loop was woken before the host token was cancelled.");
    }

    [Fact]
    public async Task A_cancel_while_a_wait_is_parked_ends_the_run_cancelled_whichever_side_wins_over_two_hundred_runs()
    {
        for (var i = 0; i < 200; i++)
        {
            using var harness = new LatentWaitHarness();
            using var release = new SemaphoreSlim(0);
            var broker = new GateBroker(async (binding, token) =>
            {
                if (binding == "demo.second" && i % 5 == 2) await release.WaitAsync(token).ConfigureAwait(false);
                return "tool-result";
            });
            using var host = harness.StartHost(Graph(milliseconds: 60_000), broker);
            await harness.WaitRequested(host);
            switch (i % 5)
            {
                case 0: // cancel straight away: the loop is reading a halt, running the sibling, or waiting for a signal
                    break;
                case 1: // cancel once the sibling output has finished and the loop has read its halt: it is parked on its signal
                    await host.Store.WhenAsync(host.RunId, run => Index(run, ExecutionEventKinds.NodeCompleted, "second-tool") >= 0);
                    await UntilAsync(() => harness.Slot.CurrentCount == 1);
                    break;
                case 2: // cancel while the sibling is still executing; release it as the cancel lands
                    await UntilAsync(() => { lock (broker.Started) return broker.Started.Contains("demo.second"); });
                    break;
                case 3: // the timer fires at the same moment as the cancel: a claim and a stop race
                    Parallel.Invoke(() => harness.Clock.Advance(TimeSpan.FromMinutes(1)), host.Control.Cancel);
                    break;
                default: // a variable number of scheduler turns before the cancel
                    for (var turns = 0; turns < i % 13; turns++) await Task.Yield();
                    break;
            }
            if (i % 5 != 3) host.Control.Cancel();
            release.Release();

            var run = await TerminalAsync(host);
            if (i % 5 == 3 && run.Status != "cancelled")
            {
                // The advance won the race and the run finished before the cancel landed: legitimate, and then it must be a clean success.
                Assert.True(run.Status == "completed", $"iteration {i}{Environment.NewLine}{Dump(run)}");
                Assert.Equal(0, Count(run, ExecutionEventKinds.Failed));
                AssertSettledExactlyOnce(run);
                continue;
            }
            Assert.True(run.Status == "cancelled", $"iteration {i}{Environment.NewLine}{Dump(run)}{Environment.NewLine}{await host.Completion}");
            Assert.Equal(0, Count(run, ExecutionEventKinds.Failed));
            Assert.Equal(1, Count(run, ExecutionEventKinds.Cancelled));
            AssertSettledExactlyOnce(run);
        }
    }

    [Fact]
    public async Task Disposing_the_owner_of_a_parked_run_settles_the_wait_interrupted_exactly_once_ends_the_run_failed_and_never_hangs()
    {
        using var harness = new LatentWaitHarness();
        using var host = harness.StartHost(Graph(), Instant());
        await harness.WaitRequested(host);
        await host.Store.WhenAsync(host.RunId, run => Index(run, ExecutionEventKinds.NodeCompleted, "second-tool") >= 0);
        // The loop has read its halt (the gate released the execution slot) and is parked on its signal, so the dispose must wake it.
        await UntilAsync(() => harness.Slot.CurrentCount == 1);

        host.Control.Dispose();

        // The loop is woken by the dispose and ends; it neither hangs nor sends a response to a disposed run.
        var completion = await host.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        var run = host.Store.Get(host.RunId)!;
        harness.Clock.Advance(TimeSpan.FromHours(1));
        Assert.NotNull(completion);
        Assert.True(run.Status == "failed", Dump(run) + Environment.NewLine + completion);
        Assert.Equal(1, Count(run, ExecutionEventKinds.WaitInterrupted));
        Assert.Equal(0, Count(run, ExecutionEventKinds.WaitCancelled));
        Assert.Equal(0, Count(run, ExecutionEventKinds.WaitElapsed));
        Assert.Equal(-1, Index(run, ExecutionEventKinds.NodeCompleted, "wait"));
        AssertSettledExactlyOnce(host.Store.Get(host.RunId)!);
        Assert.Equal("The run's owner stopped while the wait was pending.", Payload(run.Events.Single(evt => evt.Kind == ExecutionEventKinds.WaitInterrupted)).GetProperty("reason").GetString());
    }

    // ---- Refusal: fail closed, consistent with CanRun ----------------------------------------------------------------------------

    private static WorkflowDefinition UnverifiedParent()
    {
        var call = new NodeDefinition(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new("child", Guid.NewGuid(), 1, "hash", null!) };
        return new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "parent", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty.WithComparers(StringComparer.Ordinal)
                .Add("input", new(NodeTypes.Input, "1.0.0")).Add("call", call).Add("output", new(NodeTypes.Output, "1.0.0")),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("in", new(new("input", "out"), new("call", "in"), "data"))
                .Add("out", new(new("call", "out"), new("output", "in"), "data")))
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("a", new(new("input", "then"), new("call", "execute"), "execution"))
                .Add("b", new(new("call", "out"), new("output", "execute"), "execution"))
        };
    }

    /// <summary>A wait gate without the latent capability: the shape of a host that supports serial waits only.</summary>
    private sealed class WaitOnlyGate : IWorkflowExecutionGate, IWorkflowWaitGate
    {
        public ValueTask WaitForBoundaryAsync(string? nextNodeId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask WaitAsync(WorkflowWaitRequest request, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private static async Task<(WorkflowBodyProofDisposition Disposition, string[] Events)> BodyProofAsync(WorkflowDefinition definition, IWorkflowExecutionGate gate)
    {
        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var outcome = await new WorkflowRunner(Instant(), new WorkflowRunnerTests.EchoNestedAgentExecutor()).ExecuteBodyForActivationProofAsync(Guid.NewGuid(),
            WorkflowRevision.CreateProofOnly(definition, "test"), "x", null, evt => { events.Enqueue(evt.Kind + ":" + evt.NodeId); return ValueTask.CompletedTask; },
            gate: gate, allowNestedForksProof: true);
        return (outcome.Disposition, [.. events]);
    }

    [Fact]
    public async Task A_definition_with_a_child_the_closure_cannot_inspect_is_refused_by_a_gate_without_the_latent_capability_before_any_event()
    {
        // Decision: the runner's refusal is exactly WorkflowLatentWaits.CanRun (fail closed on MayContain), the same way ContainsWait already
        // refuses an unverifiable child for a gate with no wait capability. A latent-capable gate is not refused by it (see the segmented-loop tests).
        var definition = UnverifiedParent();
        Assert.False(WorkflowLatentWaits.CanRun(definition, new WaitOnlyGate()));
        Assert.True(WorkflowLatentWaits.CanRun(definition, new LatentCapableGate()));
        Assert.False(WorkflowLatentWaits.Contains(definition));

        var refused = await BodyProofAsync(definition, new WaitOnlyGate());
        var capable = await BodyProofAsync(definition, new LatentCapableGate());

        Assert.Equal(WorkflowBodyProofDisposition.Failed, refused.Disposition);
        Assert.Empty(refused.Events);
        // The capable gate got past the refusal: the run started and recorded evidence before it failed on the malformed child.
        Assert.NotEmpty(capable.Events);
    }

    private static WorkflowDefinition TopLevelLatent() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "latent-top", "input",
        ImmutableSortedDictionary<string, NodeDefinition>.Empty.WithComparers(StringComparer.Ordinal)
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("wait", new(NodeTypes.Wait, "1.0.0") { Wait = new(1_000) { Mode = WorkflowWaitModes.Latent } })
            .Add("output", new(NodeTypes.Output, "1.0.0")),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("value", new(new("input", "out"), new("output", "in"), "data")))
    {
        ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.WithComparers(StringComparer.Ordinal)
            .Add("a", new(new("input", "then"), new("wait", "execute"), "execution")).Add("b", new(new("wait", "then"), new("output", "execute"), "execution"))
    };

    [Fact]
    public async Task A_latent_wait_off_the_production_sequence_route_never_runs_on_any_gate_even_when_validation_is_skipped()
    {
        // skipValidationForInternalProof (allowNestedForksProof here) and sequenceWorkflowCallProof skip Fork/Loop placement validation, so
        // placement at runtime relies on validation having run for the shared route; NO runtime Fork/Loop placement check is built. What is
        // deliberate and pinned: the gate refusal applies on every route, and a latent Wait with no production Sequence plan is refused by its
        // own named code before any event instead of running.
        var definition = TopLevelLatent();
        Assert.Equal(WorkflowLatentWaitCodes.NotInSequence, WorkflowWaitPlacement.LatentWaitVerdicts(definition).Single().Code);

        var withoutCapability = await BodyProofAsync(definition, new WaitOnlyGate());
        var withCapability = await BodyProofAsync(definition, new LatentCapableGate());

        Assert.Equal(WorkflowBodyProofDisposition.Failed, withoutCapability.Disposition);
        Assert.Empty(withoutCapability.Events);
        Assert.Equal(WorkflowBodyProofDisposition.Failed, withCapability.Disposition);
        Assert.Empty(withCapability.Events);
    }

    private sealed class LatentCapableGate : IWorkflowExecutionGate, IWorkflowWaitGate, IWorkflowLatentWaitGate
    {
        public int MaximumConcurrentWaits => 4;
        public ValueTask WaitForBoundaryAsync(string? nextNodeId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask WaitAsync(WorkflowWaitRequest request, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public Guid RegisterLatentWait(WorkflowWaitRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public WorkflowLatentHalt ReadQuiescentHalt() => throw new NotSupportedException();
        public Task WhenLatentSignalAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask ResumeLatentWaitAsync(Guid waitId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void SettleLatentWaits(WorkflowLatentSettlement reason) { }
    }
}
