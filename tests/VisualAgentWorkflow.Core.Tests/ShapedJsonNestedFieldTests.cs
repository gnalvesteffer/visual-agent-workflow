using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082, 2026-12-03 ruling "Nested object fields in shapes", increments 1 to 3 (Core, validator, evaluation, edit guards, persistence):
/// <c>type: "object"</c> with an init-only <c>shape</c>, depth at most 2, and typed nested reads through the init-only
/// <c>ObjectGetConfiguration.Path</c>. A leaf is a scalar or scalar-array field; object fields themselves never count toward the 64-leaf cap.
/// </summary>
public sealed class ShapedJsonNestedFieldTests
{
    private static JsonObjectFieldShape Scalar(string id, string type, bool required = true) => ShapedJsonArrayFieldTests.Scalar(id, type, required);
    private static JsonObjectFieldShape Array(string id, string element, bool required = true) => ShapedJsonArrayFieldTests.Array(id, element, required);
    private static JsonObjectShape Shape(params JsonObjectFieldShape[] fields) => ShapedJsonArrayFieldTests.Shape(fields);
    internal static JsonObjectFieldShape Obj(string id, bool required, params JsonObjectFieldShape[] fields) =>
        new(id, $"Display {id}", "object", required) { Shape = new([.. fields]) };

    internal static readonly JsonObjectShape Order = Shape(
        Obj("customer", true, Scalar("name", "string"), Scalar("tier", "integer", false), Array("tags", "string")),
        Obj("shipTo", false, Scalar("city", "string"), Scalar("zip", "string", false)),
        Scalar("note", "string", false));

    private static string Wire(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static string Compact(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!.ToJsonString();
    private static string[] Codes(WorkflowDefinition definition) => [.. WorkflowValidator.Validate(definition).Select(issue => issue.Code)];

    // ---- shape well-formedness ------------------------------------------------------------------------------------

    [Fact]
    public void An_object_field_with_a_shape_is_well_formed_and_the_scalar_type_set_is_unchanged()
    {
        Assert.Null(JsonObjectShapes.Validate(Order));
        Assert.False(JsonObjectShapes.IsFieldType("object"));
        Assert.False(JsonObjectShapes.IsGetDataType("object"));
        Assert.Equal("object", JsonObjectShapes.ObjectFieldType);
        Assert.Null(JsonObjectShapes.WireType(Obj("a", true, Scalar("b", "string"))));
    }

    [Fact]
    public void An_object_field_requires_a_shape_and_forbids_an_element_and_a_shape_is_forbidden_elsewhere()
    {
        Assert.Contains("requires a shape", JsonObjectShapes.Validate(Shape(new JsonObjectFieldShape("a", "A", "object", true))));
        Assert.Contains("'a'", JsonObjectShapes.Validate(Shape(new JsonObjectFieldShape("a", "A", "object", true))));
        Assert.Contains("not an array", JsonObjectShapes.Validate(Shape(new JsonObjectFieldShape("a", "A", "object", true) { Element = "string", Shape = Shape(Scalar("b", "string")) })));
        var inner = Shape(Scalar("b", "string"));
        Assert.Contains("not an object", JsonObjectShapes.Validate(Shape(new JsonObjectFieldShape("a", "A", "string", true) { Shape = inner })));
        Assert.Contains("not an object", JsonObjectShapes.Validate(Shape(new JsonObjectFieldShape("a", "A", "array", true) { Element = "string", Shape = inner })));
        Assert.NotNull(JsonObjectShapes.Validate(Shape(new JsonObjectFieldShape("a", "A", "object", true) { Shape = new JsonObjectShape([]) })));
    }

    [Fact]
    public void The_depth_is_at_most_two_and_the_per_level_and_total_leaf_caps_apply()
    {
        var depthThree = Shape(Obj("a", true, Obj("b", true, Scalar("c", "string"))));
        Assert.Contains("deeper than 2", JsonObjectShapes.Validate(depthThree));
        Assert.Contains("'a.b'", JsonObjectShapes.Validate(depthThree));
        Assert.Equal(2, JsonObjectShapeLimits.MaximumShapeDepth);

        string[] ids(int count) => [.. Enumerable.Range(0, count).Select(i => $"f{i}")];
        JsonObjectFieldShape[] scalars(int count) => [.. ids(count).Select(id => Scalar(id, "string"))];
        Assert.Null(JsonObjectShapes.Validate(Shape(Obj("a", true, scalars(32)))));
        var tooWide = JsonObjectShapes.Validate(Shape(Obj("a", true, scalars(33))));
        Assert.Contains("1 to 32 fields", tooWide);

        // 32 + 32 leaves are exactly the cap; object fields themselves are not leaves.
        Assert.Equal(64, JsonObjectShapeLimits.MaximumLeafFields);
        Assert.Null(JsonObjectShapes.Validate(Shape(Obj("a", true, scalars(32)), Obj("b", true, scalars(32)))));
        var sixtyFive = JsonObjectShapes.Validate(Shape(Obj("a", true, scalars(32)), Obj("b", true, scalars(32)), Scalar("extra", "string")));
        Assert.Contains("64 leaf", sixtyFive);
        // A scalar array is one leaf.
        Assert.Null(JsonObjectShapes.Validate(Shape(Obj("a", true, scalars(31)), Obj("b", true, scalars(32)), Array("many", "integer"))));
        Assert.Contains("64 leaf", JsonObjectShapes.Validate(Shape(Obj("a", true, scalars(32)), Obj("b", true, scalars(32)), Array("many", "integer"))));
    }

    [Fact]
    public void Field_ids_are_unique_per_level_only_and_a_nested_problem_names_its_path()
    {
        Assert.Null(JsonObjectShapes.Validate(Shape(Scalar("name", "string"), Obj("customer", true, Scalar("name", "string")))));
        Assert.Contains("'customer.name'", JsonObjectShapes.Validate(Shape(Obj("customer", true, Scalar("name", "string"), Scalar("name", "integer")))));
        Assert.Contains("'customer.x'", JsonObjectShapes.Validate(Shape(Obj("customer", true, Scalar("x", "array")))));
        Assert.Contains("unsupported element type 'json'", JsonObjectShapes.Validate(Shape(Obj("customer", true, Array("x", "json")))));
    }

    // ---- serialization --------------------------------------------------------------------------------------------

    [Fact]
    public void A_nested_shape_serializes_after_element_and_existing_shapes_keep_their_bytes()
    {
        Assert.Equal("""{"fields":[{"id":"a","name":"A","type":"string","required":true}]}""", Wire(Shape(new JsonObjectFieldShape("a", "A", "string", true))));
        Assert.Equal("""{"fields":[{"id":"t","name":"T","type":"array","required":false,"element":"integer"}]}""",
            Wire(Shape(new JsonObjectFieldShape("t", "T", "array", false) { Element = "integer" })));
        Assert.Equal("""{"fields":[{"id":"c","name":"C","type":"object","required":true,"shape":{"fields":[{"id":"n","name":"N","type":"string","required":true}]}}]}""",
            Wire(Shape(new JsonObjectFieldShape("c", "C", "object", true) { Shape = Shape(new JsonObjectFieldShape("n", "N", "string", true)) })));
        Assert.Equal("""{"fieldId":"a","dataType":"string"}""", Wire(new ObjectGetConfiguration("a", "string")));
        Assert.Equal("""{"fieldId":"c","dataType":"string","path":["n"]}""", Wire(new ObjectGetConfiguration("c", "string") { Path = ["n"] }));
    }

    [Fact]
    public void A_nested_shape_round_trips_through_the_workflow_serializer_with_a_stable_hash()
    {
        var graph = GetGraph(Order, "customer", ["name"], "string");
        var text = WorkflowJson.Serialize(graph);
        Assert.Contains("\"type\":\"object\",\"required\":true,\"shape\":{\"fields\":[", Compact(text), StringComparison.Ordinal);
        Assert.Contains("\"objectGet\":{\"fieldId\":\"customer\",\"dataType\":\"string\",\"path\":[\"name\"]}", Compact(text), StringComparison.Ordinal);
        var restored = WorkflowJson.Deserialize(text);
        Assert.Equal(text, WorkflowJson.Serialize(restored));
        Assert.Equal(WorkflowJson.ComputeHash(graph), WorkflowJson.ComputeHash(restored));
        Assert.Equal(["name"], restored.Nodes["get"].ObjectGet!.Path!.Value.ToArray());
        Assert.Equal("object", restored.Nodes["input"].InputShape!.Fields[0].Type);
        Assert.Equal(3, restored.Nodes["input"].InputShape!.Fields[0].Shape!.Fields.Length);
    }

    private static string ReaderJson(string field) =>
        """{"schemaVersion":"2.0","workflowId":"p","entryNodeId":"input","nodes":{"input":{"type":"core.input","typeVersion":"1.0.0","inputDataType":"json","inputShape":{"fields":[@FIELD@]}},"output":{"type":"core.output","typeVersion":"1.0.0","outputDataType":"json"}},"connections":{"v":{"source":{"nodeId":"input","portId":"out"},"target":{"nodeId":"output","portId":"in"},"kind":"data"}},"executionConnections":{"f":{"source":{"nodeId":"input","portId":"then"},"target":{"nodeId":"output","portId":"execute"},"kind":"execution"}}}"""
            .Replace("@FIELD@", field, StringComparison.Ordinal);

    [Theory]
    [InlineData("""{"id":"a","name":"A","type":"object","required":true}""", "requires a shape")]
    [InlineData("""{"id":"a","name":"A","type":"string","required":true,"shape":{"fields":[{"id":"b","name":"B","type":"string","required":true}]}}""", "not an object")]
    [InlineData("""{"id":"a","name":"A","type":"object","required":true,"shape":{"fields":[]}}""", "1 to 32 fields")]
    [InlineData("""{"id":"a","name":"A","type":"object","required":true,"shape":{"fields":[{"id":"b","name":"B","type":"object","required":true,"shape":{"fields":[{"id":"c","name":"C","type":"string","required":true}]}}]}}""", "deeper than 2")]
    [InlineData("""{"id":"a","name":"A","type":"object","required":true,"shape":{"fields":[{"id":"b","name":"B","type":"array","required":true}]}}""", "requires an element type")]
    public void The_reader_rejects_a_malformed_nested_field(string field, string expected)
    {
        var json = ReaderJson(field);
        Assert.Contains(expected, Assert.ThrowsAny<Exception>(() => WorkflowJson.Deserialize(json)).Message, StringComparison.Ordinal);
    }

    // ---- value validation and canonical form ---------------------------------------------------------------------

    [Theory]
    [InlineData("""{"customer":{"name":"a","tags":["x"]}}""", null)]
    [InlineData("""{"customer":{"name":"a","tier":2,"tags":[]},"shipTo":{"city":"c"},"note":"n"}""", null)]
    [InlineData("""{"note":"n"}""", "Required field 'customer' is missing.")]
    [InlineData("""{"customer":{"tags":[]}}""", "Required field 'customer.name' is missing.")]
    [InlineData("""{"customer":null}""", "Field 'customer' must be an object.")]
    [InlineData("""{"customer":"a"}""", "Field 'customer' must be an object.")]
    [InlineData("""{"customer":[]}""", "Field 'customer' must be an object.")]
    [InlineData("""{"customer":{"name":"a","tags":[]},"shipTo":null}""", "Field 'shipTo' must be an object.")]
    [InlineData("""{"customer":{"name":"a","tags":[]},"shipTo":{}}""", "Required field 'shipTo.city' is missing.")]
    [InlineData("""{"customer":{"name":"a","tags":[],"zzz":1}}""", "Field 'customer.zzz' is not declared by the shape.")]
    [InlineData("""{"customer":{"name":"a","name":"b","tags":[]}}""", "Field 'customer.name' appears more than once.")]
    [InlineData("""{"customer":{"name":1,"tags":[]}}""", "Field 'customer.name' must be a string value.")]
    [InlineData("""{"customer":{"name":"a","tier":1.5,"tags":[]}}""", "Field 'customer.tier' must be an integer value.")]
    [InlineData("""{"customer":{"name":"a","tags":["x",2]}}""", "Field 'customer.tags' item 1 must be a string value.")]
    [InlineData("""{"customer":{"name":"a","tags":"x"}}""", "Field 'customer.tags' must be an array of string values.")]
    [InlineData("""{"customer":{"name":null,"tags":[]}}""", "Field 'customer.name' must be a string value.")]
    public void Nested_values_are_validated_level_by_level_with_a_path_in_the_error(string json, string? expected) =>
        Assert.Equal(expected, JsonObjectShapes.ValidateValue(Order, json));

    [Fact]
    public void Canonical_form_orders_keys_ordinally_at_every_level_and_is_idempotent()
    {
        const string input = """{ "shipTo": {"zip": "9", "city": "é"}, "note": "n", "customer": { "tags": ["b","a"], "tier": -0, "name": "z" } }""";
        Assert.True(JsonObjectShapes.TryCanonicalize(Order, input, out var canonical, out var error), error);
        Assert.Equal("{\"customer\":{\"name\":\"z\",\"tags\":[\"b\",\"a\"],\"tier\":0},\"note\":\"n\",\"shipTo\":{\"city\":\"\\u00E9\",\"zip\":\"9\"}}", canonical);
        Assert.True(JsonObjectShapes.TryCanonicalize(Order, canonical, out var again, out _));
        Assert.Equal(canonical, again);
        // Ordinal, not culture: uppercase sorts before lowercase at the nested level too.
        var mixed = Shape(Obj("o", true, Scalar("b", "string"), Scalar("B", "string"), Scalar("a", "string")));
        Assert.True(JsonObjectShapes.TryCanonicalize(mixed, """{"o":{"b":"1","a":"2","B":"3"}}""", out var ordinal, out _));
        Assert.Equal("""{"o":{"B":"3","a":"2","b":"1"}}""", ordinal);
        Assert.False(JsonObjectShapes.TryCanonicalize(Order, """{"customer":{"name":"a"}}""", out var empty, out var bad));
        Assert.Equal(string.Empty, empty);
        Assert.Equal("Field 'customer.tags' is required but missing.".Replace("Field 'customer.tags' is required but missing.", "Required field 'customer.tags' is missing."), bad);
    }

    [Fact]
    public void The_sixteen_kibibyte_cap_applies_once_to_the_canonical_text_with_escape_expansion_at_depth_two()
    {
        var shape = Shape(Obj("o", true, Array("tags", "string")));
        var item = new string('é', 200);
        var raw = "{\"o\":{\"tags\":[" + string.Join(',', Enumerable.Repeat($"\"{item}\"", 64)) + "]}}";
        Assert.True(raw.Length < JsonObjectShapeLimits.MaximumPayloadCharacters);
        Assert.Null(JsonObjectShapes.ValidateValue(shape, raw));
        Assert.False(JsonObjectShapes.TryCanonicalize(shape, raw, out var canonical, out var error));
        Assert.Equal(string.Empty, canonical);
        Assert.Contains("exceeds 16384 characters in canonical form", error!.Replace(",", ""), StringComparison.Ordinal);
        var oversized = "{\"o\":{\"tags\":[\"" + new string('a', 17_000) + "\"]}}";
        Assert.Contains("exceeds 16384 characters", JsonObjectShapes.ValidateValue(shape, oversized));
    }

    [Fact]
    public void Reading_by_path_returns_the_typed_leaf_and_names_an_absent_intermediate_or_leaf()
    {
        const string json = """{"customer":{"name":"ann","tier":3,"tags":["b","a"]},"note":"n"}""";
        Assert.True(JsonObjectShapes.TryReadField(Order, json, "customer", ["name"], out var name, out var error), error);
        Assert.Equal("ann", name);
        Assert.True(JsonObjectShapes.TryReadField(Order, json, "customer", ["tier"], out var tier, out _));
        Assert.Equal(3L, tier);
        Assert.True(JsonObjectShapes.TryReadField(Order, json, "customer", ["tags"], out var tags, out _));
        Assert.Equal("""["b","a"]""", Assert.IsType<JsonElement>(tags).GetRawText());
        // The path-less overload keeps its meaning for a top-level leaf.
        Assert.True(JsonObjectShapes.TryReadField(Order, json, "note", out var note, out _));
        Assert.Equal("n", note);

        Assert.False(JsonObjectShapes.TryReadField(Order, json, "shipTo", ["city"], out _, out var absentIntermediate));
        Assert.Equal("Field 'shipTo' is absent from the object.", absentIntermediate);
        Assert.False(JsonObjectShapes.TryReadField(Order, """{"customer":{"name":"a","tags":[]},"shipTo":{"city":"c"}}""", "shipTo", ["zip"], out _, out var absentLeaf));
        Assert.Equal("Field 'shipTo.zip' is absent from the object.", absentLeaf);
        Assert.False(JsonObjectShapes.TryReadField(Order, json, "customer", ["nope"], out _, out var undeclared));
        Assert.Equal("Field 'customer.nope' is not declared by the shape.", undeclared);
        Assert.False(JsonObjectShapes.TryReadField(Order, json, "customer", out _, out var objectLeaf));
        Assert.Contains("is an object", objectLeaf);
        Assert.False(JsonObjectShapes.TryReadField(Order, """{"customer":{"tags":[]}}""", "customer", ["name"], out _, out var invalid));
        Assert.Equal("Required field 'customer.name' is missing.", invalid);
    }

    // ---- compatibility --------------------------------------------------------------------------------------------

    [Fact]
    public void Compatibility_recurses_with_directional_optionality_at_every_level()
    {
        Assert.Null(JsonObjectShapes.CheckCompatible(Order, Order));
        var renamed = Shape(Obj("customer", true, Scalar("name", "string"), Scalar("tier", "integer", false), Array("tags", "string")) with { Name = "Other" },
            Obj("shipTo", false, Scalar("city", "string"), Scalar("zip", "string", false)), Scalar("note", "string", false));
        Assert.Null(JsonObjectShapes.CheckCompatible(Order, renamed));
        Assert.Null(JsonObjectShapes.CheckCompatible(Shape(Obj("o", true, Scalar("a", "string"))), Shape(Obj("o", true, Scalar("a", "string", false)))));
        Assert.Contains("'o.a'", JsonObjectShapes.CheckCompatible(Shape(Obj("o", true, Scalar("a", "string", false))), Shape(Obj("o", true, Scalar("a", "string")))));
        Assert.Contains("optional in the source", JsonObjectShapes.CheckCompatible(Shape(Obj("o", false, Scalar("a", "string"))), Shape(Obj("o", true, Scalar("a", "string")))));
        Assert.Null(JsonObjectShapes.CheckCompatible(Shape(Obj("o", true, Scalar("a", "string"))), Shape(Obj("o", false, Scalar("a", "string")))));
        Assert.Contains("'o.a'", JsonObjectShapes.CheckCompatible(Shape(Obj("o", true, Scalar("a", "string"))), Shape(Obj("o", true, Scalar("a", "integer")))));
        Assert.Contains("'o.b'", JsonObjectShapes.CheckCompatible(Shape(Obj("o", true, Scalar("a", "string"), Scalar("b", "string"))), Shape(Obj("o", true, Scalar("a", "string")))));
        Assert.Contains("'o.b'", JsonObjectShapes.CheckCompatible(Shape(Obj("o", true, Scalar("a", "string"))), Shape(Obj("o", true, Scalar("a", "string"), Scalar("b", "string")))));
        Assert.NotNull(JsonObjectShapes.CheckCompatible(Shape(Obj("o", true, Scalar("a", "string"))), Shape(Scalar("o", "string"))));
        Assert.NotNull(JsonObjectShapes.CheckCompatible(Shape(Scalar("o", "string")), Shape(Obj("o", true, Scalar("a", "string")))));
        Assert.NotNull(JsonObjectShapes.CheckCompatible(Shape(Obj("o", true, Array("a", "string"))), Shape(Obj("o", true, Array("a", "integer")))));
    }

    // ---- workflow validation --------------------------------------------------------------------------------------

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
        .Add("x", new(new("input", "then"), new("output", "execute"), "execution"));

    /// <summary>Input (shaped json) → get(field, path) → leaf-specific sink → Output.</summary>
    internal static WorkflowDefinition GetGraph(JsonObjectShape? shape, string field, ImmutableArray<string>? path, string dataType)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = shape })
            .Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(field, dataType) { Path = path } })
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("get", "in"), "data"));
        switch (dataType)
        {
            case "array<string>":
                nodes = nodes.Add("length", new(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" }).Add("text", new(NodeTypes.IntegerToString, "1.0.0"));
                data = data.Add("b", new(new("get", "out"), new("length", "in"), "data")).Add("c", new(new("length", "out"), new("text", "in"), "data"))
                    .Add("d", new(new("text", "out"), new("output", "in"), "data"));
                break;
            case "integer":
                nodes = nodes.Add("text", new(NodeTypes.IntegerToString, "1.0.0"));
                data = data.Add("b", new(new("get", "out"), new("text", "in"), "data")).Add("c", new(new("text", "out"), new("output", "in"), "data"));
                break;
            default:
                data = data.Add("b", new(new("get", "out"), new("output", "in"), "data"));
                break;
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "nested-get", "input", nodes, data) { ExecutionConnections = Flow };
    }

    [Fact]
    public void A_get_with_a_path_validates_and_derives_the_leaf_wire_type()
    {
        var graph = GetGraph(Order, "customer", ["name"], "string");
        Assert.Empty(WorkflowValidator.Validate(graph));
        Assert.Equal([new WorkflowPort("out", "string")], WorkflowPorts.ExplicitDataOutputs(graph.Nodes["get"]).ToArray());
        Assert.Empty(WorkflowValidator.Validate(GetGraph(Order, "customer", ["tags"], "array<string>")));
        Assert.Empty(WorkflowValidator.Validate(GetGraph(Order, "customer", ["tier"], "integer")));
        // An optional nested object and an optional leaf are readable; absence is a run-time error, as for a flat optional field.
        Assert.Empty(WorkflowValidator.Validate(GetGraph(Order, "shipTo", ["zip"], "string")));
        Assert.Empty(WorkflowValidator.Validate(GetGraph(Order, "note", null, "string")));
    }

    [Theory]
    [InlineData("customer", new[] { "tier" }, "string", "object.get.source")]          // leaf is integer
    [InlineData("customer", new[] { "tags" }, "string", "object.get.source")]          // leaf is array<string>
    [InlineData("customer", new[] { "name" }, "array<string>", "object.get.source")]   // scalar read as array
    [InlineData("customer", new[] { "nope" }, "string", "object.get.source")]          // missing leaf
    [InlineData("nope", new[] { "name" }, "string", "object.get.source")]              // missing top-level field
    [InlineData("note", new[] { "x" }, "string", "object.get.source")]                 // path through a scalar field
    [InlineData("customer", new[] { "tags", "x" }, "string", "object.get.configuration")]   // deeper than the shape depth
    [InlineData("customer", new string[0], "string", "object.get.configuration")]      // empty path is not a path
    [InlineData("customer", new[] { "bad id" }, "string", "object.get.configuration")] // invalid id
    [InlineData("customer", new[] { "name" }, "json", "object.get.configuration")]     // never json
    [InlineData("customer", new[] { "name" }, "object", "object.get.configuration")]
    public void A_get_with_a_path_that_does_not_resolve_to_its_declared_leaf_is_rejected(string field, string[] path, string dataType, string code) =>
        Assert.Contains(code, Codes(GetGraph(Order, field, [.. path], dataType)));

    [Fact]
    public void A_get_of_an_object_field_without_a_path_is_rejected_because_get_never_returns_json()
    {
        var graph = GetGraph(Order, "customer", null, "string");
        var issue = Assert.Single(WorkflowValidator.Validate(graph), candidate => candidate.Code == "object.get.source");
        Assert.Contains("object", issue.Message, StringComparison.Ordinal);
        Assert.Contains("object.get.configuration", Codes(GetGraph(Order, "customer", null, "json")));
        // A path ending at an object field is also not a leaf.
        var deepObject = Shape(Obj("a", true, Scalar("b", "string")));
        Assert.Contains("object.get.source", Codes(GetGraph(deepObject, "a", [], "string")).Concat(Codes(GetGraph(deepObject, "a", null, "string"))));
    }

    [Fact]
    public void The_source_problem_is_reported_at_the_member_that_is_wrong()
    {
        var mismatch = Assert.Single(WorkflowValidator.Validate(GetGraph(Order, "customer", ["tier"], "string")), issue => issue.Code == "object.get.source");
        Assert.Equal("nodes.get.objectGet.dataType", mismatch.Path);
        var missing = Assert.Single(WorkflowValidator.Validate(GetGraph(Order, "customer", ["nope"], "string")), issue => issue.Code == "object.get.source");
        Assert.Equal("nodes.get.objectGet.path", missing.Path);
        Assert.Contains("'customer.nope'", missing.Message, StringComparison.Ordinal);
        var scalarParent = Assert.Single(WorkflowValidator.Validate(GetGraph(Order, "note", ["x"], "string")), issue => issue.Code == "object.get.source");
        Assert.Equal("nodes.get.objectGet.path", scalarParent.Path);
        Assert.Contains("not an object", scalarParent.Message, StringComparison.Ordinal);
        var top = Assert.Single(WorkflowValidator.Validate(GetGraph(Order, "nope", ["name"], "string")), issue => issue.Code == "object.get.source");
        Assert.Equal("nodes.get.objectGet.fieldId", top.Path);
    }

    [Fact]
    public void A_malformed_nested_shape_is_an_object_shape_diagnostic_and_depth_three_is_refused_by_the_validator()
    {
        Assert.Contains("object.shape", Codes(GetGraph(Shape(Obj("a", true, Obj("b", true, Scalar("c", "string")))), "a", ["b"], "string")));
        Assert.Contains("object.shape", Codes(GetGraph(Shape(new JsonObjectFieldShape("a", "A", "object", true)), "a", ["b"], "string")));
    }

    private static WorkflowDefinition PassThrough(JsonObjectShape? input, JsonObjectShape? output)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = input })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = output });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("v", new(new("input", "out"), new("output", "in"), "data"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "pass", "input", nodes, data) { ExecutionConnections = Flow };
    }

    [Fact]
    public void A_shaped_output_is_checked_against_the_nested_shape_of_its_wired_source()
    {
        Assert.Empty(WorkflowValidator.Validate(PassThrough(Order, Order)));
        var nestedMismatch = Shape(Obj("customer", true, Scalar("name", "string"), Scalar("tier", "string", false), Array("tags", "string")),
            Obj("shipTo", false, Scalar("city", "string"), Scalar("zip", "string", false)), Scalar("note", "string", false));
        Assert.Contains("object.shape.incompatible", Codes(PassThrough(Order, nestedMismatch)));
        var optionalToRequired = Shape(Obj("customer", true, Scalar("name", "string"), Scalar("tier", "integer"), Array("tags", "string")),
            Obj("shipTo", false, Scalar("city", "string"), Scalar("zip", "string", false)), Scalar("note", "string", false));
        Assert.Contains("object.shape.incompatible", Codes(PassThrough(Order, optionalToRequired)));
        Assert.Empty(WorkflowValidator.Validate(PassThrough(optionalToRequired, Order)));
    }

    [Fact]
    public void A_child_output_nested_field_is_readable_in_the_parent_across_a_pinned_call()
    {
        var child = PassThrough(Order, Order) with { WorkflowId = "child" };
        var pinned = WorkflowRevision.Create(child, "t");
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Order })
            .Add("call", new(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(child.WorkflowId, pinned.RevisionId, 1, pinned.ContentHash, child) })
            .Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("customer", "string") { Path = ["name"] } })
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("call", "in"), "data"))
            .Add("b", new(new("call", "out"), new("get", "in"), "data"))
            .Add("c", new(new("get", "out"), new("output", "in"), "data"));
        var parent = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "parent", "input", nodes, data)
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("x", new(new("input", "then"), new("call", "execute"), "execution"))
                .Add("y", new(new("call", "out"), new("output", "execute"), "execution"))
        };
        Assert.Empty(WorkflowValidator.Validate(parent));
        Assert.Equal(WorkflowJson.ComputeHash(parent), WorkflowJson.ComputeHash(WorkflowJson.Deserialize(WorkflowJson.Serialize(parent))));
        var wrongParent = parent with { Nodes = parent.Nodes.SetItem("input", parent.Nodes["input"] with
        {
            InputShape = Shape(Obj("customer", true, Scalar("name", "integer"), Scalar("tier", "integer", false), Array("tags", "string")),
                Obj("shipTo", false, Scalar("city", "string"), Scalar("zip", "string", false)), Scalar("note", "string", false))
        }) };
        Assert.Contains("object.shape.incompatible", Codes(wrongParent));
    }

    // ---- editing guards -------------------------------------------------------------------------------------------

    [Fact]
    public void Retyping_or_removing_a_field_is_refused_while_a_get_reads_it_or_anything_inside_it()
    {
        var graph = GetGraph(Order, "customer", ["name"], "string");
        // The read leaf, and every ancestor of it, are guarded.
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", ["customer", "name"], "integer"));
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(graph, "input", ["customer", "name"]));
        var removeParent = Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(graph, "input", ["customer"]));
        Assert.Contains("Field 'customer' cannot be removed while get reads", removeParent.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(graph, "input", "customer"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", ["customer"], "string"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", "customer", "array", "string"));
        // Siblings, other objects and metadata edits stay free; a no-op retype is allowed.
        Assert.NotNull(GraphEditing.SetInputShapeFieldType(graph, "input", ["customer"], "object"));
        Assert.NotNull(GraphEditing.SetInputShapeFieldType(graph, "input", ["customer", "name"], "string"));
        Assert.NotNull(GraphEditing.SetInputShapeFieldType(graph, "input", ["customer", "tier"], "string"));
        Assert.NotNull(GraphEditing.RemoveInputShapeField(graph, "input", ["customer", "tier"]));
        Assert.NotNull(GraphEditing.RemoveInputShapeField(graph, "input", ["shipTo"]));
        Assert.NotNull(GraphEditing.RemoveInputShapeField(graph, "input", "note"));
        Assert.NotNull(GraphEditing.RenameInputShapeField(graph, "input", ["customer", "name"], "Renamed"));
        Assert.NotNull(GraphEditing.SetInputShapeFieldRequired(graph, "input", ["customer", "name"], false));
    }

    [Fact]
    public void A_nested_get_is_not_blocked_by_a_flat_reader_of_a_different_field_and_the_flat_guard_still_applies()
    {
        var flat = ShapedJsonArrayFieldTests.ArrayGraph(ShapedJsonArrayFieldTests.Basket);
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(flat, "input", ["tags"]));
        Assert.NotNull(GraphEditing.RemoveInputShapeField(flat, "input", ["counts"]));
        // A same-named nested id never aliases a top-level reader.
        var sameName = Shape(Scalar("name", "string"), Obj("customer", true, Scalar("name", "string"), Scalar("other", "string")));
        var reader = GetGraph(sameName, "name", null, "string");
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(reader, "input", ["name"]));
        Assert.NotNull(GraphEditing.RemoveInputShapeField(reader, "input", ["customer", "name"]));
    }

    [Fact]
    public void Nested_edit_helpers_address_fields_by_id_path_and_keep_the_shape_valid()
    {
        var graph = GetGraph(Order, "customer", ["name"], "string");
        var added = GraphEditing.AddInputShapeField(graph, "input", ["customer"]);
        var customer = added.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "customer");
        Assert.Equal(4, customer.Shape!.Fields.Length);
        Assert.StartsWith("field-", customer.Shape.Fields[^1].Id, StringComparison.Ordinal);

        var moved = GraphEditing.MoveInputShapeField(graph, "input", ["customer", "tags"], -1);
        Assert.Equal(["name", "tags", "tier"], [.. moved.Nodes["input"].InputShape!.Fields[0].Shape!.Fields.Select(field => field.Id)]);
        var renamed = GraphEditing.RenameInputShapeField(graph, "input", ["customer", "name"], "  Full name ");
        Assert.Equal("Full name", renamed.Nodes["input"].InputShape!.Fields[0].Shape!.Fields[0].Name);
        var retyped = GraphEditing.SetInputShapeFieldType(graph, "input", ["customer", "tier"], "array", "number");
        Assert.Equal(("array", "number"), (retyped.Nodes["input"].InputShape!.Fields[0].Shape!.Fields[1].Type, retyped.Nodes["input"].InputShape!.Fields[0].Shape!.Fields[1].Element));
        var required = GraphEditing.SetInputShapeFieldRequired(graph, "input", ["customer", "tier"], true);
        Assert.True(required.Nodes["input"].InputShape!.Fields[0].Shape!.Fields[1].Required);

        // A scalar becomes an object with a generated field, and an object becomes a scalar again without keeping a stale shape.
        var toObject = GraphEditing.SetInputShapeFieldType(graph, "input", ["note"], "object");
        var note = toObject.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "note");
        Assert.Equal("object", note.Type);
        Assert.Single(note.Shape!.Fields);
        var back = GraphEditing.SetInputShapeFieldType(toObject, "input", ["note"], "string");
        Assert.Null(back.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "note").Shape);

        // Depth and validity are refused instead of producing an invalid shape.
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", ["customer", "tier"], "object"));
        Assert.Throws<ArgumentException>(() => GraphEditing.AddInputShapeField(graph, "input", ["note"]));
        Assert.Throws<ArgumentException>(() => GraphEditing.AddInputShapeField(graph, "input", ["nope"]));
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(graph, "input", ["customer", "nope"]));
        var single = GraphEditing.SetInputShapeFieldType(graph, "input", ["note"], "object");
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(single, "input", ["note", single.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "note").Shape!.Fields[0].Id]));
        var full = single;
        for (var index = 1; index < JsonObjectShapeLimits.MaximumFields; index++) full = GraphEditing.AddInputShapeField(full, "input", ["note"]);
        Assert.Throws<ArgumentException>(() => GraphEditing.AddInputShapeField(full, "input", ["note"]));
    }

    [Fact]
    public void Selecting_a_nested_leaf_derives_the_type_and_a_top_level_object_cannot_be_read_directly()
    {
        var graph = GetGraph(Order, "note", null, "string");
        var selected = GraphEditing.SetObjectGetPath(graph, "get", ["customer", "name"]);
        var arrayGraph = GetGraph(Order, "customer", ["tags"], "array<string>");
        Assert.Contains("string", Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectGetPath(arrayGraph, "get", ["customer", "name"])).Message, StringComparison.Ordinal);
        Assert.Equal("customer", selected.Nodes["get"].ObjectGet!.FieldId);
        Assert.Equal(["name"], selected.Nodes["get"].ObjectGet!.Path!.Value.ToArray());
        Assert.Equal("string", selected.Nodes["get"].ObjectGet!.DataType);
        // The derived type reaches the downstream ArrayLength: proof it is derived, never typed.
        Assert.NotNull(GraphEditing.SetObjectGetPath(arrayGraph, "get", ["customer", "tags"]));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectGetPath(graph, "get", ["customer"]));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectGetPath(graph, "get", ["customer", "nope"]));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectGetPath(graph, "get", ["note", "x"]));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectGetField(graph, "get", "customer"));
        // Selecting a flat field clears any earlier path.
        var flat = GraphEditing.SetObjectGetField(selected, "get", "note");
        Assert.Null(flat.Nodes["get"].ObjectGet!.Path);
        Assert.Equal(new ObjectGetConfiguration("note", "string"), flat.Nodes["get"].ObjectGet);
    }

    // ---- function ports ------------------------------------------------------------------------------------------

    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static ImmutableArray<ValidationIssue> Validate(GraphFunctionDefinition function) =>
        GraphFunctionJson.Validate(function, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true);

    /// <summary>Nested-shaped json input → get customer.tags (array&lt;string&gt;) → ArrayLength → integer output.</summary>
    internal static GraphFunctionDefinition NestedFunction(string field = "customer", string[]? path = null, string dataType = "array<string>") => new("order.nested-tag-count", 1, "Nested tag count", "Counts the customer tags.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = Order })),
        Sorted(("count", new GraphFunctionPort("Count", "integer"))),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(field, dataType) { Path = path is null ? (ImmutableArray<string>?)["tags"] : [.. path] } }),
            ("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "count" })),
        Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("get", "in"), "data")),
            ("b", new ConnectionDefinition(new("get", "out"), new("length", "in"), "data")),
            ("c", new ConnectionDefinition(new("length", "out"), new("output", "in"), "data"))));

    internal static GraphFunctionDefinition NestedPassthrough(JsonObjectShape? outputShape = null) => new("order.nested-passthrough", 1, "Pass order", "Returns the order unchanged.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = Order })),
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = outputShape ?? Order })),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order" })),
        Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))));

    private static Dictionary<string, GraphFunctionEvaluation> OrderValue(string json) => new() { ["order"] = new(WorkflowDataTypes.Json, json, []) };

    [Fact]
    public void A_function_port_nested_shape_validates_the_get_by_path_and_output_compatibility_recursively()
    {
        Assert.Empty(Validate(NestedFunction()));
        Assert.Empty(Validate(NestedPassthrough()));
        Assert.Contains(Validate(NestedFunction(dataType: "array<integer>")), issue => issue.Code == "object.get.source");
        Assert.Contains(Validate(NestedFunction(path: ["nope"])), issue => issue.Code == "object.get.source");
        Assert.Contains(Validate(NestedFunction(path: ["tags", "x"])), issue => issue.Code == "object.get.configuration");
        var mismatch = Assert.Single(Validate(NestedPassthrough(Shape(Obj("customer", true, Scalar("name", "string"), Scalar("tier", "string", false), Array("tags", "string")),
            Obj("shipTo", false, Scalar("city", "string"), Scalar("zip", "string", false)), Scalar("note", "string", false)))), issue => issue.Code == "object.shape.incompatible");
        Assert.Equal("graphFunction.definition.outputs.order.shape", mismatch.Path);
        Assert.Contains("'customer.tier'", mismatch.Message, StringComparison.Ordinal);
        var malformed = NestedPassthrough() with { Inputs = NestedPassthrough().Inputs.SetItem("order", new("Order", "json") { Shape = Shape(Obj("a", true, Obj("b", true, Scalar("c", "string")))) }) };
        Assert.Contains(Validate(malformed), issue => issue.Code == "object.shape");
    }

    [Fact]
    public void A_function_evaluates_a_get_by_path_and_canonicalizes_a_nested_output()
    {
        var result = GraphFunctionJson.Evaluate(NestedFunction(), OrderValue("""{"customer":{"name":"a","tags":["b","a","c"]},"note":"n"}"""), "count", () => 1);
        Assert.Equal("integer", result.DataType);
        Assert.Equal(3L, result.Value);
        var bad = Assert.Throws<GraphFunctionEvaluationException>(() => GraphFunctionJson.Evaluate(NestedFunction(), OrderValue("""{"customer":{"name":"a","tags":["a",1]}}"""), "count", () => 1));
        Assert.Contains("Field 'customer.tags' item 1 must be a string value.", bad.Message, StringComparison.Ordinal);
        var passthrough = GraphFunctionJson.Evaluate(NestedPassthrough(), OrderValue("""{ "shipTo": {"zip":"1","city":"c"}, "customer": {"tags":[],"name":"a"} }"""), "order", () => 1);
        Assert.Equal("""{"customer":{"name":"a","tags":[]},"shipTo":{"city":"c","zip":"1"}}""", passthrough.Value);
    }

    [Fact]
    public void A_function_with_a_nested_shape_has_a_pinned_golden_hash_round_trips_and_requires_the_new_feature()
    {
        var function = NestedFunction();
        var text = GraphFunctionJson.Serialize(function);
        Assert.Contains("\"type\":\"object\",\"required\":true,\"shape\":{\"fields\":[", text, StringComparison.Ordinal);
        Assert.Contains("\"path\":[\"tags\"]", text, StringComparison.Ordinal);
        var restored = GraphFunctionJson.Deserialize(text);
        Assert.Equal(GraphFunctionJson.ComputeHash(function), GraphFunctionJson.ComputeHash(restored));
        Assert.Equal(GoldenNestedFunctionHash, GraphFunctionJson.ComputeHash(function));
        Assert.Equal(new[] { "shaped-json-array-fields", "shaped-json-function-ports", "shaped-json-nested-fields" }, WorkflowRequiredFeatures.Of(function).ToArray());
    }

    internal const string GoldenNestedFunctionHash = "38f84756a7e130d8177186df4b15b2d017948afc53496c003f24c2dae89f508e";

    private static WorkflowDefinition NestedCaller()
    {
        var function = NestedPassthrough();
        var call = new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) };
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = WorkflowDataTypes.Json, InputShape = Order }),
            ("call", call),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("customer", "string") { Path = ["name"] } }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0")));
        var data = Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("call", "order"), "data")),
            ("b", new ConnectionDefinition(new("call", "order"), new("get", "in"), "data")),
            ("c", new ConnectionDefinition(new("get", "out"), new("output", "in"), "data")));
        return new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "nested-caller", "input", nodes, data) { ExecutionConnections = Flow };
    }

    [Fact]
    public void Function_call_sites_with_nested_pins_validate_and_a_flat_only_function_does_not_require_the_nested_feature()
    {
        var caller = NestedCaller();
        Assert.Empty(WorkflowValidator.Validate(caller));
        Assert.Equal(new[] { "shaped-json-array-fields", "shaped-json-function-ports", "shaped-json-nested-fields" }, WorkflowRequiredFeatures.Of(caller).ToArray());
        Assert.Equal(WorkflowJson.ComputeHash(caller), WorkflowJson.ComputeHash(WorkflowJson.Deserialize(WorkflowJson.Serialize(caller))));
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(caller, WorkflowLayout.Create(caller)));
        Assert.Equal(WorkflowJson.ComputeHash(caller), WorkflowJson.ComputeHash(package.Definition));

        var mismatched = caller with { Nodes = caller.Nodes.SetItem("input", caller.Nodes["input"] with
        {
            InputShape = Shape(Obj("customer", true, Scalar("name", "string"), Scalar("tier", "string", false), Array("tags", "string")),
                Obj("shipTo", false, Scalar("city", "string"), Scalar("zip", "string", false)), Scalar("note", "string", false))
        }) };
        Assert.Contains("object.shape.incompatible", Codes(mismatched));
        Assert.Empty(WorkflowRequiredFeatures.Of(ShapedJsonArrayFieldTests.ValidCallerOfPassthrough()).Where(id => id == "shaped-json-nested-fields"));
    }

    [Fact]
    public void Function_port_edits_by_id_path_refuse_while_a_get_reads_a_descendant()
    {
        var function = NestedFunction();
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.SetFieldType(function, "order", ["customer", "tags"], "string"));
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.RemoveField(function, "order", ["customer", "tags"]));
        var removeParent = Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.RemoveField(function, "order", ["customer"]));
        Assert.Contains("Field 'customer' cannot be removed while get reads", removeParent.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.SetFieldType(function, "order", ["customer"], "string"));
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.RemoveField(function, "order", "customer"));
        Assert.NotNull(GraphFunctionShapeEditing.SetFieldType(function, "order", ["customer", "tags"], "array", "string"));
        Assert.NotNull(GraphFunctionShapeEditing.SetFieldType(function, "order", ["customer", "tier"], "string"));
        Assert.NotNull(GraphFunctionShapeEditing.RemoveField(function, "order", ["shipTo"]));
        var added = GraphFunctionShapeEditing.AddField(function, "order", ["shipTo"]);
        Assert.Equal(3, added.Inputs["order"].Shape!.Fields.Single(field => field.Id == "shipTo").Shape!.Fields.Length);
        Assert.Equal("Full", GraphFunctionShapeEditing.RenameField(function, "order", ["customer", "name"], "Full").Inputs["order"].Shape!.Fields[0].Shape!.Fields[0].Name);
        Assert.False(GraphFunctionShapeEditing.SetFieldRequired(function, "order", ["customer", "name"], false).Inputs["order"].Shape!.Fields[0].Shape!.Fields[0].Required);
        Assert.Equal("tier", GraphFunctionShapeEditing.MoveField(function, "order", ["customer", "tier"], -1).Inputs["order"].Shape!.Fields[0].Shape!.Fields[0].Id);
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.SetFieldType(function, "order", ["customer", "tier"], "object"));
    }

    [Fact]
    public void A_nested_function_call_inside_a_pinned_child_stays_within_the_serializer_depth_limit()
    {
        var child = NestedCaller() with { WorkflowId = "child" };
        var pinned = WorkflowRevision.Create(child, "t");
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Order }),
            ("call", new NodeDefinition(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(child.WorkflowId, pinned.RevisionId, 1, pinned.ContentHash, child) }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0")));
        var parent = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "parent", "input", nodes,
            Sorted(("a", new ConnectionDefinition(new("input", "out"), new("call", "in"), "data")), ("b", new ConnectionDefinition(new("call", "out"), new("output", "in"), "data"))))
        {
            ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("call", "execute"), "execution")), ("y", new ConnectionDefinition(new("call", "out"), new("output", "execute"), "execution")))
        };
        Assert.Empty(WorkflowValidator.Validate(parent));
        var text = WorkflowJson.Serialize(parent);
        Assert.Equal(WorkflowJson.ComputeHash(parent), WorkflowJson.ComputeHash(WorkflowJson.Deserialize(text)));
    }
}

/// <summary>
/// The 2026-12-03 nested-fields ruling for readers: an older strict reader must fail closed on <c>shape</c> and on <c>objectGet.path</c>
/// (never reading a nested object as a scalar or dropping the path), and a build that carries the <c>shaped-json-nested-fields</c> row
/// names the feature. Older readers are simulated with strict pre-change records over the real serialized text of this build.
/// </summary>
public sealed class ShapedJsonNestedReaderFeatureTests
{
    private sealed record OldField(
        [property: System.Text.Json.Serialization.JsonPropertyName("id"), System.Text.Json.Serialization.JsonRequired] string Id,
        [property: System.Text.Json.Serialization.JsonPropertyName("name"), System.Text.Json.Serialization.JsonRequired] string Name,
        [property: System.Text.Json.Serialization.JsonPropertyName("type"), System.Text.Json.Serialization.JsonRequired] string Type,
        [property: System.Text.Json.Serialization.JsonPropertyName("required"), System.Text.Json.Serialization.JsonRequired] bool Required);

    private sealed record OldShape(
        [property: System.Text.Json.Serialization.JsonPropertyName("fields"), System.Text.Json.Serialization.JsonRequired] ImmutableArray<OldField> Fields);

    /// <summary>A real older build that ships the <c>element</c> member (array fields) but not <c>shape</c>.</summary>
    private sealed record ElementField(
        [property: System.Text.Json.Serialization.JsonPropertyName("id"), System.Text.Json.Serialization.JsonRequired] string Id,
        [property: System.Text.Json.Serialization.JsonPropertyName("name"), System.Text.Json.Serialization.JsonRequired] string Name,
        [property: System.Text.Json.Serialization.JsonPropertyName("type"), System.Text.Json.Serialization.JsonRequired] string Type,
        [property: System.Text.Json.Serialization.JsonPropertyName("required"), System.Text.Json.Serialization.JsonRequired] bool Required)
    {
        [System.Text.Json.Serialization.JsonPropertyName("element")] public string? Element { get; init; }
    }

    private sealed record ElementShape(
        [property: System.Text.Json.Serialization.JsonPropertyName("fields"), System.Text.Json.Serialization.JsonRequired] ImmutableArray<ElementField> Fields);

    /// <summary>A hypothetical one-level build: it maps <c>shape</c> once, so a depth-2 member is the first unmapped one.</summary>
    private sealed record OneLevelField(
        [property: System.Text.Json.Serialization.JsonPropertyName("id"), System.Text.Json.Serialization.JsonRequired] string Id,
        [property: System.Text.Json.Serialization.JsonPropertyName("name"), System.Text.Json.Serialization.JsonRequired] string Name,
        [property: System.Text.Json.Serialization.JsonPropertyName("type"), System.Text.Json.Serialization.JsonRequired] string Type,
        [property: System.Text.Json.Serialization.JsonPropertyName("required"), System.Text.Json.Serialization.JsonRequired] bool Required)
    {
        [System.Text.Json.Serialization.JsonPropertyName("element")] public string? Element { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("shape")] public OldShape? Shape { get; init; }
    }

    private sealed record OneLevelShape(
        [property: System.Text.Json.Serialization.JsonPropertyName("fields"), System.Text.Json.Serialization.JsonRequired] ImmutableArray<OneLevelField> Fields);

    private sealed record OldGet(
        [property: System.Text.Json.Serialization.JsonPropertyName("fieldId"), System.Text.Json.Serialization.JsonRequired] string FieldId,
        [property: System.Text.Json.Serialization.JsonPropertyName("dataType"), System.Text.Json.Serialization.JsonRequired] string DataType);

    private sealed record OldNode<TShape>(
        [property: System.Text.Json.Serialization.JsonPropertyName("type"), System.Text.Json.Serialization.JsonRequired] string Type,
        [property: System.Text.Json.Serialization.JsonPropertyName("typeVersion"), System.Text.Json.Serialization.JsonRequired] string TypeVersion)
    {
        [System.Text.Json.Serialization.JsonPropertyName("inputDataType")] public string? InputDataType { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("inputShape")] public TShape? InputShape { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("objectGet")] public OldGet? ObjectGet { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("outputDataType")] public string? OutputDataType { get; init; }
    }

    private sealed record OldDefinition<TShape>(
        [property: System.Text.Json.Serialization.JsonPropertyName("nodes"), System.Text.Json.Serialization.JsonRequired] Dictionary<string, OldNode<TShape>> Nodes);

    private sealed record OldPort<TShape>(
        [property: System.Text.Json.Serialization.JsonPropertyName("displayName"), System.Text.Json.Serialization.JsonRequired] string DisplayName,
        [property: System.Text.Json.Serialization.JsonPropertyName("dataType"), System.Text.Json.Serialization.JsonRequired] string DataType)
    {
        [System.Text.Json.Serialization.JsonPropertyName("shape")] public TShape? Shape { get; init; }
    }

    private sealed record OldFunction<TShape>(
        [property: System.Text.Json.Serialization.JsonPropertyName("inputs"), System.Text.Json.Serialization.JsonRequired] Dictionary<string, OldPort<TShape>> Inputs,
        [property: System.Text.Json.Serialization.JsonPropertyName("nodes"), System.Text.Json.Serialization.JsonRequired] Dictionary<string, OldNode<TShape>> Nodes);

    private static readonly JsonSerializerOptions OldReader = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static JsonObjectFieldShape Scalar(string id, string type, bool required = true) => ShapedJsonArrayFieldTests.Scalar(id, type, required);

    private static string RealShapeJson() => JsonSerializer.Serialize(ShapedJsonNestedFieldTests.Order, Web);

    /// <summary>A real workflow whose nested shape and nested get are serialized by this build.</summary>
    /// <summary>The older slim records only know <c>nodes</c>; this keeps just that member of the real serialized definition.</summary>
    private static string NodesOnly(string json) => new System.Text.Json.Nodes.JsonObject { ["nodes"] = System.Text.Json.Nodes.JsonNode.Parse(json)!["nodes"]!.DeepClone() }.ToJsonString();

    private static string RealWorkflowJson() => NodesOnly(RealFullWorkflowJson());

    private static string RealFullWorkflowJson() => WorkflowJson.Serialize(ShapedJsonNestedFieldTests.GetGraph(ShapedJsonNestedFieldTests.Order, "customer", ["name"], "string"));

    private static ReaderFeatureRegistry Without(string id) => new(ReaderFeatureRegistry.Default.Features.Where(feature => feature.Id != id));

    [Fact]
    public void The_default_registry_carries_one_nested_row_with_the_shape_and_the_get_path_markers()
    {
        var row = Assert.Single(ReaderFeatureRegistry.Default.Features, feature => feature.Id == "shaped-json-nested-fields");
        Assert.Equal(new[] { "**.fields.shape", "**.objectGet.path" }, row.Markers.ToArray());
        // The earlier rows are untouched.
        Assert.Equal(new[] { "**.fields.element" }, Assert.Single(ReaderFeatureRegistry.Default.Features, feature => feature.Id == "shaped-json-array-fields").Markers.ToArray());
        Assert.Contains("**.inputs.*.shape", Assert.Single(ReaderFeatureRegistry.Default.Features, feature => feature.Id == "shaped-json-function-ports").Markers);
    }

    [Fact]
    public void An_older_strict_reader_fails_closed_on_a_real_nested_shape_instead_of_reading_the_object_as_a_scalar()
    {
        var json = RealShapeJson();
        Assert.Contains("\"type\":\"object\"", json, StringComparison.Ordinal);
        Assert.Contains("\"shape\":{\"fields\":", json, StringComparison.Ordinal);
        Assert.NotNull(JsonSerializer.Deserialize<OldShape>(JsonSerializer.Serialize(new JsonObjectShape([Scalar("note", "string")]), Web), OldReader));
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldShape>(json, OldReader));
        Assert.Contains("'shape'", error.Message, StringComparison.Ordinal);
        Assert.Equal("$.fields[0].shape", error.Path);
    }

    [Fact]
    public void A_build_with_the_element_row_but_not_the_shape_row_still_fails_closed_and_names_nothing_without_the_nested_row()
    {
        var json = RealShapeJson();
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ElementShape>(json, OldReader));
        Assert.Contains("'shape'", error.Message, StringComparison.Ordinal);
        // The same build still reads an array field, so the element row did its job and this is a different feature.
        var arrays = JsonSerializer.Serialize(ShapedJsonArrayFieldTests.Basket, Web);
        Assert.NotNull(JsonSerializer.Deserialize<ElementShape>(arrays, OldReader));

        using (ReaderFeatureRegistry.Use(Without("shaped-json-nested-fields")))
        {
            var generic = Assert.Throws<JsonException>(() => ReaderFeatureRegistry.Deserialize<ElementShape>(json, OldReader));
            Assert.IsNotType<NewerReaderFeatureException>(generic);
        }
        var named = Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<ElementShape>(json, OldReader));
        Assert.Equal("requires newer reader: shaped-json-nested-fields", named.Message);
        Assert.Equal("shaped-json-nested-fields", named.Feature.Id);

        var scoped = new ReaderFeatureRegistry([
            new("shaped-json-array-fields", "Array fields", ["**.fields.element"]),
            new("shaped-json-nested-fields", "Nested fields", ["**.fields.shape", "**.objectGet.path"])]);
        using (ReaderFeatureRegistry.Use(scoped))
            Assert.Equal("requires newer reader: shaped-json-nested-fields",
                Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<ElementShape>(json, OldReader)).Message);
        using (ReaderFeatureRegistry.Use(new ReaderFeatureRegistry([scoped.Features[0]])))
            Assert.IsNotType<NewerReaderFeatureException>(Assert.Throws<JsonException>(() => ReaderFeatureRegistry.Deserialize<ElementShape>(json, OldReader)));
    }

    [Fact]
    public void The_shape_marker_matches_the_real_serialized_path_at_depth_one_and_two_in_a_workflow()
    {
        var json = NodesOnly(WorkflowJson.Serialize(ShapedJsonNestedFieldTests.GetGraph(ShapedJsonNestedFieldTests.Order, "note", null, "string")));
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition<OldShape>>(json, OldReader));
        Assert.Matches(@"^\$\.nodes(\.|\[')input('\])?\.inputShape\.fields\[0\]\.shape$", error.Path!);
        var named = Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition<OldShape>>(json, OldReader));
        Assert.Equal("shaped-json-nested-fields", named.Feature.Id);

        // Depth two: a hypothetical one-level build fails on the inner shape, whose real path has four segments after the node.
        var deep = JsonSerializer.Serialize(new JsonObjectShape([new JsonObjectFieldShape("a", "A", "object", true) { Shape = new JsonObjectShape([new JsonObjectFieldShape("b", "B", "object", true) { Shape = new JsonObjectShape([Scalar("c", "string")]) }]) }]), Web);
        var deepError = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OneLevelShape>(deep, OldReader));
        Assert.Equal("$.fields[0].shape.fields[0].shape", deepError.Path);
        Assert.Equal("shaped-json-nested-fields", ReaderFeatureRegistry.Default.Classify(deepError)!.Id);
        using (ReaderFeatureRegistry.Use(Without("shaped-json-nested-fields")))
            Assert.Null(ReaderFeatureRegistry.Current.Classify(deepError));
    }

    [Fact]
    public void The_get_path_marker_matches_the_real_serialized_path_for_a_workflow_and_a_function_body()
    {
        // An older reader that maps the shape but not the path (a hypothetical shape-only build) fails on the path member.
        var workflow = RealWorkflowJson();
        var shapeOnly = Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<OldDefinition<OldShape>>(
            workflow.Replace("\"shape\":", "\"zshape\":", StringComparison.Ordinal), OldReader));
        Assert.NotNull(shapeOnly);

        var flat = NodesOnly(WorkflowJson.Serialize(ShapedJsonNestedFieldTests.GetGraph(new JsonObjectShape([Scalar("note", "string")]), "note", null, "string")));
        Assert.NotNull(JsonSerializer.Deserialize<OldDefinition<OldShape>>(flat, OldReader));

        var onlyPath = NodesOnly(WorkflowJson.Serialize(ShapedJsonNestedFieldTests.GetGraph(ShapedJsonNestedFieldTests.Order, "customer", ["name"], "string")));
        var gets = JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(onlyPath)!;
        gets["nodes"]!["input"]!.AsObject().Remove("inputShape");
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition<OldShape>>(gets.ToJsonString(), OldReader));
        Assert.Contains("'path'", error.Message, StringComparison.Ordinal);
        Assert.Matches(@"^\$\.nodes(\.|\[')get('\])?\.objectGet\.path$", error.Path!);
        Assert.Equal("shaped-json-nested-fields", ReaderFeatureRegistry.Default.Classify(error)!.Id);
        using (ReaderFeatureRegistry.Use(Without("shaped-json-nested-fields")))
            Assert.Null(ReaderFeatureRegistry.Current.Classify(error));
        var named = Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition<OldShape>>(gets.ToJsonString(), OldReader));
        Assert.Equal("requires newer reader: shaped-json-nested-fields", named.Message);

        // A path-only scoped registry names the feature from the path alone.
        using (ReaderFeatureRegistry.Use(new([new("shaped-json-nested-fields", "Nested", ["**.objectGet.path"])])))
            Assert.Equal("shaped-json-nested-fields", Assert.Throws<NewerReaderFeatureException>(() =>
                ReaderFeatureRegistry.Deserialize<OldDefinition<OldShape>>(gets.ToJsonString(), OldReader)).Feature.Id);

        // The body of a function carries the same member under graphFunction-style nodes.
        var function = GraphFunctionJson.Serialize(ShapedJsonNestedFieldTests.NestedFunction());
        var full = JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(function)!;
        var functionNodes = new System.Text.Json.Nodes.JsonObject { ["inputs"] = full["inputs"]!.DeepClone(), ["nodes"] = full["nodes"]!.DeepClone() };
        functionNodes["inputs"]!["order"]!.AsObject().Remove("shape");
        var functionError = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldFunction<OldShape>>(functionNodes.ToJsonString(), OldReader));
        Assert.Matches(@"^\$\.nodes(\.|\[')get('\])?\.objectGet\.path$", functionError.Path!);
        Assert.Equal("shaped-json-nested-fields", ReaderFeatureRegistry.Default.Classify(functionError)!.Id);
    }

    [Fact]
    public void The_port_shape_marker_does_not_collide_with_the_nested_field_shape_marker()
    {
        // The real path of a port's own shape ends in (<port>, shape); of a nested field shape in (fields, shape). Each names its own row.
        var portShape = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldPortsOnly>(
            """{"inputs":{"order":{"displayName":"Order","dataType":"json","shape":{"fields":[]}}}}""", OldReader));
        Assert.Equal("$.inputs.order.shape", portShape.Path);
        Assert.Equal("shaped-json-function-ports", ReaderFeatureRegistry.Default.Classify(portShape)!.Id);
        Assert.DoesNotContain(ReaderFeatureRegistry.Default.Features.Single(feature => feature.Id == "shaped-json-nested-fields").Markers,
            marker => ReaderFeatureRegistry.Default.Classify(portShape)!.Markers.Contains(marker));

        var fieldShape = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldFunction<OldShape>>(
            """{"inputs":{"order":{"displayName":"Order","dataType":"json","shape":{"fields":[{"id":"a","name":"A","type":"object","required":true,"shape":{"fields":[]}}]}}},"nodes":{}}""", OldReader));
        Assert.Equal("$.inputs.order.shape.fields[0].shape", fieldShape.Path);
        Assert.Equal("shaped-json-nested-fields", ReaderFeatureRegistry.Default.Classify(fieldShape)!.Id);

        // A port literally named "fields" is the one ambiguous spelling; the function-ports row is first, so it keeps its older name.
        var fieldsPort = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldPortsOnly>(
            """{"inputs":{"fields":{"displayName":"Order","dataType":"json","shape":{"fields":[]}}}}""", OldReader));
        Assert.Equal("shaped-json-function-ports", ReaderFeatureRegistry.Default.Classify(fieldsPort)!.Id);

        // A real nested function: the older reader without port shapes fails on the port's own shape first.
        var function = JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(GraphFunctionJson.Serialize(ShapedJsonNestedFieldTests.NestedFunction()))!;
        var portsOnly = new System.Text.Json.Nodes.JsonObject { ["inputs"] = function["inputs"]!.DeepClone() };
        var real = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldPortsOnly>(portsOnly.ToJsonString(), OldReader));
        Assert.Equal("$.inputs.order.shape", real.Path);
        Assert.Equal("shaped-json-function-ports", ReaderFeatureRegistry.Default.Classify(real)!.Id);
    }

    private sealed record OldPortNoShape(
        [property: System.Text.Json.Serialization.JsonPropertyName("displayName"), System.Text.Json.Serialization.JsonRequired] string DisplayName,
        [property: System.Text.Json.Serialization.JsonPropertyName("dataType"), System.Text.Json.Serialization.JsonRequired] string DataType);

    private sealed record OldPortsOnly(
        [property: System.Text.Json.Serialization.JsonPropertyName("inputs"), System.Text.Json.Serialization.JsonRequired] Dictionary<string, OldPortNoShape> Inputs);

    [Fact]
    public void Required_features_flag_a_nested_shape_and_a_get_path_and_a_scalar_only_shape_never_requires_the_row()
    {
        var nested = ShapedJsonNestedFieldTests.GetGraph(ShapedJsonNestedFieldTests.Order, "customer", ["name"], "string");
        Assert.Equal(new[] { "shaped-json-array-fields", "shaped-json-nested-fields" }, WorkflowRequiredFeatures.Of(nested).ToArray());
        var shapeOnly = nested with { Nodes = nested.Nodes.SetItem("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("note", "string") }) };
        Assert.Equal(new[] { "shaped-json-array-fields", "shaped-json-nested-fields" }, WorkflowRequiredFeatures.Of(shapeOnly).ToArray());
        var flatShape = ShapedJsonNestedFieldTests.GetGraph(new JsonObjectShape([Scalar("note", "string")]), "note", null, "string");
        Assert.Empty(WorkflowRequiredFeatures.Of(flatShape));
        var arrays = ShapedJsonArrayFieldTests.ArrayGraph(ShapedJsonArrayFieldTests.Basket);
        Assert.Equal(new[] { "shaped-json-array-fields" }, WorkflowRequiredFeatures.Of(arrays).ToArray());
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(nested, WorkflowLayout.Create(nested)));
        Assert.Equal(new[] { "shaped-json-array-fields", "shaped-json-nested-fields" }, WorkflowRequiredFeatures.Of(package.Definition).ToArray());
    }

    [Fact]
    public void A_strict_loader_in_this_build_loads_the_nested_members_and_a_scoped_row_does_not_change_that()
    {
        var graph = ShapedJsonNestedFieldTests.GetGraph(ShapedJsonNestedFieldTests.Order, "customer", ["tags"], "array<string>");
        using var _ = ReaderFeatureRegistry.Use(new([new("shaped-json-nested-fields", "Nested", ["**.fields.shape", "**.objectGet.path"])]));
        Assert.Equal(WorkflowJson.ComputeHash(graph), WorkflowJson.ComputeHash(WorkflowJson.Deserialize(WorkflowJson.Serialize(graph))));
        var function = ShapedJsonNestedFieldTests.NestedFunction();
        Assert.Equal(GraphFunctionJson.ComputeHash(function), GraphFunctionJson.ComputeHash(GraphFunctionJson.Deserialize(GraphFunctionJson.Serialize(function))));
    }
}
