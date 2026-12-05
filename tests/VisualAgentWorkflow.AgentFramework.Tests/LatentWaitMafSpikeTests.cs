using System.Collections.Concurrent;
using Microsoft.Agents.AI.Workflows;
using Xunit;
using Xunit.Abstractions;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Latent Wait spike (Decision 0081, "Latent Wait review outcome (2026-12-03)"): go/no-go evidence that
/// pinned Agent Framework 1.26.0 can park a Wait on a <see cref="RequestPort"/> while sibling work keeps
/// running. Only Agent Framework APIs are used; no VAW runner code is involved.
/// </summary>
/// <remarks>
/// Graph: <c>A</c> fans out to a port branch (<c>W</c> sends a wrapped <see cref="ExternalRequest"/> to the
/// port; the port reaches the continuation <c>C</c> over a conditional, null-rejecting edge; <c>C</c> may
/// forward to <c>D</c>) and a sibling chain <c>S1 -> S2 -> S3</c>. Tests named <c>Maf_limitation_*</c>
/// assert an observed framework behaviour a production design must work around; tests named
/// <c>Pin_*</c> fail loudly if a package bump changes an internal behaviour the design relies on.
/// </remarks>
public sealed class LatentWaitMafSpikeTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private const string WaitId = "wait-1";

    // (a) ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Sibling_chain_completes_across_supersteps_before_any_response_is_sent()
    {
        var graph = new SpikeGraph();
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);

        var first = await host.WatchToHaltAsync().WaitAsync(Timeout);

        Assert.Equal(RunStatus.PendingRequests, first.Status);
        Assert.Equal(WaitId, Assert.Single(host.Requests).RequestId);
        int s1 = host.StepOf("S1"), s2 = host.StepOf("S2"), s3 = host.StepOf("S3");
        Assert.True(s1 < s2 && s2 < s3, $"S1/S2/S3 ran in steps {s1}/{s2}/{s3}.");
        Assert.Equal(0, graph.ContinuationCount);
        Assert.Equal(0, graph.ActiveHandlers);

        await run.SendResponseAsync(host.Requests[0].CreateResponse(new LatentWaitElapsed(WaitId)));
        var second = await host.WatchToHaltAsync().WaitAsync(Timeout);

        Assert.Equal(RunStatus.Idle, second.Status);
        Assert.Equal(1, graph.ContinuationCount);
        Assert.Equal(1, host.Invocations("C").Single().Segment);
    }

    // (b) ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Response_sent_from_another_task_during_a_sibling_superstep_continues_once_without_raw_duplicate()
    {
        var graph = new SpikeGraph();
        var s2 = graph.Block("S2");
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);
        var pump = host.WatchToHaltAsync();

        await Task.WhenAll(s2.Entered, host.FirstRequest).WaitAsync(Timeout);
        Assert.Equal(1, graph.ActiveHandlers);
        await Task.Run(() => run.SendResponseAsync(host.Requests[0].CreateResponse(new LatentWaitElapsed(WaitId))).AsTask())
            .WaitAsync(Timeout);
        s2.Release();
        var segment = await pump.WaitAsync(Timeout);

        Assert.Equal(RunStatus.Idle, segment.Status);
        Assert.Equal(1, graph.ContinuationCount);
        Assert.Equal(1, graph.ConditionSawResponse);
        Assert.Equal(0, graph.ConditionSawOtherType);
        var portInvocations = host.Invocations(SpikeGraph.PortId);
        Assert.Equal(2, portInvocations.Count);
        Assert.Equal(host.StepOf("S3"), portInvocations[1].Step);
        Assert.Equal(host.StepOf("S3") + 1, host.StepOf("C"));
        Assert.All(host.AllInvocations, invocation => Assert.Equal(0, invocation.Segment));
    }

    [Fact]
    public async Task Pin_unwrapped_port_forwards_response_and_raw_data_and_the_conditional_edge_sees_null_for_the_raw_copy()
    {
        var graph = new SpikeGraph(wrappedRequest: false);
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);
        await host.WatchToHaltAsync().WaitAsync(Timeout);

        await run.SendResponseAsync(host.Requests[0].CreateResponse(new LatentWaitElapsed(WaitId)));
        var segment = await host.WatchToHaltAsync().WaitAsync(Timeout);

        Assert.Equal(RunStatus.Idle, segment.Status);
        Assert.Equal(1, graph.ContinuationCount);
        Assert.Equal(1, graph.ConditionSawResponse);
        Assert.Equal(1, graph.ConditionSawOtherType);
    }

    [Fact]
    public async Task Pin_response_after_halt_raw_copy_is_dropped_by_a_direct_edge_type_mismatch_without_catch_all()
    {
        var graph = new SpikeGraph(wrappedRequest: false, conditionalContinuationEdge: false);
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);
        var first = await host.WatchToHaltAsync().WaitAsync(Timeout);
        Assert.Equal(RunStatus.PendingRequests, first.Status);

        await run.SendResponseAsync(host.Requests[0].CreateResponse(new LatentWaitElapsed(WaitId)));
        var segment = await host.WatchToHaltAsync().WaitAsync(Timeout);

        Assert.Equal(RunStatus.Idle, segment.Status);
        Assert.Equal(1, graph.ContinuationCount);
        Assert.Single(host.Invocations("C"));
        Assert.DoesNotContain(host.Events, evt => evt is WorkflowErrorEvent or ExecutorFailedEvent);
    }

    // (c) ------------------------------------------------------------------------------------------

    /// <summary>
    /// The precise window (between the run loop's exit check and its status line) has no hook, but it is
    /// observationally identical to a response sent after the status line and before the host reads the
    /// halt: the halt carries a status computed before the send. Delaying the host's consumer makes that
    /// deterministic. The naive mid-run counter (decremented by C itself) then reports a false quiescent
    /// halt; the counter decremented from stream-ordered continuation evidence does not.
    /// </summary>
    [Fact]
    public async Task Maf_limitation_a_halt_read_by_the_host_can_be_stale_while_continuation_work_runs()
    {
        var graph = new SpikeGraph(continuationForwardsToD: true);
        var d = graph.Block("D");
        var naive = new NaiveMidRunCounter(graph);
        var observed = new ObservedMidRunCounter();
        var consumerBlocked = NewSignal();
        var consumerRelease = NewSignal();
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);

        var pump = host.WatchToHaltAsync(async evt =>
        {
            observed.Observe(evt);
            if (evt is ExecutorCompletedEvent { ExecutorId: "S3" })
            {
                consumerBlocked.TrySetResult();
                await consumerRelease.Task;
            }
        });
        await consumerBlocked.Task.WaitAsync(Timeout);
        await WaitForStatusAsync(run, RunStatus.PendingRequests);

        var response = host.Requests[0].CreateResponse(new LatentWaitElapsed(WaitId));
        await Task.Run(async () =>
        {
            naive.BeforeSend();
            observed.BeforeSend();
            await run.SendResponseAsync(response);
            output.WriteLine($"Status immediately after the mid-run send: {await run.GetStatusAsync()} (not asserted)");
        }).WaitAsync(Timeout);
        await d.Entered.WaitAsync(Timeout);

        consumerRelease.TrySetResult();
        var stale = await pump.WaitAsync(Timeout);

        // The host has read a halt, yet the continuation already ran and D is still running.
        Assert.DoesNotContain(host.Invocations("C"), invocation => invocation.Segment == 0);
        Assert.Equal(1, graph.ContinuationCount);
        Assert.Equal(1, graph.ActiveHandlers);
        Assert.Equal(RunStatus.Running, stale.Status);
        Assert.True(naive.IsQuiescentHalt, "The naive counter reports quiescence on the stale halt.");
        Assert.False(observed.IsQuiescentHalt, "The stream-evidence counter rejects the stale halt.");

        d.Release();
        var next = await host.WatchToHaltAsync(evt => { observed.Observe(evt); return Task.CompletedTask; })
            .WaitAsync(Timeout);
        Assert.Equal(RunStatus.Idle, next.Status);
        Assert.True(observed.IsQuiescentHalt);
        Assert.Equal(0, next.ActiveHandlersAtHalt);
        Assert.Equal(1, host.Invocations("C").Single().Segment);
    }

    /// <summary>(c1) Timers only signal the host; the host sends only after it has read a halt.</summary>
    [Fact]
    public async Task Halt_only_send_discipline_gives_a_correct_quiescence_signal_but_delays_the_continuation_to_run_quiescence()
    {
        var graph = new SpikeGraph(continuationForwardsToD: true);
        var s2 = graph.Block("S2");
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);
        var discipline = new HaltOnlySendHost(run, graph);
        var consumerBlocked = NewSignal();
        var consumerRelease = NewSignal();

        var drive = discipline.DriveAsync(host, async evt =>
        {
            if (evt is ExecutorCompletedEvent { ExecutorId: "S3" })
            {
                consumerBlocked.TrySetResult();
                await consumerRelease.Task;
            }
        });
        await Task.WhenAll(s2.Entered, host.FirstRequest).WaitAsync(Timeout);
        discipline.TimerFired(host.Requests[0].CreateResponse(new LatentWaitElapsed(WaitId))); // while a sibling superstep runs: queued, not sent
        s2.Release();
        await consumerBlocked.Task.WaitAsync(Timeout);
        consumerRelease.TrySetResult();
        var halts = await drive.WaitAsync(Timeout);

        Assert.Equal(2, halts.Count);
        Assert.Equal(RunStatus.PendingRequests, halts[0].Status);
        Assert.Equal(RunStatus.Idle, halts[1].Status);
        Assert.All(halts, halt =>
        {
            Assert.Equal(0, halt.ActiveHandlers);
            Assert.Equal(halt.Sent, halt.Consumed);
        });
        Assert.Equal(1, graph.ContinuationCount);
        Assert.True(host.StepOf("C") > host.StepOf("S3"));
        Assert.Equal(1, host.Invocations("C").Single().Segment);
    }

    /// <summary>
    /// (c2) Mid-run sends are tracked by a sent-but-unconsumed count that is decremented when the host reads
    /// the continuation's invocation evidence from the stream; a halt is quiescent only at zero.
    /// </summary>
    [Fact]
    public async Task Mid_run_send_with_stream_evidence_counter_gives_a_correct_quiescence_signal_and_continues_at_the_next_superstep()
    {
        var graph = new SpikeGraph(continuationForwardsToD: true);
        var s2 = graph.Block("S2");
        var counter = new ObservedMidRunCounter();
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);
        var halts = new List<HaltCheck>();
        var drive = Task.Run(async () =>
        {
            while (true)
            {
                var segment = await host.WatchToHaltAsync(evt => { counter.Observe(evt); return Task.CompletedTask; });
                if (segment.Faulted) return;
                if (!counter.IsQuiescentHalt) continue;
                halts.Add(new(segment.Status, segment.ActiveHandlersAtHalt, counter.Sent, graph.ContinuationCount));
                if (segment.Status != RunStatus.PendingRequests) return;
            }
        });

        await Task.WhenAll(s2.Entered, host.FirstRequest).WaitAsync(Timeout);
        counter.BeforeSend();
        await Task.Run(() => run.SendResponseAsync(host.Requests[0].CreateResponse(new LatentWaitElapsed(WaitId))).AsTask())
            .WaitAsync(Timeout);
        s2.Release();
        await drive.WaitAsync(Timeout);

        var halt = Assert.Single(halts);
        Assert.Equal(RunStatus.Idle, halt.Status);
        Assert.Equal(0, halt.ActiveHandlers);
        Assert.Equal(halt.Sent, halt.Consumed);
        Assert.Equal(host.StepOf("S3") + 1, host.StepOf("C"));
        Assert.Equal(host.StepOf("C") + 1, host.StepOf("D"));
    }

    // (d) ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Pin_duplicate_response_is_accepted_by_send_then_faults_the_run_through_a_workflow_error_event()
    {
        var graph = new SpikeGraph();
        var s2 = graph.Block("S2");
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);
        var pump = host.WatchToHaltAsync();
        await Task.WhenAll(s2.Entered, host.FirstRequest).WaitAsync(Timeout);

        var response = host.Requests[0].CreateResponse(new LatentWaitElapsed(WaitId));
        await run.SendResponseAsync(response); // send only queues: no synchronous validation
        await run.SendResponseAsync(response);
        s2.Release();
        var segment = await pump.WaitAsync(Timeout);

        var error = Assert.Single(host.Events.OfType<WorkflowErrorEvent>());
        var exception = Assert.IsType<InvalidOperationException>(error.Exception);
        Assert.Contains("No pending request with ID " + WaitId, exception.Message, StringComparison.Ordinal);
        Assert.True(segment.Faulted);
        Assert.Equal(RunStatus.Ended, segment.Status);
        // Both deliveries were prepared in one AdvanceAsync; the throw discards the valid one too.
        Assert.Equal(0, graph.ContinuationCount);
        Assert.Empty(host.Invocations("S3"));
    }

    [Fact]
    public async Task Pin_unknown_response_id_faults_the_run_asynchronously_and_later_sends_are_silently_accepted()
    {
        var graph = new SpikeGraph();
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);
        await host.WatchToHaltAsync().WaitAsync(Timeout);

        var request = host.Requests[0];
        await run.SendResponseAsync(new ExternalResponse(request.PortInfo, "unknown-wait", new PortableValue(new LatentWaitElapsed("x"))));
        var segment = await host.WatchToHaltAsync().WaitAsync(Timeout);

        var error = Assert.Single(host.Events.OfType<WorkflowErrorEvent>());
        Assert.Contains("No pending request with ID unknown-wait", Assert.IsType<InvalidOperationException>(error.Exception).Message,
            StringComparison.Ordinal);
        Assert.True(segment.Faulted);
        Assert.Equal(RunStatus.Ended, segment.Status);

        // An ended (faulted) run still accepts a send without throwing; the host cannot detect it from the send.
        await run.SendResponseAsync(request.CreateResponse(new LatentWaitElapsed(WaitId))).AsTask().WaitAsync(Timeout);
        Assert.Equal(0, graph.ContinuationCount);
    }

    [Fact]
    public async Task Pin_wrong_port_response_faults_the_run_asynchronously()
    {
        var graph = new SpikeGraph();
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);
        await host.WatchToHaltAsync().WaitAsync(Timeout);

        var request = host.Requests[0];
        await run.SendResponseAsync(new ExternalResponse(request.PortInfo with { PortId = "other-port" }, WaitId,
            new PortableValue(new LatentWaitElapsed(WaitId))));
        var segment = await host.WatchToHaltAsync().WaitAsync(Timeout);

        var error = Assert.Single(host.Events.OfType<WorkflowErrorEvent>());
        Assert.Contains("does not match the originating port", Assert.IsType<InvalidOperationException>(error.Exception).Message,
            StringComparison.Ordinal);
        Assert.Equal(RunStatus.Ended, segment.Status);
        Assert.Equal(0, graph.ContinuationCount);
    }

    // (e) ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Send_after_cancel_run_neither_hangs_nor_leaves_an_unobserved_exception()
    {
        var unobserved = new ConcurrentQueue<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) => unobserved.Enqueue(args.Exception);
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            var graph = new SpikeGraph();
            string sessionId;
            {
                await using var run = await graph.StartAsync();
                sessionId = run.SessionId;
                var host = new SpikeHost(run, graph);
                await host.WatchToHaltAsync().WaitAsync(Timeout);
                var request = host.Requests[0];

                await run.CancelRunAsync().AsTask().WaitAsync(Timeout);
                Assert.Equal(RunStatus.Ended, await run.GetStatusAsync());
                await run.SendResponseAsync(request.CreateResponse(new LatentWaitElapsed(WaitId))).AsTask().WaitAsync(Timeout);
                _ = run.SendResponseAsync(request.CreateResponse(new LatentWaitElapsed(WaitId))).AsTask(); // timer-style fire and forget
                var after = await host.WatchToHaltAsync().WaitAsync(Timeout);
                Assert.Empty(after.Events);
                Assert.Equal(0, graph.ContinuationCount);
            }

            for (var index = 0; index < 3; index++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.DoesNotContain(unobserved, exception => exception.ToString().Contains(sessionId, StringComparison.Ordinal)
                || exception.ToString().Contains(WaitId, StringComparison.Ordinal));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [Fact]
    public async Task Maf_limitation_send_after_dispose_throws_when_awaited()
    {
        var graph = new SpikeGraph();
        var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);
        await host.WatchToHaltAsync().WaitAsync(Timeout);
        var request = host.Requests[0];
        await run.DisposeAsync();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => run.SendResponseAsync(request.CreateResponse(new LatentWaitElapsed(WaitId))).AsTask().WaitAsync(Timeout));
        Assert.Contains("has been ended", exception.Message, StringComparison.Ordinal);
    }

    // Gaps recorded by the 2026-12-05 review of the production latent Wait (Decision 0081) --------------

    [Fact]
    public async Task Pin_two_requests_with_the_same_id_fault_the_run_and_never_reach_the_continuation()
    {
        var graph = new SpikeGraph(waitMessages: 2);
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);

        var segment = await host.WatchToHaltAsync().WaitAsync(Timeout);

        // The second request with the same id faults the run as soon as the port registers it; the host cannot post two
        // concurrent waits under one id, so the production design must mint a unique id per Wait activation.
        var error = Assert.Single(host.Events.OfType<WorkflowErrorEvent>());
        Assert.Contains("Error invoking handler", error.Exception!.Message, StringComparison.Ordinal);
        Assert.Contains("same key has already been added", error.Exception.InnerException!.Message, StringComparison.Ordinal);
        Assert.True(segment.Faulted);
        Assert.Equal(RunStatus.Ended, segment.Status);
        Assert.Equal(0, graph.ContinuationCount);
    }

    [Fact]
    public async Task Maf_limitation_a_response_that_never_reaches_the_continuation_leaves_the_sent_count_above_zero_at_the_idle_halt()
    {
        // The continuation edge rejects every response, standing in for a response the host sent that nothing consumes.
        var graph = new SpikeGraph(continuationAccepts: false);
        var counter = new ObservedMidRunCounter();
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);
        await host.WatchToHaltAsync().WaitAsync(Timeout);

        counter.BeforeSend();
        await run.SendResponseAsync(host.Requests[0].CreateResponse(new LatentWaitElapsed(WaitId)));
        var segment = await host.WatchToHaltAsync(evt => { counter.Observe(evt); return Task.CompletedTask; }).WaitAsync(Timeout);

        // The halt is Idle with nothing running, yet the response was never consumed: the count stays above zero, so the
        // host never sees a quiescent halt and a slot-release rule based on the count alone would hang. The design needs
        // a fault path (for example a deadline on an unconsumed send) before it can rely on the counter.
        Assert.Equal(RunStatus.Idle, segment.Status);
        Assert.Equal(0, segment.ActiveHandlersAtHalt);
        Assert.Equal(1, graph.ConditionSawResponse);
        Assert.Equal(0, graph.ContinuationCount);
        Assert.False(counter.IsQuiescentHalt);
    }

    [Fact]
    public async Task A_wait_in_a_loop_posts_one_request_per_iteration_and_each_response_continues_once()
    {
        var graph = new SpikeGraph(loopWaits: 2);
        await using var run = await graph.StartAsync();
        var host = new SpikeHost(run, graph);

        // One request per iteration, sent only after a halt: each iteration parks, resumes once, and re-parks with a fresh id.
        var first = await host.WatchToHaltAsync().WaitAsync(Timeout);
        Assert.Equal(RunStatus.PendingRequests, first.Status);
        await run.SendResponseAsync(host.Requests[0].CreateResponse(new LatentWaitElapsed(host.Requests[0].RequestId)));
        var second = await host.WatchToHaltAsync().WaitAsync(Timeout);
        Assert.Equal(RunStatus.PendingRequests, second.Status);
        Assert.Equal(["wait-1", "wait-2"], host.Requests.Select(request => request.RequestId).ToArray());
        Assert.Equal(1, graph.ContinuationCount);
        await run.SendResponseAsync(host.Requests[1].CreateResponse(new LatentWaitElapsed(host.Requests[1].RequestId)));
        var third = await host.WatchToHaltAsync().WaitAsync(Timeout);

        Assert.Equal(RunStatus.Idle, third.Status);
        Assert.Equal(2, graph.ContinuationCount);
        Assert.Equal(2, host.Requests.Count);
        Assert.Empty(host.Events.OfType<WorkflowErrorEvent>());
    }

    // Helpers --------------------------------------------------------------------------------------

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitForStatusAsync(StreamingRun run, RunStatus expected)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (await run.GetStatusAsync() != expected)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Run never reached {expected}.");
            await Task.Delay(1);
        }
    }

    private sealed record HaltCheck(RunStatus Status, int ActiveHandlers, int Sent, int Consumed);

    /// <summary>(c1) Timers never touch the run; the host sends queued responses only after reading a halt.</summary>
    private sealed class HaltOnlySendHost(StreamingRun run, SpikeGraph graph)
    {
        private readonly ConcurrentQueue<ExternalResponse> due = new();
        private readonly SemaphoreSlim dueSignal = new(0);
        private int sent;

        public void TimerFired(ExternalResponse response)
        {
            due.Enqueue(response);
            dueSignal.Release();
        }

        public async Task<IReadOnlyList<HaltCheck>> DriveAsync(SpikeHost host, Func<WorkflowEvent, Task>? onEvent = null)
        {
            var halts = new List<HaltCheck>();
            while (true)
            {
                var segment = await host.WatchToHaltAsync(onEvent);
                // Every halt the host reads is quiescent: nothing was sent while this stream was open.
                halts.Add(new(segment.Status, segment.ActiveHandlersAtHalt, sent, graph.ContinuationCount));
                if (segment.Faulted || segment.Status != RunStatus.PendingRequests) return halts;
                await dueSignal.WaitAsync();
                while (due.TryDequeue(out var response))
                {
                    sent++;
                    await run.SendResponseAsync(response);
                }
            }
        }
    }

    /// <summary>(c2, as first proposed) The continuation itself decrements the count.</summary>
    private sealed class NaiveMidRunCounter
    {
        private int unconsumed;

        public NaiveMidRunCounter(SpikeGraph graph) => graph.ContinuationStarted += () => Interlocked.Decrement(ref unconsumed);

        public void BeforeSend() => Interlocked.Increment(ref unconsumed);

        public bool IsQuiescentHalt => Volatile.Read(ref unconsumed) == 0;
    }

    /// <summary>(c2, corrected) The host decrements when it reads the continuation's invocation from the stream.</summary>
    private sealed class ObservedMidRunCounter
    {
        private int sent;
        private int unconsumed;

        public int Sent => Volatile.Read(ref sent);

        public void BeforeSend()
        {
            Interlocked.Increment(ref sent);
            Interlocked.Increment(ref unconsumed);
        }

        public void Observe(WorkflowEvent evt)
        {
            if (evt is ExecutorInvokedEvent { ExecutorId: "C" }) Interlocked.Decrement(ref unconsumed);
        }

        public bool IsQuiescentHalt => Volatile.Read(ref unconsumed) == 0;
    }

    private sealed record Invocation(string ExecutorId, int Step, int Segment, object? Data);

    private sealed record Segment(IReadOnlyList<WorkflowEvent> Events, RunStatus Status, int ActiveHandlersAtHalt, bool Faulted);

    /// <summary>Reads the run with <c>blockOnPendingRequest: false</c>, one segment per halt.</summary>
    private sealed class SpikeHost(StreamingRun run, SpikeGraph graph)
    {
        private readonly List<WorkflowEvent> events = [];
        private readonly List<Invocation> invocations = [];
        private readonly List<ExternalRequest> requests = [];
        private readonly TaskCompletionSource firstRequest = NewSignal();
        private int segment = -1;
        private int step = -1;

        public Task FirstRequest => firstRequest.Task;

        public IReadOnlyList<WorkflowEvent> Events { get { lock (events) return events.ToArray(); } }

        public IReadOnlyList<ExternalRequest> Requests { get { lock (events) return requests.ToArray(); } }

        public IReadOnlyList<Invocation> AllInvocations { get { lock (events) return invocations.ToArray(); } }

        public IReadOnlyList<Invocation> Invocations(string executorId) =>
            AllInvocations.Where(invocation => invocation.ExecutorId == executorId).ToArray();

        public int StepOf(string executorId) => Invocations(executorId).Single().Step;

        public async Task<Segment> WatchToHaltAsync(Func<WorkflowEvent, Task>? onEvent = null)
        {
            var current = Interlocked.Increment(ref segment);
            var segmentEvents = new List<WorkflowEvent>();
            var faulted = false;
            await foreach (var evt in run.WatchStreamAsync(blockOnPendingRequest: false))
            {
                lock (events)
                {
                    events.Add(evt);
                    segmentEvents.Add(evt);
                    if (evt is SuperStepStartedEvent started) step = started.StepNumber;
                    if (evt is ExecutorInvokedEvent invoked) invocations.Add(new(invoked.ExecutorId, step, current, invoked.Data));
                    if (evt is RequestInfoEvent info) requests.Add(info.Request);
                    if (evt is WorkflowErrorEvent) faulted = true;
                }
                if (evt is RequestInfoEvent) firstRequest.TrySetResult();
                if (onEvent is not null) await onEvent(evt);
            }
            return new(segmentEvents, await run.GetStatusAsync(), graph.ActiveHandlers, faulted);
        }
    }

    private sealed class Gate
    {
        private readonly TaskCompletionSource entered = NewSignal();
        private readonly TaskCompletionSource release = NewSignal();

        public Task Entered => entered.Task;

        public void Release() => release.TrySetResult();

        public async Task PassAsync(CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class SpikeGraph(bool wrappedRequest = true, bool conditionalContinuationEdge = true,
        bool continuationForwardsToD = false, int waitMessages = 1, bool continuationAccepts = true, int loopWaits = 0)
    {
        public const string PortId = "wait-port";
        private readonly ConcurrentDictionary<string, Gate> gates = new(StringComparer.Ordinal);
        private int activeHandlers;
        private int continuationCount;
        private int conditionSawResponse;
        private int conditionSawOtherType;
        private int waiterCalls;

        public event Action? ContinuationStarted;

        public int WaitMessages => waitMessages;
        public int LoopWaits => loopWaits;
        public int ActiveHandlers => Volatile.Read(ref activeHandlers);
        public int ContinuationCount => Volatile.Read(ref continuationCount);
        public int ConditionSawResponse => Volatile.Read(ref conditionSawResponse);
        public int ConditionSawOtherType => Volatile.Read(ref conditionSawOtherType);

        public Gate Block(string executorId) => gates.GetOrAdd(executorId, _ => new Gate());

        public async ValueTask<StreamingRun> StartAsync() =>
            await InProcessExecution.OffThread.RunStreamingAsync(Build(), new LatentSpikeMessage("start"));

        private async Task HandleAsync(string executorId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref activeHandlers);
            try
            {
                if (gates.TryGetValue(executorId, out var gate)) await gate.PassAsync(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref activeHandlers);
            }
        }

        private Workflow Build()
        {
            var port = RequestPort.Create<LatentWaitRequest, LatentWaitElapsed>(PortId);
            ExecutorBinding portBinding = port;
            var a = new FanOut(this);
            ExecutorBinding w = wrappedRequest ? new WrappedWaiter(this, port) : new RawWaiter(this);
            var s1 = new Sibling(this, "S1");
            var s2 = new Sibling(this, "S2");
            var s3 = new Sibling(this, "S3");
            var c = new Continuation(this);
            var d = new Sibling(this, "D");

            var builder = new WorkflowBuilder(a);
            builder.AddEdge<LatentSpikeMessage>(a, w, message => message?.Kind == "wait");
            builder.AddEdge<LatentSpikeMessage>(a, s1, message => message?.Kind == "sibling");
            builder.AddEdge<LatentSpikeMessage>(s1, s2, message => message?.Kind == "S1-done");
            builder.AddEdge<LatentSpikeMessage>(s2, s3, message => message?.Kind == "S2-done");
            builder.AddEdge(w, portBinding);
            if (conditionalContinuationEdge)
            {
                builder.AddEdge<ExternalResponse>(portBinding, c, response =>
                {
                    Interlocked.Increment(ref response is null ? ref conditionSawOtherType : ref conditionSawResponse);
                    return response is not null && continuationAccepts;
                });
            }
            else
            {
                builder.AddEdge(portBinding, c);
            }
            if (continuationForwardsToD)
                builder.AddEdge<LatentSpikeMessage>(c, d, message => message?.Kind == "continued");
            if (loopWaits > 0)
                builder.AddEdge<LatentSpikeMessage>(c, w, message => message?.Kind == "continued" && ContinuationCount < loopWaits);
            return builder.Build();
        }

        private sealed class FanOut(SpikeGraph graph) : Executor<LatentSpikeMessage, LatentSpikeMessage>("A")
        {
            public override async ValueTask<LatentSpikeMessage> HandleAsync(LatentSpikeMessage message, IWorkflowContext context,
                CancellationToken cancellationToken = default)
            {
                await graph.HandleAsync(Id, cancellationToken);
                for (var index = 1; index < graph.WaitMessages; index++)
                    await context.SendMessageAsync(new LatentSpikeMessage("wait"), cancellationToken);
                await context.SendMessageAsync(new LatentSpikeMessage("wait"), cancellationToken);
                return new LatentSpikeMessage("sibling");
            }
        }

        private sealed class WrappedWaiter(SpikeGraph graph, RequestPort port) : Executor<LatentSpikeMessage, ExternalRequest>("W")
        {
            public override async ValueTask<ExternalRequest> HandleAsync(LatentSpikeMessage message, IWorkflowContext context,
                CancellationToken cancellationToken = default)
            {
                await graph.HandleAsync(Id, cancellationToken);
                // A looping Wait posts a fresh id per iteration; otherwise every request reuses the one id.
                var id = graph.LoopWaits > 0 ? $"wait-{Interlocked.Increment(ref graph.waiterCalls)}" : WaitId;
                return ExternalRequest.Create(port, new LatentWaitRequest(id), id);
            }
        }

        private sealed class RawWaiter(SpikeGraph graph) : Executor<LatentSpikeMessage, LatentWaitRequest>("W")
        {
            public override async ValueTask<LatentWaitRequest> HandleAsync(LatentSpikeMessage message, IWorkflowContext context,
                CancellationToken cancellationToken = default)
            {
                await graph.HandleAsync(Id, cancellationToken);
                return new LatentWaitRequest(WaitId);
            }
        }

        private sealed class Sibling(SpikeGraph graph, string id) : Executor<LatentSpikeMessage, LatentSpikeMessage>(id)
        {
            public override async ValueTask<LatentSpikeMessage> HandleAsync(LatentSpikeMessage message, IWorkflowContext context,
                CancellationToken cancellationToken = default)
            {
                await graph.HandleAsync(Id, cancellationToken);
                return new LatentSpikeMessage($"{Id}-done");
            }
        }

        /// <summary>Handles only <see cref="ExternalResponse"/>; deliberately no catch-all.</summary>
        private sealed class Continuation(SpikeGraph graph) : Executor<ExternalResponse, LatentSpikeMessage>("C")
        {
            public override async ValueTask<LatentSpikeMessage> HandleAsync(ExternalResponse message, IWorkflowContext context,
                CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref graph.continuationCount);
                graph.ContinuationStarted?.Invoke();
                await graph.HandleAsync(Id, cancellationToken);
                return new LatentSpikeMessage("continued", message.RequestId);
            }
        }
    }
}

internal sealed record LatentSpikeMessage(string Kind, string? WaitId = null);

internal sealed record LatentWaitRequest(string WaitId);

internal sealed record LatentWaitElapsed(string WaitId);
