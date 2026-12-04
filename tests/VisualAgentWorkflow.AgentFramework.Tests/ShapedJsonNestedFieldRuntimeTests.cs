using System.Collections.Immutable;
using VisualAgentWorkflow.AgentFramework;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0082 nested object fields (2026-12-03 ruling), increment 2 end to end: a shaped Input with a nested object runs through a get
/// with a path into Output and into ArrayLength, and through a function port and a pinned workflow call.
/// </summary>
public sealed class ShapedJsonNestedFieldRuntimeTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static readonly JsonObjectShape Order = new([
        new("customer", "Customer", "object", true) { Shape = new([
            new("name", "Name", "string", true),
            new("tier", "Tier", "integer", false),
            new("tags", "Tags", "array", true) { Element = "string" }]) },
        new("shipTo", "Ship to", "object", false) { Shape = new([new("city", "City", "string", true), new("zip", "Zip", "string", false)]) },
        new("note", "Note", "string", false)]);

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")));

    /// <summary>Input(shaped) → get(customer, path) → Output (string leaf) or → ArrayLength → IntegerToString → Output (array leaf).</summary>
    private static WorkflowDefinition Graph(string field, string[] path, string dataType)
    {
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Order }),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(field, dataType) { Path = path.Length == 0 ? null : [.. path] } }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0")));
        var data = Sorted(("a", new ConnectionDefinition(new("input", "out"), new("get", "in"), "data")));
        if (dataType == "array<string>")
        {
            nodes = nodes.Add("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" })
                .Add("text", new NodeDefinition(NodeTypes.IntegerToString, "1.0.0"));
            data = data.Add("b", new(new("get", "out"), new("length", "in"), "data"))
                .Add("c", new(new("length", "out"), new("text", "in"), "data"))
                .Add("d", new(new("text", "out"), new("output", "in"), "data"));
        }
        else if (dataType == "integer")
        {
            nodes = nodes.Add("text", new NodeDefinition(NodeTypes.IntegerToString, "1.0.0"));
            data = data.Add("b", new(new("get", "out"), new("text", "in"), "data")).Add("c", new(new("text", "out"), new("output", "in"), "data"));
        }
        else data = data.Add("b", new(new("get", "out"), new("output", "in"), "data"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "nested-run", "input", nodes, data) { ExecutionConnections = Flow };
    }

    private static async Task<(WorkflowExecutionResult? Result, Exception? Error, List<ExecutionEvent> Events)> Run(WorkflowDefinition graph, string input)
    {
        WorkflowValidator.ThrowIfInvalid(graph);
        var events = new List<ExecutionEvent>();
        try
        {
            var result = await new WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(),
                WorkflowRevision.Create(WorkflowJson.Deserialize(WorkflowJson.Serialize(graph)), "nested-run"), input, null,
                evt => { events.Add(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(30));
            return (result, null, events);
        }
        catch (InvalidOperationException exception) { return (null, exception, events); }
    }

    private static string Log(List<ExecutionEvent> events) => string.Join(" | ", events.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.Data}"));

    [Theory]
    [InlineData("""{"customer":{"name":"Ann","tags":["a"]}}""", "customer", "name", "string", "Ann")]
    [InlineData("""{ "note": "n", "customer": { "tags": [], "tier": 7, "name": "Bo" } }""", "customer", "tier", "integer", "7")]
    [InlineData("""{"customer":{"name":"Ann","tags":["b","a","c"]}}""", "customer", "tags", "array<string>", "3")]
    [InlineData("""{"customer":{"name":"Ann","tags":[]},"shipTo":{"city":"Oslo"}}""", "shipTo", "city", "string", "Oslo")]
    [InlineData("""{"customer":{"name":"Ann","tags":[]},"note":"hello"}""", "note", null, "string", "hello")]
    public async Task A_nested_leaf_flows_through_a_get_with_a_path_into_the_output_and_the_array_nodes(string input, string field, string? leaf, string dataType, string expected)
    {
        var (result, error, events) = await Run(Graph(field, leaf is null ? [] : [leaf], dataType), input);
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal(expected, result.Output);
        var evidence = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "get").Data!;
        using var document = System.Text.Json.JsonDocument.Parse(evidence);
        Assert.Equal(dataType, document.RootElement.GetProperty("dataType").GetString());
    }

    [Theory]
    [InlineData("""{"note":"n"}""", "Required field 'customer' is missing.")]
    [InlineData("""{"customer":{"tags":[]}}""", "Required field 'customer.name' is missing.")]
    [InlineData("""{"customer":null}""", "Field 'customer' must be an object.")]
    [InlineData("""{"customer":{"name":"a","tags":["x",1]}}""", "Field 'customer.tags' item 1 must be a string value.")]
    [InlineData("""{"customer":{"name":"a","tags":[],"zzz":1}}""", "Field 'customer.zzz' is not declared by the shape.")]
    [InlineData("""{"customer":{"name":"a","tags":[]},"shipTo":{}}""", "Required field 'shipTo.city' is missing.")]
    public async Task A_bad_nested_value_in_the_run_input_fails_at_the_input_with_the_level_error(string input, string problem)
    {
        var (result, error, events) = await Run(Graph("customer", ["name"], "string"), input);
        Assert.True(error is not null || result!.Failed);
        var failure = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId == "input");
        Assert.Contains(problem, failure.Data, StringComparison.Ordinal);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.NodeCompleted && evt.NodeId == "get");
    }

    [Fact]
    public async Task Reading_an_absent_optional_nested_object_or_leaf_fails_at_the_get_naming_the_path()
    {
        var (_, absentObject, objectEvents) = await Run(Graph("shipTo", ["city"], "string"), """{"customer":{"name":"a","tags":[]}}""");
        Assert.NotNull(absentObject);
        var objectFailure = Assert.Single(objectEvents, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId == "get");
        Assert.Contains("Object get could not read field 'shipTo.city': Field 'shipTo' is absent from the object.", objectFailure.Data, StringComparison.Ordinal);
        var (_, absentLeaf, leafEvents) = await Run(Graph("shipTo", ["zip"], "string"), """{"customer":{"name":"a","tags":[]},"shipTo":{"city":"c"}}""");
        Assert.NotNull(absentLeaf);
        Assert.Contains(leafEvents, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId == "get" &&
            evt.Data!.Contains("Field 'shipTo.zip' is absent from the object.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_shaped_output_with_a_nested_shape_emits_the_canonical_value_ordered_at_every_level()
    {
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json" }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = Order }));
        var graph = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "nested-output", "input", nodes,
            Sorted(("v", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data")))) { ExecutionConnections = Flow };
        var (result, error, events) = await Run(graph, """{ "shipTo": {"zip": "1", "city": "c"}, "note": "n", "customer": { "tags": ["b","a"], "name": "z", "tier": -0 } }""");
        Assert.Null(error);
        Assert.Equal("{\"customer\":{\"name\":\"z\",\"tags\":[\"b\",\"a\"],\"tier\":0},\"note\":\"n\",\"shipTo\":{\"city\":\"c\",\"zip\":\"1\"}}", result!.Output);
        var (_, bad, badEvents) = await Run(graph, """{"customer":{"name":"z","tags":[],"tier":"x"}}""");
        Assert.NotNull(bad);
        Assert.Contains(badEvents, evt => evt.Data?.Contains("Field 'customer.tier' must be an integer value.", StringComparison.Ordinal) == true);
        Assert.NotEmpty(events);
    }

    // ---- function ports and pinned calls --------------------------------------------------------------------------

    private static GraphFunctionDefinition TagCount() => new("order.nested-tag-count", 1, "Nested tag count", "Counts the customer tags.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = Order })),
        Sorted(("count", new GraphFunctionPort("Count", "integer"))),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("customer", "array<string>") { Path = ["tags"] } }),
            ("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "count" })),
        Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("get", "in"), "data")),
            ("b", new ConnectionDefinition(new("get", "out"), new("length", "in"), "data")),
            ("c", new ConnectionDefinition(new("length", "out"), new("output", "in"), "data"))));

    [Fact]
    public async Task A_function_with_a_nested_shape_runs_from_a_workflow_input_through_its_call_pins()
    {
        var function = TagCount();
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Order }),
            ("call", new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) }),
            ("text", new NodeDefinition(NodeTypes.IntegerToString, "1.0.0")),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0")));
        var data = Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("call", "order"), "data")),
            ("b", new ConnectionDefinition(new("call", "count"), new("text", "in"), "data")),
            ("c", new ConnectionDefinition(new("text", "out"), new("output", "in"), "data")));
        var graph = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "nested-function", "input", nodes, data) { ExecutionConnections = Flow };
        var (result, error, events) = await Run(graph, """{"customer":{"name":"a","tags":["b","a","c"]},"shipTo":{"city":"c"}}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("3", result.Output);
        var call = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "call").Data!;
        using var evidence = System.Text.Json.JsonDocument.Parse(call);
        Assert.Equal("{\"customer\":{\"name\":\"a\",\"tags\":[\"b\",\"a\",\"c\"]},\"shipTo\":{\"city\":\"c\"}}",
            evidence.RootElement.GetProperty("function").GetProperty("inputs").GetProperty("order").GetString());
    }

    [Fact]
    public async Task A_parent_reads_a_nested_leaf_of_a_child_output_across_a_pinned_call()
    {
        var child = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "child", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Order }),
                ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = Order })),
            Sorted(("v", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data")))) { ExecutionConnections = Flow };
        var pinned = WorkflowRevision.Create(child, "t");
        var parent = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "parent", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Order }),
                ("call", new NodeDefinition(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(child.WorkflowId, pinned.RevisionId, 1, pinned.ContentHash, child) }),
                ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("customer", "string") { Path = ["name"] } }),
                ("output", new NodeDefinition(NodeTypes.Output, "1.0.0"))),
            Sorted(
                ("a", new ConnectionDefinition(new("input", "out"), new("call", "in"), "data")),
                ("b", new ConnectionDefinition(new("call", "out"), new("get", "in"), "data")),
                ("c", new ConnectionDefinition(new("get", "out"), new("output", "in"), "data"))))
        {
            ExecutionConnections = Sorted(
                ("x", new ConnectionDefinition(new("input", "then"), new("call", "execute"), "execution")),
                ("y", new ConnectionDefinition(new("call", "out"), new("output", "execute"), "execution")))
        };
        var (result, error, events) = await Run(parent, """{"customer":{"name":"Ann","tags":[]},"note":"n"}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("Ann", result.Output);
    }
}
