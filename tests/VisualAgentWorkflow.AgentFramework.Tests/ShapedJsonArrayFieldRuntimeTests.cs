using System.Collections.Immutable;
using VisualAgentWorkflow.AgentFramework;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>Decision 0082 increment A end to end: a shaped Input, Output, call boundary or function port with an array field runs through get and the array nodes.</summary>
public sealed class ShapedJsonArrayFieldRuntimeTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static readonly JsonObjectShape Basket = new([
        new("tags", "Tags", "array", true) { Element = "string" },
        new("counts", "Counts", "array", false) { Element = "integer" },
        new("note", "Note", "string", false)]);

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")));

    /// <summary>Input(shaped) → get(tags) → ArrayLength → IntegerToString → Output, or ArrayGet(index) → Output.</summary>
    private static WorkflowDefinition Graph(bool item = false, long index = 0)
    {
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Basket }),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("tags", "array<string>") }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0")));
        var data = Sorted(("a", new ConnectionDefinition(new("input", "out"), new("get", "in"), "data")));
        if (item)
        {
            nodes = nodes.Add("index", new NodeDefinition(NodeTypes.IntegerConstant, "1.0.0") { IntegerConstant = new(index) })
                .Add("item", new NodeDefinition(NodeTypes.ArrayGet, "1.0.0") { ArrayElementType = "string" });
            data = data.Add("b", new(new("get", "out"), new("item", "array"), "data"))
                .Add("c", new(new("index", "out"), new("item", "index"), "data"))
                .Add("d", new(new("item", "item"), new("output", "in"), "data"));
        }
        else
        {
            nodes = nodes.Add("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" })
                .Add("text", new NodeDefinition(NodeTypes.IntegerToString, "1.0.0"));
            data = data.Add("b", new(new("get", "out"), new("length", "in"), "data"))
                .Add("c", new(new("length", "out"), new("text", "in"), "data"))
                .Add("d", new(new("text", "out"), new("output", "in"), "data"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "array-run", "input", nodes, data) { ExecutionConnections = Flow };
    }

    private static async Task<(WorkflowExecutionResult? Result, Exception? Error, List<ExecutionEvent> Events)> Run(WorkflowDefinition graph, string input)
    {
        WorkflowValidator.ThrowIfInvalid(graph);
        var events = new List<ExecutionEvent>();
        try
        {
            var result = await new WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(),
                WorkflowRevision.Create(WorkflowJson.Deserialize(WorkflowJson.Serialize(graph)), "array-run"), input, null,
                evt => { events.Add(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(30));
            return (result, null, events);
        }
        catch (InvalidOperationException exception) { return (null, exception, events); }
    }

    private static string Log(List<ExecutionEvent> events) => string.Join(" | ", events.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.Data}"));

    [Theory]
    [InlineData("""{"tags":["b","a","c"]}""", "3")]
    [InlineData("""{ "note": "n", "tags": [ ] }""", "0")]
    [InlineData("""{"tags":["x"],"counts":[1,2]}""", "1")]
    public async Task A_shaped_input_array_field_flows_through_get_into_the_array_nodes(string input, string expected)
    {
        var (result, error, events) = await Run(Graph(), input);
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal(expected, result.Output);
        var evidence = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "get").Data!;
        using var document = System.Text.Json.JsonDocument.Parse(evidence);
        Assert.Equal("array<string>", document.RootElement.GetProperty("dataType").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Array, document.RootElement.GetProperty("value").ValueKind);
    }

    [Fact]
    public async Task Array_items_keep_their_order_and_the_array_get_reads_the_chosen_item()
    {
        var (first, _, _) = await Run(Graph(item: true, index: 0), """{"tags":["b","a","c"]}""");
        Assert.Equal("b", first!.Output);
        var (last, _, _) = await Run(Graph(item: true, index: 2), """{"tags":["b","a","c"]}""");
        Assert.Equal("c", last!.Output);
        var (_, outOfRange, _) = await Run(Graph(item: true, index: 3), """{"tags":["b","a","c"]}""");
        Assert.NotNull(outOfRange);
    }

    [Theory]
    [InlineData("""{"tags":["a",1]}""", "Field 'tags' item 1 must be a string value.")]
    [InlineData("""{"tags":["a",null]}""", "Field 'tags' item 1 must be a string value.")]
    [InlineData("""{"tags":"a"}""", "Field 'tags' must be an array of string values.")]
    [InlineData("""{"note":"n"}""", "Required field 'tags' is missing.")]
    [InlineData("""{"tags":[],"counts":[1.5]}""", "Field 'counts' item 0 must be an integer value.")]
    public async Task A_bad_array_in_the_run_input_fails_at_the_input_with_the_item_level_error(string input, string problem)
    {
        var (result, error, events) = await Run(Graph(), input);
        Assert.True(error is not null || result!.Failed);
        var failure = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId == "input");
        Assert.Contains(problem, failure.Data, StringComparison.Ordinal);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.NodeCompleted && evt.NodeId == "get");
    }

    [Fact]
    public async Task More_than_sixty_four_items_are_rejected_and_exactly_sixty_four_run()
    {
        string Tags(int count) => "{\"tags\":[" + string.Join(',', Enumerable.Range(0, count).Select(i => $"\"t{i}\"")) + "]}";
        var (ok, _, events) = await Run(Graph(), Tags(64));
        Assert.Equal("64", ok!.Output);
        var (_, error, failed) = await Run(Graph(), Tags(65));
        Assert.True(error is not null);
        Assert.Contains(failed, evt => evt.Data?.Contains("at most 64 items", StringComparison.Ordinal) == true);
        Assert.NotEmpty(events);
    }

    [Fact]
    public async Task A_shaped_output_with_an_array_field_emits_the_canonical_value()
    {
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json" }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = Basket }));
        var graph = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "array-output", "input", nodes,
            Sorted(("v", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data")))) { ExecutionConnections = Flow };
        var (result, error, events) = await Run(graph, """{ "note": "n", "counts": [3, -0, 1], "tags": ["b", "a"] }""");
        Assert.Null(error);
        Assert.Equal("{\"counts\":[3,0,1],\"note\":\"n\",\"tags\":[\"b\",\"a\"]}", result!.Output);
        var (_, bad, badEvents) = await Run(graph, """{"tags":["a"],"counts":["x"]}""");
        Assert.NotNull(bad);
        Assert.Contains(badEvents, evt => evt.Data?.Contains("Field 'counts' item 0 must be an integer value.", StringComparison.Ordinal) == true);
        Assert.NotEmpty(events);
    }

    [Fact]
    public async Task A_parent_reads_an_array_field_of_a_child_output_across_a_pinned_call()
    {
        var child = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "child", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Basket }),
                ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = Basket })),
            Sorted(("v", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data")))) { ExecutionConnections = Flow };
        var pinned = WorkflowRevision.Create(child, "t");
        var parent = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "parent", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Basket }),
                ("call", new NodeDefinition(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(child.WorkflowId, pinned.RevisionId, 1, pinned.ContentHash, child) }),
                ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("tags", "array<string>") }),
                ("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" }),
                ("text", new NodeDefinition(NodeTypes.IntegerToString, "1.0.0")),
                ("output", new NodeDefinition(NodeTypes.Output, "1.0.0"))),
            Sorted(
                ("a", new ConnectionDefinition(new("input", "out"), new("call", "in"), "data")),
                ("b", new ConnectionDefinition(new("call", "out"), new("get", "in"), "data")),
                ("c", new ConnectionDefinition(new("get", "out"), new("length", "in"), "data")),
                ("d", new ConnectionDefinition(new("length", "out"), new("text", "in"), "data")),
                ("e", new ConnectionDefinition(new("text", "out"), new("output", "in"), "data"))))
        {
            ExecutionConnections = Sorted(
                ("x", new ConnectionDefinition(new("input", "then"), new("call", "execute"), "execution")),
                ("y", new ConnectionDefinition(new("call", "out"), new("output", "execute"), "execution")))
        };
        var (result, error, events) = await Run(parent, """{"tags":["a","b"],"note":"n"}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("2", result.Output);
    }

    // ---- function ports ------------------------------------------------------------------------------------------

    private static GraphFunctionDefinition TagCount() => new("order.tag-count", 1, "Tag count", "Counts the tags.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = Basket })),
        Sorted(("count", new GraphFunctionPort("Count", "integer"))),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("tags", "array<string>") }),
            ("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "count" })),
        Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("get", "in"), "data")),
            ("b", new ConnectionDefinition(new("get", "out"), new("length", "in"), "data")),
            ("c", new ConnectionDefinition(new("length", "out"), new("output", "in"), "data"))));

    private static GraphFunctionDefinition Passthrough() => new("order.pass", 1, "Pass", "Returns the order.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = Basket })),
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = Basket })),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order" })),
        Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))));

    private static WorkflowDefinition FunctionCaller(bool passthrough)
    {
        var function = passthrough ? Passthrough() : TagCount();
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Basket }),
            ("call", new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) }),
            ("text", new NodeDefinition(NodeTypes.IntegerToString, "1.0.0")),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0")));
        var data = Sorted(("a", new ConnectionDefinition(new("input", "out"), new("call", "order"), "data")));
        if (passthrough)
        {
            nodes = nodes.Add("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("tags", "array<string>") })
                .Add("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" });
            data = data.Add("b", new(new("call", "order"), new("get", "in"), "data"))
                .Add("c", new(new("get", "out"), new("length", "in"), "data"))
                .Add("d", new(new("length", "out"), new("text", "in"), "data"))
                .Add("e", new(new("text", "out"), new("output", "in"), "data"));
        }
        else
        {
            data = data.Add("b", new(new("call", "count"), new("text", "in"), "data"))
                .Add("e", new(new("text", "out"), new("output", "in"), "data"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "array-function", "input", nodes, data) { ExecutionConnections = Flow };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_function_with_an_array_field_runs_from_a_workflow_input_through_its_call_pins(bool passthrough)
    {
        var (result, error, events) = await Run(FunctionCaller(passthrough), """{"tags":["b","a","c"],"note":"n"}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("3", result.Output);
        var call = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "call").Data!;
        using var evidence = System.Text.Json.JsonDocument.Parse(call);
        var function = evidence.RootElement.GetProperty("function");
        Assert.Equal(GraphFunctionJson.ComputeHash(passthrough ? Passthrough() : TagCount()), function.GetProperty("contentHash").GetString());
        Assert.Equal("{\"note\":\"n\",\"tags\":[\"b\",\"a\",\"c\"]}", function.GetProperty("inputs").GetProperty("order").GetString());
    }

    [Fact]
    public async Task A_function_call_rejects_an_array_that_the_function_port_shape_does_not_accept()
    {
        var caller = FunctionCaller(false);
        // The caller Input is lenient about nothing: its own shape rejects the bad item first, before the call runs.
        var (_, error, events) = await Run(caller, """{"tags":["a",2]}""");
        Assert.NotNull(error);
        Assert.DoesNotContain(events, evt => evt.NodeId == "call" && evt.Kind == ExecutionEventKinds.DataEvaluated);
    }
}
