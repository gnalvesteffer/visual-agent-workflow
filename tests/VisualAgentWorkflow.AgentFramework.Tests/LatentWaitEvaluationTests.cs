#pragma warning disable CS0618 // Test-only runner seams (Decision 0081 increment 2b): the tests are their only legitimate user.
using System.Collections.Concurrent;
using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0081, latent Wait increment 2b. The latent-Wait closure is evaluated once per root run, before the run starts, and the
/// result is shared with child runs and For Each bodies; the predicate fails closed for a child the closure could not inspect.
/// </summary>
public sealed class LatentWaitEvaluationTests
{
    /// <summary>
    /// A wait gate that also declares the latent capability. Increment 3b: the runner refuses a definition whose closure cannot be inspected
    /// (it may hide a latent Wait) unless the gate is latent-capable, exactly as <see cref="WorkflowLatentWaits.CanRun"/> decides. The tests that
    /// exercise an unverified child through the segmented loop therefore run on a latent-capable gate; none of its latent members is ever reached
    /// because those definitions hold no latent Wait of their own.
    /// </summary>
    private sealed class WaitCapableGate : IWorkflowExecutionGate, IWorkflowWaitGate, IWorkflowLatentWaitGate
    {
        public int MaximumConcurrentWaits => 1;
        public ValueTask WaitForBoundaryAsync(string? nextNodeId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask WaitAsync(WorkflowWaitRequest request, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public Guid RegisterLatentWait(WorkflowWaitRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public WorkflowLatentHalt ReadQuiescentHalt() => throw new NotSupportedException();
        public Task WhenLatentSignalAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask ResumeLatentWaitAsync(Guid waitId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void SettleLatentWaits(WorkflowLatentSettlement reason) { }
    }

    private static WorkflowDefinition Baseline(string workflowId) => new("1.0", workflowId, "input",
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        }.ToImmutableSortedDictionary(StringComparer.Ordinal),
        new Dictionary<string, ConnectionDefinition>
        {
            ["edge"] = new(new("input", "out"), new("output", "in"), "data")
        }.ToImmutableSortedDictionary(StringComparer.Ordinal));

    private static WorkflowDefinition WithCall(WorkflowDefinition parent, NodeDefinition call) =>
        GraphEditing.InsertNodeAfter(parent, "input", "out", call);

    private static NodeDefinition PinnedCall(WorkflowRevision child) => new(NodeTypes.WorkflowCall, "1.0.0")
    {
        WorkflowCall = new(child.Definition.WorkflowId, child.RevisionId, 1, child.ContentHash, child.Definition)
    };

    private static Task<WorkflowExecutionResult> Run(WorkflowRunner runner, WorkflowRevision revision, string input = "hello") =>
        runner.ExecuteWithOutcomeAsync(Guid.NewGuid(), revision, input, null, _ => ValueTask.CompletedTask);

    [Fact]
    public async Task A_run_with_a_pinned_child_evaluates_the_closure_once_and_the_child_run_does_not_analyse_again()
    {
        var child = WorkflowRevision.Create(WorkflowEditing.InsertAfter(Baseline("child"), "input", NodeTypes.Uppercase), "test");
        var parent = WorkflowRevision.Create(WithCall(Baseline("parent"), PinnedCall(child)), "test");
        var runner = new WorkflowRunner();

        var result = await Run(runner, parent);

        Assert.Equal("HELLO", result.Output);
        Assert.Equal(1, runner.SharedLatentWaitScan.Evaluations);
        Assert.Equal(0, runner.SegmentedRunLoopEntries);
    }

    [Fact]
    public void A_child_is_seeded_clear_only_by_a_parent_already_known_clear()
    {
        // The seeding shortcut applies only to a clear parent: a parent that fails closed gives its children no free pass.
        var scan = new WorkflowRunner.LatentWaitScan();
        var plain = Baseline("plain");
        var other = Baseline("other");
        scan.SeedChild(plain, other);
        Assert.Equal(0, scan.Evaluations);

        Assert.False(scan.MayContain(plain));
        scan.SeedChild(plain, other);
        Assert.False(scan.MayContain(other));
        Assert.Equal(1, scan.Evaluations);
    }

    [Fact]
    public async Task Every_For_Each_iteration_reuses_the_one_evaluation()
    {
        var runner = new WorkflowRunner(agents: new ForEachExecutionTests.RecordingAgent());
        var revision = WorkflowRevision.Create(ForEachExecutionTests.Workflow(WorkflowDataTypes.String, "[\"a\",\"b\",\"c\"]"), "for-each");

        var result = await Run(runner, revision, "start");

        Assert.False(result.Failed);
        Assert.Equal(1, runner.SharedLatentWaitScan.Evaluations);
    }

    [Fact]
    public async Task Repeated_body_runs_of_one_definition_share_the_one_evaluation()
    {
        // The per-item entry a For Each proof coordinator calls once per iteration: the body definition is evaluated once, not per item.
        var runner = new WorkflowRunner(null, new WorkflowRunnerTests.EchoNestedAgentExecutor());
        var body = WorkflowRevision.CreateProofOnly(WorkflowRunnerTests.Revision().Definition, "test");

        for (var item = 0; item < 3; item++)
        {
            var outcome = await runner.ExecuteBodyForActivationProofAsync(Guid.NewGuid(), body, "item-" + item, null,
                _ => ValueTask.CompletedTask, allowNestedForksProof: true);
            Assert.NotEqual(WorkflowBodyProofDisposition.Failed, outcome.Disposition);
        }

        Assert.Equal(1, runner.SharedLatentWaitScan.Evaluations);
    }

    [Fact]
    public void A_definition_without_a_wait_node_never_computes_wait_bounds()
    {
        var bounds = WorkflowWaitClosure.BoundsComputations;
        var analyses = WorkflowWaitClosure.Analyses;

        Assert.False(new WorkflowRunner.LatentWaitScan().MayContain(WorkflowRunnerTests.Revision().Definition));

        Assert.Equal(bounds, WorkflowWaitClosure.BoundsComputations);
        Assert.Equal(analyses + 1, WorkflowWaitClosure.Analyses);
    }

    [Fact]
    public async Task The_closure_is_evaluated_before_the_run_starts()
    {
        var started = 0;
        var observedAtEvaluation = -1;
        var runner = new WorkflowRunner
        {
            SharedLatentWaitScan = new()
            {
                // Give a run that was already started plenty of time to reach its first node while the evaluation is in progress.
                BeforeEvaluate = _ => { Thread.Sleep(250); observedAtEvaluation = Volatile.Read(ref started); }
            }
        };

        await runner.ExecuteAfterNodeStartGateProofAsync(Guid.NewGuid(), WorkflowRunnerTests.Revision(), "hello", null,
            _ => ValueTask.CompletedTask, (_, _) => { Interlocked.Increment(ref started); return ValueTask.CompletedTask; });

        Assert.Equal(0, observedAtEvaluation);
        Assert.True(started > 0);
    }

    private static async Task<(string Terminal, string[] Events, int Started, int Entries)> RunMalformedAsync(WorkflowDefinition definition, bool force)
    {
        var events = new ConcurrentQueue<string>();
        var started = 0;
        var runner = new WorkflowRunner(null, new WorkflowRunnerTests.EchoNestedAgentExecutor()) { ForceSegmentedRunLoop = force };
        string terminal;
        try
        {
            var outcome = await runner.ExecuteBodyForActivationProofAsync(Guid.NewGuid(), WorkflowRevision.CreateProofOnly(definition, "test"),
                "x", null, evt => { events.Enqueue(evt.Kind + ":" + evt.NodeId); return ValueTask.CompletedTask; },
                gate: new WaitCapableGate(), allowNestedForksProof: true,
                afterNodeStarted: (_, _) => { Interlocked.Increment(ref started); return ValueTask.CompletedTask; });
            terminal = "result:" + outcome.Disposition;
        }
        catch (Exception error)
        {
            terminal = "throw:" + error.GetType().Name;
        }
        await Task.Delay(50);
        return (terminal, [.. events], Volatile.Read(ref started), runner.SegmentedRunLoopEntries);
    }

    [Fact]
    public async Task A_malformed_definition_fails_as_before_and_starts_nothing()
    {
        var wait = WaitExecutionTests.WaitWorkflow(1_000);
        // Terminals recorded from the pre-change runner: a null execution edge fails the run before any node event; a null node entry
        // throws a NullReferenceException out of the run.
        var nullEdge = await RunMalformedAsync(wait with { ExecutionConnections = wait.ExecutionConnections!.Add("bad", null!) }, force: false);
        var nullNode = await RunMalformedAsync(wait with { Nodes = wait.Nodes.Add("ghost", null!) }, force: false);

        Assert.Equal("result:Failed", nullEdge.Terminal);
        Assert.Empty(nullEdge.Events);
        Assert.Equal(0, nullEdge.Started);
        Assert.Equal(0, nullEdge.Entries);
        Assert.Equal("throw:NullReferenceException", nullNode.Terminal);
        Assert.Empty(nullNode.Events);
        Assert.Equal(0, nullNode.Started);
    }

    [Fact]
    public async Task An_evaluation_that_throws_fails_the_run_before_anything_starts_and_is_not_memoised()
    {
        var started = 0;
        var attempts = 0;
        var scan = new WorkflowRunner.LatentWaitScan
        {
            BeforeEvaluate = _ => { if (Interlocked.Increment(ref attempts) == 1) throw new InvalidOperationException("analysis failed"); }
        };
        var runner = new WorkflowRunner { SharedLatentWaitScan = scan };
        var events = new ConcurrentQueue<string>();

        var failure = await Record.ExceptionAsync(() => runner.ExecuteAfterNodeStartGateProofAsync(Guid.NewGuid(), WorkflowRunnerTests.Revision(),
            "hello", null, evt => { events.Enqueue(evt.Kind); return ValueTask.CompletedTask; },
            (_, _) => { Interlocked.Increment(ref started); return ValueTask.CompletedTask; }));
        await Task.Delay(100);

        // Whatever terminal the run reports, no node began: the evaluation happened before RunStreamingAsync registered anything.
        Assert.Equal(0, Volatile.Read(ref started));
        Assert.DoesNotContain(ExecutionEventKinds.NodeStarted, events);
        Assert.True(failure is not null || events.Contains(ExecutionEventKinds.Failed), "The run neither threw nor reported failure.");
        // The failed evaluation left no memo: the same runner evaluates again and runs.
        var again = await runner.ExecuteWithOutcomeAsync(Guid.NewGuid(), WorkflowRunnerTests.Revision(), "hello", null, _ => ValueTask.CompletedTask);
        Assert.False(again.Failed);
        Assert.Equal(2, scan.Evaluations);
    }

    private static WorkflowDefinition UnverifiedParent()
    {
        var call = new NodeDefinition(NodeTypes.WorkflowCall, "1.0.0")
        {
            WorkflowCall = new("child", Guid.NewGuid(), 1, "hash", null!)
        };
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

    [Fact]
    public void An_unverified_child_makes_the_runner_predicate_fail_closed_while_a_plain_definition_stays_clear()
    {
        Assert.True(WorkflowRunner.HasLatentWait(UnverifiedParent()));
        Assert.False(WorkflowLatentWaits.Contains(UnverifiedParent()));
        Assert.False(WorkflowRunner.HasLatentWait(Baseline("plain")));
    }

    [Fact]
    public async Task A_run_with_an_unverified_child_takes_the_segmented_loop_and_behaves_as_the_forced_loop_does()
    {
        var automatic = await RunMalformedAsync(UnverifiedParent(), force: false);
        var forced = await RunMalformedAsync(UnverifiedParent(), force: true);

        // The closure cannot inspect the child, so the fail-closed predicate alone selects the segmented loop (no seam).
        Assert.True(automatic.Entries >= 1, "The unverified definition never entered the segmented loop.");
        Assert.True(forced.Entries >= 1);
        Assert.Equal(forced.Terminal, automatic.Terminal);
        Assert.Equal(forced.Events.Order(StringComparer.Ordinal), automatic.Events.Order(StringComparer.Ordinal));
    }
}
