using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082, 2026-12-05 ruling "Make inside function bodies": gates (1) body validator, (2) shaped function output rule and the unchanged
/// caller contract, (3) body evaluator (determinism, failures, json budget), (4) golden bytes and hash, (5) reader fencing and
/// (6) guards and the extraction refusals. Scalar and scalar-array fields only; nested and list fields stay refused with a named code.
/// </summary>
public sealed class FunctionBodyObjectMakeTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static JsonObjectFieldShape Scalar(string id, string type, bool required = true) => ShapedJsonArrayFieldTests.Scalar(id, type, required);
    private static JsonObjectFieldShape Array(string id, string element, bool required = true) => ShapedJsonArrayFieldTests.Array(id, element, required);
    private static JsonObjectShape Shape(params JsonObjectFieldShape[] fields) => ShapedJsonArrayFieldTests.Shape(fields);

    /// <summary>name and qty are required; note and tags are optional (the pin of note is left unwired by <see cref="MakePerson"/>).</summary>
    internal static readonly JsonObjectShape Person = ShapedJsonObjectMakeTests.Person;

    private static ImmutableArray<ValidationIssue> Validate(GraphFunctionDefinition function, bool allowJsonPorts = true) =>
        GraphFunctionJson.Validate(function, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true,
            allowJsonArrays: true, allowJsonPorts: allowJsonPorts);

    /// <summary>Scalar inputs name, qty and tags wired to the make; the optional note pin has no wire; the make feeds a shaped json output.</summary>
    internal static GraphFunctionDefinition MakePerson(JsonObjectShape? outputShape = null, JsonObjectShape? makeShape = null) => new(
        "person.make", 1, "Make person", "Assembles a person object.",
        Sorted(("name", new GraphFunctionPort("Name", "string")), ("qty", new GraphFunctionPort("Qty", "integer")), ("tags", new GraphFunctionPort("Tags", "array<string>"))),
        Sorted(("person", new GraphFunctionPort("Person", WorkflowDataTypes.Json) { Shape = outputShape ?? Person })),
        Sorted(
            ("in-name", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "name" }),
            ("in-qty", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "qty" }),
            ("in-tags", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "tags" }),
            ("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = makeShape ?? Person }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "person" })),
        Sorted(
            ("w-name", new ConnectionDefinition(new("in-name", "out"), new("make", "name"), "data")),
            ("w-qty", new ConnectionDefinition(new("in-qty", "out"), new("make", "qty"), "data")),
            ("w-tags", new ConnectionDefinition(new("in-tags", "out"), new("make", "tags"), "data")),
            ("w-out", new ConnectionDefinition(new("make", "out"), new("output", "in"), "data"))));

    private static GraphFunctionDefinition WithConnections(GraphFunctionDefinition function, Func<ImmutableSortedDictionary<string, ConnectionDefinition>, ImmutableSortedDictionary<string, ConnectionDefinition>> change) =>
        function with { Connections = change(function.Connections) };

    private static Dictionary<string, GraphFunctionEvaluation> Inputs(string name = "Ada", long qty = 3, string tags = """["b","a"]""") => new()
    {
        ["name"] = new("string", name, []),
        ["qty"] = new("integer", qty, []),
        ["tags"] = new("array<string>", JsonDocument.Parse(tags).RootElement.Clone(), [])
    };

    /// <summary>A valid schema 2.0 workflow that wires constants into the pinned function and its json output into a shaped Output.</summary>
    private static WorkflowDefinition Caller(GraphFunctionDefinition function)
    {
        var call = new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) };
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0")).Add("call", call)
            .Add("n", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("a") })
            .Add("q", new(NodeTypes.IntegerConstant, "1.0.0") { IntegerConstant = new(1) })
            .Add("t", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new("string", "[\"a\"]") })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = function.Outputs["person"].Shape });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("n", "out"), new("call", "name"), "data"))
            .Add("b", new(new("q", "out"), new("call", "qty"), "data"))
            .Add("c", new(new("t", "out"), new("call", "tags"), "data"))
            .Add("d", new(new("call", "person"), new("output", "in"), "data"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "caller", "input", nodes, data)
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("x", new(new("input", "then"), new("output", "execute"), "execution"))
        };
    }

    /// <summary>Scalar ports only: a body make then a get reads the assembled qty back, so no json port crosses the function boundary.</summary>
    private static GraphFunctionDefinition MakeThenGet()
    {
        return new GraphFunctionDefinition("person.qty", 1, "Person qty", "Makes then reads.",
            Sorted(("name", new GraphFunctionPort("Name", "string")), ("qty", new GraphFunctionPort("Qty", "integer"))),
            Sorted(("qty", new GraphFunctionPort("Qty", "integer"))),
            Sorted(
                ("in-name", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "name" }),
                ("in-qty", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "qty" }),
                ("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Shape(Scalar("name", "string"), Scalar("qty", "integer")) }),
                ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("qty", "integer") }),
                ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "qty" })),
            Sorted(
                ("a", new ConnectionDefinition(new("in-name", "out"), new("make", "name"), "data")),
                ("b", new ConnectionDefinition(new("in-qty", "out"), new("make", "qty"), "data")),
                ("c", new ConnectionDefinition(new("make", "out"), new("get", "in"), "data")),
                ("d", new ConnectionDefinition(new("get", "out"), new("output", "in"), "data"))));
    }

    // ---- gate 1: body validator ----------------------------------------------------------------------------------

    [Fact]
    public void A_make_over_scalar_and_scalar_array_pins_validates_in_a_function_body_with_an_optional_pin_unwired()
    {
        Assert.Empty(Validate(MakePerson()));
        // The shipped refusal code is no longer reported for a scalar make.
        Assert.DoesNotContain(Validate(MakePerson()), issue => issue.Code == JsonObjectShapes.MakeFunctionCode);
    }

    [Fact]
    public void Without_the_json_port_gate_a_body_make_is_unsupported_and_the_message_names_its_reader_feature()
    {
        var issue = Assert.Single(Validate(MakePerson(), allowJsonPorts: false), candidate => candidate.Path == "graphFunction.definition.nodes.make");
        Assert.Equal("function.node.unsupported", issue.Code);
        Assert.Contains("object-make-node", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_required_pin_without_a_wire_is_named_and_a_doubled_pin_is_refused()
    {
        var unwired = WithConnections(MakePerson(), connections => connections.Remove("w-qty"));
        var missing = Assert.Single(Validate(unwired), issue => issue.Code == "object.make.pin.missing");
        Assert.Equal("graphFunction.definition.nodes.make.inputs.qty", missing.Path);
        // The unwired input then reaches no output; that is reported separately and is not a make rule.
        Assert.Contains(Validate(unwired), issue => issue.Code == "function.unused");
        var doubled = MakePerson() with
        {
            Inputs = MakePerson().Inputs.Add("alias", new("Alias", "string")),
            Nodes = MakePerson().Nodes.Add("in-alias", new(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "alias" })
        };
        doubled = WithConnections(doubled, connections => connections.Add("w-alias", new(new("in-alias", "out"), new("make", "name"), "data")));
        var degree = Assert.Single(Validate(doubled), issue => issue.Code == "function.input.degree");
        Assert.Equal("graphFunction.definition.nodes.make.inputs.name", degree.Path);
    }

    [Fact]
    public void A_mistyped_wire_and_an_undeclared_pin_are_refused_like_any_function_data_connection()
    {
        var mistyped = WithConnections(MakePerson(), connections => connections.SetItem("w-qty", new(new("in-name", "out"), new("make", "qty"), "data")));
        Assert.Contains(Validate(mistyped), issue => issue.Code == "function.edge.type" && issue.Path == "graphFunction.definition.connections.w-qty");
        var extra = WithConnections(MakePerson(), connections => connections.Add("w-extra", new(new("in-name", "out"), new("make", "nope"), "data")));
        Assert.Contains(Validate(extra), issue => issue.Code == "function.edge.type" && issue.Path == "graphFunction.definition.connections.w-extra");
    }

    [Fact]
    public void Nested_and_list_fields_are_refused_in_a_body_with_the_named_code_never_the_generic_one()
    {
        var nested = Shape(Scalar("name", "string"), new JsonObjectFieldShape("customer", "Customer", "object", true) { Shape = Shape(Scalar("age", "integer")) });
        var list = Shape(Scalar("name", "string"), new JsonObjectFieldShape("lines", "Lines", "array", true) { ElementShape = Shape(Scalar("sku", "string")) });
        foreach (var shape in new[] { nested, list })
        {
            var body = MakePerson() with { Nodes = MakePerson().Nodes.SetItem("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = shape }) };
            var issues = Validate(body);
            var issue = Assert.Single(issues, candidate => candidate.Code == JsonObjectShapes.MakeFunctionCode);
            Assert.Equal("graphFunction.definition.nodes.make.objectMake", issue.Path);
            Assert.Contains("scalar", issue.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(issues, candidate => candidate.Code is "function.node.unsupported" or "object.make.shape.nested" or "object.make.shape.elements");
        }
    }

    [Fact]
    public void A_body_make_requires_its_shape_and_allows_no_other_member_or_boundary_configuration()
    {
        var noShape = MakePerson() with { Nodes = MakePerson().Nodes.SetItem("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0")) };
        Assert.Contains(Validate(noShape), issue => issue.Code == "object.make.configuration" && issue.Path == "graphFunction.definition.nodes.make.objectMake");
        var malformed = MakePerson() with { Nodes = MakePerson().Nodes.SetItem("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Shape(Scalar("1bad", "string")) }) };
        Assert.Contains(Validate(malformed), issue => issue.Code == "object.shape" && issue.Path == "graphFunction.definition.nodes.make.objectMake");
        var port = MakePerson() with { Nodes = MakePerson().Nodes.SetItem("make", MakePerson().Nodes["make"] with { FunctionPortId = "name" }) };
        Assert.Contains(Validate(port), issue => issue.Code == "function.configuration" && issue.Path == "graphFunction.definition.nodes.make");
        var shaped = MakePerson() with { Nodes = MakePerson().Nodes.SetItem("make", MakePerson().Nodes["make"] with { OutputShape = Person }) };
        Assert.Contains(Validate(shaped), issue => issue.Code == "graphFunction.node.shape.unexpected");
        // The member stays unexpected on every other body node.
        var stray = MakePerson() with { Nodes = MakePerson().Nodes.SetItem("in-name", MakePerson().Nodes["in-name"] with { ObjectMake = Person }) };
        Assert.Contains(Validate(stray), issue => issue.Code == "function.configuration");
    }

    // ---- gate 2: shaped function output rule ---------------------------------------------------------------------

    [Fact]
    public void A_make_source_feeds_a_shaped_output_through_the_compatibility_check_and_a_mismatch_is_named()
    {
        // The output may relax a required make field to optional; a closed output cannot drop a field the make can emit.
        Assert.Empty(Validate(MakePerson(outputShape: Shape(Scalar("name", "string", false), Scalar("qty", "integer"), Scalar("note", "string", false), Array("tags", "string", false)))));
        var narrower = Assert.Single(Validate(MakePerson(outputShape: Shape(Scalar("name", "string"), Scalar("qty", "integer")))), issue => issue.Code == "object.shape.incompatible");
        Assert.Contains("closed target would reject it", narrower.Message, StringComparison.Ordinal);
        var mismatch = Assert.Single(Validate(MakePerson(outputShape: Shape(Scalar("name", "string"), Scalar("qty", "string")))), issue => issue.Code == "object.shape.incompatible");
        Assert.Equal("graphFunction.definition.outputs.person.shape", mismatch.Path);
        // An optional make field cannot satisfy a required output field.
        var optionalToRequired = Assert.Single(Validate(MakePerson(outputShape: Shape(Scalar("name", "string"), Scalar("qty", "integer"), Scalar("note", "string")))), issue => issue.Code == "object.shape.incompatible");
        Assert.Contains("note", optionalToRequired.Message, StringComparison.Ordinal);
        // The pure passthrough rule and an unshaped source are unchanged.
        Assert.Empty(Validate(GraphFunctionJsonPortTests.Passthrough()));
        Assert.DoesNotContain(Validate(MakePerson()), issue => issue.Code == "graphFunction.shape.source-required");
    }

    [Fact]
    public void Only_a_well_formed_scalar_make_is_a_function_shape_source()
    {
        var function = MakePerson();
        Assert.Equal(Person, JsonObjectShapes.SourceShape(function, new PortReference("make", "out")));
        Assert.Null(JsonObjectShapes.SourceShape(function, new PortReference("make", "nope")));
        var nested = function with { Nodes = function.Nodes.SetItem("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0")
            { ObjectMake = Shape(new JsonObjectFieldShape("customer", "Customer", "object", true) { Shape = Shape(Scalar("age", "integer")) }) }) };
        Assert.Null(JsonObjectShapes.SourceShape(nested, new PortReference("make", "out")));
        var malformed = function with { Nodes = function.Nodes.SetItem("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Shape(Scalar("1bad", "string")) }) };
        Assert.Null(JsonObjectShapes.SourceShape(malformed, new PortReference("make", "out")));
    }

    [Fact]
    public void A_get_over_a_body_make_validates_with_the_unchanged_source_check_and_evaluates_to_the_assembled_field()
    {
        var function = MakeThenGet();
        Assert.Empty(Validate(function));
        var wrongType = function with { Nodes = function.Nodes.SetItem("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("qty", "string") }) };
        Assert.Contains(Validate(wrongType), issue => issue.Code is "object.get.source" or "function.edge.type");
        var missing = function with { Nodes = function.Nodes.SetItem("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("nope", "integer") }) };
        Assert.Contains(Validate(missing), issue => issue.Code == "object.get.source");
        var inputs = new Dictionary<string, GraphFunctionEvaluation> { ["name"] = new("string", "Ada", []), ["qty"] = new("integer", 7L, []) };
        Assert.Equal(7L, GraphFunctionJson.Evaluate(function, inputs, "qty", () => 1).Value);
    }

    [Fact]
    public void The_output_shape_callers_see_is_the_declared_port_shape_and_never_the_make_shape()
    {
        var relaxed = Shape(Scalar("name", "string", false), Scalar("qty", "integer"), Scalar("note", "string", false), Array("tags", "string", false));
        var function = MakePerson(outputShape: relaxed);
        Assert.Empty(Validate(function));
        var call = new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) };
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "caller", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty.Add("input", new(NodeTypes.Input, "1.0.0")).Add("call", call),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty);
        var seen = JsonObjectShapes.SourceShape(definition, new PortReference("call", "person"));
        Assert.Equal(relaxed, seen);
        Assert.NotEqual(Person, seen);
        // Inputs of the call are the declared scalar ports; a body make adds no call input shape.
        Assert.Null(JsonObjectShapes.FunctionCallInputShape(call, "name"));
        Assert.Equal(["name", "qty", "tags"], function.Inputs.Keys.ToArray());
    }

    // ---- gate 3: body evaluator ----------------------------------------------------------------------------------

    [Fact]
    public void The_body_evaluator_emits_the_canonical_object_deterministically_with_evidence()
    {
        var first = GraphFunctionJson.Evaluate(MakePerson(), Inputs(), "person", () => 1);
        Assert.Equal("json", first.DataType);
        Assert.Equal("""{"name":"Ada","qty":3,"tags":["b","a"]}""", first.Value);
        var again = GraphFunctionJson.Evaluate(MakePerson(), Inputs(), "person", () => 1);
        Assert.Equal(first.Value, again.Value);
        Assert.Equal(first.Values.Select(value => (value.NodeId, value.PortId, value.Value.ToString())), again.Values.Select(value => (value.NodeId, value.PortId, value.Value.ToString())));
        Assert.Contains(first.Values, value => value.NodeId == "make" && value.PortId == "out" && value.Value is string text && text == (string)first.Value);
        // What the body makes is exactly what a direct shared TryMake assembly writes.
        Assert.True(JsonObjectShapes.TryMake(Person, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = "Ada", ["qty"] = 3L, ["tags"] = JsonDocument.Parse("""["b","a"]""").RootElement.Clone()
        }, out var direct, out _));
        Assert.Equal(direct, first.Value);
    }

    [Fact]
    public void A_body_make_failure_is_attributed_to_the_make_node()
    {
        var surrogate = Assert.Throws<GraphFunctionEvaluationException>(() => GraphFunctionJson.Evaluate(MakePerson(), Inputs(name: "bad\uD800"), "person", () => 1));
        Assert.Equal("make", surrogate.NodeId);
        Assert.Contains("Unicode", surrogate.Message, StringComparison.Ordinal);
        var tooLarge = Assert.Throws<GraphFunctionEvaluationException>(() => GraphFunctionJson.Evaluate(MakePerson(), Inputs(name: new string('x', 16_380)), "person", () => 1));
        Assert.Equal("make", tooLarge.NodeId);
        Assert.Contains("16384", tooLarge.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_body_make_output_is_charged_to_the_json_budget_and_an_exceeded_budget_fails()
    {
        var budget = new GraphFunctionEvaluationBudget();
        var result = GraphFunctionJson.Evaluate(MakePerson(), Inputs(), "person", () => 1, budget);
        var bytes = System.Text.Encoding.UTF8.GetByteCount((string)result.Value);
        Assert.True(budget.RetainedArrayBytes >= bytes, $"charged {budget.RetainedArrayBytes} of {bytes}");
        var nearlyFull = new GraphFunctionEvaluationBudget();
        nearlyFull.RecordOutput(WorkflowDataTypes.Json, new string('y', GraphFunctionEvaluationBudget.MaximumAggregateArrayBytes - 4));
        var failure = Assert.Throws<GraphFunctionEvaluationException>(() => GraphFunctionJson.Evaluate(MakePerson(), Inputs(), "person", () => 1, nearlyFull));
        Assert.Contains("aggregate limit", failure.Message, StringComparison.Ordinal);
    }

    // ---- gate 4: golden bytes and hash ---------------------------------------------------------------------------

    [Fact]
    public void A_function_with_a_make_has_pinned_canonical_bytes_and_hash_and_round_trips_with_a_stable_hash()
    {
        var function = MakePerson();
        var bytes = GraphFunctionJson.Serialize(function);
        Assert.Contains("""{"type":"core.object.make","typeVersion":"1.0.0","objectMake":{"fields":[""", bytes, StringComparison.Ordinal);
        Assert.Equal(GoldenBytes, bytes);
        Assert.Equal(GoldenHash, GraphFunctionJson.ComputeHash(function));
        var restored = GraphFunctionJson.Deserialize(bytes);
        Assert.Equal(Person, restored.Nodes["make"].ObjectMake);
        Assert.Equal(GoldenHash, GraphFunctionJson.ComputeHash(restored));
        Assert.Equal(bytes, GraphFunctionJson.Serialize(restored));
    }

    private const string GoldenBytes =
        """{"functionId":"person.make","version":1,"displayName":"Make person","description":"Assembles a person object.","inputs":{"name":{"displayName":"Name","dataType":"string"},"qty":{"displayName":"Qty","dataType":"integer"},"tags":{"displayName":"Tags","dataType":"array\u003Cstring\u003E"}},"outputs":{"person":{"displayName":"Person","dataType":"json","shape":{"fields":[{"id":"name","name":"Display name","type":"string","required":true},{"id":"qty","name":"Display qty","type":"integer","required":true},{"id":"note","name":"Display note","type":"string","required":false},{"id":"tags","name":"Display tags","type":"array","required":false,"element":"string"}]}}},"nodes":{"in-name":{"type":"core.function.input","typeVersion":"1.0.0","functionPortId":"name"},"in-qty":{"type":"core.function.input","typeVersion":"1.0.0","functionPortId":"qty"},"in-tags":{"type":"core.function.input","typeVersion":"1.0.0","functionPortId":"tags"},"make":{"type":"core.object.make","typeVersion":"1.0.0","objectMake":{"fields":[{"id":"name","name":"Display name","type":"string","required":true},{"id":"qty","name":"Display qty","type":"integer","required":true},{"id":"note","name":"Display note","type":"string","required":false},{"id":"tags","name":"Display tags","type":"array","required":false,"element":"string"}]}},"output":{"type":"core.function.output","typeVersion":"1.0.0","functionPortId":"person"}},"connections":{"w-name":{"source":{"nodeId":"in-name","portId":"out"},"target":{"nodeId":"make","portId":"name"},"kind":"data"},"w-out":{"source":{"nodeId":"make","portId":"out"},"target":{"nodeId":"output","portId":"in"},"kind":"data"},"w-qty":{"source":{"nodeId":"in-qty","portId":"out"},"target":{"nodeId":"make","portId":"qty"},"kind":"data"},"w-tags":{"source":{"nodeId":"in-tags","portId":"out"},"target":{"nodeId":"make","portId":"tags"},"kind":"data"}}}""";
    private const string GoldenHash = "55f39c13578149235369249d2db5b0458397c8daecedb1495bd2f1c0d19b33f2";

    // ---- gate 5: reader fencing ----------------------------------------------------------------------------------

    private sealed record OldNode(
        [property: JsonPropertyName("type"), JsonRequired] string Type,
        [property: JsonPropertyName("typeVersion"), JsonRequired] string TypeVersion)
    {
        [JsonPropertyName("functionPortId")] public string? FunctionPortId { get; init; }
        [JsonPropertyName("stringConstant")] public JsonElement? StringConstant { get; init; }
    }

    private sealed record OldFunction([property: JsonPropertyName("nodes"), JsonRequired] Dictionary<string, OldNode> Nodes);

    private static readonly JsonSerializerOptions OldReader = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private static string NodesOnly(string json) => new JsonObject { ["nodes"] = JsonNode.Parse(json)!["nodes"]!.DeepClone() }.ToJsonString();

    [Fact]
    public void Required_features_of_a_function_and_of_a_workflow_that_pins_it_name_both_make_rows_and_only_a_make_does()
    {
        var function = MakePerson();
        Assert.Contains("object-make-node", WorkflowRequiredFeatures.Of(function));
        Assert.Contains("object-make-shape", WorkflowRequiredFeatures.Of(function));
        Assert.Contains("shaped-json-function-ports", WorkflowRequiredFeatures.Of(function));
        Assert.DoesNotContain("object-make-node", WorkflowRequiredFeatures.Of(GraphFunctionJsonPortTests.Passthrough()));
        Assert.DoesNotContain("object-make-shape", WorkflowRequiredFeatures.Of(GraphFunctionPortShapeSeamTests.AppendSuffix()));
        var caller = Caller(function);
        Assert.Contains("object-make-node", WorkflowRequiredFeatures.Of(caller));
        Assert.Contains("object-make-shape", WorkflowRequiredFeatures.Of(caller));
        Assert.Contains("object-make-shape", WorkflowRequiredFeatures.Of(WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(caller, WorkflowLayout.Create(caller)))));
    }

    [Fact]
    public void An_older_strict_reader_fails_closed_on_the_real_function_make_member_and_the_member_row_names_it()
    {
        var json = NodesOnly(GraphFunctionJson.Serialize(MakePerson()));
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldFunction>(json, OldReader));
        Assert.Contains("'objectMake'", error.Message, StringComparison.Ordinal);
        Assert.Equal("object-make-shape", ReaderFeatureRegistry.Default.Classify(error)!.Id);
        // A function without a make still loads in that older reader.
        Assert.NotNull(JsonSerializer.Deserialize<OldFunction>(NodesOnly(GraphFunctionJson.Serialize(GraphFunctionPortShapeSeamTests.AppendSuffix())), OldReader));
    }

    [Fact]
    public void The_body_unsupported_node_message_names_the_reader_feature_for_a_registered_node_type_like_the_top_level_one()
    {
        GraphFunctionDefinition WithFutureNode() => MakePerson() with
        {
            Nodes = MakePerson().Nodes.SetItem("make", new NodeDefinition("core.future.widget", "1.0.0"))
        };
        var generic = Assert.Single(Validate(WithFutureNode()), issue => issue.Code == "function.node.unsupported");
        Assert.DoesNotContain("requires newer reader", generic.Message, StringComparison.Ordinal);
        using (ReaderFeatureRegistry.Use(new([new("future-widget", "Future widget", ["**.type=core.future.widget"])])))
        {
            var named = Assert.Single(Validate(WithFutureNode()), issue => issue.Code == "function.node.unsupported");
            Assert.Equal("graphFunction.definition.nodes.make", named.Path);
            Assert.Contains("requires newer reader: future-widget", named.Message, StringComparison.Ordinal);
        }
        // A registered node type this build knows but a body does not admit (here, a make below the json gate) names its feature without claiming a newer reader.
        var known = Assert.Single(Validate(MakePerson(), allowJsonPorts: false), issue => issue.Path == "graphFunction.definition.nodes.make");
        Assert.DoesNotContain("requires newer reader", known.Message, StringComparison.Ordinal);
        Assert.Contains("object-make-node", known.Message, StringComparison.Ordinal);
    }

    // ---- gate 6: guards and extraction ---------------------------------------------------------------------------

    [Fact]
    public void A_make_is_a_shape_source_for_a_function_output_so_the_output_shape_edits_follow_it()
    {
        var function = MakePerson();
        Assert.Equal(Person, GraphFunctionShapeEditing.ConnectedShape(function, "person"));
        var copied = GraphFunctionShapeEditing.SetOutputShapeFromSource(function with { Outputs = function.Outputs.SetItem("person", new("Person", WorkflowDataTypes.Json)) }, "person");
        Assert.Equal(Person, copied.Outputs["person"].Shape);
        Assert.Empty(Validate(copied));
        // Dropping the shape leaves a json port without one, which the validator refuses exactly as for a passthrough.
        Assert.Contains(Validate(GraphFunctionShapeEditing.RemoveOutputShape(function, "person")), issue => issue.Code == "graphFunction.port.json.shape-required");
    }

    [Fact]
    public void A_function_whose_body_makes_cannot_be_the_target_of_extraction_and_the_workflow_make_stays_refused()
    {
        var function = MakePerson();
        var source = Caller(function);
        var layout = WorkflowLayout.Create(source);
        // A selection holding the call, or one cutting the shaped wire out of it, is refused: the call has dynamic pins and its output is a shape source.
        var withCall = Assert.Throws<ArgumentException>(() => GraphFunctionExtraction.Prepare(source, layout, ["call"], "call.fn", 1, "Call", "", "call-2"));
        Assert.Contains("not a supported stateless pure data node", withCall.Message, StringComparison.Ordinal);
        // The original refusal for a workflow make is unchanged by lifting the body refusal.
        var graph = ShapedJsonObjectMakeTests.MakeGraph();
        var extract = Assert.Throws<ArgumentException>(() => GraphFunctionExtraction.Prepare(graph, WorkflowLayout.Create(graph), ["make"], "make.fn", 1, "Make", "", "call-make"));
        Assert.Contains("Make object", extract.Message, StringComparison.Ordinal);
    }

    // ---- gate 7: agent function-tools surface --------------------------------------------------------------------

    [Fact]
    public void The_agent_function_tools_surface_refuses_a_function_whose_body_makes_even_with_scalar_only_ports()
    {
        static WorkflowDefinition Agent(GraphFunctionDefinition function) => new(
            WorkflowSchemaVersions.UnifiedWorkflowGraph, "agent-function", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0")),
                ("agent", new NodeDefinition(NodeTypes.Agent, "1.0.0", Agent: new AgentConfiguration("provider", null, "Use the function.", [])
                {
                    GraphFunctionTools = [new GraphFunctionConfiguration(function, GraphFunctionJson.ComputeHash(function))]
                })),
                ("output", new NodeDefinition(NodeTypes.Output, "1.0.0"))),
            Sorted(("agent-result", new ConnectionDefinition(new("agent", "out"), new("output", "in"), "data"))))
        {
            ExecutionConnections = Sorted(
                ("activate-agent", new ConnectionDefinition(new("input", "then"), new("agent", "execute"), "execution")),
                ("agent-completed", new ConnectionDefinition(new("agent", "out"), new("output", "execute"), "execution")))
        };

        // A scalar-only pure function is assignable; the same shape of function whose body makes and reads an object is not (the surface admits no json node),
        // and a function that returns a made object has a json port, which the surface already refuses. Both refusals use the one existing code.
        Assert.DoesNotContain(WorkflowValidator.Validate(Agent(GraphFunctionPortShapeSeamTests.AppendSuffix())), issue => issue.Code == "agent.graphFunctionTools");
        Assert.Contains(WorkflowValidator.Validate(Agent(MakeThenGet())), issue => issue.Code == "agent.graphFunctionTools");
        Assert.Contains(WorkflowValidator.Validate(Agent(MakePerson())), issue => issue.Code == "agent.graphFunctionTools");
        // The same scalar-port function is valid as a workflow call, so the refusal is the tool surface's and not the body's.
        Assert.Empty(Validate(MakeThenGet()));
    }
}
