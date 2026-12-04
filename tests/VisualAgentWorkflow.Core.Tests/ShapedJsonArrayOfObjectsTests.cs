using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082, 2026-12-03 ruling "Arrays of objects in shapes", gates (1) to (5): the edit guards (including the derived reader through a
/// For Each), the write side (<c>elementShape</c>), the get side (<c>itemShape</c>), the derived <c>item</c> arm and the function-port refusal.
/// A list of objects is one leaf in its parent; its element shape's leaves count once at the declaration.
/// </summary>
public sealed class ShapedJsonArrayOfObjectsTests
{
    private static JsonObjectFieldShape Scalar(string id, string type, bool required = true) => ShapedJsonArrayFieldTests.Scalar(id, type, required);
    private static JsonObjectFieldShape Array(string id, string element, bool required = true) => ShapedJsonArrayFieldTests.Array(id, element, required);
    private static JsonObjectShape Shape(params JsonObjectFieldShape[] fields) => ShapedJsonArrayFieldTests.Shape(fields);
    internal static JsonObjectFieldShape List(string id, bool required, params JsonObjectFieldShape[] fields) =>
        new(id, $"Display {id}", "array", required) { ElementShape = new([.. fields]) };

    internal static readonly JsonObjectShape Lines = Shape(
        Scalar("title", "string"),
        List("items", true, Scalar("sku", "string"), Scalar("qty", "integer"), Scalar("note", "string", false), Array("tags", "string", false)));

    private static string Wire(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static string[] Codes(WorkflowDefinition definition) => [.. WorkflowValidator.Validate(definition).Select(issue => issue.Code)];
    private static string[] Ids(int count, string prefix = "f") => [.. Enumerable.Range(0, count).Select(i => $"{prefix}{i:00}")];
    private static JsonObjectFieldShape[] Scalars(int count, string prefix = "f") => [.. Ids(count, prefix).Select(id => Scalar(id, "string"))];

    // ---- shape well-formedness, codes and leaf accounting ---------------------------------------------------------

    [Fact]
    public void A_list_of_objects_is_well_formed_and_the_scalar_type_sets_are_unchanged()
    {
        Assert.Null(JsonObjectShapes.Validate(Lines));
        Assert.Null(JsonObjectShapes.ValidateIssue(Lines));
        Assert.True(JsonObjectShapes.IsObjectListField(Lines.Fields[1]));
        Assert.False(JsonObjectShapes.IsArrayField(Lines.Fields[1]));
        Assert.False(JsonObjectShapes.IsFieldType("object"));
        Assert.Equal("array<json>", JsonObjectShapes.WireType(Lines.Fields[1]));
        // Scalar-element arrays keep their wire type; an array with neither element nor element shape is still malformed.
        Assert.Equal("array<string>", JsonObjectShapes.WireType(Array("t", "string")));
        Assert.Contains("requires an element type", JsonObjectShapes.Validate(Shape(new JsonObjectFieldShape("a", "A", "array", true))));
    }

    [Fact]
    public void An_element_shape_is_exclusive_with_an_element_and_valid_only_on_an_array_each_with_a_named_code()
    {
        var both = new JsonObjectFieldShape("a", "A", "array", true) { Element = "string", ElementShape = Shape(Scalar("b", "string")) };
        Assert.Equal("object.shape.elements.exclusive", JsonObjectShapes.ValidateIssue(Shape(both))!.Value.Code);
        var onString = new JsonObjectFieldShape("a", "A", "string", true) { ElementShape = Shape(Scalar("b", "string")) };
        Assert.Equal("object.shape.elements.type", JsonObjectShapes.ValidateIssue(Shape(onString))!.Value.Code);
        var onObject = new JsonObjectFieldShape("a", "A", "object", true) { Shape = Shape(Scalar("b", "string")), ElementShape = Shape(Scalar("b", "string")) };
        Assert.Equal("object.shape.elements.type", JsonObjectShapes.ValidateIssue(Shape(onObject))!.Value.Code);
        var withShape = new JsonObjectFieldShape("a", "A", "array", true) { Shape = Shape(Scalar("b", "string")), ElementShape = Shape(Scalar("b", "string")) };
        Assert.Contains("not an object", JsonObjectShapes.Validate(Shape(withShape)));
        Assert.Contains("'a'", JsonObjectShapes.ValidateIssue(Shape(both))!.Value.Message);
        Assert.NotNull(JsonObjectShapes.Validate(Shape(List("a", true))));
    }

    [Fact]
    public void An_object_field_inside_an_element_shape_an_element_shape_inside_an_object_and_a_list_of_lists_are_refused_with_named_codes()
    {
        var objectInElement = Shape(List("items", true, Scalar("a", "string"), ShapedJsonNestedFieldTests.Obj("o", true, Scalar("b", "string"))));
        var issue = JsonObjectShapes.ValidateIssue(objectInElement)!.Value;
        Assert.Equal("object.shape.elements.object", issue.Code);
        Assert.Contains("'items[].o'", issue.Message, StringComparison.Ordinal);

        var listInObject = Shape(ShapedJsonNestedFieldTests.Obj("o", true, List("items", true, Scalar("a", "string"))));
        var nested = JsonObjectShapes.ValidateIssue(listInObject)!.Value;
        Assert.Equal("object.shape.elements.depth", nested.Code);
        Assert.Contains("'o.items'", nested.Message, StringComparison.Ordinal);

        var listOfLists = Shape(List("items", true, List("inner", true, Scalar("a", "string"))));
        var lists = JsonObjectShapes.ValidateIssue(listOfLists)!.Value;
        Assert.Equal("object.shape.elements.nested", lists.Code);
        Assert.Contains("'items[].inner'", lists.Message, StringComparison.Ordinal);

        // The same codes reach workflow validation at the Input and the Output.
        Assert.Contains("object.shape.elements.object", Codes(PassThrough(objectInElement, null)));
        Assert.Contains("object.shape.elements.depth", Codes(PassThrough(listInObject, null)));
        Assert.Contains("object.shape.elements.nested", Codes(PassThrough(null, listOfLists)));
        // Generic problems keep the generic code.
        Assert.Equal("object.shape", JsonObjectShapes.ValidateIssue(Shape(ShapedJsonNestedFieldTests.Obj("a", true, ShapedJsonNestedFieldTests.Obj("b", true, Scalar("c", "string")))))!.Value.Code);
    }

    [Fact]
    public void The_element_shape_has_its_own_per_level_cap_and_leaves_are_counted_once_at_the_declaration()
    {
        Assert.Null(JsonObjectShapes.Validate(Shape(List("items", true, Scalars(32)))));
        Assert.Contains("1 to 32 fields", JsonObjectShapes.Validate(Shape(List("items", true, Scalars(33)))));
        Assert.Contains("1 to 32 fields", JsonObjectShapes.Validate(Shape(List("items", true))));

        // The list itself is one leaf in its parent and the element shape's leaves count once more: 31 + 1 + 32 = 64 leaves exactly.
        Assert.Null(JsonObjectShapes.Validate(Shape([.. Scalars(31, "t"), List("items", true, Scalars(32))])));
        // 32 + 1 + 31 = 64 is the cap too (a nested object's fields are leaves; the object itself is not), and one more leaf is refused.
        Assert.Null(JsonObjectShapes.Validate(Shape(ShapedJsonNestedFieldTests.Obj("o", true, Scalars(32, "n")), List("items", true, Scalars(31)))));
        Assert.Contains("64 leaf", JsonObjectShapes.Validate(Shape(ShapedJsonNestedFieldTests.Obj("o", true, Scalars(32, "n")), List("items", true, Scalars(32)))));
        // 30 scalars + the nested object's one leaf + the list (1) + 32 element leaves = 64; a second nested leaf makes 65.
        Assert.Null(JsonObjectShapes.Validate(Shape([.. Scalars(30, "t"), ShapedJsonNestedFieldTests.Obj("o", true, Scalars(1, "n")), List("items", true, Scalars(32))])));
        Assert.Contains("64 leaf", JsonObjectShapes.Validate(Shape([.. Scalars(30, "t"), ShapedJsonNestedFieldTests.Obj("o", true, Scalars(2, "n")), List("items", true, Scalars(32))])));
        // Nested object leaves and element leaves share the same total.
        Assert.Null(JsonObjectShapes.Validate(Shape(ShapedJsonNestedFieldTests.Obj("o", true, Scalars(31, "n")), List("items", true, Scalars(32)))));
        // Two lists of one scalar field each cost two leaves for the lists plus two for the elements.
        Assert.Null(JsonObjectShapes.Validate(Shape(List("a", true, Scalar("x", "string")), List("b", true, Scalar("x", "string")))));
        // Ids are unique per level only: the same id may appear in the parent and in the element shape.
        Assert.Null(JsonObjectShapes.Validate(Shape(Scalar("sku", "string"), List("items", true, Scalar("sku", "string")))));
        Assert.Contains("'items[].sku'", JsonObjectShapes.Validate(Shape(List("items", true, Scalar("sku", "string"), Scalar("sku", "integer")))));
    }

    [Fact]
    public void An_item_shape_validates_on_its_own_as_an_element_level_with_no_object_and_no_element_shape()
    {
        Assert.Null(JsonObjectShapes.ValidateElementShape(Lines.Fields[1].ElementShape));
        Assert.NotNull(JsonObjectShapes.ValidateElementShape(null));
        Assert.Equal("object.shape.elements.object", JsonObjectShapes.ValidateElementShape(Shape(ShapedJsonNestedFieldTests.Obj("o", true, Scalar("b", "string"))))!.Value.Code);
        Assert.Equal("object.shape.elements.nested", JsonObjectShapes.ValidateElementShape(Shape(List("l", true, Scalar("b", "string"))))!.Value.Code);
    }

    // ---- serialization and golden bytes ---------------------------------------------------------------------------

    [Fact]
    public void The_element_shape_serializes_after_shape_and_existing_shapes_keep_their_bytes()
    {
        Assert.Equal("""{"fields":[{"id":"a","name":"A","type":"string","required":true}]}""", Wire(Shape(new JsonObjectFieldShape("a", "A", "string", true))));
        Assert.Equal("""{"fields":[{"id":"t","name":"T","type":"array","required":false,"element":"integer"}]}""",
            Wire(Shape(new JsonObjectFieldShape("t", "T", "array", false) { Element = "integer" })));
        Assert.Equal("""{"fields":[{"id":"c","name":"C","type":"object","required":true,"shape":{"fields":[{"id":"n","name":"N","type":"string","required":true}]}}]}""",
            Wire(Shape(new JsonObjectFieldShape("c", "C", "object", true) { Shape = Shape(new JsonObjectFieldShape("n", "N", "string", true)) })));
        Assert.Equal("""{"fields":[{"id":"l","name":"L","type":"array","required":true,"elementShape":{"fields":[{"id":"n","name":"N","type":"string","required":true}]}}]}""",
            Wire(Shape(new JsonObjectFieldShape("l", "L", "array", true) { ElementShape = Shape(new JsonObjectFieldShape("n", "N", "string", true)) })));
        Assert.Equal("""{"fieldId":"a","dataType":"string"}""", Wire(new ObjectGetConfiguration("a", "string")));
        Assert.Equal("""{"fieldId":"c","dataType":"string","path":["n"]}""", Wire(new ObjectGetConfiguration("c", "string") { Path = ["n"] }));
        Assert.Equal("""{"fieldId":"l","dataType":"array\u003Cjson\u003E","itemShape":{"fields":[{"id":"n","name":"N","type":"string","required":true}]}}""",
            Wire(new ObjectGetConfiguration("l", "array<json>") { ItemShape = Shape(new JsonObjectFieldShape("n", "N", "string", true)) }));
    }

    [Fact]
    public void Existing_function_and_workflow_golden_hashes_are_unchanged()
    {
        Assert.Equal(ShapedJsonNestedFieldTests.GoldenNestedFunctionHash, GraphFunctionJson.ComputeHash(ShapedJsonNestedFieldTests.NestedFunction()));
        var nested = ShapedJsonNestedFieldTests.GetGraph(ShapedJsonNestedFieldTests.Order, "customer", ["name"], "string");
        Assert.DoesNotContain("elementShape", WorkflowJson.Serialize(nested), StringComparison.Ordinal);
        Assert.DoesNotContain("itemShape", WorkflowJson.Serialize(nested), StringComparison.Ordinal);
    }

    [Fact]
    public void A_workflow_with_a_list_round_trips_with_structurally_equal_shapes_and_a_pinned_golden_hash()
    {
        var graph = ListGraph();
        Assert.Empty(WorkflowValidator.Validate(graph));
        var text = WorkflowJson.Serialize(graph);
        Assert.Contains("\"elementShape\":{\"fields\":[", System.Text.Json.Nodes.JsonNode.Parse(text)!.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("\"itemShape\":{\"fields\":[", System.Text.Json.Nodes.JsonNode.Parse(text)!.ToJsonString(), StringComparison.Ordinal);
        var restored = WorkflowJson.Deserialize(text);
        Assert.Equal(text, WorkflowJson.Serialize(restored));
        Assert.Equal(WorkflowJson.ComputeHash(graph), WorkflowJson.ComputeHash(restored));
        // ImmutableArray equality is by reference; the records compare structurally, so a deserialized shape equals the original.
        Assert.Equal(graph.Nodes["input"].InputShape, restored.Nodes["input"].InputShape);
        Assert.Equal(graph.Nodes["list"].ObjectGet, restored.Nodes["list"].ObjectGet);
        Assert.Equal(graph.Nodes["list"].ObjectGet!.GetHashCode(), restored.Nodes["list"].ObjectGet!.GetHashCode());
        Assert.NotEqual(graph.Nodes["list"].ObjectGet, graph.Nodes["list"].ObjectGet! with { ItemShape = Shape(Scalar("sku", "string")) });
        Assert.Equal(GoldenListWorkflowHash, WorkflowJson.ComputeHash(graph));
    }

    internal const string GoldenListWorkflowHash = "d823edf0cccb6901ba64d014649b17395588b0858c0fb52599c2868e840693e2";

    // ---- values: validation, indexed paths, caps and canonical form -----------------------------------------------

    [Theory]
    [InlineData("""{"title":"t","items":[]}""", null)]
    [InlineData("""{"title":"t","items":[{"sku":"a","qty":1},{"sku":"b","qty":2,"note":"n","tags":["x"]}]}""", null)]
    [InlineData("""{"title":"t"}""", "Required field 'items' is missing.")]
    [InlineData("""{"title":"t","items":null}""", "Field 'items' must be an array of objects.")]
    [InlineData("""{"title":"t","items":{}}""", "Field 'items' must be an array of objects.")]
    [InlineData("""{"title":"t","items":["a"]}""", "Field 'items' item 0 must be an object.")]
    [InlineData("""{"title":"t","items":[{"sku":"a","qty":1},null]}""", "Field 'items' item 1 must be an object.")]
    [InlineData("""{"title":"t","items":[{"sku":"a","qty":1},[]]}""", "Field 'items' item 1 must be an object.")]
    [InlineData("""{"title":"t","items":[{"sku":"a","qty":1},{"sku":"b","qty":2},{"sku":"c"}]}""", "Required field 'items[2].qty' is missing.")]
    [InlineData("""{"title":"t","items":[{"sku":"a","qty":1},{"sku":"b","qty":2},{"sku":"c","qty":1.5}]}""", "Field 'items[2].qty' must be an integer value.")]
    [InlineData("""{"title":"t","items":[{"sku":"a","qty":1,"zzz":1}]}""", "Field 'items[0].zzz' is not declared by the shape.")]
    [InlineData("""{"title":"t","items":[{"sku":"a","sku":"b","qty":1}]}""", "Field 'items[0].sku' appears more than once.")]
    [InlineData("""{"title":"t","items":[{"sku":null,"qty":1}]}""", "Field 'items[0].sku' must be a string value.")]
    [InlineData("""{"title":"t","items":[{"sku":"a","qty":1,"tags":["x",2]}]}""", "Field 'items[0].tags' item 1 must be a string value.")]
    public void List_values_are_validated_item_by_item_with_an_indexed_path_in_the_error(string json, string? expected) =>
        Assert.Equal(expected, JsonObjectShapes.ValidateValue(Lines, json));

    [Fact]
    public void A_list_holds_at_most_sixty_four_items()
    {
        string With(int count) => "{\"title\":\"t\",\"items\":[" + string.Join(',', Enumerable.Repeat("{\"sku\":\"a\",\"qty\":1}", count)) + "]}";
        Assert.Equal(64, JsonObjectShapeLimits.MaximumArrayItems);
        Assert.Null(JsonObjectShapes.ValidateValue(Lines, With(64)));
        Assert.Equal("Field 'items' may hold at most 64 items.", JsonObjectShapes.ValidateValue(Lines, With(65)));
    }

    [Fact]
    public void Canonical_form_orders_keys_ordinally_inside_every_item_and_is_idempotent()
    {
        const string input = """{ "items": [ {"qty": -0, "tags": ["b","a"], "sku": "é"}, {"sku":"z","note":"n","qty":2} ], "title": "t" }""";
        Assert.True(JsonObjectShapes.TryCanonicalize(Lines, input, out var canonical, out var error), error);
        Assert.Equal("{\"items\":[{\"qty\":0,\"sku\":\"\\u00E9\",\"tags\":[\"b\",\"a\"]},{\"note\":\"n\",\"qty\":2,\"sku\":\"z\"}],\"title\":\"t\"}", canonical);
        Assert.True(JsonObjectShapes.TryCanonicalize(Lines, canonical, out var again, out _));
        Assert.Equal(canonical, again);
        // Ordinal, not culture: uppercase sorts before lowercase inside an item as at every other level.
        var mixed = Shape(List("l", true, Scalar("b", "string"), Scalar("B", "string"), Scalar("a", "string")));
        Assert.True(JsonObjectShapes.TryCanonicalize(mixed, """{"l":[{"b":"1","a":"2","B":"3"}]}""", out var ordinal, out _));
        Assert.Equal("""{"l":[{"B":"3","a":"2","b":"1"}]}""", ordinal);
        Assert.False(JsonObjectShapes.TryCanonicalize(Lines, """{"title":"t","items":[{"sku":"a"}]}""", out var empty, out var bad));
        Assert.Equal(string.Empty, empty);
        Assert.Equal("Required field 'items[0].qty' is missing.", bad);
    }

    [Fact]
    public void The_sixteen_kibibyte_cap_applies_to_a_full_list_both_as_input_text_and_as_canonical_text_after_escape_expansion()
    {
        // Worst case by shape: 64 items of 32 fields. The raw text alone is far over the cap and is refused with the named error.
        var wide = Shape(List("items", true, Scalars(32)));
        string Item(string value) => "{" + string.Join(',', Ids(32).Select(id => $"\"{id}\":\"{value}\"")) + "}";
        var worst = "{\"items\":[" + string.Join(',', Enumerable.Repeat(Item("é"), 64)) + "]}";
        Assert.True(worst.Length > JsonObjectShapeLimits.MaximumPayloadCharacters);
        Assert.Equal($"JSON object exceeds {JsonObjectShapeLimits.MaximumPayloadCharacters} characters.", JsonObjectShapes.ValidateValue(wide, worst));
        Assert.False(JsonObjectShapes.TryCanonicalize(wide, worst, out var none, out var capError));
        Assert.Equal(string.Empty, none);
        Assert.Contains("exceeds 16384 characters", capError, StringComparison.Ordinal);

        // Escape expansion: a raw text under the cap whose canonical text (each é becomes \u00E9) is over it.
        var narrow = Shape(List("items", true, Scalars(4)));
        string Narrow() => "{" + string.Join(',', Ids(4).Select(id => $"\"{id}\":\"{new string('é', 10)}\"")) + "}";
        var raw = "{\"items\":[" + string.Join(',', Enumerable.Repeat(Narrow(), 64)) + "]}";
        Assert.True(raw.Length < JsonObjectShapeLimits.MaximumPayloadCharacters);
        Assert.Null(JsonObjectShapes.ValidateValue(narrow, raw));
        Assert.False(JsonObjectShapes.TryCanonicalize(narrow, raw, out var canonical, out var error));
        Assert.Equal(string.Empty, canonical);
        Assert.Contains("exceeds 16384 characters in canonical form", error!.Replace(",", ""), StringComparison.Ordinal);
    }

    // ---- compatibility --------------------------------------------------------------------------------------------

    [Fact]
    public void Compatibility_recurses_into_the_element_shape_with_directional_optionality()
    {
        Assert.Null(JsonObjectShapes.CheckCompatible(Lines, Lines));
        var renamed = Shape(Scalar("title", "string"), List("items", true, Scalar("sku", "string"), Scalar("qty", "integer"), Scalar("note", "string", false), Array("tags", "string", false)) with { Name = "Other" });
        Assert.Null(JsonObjectShapes.CheckCompatible(Lines, renamed));
        // Order inside the element shape is display only.
        var reordered = Shape(Scalar("title", "string"), List("items", true, Array("tags", "string", false), Scalar("note", "string", false), Scalar("qty", "integer"), Scalar("sku", "string")));
        Assert.Null(JsonObjectShapes.CheckCompatible(Lines, reordered));
        Assert.Null(JsonObjectShapes.CheckCompatible(Shape(List("l", true, Scalar("a", "string"))), Shape(List("l", true, Scalar("a", "string", false)))));
        Assert.Contains("'l[].a'", JsonObjectShapes.CheckCompatible(Shape(List("l", true, Scalar("a", "string", false))), Shape(List("l", true, Scalar("a", "string")))));
        Assert.Contains("optional in the source", JsonObjectShapes.CheckCompatible(Shape(List("l", false, Scalar("a", "string"))), Shape(List("l", true, Scalar("a", "string")))));
        Assert.Contains("'l[].b'", JsonObjectShapes.CheckCompatible(Shape(List("l", true, Scalar("a", "string"), Scalar("b", "string"))), Shape(List("l", true, Scalar("a", "string")))));
        Assert.Contains("'l[].b'", JsonObjectShapes.CheckCompatible(Shape(List("l", true, Scalar("a", "string"))), Shape(List("l", true, Scalar("a", "string"), Scalar("b", "string")))));
        Assert.Contains("'l[].a'", JsonObjectShapes.CheckCompatible(Shape(List("l", true, Scalar("a", "string"))), Shape(List("l", true, Scalar("a", "integer")))));
    }

    [Fact]
    public void A_scalar_element_array_and_an_element_shape_array_never_match_and_the_message_says_so()
    {
        var scalars = Shape(Array("l", "string"));
        var objects = Shape(List("l", true, Scalar("a", "string")));
        var forward = JsonObjectShapes.CheckCompatible(scalars, objects)!;
        Assert.Equal("Field 'l' is an array of string in the source shape but an array of objects in the target shape.", forward);
        var backward = JsonObjectShapes.CheckCompatible(objects, scalars)!;
        Assert.Equal("Field 'l' is an array of objects in the source shape but an array of string in the target shape.", backward);
        Assert.NotNull(JsonObjectShapes.CheckCompatible(Shape(List("l", true, Scalar("a", "string"))), Shape(Scalar("l", "string"))));
        Assert.NotNull(JsonObjectShapes.CheckCompatible(Shape(List("l", true, Scalar("a", "string"))), Shape(ShapedJsonNestedFieldTests.Obj("l", true, Scalar("a", "string")))));
    }

    // ---- reading by path ------------------------------------------------------------------------------------------

    [Fact]
    public void Reading_the_list_returns_a_json_array_and_a_path_through_it_is_refused_with_guidance()
    {
        const string json = """{"title":"t","items":[{"sku":"a","qty":1},{"qty":2,"sku":"b"}]}""";
        Assert.True(JsonObjectShapes.TryReadField(Lines, json, "items", out var value, out var error), error);
        Assert.Equal("""[{"sku":"a","qty":1},{"qty":2,"sku":"b"}]""", Assert.IsType<JsonElement>(value).GetRawText());
        Assert.False(JsonObjectShapes.TryReadField(Lines, json, "items", ["sku"], out _, out var through));
        Assert.Contains("array of objects", through, StringComparison.Ordinal);
        Assert.Contains("For Each", through, StringComparison.Ordinal);
        Assert.False(JsonObjectShapes.TryReadField(Lines, """{"title":"t","items":[{"sku":"a"}]}""", "items", out _, out var invalid));
        Assert.Equal("Required field 'items[0].qty' is missing.", invalid);
    }

    // ---- workflow validation --------------------------------------------------------------------------------------

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
        .Add("x", new(new("input", "then"), new("output", "execute"), "execution"));

    private static WorkflowDefinition PassThrough(JsonObjectShape? input, JsonObjectShape? output)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = input })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = output });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("v", new(new("input", "out"), new("output", "in"), "data"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "pass", "input", nodes, data) { ExecutionConnections = Flow };
    }

    internal static ObjectGetConfiguration ListGet(JsonObjectShape? itemShape = null, string field = "items", string dataType = "array<json>") =>
        new(field, dataType) { ItemShape = itemShape ?? Lines.Fields[1].ElementShape };

    /// <summary>
    /// Input(shaped) → get(items, itemShape) → For Each(array) ; item → get(itemField) → agent in the body; completed → Output.
    /// With <paramref name="itemGet"/> null the body reads only the index.
    /// </summary>
    internal static WorkflowDefinition ListGraph(JsonObjectShape? shape = null, ObjectGetConfiguration? listGet = null, ObjectGetConfiguration? itemGet = null, bool withItemGet = true)
    {
        itemGet ??= new("sku", "string");
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = shape ?? Lines })
            .Add("list", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = listGet ?? ListGet() })
            .Add("each", new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = "json" })
            .Add("body", new(NodeTypes.LoopBody, "1.0.0"))
            .Add("agent", new(NodeTypes.Agent, "1.0.0", Agent: new("fixture", null, "Process input", [])))
            .Add("done", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("done") })
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("list", "in"), "data"))
            .Add("b", new(new("list", "out"), new("each", "array"), "data"))
            .Add("r", new(new("done", "out"), new("output", "in"), "data"));
        if (withItemGet)
        {
            nodes = nodes.Add("pick", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = itemGet });
            data = data.Add("c", new(new("each", "item"), new("pick", "in"), "data"))
                .Add("d", new(new("pick", "out"), new("agent", "in"), "data"));
        }
        else
        {
            nodes = nodes.Add("label", new(NodeTypes.IntegerToString, "1.0.0"));
            data = data.Add("c", new(new("each", "index"), new("label", "in"), "data")).Add("d", new(new("label", "out"), new("agent", "in"), "data"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "list-run", "input", nodes, data)
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("start", new(new("input", "then"), new("each", "execute"), "execution"))
                .Add("body-start", new(new("each", "body"), new("body", "execute"), "execution"))
                .Add("process", new(new("body", "then"), new("agent", "execute"), "execution"))
                .Add("return", new(new("agent", "out"), new("each", "feedback"), "execution"))
                .Add("complete", new(new("each", "completed"), new("output", "execute"), "execution"))
        };
    }

    [Fact]
    public void A_get_of_the_list_with_its_item_shape_and_a_typed_get_on_the_item_validate()
    {
        Assert.Empty(WorkflowValidator.Validate(ListGraph()));
        // Other leaf types resolve against the item shape (the agent sink wants text, so only the typed-read codes are compared).
        Assert.DoesNotContain(Codes(ListGraph(itemGet: new("qty", "integer"))), code => code.StartsWith("object.", StringComparison.Ordinal));
        Assert.DoesNotContain(Codes(ListGraph(itemGet: new("tags", "array<string>"))), code => code.StartsWith("object.", StringComparison.Ordinal));
        Assert.DoesNotContain(Codes(ListGraph(itemGet: new("note", "string"))), code => code.StartsWith("object.", StringComparison.Ordinal));
        // The list wire derives its type from the configuration, and the item pin stays plain json for For Each.
        Assert.Equal([new WorkflowPort("out", "array<json>")], WorkflowPorts.ExplicitDataOutputs(ListGraph().Nodes["list"]).ToArray());
        Assert.Equal(new WorkflowPort("item", "json"), WorkflowPorts.ExplicitDataOutputs(ListGraph().Nodes["each"]).First());
    }

    [Theory]
    [InlineData("sku", "integer", "object.get.source", "nodes.pick.objectGet.dataType")]   // leaf is a string
    [InlineData("nope", "string", "object.get.source", "nodes.pick.objectGet.fieldId")]    // not an item field
    [InlineData("title", "string", "object.get.source", "nodes.pick.objectGet.fieldId")]   // a field of the parent, not of the item
    [InlineData("tags", "array<integer>", "object.get.source", "nodes.pick.objectGet.dataType")]
    public void A_typed_get_on_the_item_that_does_not_match_the_item_shape_is_rejected_at_the_wrong_member(string field, string dataType, string code, string path)
    {
        var issue = Assert.Single(WorkflowValidator.Validate(ListGraph(itemGet: new(field, dataType))), candidate => candidate.Code == code);
        Assert.Equal(path, issue.Path);
    }

    [Fact]
    public void Array_json_is_a_get_type_only_together_with_an_item_shape()
    {
        var graph = ListGraph();
        var withoutItemShape = graph with { Nodes = graph.Nodes.SetItem("list", graph.Nodes["list"] with { ObjectGet = new ObjectGetConfiguration("items", "array<json>") }) };
        var issue = Assert.Single(WorkflowValidator.Validate(withoutItemShape), candidate => candidate.Code == "object.get.configuration" && candidate.Path == "nodes.list.objectGet");
        Assert.Contains("never returns json", issue.Message, StringComparison.Ordinal);
        Assert.False(JsonObjectShapes.IsGetDataType("array<json>"));
        Assert.True(JsonObjectShapes.IsGetDataType("array<json>", Lines.Fields[1].ElementShape));
        Assert.False(JsonObjectShapes.IsGetDataType("array<string>", Lines.Fields[1].ElementShape));
        Assert.False(JsonObjectShapes.IsGetDataType("json", Lines.Fields[1].ElementShape));
        Assert.True(JsonObjectShapes.IsGetDataType("array<string>"));
        Assert.True(JsonObjectShapes.IsGetDataType("integer"));
    }

    [Fact]
    public void An_item_shape_is_invalid_on_any_other_data_type_with_a_path_or_with_an_object_or_nested_element_field()
    {
        var item = Lines.Fields[1].ElementShape;
        Assert.Contains("object.get.configuration", Codes(ListGraph(listGet: ListGet(dataType: "array<string>"))));
        Assert.Contains("object.get.configuration", Codes(ListGraph(listGet: ListGet(dataType: "string"))));
        Assert.Contains("object.get.configuration", Codes(ListGraph(listGet: ListGet() with { Path = ["sku"] })));
        Assert.Contains("object.get.configuration", Codes(ListGraph(listGet: ListGet(Shape(ShapedJsonNestedFieldTests.Obj("o", true, Scalar("b", "string")))))));
        Assert.Contains("object.get.configuration", Codes(ListGraph(listGet: ListGet(Shape(List("l", true, Scalar("b", "string")))))));
        Assert.Contains("object.get.configuration", Codes(ListGraph(listGet: ListGet(new JsonObjectShape([])))));
        Assert.True(JsonObjectShapes.IsValidGetConfiguration(ListGet(item)));
        Assert.False(JsonObjectShapes.IsValidGetConfiguration(new ObjectGetConfiguration("items", "array<json>")));
    }

    [Fact]
    public void The_item_shape_must_equal_the_field_element_shape_and_a_list_field_must_declare_one()
    {
        var missing = Assert.Single(WorkflowValidator.Validate(ListGraph(shape: Lines, listGet: new ObjectGetConfiguration("items", "array<json>") { ItemShape = Shape(Scalar("sku", "string")) })), issue => issue.Code == "object.get.source");
        Assert.Equal("nodes.list.objectGet.itemShape", missing.Path);
        Assert.Contains("does not match", missing.Message, StringComparison.Ordinal);
        // A get of a scalar array may not carry one, and a scalar array is not a list.
        var wrongField = ShapedJsonArrayFieldTests.ArrayGraph(ShapedJsonArrayFieldTests.Basket);
        var scalarList = wrongField with { Nodes = wrongField.Nodes.SetItem("get", wrongField.Nodes["get"] with { ObjectGet = wrongField.Nodes["get"].ObjectGet! with { ItemShape = Lines.Fields[1].ElementShape } }) };
        Assert.Contains("object.get.configuration", Codes(scalarList));
        // Reading a list field as array<json> without an item shape is a configuration error (and a source error when it were allowed).
        var absent = CheckGet(Lines, new ObjectGetConfiguration("items", "array<json>"));
        Assert.Equal("itemShape", absent!.Value.Member);
        Assert.Equal("dataType", CheckGet(Shape(Scalar("items", "string")), ListGet())!.Value.Member);
        Assert.Null(CheckGet(Lines, ListGet()));
        // A required-ness or type change of an element field makes the copy unequal, so a stale item shape is rejected.
        var edited = Shape(Scalar("title", "string"), List("items", true, Scalar("sku", "string"), Scalar("qty", "integer", false), Scalar("note", "string", false), Array("tags", "string", false)));
        Assert.Equal("itemShape", CheckGet(edited, ListGet())!.Value.Member);
        var fieldType = Shape(Scalar("title", "string"), List("items", true, Scalar("sku", "string"), Scalar("qty", "number"), Scalar("note", "string", false), Array("tags", "string", false)));
        Assert.Equal("itemShape", CheckGet(fieldType, ListGet())!.Value.Member);
        var renamed = Shape(Scalar("title", "string"), List("items", true, Scalar("sku", "string") with { Name = "Other" }, Scalar("qty", "integer"), Scalar("note", "string", false), Array("tags", "string", false)));
        Assert.Equal("itemShape", CheckGet(renamed, ListGet())!.Value.Member);
    }

    private static JsonObjectShapes.GetSourceProblem? CheckGet(JsonObjectShape? source, ObjectGetConfiguration get) => JsonObjectShapes.CheckGetSource(source, get, "missing");

    [Fact]
    public void A_shaped_output_and_a_child_call_are_checked_against_the_element_shape()
    {
        Assert.Empty(WorkflowValidator.Validate(PassThrough(Lines, Lines)));
        var other = Shape(Scalar("title", "string"), List("items", true, Scalar("sku", "string"), Scalar("qty", "string"), Scalar("note", "string", false), Array("tags", "string", false)));
        Assert.Contains("object.shape.incompatible", Codes(PassThrough(Lines, other)));
        var scalarList = Shape(Scalar("title", "string"), Array("items", "string"));
        var mismatch = Assert.Single(WorkflowValidator.Validate(PassThrough(Lines, scalarList)), issue => issue.Code == "object.shape.incompatible");
        Assert.Contains("an array of objects in the source shape but an array of string in the target shape", mismatch.Message, StringComparison.Ordinal);
    }

    // ---- the derived item arm -------------------------------------------------------------------------------------

    [Fact]
    public void The_item_port_of_a_for_each_over_a_get_with_an_item_shape_carries_that_shape_by_one_shared_derivation()
    {
        var graph = ListGraph();
        var item = JsonObjectShapes.SourceShape(graph, new PortReference("each", "item"));
        Assert.Equal(Lines.Fields[1].ElementShape, item);
        Assert.Equal(item, JsonObjectShapes.ForEachItemShape(graph, "each"));
        // The index pin and any other port stay unshaped; the Input still has its own shape.
        Assert.Null(JsonObjectShapes.SourceShape(graph, new PortReference("each", "index")));
        Assert.Equal(Lines, JsonObjectShapes.SourceShape(graph, new PortReference("input", "out")));
        // Nothing is persisted: the For Each node carries no shape and serializes exactly as before.
        Assert.Equal(new NodeDefinition(NodeTypes.ForEach, "1.0.0") { ArrayElementType = "json" }, graph.Nodes["each"]);
        Assert.DoesNotContain("itemShape", Wire(graph.Nodes["each"]), StringComparison.Ordinal);
        Assert.Equal("json", Assert.Single(WorkflowPorts.ExplicitDataOutputs(graph.Nodes["each"]), port => port.Id == "item").DataType);
    }

    [Fact]
    public void The_derived_arm_is_one_hop_only_and_needs_a_direct_wire_from_a_get_with_an_item_shape()
    {
        var graph = ListGraph();
        // A For Each over an array literal or an array transform has no derived shape.
        var literal = graph with
        {
            Nodes = graph.Nodes.SetItem("list", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new("json", "[]") }),
            Connections = graph.Connections.Remove("a")
        };
        Assert.Null(JsonObjectShapes.ForEachItemShape(literal, "each"));
        var append = graph with
        {
            Nodes = graph.Nodes.Add("append", new(NodeTypes.ArrayAppend, "1.0.0") { ArrayElementType = "json" }),
            Connections = graph.Connections.SetItem("b", new(new("append", "out"), new("each", "array"), "data"))
                .Add("p", new(new("list", "out"), new("append", "array"), "data"))
        };
        Assert.Null(JsonObjectShapes.ForEachItemShape(append, "each"));
        var concatenate = graph with
        {
            Nodes = graph.Nodes.Add("cat", new(NodeTypes.ArrayConcatenate, "1.0.0") { ArrayElementType = "json" }),
            Connections = graph.Connections.SetItem("b", new(new("cat", "out"), new("each", "array"), "data"))
        };
        Assert.Null(JsonObjectShapes.ForEachItemShape(concatenate, "each"));
        // A get with a scalar item type, a typed For Each over another element type, and a missing node are not derived either.
        Assert.Null(JsonObjectShapes.ForEachItemShape(graph with { Nodes = graph.Nodes.SetItem("each", graph.Nodes["each"] with { ArrayElementType = "string" }) }, "each"));
        Assert.Null(JsonObjectShapes.ForEachItemShape(graph, "list"));
        Assert.Null(JsonObjectShapes.ForEachItemShape(graph, "missing"));
        // A get on the item of a For Each that has no derived shape has no source shape, so the typed read is refused.
        Assert.Contains(WorkflowValidator.Validate(append), issue => issue.Code == "object.get.source" && issue.Path == "nodes.pick");
    }

    [Fact]
    public void A_get_on_the_item_of_a_for_each_over_an_array_literal_is_refused_because_nothing_declares_the_item_shape()
    {
        var graph = ListGraph();
        var literal = graph with
        {
            Nodes = graph.Nodes.SetItem("list", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new("json", "[]") }),
            Connections = graph.Connections.Remove("a")
        };
        Assert.Null(JsonObjectShapes.ForEachItemShape(literal, "each"));
        Assert.Contains(WorkflowValidator.Validate(literal), issue => issue.Code == "object.get.source" && issue.Path == "nodes.pick");
    }

    [Fact]
    public void The_leaf_choices_list_the_list_for_its_get_and_the_item_fields_for_the_get_on_the_item()
    {
        var graph = ListGraph();
        Assert.Contains(GraphEditing.ObjectGetFieldChoices(graph, "list"), field => field.Id == "items");
        Assert.Contains(GraphEditing.ObjectGetLeafChoices(graph, "list"), choice => choice.Path.SequenceEqual(["items"]));
        // The get on the item selects among the element fields, never the parent fields.
        Assert.Equal(["sku", "qty", "note", "tags"], GraphEditing.ObjectGetFieldChoices(graph, "pick").Select(field => field.Id).ToArray());
        Assert.Equal(["sku", "qty", "note", "tags"], GraphEditing.ObjectGetLeafChoices(graph, "pick").Select(choice => choice.Path[0]).ToArray());
        // A list field is selectable only as the whole array: its fields are not reachable by id path from the same get.
        Assert.Contains("array of objects", Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectGetPath(graph, "list", ["items", "sku"])).Message, StringComparison.Ordinal);
        var reselected = GraphEditing.SetObjectGetPath(graph, "list", ["items"]);
        Assert.Equal(new ObjectGetConfiguration("items", "array<json>") { ItemShape = Lines.Fields[1].ElementShape }, reselected.Nodes["list"].ObjectGet);
        var pick = GraphEditing.SetObjectGetPath(graph, "pick", ["note"]);
        Assert.Equal(new ObjectGetConfiguration("note", "string"), pick.Nodes["pick"].ObjectGet);
    }

    // ---- editing guards -------------------------------------------------------------------------------------------

    /// <summary>The get on the list reads the array directly (no For Each reader): a direct reader only.</summary>
    private static WorkflowDefinition DirectOnly()
    {
        var graph = ListGraph(withItemGet: false);
        return graph;
    }

    [Fact]
    public void Editing_the_list_or_an_element_field_is_refused_while_a_get_reads_the_list_directly()
    {
        var graph = DirectOnly();
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(graph, "input", "items"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", "items", "array", "string"));
        Assert.Throws<ArgumentException>(() => GraphEditing.RenameInputShapeField(graph, "input", "items", "Lines"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldRequired(graph, "input", "items", false));
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(graph, "input", ["items", "note"]));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", ["items", "note"], "integer"));
        Assert.Throws<ArgumentException>(() => GraphEditing.RenameInputShapeField(graph, "input", ["items", "note"], "Remark"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldRequired(graph, "input", ["items", "note"], true));
        Assert.Throws<ArgumentException>(() => GraphEditing.AddInputShapeField(graph, "input", ["items"]));
        Assert.Throws<ArgumentException>(() => GraphEditing.MoveInputShapeField(graph, "input", ["items", "note"], -1));
        var message = Assert.Throws<ArgumentException>(() => GraphEditing.RenameInputShapeField(graph, "input", ["items", "note"], "Remark")).Message;
        Assert.Contains("list", message, StringComparison.Ordinal);
        Assert.Contains("items", message, StringComparison.Ordinal);
        // Unrelated edits stay free: a sibling field, the parent shape's order, and a no-op retype of an unrelated field.
        Assert.NotNull(GraphEditing.RenameInputShapeField(graph, "input", "title", "Heading"));
        Assert.NotNull(GraphEditing.SetInputShapeFieldRequired(graph, "input", "title", false));
        Assert.NotNull(GraphEditing.MoveInputShapeField(graph, "input", "items", -1));
        Assert.NotNull(GraphEditing.AddInputShapeField(graph, "input"));
        Assert.NotNull(GraphEditing.SetInputShapeFieldType(graph, "input", "title", "integer"));
    }

    [Fact]
    public void The_guards_refuse_while_a_get_on_the_item_reads_through_a_for_each_and_name_the_derived_reader()
    {
        var graph = ListGraph(itemGet: new("sku", "string"));
        // Removing or retyping the field the item get reads, its list, and the other element fields (the item shape copy would diverge).
        var remove = Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(graph, "input", ["items", "sku"]));
        Assert.Contains("pick", remove.Message, StringComparison.Ordinal);
        Assert.Contains("items.[].sku through For Each", remove.Message, StringComparison.Ordinal);
        var removeList = Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(graph, "input", "items"));
        Assert.Contains("list", removeList.Message, StringComparison.Ordinal);
        Assert.Contains("pick (items.[].sku through For Each)", removeList.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", ["items", "sku"], "integer"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(graph, "input", "items", "array", "string"));
        Assert.Throws<ArgumentException>(() => GraphEditing.RenameInputShapeField(graph, "input", ["items", "sku"], "Code"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldRequired(graph, "input", ["items", "sku"], false));
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(graph, "input", ["items", "tags"]));
        Assert.Throws<ArgumentException>(() => GraphEditing.RenameInputShapeField(graph, "input", ["items", "note"], "Remark"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldRequired(graph, "input", ["items", "qty"], false));
        Assert.Throws<ArgumentException>(() => GraphEditing.RenameInputShapeField(graph, "input", "items", "Lines"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldRequired(graph, "input", "items", false));
        Assert.Throws<ArgumentException>(() => GraphEditing.AddInputShapeField(graph, "input", ["items"]));
        Assert.Throws<ArgumentException>(() => GraphEditing.MoveInputShapeField(graph, "input", ["items", "qty"], -1));
        // The list field itself can still move, and unrelated fields stay free.
        Assert.NotNull(GraphEditing.MoveInputShapeField(graph, "input", "items", -1));
        Assert.NotNull(GraphEditing.RenameInputShapeField(graph, "input", "title", "Heading"));
        Assert.NotNull(GraphEditing.RemoveInputShapeField(graph, "input", "title"));
    }

    [Fact]
    public void A_derived_reader_alone_is_enough_to_refuse_removal_when_only_the_item_get_names_the_field()
    {
        // The For Each reads the list through a get whose reader address is the array field; removing an element field the item get does not
        // read still refuses (copy divergence), and the message lists both readers of the list.
        var graph = ListGraph(itemGet: new("qty", "integer"));
        var message = Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(graph, "input", ["items", "note"])).Message;
        Assert.Contains("list", message, StringComparison.Ordinal);
        Assert.Contains("pick (items.[].qty through For Each)", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_any_reader_of_the_list_every_edit_is_allowed_and_creating_a_list_by_helper_keeps_the_shape_valid()
    {
        var plain = PassThrough(Lines, null);
        Assert.NotNull(GraphEditing.RemoveInputShapeField(plain, "input", ["items", "note"]));
        Assert.NotNull(GraphEditing.RenameInputShapeField(plain, "input", ["items", "note"], "Remark"));
        Assert.NotNull(GraphEditing.SetInputShapeFieldRequired(plain, "input", ["items", "qty"], false));
        Assert.NotNull(GraphEditing.SetInputShapeFieldType(plain, "input", ["items", "qty"], "number"));
        Assert.NotNull(GraphEditing.MoveInputShapeField(plain, "input", ["items", "qty"], -1));
        var added = GraphEditing.AddInputShapeField(plain, "input", ["items"]);
        var items = added.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "items");
        Assert.Equal(5, items.ElementShape!.Fields.Length);
        Assert.Null(items.Element);
        Assert.StartsWith("field-", items.ElementShape.Fields[^1].Id, StringComparison.Ordinal);
        var retyped = GraphEditing.SetInputShapeFieldType(plain, "input", "items", "array", "string");
        var scalar = retyped.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "items");
        Assert.Equal(("array", "string", null), (scalar.Type, scalar.Element, scalar.ElementShape));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldType(plain, "input", ["items", "qty"], "object"));
        // The last field of an element shape cannot be removed (the list needs at least one field).
        var single = Shape(List("l", true, Scalar("a", "string")));
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(PassThrough(single, null), "input", ["l", "a"]));
        // A scalar field becomes a list with one generated element field, and only at the top level.
        var made = GraphEditing.SetInputShapeFieldToObjectList(plain, "input", "title");
        var list = made.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "title");
        Assert.True(JsonObjectShapes.IsObjectListField(list));
        Assert.Single(list.ElementShape!.Fields);
        Assert.Null(JsonObjectShapes.Validate(made.Nodes["input"].InputShape));
        // A list that already is one keeps its element shape, and a nested object field cannot become one.
        Assert.Equal(Lines.Fields[1], GraphEditing.SetInputShapeFieldToObjectList(plain, "input", "items").Nodes["input"].InputShape!.Fields[1]);
        var nested = ShapedJsonNestedFieldTests.GetGraph(ShapedJsonNestedFieldTests.Order, "note", null, "string");
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldToObjectList(nested, "input", "nope"));
        // Retyping a list field to an object drops the element shape instead of keeping a stale one.
        var asObject = GraphEditing.SetInputShapeFieldType(plain, "input", "items", "object");
        Assert.Null(asObject.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "items").ElementShape);
        Assert.Null(JsonObjectShapes.Validate(asObject.Nodes["input"].InputShape));
    }

    [Fact]
    public void Making_a_read_scalar_field_a_list_is_refused_while_a_get_reads_it()
    {
        var reader = ShapedJsonNestedFieldTests.GetGraph(Lines, "title", null, "string");
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFieldToObjectList(reader, "input", "title"));
    }

    // ---- function ports refuse element shapes ---------------------------------------------------------------------

    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static ImmutableArray<ValidationIssue> Validate(GraphFunctionDefinition function) =>
        GraphFunctionJson.Validate(function, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true);

    private static GraphFunctionDefinition ListFunction(JsonObjectShape shape, bool onOutput = false) => new("order.lines", 1, "Lines", "Passes lines.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = onOutput ? Shape(Scalar("title", "string")) : shape })),
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = onOutput ? shape : (onOutput ? null : shape) })),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order" })),
        Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))));

    [Fact]
    public void A_function_port_that_declares_an_element_shape_is_refused_at_load_validation_with_a_named_code()
    {
        var input = Validate(ListFunction(Lines));
        Assert.Contains(input, issue => issue.Code == "object.shape.function.elements" && issue.Path == "graphFunction.definition.inputs.order.shape");
        Assert.Contains(input, issue => issue.Code == "object.shape.function.elements" && issue.Path == "graphFunction.definition.outputs.order.shape");
        // An element shape below an object field in a port is refused by the same code (a port never sees one, nested or not).
        var output = Validate(ListFunction(Lines, onOutput: true));
        Assert.Contains(output, issue => issue.Code == "object.shape.function.elements" && issue.Path == "graphFunction.definition.outputs.order.shape");
        // The same text read back from JSON still refuses: the member is mapped (this build) and validation names it.
        var text = GraphFunctionJson.Serialize(ListFunction(Lines));
        Assert.Contains("\"elementShape\"", text, StringComparison.Ordinal);
        Assert.Contains(Validate(GraphFunctionJson.Deserialize(text)), issue => issue.Code == "object.shape.function.elements");
        // A scalar-only or nested function is unaffected.
        Assert.Empty(Validate(ShapedJsonNestedFieldTests.NestedPassthrough()));
        Assert.Empty(Validate(ShapedJsonNestedFieldTests.NestedFunction()));
    }

    [Fact]
    public void A_function_call_pin_never_reports_an_element_shape_and_a_workflow_list_cannot_feed_a_function_port()
    {
        var function = ListFunction(Lines);
        Assert.Null(JsonObjectShapes.FunctionCallInputShape(new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, "h") }, "order"));
        var caller = ShapedJsonNestedFieldTests.GetGraph(Lines, "title", null, "string");
        var call = new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) };
        var withCall = caller with
        {
            Nodes = caller.Nodes.Add("call", call),
            Connections = caller.Connections.Add("z", new(new("input", "out"), new("call", "order"), "data"))
        };
        Assert.Contains("object.shape.function.elements", Codes(withCall));
    }

    [Fact]
    public void Function_port_edit_helpers_refuse_to_keep_or_make_an_element_shape_and_a_function_body_cannot_read_a_list()
    {
        var function = ListFunction(Lines);
        var typeError = Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.SetPortType(function, true, "order", WorkflowDataTypes.Json));
        Assert.Contains("object.shape.function.elements", typeError.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.AddField(function, "order"));
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.RenameField(function, "order", "title", "x"));
        // A port retyped away from json drops the shape, so that stays allowed; a shape without lists edits as before.
        Assert.Null(GraphFunctionShapeEditing.SetPortType(function, true, "order", WorkflowDataTypes.String).Inputs["order"].Shape);
        var flat = ShapedJsonNestedFieldTests.NestedFunction();
        Assert.NotNull(GraphFunctionShapeEditing.AddField(flat, "order"));
        Assert.NotNull(GraphFunctionShapeEditing.SetPortType(flat, true, "order", WorkflowDataTypes.Json));

        // A get with an item shape in a function body is refused with the same named code.
        var body = ShapedJsonNestedFieldTests.NestedFunction() with
        {
            Nodes = ShapedJsonNestedFieldTests.NestedFunction().Nodes.SetItem("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("customer", "array<json>") { ItemShape = Shape(Scalar("a", "string")) } })
        };
        Assert.Contains(Validate(body), issue => issue.Code == "object.shape.function.elements" && issue.Path.EndsWith("objectGet.itemShape", StringComparison.Ordinal));
    }
}
