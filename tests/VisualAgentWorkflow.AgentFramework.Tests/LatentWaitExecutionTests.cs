using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;
using static VisualAgentWorkflow.AgentFramework.Tests.LatentWaitHarness;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0081, latent Wait increment 3 (c1 halt-then-send): the production runner, dispatcher, admission owner, coordinator and the host
/// <see cref="ControlledRun"/> gate running an authored latent Wait on a Sequence output. Time moves only through <see cref="ManualTimeProvider"/>;
/// ordering is established with gates, signals and journal conditions, never with sleeps.
/// </summary>
public sealed class LatentWaitExecutionTests : IDisposable
{
    private readonly LatentWaitHarness harness = new();
    public void Dispose() => harness.Dispose();

    private static GateBroker Gated(string binding, TaskCompletionSource<string> release) =>
        new((id, token) => id == binding ? release.Task.WaitAsync(token) : Task.FromResult("tool-result"));

    private static TaskCompletionSource<string> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Started(GateBroker broker, string binding) =>
        await UntilAsync(() => { lock (broker.Started) return broker.Started.Contains(binding); });

    private static ExecutionEvent[] OutputEvents(RunSnapshot run, string kind, string outputId) =>
        run.Events.Where(evt => evt.Kind == kind && evt.Data is { } data && Payload(evt).TryGetProperty("outputId", out var id) && id.GetString() == outputId).ToArray();

    // ---- The behaviour: siblings start during the wait, resume waits for sibling work to halt ----------------------------

    [Fact]
    public async Task The_sibling_output_starts_and_completes_while_the_latent_wait_is_parked_and_the_wait_resumes_afterwards()
    {
        var broker = Instant();
        using var host = harness.StartHost(Graph(), broker);
        await harness.WaitRequested(host);
        var parked = await host.Store.WhenAsync(host.RunId, run => Index(run, ExecutionEventKinds.NodeCompleted, "second-tool") >= 0);

        // The journal prefix while parked: the Wait was activated and started, requested, and has no completion; the sibling ran to its tool.
        Assert.True(Index(parked, ExecutionEventKinds.NodeStarted, "wait") >= 0);
        Assert.Equal(-1, Index(parked, ExecutionEventKinds.NodeCompleted, "wait"));
        Assert.Equal(-1, Index(parked, ExecutionEventKinds.WaitElapsed));
        Assert.Equal(-1, Index(parked, ExecutionEventKinds.NodeStarted, "first-tool"));
        Assert.Equal(2, Count(parked, ExecutionEventKinds.SequenceOutputDispatched));
        // Playback reads activated-not-completed as a parked, valid prefix.
        Assert.True(SequenceEvidence.TryReconstructPlayback(parked.Events, out var prefix));
        Assert.Equal("running", prefix!.Status);
        // The payload is additive: the recorded mode, nothing removed from a serial payload.
        var requested = parked.Events.Single(evt => evt.Kind == ExecutionEventKinds.WaitRequested);
        Assert.Equal("latent", Payload(requested).GetProperty("mode").GetString());
        Assert.Null(requested.ScopeId);

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.Terminal(host);
        var run = host.Store.Get(host.RunId)!;
        Assert.True(run.Status == "completed", Dump(run) + await host.Completion);
        Assert.True(Index(run, ExecutionEventKinds.WaitElapsed) < Index(run, ExecutionEventKinds.NodeCompleted, "wait"));
        Assert.True(Index(run, ExecutionEventKinds.NodeCompleted, "wait") < Index(run, ExecutionEventKinds.NodeStarted, "first-tool"));
        AssertSettledExactlyOnce(run);
        Assert.Empty(WorkflowWorkEvidence.Read(run).UnresolvedWork);
        Assert.True(SequenceEvidence.TryReconstructPlayback(run.Events, out var playback));
        Assert.All(playback!.Outputs, output => Assert.Equal("completed", output.State));
    }

    [Fact]
    public async Task A_due_wait_is_not_resumed_while_a_sibling_is_still_executing_because_a_resume_waits_for_sibling_work_to_halt()
    {
        var release = Signal();
        var broker = Gated("demo.second", release);
        using var host = harness.StartHost(Graph(), broker);
        await harness.WaitRequested(host);
        await Started(broker, "demo.second");

        harness.Clock.Advance(TimeSpan.FromMinutes(1)); // the timer fires: it only enqueues a signal
        Assert.Equal(1, host.Control.DueLatentWaitsForTest);
        var during = host.Store.Get(host.RunId)!;
        Assert.Equal(-1, Index(during, ExecutionEventKinds.WaitElapsed));
        Assert.Equal(-1, Index(during, ExecutionEventKinds.NodeCompleted, "wait"));
        Assert.False(during.IsTerminal);
        lock (broker.Started) Assert.DoesNotContain("demo.first", broker.Started);

        release.SetResult("tool-result");
        await harness.Terminal(host);
        var run = host.Store.Get(host.RunId)!;
        Assert.Equal("completed", run.Status);
        Assert.True(Index(run, ExecutionEventKinds.NodeCompleted, "second-tool") < Index(run, ExecutionEventKinds.WaitElapsed),
            "The wait is claimed only at a halt, after the sibling's work halted.");
        Assert.Equal(1, Count(run, ExecutionEventKinds.WaitElapsed));
        AssertSettledExactlyOnce(run);
    }

    [Fact]
    public async Task A_serial_wait_in_the_same_shape_still_runs_the_outputs_one_at_a_time()
    {
        var broker = Instant();
        using var host = harness.StartHost(Graph(firstMode: null), broker);
        await harness.WaitRequested(host);
        var pending = host.Store.Get(host.RunId)!;
        lock (broker.Started) Assert.DoesNotContain("demo.second", broker.Started);
        Assert.Empty(OutputEvents(pending, ExecutionEventKinds.SequenceOutputDispatched, "second"));
        Assert.False(Payload(pending.Events.Single(evt => evt.Kind == ExecutionEventKinds.WaitRequested)).TryGetProperty("mode", out _));

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.Terminal(host);
        Assert.Equal("completed", host.Store.Get(host.RunId)!.Status);
    }

    [Fact]
    public async Task Two_latent_waits_in_two_outputs_park_together_and_each_resumes_once()
    {
        var broker = Instant();
        using var host = harness.StartHost(Graph(waitInSecond: true), broker);
        await harness.WaitRequested(host, 2);
        var parked = host.Store.Get(host.RunId)!;
        Assert.Equal(2, Count(parked, ExecutionEventKinds.WaitRequested));
        Assert.Equal(0, Count(parked, ExecutionEventKinds.WaitElapsed));
        Assert.Equal(2, host.Control.PendingLatentWaitsForTest);
        lock (broker.Started) Assert.Empty(broker.Started);

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.Terminal(host);
        var run = host.Store.Get(host.RunId)!;
        Assert.True(run.Status == "completed", Dump(run));
        Assert.Equal(2, Count(run, ExecutionEventKinds.WaitElapsed));
        AssertSettledExactlyOnce(run);
        Assert.All(run.Events.Where(evt => evt.Kind == ExecutionEventKinds.WaitRequested), evt => Assert.Equal("latent", Payload(evt).GetProperty("mode").GetString()));
    }

    [Fact]
    public async Task The_concurrent_limit_is_derived_from_the_definition_and_capped_by_the_host_gate()
    {
        Assert.Equal(1, harness.NewControl(Graph(firstMode: null)).Control.ConcurrentWaitLimit);
        Assert.Equal(1, harness.NewControl(Graph(waitInFirst: false)).Control.ConcurrentWaitLimit);
        Assert.Equal(1, harness.NewControl(Graph()).Control.ConcurrentWaitLimit);
        Assert.Equal(2, harness.NewControl(Graph(waitInSecond: true)).Control.ConcurrentWaitLimit);
        Assert.Equal(1, harness.NewControl(Graph(waitInSecond: true), maximumConcurrentWaits: 1).Control.ConcurrentWaitLimit);
        Assert.Equal(WorkflowWaitLimits.MaximumConcurrentLatentWaits, harness.NewControl(Graph()).Control.MaximumConcurrentWaits);

        // A host cap of one rejects the second wait: the run fails with the first wait settled, not hung.
        using var host = harness.StartHost(Graph(waitInSecond: true), Instant(), maximumConcurrentWaits: 1);
        await harness.Terminal(host);
        var run = host.Store.Get(host.RunId)!;
        Assert.Equal("failed", run.Status);
        Assert.Contains("A wait is already pending", await host.Completion, StringComparison.Ordinal);
        AssertSettledExactlyOnce(run);
        Assert.Equal(1, Count(run, ExecutionEventKinds.WaitRequested));
    }

    // ---- Pause --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Pause_is_acknowledged_exactly_once_with_a_parked_wait_and_a_running_sibling_and_resume_completes()
    {
        var release = Signal();
        var broker = Gated("demo.second", release);
        using var host = harness.StartHost(Graph(), broker);
        await harness.WaitRequested(host);
        await Started(broker, "demo.second");

        host.Control.RequestPause();
        // The sibling is executing, so the pause is not acknowledged and the slot is still held.
        var held = host.Store.Get(host.RunId)!;
        Assert.Equal(0, Count(held, ExecutionEventKinds.Paused));
        Assert.True(host.Control.HoldsExecutionSlotForTest);

        release.SetResult("tool-result");
        var paused = await host.Store.WhenAsync(host.RunId, run => Count(run, ExecutionEventKinds.Paused) >= 1);
        Assert.Equal(1, Count(paused, ExecutionEventKinds.Paused));
        // The sibling was held at its boundary, so nothing is executing, the slot is free for other runs and the clock keeps running.
        await UntilAsync(() => !host.Control.HoldsExecutionSlotForTest);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, host.Control.DueLatentWaitsForTest);
        // c1: a held sibling means no halt, so the due wait is not claimed while paused.
        Assert.Equal(-1, Index(host.Store.Get(host.RunId)!, ExecutionEventKinds.WaitElapsed));

        host.Control.Resume();
        await harness.Terminal(host);
        var run = host.Store.Get(host.RunId)!;
        Assert.Equal("completed", run.Status);
        Assert.Equal(1, Count(run, ExecutionEventKinds.Paused));
        Assert.Equal(1, Count(run, ExecutionEventKinds.Resumed));
        AssertSettledExactlyOnce(run);
    }

    [Fact]
    public async Task Pause_with_only_the_parked_wait_left_is_acknowledged_at_the_halt_and_a_due_wait_completes_only_after_resume()
    {
        using var host = harness.StartHost(Graph(), Instant());
        await harness.WaitRequested(host);
        await host.Store.WhenAsync(host.RunId, run => Index(run, ExecutionEventKinds.NodeCompleted, "output") >= 0);
        // The sibling output has ended; the run halts with only the wait parked, so the slot is released at that halt.
        await UntilAsync(() => !host.Control.HoldsExecutionSlotForTest);

        host.Control.RequestPause();
        var paused = host.Store.Get(host.RunId)!;
        Assert.Equal(1, Count(paused, ExecutionEventKinds.Paused));
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        var elapsed = await host.Store.WhenAsync(host.RunId, run => Count(run, ExecutionEventKinds.WaitElapsed) == 1);
        Assert.False(elapsed.IsTerminal);
        Assert.Equal(-1, Index(elapsed, ExecutionEventKinds.NodeCompleted, "wait"));

        host.Control.Resume();
        await harness.Terminal(host);
        var run = host.Store.Get(host.RunId)!;
        Assert.Equal("completed", run.Status);
        Assert.Equal(1, Count(run, ExecutionEventKinds.Paused));
        AssertSettledExactlyOnce(run);
    }

    // ---- Stop, cancel, abandon ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Stop_while_parked_with_a_running_sibling_claims_first_settles_the_wait_cancelled_and_never_sends_a_response()
    {
        var release = Signal();
        var broker = Gated("demo.second", release);
        using var host = harness.StartHost(Graph(), broker);
        await harness.WaitRequested(host);
        await Started(broker, "demo.second");

        harness.Clock.Advance(TimeSpan.FromMinutes(1)); // due, but not yet claimed: the sibling is still running
        host.Control.Cancel();
        await harness.Terminal(host);
        await host.Completion;
        var run = host.Store.Get(host.RunId)!;

        Assert.Equal("cancelled", run.Status);
        Assert.Equal(1, Count(run, ExecutionEventKinds.WaitCancelled));
        Assert.Equal(0, Count(run, ExecutionEventKinds.WaitElapsed));
        Assert.Equal(0, Count(run, ExecutionEventKinds.WaitInterrupted));
        // Settled before the terminal, and never resumed: the Wait node did not complete and its continuation tool never started.
        Assert.True(Index(run, ExecutionEventKinds.WaitCancelled) < Index(run, ExecutionEventKinds.Cancelled));
        Assert.Equal(-1, Index(run, ExecutionEventKinds.NodeCompleted, "wait"));
        lock (broker.Started) Assert.DoesNotContain("demo.first", broker.Started);
        AssertSettledExactlyOnce(run);
        Assert.Equal("The run was stopped or cancelled.", Payload(run.Events.Single(evt => evt.Kind == ExecutionEventKinds.WaitCancelled)).GetProperty("reason").GetString());
        release.TrySetResult("late");
    }

    [Fact]
    public async Task Stop_while_every_output_is_parked_ends_the_run_cancelled_with_each_wait_settled_once()
    {
        using var host = harness.StartHost(Graph(waitInSecond: true), Instant());
        await harness.WaitRequested(host, 2);

        host.Control.Cancel();
        await harness.Terminal(host);
        await host.Completion;
        harness.Clock.Advance(TimeSpan.FromHours(1));
        var run = host.Store.Get(host.RunId)!;

        Assert.Equal("cancelled", run.Status);
        Assert.Equal(2, Count(run, ExecutionEventKinds.WaitCancelled));
        Assert.Equal(0, Count(run, ExecutionEventKinds.WaitElapsed));
        AssertSettledExactlyOnce(run);
        Assert.Empty(WorkflowWorkEvidence.Read(run).UnresolvedWork.Where(work => work.CallId is not null));
    }

    [Fact]
    public async Task A_host_cancel_with_a_sibling_that_ignores_cancellation_abandons_after_the_grace_and_settles_the_wait_once()
    {
        var release = Signal();
        // The sibling ignores its token: only the abandon grace can end the run.
        var broker = new GateBroker((id, _) => id == "demo.second" ? release.Task : Task.FromResult("tool-result"));
        using var host = harness.StartHost(Graph(), broker, grace: TimeSpan.FromSeconds(5));
        await harness.WaitRequested(host);
        await Started(broker, "demo.second");

        host.Control.Cancel();
        await UntilAsync(() => harness.Clock.ActiveTimerCount > 0);
        harness.Clock.Advance(TimeSpan.FromSeconds(5));
        await harness.Terminal(host);
        await host.Completion;
        var run = host.Store.Get(host.RunId)!;

        Assert.True(run.IsTerminal, Dump(run));
        Assert.Contains(run.Events, evt => evt.Kind is ExecutionEventKinds.OutcomeUnknown or ExecutionEventKinds.Cancelled);
        Assert.Equal(1, Count(run, ExecutionEventKinds.WaitCancelled));
        Assert.Equal(0, Count(run, ExecutionEventKinds.WaitElapsed));
        AssertSettledExactlyOnce(run);
        release.TrySetResult("late");
    }

    // ---- Failure ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_sibling_failure_during_the_wait_settles_the_parked_wait_cancelled_with_a_reason_before_the_terminal()
    {
        var fail = Signal();
        var broker = new GateBroker(async (id, token) =>
        {
            if (id != "demo.second") return "tool-result";
            await fail.Task.WaitAsync(token);
            throw new InvalidOperationException("boom");
        });
        using var host = harness.StartHost(Graph(), broker);
        await harness.WaitRequested(host);
        await Started(broker, "demo.second");
        fail.SetResult("go");
        await harness.Terminal(host);
        await host.Completion;
        var run = host.Store.Get(host.RunId)!;

        Assert.Equal("failed", run.Status);
        Assert.Equal(1, Count(run, ExecutionEventKinds.WaitCancelled));
        Assert.Equal(0, Count(run, ExecutionEventKinds.WaitElapsed));
        Assert.True(Index(run, ExecutionEventKinds.WaitCancelled) < Index(run, ExecutionEventKinds.Failed), "The wait settles before the terminal event.");
        Assert.Equal("A sibling output failed before the wait elapsed.", Payload(run.Events.Single(evt => evt.Kind == ExecutionEventKinds.WaitCancelled)).GetProperty("reason").GetString());
        AssertSettledExactlyOnce(run);
        harness.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, Count(host.Store.Get(host.RunId)!, ExecutionEventKinds.WaitElapsed));
        Assert.Empty(WorkflowWorkEvidence.Read(run).UnresolvedWork.Where(work => work.CallId is not null));
    }

    // ---- Crash and restart -------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_restart_with_an_unsettled_latent_wait_reconciles_as_unresolved_non_resumable_work_keyed_by_the_wait_id()
    {
        using var host = harness.StartHost(Graph(), Instant());
        await harness.WaitRequested(host);
        var pending = await host.Store.WhenAsync(host.RunId, run => Index(run, ExecutionEventKinds.NodeCompleted, "second-tool") >= 0);
        var restartDirectory = harness.Directory + "-restart";
        try
        {
            var revision = WorkflowRevision.Create(Graph(), "test");
            var journal = new FileRunJournal(restartDirectory);
            var copy = journal.Create(revision, "hello");
            foreach (var evt in pending.Events)
                journal.Append(evt with { RunId = copy.Header.RunId, RevisionId = copy.Header.RevisionId });
            journal.MarkUnfinishedAsInterrupted();

            var restarted = new FileRunJournal(restartDirectory).Get(copy.Header.RunId)!;
            Assert.Equal("interrupted", restarted.Status);
            Assert.DoesNotContain(restarted.Events, evt => evt.Kind is ExecutionEventKinds.WaitElapsed or ExecutionEventKinds.WaitCancelled or ExecutionEventKinds.WaitInterrupted);
            var requested = pending.Events.Single(evt => evt.Kind == ExecutionEventKinds.WaitRequested);
            var reconciliation = WorkflowRunReconciliation.Assess(restarted, null);
            Assert.Equal(RunRecoveryDisposition.UnresolvedWork, reconciliation.Disposition);
            Assert.False(reconciliation.CanResume);
            var work = reconciliation.UnresolvedWork.Single(item => item.CallId == Payload(requested).GetProperty("waitId").GetGuid());
            Assert.Equal(UnresolvedWorkKind.Node, work.Kind);
            Assert.Equal("wait", work.NodeId);
            Assert.Equal(requested.InvocationId, work.InvocationId);
        }
        finally
        {
            if (Directory.Exists(restartDirectory)) Directory.Delete(restartDirectory, true);
        }
    }

    // ---- Placement and refusal ------------------------------------------------------------------------------------------

    [Fact]
    public void A_latent_wait_in_a_fork_branch_or_off_every_sequence_is_refused_by_placement_with_its_own_code()
    {
        var offSequence = Graph();
        offSequence = offSequence with { ExecutionConnections = offSequence.ExecutionConnections!.Remove("sequence-first")
            .Add("input-wait", new(new("input", "then"), new("wait", "execute"), "execution")) };
        Assert.Contains(WorkflowValidator.Validate(offSequence), issue => issue.Code == WorkflowLatentWaitCodes.NotInSequence);

        var fork = Graph();
        fork = fork with
        {
            Nodes = fork.Nodes.Add("fork", new(NodeTypes.ParallelFork, "1.0.0")),
            ExecutionConnections = fork.ExecutionConnections!.Remove("sequence-first")
                .Add("sequence-fork", new(new("sequence", "then.first"), new("fork", "execute"), "execution"))
                .Add("fork-wait", new(new("fork", "branch.a"), new("wait", "execute"), "execution"))
        };
        var issues = WorkflowValidator.Validate(fork);
        Assert.Contains(issues, issue => issue.Code is WorkflowLatentWaitCodes.Fork or WorkflowLatentWaitCodes.Nested);
        Assert.Contains(issues, issue => issue.Code == "wait.placement");
        Assert.Throws<ArgumentException>(() => WorkflowRevision.Create(fork, "test"));
    }

    private sealed class SerialOnlyGate : IWorkflowFrameExecutionGate, IWorkflowWaitGate
    {
        public ValueTask WaitForBoundaryAsync(string? nextNodeId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask WaitForBoundaryAsync(WorkflowBoundary boundary, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask WaitAsync(WorkflowWaitRequest request, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_host_gate_without_the_latent_capability_refuses_to_start_with_a_named_code_and_records_nothing()
    {
        var events = new List<ExecutionEvent>();
        var revision = WorkflowRevision.Create(Graph(), "test");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new WorkflowRunner(Instant()).ExecuteControlledWithParametersAndOutcomeAsync(
            Guid.NewGuid(), revision, "hello", null, evt => { events.Add(evt); return ValueTask.CompletedTask; }, new SerialOnlyGate()));
        Assert.Contains(WorkflowLatentWaitCodes.Unsupported, error.Message, StringComparison.Ordinal);
        Assert.Empty(events);
        Assert.False(WorkflowLatentWaits.CanRun(revision.Definition, new SerialOnlyGate()));
    }

    [Fact]
    public void Checkpoint_recovery_still_rejects_a_latent_wait()
    {
        var latent = Graph();
        Assert.Contains("Wait nodes", Assert.Throws<InvalidOperationException>(() => WorkflowRunner.ValidateCheckpointGraph(latent)).Message, StringComparison.Ordinal);
    }

    // ---- Parity: the segmented path is entered only for a definition that may hold a latent Wait --------------------------

#pragma warning disable CS0618 // test-only seam counter (Decision 0081 increment 2b)
    [Fact]
    public async Task The_segmented_loop_is_entered_only_when_a_latent_wait_may_exist_and_serial_runs_never_enter_it()
    {
        var serialRunner = new WorkflowRunner(Instant()) { Clock = harness.Clock };
        var serialControl = harness.NewControl(Graph(firstMode: null, milliseconds: 1));
        var serial = serialControl.Revision;
        var serialRun = serialRunner.ExecuteControlledWithParametersAndOutcomeAsync(serialControl.Header.RunId, serial, "hello", null, serialControl.Control.RecordAsync, serialControl.Control);
        await serialControl.Store.WhenAsync(serialControl.Header.RunId, run => Count(run, ExecutionEventKinds.WaitRequested) == 1);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False((await serialRun.WaitAsync(TimeSpan.FromSeconds(30))).Failed);
        serialControl.Control.Dispose(); // the run is over; release its hold on the shared execution slot
        Assert.Equal(0, serialRunner.SegmentedRunLoopEntries);

        var plain = new WorkflowRunner(Instant());
        var plainResult = await plain.ExecuteWithOutcomeAsync(Guid.NewGuid(), WorkflowRevision.Create(Graph(waitInFirst: false), "test"), "hello", null, _ => ValueTask.CompletedTask);
        Assert.False(plainResult.Failed);
        Assert.Equal(0, plain.SegmentedRunLoopEntries);

        var latentRunner = new WorkflowRunner(Instant()) { Clock = harness.Clock };
        var latentControl = harness.NewControl(Graph(milliseconds: 1));
        var latent = latentControl.Revision;
        var latentRun = latentRunner.ExecuteControlledWithParametersAndOutcomeAsync(latentControl.Header.RunId, latent, "hello", null, latentControl.Control.RecordAsync, latentControl.Control);
        await latentControl.Store.WhenAsync(latentControl.Header.RunId, run => Count(run, ExecutionEventKinds.WaitRequested) == 1);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False((await latentRun.WaitAsync(TimeSpan.FromSeconds(30))).Failed);
        Assert.Equal(1, latentRunner.SegmentedRunLoopEntries);
    }
#pragma warning restore CS0618

    [Fact]
    public void The_eligibility_predicate_is_the_shared_core_predicate_and_the_note_follows_the_same_predicate()
    {
        var verdict = Assert.Single(WorkflowWaitPlacement.LatentWaitVerdicts(Graph()));
        Assert.True(verdict.Eligible);
        Assert.Empty(WorkflowValidator.Validate(Graph()));
        Assert.Empty(WorkflowValidator.Validate(Graph(waitInSecond: true)));
        Assert.Equal("sequence.outputs.latent", Assert.Single(WorkflowValidator.Notes(Graph())).Code);
        Assert.Empty(WorkflowWaitPlacement.SequencesWithWaitingOutputs(Graph()));
        Assert.Equal(["sequence"], WorkflowWaitPlacement.SequencesWithLatentWaitingOutputs(Graph()).ToArray());
        // A Sequence that also reaches a serial Wait stays one-at-a-time, and a serial-only Sequence is unchanged.
        var mixed = Graph(waitInSecond: true, secondMode: null);
        Assert.Equal(["sequence"], WorkflowWaitPlacement.SequencesWithWaitingOutputs(mixed).ToArray());
        Assert.Empty(WorkflowWaitPlacement.SequencesWithLatentWaitingOutputs(mixed));
        Assert.Equal("sequence.outputs.sequential", Assert.Single(WorkflowValidator.Notes(mixed)).Code);
        Assert.Equal(["sequence"], WorkflowWaitPlacement.SequencesWithWaitingOutputs(Graph(firstMode: null)).ToArray());
        Assert.Empty(WorkflowWaitPlacement.SequencesWithLatentWaitingOutputs(Graph(firstMode: null)));
    }
}
