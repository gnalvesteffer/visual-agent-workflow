using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082 shaped json boundary extension: an optional closed-object <c>outputShape</c> on a schema 2.0 json Output,
/// shape-to-shape compatibility along direct wires and across a pinned WorkflowCall, and canonical value spelling.
/// </summary>
public sealed class ShapedJsonBoundaryTests
{
    private static JsonObjectFieldShape Field(string id, string type, bool required = true, string? name = null) =>
        new(id, name ?? $"Display {id}", type, required);

    private static JsonObjectShape Shape(params JsonObjectFieldShape[] fields) => new([.. fields]);

    private static readonly JsonObjectShape Order = Shape(Field("customer-id", "string"), Field("quantity", "integer"), Field("note", "string", false));

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
        .Add("x", new(new("input", "then"), new("output", "execute"), "execution"));

    /// <summary>Input (json, optional shape) wired straight to an Output (json, optional shape).</summary>
    private static WorkflowDefinition PassThrough(JsonObjectShape? input, JsonObjectShape? output, string id = "pass", string schema = WorkflowSchemaVersions.UnifiedWorkflowGraph,
        string? outputType = "json")
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = input })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = outputType, OutputShape = output });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("v", new(new("input", "out"), new("output", "in"), "data"));
        return new(schema, id, "input", nodes, data) { ExecutionConnections = Flow };
    }

    /// <summary>Parent: Input -> pinned child -> (Output | ObjectGet -> Output).</summary>
    private static WorkflowDefinition Parent(WorkflowDefinition child, JsonObjectShape? parentInput, string? readField = null, string readType = "integer")
    {
        var pinned = WorkflowRevision.Create(child, "t");
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = parentInput })
            .Add("call", new(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(child.WorkflowId, pinned.RevisionId, 1, pinned.ContentHash, child) });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("in-call", new(new("input", "out"), new("call", "in"), "data"));
        if (readField is null)
        {
            nodes = nodes.Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" });
            data = data.Add("call-out", new(new("call", "out"), new("output", "in"), "data"));
        }
        else
        {
            nodes = nodes.Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(readField, readType) })
                .Add("text", new(NodeTypes.IntegerToString, "1.0.0"))
                .Add("output", new(NodeTypes.Output, "1.0.0"));
            data = data.Add("call-get", new(new("call", "out"), new("get", "in"), "data"))
                .Add("get-text", new(new("get", "out"), new("text", "in"), "data"))
                .Add("text-out", new(new("text", "out"), new("output", "in"), "data"));
        }
        var execution = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "then"), new("call", "execute"), "execution"))
            .Add("b", new(new("call", "out"), new("output", "execute"), "execution"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "parent", "input", nodes, data) { ExecutionConnections = execution };
    }

    private static string[] Codes(WorkflowDefinition definition) => [.. WorkflowValidator.Validate(definition).Select(issue => issue.Code)];

    // ---- Output carrier -------------------------------------------------------------------------------------------

    [Fact]
    public void A_shaped_input_wired_to_a_shaped_output_with_the_same_field_ids_and_types_validates()
    {
        var renamed = Shape([.. Order.Fields.Select(field => field with { Name = "Other " + field.Id })]);
        Assert.Empty(WorkflowValidator.Validate(PassThrough(Order, Order)));
        Assert.Empty(WorkflowValidator.Validate(PassThrough(Order, renamed)));
    }

    [Fact]
    public void An_output_shape_requires_a_schema_2_json_output_and_a_well_formed_shape()
    {
        Assert.Contains("object.shape.unexpected", Codes(PassThrough(Order, Order, outputType: null)));
        Assert.Contains("object.shape.unexpected", Codes(PassThrough(Order, Order, outputType: "string")));
        Assert.Contains("object.shape.unexpected", Codes(PassThrough(Order, Order, schema: "1.13")));
        Assert.Contains("object.shape", Codes(PassThrough(Order, Shape(Field("a", "object")))));
        Assert.Contains("object.shape", Codes(PassThrough(null, Shape(Field("a", "string"), Field("a", "string")))));
    }

    [Theory]
    [InlineData("type")]
    [InlineData("extra-in-source")]
    [InlineData("missing-in-source")]
    [InlineData("optional-to-required")]
    public void Incompatible_shapes_on_a_direct_wire_are_a_draftable_but_unpublishable_error(string mismatch)
    {
        var source = Order;
        var target = mismatch switch
        {
            "type" => Shape(Field("customer-id", "string"), Field("quantity", "number"), Field("note", "string", false)),
            "extra-in-source" => Shape(Field("customer-id", "string"), Field("quantity", "integer")),
            "missing-in-source" => Shape(Field("customer-id", "string"), Field("quantity", "integer"), Field("note", "string", false), Field("extra", "string")),
            _ => Shape(Field("customer-id", "string"), Field("quantity", "integer"), Field("note", "string", true))
        };
        var graph = PassThrough(source, target);
        Assert.Contains("object.shape.incompatible", Codes(graph));
        Assert.Throws<ArgumentException>(() => WorkflowRevision.Create(graph, "t"));
        Assert.True(WorkflowJson.HasOnlyDraftableIssues(graph));
    }

    [Fact]
    public void A_required_source_field_may_feed_an_optional_target_field_but_not_the_reverse()
    {
        var optionalTarget = Shape(Field("customer-id", "string"), Field("quantity", "integer", false), Field("note", "string", false));
        Assert.Empty(WorkflowValidator.Validate(PassThrough(Order, optionalTarget)));
        Assert.Contains("object.shape.incompatible", Codes(PassThrough(optionalTarget, Order)));
    }

    [Fact]
    public void An_unshaped_json_source_into_a_shaped_output_is_allowed_because_the_output_checks_the_value_at_run_time()
    {
        Assert.Empty(WorkflowValidator.Validate(PassThrough(null, Order)));
    }

    [Fact]
    public void A_shaped_source_into_a_plain_json_output_widens_to_json_without_a_check()
    {
        Assert.Empty(WorkflowValidator.Validate(PassThrough(Order, null)));
    }

    [Fact]
    public void Compatibility_is_exact_on_field_ids_and_types_and_ignores_display_names()
    {
        Assert.Null(JsonObjectShapes.CheckCompatible(Order, Shape([.. Order.Fields.Reverse().Select(field => field with { Name = "x" })])));
        Assert.NotNull(JsonObjectShapes.CheckCompatible(Order, Shape(Field("customer-id", "string"))));
        Assert.NotNull(JsonObjectShapes.CheckCompatible(Order, Shape(Field("customer-id", "integer"), Field("quantity", "integer"), Field("note", "string", false))));
    }

    // ---- Workflow-call boundary ----------------------------------------------------------------------------------

    [Fact]
    public void A_child_output_shape_gives_the_call_out_pin_a_typed_field_reader_in_the_parent()
    {
        var child = PassThrough(Order, Order, "child");
        var parent = Parent(child, Order, "quantity");
        Assert.Empty(WorkflowValidator.Validate(parent));
        Assert.Equal(Order, JsonObjectShapes.SourceShape(parent, "call"));
        Assert.Equal(Order, JsonObjectShapes.SourceShape(parent, "input"));
        Assert.Equal(["customer-id", "quantity", "note"], [.. GraphEditing.ObjectGetFieldChoices(parent, "get").Select(field => field.Id)]);
    }

    [Theory]
    [InlineData("missing", "integer")]
    [InlineData("quantity", "string")]
    public void A_parent_object_get_over_a_call_must_name_a_declared_field_with_the_declared_type(string field, string type)
    {
        var parent = Parent(PassThrough(Order, Order, "child"), Order, field, type);
        Assert.Contains("object.get.source", Codes(parent));
    }

    [Fact]
    public void Object_get_over_a_call_whose_child_output_is_unshaped_is_rejected()
    {
        Assert.Contains("object.get.source", Codes(Parent(PassThrough(Order, null, "child"), Order, "quantity")));
    }

    /// <summary>A hand-edited import: the pinned child is replaced after pinning (the contract check then reports a hash mismatch).</summary>
    private static WorkflowDefinition Tamper(WorkflowDefinition parent, Func<WorkflowDefinition, WorkflowDefinition> edit)
    {
        var call = parent.Nodes["call"];
        return parent with { Nodes = parent.Nodes.SetItem("call", call with { WorkflowCall = call.WorkflowCall! with { Definition = edit(call.WorkflowCall.Definition!) } }) };
    }

    [Fact]
    public void A_pinned_child_with_two_outputs_is_not_a_shape_source_and_does_not_crash_the_validator()
    {
        var parent = Tamper(Parent(PassThrough(Order, Order, "child"), Order, "quantity"),
            child => child with { Nodes = child.Nodes.Add("output2", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = Order }) });
        Assert.Null(JsonObjectShapes.SourceShape(parent, "call"));
        var codes = Codes(parent);
        Assert.Contains("workflowCall.configuration", codes);
        Assert.Contains("object.get.source", codes);
    }

    [Fact]
    public void A_pinned_child_whose_string_output_carries_an_output_shape_is_not_a_shape_source()
    {
        var parent = Tamper(Parent(PassThrough(Order, Order, "child"), Order, "quantity"),
            child => child with { Nodes = child.Nodes.SetItem("output", child.Nodes["output"] with { OutputDataType = "string" }) });
        Assert.Null(JsonObjectShapes.SourceShape(parent, "call"));
        Assert.Contains("object.get.source", Codes(parent));
    }

    [Fact]
    public void A_shaped_parent_value_into_a_shaped_child_input_must_be_compatible()
    {
        var child = PassThrough(Order, Order, "child");
        Assert.Empty(WorkflowValidator.Validate(Parent(child, Order)));
        var other = Shape(Field("customer-id", "string"), Field("quantity", "number"), Field("note", "string", false));
        Assert.Contains("object.shape.incompatible", Codes(Parent(child, other)));
    }

    [Fact]
    public void An_unshaped_parent_value_into_a_shaped_child_input_stays_valid_and_is_checked_by_the_child_at_run_time()
    {
        Assert.Empty(WorkflowValidator.Validate(Parent(PassThrough(Order, Order, "child"), null)));
    }

    [Fact]
    public void Editing_a_pinned_childs_output_shape_breaks_the_pin_hash_instead_of_changing_the_parent_silently()
    {
        var child = PassThrough(Order, Order, "child");
        var parent = Parent(child, Order, "quantity");
        var tampered = child with { Nodes = child.Nodes.SetItem("output", child.Nodes["output"] with { OutputShape = Shape(Field("quantity", "integer")) }) };
        var call = parent.Nodes["call"];
        parent = parent with { Nodes = parent.Nodes.SetItem("call", call with { WorkflowCall = call.WorkflowCall! with { Definition = tampered } }) };
        Assert.Contains("workflowCall.configuration", Codes(parent));
    }

    // ---- Serialization and hash ------------------------------------------------------------------------------------

    [Fact]
    public void Output_shape_round_trips_changes_the_hash_and_is_omitted_when_absent()
    {
        var shaped = PassThrough(Order, Order);
        var plain = PassThrough(Order, null);
        var text = WorkflowJson.Serialize(shaped);
        Assert.Contains("\"outputShape\"", text);
        Assert.DoesNotContain("outputShape", WorkflowJson.Serialize(plain));
        Assert.Equal(text, WorkflowJson.Serialize(WorkflowJson.Deserialize(text)));
        Assert.Equal(WorkflowJson.ComputeHash(shaped), WorkflowJson.ComputeHash(WorkflowJson.Deserialize(text)));
        Assert.NotEqual(WorkflowJson.ComputeHash(shaped), WorkflowJson.ComputeHash(plain));
        // A display-name rename is a content change (names are part of the definition) but never a wiring change.
        var renamed = PassThrough(Order, Shape([.. Order.Fields.Select(field => field with { Name = "Renamed" })]));
        Assert.NotEqual(WorkflowJson.ComputeHash(shaped), WorkflowJson.ComputeHash(renamed));
    }

    [Theory]
    [InlineData("{\"id\":\"a\",\"name\":\"A\",\"type\":\"string\",\"required\":true,\"future\":1}")]
    [InlineData("{\"id\":\"a\",\"name\":\"A\",\"type\":\"record<x@1>\",\"required\":true}")]
    [InlineData("{\"id\":\"a\",\"name\":\"A\",\"type\":\"string\"}")]
    public void An_output_shape_the_reader_does_not_understand_is_rejected_on_read_never_downgraded(string field)
    {
        var json = """{"schemaVersion":"2.0","workflowId":"p","entryNodeId":"input","nodes":{"input":{"type":"core.input","typeVersion":"1.0.0"},"output":{"type":"core.output","typeVersion":"1.0.0","outputDataType":"json","outputShape":{"fields":[@FIELD@]}}},"connections":{"v":{"source":{"nodeId":"input","portId":"out"},"target":{"nodeId":"output","portId":"in"},"kind":"data"}},"executionConnections":{"f":{"source":{"nodeId":"input","portId":"then"},"target":{"nodeId":"output","portId":"execute"},"kind":"execution"}}}""".Replace("@FIELD@", field, StringComparison.Ordinal);
        Assert.ThrowsAny<Exception>(() => WorkflowJson.Deserialize(json));
        Assert.ThrowsAny<Exception>(() => WorkflowJson.DeserializeDraft(json));
    }

    // ---- Canonical value spelling ----------------------------------------------------------------------------------

    [Fact]
    public void Canonical_values_sort_keys_by_field_id_and_use_the_shared_encoder_spelling()
    {
        var shape = Shape(Field("b-id", "string"), Field("a-count", "integer"), Field("price", "number"), Field("ok", "boolean"), Field("zero", "number", false));
        const string value = "{ \"ok\" : true, \"price\": 2.50, \"b-id\": \"café <x>\", \"a-count\": 3, \"zero\": -0.0 }";
        Assert.True(JsonObjectShapes.TryCanonicalize(shape, value, out var canonical, out var error), error);
        Assert.Equal("{\"a-count\":3,\"b-id\":\"caf\\u00E9 \\u003Cx\\u003E\",\"ok\":true,\"price\":2.5,\"zero\":0}", canonical);
        // Idempotent and independent of the key order and whitespace the caller used.
        Assert.True(JsonObjectShapes.TryCanonicalize(shape, canonical, out var again, out _));
        Assert.Equal(canonical, again);
    }

    [Fact]
    public void Canonicalization_rejects_what_validation_rejects_and_enforces_the_16_KiB_cap_after_escaping()
    {
        var shape = Shape(Field("a", "string"));
        Assert.False(JsonObjectShapes.TryCanonicalize(shape, "{\"a\":1}", out _, out var typeError));
        Assert.Equal("Field 'a' must be a string value.", typeError);
        Assert.False(JsonObjectShapes.TryCanonicalize(shape, "{\"b\":\"x\"}", out _, out _));
        // 6,000 non-ASCII characters fit as input (about 6,000 characters) but escape to 36,000, so the canonical text is rejected.
        var wide = "{\"a\":\"" + new string('é', 6000) + "\"}";
        Assert.Null(JsonObjectShapes.ValidateValue(shape, wide));
        Assert.False(JsonObjectShapes.TryCanonicalize(shape, wide, out _, out var capError));
        Assert.Contains("16384", capError);
    }

    // ---- Editing -------------------------------------------------------------------------------------------------------

    [Fact]
    public void Copying_the_source_shape_to_an_output_makes_it_compatible_and_removing_it_clears_it()
    {
        var graph = PassThrough(Order, null);
        var copied = GraphEditing.SetOutputShapeFromSource(graph, "output");
        Assert.Equal(Order, copied.Nodes["output"].OutputShape);
        Assert.Empty(WorkflowValidator.Validate(copied));
        Assert.Null(GraphEditing.RemoveOutputShape(copied, "output").Nodes["output"].OutputShape);
        Assert.Throws<ArgumentException>(() => GraphEditing.SetOutputShapeFromSource(PassThrough(null, null), "output"));
    }

    [Fact]
    public void An_output_shape_never_outlives_its_json_type()
    {
        var shaped = PassThrough(Order, Order);
        var text = GraphEditing.SetBoundaryType(shaped, "output", "string");
        Assert.Null(text.Nodes["output"].OutputShape);
        var json = GraphEditing.SetBoundaryType(shaped, "output", "json");
        Assert.Equal(Order, json.Nodes["output"].OutputShape);
    }
}
