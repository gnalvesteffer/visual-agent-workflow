using System.Collections.Concurrent;
using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Join activation-wide drain reachability (docs/blueprint-capability-matrix.md, Fork/Join row). Each test is gate-driven (no clocks):
/// branch Agents block on per-node gates and the test releases them in every order, waiting only for the executor-side return.
/// The duplicate-arrival race needs a second message for an already accepted branch; the validator tests pin that publicly valid
/// topologies cannot produce one, so these runtime tests characterize ordering on valid graphs rather than reproduce a defect.
/// </summary>
public sealed class ParallelJoinReachabilityTests
{
    private static readonly string[][] FlatOrders = Permutations(["a", "b", "c"]);
    // Agent Framework 1.26.0 advances a superstep only after every receiver finishes, so the inner Agents (one superstep deeper than
    // the side Agent) cannot even start while the side Agent is held. The side Agent is therefore released first (the documented
    // public nested-progress boundary, Decision 0076); the inner Agents then release in both orders.
    private static readonly string[][] NestedOrders = [["side", "inner-a", "inner-b", "nest"], ["side", "inner-b", "inner-a", "nest"]];

    public static IEnumerable<object[]> FlatCases() => FlatOrders.Select(order => new object[] { string.Join(",", order) });
    public static IEnumerable<object[]> NestedCases() => NestedOrders.Select(order => new object[] { string.Join(",", order) });

    [Theory]
    [MemberData(nameof(FlatCases))]
    public async Task Flat_join_completes_once_after_every_arrival_for_each_release_order(string order)
    {
        var gates = new GateExecutor();
        var events = new EventLog();
        var run = Run(FlatDefinition(), gates, events);
        foreach (var id in order.Split(',')) await gates.ReleaseAsync($"agent-{id}");
        await run;

        AssertJoinOnce(events, "join", expectedArrivals: 3, expectedOutputStarts: 1);
        Assert.Equal(3, gates.Calls.Count);
    }

    [Fact]
    public void Test_topologies_are_publicly_valid()
    {
        Assert.Empty(WorkflowValidator.Validate(FlatDefinition()));
        Assert.Empty(WorkflowValidator.Validate(NestedDefinition()));
    }

    [Theory]
    [MemberData(nameof(NestedCases))]
    public async Task Nested_joins_complete_once_in_owner_order_for_each_release_order(string order)
    {
        var gates = new GateExecutor();
        var events = new EventLog();
        var run = Run(NestedDefinition(), gates, events);
        foreach (var id in order.Split(',')) await gates.ReleaseAsync($"agent-{id}");
        await run;

        AssertJoinOnce(events, "inner-join", expectedArrivals: 2, expectedOutputStarts: 1);
        AssertJoinOnce(events, "join", expectedArrivals: 2, expectedOutputStarts: 1);
        var snapshot = events.Snapshot();
        var innerCompleted = snapshot.Single(evt => evt.Kind == ExecutionEventKinds.NodeCompleted && evt.NodeId == "inner-join");
        var outerCompleted = snapshot.Single(evt => evt.Kind == ExecutionEventKinds.NodeCompleted && evt.NodeId == "join");
        Assert.True(innerCompleted.Sequence < outerCompleted.Sequence);
    }

    [Fact]
    public async Task Sibling_failure_before_the_final_arrival_suppresses_the_join_and_output()
    {
        // Every valid branch sends exactly one message, so the final unique arrival is by construction the last message for the
        // activation: nothing admitted for it can still be in flight. Failing a sibling BEFORE the final arrival must suppress the Join.
        var gates = new GateExecutor(failNode: "agent-b");
        var events = new EventLog();
        var run = Run(FlatDefinition(), gates, events);
        await gates.ReleaseAsync("agent-a");
        await gates.ReleaseAsync("agent-b");
        await gates.ReleaseAsync("agent-c");
        await Assert.ThrowsAsync<InvalidOperationException>(() => run);

        Assert.DoesNotContain(events.Snapshot(), evt => evt.Kind == ExecutionEventKinds.NodeCompleted && evt.NodeId == "join");
        Assert.DoesNotContain(events.Snapshot(), evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.NodeId == "output");
    }

    [Theory]
    [InlineData("second-edge-to-join-pin", "parallel.join.inputs")]
    [InlineData("agent-fans-out-to-two-steps", "parallel.branch.path")]
    [InlineData("cross-branch-execution-edge", "parallel.branch.entry")]
    [InlineData("join-pin-of-another-branch", "parallel.join.inputs")]
    public void Topologies_that_could_deliver_two_messages_for_one_branch_are_rejected_by_validation(string mutation, string code)
    {
        var definition = FlatDefinition();
        var execution = definition.ExecutionConnections!;
        definition = definition with
        {
            ExecutionConnections = mutation switch
            {
                "second-edge-to-join-pin" => execution.Add("dup", Edge("agent-a", "out", "join", "branch.a")),
                "agent-fans-out-to-two-steps" => execution.Add("fan", Edge("agent-a", "out", "agent-b", "execute")),
                "cross-branch-execution-edge" => execution.Add("cross", Edge("anchor-a", "then", "agent-b", "execute")),
                _ => execution.SetItem("agent-b-join", Edge("agent-b", "out", "join", "branch.a"))
            }
        };

        Assert.Contains(WorkflowValidator.Validate(definition), issue => issue.Code == code);
    }

    [Fact]
    public void A_child_region_shared_by_two_owner_branches_is_rejected_by_validation()
    {
        var definition = NestedDefinition();
        var execution = definition.ExecutionConnections!.Add("side-into-inner", Edge("anchor-side", "then", "inner-fork", "execute"));

        Assert.Contains(WorkflowValidator.Validate(definition with { ExecutionConnections = execution }),
            issue => issue.Code is "parallel.nested.owner" or "parallel.branch.entry" or "parallel.branch.path");
    }

    private static async Task Run(WorkflowDefinition definition, GateExecutor gates, EventLog events)
    {
        var revision = WorkflowRevision.Create(definition, "join-reachability");
        await new WorkflowRunner(agents: gates)
            .ExecuteWithOutcomeAsync(Guid.NewGuid(), revision, "q", null, events.Record)
            .WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static void AssertJoinOnce(EventLog log, string joinId, int expectedArrivals, int expectedOutputStarts)
    {
        var events = log.Snapshot();
        var arrivals = events.Where(evt => evt.Kind == ExecutionEventKinds.ParallelJoinArrival && evt.NodeId == joinId).ToArray();
        var completed = events.Where(evt => evt.Kind == ExecutionEventKinds.NodeCompleted && evt.NodeId == joinId).ToArray();
        Assert.Equal(expectedArrivals, arrivals.Length);
        var join = Assert.Single(completed);
        Assert.All(arrivals, arrival => Assert.True(arrival.Sequence < join.Sequence));
        Assert.Equal(expectedOutputStarts, events.Count(evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.NodeId == "output"));
        Assert.Equal(ExecutionEventKinds.Completed, events[^1].Kind);
        Assert.Equal(events.Select(evt => evt.Sequence).OrderBy(value => value), events.Select(evt => evt.Sequence));
    }

    private static string[][] Permutations(string[] items) => items.Length == 1
        ? [items]
        : items.SelectMany((item, index) => Permutations(items.Where((_, other) => other != index).ToArray())
            .Select(rest => (string[])[item, .. rest])).ToArray();

    private static WorkflowDefinition FlatDefinition()
    {
        var branches = ImmutableArray.Create("a", "b", "c")
            .Select(id => new ParallelBranchDescriptor(id, id, $"anchor-{id}")).ToImmutableArray();
        var nodes = BaseNodes("fork", branches);
        var execution = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("input-fork", Edge("input", "then", "fork", "execute"))
            .Add("join-output", Edge("join", "then", "output", "execute"));
        foreach (var branch in branches)
        {
            nodes = AddBranch(nodes, "fork", branch).Add($"agent-{branch.Id}", AgentNode(branch.Id));
            execution = execution
                .Add($"fork-{branch.Id}", Edge("fork", $"branch.{branch.Id}", branch.AnchorNodeId, "execute"))
                .Add($"anchor-{branch.Id}-agent", Edge(branch.AnchorNodeId, "then", $"agent-{branch.Id}", "execute"))
                .Add($"agent-{branch.Id}-join", Edge($"agent-{branch.Id}", "out", "join", $"branch.{branch.Id}"));
        }
        return Finish(nodes, execution);
    }

    /// <summary>Outer fork {nest, side}; the nest branch holds an inner fork {inner-a, inner-b} whose join feeds the outer join.</summary>
    private static WorkflowDefinition NestedDefinition()
    {
        var outer = ImmutableArray.Create(new ParallelBranchDescriptor("nest", "nest", "anchor-nest"),
            new ParallelBranchDescriptor("side", "side", "anchor-side"));
        var inner = ImmutableArray.Create(new ParallelBranchDescriptor("ia", "ia", "anchor-ia"),
            new ParallelBranchDescriptor("ib", "ib", "anchor-ib"));
        var nodes = BaseNodes("fork", outer);
        nodes = AddBranch(AddBranch(nodes, "fork", outer[0]), "fork", outer[1])
            .Add("inner-fork", new(NodeTypes.ParallelFork, "1.0.0") { ParallelFork = new(inner) })
            .Add("inner-join", new(NodeTypes.ParallelJoin, "1.0.0") { ParallelJoin = new("inner-fork", ["ia", "ib"]) });
        foreach (var branch in inner) nodes = AddBranch(nodes, "inner-fork", branch).Add($"agent-inner-{branch.Id[1]}", AgentNode(branch.Id));
        nodes = nodes.Add("agent-side", AgentNode("side")).Add("agent-nest", AgentNode("nest"));
        var execution = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("input-fork", Edge("input", "then", "fork", "execute"))
            .Add("fork-nest", Edge("fork", "branch.nest", "anchor-nest", "execute"))
            .Add("fork-side", Edge("fork", "branch.side", "anchor-side", "execute"))
            .Add("nest-inner", Edge("anchor-nest", "then", "inner-fork", "execute"))
            .Add("inner-ia", Edge("inner-fork", "branch.ia", "anchor-ia", "execute"))
            .Add("inner-ib", Edge("inner-fork", "branch.ib", "anchor-ib", "execute"))
            .Add("ia-agent", Edge("anchor-ia", "then", "agent-inner-a", "execute"))
            .Add("ib-agent", Edge("anchor-ib", "then", "agent-inner-b", "execute"))
            .Add("ia-join", Edge("agent-inner-a", "out", "inner-join", "branch.ia"))
            .Add("ib-join", Edge("agent-inner-b", "out", "inner-join", "branch.ib"))
            .Add("inner-join-nest", Edge("inner-join", "then", "agent-nest", "execute"))
            .Add("nest-join", Edge("agent-nest", "out", "join", "branch.nest"))
            .Add("side-agent", Edge("anchor-side", "then", "agent-side", "execute"))
            .Add("side-join", Edge("agent-side", "out", "join", "branch.side"))
            .Add("join-output", Edge("join", "then", "output", "execute"));
        return Finish(nodes, execution);
    }

    private static ImmutableSortedDictionary<string, NodeDefinition> BaseNodes(string forkId, ImmutableArray<ParallelBranchDescriptor> branches) =>
        ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add(forkId, new(NodeTypes.ParallelFork, "1.0.0") { ParallelFork = new(branches) })
            .Add("join", new(NodeTypes.ParallelJoin, "1.0.0") { ParallelJoin = new(forkId, branches.Select(branch => branch.Id).ToImmutableArray()) })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" });

    private static ImmutableSortedDictionary<string, NodeDefinition> AddBranch(
        ImmutableSortedDictionary<string, NodeDefinition> nodes, string forkId, ParallelBranchDescriptor branch) =>
        nodes.SetItem(branch.AnchorNodeId, new(NodeTypes.ParallelBranch, "1.0.0") { ParallelBranch = new(forkId, branch.Id) });

    private static NodeDefinition AgentNode(string label) => new(NodeTypes.Agent, "1.0.0", Agent: new("test.gate", null, label, []));

    private static WorkflowDefinition Finish(ImmutableSortedDictionary<string, NodeDefinition> nodes,
        ImmutableSortedDictionary<string, ConnectionDefinition> execution) =>
        new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "join-reachability", "input", nodes,
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("join-json", new(new("join", "out"), new("output", "in"), "data")))
        { ExecutionConnections = execution };

    private static ConnectionDefinition Edge(string source, string sourcePort, string target, string targetPort) =>
        new(new(source, sourcePort), new(target, targetPort), "execution");

    private sealed class EventLog
    {
        private readonly List<ExecutionEvent> events = [];
        public ValueTask Record(ExecutionEvent evt) { lock (events) events.Add(evt); return ValueTask.CompletedTask; }
        public ExecutionEvent[] Snapshot() { lock (events) return [.. events]; }
    }

    private sealed class GateExecutor(string? failNode = null) : IAgentNodeExecutor
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> gates = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> returned = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> started = new();
        public ConcurrentBag<string> Calls { get; } = [];

        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([new("test.gate", "Gate", "test", true)]);

        private static TaskCompletionSource Slot(ConcurrentDictionary<string, TaskCompletionSource> map, string id) =>
            map.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public async Task ReleaseAsync(string nodeId)
        {
            try { await Slot(started, nodeId).Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { throw new TimeoutException($"{nodeId} never started; calls: {string.Join(",", Calls)}"); }
            Slot(gates, nodeId).TrySetResult();
            await Slot(returned, nodeId).Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task<string> ExecuteAsync(NodeInvocationContext invocation, string input, CancellationToken cancellationToken = default)
        {
            Calls.Add(invocation.NodeId);
            Slot(started, invocation.NodeId).TrySetResult();
            try
            {
                await Slot(gates, invocation.NodeId).Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                if (invocation.NodeId == failNode) throw new InvalidOperationException("Gate fixture failure.");
                return $"{input}:{invocation.NodeId}";
            }
            finally { Slot(returned, invocation.NodeId).TrySetResult(); }
        }
    }
}
