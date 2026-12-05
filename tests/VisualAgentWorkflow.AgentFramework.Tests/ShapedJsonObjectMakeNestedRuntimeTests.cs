using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.AgentFramework;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0082, 2026-12-05 ruling "Nested and list-of-object make pins", gate (4), runtime: a make assembles nested object and list-of-objects
/// pins from shaped sources, the canonical output equals what a get by path reads back, a make feeds another make, the 16 KiB cap applies to the
/// whole canonical text, and an optional nested field without a wire is omitted.
/// </summary>
public sealed class ShapedJsonObjectMakeNestedRuntimeTests
{
    private static JsonObjectFieldShape Scalar(string id, string type, bool required = true) => new(id, $"Display {id}", type, required);
    private static JsonObjectFieldShape Nested(string id, bool required, JsonObjectShape shape) => new(id, $"Display {id}", "object", required) { Shape = shape };
    private static JsonObjectFieldShape List(string id, bool required, JsonObjectShape element) => new(id, $"Display {id}", "array", required) { ElementShape = element };

    private static readonly JsonObjectShape Customer = new([Scalar("name", "string"), Scalar("age", "integer", false), new("tags", "Tags", "array", false) { Element = "string" }]);
    private static readonly JsonObjectShape Line = new([Scalar("sku", "string"), Scalar("qty", "integer"), Scalar("note", "string", false)]);
    private static readonly JsonObjectShape Outer = new([Scalar("title", "string"), Nested("customer", true, Customer), List("lines", true, Line), Nested("sponsor", false, Customer)]);

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
        .Add("x", new(new("input", "then"), new("output", "execute"), "execution"));

    private static WorkflowDefinition Graph(ImmutableSortedDictionary<string, NodeDefinition> nodes, ImmutableSortedDictionary<string, ConnectionDefinition> data) =>
        new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "nested-make-run", "input", nodes, data) { ExecutionConnections = Flow };

    private static async Task<(WorkflowExecutionResult? Result, Exception? Error, List<ExecutionEvent> Events)> Run(WorkflowDefinition graph, string input)
    {
        WorkflowValidator.ThrowIfInvalid(graph);
        var events = new List<ExecutionEvent>();
        try
        {
            var result = await new WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(),
                WorkflowRevision.Create(WorkflowJson.Deserialize(WorkflowJson.Serialize(graph)), "nested-make-run"), input, null,
                evt => { lock (events) events.Add(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(30));
            return (result, null, events);
        }
        catch (InvalidOperationException exception) { return (null, exception, events); }
    }

    private static string Log(List<ExecutionEvent> events) => string.Join(" | ", events.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.Data}"));

    // ---- Input(nested shape) -> make(nested pin) -> Output -------------------------------------------------------------

    /// <summary>The entry Input is shaped like the nested field, so the Input value is the nested object: Input → make(customer pin) → Output.</summary>
    private static WorkflowDefinition InputIntoNestedPin(bool read = false)
    {
        var made = new JsonObjectShape([Scalar("title", "string"), Nested("customer", true, Customer)]);
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Customer })
            .Add("title", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("T") })
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = made })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = read ? null : "json" });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("make", "customer"), "data"))
            .Add("b", new(new("title", "out"), new("make", "title"), "data"));
        if (!read) return Graph(nodes, data.Add("c", new(new("make", "out"), new("output", "in"), "data")));
        nodes = nodes.Add("read", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("customer", "string") { Path = ["name"] } });
        return Graph(nodes, data.Add("c", new(new("make", "out"), new("read", "in"), "data")).Add("d", new(new("read", "out"), new("output", "in"), "data")));
    }

    [Fact]
    public async Task A_shaped_input_flows_into_a_nested_make_pin_and_the_output_is_the_canonical_nested_object()
    {
        var (result, error, events) = await Run(InputIntoNestedPin(), """{"tags":["x","y"],"name":"Ada"}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("""{"customer":{"name":"Ada","tags":["x","y"]},"title":"T"}""", result.Output);
        var evidence = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "make").Data!;
        using var document = JsonDocument.Parse(evidence);
        Assert.Equal("json", document.RootElement.GetProperty("dataType").GetString());
        Assert.Equal(result.Output, document.RootElement.GetProperty("value").GetRawText());
    }

    [Fact]
    public async Task A_get_by_path_over_the_make_output_reads_back_exactly_what_the_nested_pin_carried()
    {
        var (result, error, events) = await Run(InputIntoNestedPin(read: true), """{"name":"Ada","age":36}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("Ada", result.Output);
    }

    [Fact]
    public async Task An_input_that_does_not_match_the_nested_shape_fails_at_the_input_before_the_make_runs()
    {
        var (result, error, events) = await Run(InputIntoNestedPin(), """{"age":3}""");
        Assert.True(error is not null || result!.Failed, Log(events));
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "make");
    }

    // ---- Input(nested object) -> get(path) -> make -> make(nested pin) -> Output ---------------------------------------

    private static readonly JsonObjectShape OrderInput = new([Scalar("title", "string"), Nested("customer", true, new([Scalar("name", "string"), Scalar("age", "integer", false)]))]);

    [Fact]
    public async Task A_get_by_path_of_a_nested_input_feeds_an_inner_make_whose_output_feeds_the_nested_pin_of_an_outer_make()
    {
        var inner = new JsonObjectShape([Scalar("name", "string")]);
        var outer = new JsonObjectShape([Scalar("title", "string"), Nested("customer", true, inner)]);
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = OrderInput })
            .Add("get-title", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("title", "string") })
            .Add("get-name", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("customer", "string") { Path = ["name"] } })
            .Add("inner", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = inner })
            .Add("outer", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = outer })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = outer });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("get-title", "in"), "data"))
            .Add("b", new(new("input", "out"), new("get-name", "in"), "data"))
            .Add("c", new(new("get-title", "out"), new("outer", "title"), "data"))
            .Add("d", new(new("get-name", "out"), new("inner", "name"), "data"))
            .Add("e", new(new("inner", "out"), new("outer", "customer"), "data"))
            .Add("f", new(new("outer", "out"), new("output", "in"), "data"));
        var (result, error, events) = await Run(Graph(nodes, data), """{"customer":{"age":4,"name":"Ada"},"title":"Order 7"}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("""{"customer":{"name":"Ada"},"title":"Order 7"}""", result.Output);
        // Both makes report their canonical value as evidence; the inner one is exactly what the outer embedded.
        var innerEvidence = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "inner").Data!;
        Assert.Contains("\"value\":{\"name\":\"Ada\"}", innerEvidence, StringComparison.Ordinal);
    }

    // ---- Input(list of objects) -> get(itemShape) -> make(list pin) -> Output ------------------------------------------

    private static readonly JsonObjectShape LinesInput = new([Scalar("title", "string"), List("lines", true, Line)]);

    private static WorkflowDefinition ListThroughMake(JsonObjectShape? outputShape = null)
    {
        var made = new JsonObjectShape([Scalar("title", "string"), List("lines", true, Line)]);
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = LinesInput })
            .Add("get-title", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("title", "string") })
            .Add("get-lines", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("lines", "array<json>") { ItemShape = Line } })
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = made })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = outputShape });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("get-title", "in"), "data"))
            .Add("b", new(new("input", "out"), new("get-lines", "in"), "data"))
            .Add("c", new(new("get-title", "out"), new("make", "title"), "data"))
            .Add("d", new(new("get-lines", "out"), new("make", "lines"), "data"))
            .Add("e", new(new("make", "out"), new("output", "in"), "data"));
        return Graph(nodes, data);
    }

    [Fact]
    public async Task A_list_of_objects_flows_through_a_get_with_its_item_shape_into_a_list_pin_in_order_with_canonical_items()
    {
        var (result, error, events) = await Run(ListThroughMake(), """{"title":"t","lines":[{"sku":"b","qty":2},{"qty":1,"sku":"a","note":"n"}]}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("""{"lines":[{"qty":2,"sku":"b"},{"note":"n","qty":1,"sku":"a"}],"title":"t"}""", result.Output);
        // The assembled value validates against the make shape and a get reads the list back unchanged.
        Assert.True(JsonObjectShapes.TryReadField(new JsonObjectShape([Scalar("title", "string"), List("lines", true, Line)]), result.Output!, "lines", out var lines, out var problem), problem);
        Assert.Equal("""[{"qty":2,"sku":"b"},{"note":"n","qty":1,"sku":"a"}]""", ((JsonElement)lines!).GetRawText());
    }

    [Fact]
    public async Task An_empty_list_is_a_valid_list_pin_value()
    {
        var (result, error, events) = await Run(ListThroughMake(), """{"title":"t","lines":[]}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("""{"lines":[],"title":"t"}""", result.Output);
    }

    // ---- constants -> make -> make, the cap, and optional nested ----------------------------------------------------------

    /// <summary>Constants → inner make(Customer) → outer make.customer; title constant; lines from the shaped Input; sponsor optional and unwired.</summary>
    private static WorkflowDefinition FullGraph(string nameValue = "Ada", JsonObjectShape? outputShape = null)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = LinesInput })
            .Add("get-title", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("title", "string") })
            .Add("get-lines", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("lines", "array<json>") { ItemShape = Line } })
            .Add("name", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new(nameValue) })
            .Add("inner", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Customer })
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Outer })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = outputShape });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("get-title", "in"), "data"))
            .Add("b", new(new("input", "out"), new("get-lines", "in"), "data"))
            .Add("c", new(new("get-title", "out"), new("make", "title"), "data"))
            .Add("d", new(new("get-lines", "out"), new("make", "lines"), "data"))
            .Add("e", new(new("name", "out"), new("inner", "name"), "data"))
            .Add("f", new(new("inner", "out"), new("make", "customer"), "data"))
            .Add("g", new(new("make", "out"), new("output", "in"), "data"));
        return Graph(nodes, data);
    }

    private const string FullInput = """{"title":"t","lines":[{"sku":"a","qty":1}]}""";

    [Fact]
    public async Task A_make_nested_in_a_make_with_a_list_pin_runs_and_the_optional_nested_field_without_a_wire_is_omitted()
    {
        var (result, error, events) = await Run(FullGraph(outputShape: Outer), FullInput);
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("""{"customer":{"name":"Ada"},"lines":[{"qty":1,"sku":"a"}],"title":"t"}""", result.Output);
        Assert.DoesNotContain("sponsor", result.Output, StringComparison.Ordinal);
        // The output is idempotent through the shared canonicalizer and every field reads back.
        Assert.True(JsonObjectShapes.TryCanonicalize(Outer, result.Output!, out var again, out _));
        Assert.Equal(result.Output, again);
        Assert.True(JsonObjectShapes.TryReadField(Outer, result.Output!, "customer", ["name"], out var name, out _));
        Assert.Equal("Ada", name);
        Assert.False(JsonObjectShapes.TryReadField(Outer, result.Output!, "sponsor", ["name"], out _, out var absent));
        Assert.Contains("absent", absent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_sixteen_kib_cap_applies_to_the_whole_canonical_text_even_when_each_nested_value_fits()
    {
        var part = new JsonObjectShape([Scalar("s", "string")]);
        var outer = new JsonObjectShape([Nested("a", true, part), Nested("b", true, part)]);
        ImmutableSortedDictionary<string, NodeDefinition> Nodes(int length) => ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("sa", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new(new string('x', length)) })
            .Add("sb", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new(new string('y', length)) })
            .Add("ia", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = part })
            .Add("ib", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = part })
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = outer })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("sa", "out"), new("ia", "s"), "data")).Add("b", new(new("sb", "out"), new("ib", "s"), "data"))
            .Add("c", new(new("ia", "out"), new("make", "a"), "data")).Add("d", new(new("ib", "out"), new("make", "b"), "data"))
            .Add("e", new(new("make", "out"), new("output", "in"), "data"));
        var (result, error, events) = await Run(Graph(Nodes(9_000), data), "x");
        Assert.NotNull(error);
        Assert.Null(result);
        // Each inner make fits (9,000 characters of a 16,384 cap); only the outer canonical text exceeds it, so the failing node is the outer make.
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId is "ia" or "ib");
        var failure = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId == "make");
        Assert.Contains("16384", failure.Data, StringComparison.Ordinal);
        var (fits, fitsError, _) = await Run(Graph(Nodes(4_000), data), "x");
        Assert.Null(fitsError);
        Assert.Equal(2 * 4_000 + """{"a":{"s":""},"b":{"s":""}}""".Length, fits!.Output!.Length);
    }
}
