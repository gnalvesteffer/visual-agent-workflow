using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;
using static VisualAgentWorkflow.AgentFramework.Tests.LatentWaitHarness;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0081 increment 3b contract tests for shapes around a latent Wait: a Boolean Branch after the Wait, a Break reachable from a sibling
/// output, a data edge sourced at the Wait, the host cap of latent waits through <see cref="LocalWorkflowRuntime"/>.
/// </summary>
public sealed class LatentWaitShapeTests : IDisposable
{
    private readonly LatentWaitHarness harness = new();
    public void Dispose() => harness.Dispose();

    private static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) => new(new(from, fromPin), new(to, toPin), "execution");
    private static NodeDefinition Tool(string binding) => new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest(binding, new string('a', 64))) { McpArgumentsJson = "{}" };
    private static NodeDefinition LatentWait(long milliseconds = 60_000) => new(NodeTypes.Wait, "1.0.0") { Wait = new(milliseconds) { Mode = WorkflowWaitModes.Latent } };

    /// <summary>input -> Sequence[first, second]. first: [latent wait] -> Boolean Branch(decision) -> true/false tool -> merge -> output. second: demo.second -> output.</summary>
    private static WorkflowDefinition BranchAfterWait(bool decision)
    {
        var nodes = new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) },
            ["wait"] = LatentWait(),
            ["decision"] = new(NodeTypes.BooleanConstant, "1.0.0") { BooleanConstant = new(decision) },
            ["branch"] = new(NodeTypes.BooleanBranch, "1.0.0"),
            ["true-tool"] = Tool("demo.true"),
            ["false-tool"] = Tool("demo.false"),
            ["merge"] = new(NodeTypes.Merge, "1.0.0"),
            ["second-tool"] = Tool("demo.second"),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        };
        var execution = new Dictionary<string, ConnectionDefinition>
        {
            ["input-sequence"] = Exec("input", "then", "sequence", "execute"),
            ["sequence-first"] = Exec("sequence", "then.first", "wait", "execute"),
            ["wait-branch"] = Exec("wait", "then", "branch", "execute"),
            ["branch-true"] = Exec("branch", "true", "true-tool", "execute"),
            ["branch-false"] = Exec("branch", "false", "false-tool", "execute"),
            ["true-merge"] = Exec("true-tool", "then", "merge", "execute"),
            ["false-merge"] = Exec("false-tool", "then", "merge", "execute"),
            ["merge-output"] = Exec("merge", "then", "output", "execute"),
            ["sequence-second"] = Exec("sequence", "then.second", "second-tool", "execute"),
            ["second-output"] = Exec("second-tool", "then", "output", "execute")
        };
        var data = new Dictionary<string, ConnectionDefinition>
        {
            ["decision-branch"] = new(new("decision", "out"), new("branch", "condition"), "data"),
            ["true-merge-data"] = new(new("true-tool", "out"), new("merge", "in"), "data"),
            ["false-merge-data"] = new(new("false-tool", "out"), new("merge", "in"), "data")
        };
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "latent-branch", "input", nodes.ToImmutableSortedDictionary(), data.ToImmutableSortedDictionary())
        { ExecutionConnections = execution.ToImmutableSortedDictionary() };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_boolean_branch_after_a_latent_wait_selects_its_arm_only_after_the_wait_elapses_while_the_sibling_runs_during_it(bool decision)
    {
        var definition = BranchAfterWait(decision);
        Assert.Empty(WorkflowValidator.Validate(definition));
        Assert.True(Assert.Single(WorkflowWaitPlacement.LatentWaitVerdicts(definition)).Eligible);
        var broker = Instant();
        using var host = harness.StartHost(definition, broker);
        await harness.WaitRequested(host);
        var parked = await host.Store.WhenAsync(host.RunId, run => Index(run, ExecutionEventKinds.NodeCompleted, "second-tool") >= 0);
        // While parked the branch has not selected and neither arm has started; the sibling output has run.
        Assert.Equal(-1, Index(parked, ExecutionEventKinds.BranchSelected, "branch"));
        Assert.DoesNotContain(parked.Events, evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.NodeId is "true-tool" or "false-tool");

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.Terminal(host);
        var run = host.Store.Get(host.RunId)!;

        Assert.True(run.Status == "completed", Dump(run) + await host.Completion);
        Assert.True(Index(run, ExecutionEventKinds.WaitElapsed) < Index(run, ExecutionEventKinds.BranchSelected, "branch"));
        Assert.Equal(decision ? "demo.true" : "demo.false", broker.Started.Single(binding => binding != "demo.second"));
        Assert.Single(run.Events, evt => evt.Kind == ExecutionEventKinds.BranchSelected);
        AssertSettledExactlyOnce(run);
    }

    [Fact]
    public void A_break_reachable_from_a_sibling_output_makes_the_latent_wait_ineligible_so_a_break_never_runs_alongside_a_parked_wait()
    {
        var definition = Graph();
        var nodes = definition.Nodes.Add("break", new(NodeTypes.Break, "1.0.0"));
        var edges = definition.ExecutionConnections!.SetItem("second-output", Exec("second-tool", "then", "break", "execute"));

        var verdict = Assert.Single(WorkflowWaitPlacement.LatentWaitVerdicts(definition with { Nodes = nodes, ExecutionConnections = edges }));

        Assert.False(verdict.Eligible);
        Assert.Equal(WorkflowLatentWaitCodes.Nested, verdict.Code);
        Assert.True(Assert.Single(WorkflowWaitPlacement.LatentWaitVerdicts(definition)).Eligible);
    }

    [Fact]
    public void A_data_edge_sourced_at_a_latent_wait_is_refused_because_a_wait_has_no_data_output()
    {
        var definition = Graph();
        Assert.Empty(WorkflowValidator.Validate(definition));
        var withData = definition with
        {
            Connections = definition.Connections.Add("from-wait", new(new("wait", "out"), new("output", "in"), "data"))
        };

        var issues = WorkflowValidator.Validate(withData);

        Assert.NotEmpty(issues);
        Assert.Contains(issues, issue => issue.Message.Contains("wait", StringComparison.OrdinalIgnoreCase) || issue.Path.Contains("from-wait", StringComparison.Ordinal));
    }

    // ---- The host cap of latent waits, through LocalWorkflowRuntime ---------------------------------------------------------------

    /// <summary>input -> Sequence of four outputs, each a chain of latent Waits (counts given per output) -> output.</summary>
    private static WorkflowDefinition WaitChains(params int[] perOutput)
    {
        var outputs = perOutput.Select((_, index) => new SequenceOutputDescriptor("o" + index, "O" + index)).ToArray();
        var nodes = new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([.. outputs]) },
            ["output"] = new(NodeTypes.Output, "1.0.0")
        };
        var execution = new Dictionary<string, ConnectionDefinition> { ["input-sequence"] = Exec("input", "then", "sequence", "execute") };
        for (var chain = 0; chain < perOutput.Length; chain++)
        {
            var previous = ("sequence", SequenceOutputLimits.PinId("o" + chain));
            for (var step = 0; step < perOutput[chain]; step++)
            {
                var id = $"wait-{chain}-{step}";
                nodes[id] = LatentWait(1_000);
                execution[$"e-{id}"] = Exec(previous.Item1, previous.Item2, id, "execute");
                previous = (id, "then");
            }
            execution[$"e-out-{chain}"] = Exec(previous.Item1, previous.Item2, "output", "execute");
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "latent-chains", "input", nodes.ToImmutableSortedDictionary(),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
        { ExecutionConnections = execution.ToImmutableSortedDictionary() };
    }

    [Fact]
    public async Task Nine_latent_waits_are_refused_at_start_through_the_runtime_before_anything_is_recorded_and_eight_are_admitted_and_complete()
    {
        var options = new WorkflowWaitOptions(TimeSpan.FromHours(1), TimeSpan.FromHours(10), 4);
        var store = new SignalingStore(new FileRunJournal(harness.Directory));
        using var runtime = new LocalWorkflowRuntime(store, NullLogger<LocalWorkflowRuntime>.Instance, null, null, null, null, options, harness.Clock);
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var nine = WaitChains(3, 2, 2, 2);
            Assert.Empty(WorkflowValidator.Validate(nine));
            var refused = await Assert.ThrowsAsync<WorkflowWaitAdmissionException>(() => runtime.StartRunAsync(nine, "go"));
            Assert.Contains(refused.Issues, issue => issue.Code == "wait.latent.concurrent");
            Assert.Empty(store.List());

            var run = await runtime.StartRunAsync(WaitChains(2, 2, 2, 2), "go");
            await store.WhenAsync(run.Header.RunId, snapshot => Count(snapshot, ExecutionEventKinds.WaitRequested) >= 4);
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            await store.WhenAsync(run.Header.RunId, snapshot => Count(snapshot, ExecutionEventKinds.WaitRequested) >= 8);
            harness.Clock.Advance(TimeSpan.FromSeconds(1));
            var finished = await store.WhenAsync(run.Header.RunId, snapshot => snapshot.IsTerminal);
            Assert.True(finished.Status == "completed", Dump(finished));
            AssertSettledExactlyOnce(finished);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }
}
