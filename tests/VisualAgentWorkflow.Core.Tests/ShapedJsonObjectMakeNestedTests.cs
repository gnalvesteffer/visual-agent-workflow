using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082, 2026-12-05 ruling "Nested and list-of-object make pins", gates (2) to (5): a make may declare a nested object field (a
/// <c>json</c> pin) and a list-of-objects field (an <c>array&lt;json&gt;</c> pin). A wire into such a pin is accepted only from a source that
/// guarantees a compatible shape (a shaped Input, a child Output or another make; for a list, a get that carries the same item shape), unshaped
/// json (project, merge) is refused with a named code, <c>TryMake</c> still ends in canonicalization, and the content is a refusal for a build
/// that only knows the scalar make rules.
/// </summary>
public sealed class ShapedJsonObjectMakeNestedTests
{
    private static JsonObjectFieldShape Scalar(string id, string type, bool required = true) => ShapedJsonObjectMakeTests.Scalar(id, type, required);
    private static JsonObjectFieldShape Array(string id, string element, bool required = true) => ShapedJsonObjectMakeTests.Array(id, element, required);
    internal static JsonObjectShape Shape(params JsonObjectFieldShape[] fields) => ShapedJsonObjectMakeTests.Shape(fields);
    internal static JsonObjectFieldShape Nested(string id, bool required, JsonObjectShape shape) => new(id, $"Display {id}", "object", required) { Shape = shape };
    internal static JsonObjectFieldShape List(string id, bool required, JsonObjectShape element) => new(id, $"Display {id}", "array", required) { ElementShape = element };

    internal static readonly JsonObjectShape Customer = Shape(Scalar("name", "string"), Scalar("age", "integer", false), Array("tags", "string", false));
    internal static readonly JsonObjectShape Line = Shape(Scalar("sku", "string"), Scalar("qty", "integer"), Scalar("note", "string", false));

    /// <summary>Declared out of ordinal order on purpose.</summary>
    internal static readonly JsonObjectShape Outer = Shape(
        Scalar("title", "string"), Nested("customer", true, Customer), List("lines", true, Line), Nested("sponsor", false, Customer));

    /// <summary>The shaped Input the list pin is read from: <c>lines</c> carries the same element shape as the make field.</summary>
    internal static readonly JsonObjectShape InputLines = Shape(Scalar("title", "string"), List("lines", true, Line));

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
        .Add("x", new(new("input", "then"), new("output", "execute"), "execution"));

    /// <summary>
    /// Input(title, lines) → get(title) → make.title ; get(lines, itemShape) → make.lines ; inner make(Customer) → make.customer ; make → json Output.
    /// <c>sponsor</c> (optional) stays unwired.
    /// </summary>
    internal static WorkflowDefinition NestedGraph(JsonObjectShape? outer = null, JsonObjectShape? inner = null, JsonObjectShape? outputShape = null)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = InputLines })
            .Add("get-title", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("title", "string") })
            .Add("get-lines", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("lines", "array<json>") { ItemShape = Line } })
            .Add("inner", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = inner ?? Customer })
            .Add("c-name", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("Ada") })
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = outer ?? Outer })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = outputShape });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("get-title", "in"), "data"))
            .Add("b", new(new("input", "out"), new("get-lines", "in"), "data"))
            .Add("c", new(new("get-title", "out"), new("make", "title"), "data"))
            .Add("d", new(new("get-lines", "out"), new("make", "lines"), "data"))
            .Add("e", new(new("c-name", "out"), new("inner", "name"), "data"))
            .Add("f", new(new("inner", "out"), new("make", "customer"), "data"))
            .Add("g", new(new("make", "out"), new("output", "in"), "data"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "nested-make", "input", nodes, data) { ExecutionConnections = Flow };
    }

    private static WorkflowDefinition Without(WorkflowDefinition graph, params string[] connections) =>
        graph with { Connections = graph.Connections.RemoveRange(connections) };

    private static string[] Codes(WorkflowDefinition definition) => [.. WorkflowValidator.Validate(definition).Select(issue => issue.Code)];

    // ---- shape and pins -----------------------------------------------------------------------------------------------

    [Fact]
    public void A_nested_object_field_has_a_json_pin_and_a_list_of_objects_an_array_json_pin()
    {
        Assert.Null(JsonObjectShapes.CheckMakeShape(Outer));
        Assert.Equal("json", JsonObjectShapes.MakeWireType(Outer.Fields[1]));
        Assert.Equal("array<json>", JsonObjectShapes.MakeWireType(Outer.Fields[2]));
        Assert.Equal(
            [new WorkflowPort("title", "string"), new WorkflowPort("customer", "json"), new WorkflowPort("lines", "array<json>"), new WorkflowPort("sponsor", "json")],
            JsonObjectShapes.MakePins(Outer).ToArray());
        // A malformed object or list field (no shape) still has no pin and is a generic shape problem, not a make code.
        Assert.Null(JsonObjectShapes.MakeWireType(new JsonObjectFieldShape("o", "O", "object", true)));
        Assert.Equal("object.shape", JsonObjectShapes.CheckMakeShape(Shape(new JsonObjectFieldShape("o", "O", "object", true)))!.Value.Code);
    }

    [Fact]
    public void The_depth_limit_is_unchanged_and_each_too_deep_make_shape_is_refused_with_the_existing_named_code()
    {
        // Objects never nest in objects: the nested shape of a make field holds scalars and scalar arrays only.
        var objectInObject = Shape(Nested("o", true, Shape(Nested("p", true, Shape(Scalar("a", "string"))))));
        Assert.Equal("object.shape", JsonObjectShapes.CheckMakeShape(objectInObject)!.Value.Code);
        // A list inside a nested object, an object or list inside an element shape, and a list inside a list.
        Assert.Equal(JsonObjectShapes.ElementsDepthCode, JsonObjectShapes.CheckMakeShape(Shape(Nested("o", true, Shape(List("l", true, Line)))))!.Value.Code);
        Assert.Equal(JsonObjectShapes.ElementsObjectCode, JsonObjectShapes.CheckMakeShape(Shape(List("l", true, Shape(Nested("o", true, Customer)))))!.Value.Code);
        Assert.Equal(JsonObjectShapes.ElementsNestedCode, JsonObjectShapes.CheckMakeShape(Shape(List("l", true, Shape(List("m", true, Line)))))!.Value.Code);
        Assert.Equal(2, JsonObjectShapeLimits.MaximumShapeDepth);
        // The make validator reports the same code at the node and never the obsolete scalar-only ones.
        var graph = NestedGraph(Shape(Scalar("title", "string"), List("l", true, Shape(Nested("o", true, Customer)))));
        Assert.Contains(JsonObjectShapes.ElementsObjectCode, Codes(graph));
        Assert.DoesNotContain("object.make.shape.nested", Codes(graph));
        Assert.DoesNotContain("object.make.shape.elements", Codes(graph));
    }

    // ---- validator matrix ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_nested_make_fed_by_shaped_sources_validates_and_is_a_shape_source_for_gets_and_outputs()
    {
        var graph = NestedGraph();
        Assert.Empty(WorkflowValidator.Validate(graph));
        Assert.Equal(Outer, JsonObjectShapes.SourceShape(graph, "make"));
        Assert.Equal(Customer, JsonObjectShapes.SourceShape(graph, "inner"));
        // The optional nested pin may stay unwired.
        Assert.Empty(Codes(Without(graph)));
        Assert.Empty(WorkflowValidator.Validate(NestedGraph(outputShape: Shape(List("lines", true, Line), Nested("sponsor", false, Customer), Scalar("title", "string"), Nested("customer", true, Customer)))));
        // The unchanged source check reads a nested leaf of a make output by path.
        Assert.Null(JsonObjectShapes.CheckGetSource(JsonObjectShapes.SourceShape(graph, "make"), new("customer", "string") { Path = ["name"] }, "x"));
        Assert.Null(JsonObjectShapes.CheckGetSource(Outer, new("lines", "array<json>") { ItemShape = Line }, "x"));
    }

    [Fact]
    public void A_nested_pin_accepts_a_shaped_input_child_output_and_another_make_and_the_shape_may_differ_in_names_and_order()
    {
        // A make's output wired straight from an Input whose whole shape is the nested shape (entry Input, no get).
        var viaInput = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "via-input", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Shape(Array("tags", "string", false), Scalar("age", "integer", false), new JsonObjectFieldShape("name", "Another name", "string", true)) })
                .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Shape(Nested("customer", true, Customer)) })
                .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" }),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("a", new(new("input", "out"), new("make", "customer"), "data"))
                .Add("b", new(new("make", "out"), new("output", "in"), "data")))
        { ExecutionConnections = Flow };
        Assert.Empty(WorkflowValidator.Validate(viaInput));
    }

    [Fact]
    public void A_missing_required_nested_or_list_pin_is_object_make_pin_missing_draftable_and_never_publishable()
    {
        foreach (var removed in new[] { "f", "d" })
        {
            var graph = Without(NestedGraph(), removed);
            // The orphaned inner source of a removed customer wire is a separate, also draftable, unreachable-node issue.
            var issue = Assert.Single(WorkflowValidator.Validate(graph), candidate => candidate.Code == "object.make.pin.missing");
            Assert.Equal(removed == "f" ? "nodes.make.inputs.customer" : "nodes.make.inputs.lines", issue.Path);
            Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(graph));
            Assert.Contains("\"objectMake\"", WorkflowJson.SerializeDraft(graph), StringComparison.Ordinal);
            Assert.ThrowsAny<ArgumentException>(() => WorkflowJson.Serialize(graph));
            Assert.ThrowsAny<ArgumentException>(() => WorkflowRevision.Create(graph, "test"));
        }
    }

    [Fact]
    public void A_shaped_source_with_a_different_shape_is_refused_with_the_describe_text_and_stays_a_draft_state()
    {
        var wrongType = Shape(Scalar("name", "string"), Scalar("age", "string", false), Array("tags", "string", false));
        var graph = NestedGraph(inner: wrongType);
        var issue = Assert.Single(WorkflowValidator.Validate(graph));
        Assert.Equal("object.shape.incompatible", issue.Code);
        Assert.Equal("nodes.make.inputs.customer", issue.Path);
        Assert.Contains("Field 'age' is string in the source shape but integer in the target shape.", issue.Message, StringComparison.Ordinal);
        Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(graph));
        Assert.ThrowsAny<ArgumentException>(() => WorkflowJson.Serialize(graph));
        // A field the source may omit cannot feed a required one; an extra source field is refused by the closed target; an array element type differs.
        var optionalName = Shape(Scalar("name", "string", false), Scalar("age", "integer", false), Array("tags", "string", false));
        Assert.Contains("optional in the source shape but required", Assert.Single(WorkflowValidator.Validate(NestedGraph(inner: optionalName))).Message, StringComparison.Ordinal);
        var extra = Shape(Scalar("name", "string"), Scalar("age", "integer", false), Array("tags", "string", false), Scalar("zip", "string", false));
        Assert.Contains("'zip' is declared by the source shape but not by the target shape", Assert.Single(WorkflowValidator.Validate(NestedGraph(inner: extra))).Message, StringComparison.Ordinal);
        var arrayOfIntegers = Shape(Scalar("name", "string"), Scalar("age", "integer", false), Array("tags", "integer", false));
        Assert.Contains("an array of integer in the source shape but an array of string", Assert.Single(WorkflowValidator.Validate(NestedGraph(inner: arrayOfIntegers))).Message, StringComparison.Ordinal);
    }

    private static WorkflowDefinition WithUnshapedSource(string kind)
    {
        // An entry Input shaped like the nested field feeds a transform whose output carries no shape guarantee.
        var transform = kind == "merge"
            ? new NodeDefinition(NodeTypes.JsonMerge, "1.0.0")
            : new NodeDefinition(NodeTypes.JsonProject, "1.0.0") { JsonProjection = new([new JsonProjectionField("name", "/name")]) };
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Customer })
            .Add("t", transform)
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Shape(Nested("customer", true, Customer)) })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("b", new(new("t", "out"), new("make", "customer"), "data"))
            .Add("c", new(new("make", "out"), new("output", "in"), "data"));
        data = kind == "merge"
            ? data.Add("a1", new(new("input", "out"), new("t", "left"), "data")).Add("a2", new(new("input", "out"), new("t", "right"), "data"))
            : data.Add("a1", new(new("input", "out"), new("t", "in"), "data"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "unshaped", "input", nodes, data) { ExecutionConnections = Flow };
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("project")]
    public void An_unshaped_json_source_is_refused_with_a_named_code_that_points_to_get_or_a_shaped_input(string kind)
    {
        var graph = WithUnshapedSource(kind);
        var issue = Assert.Single(WorkflowValidator.Validate(graph));
        Assert.Equal("object.make.pin.shape", issue.Code);
        Assert.Equal("nodes.make.inputs.customer", issue.Path);
        Assert.Contains("shaped", issue.Message, StringComparison.Ordinal);
        Assert.Contains("Get", issue.Message, StringComparison.Ordinal);
        Assert.Contains("'customer'", issue.Message, StringComparison.Ordinal);
        Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(graph));
        Assert.ThrowsAny<ArgumentException>(() => WorkflowJson.Serialize(graph));
        // The lenient Output rule is unchanged: the same unshaped source into an unshaped json Output is valid.
        var lenient = graph with { Nodes = graph.Nodes.Remove("make"), Connections = graph.Connections.Remove("b").SetItem("c", new(new("t", "out"), new("output", "in"), "data")) };
        Assert.Empty(WorkflowValidator.Validate(lenient));
    }

    [Fact]
    public void A_list_pin_requires_a_get_that_carries_exactly_the_field_element_shape()
    {
        var differentItems = Shape(Scalar("sku", "string"), Scalar("qty", "integer"));
        var mismatched = NestedGraph() with
        {
            Nodes = NestedGraph().Nodes.SetItem("get-lines", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("lines", "array<json>") { ItemShape = differentItems } })
        };
        // The get itself no longer matches the Input, so only the make pin is asserted here: it names the field and the item shape.
        var issue = Assert.Single(WorkflowValidator.Validate(mismatched), candidate => candidate.Path == "nodes.make.inputs.lines");
        Assert.Equal("object.shape.incompatible", issue.Code);
        Assert.Contains("item shape", issue.Message, StringComparison.Ordinal);
        Assert.Contains("'lines'", issue.Message, StringComparison.Ordinal);
        Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(mismatched));
    }

    [Fact]
    public void A_list_pin_refuses_an_array_json_source_without_an_item_shape_with_the_named_code()
    {
        // json -> to-array carries array<json> but no item shape.
        var graph = NestedGraph();
        var toArray = graph with
        {
            Nodes = graph.Nodes.Remove("get-lines").Add("arr", new(NodeTypes.JsonToArray, "1.0.0")),
            Connections = graph.Connections.Remove("b").SetItem("d", new(new("arr", "out"), new("make", "lines"), "data")).Add("b2", new(new("inner", "out"), new("arr", "in"), "data"))
        };
        var issue = Assert.Single(WorkflowValidator.Validate(toArray), candidate => candidate.Path == "nodes.make.inputs.lines");
        Assert.Equal("object.make.pin.shape", issue.Code);
        Assert.Contains("Get", issue.Message, StringComparison.Ordinal);
        Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(toArray));
        // A get of a scalar array into the list pin is a plain wire-type refusal, as for every pin.
        Assert.Contains("connection.port", Codes(graph with { Connections = graph.Connections.SetItem("d", new(new("c-name", "out"), new("make", "lines"), "data")) }));
    }

    [Fact]
    public void Function_bodies_still_refuse_a_nested_make_with_the_named_code()
    {
        var function = ShapedJsonNestedFieldTests.NestedFunction();
        var body = function with { Nodes = function.Nodes.SetItem("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Outer }) };
        var issues = GraphFunctionJson.Validate(body, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true);
        Assert.Single(issues, candidate => candidate.Code == "function.object.make.unsupported");
    }

    // ---- assembly (TryMake) --------------------------------------------------------------------------------------------

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static Dictionary<string, object?> Values(string customer = """{"name":"Ada","age":36}""", string lines = """[{"sku":"a","qty":2}]""") => new(StringComparer.Ordinal)
    {
        ["title"] = "Order",
        ["customer"] = Json(customer),
        ["lines"] = Json(lines)
    };

    [Fact]
    public void TryMake_writes_nested_and_list_values_in_canonical_form_and_get_by_path_reads_them_back()
    {
        var values = Values("""{"tags":["b","a"],"name":"Ada","age":36}""", """[{"qty":2,"sku":"a","note":"n"},{"sku":"b","qty":1}]""");
        Assert.True(JsonObjectShapes.TryMake(Outer, values, out var canonical, out var error), error);
        Assert.Equal("""{"customer":{"age":36,"name":"Ada","tags":["b","a"]},"lines":[{"note":"n","qty":2,"sku":"a"},{"qty":1,"sku":"b"}],"title":"Order"}""", canonical);
        // Idempotent through the shared canonicalizer, and byte-equal to what a get reads back.
        Assert.True(JsonObjectShapes.TryCanonicalize(Outer, canonical, out var again, out _));
        Assert.Equal(canonical, again);
        Assert.True(JsonObjectShapes.TryReadField(Outer, canonical, "customer", ["name"], out var name, out _));
        Assert.Equal("Ada", name);
        Assert.True(JsonObjectShapes.TryReadField(Outer, canonical, "customer", ["age"], out var age, out _));
        Assert.Equal(36L, age);
        Assert.True(JsonObjectShapes.TryReadField(Outer, canonical, "customer", ["tags"], out var tags, out _));
        Assert.Equal("""["b","a"]""", ((JsonElement)tags!).GetRawText());
        Assert.True(JsonObjectShapes.TryReadField(Outer, canonical, "lines", out var lines, out _));
        Assert.Equal("""[{"note":"n","qty":2,"sku":"a"},{"qty":1,"sku":"b"}]""", ((JsonElement)lines!).GetRawText());
    }

    [Fact]
    public void An_absent_optional_nested_field_is_omitted_and_null_or_wrong_kinds_are_refused()
    {
        Assert.True(JsonObjectShapes.TryMake(Outer, Values(), out var canonical, out var error), error);
        Assert.DoesNotContain("sponsor", canonical, StringComparison.Ordinal);
        Assert.False(JsonObjectShapes.TryReadField(Outer, canonical, "sponsor", ["name"], out _, out var absent));
        Assert.Contains("absent", absent, StringComparison.Ordinal);
        // Null: a JSON null element and a CLR null are both refused, for an optional nested field too.
        var withNull = Values();
        withNull["sponsor"] = Json("null");
        Assert.False(JsonObjectShapes.TryMake(Outer, withNull, out _, out var nullError));
        Assert.Contains("sponsor", nullError, StringComparison.Ordinal);
        withNull["sponsor"] = null;
        Assert.False(JsonObjectShapes.TryMake(Outer, withNull, out _, out var clrNull));
        Assert.Contains("never writes null", clrNull, StringComparison.Ordinal);
        // An array into an object pin, an object into a list pin, a scalar into either.
        Assert.False(JsonObjectShapes.TryMake(Outer, Values(customer: "[]"), out _, out var arrayError));
        Assert.Contains("'customer'", arrayError, StringComparison.Ordinal);
        Assert.False(JsonObjectShapes.TryMake(Outer, Values(lines: """{"sku":"a"}"""), out _, out _));
        var scalar = Values();
        scalar["customer"] = "Ada";
        Assert.False(JsonObjectShapes.TryMake(Outer, scalar, out _, out _));
        // A missing required nested field has no value.
        var missing = Values();
        missing.Remove("customer");
        Assert.False(JsonObjectShapes.TryMake(Outer, missing, out _, out var missingError));
        Assert.Contains("'customer'", missingError, StringComparison.Ordinal);
    }

    [Fact]
    public void A_nested_value_that_does_not_conform_to_its_shape_is_refused_by_canonicalization_with_a_located_message()
    {
        Assert.False(JsonObjectShapes.TryMake(Outer, Values(customer: """{"age":3}"""), out _, out var requiredInner));
        Assert.Contains("Required field 'customer.name' is missing", requiredInner, StringComparison.Ordinal);
        Assert.False(JsonObjectShapes.TryMake(Outer, Values(customer: """{"name":"A","zip":"1"}"""), out _, out var closed));
        Assert.Contains("'customer.zip' is not declared", closed, StringComparison.Ordinal);
        Assert.False(JsonObjectShapes.TryMake(Outer, Values(customer: """{"name":"A","name":"B"}"""), out _, out var duplicate));
        Assert.Contains("appears more than once", duplicate, StringComparison.Ordinal);
        Assert.False(JsonObjectShapes.TryMake(Outer, Values(customer: """{"name":null}"""), out _, out _));
        Assert.False(JsonObjectShapes.TryMake(Outer, Values(lines: """[{"sku":"a"}]"""), out _, out var itemInner));
        Assert.Contains("lines[0].qty", itemInner, StringComparison.Ordinal);
        Assert.False(JsonObjectShapes.TryMake(Outer, Values(lines: """[1]"""), out _, out var itemKind));
        Assert.Contains("item 0 must be an object", itemKind, StringComparison.Ordinal);
        Assert.False(JsonObjectShapes.TryMake(Outer, Values(lines: """[null]"""), out _, out _));
    }

    [Fact]
    public void The_sixteen_kib_cap_applies_to_the_canonical_text_with_nested_values()
    {
        var shape = Shape(Nested("a", true, Shape(Scalar("s", "string"))), Nested("b", true, Shape(Scalar("s", "string"))));
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["a"] = Json("{\"s\":\"" + new string('x', 9_000) + "\"}"),
            ["b"] = Json("{\"s\":\"" + new string('y', 9_000) + "\"}")
        };
        Assert.False(JsonObjectShapes.TryMake(shape, values, out _, out var error));
        Assert.Contains("16384", error, StringComparison.Ordinal);
        values["b"] = Json("{\"s\":\"y\"}");
        Assert.True(JsonObjectShapes.TryMake(shape, values, out _, out _));
    }

    // ---- reader rows and older builds ------------------------------------------------------------------------------------

    [Fact]
    public void The_reader_registry_has_only_the_known_rows_and_the_nested_make_uses_only_existing_members()
    {
        Assert.Equal(["shaped-json-output", "shaped-json-function-ports", "shaped-json-array-fields", "shaped-json-nested-fields", "shaped-json-array-of-objects", "for-each", "for-each-body-sequence", "object-make-node", "object-make-shape", "latent-wait"],
            ReaderFeatureRegistry.Default.Features.Select(feature => feature.Id).ToArray());
        var text = WorkflowJson.Serialize(NestedGraph());
        var make = System.Text.Json.Nodes.JsonNode.Parse(text)!["nodes"]!["make"]!.AsObject();
        Assert.Equal(new[] { "type", "typeVersion", "objectMake" }, make.Select(pair => pair.Key).ToArray());
        var required = WorkflowRequiredFeatures.Of(NestedGraph());
        Assert.Contains("object-make-node", required);
        Assert.Contains("object-make-shape", required);
        Assert.Contains("shaped-json-nested-fields", required);
        Assert.Contains("shaped-json-array-of-objects", required);
        // The scalar-only make golden is untouched.
        Assert.Equal(ShapedJsonObjectMakeTests.GoldenMakeWorkflowHash, WorkflowJson.ComputeHash(ShapedJsonObjectMakeTests.MakeGraph()));
    }

    /// <summary>
    /// Pre-change rules, simulated: this is the exact refusal predicate of <c>JsonObjectShapes.CheckMakeShape</c> as it stood before the
    /// nested-pin slice (a copy, not a call into the current build). A build that has make but not nested pins runs this check in its validator
    /// and reports the returned code at <c>nodes.{id}.objectMake</c>; both codes are in its draftable list, so the content can be saved as a draft
    /// but not strictly serialized, revisioned, published or run.
    /// </summary>
    internal static string? PreChangeMakeRefusal(JsonObjectShape? shape)
    {
        if (shape is null || shape.Fields.IsDefault) return "object.make.configuration";
        foreach (var field in shape.Fields)
        {
            if (field.ElementShape is not null) return "object.make.shape.elements";
            if (field.Type == "object" || field.Shape is not null) return "object.make.shape.nested";
        }
        return JsonObjectShapes.ValidateIssue(shape)?.Code;
    }

    [Fact]
    public void A_build_that_refuses_nested_make_content_fails_closed_on_the_new_content_and_still_accepts_the_scalar_make()
    {
        var nestedGraph = NestedGraph();
        Assert.Equal("object.make.shape.nested", PreChangeMakeRefusal(Shape(Scalar("a", "string"), Nested("o", true, Customer))));
        Assert.Equal("object.make.shape.elements", PreChangeMakeRefusal(Shape(Scalar("a", "string"), List("l", true, Line))));
        // Both inner makes and the outer make of the real workflow: the outer is refused (nested comes first in declaration order), the inner scalar make passes.
        Assert.Equal("object.make.shape.nested", PreChangeMakeRefusal(nestedGraph.Nodes["make"].ObjectMake));
        Assert.Null(PreChangeMakeRefusal(nestedGraph.Nodes["inner"].ObjectMake));
        Assert.Null(PreChangeMakeRefusal(ShapedJsonObjectMakeTests.MakeGraph().Nodes["make"].ObjectMake));
        // The refusal codes are the ones the current build still names and still treats as draftable.
        Assert.Equal("object.make.shape.nested", JsonObjectShapes.MakeNestedCode);
        Assert.Equal("object.make.shape.elements", JsonObjectShapes.MakeElementsCode);
        // The serialized content carries no member the older make build does not know, so the older refusal is the first line of defence.
        var text = System.Text.Json.Nodes.JsonNode.Parse(WorkflowJson.Serialize(nestedGraph))!.ToJsonString();
        Assert.Contains("\"shape\":{\"fields\"", text, StringComparison.Ordinal);
        Assert.Contains("\"elementShape\":{\"fields\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_nested_make_workflow_round_trips_with_a_pinned_golden_hash_and_the_older_goldens_stand()
    {
        var graph = NestedGraph();
        var text = WorkflowJson.Serialize(graph);
        var restored = WorkflowJson.Deserialize(text);
        Assert.Equal(text, WorkflowJson.Serialize(restored));
        Assert.Equal(Outer, restored.Nodes["make"].ObjectMake);
        Assert.Equal(WorkflowJson.ComputeHash(graph), WorkflowJson.ComputeHash(restored));
        Assert.Equal(GoldenNestedMakeHash, WorkflowJson.ComputeHash(graph));
        // Independent of ComputeHash: the content hash is the SHA-256 of the strict serialized text.
        Assert.Equal(GoldenNestedMakeHash, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))));
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(graph, WorkflowLayout.Create(graph)));
        Assert.Equal(GoldenNestedMakeHash, WorkflowJson.ComputeHash(package.Definition));
        Assert.Equal("4f11e0c6254d6d38f388f02338995b738a860aee9bb39f1dfaf754b2671433a1", WorkflowJson.ComputeHash(ShapedJsonObjectMakeTests.MakeGraph()));
    }

    internal const string GoldenNestedMakeHash = "3f214d754e366560581b8521224fc15db3ffa5ef31f1f907fee931cbc76428ca";
}
