using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082, 2026-12-03 ruling "Typed core.object.make reopened", gates (1) and (2): the Core contract (node type, init-only member,
/// dynamic pins keyed by field id, golden bytes) and the validator and <c>SourceShape</c> (missing required pin is a draftable never-publishable
/// named code, extra and mistyped pins are refused, a make output is a shape source so wires into shaped Outputs, child Inputs and gets are
/// checked at design time, function bodies refuse make with a named code).
/// </summary>
public sealed class ShapedJsonObjectMakeTests
{
    internal static JsonObjectFieldShape Scalar(string id, string type, bool required = true) => ShapedJsonArrayFieldTests.Scalar(id, type, required);
    internal static JsonObjectFieldShape Array(string id, string element, bool required = true) => ShapedJsonArrayFieldTests.Array(id, element, required);
    internal static JsonObjectShape Shape(params JsonObjectFieldShape[] fields) => ShapedJsonArrayFieldTests.Shape(fields);

    /// <summary>name and qty are required; note and tags are optional.</summary>
    internal static readonly JsonObjectShape Person = Shape(
        Scalar("name", "string"), Scalar("qty", "integer"), Scalar("note", "string", false), Array("tags", "string", false));

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
        .Add("x", new(new("input", "then"), new("output", "execute"), "execution"));

    private static NodeDefinition SourceFor(JsonObjectFieldShape field) => field.Type switch
    {
        "string" => new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("v") },
        "integer" => new(NodeTypes.IntegerConstant, "1.0.0") { IntegerConstant = new(3) },
        "number" => new(NodeTypes.NumberConstant, "1.0.0") { NumberConstant = new(1.5) },
        "boolean" => new(NodeTypes.BooleanConstant, "1.0.0") { BooleanConstant = new(true) },
        _ => new(NodeTypes.ArrayLiteral, "1.0.0")
        {
            ArrayLiteral = new(field.Element!, field.Element switch { "string" => "[\"a\",\"b\"]", "integer" => "[1,2]", "number" => "[1.5]", _ => "[true]" })
        }
    };

    /// <summary>Constants (one per wired pin) → make → json Output (optionally shaped). <paramref name="skip"/> leaves those pins unwired.</summary>
    internal static WorkflowDefinition MakeGraph(JsonObjectShape? shape = null, IEnumerable<string>? skip = null, JsonObjectShape? outputShape = null)
    {
        shape ??= Person;
        var skipped = skip?.ToHashSet(StringComparer.Ordinal) ?? [];
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = shape })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = outputShape });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("out", new(new("make", "out"), new("output", "in"), "data"));
        foreach (var field in shape.Fields.Where(field => !skipped.Contains(field.Id) && (field.Type is "string" or "integer" or "number" or "boolean" || field.Element is not null)))
        {
            nodes = nodes.SetItem("src-" + field.Id, SourceFor(field));
            data = data.SetItem("w-" + field.Id, new(new("src-" + field.Id, "out"), new("make", field.Id), "data"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "make-run", "input", nodes, data) { ExecutionConnections = Flow };
    }

    private static string[] Codes(WorkflowDefinition definition) => [.. WorkflowValidator.Validate(definition).Select(issue => issue.Code)];
    private static string Wire(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    // ---- gate 1: contract ------------------------------------------------------------------------------------------

    [Fact]
    public void The_node_type_is_a_pure_dynamic_pin_data_node_with_its_own_pin_identity_kind()
    {
        Assert.Equal("core.object.make", NodeTypes.ObjectMake);
        Assert.True(WorkflowNodeContractCatalog.TryGet(NodeTypes.ObjectMake, out var contract));
        Assert.True(contract.IsPure);
        Assert.True(contract.HasDynamicPins);
        Assert.False(contract.HasExecutionPins);
        Assert.Equal(WorkflowNodeActivationKind.DataEvaluation, contract.Activation);
        Assert.Equal(WorkflowDynamicPinIdentityKind.ObjectShapeFieldId, contract.DynamicPinIdentity);
        Assert.Equal(WorkflowNodeEffectFlags.None, contract.Effects);
        Assert.Empty(WorkflowNodeContractConformance.ValidateCatalog());
    }

    [Fact]
    public void The_member_is_init_only_declared_last_and_omitted_when_null_so_existing_bytes_are_unchanged()
    {
        Assert.DoesNotContain("objectMake", Wire(new NodeDefinition(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("v") }), StringComparison.Ordinal);
        Assert.DoesNotContain("objectMake", WorkflowJson.Serialize(ShapedJsonArrayOfObjectsTests.ListGraph()), StringComparison.Ordinal);
        var text = Wire(new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { Wait = new(1000), ObjectMake = Shape(Scalar("a", "string")) });
        Assert.True(text.IndexOf("\"wait\"", StringComparison.Ordinal) < text.IndexOf("\"objectMake\"", StringComparison.Ordinal), text);
        Assert.EndsWith("\"objectMake\":{\"fields\":[{\"id\":\"a\",\"name\":\"Display a\",\"type\":\"string\",\"required\":true}]}}", text);
        Assert.Contains(typeof(System.Runtime.CompilerServices.IsExternalInit),
            typeof(NodeDefinition).GetProperty(nameof(NodeDefinition.ObjectMake))!.SetMethod!.ReturnParameter.GetRequiredCustomModifiers());
    }

    [Fact]
    public void A_make_workflow_round_trips_with_structurally_equal_shapes_and_a_pinned_golden_hash()
    {
        var graph = MakeGraph();
        Assert.Empty(WorkflowValidator.Validate(graph));
        var text = WorkflowJson.Serialize(graph);
        Assert.Contains("\"objectMake\":{\"fields\":[", System.Text.Json.Nodes.JsonNode.Parse(text)!.ToJsonString(), StringComparison.Ordinal);
        var restored = WorkflowJson.Deserialize(text);
        Assert.Equal(text, WorkflowJson.Serialize(restored));
        Assert.Equal(graph.Nodes["make"].ObjectMake, restored.Nodes["make"].ObjectMake);
        Assert.Equal(WorkflowJson.ComputeHash(graph), WorkflowJson.ComputeHash(restored));
        Assert.Equal(GoldenMakeWorkflowHash, WorkflowJson.ComputeHash(graph));
    }

    internal const string GoldenMakeWorkflowHash = "4f11e0c6254d6d38f388f02338995b738a860aee9bb39f1dfaf754b2671433a1";

    [Fact]
    public void Existing_golden_hashes_are_unchanged_by_the_new_member()
    {
        Assert.Equal(ShapedJsonArrayOfObjectsTests.GoldenListWorkflowHash, WorkflowJson.ComputeHash(ShapedJsonArrayOfObjectsTests.ListGraph()));
        Assert.Equal(ShapedJsonNestedFieldTests.GoldenNestedFunctionHash, GraphFunctionJson.ComputeHash(ShapedJsonNestedFieldTests.NestedFunction()));
    }

    [Fact]
    public void Pins_are_keyed_by_field_id_with_the_field_wire_type_and_one_json_out_pin()
    {
        var node = MakeGraph().Nodes["make"];
        Assert.Equal(
            [new WorkflowPort("name", "string"), new WorkflowPort("qty", "integer"), new WorkflowPort("note", "string"), new WorkflowPort("tags", "array<string>")],
            WorkflowPorts.ExplicitDataInputs(node).ToArray());
        Assert.Equal([new WorkflowPort("out", "json")], WorkflowPorts.ExplicitDataOutputs(node).ToArray());
        Assert.Empty(WorkflowPorts.ExplicitExecutionInputs(node));
        var descriptor = WorkflowPorts.Explicit(node);
        // A pin is shown by the field display name; every pin takes at most one wire, and requiredness is the make validator's named code.
        Assert.Equal("Display qty", descriptor.Single(port => port.Id == "qty").DisplayName);
        Assert.All(descriptor.Where(port => port.Direction == WorkflowPortDirection.Input), port => Assert.Equal(WorkflowPortCardinality.AtMostOne, port.Cardinality));
        Assert.Equal(WorkflowPortKind.Data, descriptor.Single(port => port.Id == "out").Kind);
    }

    [Fact]
    public void Nested_and_list_fields_have_pins_and_a_reconfigured_shape_changes_the_pin_set()
    {
        var nested = new NodeDefinition(NodeTypes.ObjectMake, "1.0.0")
        {
            ObjectMake = Shape(Scalar("a", "string"), new JsonObjectFieldShape("o", "O", "object", true) { Shape = Shape(Scalar("b", "string")) },
                new JsonObjectFieldShape("l", "L", "array", true) { ElementShape = Shape(Scalar("c", "string")) })
        };
        Assert.Equal([new WorkflowPort("a", "string"), new WorkflowPort("o", "json"), new WorkflowPort("l", "array<json>")], WorkflowPorts.ExplicitDataInputs(nested).ToArray());
        Assert.Empty(WorkflowPorts.ExplicitDataInputs(nested with { ObjectMake = null }));
        Assert.Equal([new WorkflowPort("out", "json")], WorkflowPorts.ExplicitDataOutputs(nested with { ObjectMake = null }).ToArray());
    }

    // ---- gate 2: validator ------------------------------------------------------------------------------------------

    [Fact]
    public void A_complete_make_validates_and_every_wire_type_combination_is_accepted()
    {
        Assert.Empty(WorkflowValidator.Validate(MakeGraph()));
        Assert.Empty(WorkflowValidator.Validate(MakeGraph(Shape(Scalar("a", "number"), Scalar("b", "boolean"), Array("c", "integer"), Array("d", "number"), Array("e", "boolean")))));
        // Optional pins may stay unwired.
        Assert.Empty(WorkflowValidator.Validate(MakeGraph(skip: ["note", "tags"])));
    }

    [Fact]
    public void A_missing_required_pin_is_a_named_issue_that_is_draftable_and_never_publishable()
    {
        var graph = MakeGraph(skip: ["qty"]);
        var issue = Assert.Single(WorkflowValidator.Validate(graph));
        Assert.Equal("object.make.pin.missing", issue.Code);
        Assert.Equal("nodes.make.inputs.qty", issue.Path);
        Assert.Contains("'qty'", issue.Message, StringComparison.Ordinal);
        Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(graph));
        // Draft persistence and editing accept it; strict serialization, loading, revision creation and validation refuse it.
        Assert.Contains("\"objectMake\"", WorkflowJson.SerializeDraft(graph), StringComparison.Ordinal);
        Assert.NotNull(WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(graph)));
        Assert.ThrowsAny<ArgumentException>(() => WorkflowJson.Serialize(graph));
        Assert.ThrowsAny<ArgumentException>(() => WorkflowRevision.Create(graph, "test"));
        Assert.ThrowsAny<ArgumentException>(() => WorkflowValidator.ThrowIfInvalid(graph));
        Assert.ThrowsAny<Exception>(() => WorkflowJson.Deserialize(WorkflowJson.SerializeDraft(graph)));
        // Every required pin missing reports one issue per pin.
        Assert.Equal(["object.make.pin.missing", "object.make.pin.missing"], Codes(MakeGraph(skip: ["name", "qty"])));
    }

    [Fact]
    public void An_extra_pin_and_a_mistyped_pin_are_refused_and_are_not_draft_states()
    {
        var extra = MakeGraph() with { Connections = MakeGraph().Connections.Add("extra", new(new("src-name", "out"), new("make", "nope"), "data")) };
        Assert.Contains("connection.port", Codes(extra));
        Assert.False(WorkflowDraftEditing.HasOnlyDraftableIssues(extra));
        // An integer constant into the string pin, and a string constant into the integer pin.
        var graph = MakeGraph();
        var mistyped = graph with { Connections = graph.Connections.SetItem("w-name", new(new("src-qty", "out"), new("make", "name"), "data")) };
        Assert.Contains("connection.port", Codes(mistyped));
        Assert.False(WorkflowDraftEditing.HasOnlyDraftableIssues(mistyped));
        var arrayMismatch = graph with { Connections = graph.Connections.SetItem("w-tags", new(new("src-name", "out"), new("make", "tags"), "data")) };
        Assert.Contains("connection.port", Codes(arrayMismatch));
    }

    [Fact]
    public void Two_wires_into_one_pin_are_refused()
    {
        var graph = MakeGraph();
        var doubled = graph with { Nodes = graph.Nodes.Add("again", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("w") }),
            Connections = graph.Connections.Add("w-name-2", new(new("again", "out"), new("make", "name"), "data")) };
        Assert.Contains("data.degree", Codes(doubled));
    }

    [Fact]
    public void A_nested_object_field_and_a_list_of_objects_are_make_fields_with_json_and_array_json_pins()
    {
        // Superseded refusal (object.make.shape.nested / .elements): these shapes are well formed make shapes since the nested-pin slice;
        // ShapedJsonObjectMakeNestedTests covers the wires, the matrix and the build that still refuses them.
        var nested = Shape(Scalar("a", "string"), new JsonObjectFieldShape("o", "O", "object", true) { Shape = Shape(Scalar("b", "string")) });
        var elements = Shape(Scalar("a", "string"), new JsonObjectFieldShape("l", "L", "array", true) { ElementShape = Shape(Scalar("c", "string")) });
        Assert.DoesNotContain("object.make.shape.nested", Codes(MakeGraph(nested)));
        Assert.DoesNotContain("object.make.shape.elements", Codes(MakeGraph(elements)));
        Assert.Contains("object.make.pin.missing", Codes(MakeGraph(nested)));
        Assert.Equal(nested, JsonObjectShapes.SourceShape(MakeGraph(nested), "make"));
        Assert.Equal([new WorkflowPort("a", "string"), new WorkflowPort("l", "array<json>")], JsonObjectShapes.MakePins(elements).ToArray());
    }

    [Fact]
    public void A_missing_or_malformed_shape_is_reported_and_stays_a_draft_state()
    {
        var unconfigured = MakeGraph();
        unconfigured = unconfigured with { Nodes = unconfigured.Nodes.SetItem("make", unconfigured.Nodes["make"] with { ObjectMake = null }) };
        Assert.Contains("object.make.configuration", Codes(unconfigured));
        Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(unconfigured with { Connections = unconfigured.Connections.RemoveRange(unconfigured.Connections.Keys.Where(key => key.StartsWith("w-", StringComparison.Ordinal))) }));
        Assert.Contains("object.shape", Codes(MakeGraph(Shape(new JsonObjectFieldShape("a", "A", "array", true)))));
        Assert.Contains("object.shape", Codes(MakeGraph(Shape(Scalar("a", "string"), Scalar("a", "integer")))));
        Assert.Contains("object.shape", Codes(MakeGraph(new JsonObjectShape([]))));
    }

    [Fact]
    public void Only_a_make_node_carries_the_member_and_it_needs_schema_2()
    {
        var graph = MakeGraph();
        var stray = graph with { Nodes = graph.Nodes.SetItem("src-name", graph.Nodes["src-name"] with { ObjectMake = Person }) };
        Assert.Contains("object.make.unexpected", Codes(stray));
        Assert.Contains("object.make.unexpected", Codes(ShapedJsonArrayOfObjectsTests.ListGraph() with
        {
            Nodes = ShapedJsonArrayOfObjectsTests.ListGraph().Nodes.SetItem("done", ShapedJsonArrayOfObjectsTests.ListGraph().Nodes["done"] with { ObjectMake = Person })
        }));
        Assert.Contains("node.schema", Codes(graph with { SchemaVersion = "1.56" }));
    }

    // ---- gate 2: a make output is a shape source -----------------------------------------------------------------------

    [Fact]
    public void A_make_output_is_a_shape_source_in_the_workflow_overload_only()
    {
        var graph = MakeGraph();
        Assert.Equal(Person, JsonObjectShapes.SourceShape(graph, "make"));
        Assert.Equal(Person, JsonObjectShapes.SourceShape(graph, new PortReference("make", "out")));
        Assert.Null(JsonObjectShapes.SourceShape(graph, new PortReference("make", "tags")));
        Assert.Null(JsonObjectShapes.SourceShape(graph, "src-name"));
        // The function overload names function inputs only; a make never reaches it.
        var function = ShapedJsonNestedFieldTests.NestedFunction();
        Assert.Null(JsonObjectShapes.SourceShape(function, new PortReference("make", "out")));
    }

    [Fact]
    public void A_shaped_output_is_checked_against_the_make_shape_at_design_time()
    {
        Assert.Empty(WorkflowValidator.Validate(MakeGraph(outputShape: Person)));
        // Display names and order do not matter, ids and types do.
        Assert.Empty(WorkflowValidator.Validate(MakeGraph(outputShape: Shape(Array("tags", "string", false), Scalar("note", "string", false), Scalar("qty", "integer"), Scalar("name", "string")))));
        var mistyped = Shape(Scalar("name", "string"), Scalar("qty", "string"), Scalar("note", "string", false), Array("tags", "string", false));
        var issue = Assert.Single(WorkflowValidator.Validate(MakeGraph(outputShape: mistyped)));
        Assert.Equal("object.shape.incompatible", issue.Code);
        Assert.Contains("'qty'", issue.Message, StringComparison.Ordinal);
        // An optional make field cannot feed a required Output field, an undeclared one cannot feed a closed Output, and the reverse.
        var optionalToRequired = Shape(Scalar("name", "string"), Scalar("qty", "integer"), Scalar("note", "string"), Array("tags", "string", false));
        Assert.Contains("object.shape.incompatible", Codes(MakeGraph(outputShape: optionalToRequired)));
        Assert.Contains("object.shape.incompatible", Codes(MakeGraph(outputShape: Shape(Scalar("name", "string"), Scalar("qty", "integer")))));
        Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(MakeGraph(outputShape: mistyped)));
        // An unshaped Output accepts any valid json, as for every source.
        Assert.Empty(WorkflowValidator.Validate(MakeGraph()));
    }

    private static WorkflowDefinition ParentCalling(JsonObjectShape childInput, JsonObjectShape? makeShape = null)
    {
        var child = ShapedJsonObjectMakeTests.ChildEcho(childInput);
        var pinned = WorkflowRevision.Create(child, "t");
        var graph = MakeGraph(makeShape);
        var nodes = graph.Nodes.Remove("output")
            .Add("call", new(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(child.WorkflowId, pinned.RevisionId, 1, pinned.ContentHash, child) })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" });
        var data = graph.Connections.Remove("out")
            .Add("make-call", new(new("make", "out"), new("call", "in"), "data"))
            .Add("call-out", new(new("call", "out"), new("output", "in"), "data"));
        return graph with
        {
            Nodes = nodes,
            Connections = data,
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("a", new(new("input", "then"), new("call", "execute"), "execution"))
                .Add("b", new(new("call", "out"), new("output", "execute"), "execution"))
        };
    }

    private static WorkflowDefinition ChildEcho(JsonObjectShape shape)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = shape })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" });
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "child-echo", "input", nodes,
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("v", new(new("input", "out"), new("output", "in"), "data")))
        { ExecutionConnections = Flow };
    }

    [Fact]
    public void A_make_wired_into_a_pinned_child_with_a_shaped_input_is_checked_at_design_time()
    {
        Assert.Empty(WorkflowValidator.Validate(ParentCalling(Person)));
        var mismatch = Shape(Scalar("name", "string"), Scalar("qty", "integer"), Scalar("extra", "string"));
        var issue = Assert.Single(WorkflowValidator.Validate(ParentCalling(mismatch)));
        Assert.Equal("object.shape.incompatible", issue.Code);
        Assert.Equal("nodes.call.workflowCall", issue.Path);
    }

    // ---- gate 2: get over a make output -------------------------------------------------------------------------------

    internal static WorkflowDefinition GetOverMake(string field, string dataType, ImmutableArray<string>? path = null, IEnumerable<string>? skip = null)
    {
        var graph = MakeGraph(skip: skip);
        var nodes = graph.Nodes.Remove("output")
            .Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(field, dataType) { Path = path } })
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var data = graph.Connections.Remove("out")
            .Add("make-get", new(new("make", "out"), new("get", "in"), "data"));
        if (dataType == "string") data = data.Add("get-out", new(new("get", "out"), new("output", "in"), "data"));
        else
        {
            nodes = nodes.Add("text", new(NodeTypes.IntegerToString, "1.0.0"));
            data = data.Add("get-text", new(new("get", "out"), new("text", "in"), "data")).Add("text-out", new(new("text", "out"), new("output", "in"), "data"));
        }
        return graph with { Nodes = nodes, Connections = data };
    }

    [Fact]
    public void A_get_over_a_make_output_resolves_against_the_make_shape_with_the_unchanged_source_check()
    {
        Assert.Empty(WorkflowValidator.Validate(GetOverMake("name", "string")));
        Assert.Empty(WorkflowValidator.Validate(GetOverMake("qty", "integer")));
        var wrongType = Assert.Single(WorkflowValidator.Validate(GetOverMake("qty", "string")), issue => issue.Code == "object.get.source");
        Assert.Equal("nodes.get.objectGet.dataType", wrongType.Path);
        var missing = Assert.Single(WorkflowValidator.Validate(GetOverMake("nope", "string")), issue => issue.Code == "object.get.source");
        Assert.Equal("nodes.get.objectGet.fieldId", missing.Path);
        // The shared check is the one Input sources use.
        Assert.Null(JsonObjectShapes.CheckGetSource(Person, new("name", "string"), "x"));
        Assert.NotNull(JsonObjectShapes.CheckGetSource(Person, new("qty", "string"), "x"));
    }

    // ---- gate 2: function bodies (the 2026-12-05 ruling lifted the blanket refusal; FunctionBodyObjectMakeTests owns the body matrix) ----

    [Fact]
    public void A_function_body_refuses_only_a_nested_or_list_make_with_the_named_code_and_never_the_generic_one()
    {
        var function = ShapedJsonNestedFieldTests.NestedFunction();
        var nested = Shape(Scalar("name", "string"), new JsonObjectFieldShape("customer", "Customer", "object", true) { Shape = Shape(Scalar("age", "integer")) });
        var body = function with { Nodes = function.Nodes.SetItem("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = nested }) };
        var issues = GraphFunctionJson.Validate(body, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true);
        var issue = Assert.Single(issues, candidate => candidate.Code == "function.object.make.unsupported");
        Assert.Equal("graphFunction.definition.nodes.make.objectMake", issue.Path);
        Assert.Contains("scalar", issue.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(issues, candidate => candidate.Code == "function.node.unsupported");
        // A scalar make is no longer refused by that code.
        var scalar = function with { Nodes = function.Nodes.SetItem("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Person }) };
        Assert.DoesNotContain(GraphFunctionJson.Validate(scalar, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true),
            candidate => candidate.Code == "function.object.make.unsupported");
        // The configuration member on any other function node is refused as unexpected configuration.
        var stray = function with { Nodes = function.Nodes.SetItem("input", function.Nodes["input"] with { ObjectMake = Person }) };
        Assert.Contains(GraphFunctionJson.Validate(stray, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true),
            candidate => candidate.Code == "function.configuration");
    }
}
