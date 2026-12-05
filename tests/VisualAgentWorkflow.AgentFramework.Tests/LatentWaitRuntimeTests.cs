using Microsoft.Agents.AI.Workflows;
using VisualAgentWorkflow.Core;
using Xunit;
using static VisualAgentWorkflow.AgentFramework.WorkflowRunner;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0081 increment 3: the runner's latent side (the run-local runtime and the segment loop) driven with a scripted gate, scripted streams and a
/// recording send, so each guarantee is observed without a framework run: a response is built only for a parked wait's own observed request and is
/// sent once, never after stop or close, never mid-stream; a halt with waits parked never selects an output; an unconsumed response faults.
/// </summary>
public sealed class LatentWaitRuntimeTests
{
    private static WorkflowLatentHalt H(Guid[] due, int pending, bool stopping) => new(due, pending, stopping);
    private static GraphMessage Text(string text) => new(text, "node", "out");
    private static WorkflowEvent Out(GraphMessage message) => new WorkflowOutputEvent(message, "node");

    private static async IAsyncEnumerable<WorkflowEvent> Script(IEnumerable<WorkflowEvent> events)
    {
        foreach (var evt in events)
        {
            yield return evt;
            await Task.Yield();
        }
    }

    /// <summary>A gate whose halts are scripted. Every call is recorded in order so ordering assertions are exact.</summary>
    private sealed class ScriptedGate(params WorkflowLatentHalt[] halts) : IWorkflowLatentWaitGate
    {
        private readonly Queue<WorkflowLatentHalt> script = new(halts);
        public List<string> Calls { get; } = [];
        public int MaximumConcurrentWaits => 4;
        public Func<CancellationToken, Task> OnSignal { get; set; } = _ => Task.CompletedTask;
        public Guid RegisterLatentWait(WorkflowWaitRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public WorkflowLatentHalt ReadQuiescentHalt()
        {
            lock (Calls) Calls.Add("halt");
            return script.Count > 0 ? script.Dequeue() : H([], 0, false);
        }
        public async Task WhenLatentSignalAsync(CancellationToken cancellationToken)
        {
            lock (Calls) Calls.Add("signal");
            await OnSignal(cancellationToken);
        }
        public ValueTask ResumeLatentWaitAsync(Guid waitId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void SettleLatentWaits(WorkflowLatentSettlement reason) { lock (Calls) Calls.Add("settle:" + reason); }
    }

    private static (LatentWaitRuntime Runtime, Guid Id, string Key, ExternalRequest Request) Parked(ScriptedGate gate, string node = "wait", Guid? parkedId = null)
    {
        var runtime = new LatentWaitRuntime(gate, ["wait", "other"]);
        var id = parkedId ?? Guid.NewGuid();
        var key = id.ToString("N");
        runtime.RegisterParked(key, node);
        var request = ExternalRequest.Create(runtime.PortFor(node), new LatentWaitPortRequest(key), key);
        runtime.ObserveRequest(request);
        return (runtime, id, key, request);
    }

    // ---- A response is built only for the parked wait's own observed request, and only once ----------------------------------

    [Fact]
    public void A_response_is_built_only_for_a_parked_wait_whose_own_request_the_stream_showed()
    {
        var gate = new ScriptedGate();
        var (runtime, _, key, request) = Parked(gate);

        var response = runtime.BuildResponse(key);
        Assert.Equal(key, response.RequestId);
        Assert.Equal(request.PortInfo.PortId, response.PortInfo.PortId);

        Assert.Throws<InvalidOperationException>(() => runtime.BuildResponse(Guid.NewGuid().ToString("N")));           // unknown wait
        var unobserved = Guid.NewGuid().ToString("N");
        runtime.RegisterParked(unobserved, "wait");
        Assert.Throws<InvalidOperationException>(() => runtime.BuildResponse(unobserved));                             // request never observed
        var misrouted = Guid.NewGuid().ToString("N");
        runtime.RegisterParked(misrouted, "wait");
        runtime.ObserveRequest(ExternalRequest.Create(runtime.PortFor("other"), new LatentWaitPortRequest(misrouted), misrouted));
        Assert.Throws<InvalidOperationException>(() => runtime.BuildResponse(misrouted));                              // wrong port
        Assert.Throws<InvalidOperationException>(() => runtime.RegisterParked(key, "wait"));                           // duplicate registration
    }

    [Fact]
    public async Task A_duplicate_claim_or_an_unknown_wait_never_reaches_the_send()
    {
        var sent = new List<string>();
        ValueTask Send(ExternalResponse response) { sent.Add(response.RequestId); return ValueTask.CompletedTask; }

        // An id the runtime never parked: refused before any send.
        var unknownGate = new ScriptedGate(H([Guid.NewGuid()], 0, false));
        var (unknown, _, _, _) = Parked(unknownGate);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await unknown.SendDueAsync(Send, CancellationToken.None, CancellationToken.None));
        Assert.Empty(sent);
        Assert.Equal(0, unknown.SendCount);

        // The same id claimed twice: the first is sent, the second is refused before the send.
        var id = Guid.NewGuid();
        var duplicateGate = new ScriptedGate(H([id], 0, false), H([id], 0, false));
        var (duplicate, _, key, _) = Parked(duplicateGate, parkedId: id);
        Assert.True(await duplicate.SendDueAsync(Send, CancellationToken.None, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await duplicate.SendDueAsync(Send, CancellationToken.None, CancellationToken.None));
        Assert.Equal([key], sent);
        Assert.Equal(1, duplicate.SendCount);
    }

    // ---- Nothing is sent after stop, after close or while nothing is due --------------------------------------------------

    [Fact]
    public async Task A_stopping_halt_never_sends_and_a_closed_runtime_never_sends_even_for_a_due_wait()
    {
        var sent = 0;
        ValueTask Send(ExternalResponse _) { sent++; return ValueTask.CompletedTask; }

        var stoppingGate = new ScriptedGate(H([], 0, true));
        var (stopping, _, _, _) = Parked(stoppingGate);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stopping.SendDueAsync(Send, CancellationToken.None, CancellationToken.None));

        var id = Guid.NewGuid();
        var dueGate = new ScriptedGate(H([id], 0, false));
        var (closed, _, _, _) = Parked(dueGate, parkedId: id);
        await closed.CloseAsync();
        // A late send after dispose would throw inside the framework; the liveness check ends the loop quietly and the gate is not even read.
        Assert.False(await closed.SendDueAsync(Send, CancellationToken.None, CancellationToken.None));

        Assert.Equal(0, sent);
        Assert.DoesNotContain("halt", dueGate.Calls);
    }

    [Fact]
    public async Task With_nothing_due_the_loop_awaits_the_next_signal_and_sends_when_a_timer_makes_a_wait_due()
    {
        var id = Guid.NewGuid();
        var gate = new ScriptedGate(H([], 1, false), H([], 1, false), H([id], 0, false));
        var (runtime, _, key, _) = Parked(gate, parkedId: id);
        var sent = new List<string>();

        Assert.True(await runtime.SendDueAsync(r => { sent.Add(r.RequestId); return ValueTask.CompletedTask; }, CancellationToken.None, CancellationToken.None));

        Assert.Equal(["halt", "signal", "halt", "signal", "halt"], gate.Calls);
        Assert.Equal([key], sent);
    }

    [Fact]
    public async Task A_pending_halt_with_no_parked_wait_faults_instead_of_waiting_forever()
    {
        var gate = new ScriptedGate(H([], 0, false));
        var (runtime, _, _, _) = Parked(gate);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await runtime.SendDueAsync(_ => ValueTask.CompletedTask, CancellationToken.None, CancellationToken.None));

        Assert.Contains("no latent Wait owns", error.Message, StringComparison.Ordinal);
    }

    // ---- The segment loop -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_mid_run_halt_never_selects_an_output_or_reports_a_missing_one_and_the_final_segment_decides()
    {
        var id = Guid.NewGuid();
        var gate = new ScriptedGate(H([id], 0, false));
        var runtime = new LatentWaitRuntime(gate, ["wait"]);
        var key = id.ToString("N");
        runtime.RegisterParked(key, "wait");
        var request = ExternalRequest.Create(runtime.PortFor("wait"), new LatentWaitPortRequest(key), key);
        var segments = new Queue<WorkflowEvent[]>([[new RequestInfoEvent(request), Out(Text("sibling"))], [Out(Text("final"))]]);
        var statuses = new Queue<RunStatus>([RunStatus.PendingRequests, RunStatus.Idle]);
        var sent = new List<string>();

        var (output, activationBreak) = await ConsumeLatentSegmentsAsync(runtime, () => Script(segments.Dequeue()),
            () => ValueTask.FromResult(statuses.Dequeue()), response =>
            {
                sent.Add(response.RequestId);
                runtime.Consume(response.RequestId); // the continuation consumed it
                return ValueTask.CompletedTask;
            }, CancellationToken.None, CancellationToken.None);

        Assert.Equal("final", output!.Text);
        Assert.Null(activationBreak);
        Assert.Equal([key], sent);
        Assert.Empty(segments);
        // Settlement of whatever is still parked happens exactly once, last, with the neutral reason.
        Assert.Equal("settle:RunEnded", gate.Calls[^1]);
    }

    [Fact]
    public async Task A_run_that_goes_idle_with_nothing_pending_falls_through_after_one_segment_and_sends_nothing()
    {
        var gate = new ScriptedGate();
        var runtime = new LatentWaitRuntime(gate, ["wait"]);
        var segments = 0;

        var (output, _) = await ConsumeLatentSegmentsAsync(runtime, () => { segments++; return Script([Out(Text("only"))]); },
            () => ValueTask.FromResult(RunStatus.Idle), _ => throw new InvalidOperationException("nothing may be sent"), CancellationToken.None, CancellationToken.None);

        Assert.Equal("only", output!.Text);
        Assert.Equal(1, segments);
        Assert.Equal(["settle:RunEnded"], gate.Calls);
    }

    [Fact]
    public async Task A_response_that_nothing_consumed_faults_the_run_at_the_next_halt()
    {
        var id = Guid.NewGuid();
        var gate = new ScriptedGate(H([id], 0, false));
        var runtime = new LatentWaitRuntime(gate, ["wait"]);
        var key = id.ToString("N");
        runtime.RegisterParked(key, "wait");
        var request = ExternalRequest.Create(runtime.PortFor("wait"), new LatentWaitPortRequest(key), key);
        var segments = new Queue<WorkflowEvent[]>([[new RequestInfoEvent(request)], []]);
        var statuses = new Queue<RunStatus>([RunStatus.PendingRequests, RunStatus.Idle]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await ConsumeLatentSegmentsAsync(runtime,
            () => Script(segments.Dequeue()), () => ValueTask.FromResult(statuses.Dequeue()), _ => ValueTask.CompletedTask, CancellationToken.None, CancellationToken.None));

        Assert.Contains("no continuation consumed it", error.Message, StringComparison.Ordinal);
        Assert.Equal([key], runtime.SentUnconsumed.ToArray());
        Assert.Equal("settle:SiblingFailed", gate.Calls[^1]);
    }

    [Fact]
    public async Task A_failure_in_a_segment_settles_the_parked_waits_with_the_sibling_failure_reason_and_a_cancel_with_the_cancel_reason()
    {
        var cause = new InvalidOperationException("boom");
        var failing = new ScriptedGate();
        var failingRuntime = new LatentWaitRuntime(failing, ["wait"]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await ConsumeLatentSegmentsAsync(failingRuntime,
            () => Script([new WorkflowErrorEvent(cause)]), () => ValueTask.FromResult(RunStatus.PendingRequests), _ => ValueTask.CompletedTask,
            CancellationToken.None, CancellationToken.None));
        Assert.Same(cause, error.InnerException);
        Assert.Equal(["settle:SiblingFailed"], failing.Calls);

        using var cancel = new CancellationTokenSource();
        var cancelled = new ScriptedGate();
        var cancelledRuntime = new LatentWaitRuntime(cancelled, ["wait"]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ConsumeLatentSegmentsAsync(cancelledRuntime,
            () => { cancel.Cancel(); return Script([Out(Text("a")), Out(Text("b"))]); }, () => ValueTask.FromResult(RunStatus.PendingRequests), _ => ValueTask.CompletedTask,
            CancellationToken.None, cancel.Token));
        Assert.Equal(["settle:Cancelled"], cancelled.Calls);
    }

    [Fact]
    public async Task A_break_output_in_any_segment_wins_over_an_ordinary_output()
    {
        var id = Guid.NewGuid();
        var gate = new ScriptedGate(H([id], 0, false));
        var runtime = new LatentWaitRuntime(gate, ["wait"]);
        var key = id.ToString("N");
        runtime.RegisterParked(key, "wait");
        var request = ExternalRequest.Create(runtime.PortFor("wait"), new LatentWaitPortRequest(key), key);
        var broke = new GraphMessage("broke", "break", "out", ActivationBreakRequest: new("break", Guid.NewGuid(), "each/1"));
        var segments = new Queue<WorkflowEvent[]>([[new RequestInfoEvent(request), Out(broke)], [Out(Text("late"))]]);
        var statuses = new Queue<RunStatus>([RunStatus.PendingRequests, RunStatus.Idle]);

        var (output, activationBreak) = await ConsumeLatentSegmentsAsync(runtime, () => Script(segments.Dequeue()), () => ValueTask.FromResult(statuses.Dequeue()),
            response => { runtime.Consume(response.RequestId); return ValueTask.CompletedTask; }, CancellationToken.None, CancellationToken.None);

        Assert.Null(output);
        Assert.Equal("broke", activationBreak!.Text);
    }
}
