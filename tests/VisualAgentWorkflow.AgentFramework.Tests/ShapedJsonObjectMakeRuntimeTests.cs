using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.AgentFramework;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0082, 2026-12-03 ruling "Typed core.object.make reopened", gate (3), runtime: a make assembles its object from the typed pin values,
/// the output is the canonical text (ordinal keys, optional absent fields omitted, 16 KiB cap) and equals what <c>core.object.get</c> reads back,
/// and the output feeds shaped Outputs, pinned children and typed gets as a shape source.
/// </summary>
public sealed class ShapedJsonObjectMakeRuntimeTests
{
    private static JsonObjectFieldShape Scalar(string id, string type, bool required = true) => new(id, $"Display {id}", type, required);
    private static JsonObjectFieldShape Array(string id, string element, bool required = true) => new(id, $"Display {id}", "array", required) { Element = element };

    /// <summary>Declared out of ordinal order on purpose: zeta, qty, note (optional), tags (optional).</summary>
    private static readonly JsonObjectShape Shape = new([Scalar("zeta", "string"), Scalar("qty", "integer"), Scalar("note", "string", false), Array("tags", "string", false)]);

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
        .Add("x", new(new("input", "then"), new("output", "execute"), "execution"));

    private static NodeDefinition SourceFor(string id, JsonObjectFieldShape field, string stringValue) => field.Type switch
    {
        "string" => new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new(stringValue) },
        "integer" => new(NodeTypes.IntegerConstant, "1.0.0") { IntegerConstant = new(3) },
        "number" => new(NodeTypes.NumberConstant, "1.0.0") { NumberConstant = new(1.5) },
        "boolean" => new(NodeTypes.BooleanConstant, "1.0.0") { BooleanConstant = new(true) },
        _ => new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(field.Element!, field.Element switch { "string" => "[\"b\",\"a\"]", "boolean" => "[true,false]", _ => "[2,1]" }) }
    };

    /// <summary>Constants → make → json Output (optionally shaped); <paramref name="skip"/> leaves pins unwired.</summary>
    private static WorkflowDefinition ConstantGraph(JsonObjectShape? shape = null, string[]? skip = null, JsonObjectShape? outputShape = null, string stringValue = "Ada")
    {
        shape ??= Shape;
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = shape })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = outputShape });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("out", new(new("make", "out"), new("output", "in"), "data"));
        foreach (var field in shape.Fields.Where(field => skip?.Contains(field.Id) != true))
        {
            nodes = nodes.Add("src-" + field.Id, SourceFor(field.Id, field, stringValue));
            data = data.Add("w-" + field.Id, new(new("src-" + field.Id, "out"), new("make", field.Id), "data"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "make-run", "input", nodes, data) { ExecutionConnections = Flow };
    }

    private static async Task<(WorkflowExecutionResult? Result, Exception? Error, List<ExecutionEvent> Events)> Run(WorkflowDefinition graph, string input = "x")
    {
        WorkflowValidator.ThrowIfInvalid(graph);
        var events = new List<ExecutionEvent>();
        try
        {
            var result = await new WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(),
                WorkflowRevision.Create(WorkflowJson.Deserialize(WorkflowJson.Serialize(graph)), "make-run"), input, null,
                evt => { lock (events) events.Add(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(30));
            return (result, null, events);
        }
        catch (InvalidOperationException exception) { return (null, exception, events); }
    }

    private static string Log(List<ExecutionEvent> events) => string.Join(" | ", events.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.Data}"));

    // ---- Input -> make -> get(path) -> Output ---------------------------------------------------------------------

    private static readonly JsonObjectShape InputShape = new([Scalar("name", "string"), Scalar("qty", "integer"), Scalar("note", "string", false)]);

    /// <summary>Shaped Input → get(name), get(qty) → make(zeta, qty) → get(<paramref name="readField"/>) → Output (text, or IntegerToString for an integer).</summary>
    private static WorkflowDefinition ThroughMake(string readField, string readType)
    {
        var made = new JsonObjectShape([Scalar("zeta", "string"), Scalar("qty", "integer")]);
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = InputShape })
            .Add("get-name", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("name", "string") })
            .Add("get-qty", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("qty", "integer") })
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = made })
            .Add("read", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(readField, readType) })
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("get-name", "in"), "data"))
            .Add("b", new(new("input", "out"), new("get-qty", "in"), "data"))
            .Add("c", new(new("get-name", "out"), new("make", "zeta"), "data"))
            .Add("d", new(new("get-qty", "out"), new("make", "qty"), "data"))
            .Add("e", new(new("make", "out"), new("read", "in"), "data"));
        if (readType == "string") data = data.Add("f", new(new("read", "out"), new("output", "in"), "data"));
        else
        {
            nodes = nodes.Add("text", new(NodeTypes.IntegerToString, "1.0.0"));
            data = data.Add("f", new(new("read", "out"), new("text", "in"), "data")).Add("g", new(new("text", "out"), new("output", "in"), "data"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "through-make", "input", nodes, data) { ExecutionConnections = Flow };
    }

    [Fact]
    public async Task An_input_flows_through_a_make_and_a_get_by_path_reads_the_assembled_field()
    {
        var (result, error, events) = await Run(ThroughMake("zeta", "string"), """{"qty":4,"name":"Ada","note":"n"}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("Ada", result.Output);
        var (qty, _, qtyEvents) = await Run(ThroughMake("qty", "integer"), """{"qty":4,"name":"Ada"}""");
        Assert.Equal("4", qty!.Output);
        Assert.DoesNotContain(qtyEvents, evt => evt.Kind == ExecutionEventKinds.NodeFailed);
    }

    // ---- make -> shaped Output -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_make_into_a_shaped_output_emits_the_canonical_ordinal_ordered_object()
    {
        var (result, error, events) = await Run(ConstantGraph(outputShape: Shape));
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("""{"note":"Ada","qty":3,"tags":["b","a"],"zeta":"Ada"}""", result.Output);
        // The same graph without an Output shape emits the same bytes: the make itself is canonical.
        var (plain, _, _) = await Run(ConstantGraph());
        Assert.Equal(result.Output, plain!.Output);
    }

    [Fact]
    public async Task The_canonical_output_is_idempotent_and_equals_what_a_get_reads_back_field_by_field()
    {
        var (result, _, _) = await Run(ConstantGraph());
        var text = result!.Output!;
        Assert.True(JsonObjectShapes.TryCanonicalize(Shape, text, out var again, out var problem), problem);
        Assert.Equal(text, again);
        Assert.True(JsonObjectShapes.TryReadField(Shape, text, "zeta", out var zeta, out _));
        Assert.Equal("Ada", zeta);
        Assert.True(JsonObjectShapes.TryReadField(Shape, text, "qty", out var qty, out _));
        Assert.Equal(3L, qty);
        Assert.True(JsonObjectShapes.TryReadField(Shape, text, "tags", out var tags, out _));
        Assert.Equal("""["b","a"]""", ((JsonElement)tags!).GetRawText());
    }

    [Fact]
    public async Task A_make_evidence_value_is_the_canonical_object_with_the_json_wire_type()
    {
        var (result, _, events) = await Run(ConstantGraph());
        var evidence = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "make").Data!;
        using var document = JsonDocument.Parse(evidence);
        Assert.Equal("json", document.RootElement.GetProperty("dataType").GetString());
        Assert.Equal(result!.Output, document.RootElement.GetProperty("value").GetRawText());
    }

    [Fact]
    public async Task An_optional_field_without_a_wire_is_omitted_and_reading_it_fails_like_an_absent_input_field()
    {
        var (result, error, events) = await Run(ConstantGraph(skip: ["note", "tags"]));
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("""{"qty":3,"zeta":"Ada"}""", result.Output);

        var graph = ConstantGraph(skip: ["note", "tags"]);
        graph = graph with
        {
            Nodes = graph.Nodes.SetItem("output", new(NodeTypes.Output, "1.0.0")).Add("read", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("note", "string") }),
            Connections = graph.Connections.Remove("out").Add("a", new(new("make", "out"), new("read", "in"), "data")).Add("b", new(new("read", "out"), new("output", "in"), "data"))
        };
        var (_, readError, readEvents) = await Run(graph);
        Assert.NotNull(readError);
        Assert.Contains(readEvents, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId == "read" &&
            evt.Data!.Contains("Object get could not read field 'note': Field 'note' is absent from the object.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_scalar_type_and_scalar_array_pin_is_spelled_canonically()
    {
        var shape = new JsonObjectShape([Scalar("n", "number"), Scalar("b", "boolean"), Array("i", "integer"), Scalar("a", "integer"), Array("f", "number", false), Array("t", "boolean", false)]);
        var (result, error, events) = await Run(ConstantGraph(shape));
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("""{"a":3,"b":true,"f":[2,1],"i":[2,1],"n":1.5,"t":[true,false]}""", result.Output);
    }

    // ---- limits ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_sixteen_kib_cap_applies_to_the_assembled_canonical_text_and_fails_the_make()
    {
        var shape = new JsonObjectShape([Scalar("a", "string"), Scalar("b", "string")]);
        // Each constant fits the 16,384-character pin limit; together the canonical object does not.
        var (result, error, events) = await Run(ConstantGraph(shape, stringValue: new string('x', 9_000)));
        Assert.NotNull(error);
        Assert.Null(result);
        var failure = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId == "make");
        Assert.Contains("16384", failure.Data, StringComparison.Ordinal);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
        // Just under the cap runs.
        var (fits, fitsError, _) = await Run(ConstantGraph(shape, stringValue: new string('x', 8_000)));
        Assert.Null(fitsError);
        Assert.Equal(2 * 8_000 + """{"a":"","b":""}""".Length, fits!.Output!.Length);
    }

    // ---- the make output as a shape source at run time --------------------------------------------------------------

    [Fact]
    public async Task A_make_wired_into_a_pinned_child_with_a_shaped_input_runs_and_the_child_returns_the_canonical_object()
    {
        var childNodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Shape })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" });
        var child = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "child-echo", "input", childNodes,
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("v", new(new("input", "out"), new("output", "in"), "data")))
        { ExecutionConnections = Flow };
        var pinned = WorkflowRevision.Create(child, "t");
        var graph = ConstantGraph();
        graph = graph with
        {
            Nodes = graph.Nodes.Add("call", new(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(child.WorkflowId, pinned.RevisionId, 1, pinned.ContentHash, child) }),
            Connections = graph.Connections.Remove("out").Add("make-call", new(new("make", "out"), new("call", "in"), "data")).Add("call-out", new(new("call", "out"), new("output", "in"), "data")),
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("a", new(new("input", "then"), new("call", "execute"), "execution"))
                .Add("b", new(new("call", "out"), new("output", "execute"), "execution"))
        };
        var (result, error, events) = await Run(graph);
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("""{"note":"Ada","qty":3,"tags":["b","a"],"zeta":"Ada"}""", result.Output);
    }
}
