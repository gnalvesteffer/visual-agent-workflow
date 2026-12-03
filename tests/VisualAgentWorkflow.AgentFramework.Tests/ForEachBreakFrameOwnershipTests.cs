using System.Collections.Concurrent;
using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Frame ownership after a Break (Decision 0070, public gate review). A Break ends its own For Each only, and everything
/// downstream of that For Each continues in the frame that owns it: the enclosing pass for a nested loop, the root for a
/// top-level loop. The assertions are on scope ids, which are the recorded frame parent chain, so a Break that left the
/// continuation in its own pass frame or climbed one frame too far is caught here rather than only by outcome counts.
/// </summary>
public sealed class ForEachBreakFrameOwnershipTests
{
    private sealed class RecordingAgent : IAgentNodeExecutor
    {
        public ConcurrentQueue<string> Inputs { get; } = new();
        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([new("fixture", "Fixture", "fixture", false)]);
        public Task<string> ExecuteAsync(NodeInvocationContext invocation, string input, CancellationToken cancellationToken = default)
        {
            Inputs.Enqueue(input);
            return Task.FromResult(input);
        }
    }

    /// <summary>
    /// Outer For Each over [x,y,z]. Each outer pass: Break when the outer item contains <paramref name="outerBreakOn"/>,
    /// else an inner For Each over [1,2,3] whose body breaks on "2" and otherwise runs `work`; the inner `completed` path
    /// runs `after` and returns to the outer loop. The outer `completed` path runs Output.
    /// </summary>
    private static WorkflowDefinition Workflow(string outerBreakOn)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("outer-items", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"x\",\"y\",\"z\"]") })
            .Add("inner-items", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"1\",\"2\",\"3\"]") })
            .Add("outer", new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String })
            .Add("inner", new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String })
            .Add("outer-body", new(NodeTypes.LoopBody, "1.0.0"))
            .Add("inner-body", new(NodeTypes.LoopBody, "1.0.0"))
            .Add("outer-cond", new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", outerBreakOn) })
            .Add("outer-break", new(NodeTypes.Break, "1.0.0"))
            .Add("inner-cond", new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", "2") })
            .Add("inner-break", new(NodeTypes.Break, "1.0.0"))
            .Add("text", new(NodeTypes.TextConcat, "1.0.0"))
            .Add("work", new(NodeTypes.Agent, "1.0.0", Agent: new("fixture", null, "Work", [])))
            .Add("after", new(NodeTypes.Agent, "1.0.0", Agent: new("fixture", null, "After", [])))
            .Add("done-text", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("done") })
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("outer-array", new(new("outer-items", "out"), new("outer", "array"), "data"))
            .Add("inner-array", new(new("inner-items", "out"), new("inner", "array"), "data"))
            .Add("outer-item-cond", new(new("outer", "item"), new("outer-cond", "in"), "data"))
            .Add("inner-item-cond", new(new("inner", "item"), new("inner-cond", "in"), "data"))
            .Add("outer-item-text", new(new("outer", "item"), new("text", "left"), "data"))
            .Add("inner-item-text", new(new("inner", "item"), new("text", "right"), "data"))
            .Add("text-work", new(new("text", "out"), new("work", "in"), "data"))
            .Add("outer-item-after", new(new("outer", "item"), new("after", "in"), "data"))
            .Add("result", new(new("done-text", "out"), new("output", "in"), "data"));
        var execution = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("start", new(new("input", "then"), new("outer", "execute"), "execution"))
            .Add("outer-start", new(new("outer", "body"), new("outer-body", "execute"), "execution"))
            .Add("outer-decide", new(new("outer-body", "then"), new("outer-cond", "execute"), "execution"))
            .Add("outer-stop", new(new("outer-cond", "true"), new("outer-break", "execute"), "execution"))
            .Add("enter-inner", new(new("outer-cond", "false"), new("inner", "execute"), "execution"))
            .Add("inner-start", new(new("inner", "body"), new("inner-body", "execute"), "execution"))
            .Add("inner-decide", new(new("inner-body", "then"), new("inner-cond", "execute"), "execution"))
            .Add("inner-stop", new(new("inner-cond", "true"), new("inner-break", "execute"), "execution"))
            .Add("inner-work", new(new("inner-cond", "false"), new("work", "execute"), "execution"))
            .Add("inner-return", new(new("work", "out"), new("inner", "feedback"), "execution"))
            .Add("inner-done", new(new("inner", "completed"), new("after", "execute"), "execution"))
            .Add("outer-return", new(new("after", "out"), new("outer", "feedback"), "execution"))
            .Add("complete", new(new("outer", "completed"), new("output", "execute"), "execution"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "for-each-break-frames", "input", nodes, data)
        {
            ExecutionConnections = execution
        };
    }

    private static async Task<(RecordingAgent Agent, List<ExecutionEvent> Events)> RunAsync(string outerBreakOn)
    {
        var definition = Workflow(outerBreakOn);
        WorkflowValidator.ThrowIfInvalid(definition);
        var agent = new RecordingAgent();
        var events = new List<ExecutionEvent>();
        var result = await new WorkflowRunner(agents: agent).ExecuteWithOutcomeAsync(Guid.NewGuid(),
            WorkflowRevision.Create(definition, "for-each-break-frames"), "start", null,
            evt => { lock (events) events.Add(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(result.Failed);
        return (agent, events);
    }

    private static string[] Scopes(IEnumerable<ExecutionEvent> events, string nodeId, string kind) =>
        [.. events.Where(evt => evt.NodeId == nodeId && evt.Kind == kind).Select(evt => evt.ScopeId ?? "<root>")];

    [Fact]
    public async Task An_inner_break_hands_the_continuation_and_the_next_outer_item_the_right_frames()
    {
        var (agent, events) = await RunAsync(outerBreakOn: "never");

        Assert.Equal(["x1", "x", "y1", "y", "z1", "z"], agent.Inputs);
        lock (events)
        {
            // The inner Break ended each inner loop at item 2; the node after the inner loop ran in its outer pass, once per outer item.
            Assert.Equal(["outer/1", "outer/2", "outer/3"], Scopes(events, "after", ExecutionEventKinds.NodeStarted));
            Assert.Equal(["outer/1", "outer/2", "outer/3"], Scopes(events, "after", ExecutionEventKinds.NodeCompleted));
            // Each outer item gets its own inner passes, parented by that outer pass.
            Assert.Equal(["outer/1/inner/1", "outer/1/inner/2", "outer/2/inner/1", "outer/2/inner/2", "outer/3/inner/1", "outer/3/inner/2"],
                Scopes(events, "inner", ExecutionEventKinds.LoopIterationStarted));
            // The inner loop stopped by Break in the pass that broke, and that pass is closed in its own scope.
            Assert.Equal(["outer/1/inner/2", "outer/2/inner/2", "outer/3/inner/2"],
                events.Where(evt => evt.Kind == ExecutionEventKinds.LoopStopped && evt.NodeId == "inner").Select(evt => evt.ScopeId ?? "<root>"));
            Assert.All(events.Where(evt => evt.Kind == ExecutionEventKinds.LoopIterationCompleted && evt.NodeId == "inner" &&
                evt.Data!.Contains("\"outcome\":\"break\"")), evt => Assert.Matches("^outer/[123]/inner/2$", evt.ScopeId!));
            // The outer loop was not stopped by the inner Break: all three outer items ran, then it exhausted its array.
            Assert.Equal(["outer/1", "outer/2", "outer/3"], Scopes(events, "outer", ExecutionEventKinds.LoopIterationStarted));
            var outerStop = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.LoopStopped && evt.NodeId == "outer");
            Assert.Contains("array-exhausted", outerStop.Data);
            Assert.Equal("outer/3", outerStop.ScopeId);
            // The outer completed path is a root continuation.
            Assert.All(events.Where(evt => evt.NodeId == "output" && evt.Kind is ExecutionEventKinds.NodeStarted or ExecutionEventKinds.NodeCompleted),
                evt => Assert.Null(evt.ScopeId));
        }
    }

    [Fact]
    public async Task A_break_in_the_outer_body_outside_the_inner_loop_stops_the_outer_loop_and_continues_at_the_root()
    {
        var (agent, events) = await RunAsync(outerBreakOn: "y");

        Assert.Equal(["x1", "x"], agent.Inputs);
        lock (events)
        {
            Assert.Equal(["outer/1", "outer/2"], Scopes(events, "outer", ExecutionEventKinds.LoopIterationStarted));
            // Item y broke before entering the inner loop; item z was never admitted.
            Assert.Equal(["outer/1/inner/1", "outer/1/inner/2"], Scopes(events, "inner", ExecutionEventKinds.LoopIterationStarted));
            Assert.Equal(["outer/1"], Scopes(events, "after", ExecutionEventKinds.NodeStarted));
            var stops = events.Where(evt => evt.Kind == ExecutionEventKinds.LoopStopped).ToArray();
            Assert.Equal(["inner", "outer"], stops.Select(evt => evt.NodeId));
            Assert.Equal(["outer/1/inner/2", "outer/2"], stops.Select(evt => evt.ScopeId ?? "<root>"));
            Assert.Contains("\"reason\":\"break\"", stops[1].Data);
            Assert.Equal(["outer/1", "outer/2"], Scopes(events, "outer", ExecutionEventKinds.LoopIterationCompleted));
            // Output ran once, in the root scope, and nothing ran in a pass scope after the outer Break.
            Assert.Equal(["<root>"], Scopes(events, "output", ExecutionEventKinds.NodeCompleted));
            // The Break node itself settles in the pass it broke; everything after it is a root continuation.
            var breakDone = events.FindIndex(evt => evt.Kind == ExecutionEventKinds.NodeCompleted && evt.NodeId == "outer-break");
            Assert.Equal("outer/2", events[breakDone].ScopeId);
            Assert.All(events.Skip(breakDone + 1).Where(evt => evt.NodeId is not null), evt => Assert.Null(evt.ScopeId));
        }
    }
}
