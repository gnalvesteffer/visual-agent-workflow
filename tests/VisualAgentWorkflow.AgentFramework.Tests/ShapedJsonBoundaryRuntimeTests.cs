using System.Collections.Immutable;
using VisualAgentWorkflow.AgentFramework;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>Runtime behavior of the shaped json boundary extension (Decision 0082): shaped Output and the call boundary.</summary>
public sealed class ShapedJsonBoundaryRuntimeTests
{
    private static readonly JsonObjectShape Order = new([new("quantity", "Units", "integer", true), new("customer-id", "Customer", "string", true), new("note", "Note", "string", false)]);

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
        .Add("x", new(new("input", "then"), new("output", "execute"), "execution"));

    private static WorkflowDefinition PassThrough(JsonObjectShape? input, JsonObjectShape? output, string id)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = input })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = output });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("v", new(new("input", "out"), new("output", "in"), "data"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, id, "input", nodes, data) { ExecutionConnections = Flow };
    }

    private static WorkflowDefinition Parent(WorkflowDefinition child, JsonObjectShape? parentInput, bool read)
    {
        var pinned = WorkflowRevision.Create(child, "t");
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = parentInput })
            .Add("call", new(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(child.WorkflowId, pinned.RevisionId, 1, pinned.ContentHash, child) });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("in-call", new(new("input", "out"), new("call", "in"), "data"));
        if (read)
        {
            nodes = nodes.Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("quantity", "integer") })
                .Add("text", new(NodeTypes.IntegerToString, "1.0.0"))
                .Add("output", new(NodeTypes.Output, "1.0.0"));
            data = data.Add("call-get", new(new("call", "out"), new("get", "in"), "data"))
                .Add("get-text", new(new("get", "out"), new("text", "in"), "data"))
                .Add("text-out", new(new("text", "out"), new("output", "in"), "data"));
        }
        else
        {
            nodes = nodes.Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" });
            data = data.Add("call-out", new(new("call", "out"), new("output", "in"), "data"));
        }
        var execution = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "then"), new("call", "execute"), "execution"))
            .Add("b", new(new("call", "out"), new("output", "execute"), "execution"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "parent", "input", nodes, data) { ExecutionConnections = execution };
    }

    private static async Task<(WorkflowExecutionResult Result, List<ExecutionEvent> Events)> Run(WorkflowDefinition graph, string input)
    {
        WorkflowValidator.ThrowIfInvalid(graph);
        var events = new List<ExecutionEvent>();
        var result = await new WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(),
            WorkflowRevision.Create(WorkflowJson.Deserialize(WorkflowJson.Serialize(graph)), "shaped"), input, null,
            evt => { events.Add(evt); return ValueTask.CompletedTask; });
        return (result, events);
    }

    private static async Task<List<ExecutionEvent>> RunExpectingFailure(WorkflowDefinition graph, string input)
    {
        var events = new List<ExecutionEvent>();
        WorkflowValidator.ThrowIfInvalid(graph);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => new WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(),
            WorkflowRevision.Create(graph, "shaped"), input, null, evt => { events.Add(evt); return ValueTask.CompletedTask; }));
        return events;
    }

    private const string Reordered = "{ \"note\": \"hi\", \"quantity\": 3, \"customer-id\": \"c1\" }";
    private const string Canonical = "{\"customer-id\":\"c1\",\"note\":\"hi\",\"quantity\":3}";

    [Fact]
    public async Task A_shaped_output_emits_the_canonical_field_id_ordered_value()
    {
        var (result, events) = await Run(PassThrough(null, Order, "plain"), Reordered);
        Assert.False(result.Failed, string.Join(" | ", events.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.Data}")));
        Assert.Equal(Canonical, result.Output);
    }

    [Theory]
    [InlineData("{\"customer-id\":\"c1\"}", "Required field 'quantity' is missing.")]
    [InlineData("{\"customer-id\":\"c1\",\"quantity\":3,\"extra\":1}", "Field 'extra' is not declared by the shape.")]
    [InlineData("{\"customer-id\":\"c1\",\"quantity\":\"3\"}", "Field 'quantity' must be an integer value.")]
    public async Task An_unshaped_value_that_does_not_fit_the_output_shape_fails_the_run_at_the_output(string value, string problem)
    {
        var events = await RunExpectingFailure(PassThrough(null, Order, "plain"), value);
        Assert.Contains(events, evt => evt.Data?.Contains(problem, StringComparison.Ordinal) == true);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
    }

    [Fact]
    public async Task The_16_KiB_cap_applies_to_the_canonical_output_text()
    {
        var shape = new JsonObjectShape([new("a", "A", "string", true)]);
        var wide = "{\"a\":\"" + new string('é', 6000) + "\"}";
        var events = await RunExpectingFailure(PassThrough(null, shape, "wide"), wide);
        Assert.Contains(events, evt => evt.Data?.Contains("16384", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task A_shaped_object_crosses_a_call_boundary_and_the_parent_reads_a_typed_field_by_id()
    {
        var child = PassThrough(Order, Order, "child");
        var (result, events) = await Run(Parent(child, Order, read: true), Reordered);
        Assert.False(result.Failed, string.Join(" | ", events.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.Data}")));
        Assert.Equal("3", result.Output);
        Assert.Contains(events, evt => evt.NodeId == "get" && evt.Data?.Contains("\"integer\"", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task The_child_output_reaches_the_parent_in_canonical_form()
    {
        var child = PassThrough(Order, Order, "child");
        var (result, _) = await Run(Parent(child, Order, read: false), Reordered);
        Assert.Equal(Canonical, result.Output);
    }

    [Fact]
    public async Task Object_get_over_a_call_whose_child_has_two_outputs_fails_cleanly_instead_of_throwing_from_shape_lookup()
    {
        var parent = Parent(PassThrough(Order, Order, "child"), Order, read: true);
        var call = parent.Nodes["call"];
        var child = call.WorkflowCall!.Definition!;
        child = child with { Nodes = child.Nodes.Add("output2", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = Order }) };
        parent = parent with { Nodes = parent.Nodes.SetItem("call", call with { WorkflowCall = call.WorkflowCall with { Definition = child } }) };
        var ex = await Record.ExceptionAsync(() => new WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(),
            WorkflowRevision.CreateProofOnly(parent, "t"), "{\"quantity\":3,\"customer-id\":\"c1\"}", null, _ => ValueTask.CompletedTask));
        Assert.DoesNotContain("more than one matching element", ex?.ToString() ?? string.Empty);
    }

    [Fact]
    public async Task An_unshaped_parent_value_that_does_not_fit_the_shaped_child_input_fails_inside_the_child()
    {
        var child = PassThrough(Order, Order, "child");
        var events = await RunExpectingFailure(Parent(child, null, read: false), "{\"customer-id\":\"c1\"}");
        Assert.Contains(events, evt => evt.Data?.Contains("Required field 'quantity' is missing.", StringComparison.Ordinal) == true);
    }
}
