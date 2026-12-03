using System.Collections.Concurrent;
using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070 increment D (characterization): a failing or host-cancelled For Each item leaves the production dispatch
/// owner quiescent (every admitted ticket settled) and no later item is admitted.
/// </summary>
public sealed class ForEachFailureSettlementTests
{
    private sealed class Agent(string? failOn, string? blockOn) : IAgentNodeExecutor
    {
        public ConcurrentQueue<string> Inputs { get; } = new();
        public TaskCompletionSource BlockedStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([]);
        public async Task<string> ExecuteAsync(NodeInvocationContext invocation, string input, CancellationToken cancellationToken = default)
        {
            Inputs.Enqueue(input);
            if (input == failOn) throw new InvalidOperationException("scripted failure");
            if (input == blockOn)
            {
                BlockedStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return input;
        }
    }

    private static WorkflowDefinition Workflow()
    {
        var nodes = new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"a\",\"b\",\"c\"]") },
            ["each"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String },
            ["body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["agent"] = new(NodeTypes.Agent, "1.0.0", Agent: new("fixture", null, "Process", [])),
            ["done"] = new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("done") },
            ["output"] = new(NodeTypes.Output, "1.0.0")
        };
        var data = new Dictionary<string, ConnectionDefinition>
        {
            ["items-each"] = new(new("items", "out"), new("each", "array"), "data"),
            ["item-agent"] = new(new("each", "item"), new("agent", "in"), "data"),
            ["result"] = new(new("done", "out"), new("output", "in"), "data")
        };
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "for-each-settle", "input",
            nodes.ToImmutableSortedDictionary(), data.ToImmutableSortedDictionary())
        {
            ExecutionConnections = new Dictionary<string, ConnectionDefinition>
            {
                ["start"] = new(new("input", "then"), new("each", "execute"), "execution"),
                ["body-start"] = new(new("each", "body"), new("body", "execute"), "execution"),
                ["process"] = new(new("body", "then"), new("agent", "execute"), "execution"),
                ["return"] = new(new("agent", "out"), new("each", "feedback"), "execution"),
                ["complete"] = new(new("each", "completed"), new("output", "execute"), "execution")
            }.ToImmutableSortedDictionary()
        };
    }

    private static (Task<WorkflowExecutionResult> Run, List<ExecutionEvent> Events, Func<WorkflowDispatchAdmissionOwner> Owner) Start(
        Agent agent, CancellationToken token)
    {
        var events = new List<ExecutionEvent>();
        WorkflowDispatchAdmissionOwner? owner = null;
        var run = new WorkflowRunner(agents: agent).ExecuteWithProductionDispatchAdmissionProofAsync(Guid.NewGuid(),
            WorkflowRevision.Create(Workflow(), "for-each-settle"), "go", _ => { },
            evt => { lock (events) events.Add(evt); return ValueTask.CompletedTask; }, token, created => owner = created);
        return (run, events, () => owner!);
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    public async Task A_failing_item_leaves_the_owner_quiescent_and_admits_no_later_item(int attempt)
    {
        _ = attempt;
        var agent = new Agent("b", null);
        var (run, events, owner) = Start(agent, default);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => run.WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Equal(["a", "b"], agent.Inputs);
        owner().EnsureQuiescent();
        lock (events)
        {
            Assert.Single(events, e => e.Kind == ExecutionEventKinds.NodeFailed && e.NodeId == "agent" && e.ScopeId == "each/2");
            Assert.DoesNotContain(events, e => e.ScopeId == "each/3");
            Assert.DoesNotContain(events, e => e.Kind == ExecutionEventKinds.LoopStopped);
        }
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    public async Task A_host_cancel_mid_item_leaves_the_owner_quiescent_and_admits_no_later_item(int attempt)
    {
        _ = attempt;
        var agent = new Agent(null, "b");
        using var cancellation = new CancellationTokenSource();
        var (run, events, owner) = Start(agent, cancellation.Token);
        await agent.BlockedStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Equal(["a", "b"], agent.Inputs);
        owner().EnsureQuiescent();
        lock (events)
        {
            Assert.Single(events, e => e.Kind == ExecutionEventKinds.NodeCancelled && e.NodeId == "agent" && e.ScopeId == "each/2");
            Assert.Single(events, e => e.Kind == ExecutionEventKinds.Cancelled && e.NodeId is null);
            Assert.DoesNotContain(events, e => e.ScopeId == "each/3");
        }
    }
}
