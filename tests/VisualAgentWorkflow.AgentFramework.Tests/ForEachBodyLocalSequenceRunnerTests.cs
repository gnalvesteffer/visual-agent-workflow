using System.Collections.Concurrent;
using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, "Slice (b) enablement review", increment 3: on the internal test seam only, a For Each over three
/// items runs its body-local Sequence barrier once per item. The plan comes from
/// <c>StructuredActivationGraphPlan.TryCreateForBodyLocalSequenceBarrier</c> and the route wiring from
/// <c>SequenceDispatchEdgeTable.CreateBodyLocal</c>. Production validation and the public runner still refuse the shape.
/// </summary>
public sealed class ForEachBodyLocalSequenceRunnerTests
{
    private static readonly string[] PassScopes = ["each/1", "each/2", "each/3"];

    /// <summary>The unblocker 4 barrier graph over three items; the first route's result is the run's output.</summary>
    internal static WorkflowDefinition ThreeItemBarrierWorkflow()
    {
        var definition = SequenceBodyLocalBarrierEdgeTableTests.BarrierWorkflow();
        return definition with
        {
            Nodes = definition.Nodes.SetItem("items", new(NodeTypes.ArrayLiteral, "1.0.0")
            {
                ArrayLiteral = new(WorkflowDataTypes.String, "[\"ab\",\"cd\",\"ef\"]")
            }),
            Connections = definition.Connections.Add("result", new(new("step-a", "out"), new("output", "in"), "data"))
        };
    }

    private sealed class Probe
    {
        public ConcurrentQueue<ExecutionEvent> Events { get; } = new();
        public ConcurrentQueue<string> Unscoped { get; } = new();
        public ConcurrentQueue<string> Admitted { get; } = new();
        public WorkflowDispatchAdmissionOwner? Admission { get; set; }
        public WorkflowRunner.StructuredActivationFrameOwner? FrameOwner { get; set; }
    }

    private static async Task<(WorkflowExecutionResult Result, Probe Probe)> RunOnSeamAsync()
    {
        var probe = new Probe();
        var bodyTargets = new HashSet<string>(StringComparer.Ordinal)
        {
            "sequence", "step-a", "step-b", SequenceDispatchEdgeTable.CollectorId
        };
        var result = await new WorkflowRunner().ExecuteBodyLocalSequenceBarrierProofAsync(Guid.NewGuid(),
            WorkflowRevision.CreateProofOnly(ThreeItemBarrierWorkflow(), "for-each-sequence-barrier-seam"), "input",
            evt => { probe.Events.Enqueue(evt); return ValueTask.CompletedTask; },
            onAdmitted: ticket =>
            {
                probe.Admitted.Enqueue(ticket.TargetNodeId);
                if (bodyTargets.Contains(ticket.TargetNodeId) && !PassScopes.Any(scope =>
                        probe.Admission!.OutstandingIn(scope).Contains($"{ticket.TargetNodeId}:Admitted")))
                    probe.Unscoped.Enqueue(ticket.TargetNodeId);
            },
            ownerProbe: owner => probe.Admission = owner,
            frameOwnerProbe: owner => probe.FrameOwner = owner);
        return (result, probe);
    }

    [Fact]
    public async Task A_for_each_over_three_items_runs_its_body_local_sequence_once_per_item_in_its_own_pass_scope()
    {
        var (result, probe) = await RunOnSeamAsync();
        var events = probe.Events.OrderBy(evt => evt.Sequence).ToArray();

        Assert.False(result.Failed, string.Join(",", events.Select(evt => evt.Kind)));
        Assert.Equal(ExecutionEventKinds.Completed, events[^1].Kind);
        // The last pass's first route reverses "ef"; the Output reads it after the For Each completes.
        Assert.Equal("fe", result.Output);

        // Three Sequence invocations, one per item, each with its own invocation id and pass scope, in item order.
        var started = events.Where(evt => evt.Kind == ExecutionEventKinds.SequenceStarted).ToArray();
        Assert.Equal(PassScopes, started.Select(evt => evt.ScopeId ?? "").ToArray());
        Assert.Equal(3, started.Select(evt => evt.InvocationId).Distinct().Count());
        foreach (var (scope, invocation) in started.Select(evt => (evt.ScopeId!, evt.InvocationId)))
        {
            var lifecycle = events.Where(evt => evt.InvocationId == invocation && evt.Kind.StartsWith("sequence.", StringComparison.Ordinal))
                .ToArray();
            Assert.All(lifecycle, evt => Assert.Equal(scope, evt.ScopeId));
            Assert.Equal(ExecutionEventKinds.SequenceCompleted, lifecycle[^1].Kind);
            // Routes are dispatched in output order, and both complete before the invocation completes.
            Assert.Equal(["first-a", "second-b"], lifecycle
                .Where(evt => evt.Kind == ExecutionEventKinds.SequenceOutputDispatched)
                .Select(evt => evt.ConnectionId ?? "").ToArray());
            Assert.Equal(2, lifecycle.Count(evt => evt.Kind == ExecutionEventKinds.SequenceOutputCompleted));
        }

        // Each pass: the iteration starts, its Sequence completes, then the next iteration (or the stop) follows.
        int IndexOf(Func<ExecutionEvent, bool> match) => Array.FindIndex(events, evt => match(evt));
        for (var pass = 0; pass < 3; pass++)
        {
            var scope = PassScopes[pass];
            var iterationStarted = IndexOf(evt => evt.Kind == ExecutionEventKinds.LoopIterationStarted && evt.ScopeId == scope);
            var sequenceCompleted = IndexOf(evt => evt.Kind == ExecutionEventKinds.SequenceCompleted && evt.ScopeId == scope);
            var iterationCompleted = IndexOf(evt => evt.Kind == ExecutionEventKinds.LoopIterationCompleted && evt.ScopeId == scope);
            Assert.True(iterationStarted >= 0 && iterationStarted < sequenceCompleted && sequenceCompleted < iterationCompleted,
                $"pass {scope}: started {iterationStarted}, sequence {sequenceCompleted}, completed {iterationCompleted}");
            var next = pass < 2
                ? IndexOf(evt => evt.Kind == ExecutionEventKinds.LoopIterationStarted && evt.ScopeId == PassScopes[pass + 1])
                : IndexOf(evt => evt.Kind == ExecutionEventKinds.LoopStopped);
            Assert.True(iterationCompleted < next, $"pass {scope} completed at {iterationCompleted}, next at {next}");
        }
        Assert.Contains("array-exhausted", events.Single(evt => evt.Kind == ExecutionEventKinds.LoopStopped).Data);

        // Each item reaches both routes of its own pass.
        string[] RouteResults(string node) => events
            .Where(evt => evt.Kind == ExecutionEventKinds.NodeCompleted && evt.NodeId == node)
            .Select(evt => evt.ScopeId ?? "").ToArray();
        Assert.Equal(PassScopes, RouteResults("step-a"));
        Assert.Equal(PassScopes, RouteResults("step-b"));

        // Passive playback reads one completed snapshot per pass invocation.
        Assert.True(SequenceEvidence.TryReconstructScopedPlayback(events, out var snapshots));
        Assert.Equal(PassScopes, snapshots.Select(snapshot => snapshot.ScopeId ?? "").ToArray());
        Assert.All(snapshots, snapshot => Assert.Equal("completed", snapshot.Status));
    }

    [Fact]
    public async Task Each_barrier_iteration_is_charged_one_pass_plus_one_per_output_and_its_work_is_pass_scoped()
    {
        var (result, probe) = await RunOnSeamAsync();

        Assert.False(result.Failed);
        var owner = probe.FrameOwner!;
        Assert.Equal(3, owner.Plan!.ChargedPassesPerIteration("each"));
        // Three items at 1 + 2 outputs each.
        Assert.Equal(9, owner.RunBudget.Reservation.BodyPassesUsed);
        Assert.Equal(3, owner.LoopActivations);
        // Every ticket into the Sequence, its routes and its collector was admitted in a pass scope, and all settled.
        Assert.Contains(SequenceDispatchEdgeTable.CollectorId, probe.Admitted);
        Assert.Empty(probe.Unscoped);
        Assert.Empty(probe.Admission!.Outstanding());
    }

    [Fact]
    public async Task Production_validation_and_runners_still_refuse_the_same_definition_before_any_event()
    {
        var definition = ThreeItemBarrierWorkflow();
        Assert.Contains(WorkflowValidator.Validate(definition), issue =>
            issue.Code == "foreach.sequence.unsupported" && issue.Path == "nodes.each");
        Assert.Empty(WorkflowValidator.ValidateBodyLocalSequenceBarrierCandidate(definition));
        var revision = WorkflowRevision.CreateProofOnly(definition, "for-each-sequence-barrier-production");

        var events = new List<ExecutionEvent>();
        var failure = await Assert.ThrowsAnyAsync<ArgumentException>(() => new WorkflowRunner().ExecuteWithOutcomeAsync(
            Guid.NewGuid(), revision, "input", null, evt => { events.Add(evt); return ValueTask.CompletedTask; }));
        Assert.Contains("foreach.sequence.unsupported", failure.Message, StringComparison.Ordinal);
        Assert.Empty(events);

        // The pass-scope admission seam without the barrier path still validates and refuses too.
        var seamFailure = await Assert.ThrowsAnyAsync<ArgumentException>(() => new WorkflowRunner()
            .ExecuteWithProductionDispatchAdmissionProofAsync(Guid.NewGuid(), revision, "input", _ => { },
                evt => { events.Add(evt); return ValueTask.CompletedTask; }, sequencePassScopeId: "each/1"));
        Assert.Contains("foreach.sequence.unsupported", seamFailure.Message, StringComparison.Ordinal);
        Assert.Empty(events);

        // With validation skipped, the Sequence route still refuses the iterator before run.started.
        var routeFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => new WorkflowRunner()
            .ExecuteSequenceBranchDecisionEvidenceProofAsync(Guid.NewGuid(), revision, "input",
                evt => { events.Add(evt); return ValueTask.CompletedTask; }));
        Assert.Contains("For Each 'each' cannot run in a Sequence graph", routeFailure.Message, StringComparison.Ordinal);
        Assert.Empty(events);
    }

    [Fact]
    public async Task The_barrier_seam_refuses_a_definition_that_is_not_a_body_local_barrier_candidate()
    {
        // A route node outside the internal allowlist (a Wait) is refused before any event.
        var definition = ThreeItemBarrierWorkflow();
        definition = definition with { Nodes = definition.Nodes.SetItem("step-b", new(NodeTypes.Wait, "1.0.0")) };
        var events = new List<ExecutionEvent>();

        var failure = await Assert.ThrowsAnyAsync<ArgumentException>(() => new WorkflowRunner()
            .ExecuteBodyLocalSequenceBarrierProofAsync(Guid.NewGuid(),
                WorkflowRevision.CreateProofOnly(definition, "for-each-sequence-barrier-invalid"), "input",
                evt => { events.Add(evt); return ValueTask.CompletedTask; }));

        Assert.Contains("foreach.sequence-barrier.route-node", failure.Message, StringComparison.Ordinal);
        Assert.Empty(events);
    }
}
