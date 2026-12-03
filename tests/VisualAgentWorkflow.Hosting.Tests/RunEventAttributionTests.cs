using System.Collections.Immutable;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// The node-events dialog lists the events of one root-definition node. Scope ids are slash paths of call node ids and
/// iterator frame pairs (<c>loop/3</c>), so attribution must compare whole segments, never string prefixes.
/// </summary>
public sealed class RunEventAttributionTests
{
    private static readonly Guid RunId = Guid.NewGuid();
    private static readonly Guid RevisionId = Guid.NewGuid();

    private static WorkflowDefinition Definition() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "attribution", "input",
        ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("agent", new(NodeTypes.Agent, "1.0.0"))
            .Add("each", new(NodeTypes.ForEach, "1.0.0"))
            .Add("work", new(NodeTypes.Agent, "1.0.0"))
            .Add("call", new(NodeTypes.WorkflowCall, "1.0.0"))
            .Add("call1", new(NodeTypes.WorkflowCall, "1.0.0"))
            .Add("call10", new(NodeTypes.WorkflowCall, "1.0.0")),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty);

    private static ExecutionEvent Event(long sequence, string? nodeId, string? scopeId) =>
        new(RunId, RevisionId, sequence, DateTimeOffset.UnixEpoch, ExecutionEventKinds.NodeStarted, nodeId) { ScopeId = scopeId };

    private static long[] For(string nodeId, params ExecutionEvent[] events) =>
        RunEventAttribution.EventsForNode(Definition(), events, nodeId).Select(evt => evt.Sequence).ToArray();

    [Fact]
    public void A_child_workflow_node_that_shares_a_root_node_id_is_not_attributed_to_the_root_node()
    {
        // The pinned child also has an "agent" node; its events belong to the call, not to the root "agent".
        Assert.Equal([1], For("agent", Event(1, "agent", null), Event(2, "agent", "call")));
        Assert.Equal([2], For("call", Event(1, "agent", null), Event(2, "agent", "call")));
    }

    [Fact]
    public void Body_events_in_an_iterator_pass_scope_belong_to_the_body_node_not_to_the_iterator()
    {
        var events = new[] { Event(1, "each", null), Event(2, "work", "each/1"), Event(3, "work", "each/2") };

        Assert.Equal([1], For("each", events));
        Assert.Equal([2, 3], For("work", events));
    }

    [Fact]
    public void A_call_inside_an_iterator_pass_owns_its_child_scope()
    {
        var events = new[] { Event(1, "call", "each/2"), Event(2, "agent", "each/2/call"), Event(3, "agent", "each/2/call/inner") };

        Assert.Equal([1, 2, 3], For("call", events));
        Assert.Empty(For("agent", events));
    }

    [Fact]
    public void Scope_segments_are_matched_exactly_not_by_string_prefix()
    {
        var events = new[] { Event(1, "agent", "call1"), Event(2, "agent", "call10"), Event(3, "agent", "call1/inner"),
            Event(4, "agent", "call10/inner") };

        Assert.Equal([1, 3], For("call1", events));
        Assert.Equal([2, 4], For("call10", events));
    }
}
