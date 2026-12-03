using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082, increment A (2026-12-03 ruling): array-of-scalar fields in closed-object shapes. <c>type: "array"</c> plus an
/// init-only <c>element</c> member; existing shapes keep their bytes; the reader row <c>shaped-json-array-fields</c> names the feature.
/// </summary>
public sealed class ShapedJsonArrayFieldTests
{
    internal static JsonObjectFieldShape Scalar(string id, string type, bool required = true) => new(id, $"Display {id}", type, required);
    internal static JsonObjectFieldShape Array(string id, string element, bool required = true) => new(id, $"Display {id}", "array", required) { Element = element };
    internal static JsonObjectShape Shape(params JsonObjectFieldShape[] fields) => new([.. fields]);

    internal static readonly JsonObjectShape Basket = Shape(
        Array("tags", "string"), Array("counts", "integer"), Array("ratios", "number"), Array("flags", "boolean"), Scalar("note", "string", false));

    private static string Compact(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!.ToJsonString();

    private static string Wire(JsonObjectShape shape) => JsonSerializer.Serialize(shape, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    // ---- shape well-formedness ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("string")]
    [InlineData("integer")]
    [InlineData("number")]
    [InlineData("boolean")]
    public void An_array_field_with_a_scalar_element_is_well_formed(string element) =>
        Assert.Null(JsonObjectShapes.Validate(Shape(Array("items", element))));

    [Fact]
    public void An_array_field_requires_a_scalar_element_and_a_scalar_field_forbids_one()
    {
        Assert.Contains("requires an element type", JsonObjectShapes.Validate(Shape(Scalar("a", "array"))));
        Assert.Contains("element type 'json'", JsonObjectShapes.Validate(Shape(Array("a", "json"))));
        Assert.Contains("element type 'array<string>'", JsonObjectShapes.Validate(Shape(Array("a", "array<string>"))));
        Assert.Contains("element type 'array'", JsonObjectShapes.Validate(Shape(Array("a", "array"))));
        Assert.Contains("element type 'object'", JsonObjectShapes.Validate(Shape(Array("a", "object"))));
        Assert.Contains("element type ''", JsonObjectShapes.Validate(Shape(Array("a", ""))));
        Assert.Contains("not an array", JsonObjectShapes.Validate(Shape(new JsonObjectFieldShape("a", "A", "string", true) { Element = "string" })));
        Assert.Contains("not an array", JsonObjectShapes.Validate(Shape(new JsonObjectFieldShape("a", "A", "integer", true) { Element = "integer" })));
        // The element is never encoded in the type string: array<string> stays an unsupported type, as before.
        Assert.NotNull(JsonObjectShapes.Validate(Shape(Scalar("a", "array<string>"))));
        Assert.Contains("'a'", JsonObjectShapes.Validate(Shape(Array("a", "json"))));
    }

    [Fact]
    public void The_scalar_field_type_set_is_unchanged_so_get_and_retype_still_reject_array()
    {
        Assert.False(JsonObjectShapes.IsFieldType("array"));
        Assert.True(JsonObjectShapes.IsFieldType("string"));
    }

    // ---- serialization --------------------------------------------------------------------------------------------

    [Fact]
    public void Scalar_shapes_serialize_without_an_element_member_and_array_fields_append_it()
    {
        Assert.Equal("""{"fields":[{"id":"a","name":"A","type":"string","required":true}]}""",
            Wire(Shape(new JsonObjectFieldShape("a", "A", "string", true))));
        Assert.Equal("""{"fields":[{"id":"t","name":"T","type":"array","required":false,"element":"integer"}]}""",
            Wire(Shape(new JsonObjectFieldShape("t", "T", "array", false) { Element = "integer" })));
    }

    [Fact]
    public void An_array_field_round_trips_through_the_workflow_serializer_with_a_stable_hash()
    {
        var graph = ArrayGraph(Basket);
        var text = WorkflowJson.Serialize(graph);
        Assert.Contains("\"type\":\"array\",\"required\":true,\"element\":\"string\"", Compact(text), StringComparison.Ordinal);
        var restored = WorkflowJson.Deserialize(text);
        Assert.Equal(text, WorkflowJson.Serialize(restored));
        Assert.Equal(WorkflowJson.ComputeHash(graph), WorkflowJson.ComputeHash(restored));
        Assert.Equal("string", restored.Nodes["input"].InputShape!.Fields[0].Element);
    }

    [Theory]
    [InlineData("""{"id":"a","name":"A","type":"array","required":true}""", "requires an element type")]
    [InlineData("""{"id":"a","name":"A","type":"array","required":true,"element":"json"}""", "unsupported element type")]
    [InlineData("""{"id":"a","name":"A","type":"string","required":true,"element":"string"}""", "not an array")]
    public void The_reader_rejects_a_malformed_array_field(string field, string expected)
    {
        var json = ReaderJson(field);
        Assert.Contains(expected, Assert.ThrowsAny<Exception>(() => WorkflowJson.Deserialize(json)).Message, StringComparison.Ordinal);
    }

    private static string ReaderJson(string field) =>
        """{"schemaVersion":"2.0","workflowId":"p","entryNodeId":"input","nodes":{"input":{"type":"core.input","typeVersion":"1.0.0","inputDataType":"json","inputShape":{"fields":[@FIELD@]}},"output":{"type":"core.output","typeVersion":"1.0.0","outputDataType":"json"}},"connections":{"v":{"source":{"nodeId":"input","portId":"out"},"target":{"nodeId":"output","portId":"in"},"kind":"data"}},"executionConnections":{"f":{"source":{"nodeId":"input","portId":"then"},"target":{"nodeId":"output","portId":"execute"},"kind":"execution"}}}"""
            .Replace("@FIELD@", field, StringComparison.Ordinal);

    // ---- value validation and canonical form ---------------------------------------------------------------------

    [Theory]
    [InlineData("""{"tags":["b","a"],"counts":[1],"ratios":[1.5],"flags":[true]}""", null)]
    [InlineData("""{"tags":[],"counts":[],"ratios":[],"flags":[]}""", null)]
    [InlineData("""{"counts":[],"ratios":[],"flags":[]}""", "Required field 'tags' is missing.")]
    [InlineData("""{"tags":"a","counts":[],"ratios":[],"flags":[]}""", "Field 'tags' must be an array of string values.")]
    [InlineData("""{"tags":null,"counts":[],"ratios":[],"flags":[]}""", "Field 'tags' must be an array of string values.")]
    [InlineData("""{"tags":["a",1],"counts":[],"ratios":[],"flags":[]}""", "Field 'tags' item 1 must be a string value.")]
    [InlineData("""{"tags":["a",null],"counts":[],"ratios":[],"flags":[]}""", "Field 'tags' item 1 must be a string value.")]
    [InlineData("""{"tags":[["a"]],"counts":[],"ratios":[],"flags":[]}""", "Field 'tags' item 0 must be a string value.")]
    [InlineData("""{"tags":[{"a":1}],"counts":[],"ratios":[],"flags":[]}""", "Field 'tags' item 0 must be a string value.")]
    [InlineData("""{"tags":[],"counts":[1.5],"ratios":[],"flags":[]}""", "Field 'counts' item 0 must be an integer value.")]
    [InlineData("""{"tags":[],"counts":[],"ratios":[1e999],"flags":[]}""", "Field 'ratios' item 0 must be a number value.")]
    [InlineData("""{"tags":[],"counts":[],"ratios":[],"flags":["true"]}""", "Field 'flags' item 0 must be a boolean value.")]
    public void Array_fields_are_validated_item_by_item_with_a_clear_error(string json, string? expected) =>
        Assert.Equal(expected, JsonObjectShapes.ValidateValue(Basket, json));

    [Fact]
    public void An_array_holds_at_most_sixty_four_items()
    {
        var shape = Shape(Array("tags", "integer"));
        string Items(int count) => "{\"tags\":[" + string.Join(',', Enumerable.Range(0, count)) + "]}";
        Assert.Null(JsonObjectShapes.ValidateValue(shape, Items(JsonObjectShapeLimits.MaximumArrayItems)));
        Assert.True(JsonObjectShapes.TryCanonicalize(shape, Items(64), out _, out var ok), ok);
        Assert.Equal(64, JsonObjectShapeLimits.MaximumArrayItems);
        Assert.Equal("Field 'tags' may hold at most 64 items.", JsonObjectShapes.ValidateValue(shape, Items(65)));
        Assert.False(JsonObjectShapes.TryCanonicalize(shape, Items(65), out var canonical, out var error));
        Assert.Equal(string.Empty, canonical);
        Assert.Contains("at most 64", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Canonical_form_keeps_item_order_sorts_keys_and_uses_the_shared_scalar_encoder()
    {
        const string input = """{ "tags": ["b", "a", "é"], "ratios": [1.50, -0, 2], "flags": [true,false], "counts": [3, -0, 1] }""";
        Assert.True(JsonObjectShapes.TryCanonicalize(Basket, input, out var canonical, out var error), error);
        Assert.Equal("{\"counts\":[3,0,1],\"flags\":[true,false],\"ratios\":[1.5,0,2],\"tags\":[\"b\",\"a\",\"\\u00E9\"]}", canonical);
        Assert.True(JsonObjectShapes.TryCanonicalize(Basket, canonical, out var again, out _));
        Assert.Equal(canonical, again);
    }

    [Fact]
    public void An_array_value_that_fits_as_input_is_rejected_when_escaping_expands_the_canonical_text()
    {
        var shape = Shape(Array("tags", "string"));
        var item = new string('é', 200);
        var raw = "{\"tags\":[" + string.Join(',', Enumerable.Repeat($"\"{item}\"", 64)) + "]}";
        Assert.True(raw.Length < JsonObjectShapeLimits.MaximumPayloadCharacters);
        Assert.Null(JsonObjectShapes.ValidateValue(shape, raw));
        Assert.False(JsonObjectShapes.TryCanonicalize(shape, raw, out var canonical, out var error));
        Assert.Equal(string.Empty, canonical);
        Assert.Contains("exceeds 16384 characters in canonical form", error!.Replace(",", ""), StringComparison.Ordinal);
    }

    [Fact]
    public void Reading_an_array_field_returns_the_canonical_array_and_absence_is_an_error()
    {
        Assert.True(JsonObjectShapes.TryReadField(Basket, """{"tags":["b","a"],"counts":[],"ratios":[],"flags":[]}""", "tags", out var value, out var error), error);
        var array = Assert.IsType<JsonElement>(value);
        Assert.Equal("""["b","a"]""", array.GetRawText());
        Assert.True(JsonObjectShapes.TryReadField(Basket, """{"tags":[],"counts":[1,2],"ratios":[],"flags":[]}""", "counts", out var counts, out _));
        Assert.Equal("[1,2]", Assert.IsType<JsonElement>(counts).GetRawText());

        var optional = Shape(Array("tags", "string", required: false));
        Assert.False(JsonObjectShapes.TryReadField(optional, "{}", "tags", out _, out var absent));
        Assert.Equal("Field 'tags' is absent from the object.", absent);
    }

    // ---- compatibility --------------------------------------------------------------------------------------------

    [Fact]
    public void Compatibility_requires_equal_type_and_element_and_keeps_the_optional_to_required_rule()
    {
        Assert.Null(JsonObjectShapes.CheckCompatible(Shape(Array("t", "string")), Shape(Array("t", "string"))));
        Assert.Null(JsonObjectShapes.CheckCompatible(Shape(Array("t", "string")), Shape(Array("t", "string", required: false))));
        Assert.Contains("optional in the source", JsonObjectShapes.CheckCompatible(Shape(Array("t", "string", false)), Shape(Array("t", "string"))));
        Assert.Contains("'t'", JsonObjectShapes.CheckCompatible(Shape(Array("t", "string")), Shape(Array("t", "integer"))));
        Assert.Contains("array", JsonObjectShapes.CheckCompatible(Shape(Array("t", "string")), Shape(Scalar("t", "string"))));
        Assert.Contains("array", JsonObjectShapes.CheckCompatible(Shape(Scalar("t", "string")), Shape(Array("t", "string"))));
        Assert.NotNull(JsonObjectShapes.CheckCompatible(Shape(Array("t", "string")), Shape(Array("t", "number"))));
        Assert.Null(JsonObjectShapes.CheckCompatible(Shape(Array("t", "string")), Shape(Array("t", "string") with { Name = "Renamed" })));
    }

    // ---- workflow validation --------------------------------------------------------------------------------------

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
        .Add("x", new(new("input", "then"), new("output", "execute"), "execution"));

    /// <summary>Input (shaped json) → get → ArrayLength(string) → IntegerToString → Output.</summary>
    internal static WorkflowDefinition ArrayGraph(JsonObjectShape? shape, string field = "tags", string getType = "array<string>", string lengthElement = "string")
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = shape })
            .Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(field, getType) })
            .Add("length", new(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = lengthElement })
            .Add("text", new(NodeTypes.IntegerToString, "1.0.0"))
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("get", "in"), "data"))
            .Add("b", new(new("get", "out"), new("length", "in"), "data"))
            .Add("c", new(new("length", "out"), new("text", "in"), "data"))
            .Add("d", new(new("text", "out"), new("output", "in"), "data"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "array-fields", "input", nodes, data) { ExecutionConnections = Flow };
    }

    private static string[] Codes(WorkflowDefinition definition) => [.. WorkflowValidator.Validate(definition).Select(issue => issue.Code)];

    [Fact]
    public void Object_get_of_an_array_field_validates_and_derives_the_array_wire_type()
    {
        var graph = ArrayGraph(Basket);
        Assert.Empty(WorkflowValidator.Validate(graph));
        Assert.Equal([new WorkflowPort("out", "array<string>")], WorkflowPorts.ExplicitDataOutputs(graph.Nodes["get"]).ToArray());
        Assert.Empty(WorkflowValidator.Validate(ArrayGraph(Basket, "counts", "array<integer>", "integer")));
    }

    [Theory]
    [InlineData("tags", "string", "string", "object.get.source")]
    [InlineData("tags", "array<integer>", "integer", "object.get.source")]
    [InlineData("counts", "array<string>", "string", "object.get.source")]
    [InlineData("tags", "array<json>", "json", "object.get.configuration")]
    [InlineData("tags", "array", "string", "object.get.configuration")]
    [InlineData("note", "array<string>", "string", "object.get.source")]
    [InlineData("tags", "array<array<string>>", "string", "object.get.configuration")]
    public void Object_get_of_an_array_field_must_name_the_declared_array_type(string field, string getType, string lengthElement, string code) =>
        Assert.Contains(code, Codes(ArrayGraph(Basket, field, getType, lengthElement)));

    [Fact]
    public void A_scalar_get_type_against_an_array_field_and_the_reverse_are_both_rejected()
    {
        Assert.Contains("object.get.source", Codes(ArrayGraph(Shape(Scalar("tags", "string")), "tags", "array<string>")));
    }

    [Fact]
    public void A_malformed_array_field_is_an_object_shape_diagnostic()
    {
        var graph = ArrayGraph(Shape(Scalar("tags", "array")));
        Assert.Contains("object.shape", Codes(graph));
        Assert.Contains("object.shape", Codes(ArrayGraph(Shape(Array("tags", "json")))));
    }

    // ---- shaped Output and workflow-call boundaries --------------------------------------------------------------

    private static WorkflowDefinition PassThrough(JsonObjectShape? input, JsonObjectShape? output)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = input })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = output });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("v", new(new("input", "out"), new("output", "in"), "data"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "pass", "input", nodes, data) { ExecutionConnections = Flow };
    }

    [Fact]
    public void A_shaped_output_is_checked_against_an_array_field_of_its_wired_source()
    {
        Assert.Empty(WorkflowValidator.Validate(PassThrough(Basket, Basket)));
        var elementMismatch = Shape([.. Basket.Fields.Select(field => field.Id == "tags" ? field with { Element = "integer" } : field)]);
        Assert.Contains("object.shape.incompatible", Codes(PassThrough(Basket, elementMismatch)));
        var scalarMismatch = Shape([.. Basket.Fields.Select(field => field.Id == "tags" ? Scalar("tags", "string") : field)]);
        Assert.Contains("object.shape.incompatible", Codes(PassThrough(Basket, scalarMismatch)));
    }

    [Fact]
    public void A_child_output_array_field_is_readable_in_the_parent_across_the_call_and_a_pinned_child_keeps_its_hash()
    {
        var child = PassThrough(Basket, Basket) with { WorkflowId = "child" };
        var pinned = WorkflowRevision.Create(child, "t");
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Basket })
            .Add("call", new(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(child.WorkflowId, pinned.RevisionId, 1, pinned.ContentHash, child) })
            .Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("tags", "array<string>") })
            .Add("length", new(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" })
            .Add("text", new(NodeTypes.IntegerToString, "1.0.0"))
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("call", "in"), "data"))
            .Add("b", new(new("call", "out"), new("get", "in"), "data"))
            .Add("c", new(new("get", "out"), new("length", "in"), "data"))
            .Add("d", new(new("length", "out"), new("text", "in"), "data"))
            .Add("e", new(new("text", "out"), new("output", "in"), "data"));
        var parent = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "parent", "input", nodes, data)
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("x", new(new("input", "then"), new("call", "execute"), "execution"))
                .Add("y", new(new("call", "out"), new("output", "execute"), "execution"))
        };
        Assert.Empty(WorkflowValidator.Validate(parent));
        Assert.Contains("\"element\":\"string\"", Compact(WorkflowJson.Serialize(parent)), StringComparison.Ordinal);
        Assert.Equal(WorkflowJson.ComputeHash(parent), WorkflowJson.ComputeHash(WorkflowJson.Deserialize(WorkflowJson.Serialize(parent))));

        // A parent whose Input does not match the child's array element is rejected at the pinned call.
        var wrongParent = parent with { Nodes = parent.Nodes.SetItem("input", parent.Nodes["input"] with
        {
            InputShape = Shape([.. Basket.Fields.Select(field => field.Id == "tags" ? field with { Element = "integer" } : field)])
        }) };
        Assert.Contains("object.shape.incompatible", Codes(wrongParent));
    }

    // ---- editing guards -------------------------------------------------------------------------------------------

    [Fact]
    public void Retyping_an_array_field_is_blocked_while_a_get_reads_it_and_allowed_otherwise()
    {
        var graph = ArrayGraph(Basket);
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", "tags", "string"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", "tags", "array", "integer"));
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(graph, "input", "tags"));
        // No-op retypes are allowed, and unrelated fields move freely.
        Assert.NotNull(GraphEditing.SetInputShapeFieldType(graph, "input", "tags", "array", "string"));
        var counts = GraphEditing.SetInputShapeFieldType(graph, "input", "counts", "array", "number");
        Assert.Equal("number", counts.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "counts").Element);
        var scalar = GraphEditing.SetInputShapeFieldType(graph, "input", "counts", "string");
        var former = scalar.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "counts");
        Assert.Equal(("string", null), (former.Type, former.Element));
        var array = GraphEditing.SetInputShapeFieldType(graph, "input", "note", "array", "boolean");
        Assert.Equal(("array", "boolean"), (array.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "note").Type,
            array.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "note").Element));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", "counts", "array"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", "counts", "array", "json"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", "counts", "string", "string"));
    }

    [Fact]
    public void Selecting_an_array_field_in_an_object_get_derives_the_array_type_and_lists_it_as_a_choice()
    {
        var graph = ArrayGraph(Basket);
        Assert.Equal(new ObjectGetConfiguration("tags", "array<string>"), GraphEditing.SetObjectGetField(graph, "get", "tags").Nodes["get"].ObjectGet);
        // The derived type is array<integer>, which the string ArrayLength downstream rejects: proof the type is derived, never typed.
        var error = Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectGetField(graph, "get", "counts"));
        Assert.Contains("array<integer>", error.Message, StringComparison.Ordinal);
        Assert.Contains(GraphEditing.ObjectGetFieldChoices(graph, "get"), field => field.Id == "tags" && field.Element == "string");
    }

    [Fact]
    public void Function_port_field_edits_are_blocked_while_a_get_reads_the_array_field()
    {
        var function = TagsFunction();
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.SetFieldType(function, "order", "tags", "string"));
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.SetFieldType(function, "order", "tags", "array", "integer"));
        var open = GraphFunctionShapeEditing.SetFieldType(function, "order", "note", "array", "string");
        Assert.Equal("array", open.Inputs["order"].Shape!.Fields.Single(field => field.Id == "note").Type);
    }

    // ---- function ports ------------------------------------------------------------------------------------------

    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static ImmutableArray<ValidationIssue> Validate(GraphFunctionDefinition function) =>
        GraphFunctionJson.Validate(function, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true);

    internal static JsonObjectShape TagsShape() => Shape(Array("tags", "string"), Scalar("note", "string", false));

    /// <summary>Shaped json input → get tags (array&lt;string&gt;) → ArrayLength → integer output.</summary>
    internal static GraphFunctionDefinition TagsFunction() => new("order.tag-count", 1, "Tag count", "Counts the tags.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = TagsShape() })),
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

    /// <summary>Shaped json input and output with array fields, wired straight through.</summary>
    internal static GraphFunctionDefinition TagsPassthrough(JsonObjectShape? outputShape = null) => new("order.tags-passthrough", 1, "Pass tags", "Returns the order unchanged.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = TagsShape() })),
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = outputShape ?? TagsShape() })),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order" })),
        Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))));

    private static Dictionary<string, GraphFunctionEvaluation> Order(string json) =>
        new() { ["order"] = new(WorkflowDataTypes.Json, json, []) };

    [Fact]
    public void A_function_port_shape_with_an_array_field_validates_get_of_the_array_and_output_compatibility()
    {
        Assert.Empty(Validate(TagsFunction()));
        Assert.Empty(Validate(TagsPassthrough()));
        var mismatch = Assert.Single(Validate(TagsPassthrough(Shape(Array("tags", "integer"), Scalar("note", "string", false)))), issue => issue.Code == "object.shape.incompatible");
        Assert.Equal("graphFunction.definition.outputs.order.shape", mismatch.Path);
        var malformed = TagsPassthrough() with { Inputs = TagsPassthrough().Inputs.SetItem("order", new("Order", "json") { Shape = Shape(Array("tags", "json")) }) };
        Assert.Contains(Validate(malformed), issue => issue.Code == "object.shape");
        var wrongGet = TagsFunction() with { Nodes = TagsFunction().Nodes.SetItem("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("tags", "array<integer>") }) };
        Assert.Contains(Validate(wrongGet), issue => issue.Code == "object.get.source");
    }

    [Fact]
    public void A_function_evaluates_a_get_of_an_array_field_into_the_array_nodes()
    {
        var result = GraphFunctionJson.Evaluate(TagsFunction(), Order("""{"note":"n","tags":["b","a","c"]}"""), "count", () => 1);
        Assert.Equal("integer", result.DataType);
        Assert.Equal(3L, result.Value);
        var empty = GraphFunctionJson.Evaluate(TagsFunction(), Order("""{"tags":[]}"""), "count", () => 1);
        Assert.Equal(0L, empty.Value);
        var bad = Assert.Throws<GraphFunctionEvaluationException>(() => GraphFunctionJson.Evaluate(TagsFunction(), Order("""{"tags":["a",1]}"""), "count", () => 1));
        Assert.Contains("Field 'tags' item 1 must be a string value.", bad.Message, StringComparison.Ordinal);
        Assert.Equal("input", bad.NodeId);
    }

    [Fact]
    public void A_shaped_function_output_with_an_array_field_is_canonicalized()
    {
        var result = GraphFunctionJson.Evaluate(TagsPassthrough(), Order("""{ "tags": ["b", "a"], "note": "n" }"""), "order", () => 1);
        Assert.Equal("""{"note":"n","tags":["b","a"]}""", result.Value);
    }

    [Fact]
    public void A_function_body_that_reads_a_large_array_field_repeatedly_hits_the_aggregate_budget()
    {
        // ~14 KiB of canonical tags: charged once as the json input, again as each retained array result of the get.
        var tags = string.Join(',', Enumerable.Range(0, 64).Select(index => $"\"{new string((char)('a' + index % 26), 200)}\""));
        var json = "{\"tags\":[" + tags + "]}";
        var small = new GraphFunctionEvaluationBudget();
        GraphFunctionJson.Evaluate(TagsFunction(), Order(json), "count", () => 1, small);
        Assert.True(small.RetainedArrayBytes > 2 * 12_000, small.RetainedArrayBytes.ToString());
        Assert.True(small.RetainedArrayBytes <= GraphFunctionEvaluationBudget.MaximumAggregateArrayBytes);

        var spent = new GraphFunctionEvaluationBudget();
        for (var i = 0; i < 3; i++) spent.Record(WorkflowDataTypes.Json, new string('x', 16_384));
        var error = Assert.Throws<GraphFunctionEvaluationException>(() => GraphFunctionJson.Evaluate(TagsFunction(), Order(json), "count", () => 1, spent));
        Assert.Contains("aggregate limit", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_function_with_an_array_field_has_stable_bytes_round_trips_and_requires_the_new_feature()
    {
        var function = TagsFunction();
        var text = GraphFunctionJson.Serialize(function);
        Assert.Contains("""{"id":"tags","name":"Display tags","type":"array","required":true,"element":"string"}""", text, StringComparison.Ordinal);
        var restored = GraphFunctionJson.Deserialize(text);
        Assert.Equal(GraphFunctionJson.ComputeHash(function), GraphFunctionJson.ComputeHash(restored));
        Assert.Equal("string", restored.Inputs["order"].Shape!.Fields[0].Element);
        Assert.Equal(new[] { "shaped-json-array-fields", "shaped-json-function-ports" }, WorkflowRequiredFeatures.Of(function).ToArray());
    }

    // ---- function call sites -------------------------------------------------------------------------------------

    private static NodeDefinition Call(GraphFunctionDefinition function) =>
        new(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) };

    /// <summary>Input(shaped) → call.order → (order out) → get tags → ArrayLength → IntegerToString → Output.</summary>
    private static WorkflowDefinition CallerOfPassthrough(JsonObjectShape? inputShape)
    {
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = WorkflowDataTypes.Json, InputShape = inputShape }),
            ("call", Call(TagsPassthrough())),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("tags", "array<string>") }),
            ("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" }),
            ("text", new NodeDefinition(NodeTypes.IntegerToString, "1.0.0")),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0")));
        var data = Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("call", "order"), "data")),
            ("b", new ConnectionDefinition(new("call", "order"), new("get", "in"), "data")),
            ("c", new ConnectionDefinition(new("get", "out"), new("length", "in"), "data")),
            ("d", new ConnectionDefinition(new("length", "out"), new("text", "in"), "data")),
            ("e", new ConnectionDefinition(new("text", "out"), new("output", "in"), "data")));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "array-function-caller", "input", nodes, data)
        {
            ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")))
        };
    }

    internal static WorkflowDefinition ValidCallerOfPassthrough() => CallerOfPassthrough(TagsShape());

    [Fact]
    public void A_call_pin_with_an_array_field_is_a_shape_source_and_sink()
    {
        var caller = ValidCallerOfPassthrough();
        Assert.Empty(WorkflowValidator.Validate(caller));
        Assert.Equal(TagsShape().Fields.AsEnumerable(), JsonObjectShapes.SourceShape(caller, new PortReference("call", "order"))!.Fields.AsEnumerable());
        var elementMismatch = Shape(Array("tags", "integer"), Scalar("note", "string", false));
        var issue = Assert.Single(WorkflowValidator.Validate(CallerOfPassthrough(elementMismatch)), candidate => candidate.Code == "object.shape.incompatible");
        Assert.Equal("nodes.call.graphFunction", issue.Path);
        Assert.Contains("graphFunction.shape.source-required", Codes(CallerOfPassthrough(null)));
    }

    [Fact]
    public void The_caller_with_an_array_field_serializes_and_hashes_stably_with_its_pinned_function()
    {
        var caller = ValidCallerOfPassthrough();
        var text = WorkflowJson.Serialize(caller);
        Assert.Contains("\"element\":\"string\"", Compact(text), StringComparison.Ordinal);
        Assert.Equal(WorkflowJson.ComputeHash(caller), WorkflowJson.ComputeHash(WorkflowJson.Deserialize(text)));
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(caller, WorkflowLayout.Create(caller)));
        Assert.Equal(WorkflowJson.ComputeHash(caller), WorkflowJson.ComputeHash(package.Definition));
        Assert.Equal(new[] { "shaped-json-array-fields", "shaped-json-function-ports" }, WorkflowRequiredFeatures.Of(caller).ToArray());
    }
}

/// <summary>
/// The 2026-12-03 ruling: an older reader must fail closed on an array field, and a build that carries the
/// <c>shaped-json-array-fields</c> row must name the feature. Older readers are simulated with a strict pre-change record.
/// </summary>
public sealed class ShapedJsonArrayReaderFeatureTests
{
    private sealed record OldField(
        [property: System.Text.Json.Serialization.JsonPropertyName("id"), System.Text.Json.Serialization.JsonRequired] string Id,
        [property: System.Text.Json.Serialization.JsonPropertyName("name"), System.Text.Json.Serialization.JsonRequired] string Name,
        [property: System.Text.Json.Serialization.JsonPropertyName("type"), System.Text.Json.Serialization.JsonRequired] string Type,
        [property: System.Text.Json.Serialization.JsonPropertyName("required"), System.Text.Json.Serialization.JsonRequired] bool Required);

    private sealed record OldShape(
        [property: System.Text.Json.Serialization.JsonPropertyName("fields"), System.Text.Json.Serialization.JsonRequired] ImmutableArray<OldField> Fields);

    private static readonly JsonSerializerOptions OldReader = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private static string RealShapeJson() =>
        JsonSerializer.Serialize(ShapedJsonArrayFieldTests.Shape(ShapedJsonArrayFieldTests.Array("tags", "string"), ShapedJsonArrayFieldTests.Scalar("note", "string", false)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static ReaderFeatureRegistry WithoutTheRow() => new(ReaderFeatureRegistry.Default.Features.Where(feature => feature.Id != "shaped-json-array-fields"));

    [Fact]
    public void The_default_registry_carries_the_array_field_row_with_the_element_marker()
    {
        var row = Assert.Single(ReaderFeatureRegistry.Default.Features, feature => feature.Id == "shaped-json-array-fields");
        Assert.Equal(new[] { "**.fields.element" }, row.Markers.ToArray());
    }

    [Fact]
    public void An_older_strict_reader_fails_closed_on_a_real_array_shape_instead_of_reading_it_as_a_scalar_or_dropping_the_element()
    {
        var json = RealShapeJson();
        Assert.Contains("\"element\":\"string\"", json, StringComparison.Ordinal);
        Assert.NotNull(JsonSerializer.Deserialize<OldShape>(
            JsonSerializer.Serialize(ShapedJsonArrayFieldTests.Shape(ShapedJsonArrayFieldTests.Scalar("note", "string")), new JsonSerializerOptions(JsonSerializerDefaults.Web)), OldReader));
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldShape>(json, OldReader));
        Assert.Contains("'element'", error.Message, StringComparison.Ordinal);
        // A rewrite that put the element inside the type string would be accepted by this reader and read as an unknown type; the
        // real member is what makes the failure unconditional.
        Assert.DoesNotContain("array<", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_row_the_failure_is_generic_and_with_it_the_feature_is_named()
    {
        var json = RealShapeJson();
        using (ReaderFeatureRegistry.Use(WithoutTheRow()))
        {
            var generic = Assert.Throws<JsonException>(() => ReaderFeatureRegistry.Deserialize<OldShape>(json, OldReader));
            Assert.IsNotType<NewerReaderFeatureException>(generic);
        }
        var named = Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldShape>(json, OldReader));
        Assert.Equal("requires newer reader: shaped-json-array-fields", named.Message);
        Assert.Equal("shaped-json-array-fields", named.Feature.Id);

        var scoped = new ReaderFeatureRegistry([new("shaped-json-array-fields", "Array fields", ["**.fields.element"])]);
        using (ReaderFeatureRegistry.Use(scoped))
            Assert.Equal("requires newer reader: shaped-json-array-fields",
                Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldShape>(json, OldReader)).Message);
    }

    [Fact]
    public void An_array_field_embedded_in_a_workflow_function_or_package_is_named_by_the_marker_at_every_depth()
    {
        var graph = ShapedJsonArrayFieldTests.ArrayGraph(ShapedJsonArrayFieldTests.Basket);
        var function = ShapedJsonArrayFieldTests.TagsFunction();
        var caller = ShapedJsonArrayFieldTests.ValidCallerOfPassthrough();
        Assert.Equal(new[] { "shaped-json-array-fields" }, WorkflowRequiredFeatures.Of(graph).ToArray());
        Assert.Equal(new[] { "shaped-json-array-fields", "shaped-json-function-ports" }, WorkflowRequiredFeatures.Of(function).ToArray());
        Assert.Equal(new[] { "shaped-json-array-fields", "shaped-json-function-ports" }, WorkflowRequiredFeatures.Of(caller).ToArray());
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(graph, WorkflowLayout.Create(graph)));
        Assert.Equal(new[] { "shaped-json-array-fields" }, WorkflowRequiredFeatures.Of(package.Definition).ToArray());
        // A scalar-only shape never requires the row.
        var scalar = ShapedJsonArrayFieldTests.ArrayGraph(ShapedJsonArrayFieldTests.Shape(ShapedJsonArrayFieldTests.Scalar("tags", "string")), "tags", "string");
        Assert.Empty(WorkflowRequiredFeatures.Of(scalar));
    }

    [Fact]
    public void A_strict_loader_in_this_build_loads_the_member_and_a_scoped_row_does_not_change_that()
    {
        var graph = ShapedJsonArrayFieldTests.ArrayGraph(ShapedJsonArrayFieldTests.Basket);
        using var _ = ReaderFeatureRegistry.Use(new([new("shaped-json-array-fields", "Array fields", ["**.fields.element"])]));
        Assert.Equal(WorkflowJson.ComputeHash(graph), WorkflowJson.ComputeHash(WorkflowJson.Deserialize(WorkflowJson.Serialize(graph))));
        var function = ShapedJsonArrayFieldTests.TagsFunction();
        Assert.Equal(GraphFunctionJson.ComputeHash(function), GraphFunctionJson.ComputeHash(GraphFunctionJson.Deserialize(GraphFunctionJson.Serialize(function))));
    }
}
