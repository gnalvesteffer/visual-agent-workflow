using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0081, "Sequence output Wait: branch and reconciliation coverage (2026-12-03)". A Wait on one arm of a Boolean Branch
/// inside a Sequence output validates through the branchable Sequence path allowlist; these tests run it through the validated
/// production entry. Shares the host, store and journal helpers of <see cref="SequenceOutputWaitFactsTests"/>.
/// </summary>
public sealed partial class SequenceOutputWaitFactsTests
{
    /// <summary>
    /// input -> Sequence[first, second]. first: Boolean Branch(decision). true arm: [wait] -> demo.true -> merge;
    /// false arm: demo.false -> merge; merge -> output. second: demo.second -> output.
    /// </summary>
    private static WorkflowDefinition BranchGraph(bool decision, bool waitOnTrueArm = true, long milliseconds = 60_000)
    {
        var nodes = new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) },
            ["decision"] = new(NodeTypes.BooleanConstant, "1.0.0") { BooleanConstant = new(decision) },
            ["branch"] = new(NodeTypes.BooleanBranch, "1.0.0"),
            ["true-tool"] = Tool("demo.true"),
            ["false-tool"] = Tool("demo.false"),
            ["merge"] = new(NodeTypes.Merge, "1.0.0"),
            ["second-tool"] = Tool("demo.second"),
            ["output"] = new(NodeTypes.Output, "1.0.0"),
            ["wait"] = new(NodeTypes.Wait, "1.0.0") { Wait = new(milliseconds) }
        };
        var armHead = (string arm) => (arm == "true") == waitOnTrueArm ? "wait" : arm + "-tool";
        var execution = new Dictionary<string, ConnectionDefinition>
        {
            ["input-sequence"] = Exec("input", "then", "sequence", "execute"),
            ["sequence-first"] = Exec("sequence", "then.first", "branch", "execute"),
            ["branch-true"] = Exec("branch", "true", armHead("true"), "execute"),
            ["branch-false"] = Exec("branch", "false", armHead("false"), "execute"),
            ["true-merge"] = Exec("true-tool", "then", "merge", "execute"),
            ["false-merge"] = Exec("false-tool", "then", "merge", "execute"),
            ["merge-output"] = Exec("merge", "then", "output", "execute"),
            ["sequence-second"] = Exec("sequence", "then.second", "second-tool", "execute"),
            ["second-output"] = Exec("second-tool", "then", "output", "execute"),
            ["wait-tool"] = Exec("wait", "then", waitOnTrueArm ? "true-tool" : "false-tool", "execute")
        };
        var data = new Dictionary<string, ConnectionDefinition>
        {
            ["decision-branch"] = new(new("decision", "out"), new("branch", "condition"), "data"),
            ["true-merge-data"] = new(new("true-tool", "out"), new("merge", "in"), "data"),
            ["false-merge-data"] = new(new("false-tool", "out"), new("merge", "in"), "data")
        };
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "sequence-output-wait-branch", "input",
            nodes.ToImmutableSortedDictionary(), data.ToImmutableSortedDictionary())
        {
            ExecutionConnections = execution.ToImmutableSortedDictionary()
        };
    }

    private static string[] StartedTools(GateBroker broker)
    {
        lock (broker.Started) return [.. broker.Started];
    }

    [Fact]
    public void A_wait_on_one_arm_of_a_boolean_branch_in_a_sequence_output_validates_and_names_the_sequence()
    {
        foreach (var decision in new[] { true, false })
        {
            var definition = BranchGraph(decision);
            Assert.Empty(WorkflowValidator.Validate(definition));
            Assert.Equal(["sequence"], WorkflowWaitPlacement.SequencesWithWaitingOutputs(definition).ToArray());
            Assert.Equal("sequence.outputs.sequential", Assert.Single(WorkflowValidator.Notes(definition)).Code);
            Assert.NotNull(WorkflowRevision.Create(definition, "test"));
        }
    }

    [Fact]
    public async Task A_wait_on_the_taken_branch_elapses_then_the_branch_continues_and_only_then_the_second_output_starts()
    {
        var broker = Instant();
        using var host = StartHost(BranchGraph(true), broker);
        await WaitRequested(host);
        await Task.Delay(200);
        var pending = host.Store.Get(host.RunId)!;
        Assert.Contains(pending.Events, evt => evt.Kind == ExecutionEventKinds.BranchSelected && evt.NodeId == "branch");
        Assert.Empty(StartedTools(broker));
        Assert.Empty(OutputEvents(pending, ExecutionEventKinds.SequenceOutputDispatched, "second"));
        Assert.DoesNotContain(pending.Events, evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.NodeId is "true-tool" or "second-tool");

        clock.Advance(TimeSpan.FromMinutes(1));
        await Terminal(host);
        var run = host.Store.Get(host.RunId)!;

        Assert.Equal("completed", run.Status);
        Assert.Equal(["demo.true", "demo.second"], StartedTools(broker));
        var requested = Assert.Single(run.Events, evt => evt.Kind == ExecutionEventKinds.WaitRequested);
        Assert.Null(requested.ScopeId);
        Assert.Equal("wait", requested.NodeId);
        Assert.Equal(60_000L, Payload(requested).GetProperty("bound").GetProperty("cumulativeRequestedMilliseconds").GetInt64());
        Assert.False(Payload(requested).TryGetProperty("sequenceLineage", out _));
        var activated = run.Events.Single(evt => evt.Kind == ExecutionEventKinds.ExecutionActivated && evt.NodeId == "wait");
        Assert.Equal("first", Payload(activated).GetProperty("sequenceLineage").GetProperty("OutputId").GetString());
        Assert.Equal(activated.InvocationId, requested.InvocationId);
        var events = run.Events.ToList();
        var firstCompleted = events.IndexOf(OutputEvents(run, ExecutionEventKinds.SequenceOutputCompleted, "first").Single());
        var secondDispatched = events.IndexOf(OutputEvents(run, ExecutionEventKinds.SequenceOutputDispatched, "second").Single());
        Assert.True(Index(run, ExecutionEventKinds.BranchSelected, "branch") < Index(run, ExecutionEventKinds.WaitRequested));
        Assert.True(Index(run, ExecutionEventKinds.WaitElapsed) < Index(run, ExecutionEventKinds.NodeStarted, "true-tool"));
        Assert.True(firstCompleted < secondDispatched);
        Assert.DoesNotContain(run.Events, evt => evt.NodeId == "false-tool" && evt.Kind == ExecutionEventKinds.NodeStarted);
        Assert.True(SequenceEvidence.TryReconstructPlayback(run.Events, out var playback));
        Assert.Equal("completed", playback!.Status);
        Assert.All(playback.Outputs, output => Assert.Equal("completed", output.State));
        AssertSettledExactlyOnce(run);
        Assert.Empty(WorkflowWorkEvidence.Read(run).UnresolvedWork);
    }

    [Fact]
    public async Task A_wait_on_the_not_taken_branch_never_registers_and_does_not_delay_the_second_output()
    {
        var broker = Instant();
        using var host = StartHost(BranchGraph(false), broker);
        await Terminal(host);
        var run = host.Store.Get(host.RunId)!;

        // The clock was never advanced, so any registered wait would still be pending.
        Assert.Equal("completed", run.Status);
        Assert.Equal(0, Count(run, ExecutionEventKinds.WaitRequested));
        Assert.DoesNotContain(run.Events, evt => evt.Kind.StartsWith("wait.", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Events, evt => evt.NodeId == "wait" && evt.Kind is ExecutionEventKinds.NodeStarted or ExecutionEventKinds.ExecutionActivated);
        Assert.Equal(["demo.false", "demo.second"], StartedTools(broker));
        var events = run.Events.ToList();
        Assert.True(events.IndexOf(OutputEvents(run, ExecutionEventKinds.SequenceOutputCompleted, "first").Single()) <
                    events.IndexOf(OutputEvents(run, ExecutionEventKinds.SequenceOutputDispatched, "second").Single()));
        Assert.True(SequenceEvidence.TryReconstructPlayback(run.Events, out var playback));
        Assert.Equal("completed", playback!.Status);
    }

    [Fact]
    public async Task Stop_during_a_branch_wait_settles_the_wait_once_cancels_the_output_and_skips_the_second()
    {
        var broker = Instant();
        using var host = StartHost(BranchGraph(true), broker);
        await WaitRequested(host);

        host.Control.Cancel();
        await Terminal(host);
        await host.Completion;
        clock.Advance(TimeSpan.FromHours(1));
        var run = host.Store.Get(host.RunId)!;

        Assert.Equal("cancelled", run.Status);
        Assert.Equal(1, Count(run, ExecutionEventKinds.WaitCancelled));
        Assert.Equal(0, Count(run, ExecutionEventKinds.WaitElapsed));
        AssertSettledExactlyOnce(run);
        Assert.Empty(StartedTools(broker));
        Assert.Single(OutputEvents(run, ExecutionEventKinds.SequenceOutputCancelled, "first"));
        Assert.Empty(OutputEvents(run, ExecutionEventKinds.SequenceOutputDispatched, "second"));
        Assert.Single(OutputEvents(run, ExecutionEventKinds.SequenceOutputSkipped, "second"));
        Assert.Equal(1, Count(run, ExecutionEventKinds.SequenceCancelled));
        Assert.True(SequenceEvidence.TryReconstructPlayback(run.Events, out var playback));
        Assert.Equal("cancelled", playback!.Status);
        Assert.Empty(WorkflowWorkEvidence.Read(run).UnresolvedWork);
    }

    [Fact]
    public async Task Pause_during_a_branch_wait_is_acknowledged_with_nothing_executing_and_resume_completes_the_branch_and_later_output()
    {
        var broker = Instant();
        using var host = StartHost(BranchGraph(true), broker);
        await WaitRequested(host);

        host.Control.RequestPause();
        var paused = await host.Store.WhenAsync(host.RunId, run => run.Events.Any(evt => evt.Kind == ExecutionEventKinds.Paused));
        Assert.Empty(StartedTools(broker));
        Assert.Empty(OutputEvents(paused, ExecutionEventKinds.SequenceOutputDispatched, "second"));

        clock.Advance(TimeSpan.FromMinutes(1));
        var held = await host.Store.WhenAsync(host.RunId, run => Count(run, ExecutionEventKinds.WaitElapsed) == 1);
        Assert.False(held.IsTerminal);
        // The branch continuation sits behind the pause boundary.
        Assert.DoesNotContain(held.Events, evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.NodeId == "true-tool");

        host.Control.Resume();
        await Terminal(host);
        var run = host.Store.Get(host.RunId)!;
        Assert.Equal("completed", run.Status);
        Assert.Equal(["demo.true", "demo.second"], StartedTools(broker));
        AssertSettledExactlyOnce(run);
    }

    [Fact]
    public async Task A_restart_with_an_unsettled_sequence_output_wait_reconciles_as_unresolved_non_resumable_work()
    {
        // The journal prefix is produced by the real runner (branch Wait inside a Sequence output), then copied to a fresh store
        // as a crashed process would leave it, and the restart sweep runs over it. No wait settlement is ever recorded.
        using var host = StartHost(BranchGraph(true), Instant());
        await WaitRequested(host);
        var pending = host.Store.Get(host.RunId)!;
        var restartDirectory = directory + "-restart";
        try
        {
            var revision = WorkflowRevision.Create(BranchGraph(true), "test");
            var journal = new FileRunJournal(restartDirectory);
            var copy = journal.Create(revision, "hello");
            foreach (var evt in pending.Events)
                journal.Append(evt with { RunId = copy.Header.RunId, RevisionId = copy.Header.RevisionId });
            journal.MarkUnfinishedAsInterrupted();

            var restarted = new FileRunJournal(restartDirectory).Get(copy.Header.RunId)!;
            Assert.Equal("interrupted", restarted.Status);
            Assert.DoesNotContain(restarted.Events, evt => evt.Kind is ExecutionEventKinds.WaitElapsed or ExecutionEventKinds.WaitCancelled or ExecutionEventKinds.WaitInterrupted);
            var waitId = Payload(pending.Events.Single(evt => evt.Kind == ExecutionEventKinds.WaitRequested)).GetProperty("waitId").GetGuid();
            var invocation = pending.Events.Single(evt => evt.Kind == ExecutionEventKinds.WaitRequested).InvocationId;
            var reconciliation = WorkflowRunReconciliation.Assess(restarted, null);
            Assert.Equal(RunRecoveryDisposition.UnresolvedWork, reconciliation.Disposition);
            Assert.False(reconciliation.CanResume);
            var work = reconciliation.UnresolvedWork.Single(item => item.CallId == waitId);
            Assert.Equal(UnresolvedWorkKind.Node, work.Kind);
            Assert.Equal("wait", work.NodeId);
            Assert.Equal(invocation, work.InvocationId);
        }
        finally
        {
            if (Directory.Exists(restartDirectory)) Directory.Delete(restartDirectory, true);
        }
    }
}
