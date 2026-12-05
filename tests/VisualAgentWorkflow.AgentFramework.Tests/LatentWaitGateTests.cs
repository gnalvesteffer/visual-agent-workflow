using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;
using static VisualAgentWorkflow.AgentFramework.Tests.LatentWaitHarness;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0081 increment 3: the host side of a latent Wait, driven directly through <see cref="ControlledRun"/>'s latent gate with no runner, so
/// each exactly-once, in-flight, slot and stop guarantee is observed in isolation and deterministically (a fake clock, no sleeps).
/// </summary>
public sealed class LatentWaitGateTests : IDisposable
{
    private readonly LatentWaitHarness harness = new();
    public void Dispose() => harness.Dispose();

    private static WorkflowWaitRequest Request(string nodeId = "wait", long milliseconds = 60_000, string? scope = null) =>
        new(nodeId, Guid.NewGuid(), TimeSpan.FromMilliseconds(milliseconds), ScopeId: scope);

    private static ExecutionEvent[] Of(RunSnapshot run, string kind) => run.Events.Where(evt => evt.Kind == kind).ToArray();

    // ---- Claim exactly once ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_due_wait_is_claimed_exactly_once_and_wait_elapsed_is_recorded_at_the_claim()
    {
        var pair = harness.NewControl(Graph());
        var id = pair.Control.RegisterLatentWait(Request(), CancellationToken.None);
        Assert.Equal("latent", Payload(Of(pair.Store.Get(pair.Header.RunId)!, ExecutionEventKinds.WaitRequested).Single()).GetProperty("mode").GetString());

        // Nothing is due, so nothing is claimed and no settlement exists.
        var early = pair.Control.ReadQuiescentHalt();
        Assert.Empty(early.Due);
        Assert.Equal(1, early.Pending);
        Assert.Empty(Of(pair.Store.Get(pair.Header.RunId)!, ExecutionEventKinds.WaitElapsed));

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        // A timer only enqueues: still no settlement until a halt reads it.
        Assert.Equal(1, pair.Control.DueLatentWaitsForTest);
        Assert.Empty(Of(pair.Store.Get(pair.Header.RunId)!, ExecutionEventKinds.WaitElapsed));

        var first = pair.Control.ReadQuiescentHalt();
        Assert.Equal([id], first.Due.ToArray());
        Assert.Equal(0, first.Pending);
        var second = pair.Control.ReadQuiescentHalt();
        Assert.Empty(second.Due);
        var third = pair.Control.ReadQuiescentHalt();
        Assert.Empty(third.Due);

        var run = pair.Store.Get(pair.Header.RunId)!;
        Assert.Single(Of(run, ExecutionEventKinds.WaitElapsed));
        AssertSettledExactlyOnce(run);
        Assert.Equal("latent", Payload(Of(run, ExecutionEventKinds.WaitElapsed).Single()).GetProperty("mode").GetString());
    }

    [Fact]
    public void Claims_come_back_in_the_order_the_timers_fired()
    {
        var pair = harness.NewControl(Graph(waitInSecond: true, milliseconds: 60_000, secondMilliseconds: 30_000));
        var slow = pair.Control.RegisterLatentWait(Request("wait", 60_000), CancellationToken.None);
        var fast = pair.Control.RegisterLatentWait(Request("wait-second", 30_000), CancellationToken.None);

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        var halt = pair.Control.ReadQuiescentHalt();

        Assert.Equal([fast, slow], halt.Due.ToArray());
        Assert.Equal(["wait-second", "wait"], Of(pair.Store.Get(pair.Header.RunId)!, ExecutionEventKinds.WaitElapsed).Select(evt => evt.NodeId!).ToArray());
    }

    // ---- In-flight count and the execution slot ---------------------------------------------------------------------------

    [Fact]
    public async Task Registering_a_wait_does_not_touch_the_in_flight_count_or_release_the_slot_while_a_sibling_is_executing()
    {
        var pair = harness.NewControl(Graph());
        await pair.Control.WaitForBoundaryAsync("wait", CancellationToken.None);          // the wait's lane
        await pair.Control.WaitForBranchStartAsync("second-tool", null, CancellationToken.None); // a sibling lane
        Assert.Equal(2, pair.Control.InFlightNodesForTest);

        pair.Control.RegisterLatentWait(Request(), CancellationToken.None);

        // Never a double decrement: the count is exactly what the boundaries made it, and the slot is still held by the executing sibling.
        Assert.Equal(2, pair.Control.InFlightNodesForTest);
        Assert.True(pair.Control.HoldsExecutionSlotForTest);
        pair.Control.RequestPause();
        Assert.Empty(Of(pair.Store.Get(pair.Header.RunId)!, ExecutionEventKinds.Paused));
    }

    [Fact]
    public async Task A_quiescent_halt_is_the_single_rebalance_point_and_acknowledges_a_pause_exactly_once()
    {
        var pair = harness.NewControl(Graph());
        await pair.Control.WaitForBoundaryAsync("wait", CancellationToken.None);
        await pair.Control.WaitForBranchStartAsync("second-tool", null, CancellationToken.None);
        pair.Control.RegisterLatentWait(Request(), CancellationToken.None);
        pair.Control.RequestPause();
        Assert.Equal(2, pair.Control.InFlightNodesForTest); // the sibling finished without a boundary, so its count is stale

        var halt = pair.Control.ReadQuiescentHalt();
        Assert.Empty(halt.Due);
        Assert.Equal(1, halt.Pending);
        Assert.Equal(0, pair.Control.InFlightNodesForTest);
        Assert.False(pair.Control.HoldsExecutionSlotForTest);
        Assert.Single(Of(pair.Store.Get(pair.Header.RunId)!, ExecutionEventKinds.Paused));

        // A second read (a spurious wake-up) changes nothing: still one acknowledgement, count and slot unchanged.
        pair.Control.ReadQuiescentHalt();
        pair.Control.ReadQuiescentHalt();
        Assert.Single(Of(pair.Store.Get(pair.Header.RunId)!, ExecutionEventKinds.Paused));
        Assert.Equal(0, pair.Control.InFlightNodesForTest);
    }

    [Fact]
    public async Task A_halt_with_waits_parked_and_none_due_releases_the_slot_without_a_pause_and_a_due_wait_keeps_it()
    {
        var pair = harness.NewControl(Graph());
        await pair.Control.WaitForBoundaryAsync("wait", CancellationToken.None);
        pair.Control.RegisterLatentWait(Request(), CancellationToken.None);
        Assert.True(pair.Control.HoldsExecutionSlotForTest);

        pair.Control.ReadQuiescentHalt();
        Assert.False(pair.Control.HoldsExecutionSlotForTest);
        Assert.Empty(Of(pair.Store.Get(pair.Header.RunId)!, ExecutionEventKinds.Paused));

        // A claimed wait's continuation reacquires the slot and takes exactly one count.
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        var halt = pair.Control.ReadQuiescentHalt();
        await pair.Control.ResumeLatentWaitAsync(halt.Due.Single(), CancellationToken.None);
        Assert.True(pair.Control.HoldsExecutionSlotForTest);
        Assert.Equal(1, pair.Control.InFlightNodesForTest);
        // The claim is consumed: a wait cannot be resumed twice.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await pair.Control.ResumeLatentWaitAsync(halt.Due.Single(), CancellationToken.None));
    }

    // ---- Stop, cancel, dispose claim first --------------------------------------------------------------------------------

    [Fact]
    public void Cancel_claims_first_even_for_a_wait_whose_timer_already_fired_and_nothing_is_ever_due_afterwards()
    {
        var pair = harness.NewControl(Graph());
        pair.Control.RegisterLatentWait(Request(), CancellationToken.None);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, pair.Control.DueLatentWaitsForTest);

        pair.Control.Cancel();
        var halt = pair.Control.ReadQuiescentHalt();

        Assert.True(halt.Stopping);
        Assert.Empty(halt.Due);
        var run = pair.Store.Get(pair.Header.RunId)!;
        Assert.Empty(Of(run, ExecutionEventKinds.WaitElapsed));
        Assert.Single(Of(run, ExecutionEventKinds.WaitCancelled));
        Assert.Equal("The run was stopped or cancelled.", Payload(Of(run, ExecutionEventKinds.WaitCancelled).Single()).GetProperty("reason").GetString());
        AssertSettledExactlyOnce(run);
        Assert.True(pair.Control.ReadQuiescentHalt().Stopping); // idempotent: still one settlement
        Assert.Single(Of(pair.Store.Get(pair.Header.RunId)!, ExecutionEventKinds.WaitCancelled));
    }

    [Fact]
    public void Disposing_the_owner_settles_a_parked_wait_interrupted_and_a_later_halt_is_stopping()
    {
        var pair = harness.NewControl(Graph());
        pair.Control.RegisterLatentWait(Request(), CancellationToken.None);

        pair.Control.Dispose();

        var run = pair.Store.Get(pair.Header.RunId)!;
        Assert.Single(Of(run, ExecutionEventKinds.WaitInterrupted));
        Assert.Empty(Of(run, ExecutionEventKinds.WaitElapsed));
        AssertSettledExactlyOnce(run);
        Assert.True(pair.Control.ReadQuiescentHalt().Stopping);
    }

    [Theory]
    [InlineData(WorkflowLatentSettlement.Cancelled, "The run was stopped or cancelled.")]
    [InlineData(WorkflowLatentSettlement.SiblingFailed, "A sibling output failed before the wait elapsed.")]
    [InlineData(WorkflowLatentSettlement.RunEnded, "The run ended before the wait elapsed.")]
    public void Settling_every_parked_wait_is_idempotent_records_an_additive_reason_and_leaves_a_claimed_wait_alone(WorkflowLatentSettlement reason, string text)
    {
        var pair = harness.NewControl(Graph(waitInSecond: true, secondMilliseconds: 1_000));
        pair.Control.RegisterLatentWait(Request("wait"), CancellationToken.None);
        var claimed = pair.Control.RegisterLatentWait(Request("wait-second", 1_000), CancellationToken.None);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([claimed], pair.Control.ReadQuiescentHalt().Due.ToArray());

        pair.Control.SettleLatentWaits(reason);
        pair.Control.SettleLatentWaits(reason);

        var run = pair.Store.Get(pair.Header.RunId)!;
        var cancelled = Assert.Single(Of(run, ExecutionEventKinds.WaitCancelled));
        Assert.Equal("wait", cancelled.NodeId);
        Assert.Equal(text, Payload(cancelled).GetProperty("reason").GetString());
        Assert.Equal("latent", Payload(cancelled).GetProperty("mode").GetString());
        Assert.Single(Of(run, ExecutionEventKinds.WaitElapsed));
        AssertSettledExactlyOnce(run);
    }

    // ---- Signals ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_signal_completes_for_a_fired_timer_a_cancel_and_a_resume_and_otherwise_waits_and_honours_its_token()
    {
        var pair = harness.NewControl(Graph());
        pair.Control.RegisterLatentWait(Request(), CancellationToken.None);

        using var abandoned = new CancellationTokenSource();
        var waiting = pair.Control.WhenLatentSignalAsync(abandoned.Token);
        Assert.False(waiting.IsCompleted);
        abandoned.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        var forTimer = pair.Control.WhenLatentSignalAsync(CancellationToken.None);
        Assert.False(forTimer.IsCompleted);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await forTimer.WaitAsync(TimeSpan.FromSeconds(20));
        // A fired timer is level-triggered: a later wait returns at once until the halt claims it.
        await pair.Control.WhenLatentSignalAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        pair.Control.ReadQuiescentHalt();

        var forCancel = pair.Control.WhenLatentSignalAsync(CancellationToken.None);
        Assert.False(forCancel.IsCompleted);
        pair.Control.Cancel();
        await forCancel.WaitAsync(TimeSpan.FromSeconds(20));
    }

    // ---- Validation and per-invocation state ------------------------------------------------------------------------------

    [Fact]
    public void A_latent_request_must_match_a_latent_wait_of_the_captured_workflow_and_each_invocation_keeps_its_own_scope()
    {
        var serial = harness.NewControl(Graph(firstMode: null));
        Assert.Throws<InvalidOperationException>(() => serial.Control.RegisterLatentWait(Request(), CancellationToken.None));

        var pair = harness.NewControl(Graph(waitInSecond: true), waitLimit: 2);
        Assert.Throws<InvalidOperationException>(() => pair.Control.RegisterLatentWait(Request("missing"), CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => pair.Control.RegisterLatentWait(Request("wait", 59_999), CancellationToken.None));
        var a = pair.Control.RegisterLatentWait(Request("wait", scope: "a/1"), CancellationToken.None);
        var b = pair.Control.RegisterLatentWait(Request("wait-second", scope: "b/2"), CancellationToken.None);
        Assert.NotEqual(a, b);
        Assert.Equal("a/1", pair.Control.LatentScopeForTest(a));
        Assert.Equal("b/2", pair.Control.LatentScopeForTest(b));
        // The limit counts parked waits: a third request is refused while two are parked.
        Assert.Throws<InvalidOperationException>(() => pair.Control.RegisterLatentWait(Request("wait"), CancellationToken.None));

        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => harness.NewControl(Graph()).Control.RegisterLatentWait(Request(), cancelled.Token));
        // Nothing was recorded for the refused requests.
        Assert.Equal(2, Count(pair.Store.Get(pair.Header.RunId)!, ExecutionEventKinds.WaitRequested));
    }

    [Fact]
    public void The_per_wait_maximum_and_the_cumulative_budget_apply_to_latent_waits_too()
    {
        var tight = harness.NewControl(Graph(milliseconds: 60_000), waits: new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), 4));
        Assert.Throws<InvalidOperationException>(() => tight.Control.RegisterLatentWait(Request("wait", 60_000), CancellationToken.None));
        var budget = harness.NewControl(Graph(waitInSecond: true, milliseconds: 60_000, secondMilliseconds: 60_000), waits: new(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(90), 4));
        budget.Control.RegisterLatentWait(Request("wait", 60_000), CancellationToken.None);
        Assert.Throws<InvalidOperationException>(() => budget.Control.RegisterLatentWait(Request("wait-second", 60_000), CancellationToken.None));
    }
}
