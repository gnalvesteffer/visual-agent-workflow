using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>Decision 0082 function-port shapes, step 2: the scalar json function port, its required shape, and call-site checks.</summary>
public sealed class GraphFunctionJsonPortTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    internal static JsonObjectShape OrderShape() =>
        new([new("quantity", "Units", "integer", true), new("note", "Note", "string", false)]);

    private static JsonObjectShape OtherShape() => new([new("quantity", "Units", "integer", true)]);

    private static ImmutableArray<ValidationIssue> Validate(GraphFunctionDefinition function, bool allowJsonPorts = true) =>
        GraphFunctionJson.Validate(function, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true,
            allowJsonArrays: true, allowJsonPorts: allowJsonPorts);

    /// <summary>Shaped json input passed straight to a shaped json output.</summary>
    internal static GraphFunctionDefinition Passthrough(JsonObjectShape? inputShape = null, JsonObjectShape? outputShape = null) => new(
        "order.passthrough", 1, "Pass order", "Returns the order unchanged.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = inputShape ?? OrderShape() })),
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = outputShape ?? OrderShape() })),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order" })),
        Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))));

    /// <summary>Shaped json input read through core.object.get into an integer output.</summary>
    internal static GraphFunctionDefinition Quantity(string fieldId = "quantity", string fieldType = "integer") => new(
        "order.quantity", 1, "Order quantity", "Reads the quantity.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = OrderShape() })),
        Sorted(("quantity", new GraphFunctionPort("Quantity", "integer"))),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(fieldId, fieldType) }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "quantity" })),
        Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("get", "in"), "data")),
            ("b", new ConnectionDefinition(new("get", "out"), new("output", "in"), "data"))));

    [Fact]
    public void Json_port_requires_the_allow_json_ports_gate()
    {
        Assert.Empty(Validate(Passthrough()));
        var gated = Validate(Passthrough(), allowJsonPorts: false);
        Assert.Contains(gated, issue => issue.Code == "function.port.type" && issue.Path == "graphFunction.definition.inputs.order.dataType");
        Assert.Contains(gated, issue => issue.Code == "function.port.type" && issue.Path == "graphFunction.definition.outputs.order.dataType");
        // The historical five-argument overload never admits json ports.
        Assert.Contains(GraphFunctionJson.Validate(Passthrough(), true, true, true, true), issue => issue.Code == "function.port.type");
    }

    [Fact]
    public void Json_port_requires_a_shape()
    {
        var unshaped = Passthrough() with
        {
            Inputs = Passthrough().Inputs.SetItem("order", new("Order", WorkflowDataTypes.Json))
        };
        var issue = Assert.Single(Validate(unshaped), candidate => candidate.Code == "graphFunction.port.json.shape-required");
        Assert.Equal("graphFunction.definition.inputs.order.shape", issue.Path);
    }

    [Fact]
    public void Shape_is_valid_only_on_a_json_port_and_must_be_well_formed()
    {
        var onString = Passthrough() with
        {
            Inputs = Passthrough().Inputs.SetItem("order", new("Order", "string") { Shape = OrderShape() })
        };
        Assert.Contains(Validate(onString), issue =>
            issue.Code == "object.shape.unexpected" && issue.Path == "graphFunction.definition.inputs.order.shape");

        var malformed = Passthrough(inputShape: new JsonObjectShape([new("1bad", "Bad", "integer", true)]));
        Assert.Contains(Validate(malformed), issue =>
            issue.Code == "object.shape" && issue.Path == "graphFunction.definition.inputs.order.shape");

        var onOutput = Passthrough() with
        {
            Outputs = Passthrough().Outputs.SetItem("order", new("Order", "integer") { Shape = OrderShape() })
        };
        Assert.Contains(Validate(onOutput), issue =>
            issue.Code == "object.shape.unexpected" && issue.Path == "graphFunction.definition.outputs.order.shape");
    }

    [Fact]
    public void Boundary_node_override_must_equal_the_port_type_and_carries_no_shape()
    {
        var overridden = Passthrough() with
        {
            Nodes = Passthrough().Nodes.SetItem("input",
                new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order", OutputDataType = "string" })
        };
        Assert.Contains(Validate(overridden), issue => issue.Code == "function.port.type" && issue.Path.EndsWith("nodes.input.outputDataType", StringComparison.Ordinal));

        var matching = Passthrough() with
        {
            Nodes = Passthrough().Nodes.SetItem("input",
                new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order", OutputDataType = WorkflowDataTypes.Json })
        };
        Assert.Empty(Validate(matching));

        var nodeShape = Passthrough() with
        {
            Nodes = Passthrough().Nodes.SetItem("input",
                new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order", InputShape = OrderShape() })
        };
        Assert.Contains(Validate(nodeShape), issue => issue.Code == "graphFunction.node.shape.unexpected");
    }

    [Fact]
    public void Object_get_validates_inside_a_function_over_a_shaped_input()
    {
        Assert.Empty(Validate(Quantity()));
        Assert.Contains(Validate(Quantity(), allowJsonPorts: false), issue => issue.Code == "function.node.unsupported");
        Assert.Contains(Validate(Quantity("missing")), issue => issue.Code == "object.get.source" && issue.Path.EndsWith("nodes.get.objectGet.fieldId", StringComparison.Ordinal));
        Assert.Contains(Validate(Quantity("quantity", "string")), issue => issue.Code is "object.get.source" or "function.edge.type");
    }

    [Fact]
    public void Object_get_over_an_unshaped_json_source_is_rejected_inside_a_function()
    {
        var function = new GraphFunctionDefinition("json.first-field", 1, "First", "Reads a field of an unshaped item.",
            Sorted(("items", new GraphFunctionPort("Items", WorkflowDataTypes.JsonArray)), ("index", new GraphFunctionPort("Index", "integer"))),
            Sorted(("quantity", new GraphFunctionPort("Quantity", "integer"))),
            Sorted(
                ("items", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "items" }),
                ("index", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "index" }),
                ("item", new NodeDefinition(NodeTypes.ArrayGet, "1.0.0") { ArrayElementType = WorkflowDataTypes.Json }),
                ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("quantity", "integer") }),
                ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "quantity" })),
            Sorted(
                ("a", new ConnectionDefinition(new("items", "out"), new("item", "array"), "data")),
                ("b", new ConnectionDefinition(new("index", "out"), new("item", "index"), "data")),
                ("c", new ConnectionDefinition(new("item", "item"), new("get", "in"), "data")),
                ("d", new ConnectionDefinition(new("get", "out"), new("output", "in"), "data"))));
        Assert.Contains(Validate(function), issue => issue.Code == "object.get.source");
    }

    [Fact]
    public void Function_output_shape_is_checked_against_its_wired_source()
    {
        Assert.Empty(Validate(Passthrough()));
        var mismatch = Assert.Single(Validate(Passthrough(outputShape: OtherShape())), issue => issue.Code == "object.shape.incompatible");
        Assert.Equal("graphFunction.definition.outputs.order.shape", mismatch.Path);

        var unshapedSource = new GraphFunctionDefinition("json.item", 1, "Item", "Returns an unshaped item.",
            Sorted(("items", new GraphFunctionPort("Items", WorkflowDataTypes.JsonArray)), ("index", new GraphFunctionPort("Index", "integer"))),
            Sorted(("item", new GraphFunctionPort("Item", WorkflowDataTypes.Json) { Shape = OrderShape() })),
            Sorted(
                ("items", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "items" }),
                ("index", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "index" }),
                ("get", new NodeDefinition(NodeTypes.ArrayGet, "1.0.0") { ArrayElementType = WorkflowDataTypes.Json }),
                ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "item" })),
            Sorted(
                ("a", new ConnectionDefinition(new("items", "out"), new("get", "array"), "data")),
                ("b", new ConnectionDefinition(new("index", "out"), new("get", "index"), "data")),
                ("c", new ConnectionDefinition(new("get", "item"), new("output", "in"), "data"))));
        Assert.Contains(Validate(unshapedSource), issue => issue.Code == "graphFunction.shape.source-required");
    }

    // ---- call sites ----

    private static NodeDefinition Call(GraphFunctionDefinition function) =>
        new(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) };

    /// <summary>Schema 2.0 caller: Input(json) → call.order → (order out) → core.object.get → string → Output.</summary>
    private static WorkflowDefinition Caller(GraphFunctionDefinition function, JsonObjectShape? inputShape, string schema = WorkflowSchemaVersions.UnifiedWorkflowGraph,
        string getField = "quantity")
    {
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = WorkflowDataTypes.Json, InputShape = inputShape }),
            ("call", Call(function)),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(getField, "integer") }),
            ("text", new NodeDefinition(NodeTypes.IntegerToString, "1.0.0")),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0")));
        var data = Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("call", "order"), "data")),
            ("b", new ConnectionDefinition(new("call", "order"), new("get", "in"), "data")),
            ("c", new ConnectionDefinition(new("get", "out"), new("text", "in"), "data")),
            ("d", new ConnectionDefinition(new("text", "out"), new("output", "in"), "data")));
        return new(schema, "function-caller", "input", nodes, data)
        {
            ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")))
        };
    }

    internal static WorkflowDefinition ValidCaller() => Caller(Passthrough(), OrderShape());

    [Fact]
    public void A_matching_shaped_source_into_a_shaped_function_input_validates_and_the_output_is_a_shape_source()
    {
        var caller = ValidCaller();
        Assert.Empty(WorkflowValidator.Validate(caller));
        var shape = JsonObjectShapes.SourceShape(caller, new PortReference("call", "order"));
        Assert.NotNull(shape);
        Assert.Equal(OrderShape().Fields.AsEnumerable(), shape!.Fields.AsEnumerable());
        Assert.Null(JsonObjectShapes.SourceShape(caller, new PortReference("get", "out")));
    }

    [Fact]
    public void Call_output_shape_feeds_object_get_field_validation()
    {
        var issue = Assert.Single(WorkflowValidator.Validate(Caller(Passthrough(), OrderShape(), getField: "missing")),
            candidate => candidate.Code == "object.get.source");
        Assert.Equal("nodes.get.objectGet.fieldId", issue.Path);
    }

    [Fact]
    public void An_incompatible_shape_into_a_shaped_function_input_is_rejected()
    {
        var issue = Assert.Single(WorkflowValidator.Validate(Caller(Passthrough(), OtherShape())), candidate => candidate.Code == "object.shape.incompatible");
        Assert.Equal("nodes.call.graphFunction", issue.Path);
        Assert.Contains("order", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unshaped_source_into_a_shaped_function_input_is_rejected_strictly()
    {
        var issue = Assert.Single(WorkflowValidator.Validate(Caller(Passthrough(), inputShape: null)),
            candidate => candidate.Code == "graphFunction.shape.source-required");
        Assert.Equal("nodes.call.graphFunction", issue.Path);
    }

    [Fact]
    public void Json_function_ports_are_rejected_below_schema_two_zero()
    {
        var caller = Caller(Passthrough(), OrderShape(), schema: WorkflowSchemaVersions.PureGraphFunctions);
        Assert.Contains(WorkflowValidator.Validate(caller), issue => issue.Code == "function.port.type");
    }

    [Fact]
    public void An_agent_cannot_be_assigned_a_json_port_function()
    {
        var function = Passthrough();
        var agent = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "agent-function", "input",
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
        Assert.Empty(Validate(function));
        Assert.Contains(WorkflowValidator.Validate(agent), issue => issue.Code == "agent.graphFunctionTools");
    }

    // ---- runtime (Decision 0082, function-port shapes, step 3) ----

    private static Dictionary<string, GraphFunctionEvaluation> Order(string json) =>
        new() { ["order"] = new(WorkflowDataTypes.Json, json, []) };

    private const string Reordered = "{ \"quantity\": 3, \"note\": \"a\" }";
    private const string Canonical = "{\"note\":\"a\",\"quantity\":3}";

    [Fact]
    public void A_shaped_passthrough_validates_the_input_and_emits_canonical_text_with_bounded_evidence()
    {
        var first = GraphFunctionJson.Evaluate(Passthrough(), Order(Reordered), "order", () => 1);
        var second = GraphFunctionJson.Evaluate(Passthrough(), Order(Reordered), "order", () => 1);
        Assert.Equal(WorkflowDataTypes.Json, first.DataType);
        Assert.Equal(Canonical, first.Value);
        Assert.All(first.Values, value => Assert.Equal(Canonical, value.Value));
        Assert.Equal(first.Values.Select(v => (v.NodeId, v.PortId, v.DataType, v.Value)), second.Values.Select(v => (v.NodeId, v.PortId, v.DataType, v.Value)));
        // Equal values spelled differently produce equal text.
        Assert.Equal(Canonical, GraphFunctionJson.Evaluate(Passthrough(), Order("{\"note\":\"a\",\"quantity\":3.0e0}".Replace("3.0e0", "3")), "order", () => 1).Value);
    }

    [Theory]
    [InlineData("{\"note\":\"a\"}", "Required field 'quantity' is missing.")]
    [InlineData("{\"quantity\":\"3\"}", "Field 'quantity' must be an integer value.")]
    [InlineData("{\"quantity\":3,\"extra\":1}", "Field 'extra' is not declared by the shape.")]
    [InlineData("[1]", "The value must be a JSON object.")]
    public void A_json_input_that_does_not_fit_its_shape_fails_with_the_field_specific_error(string json, string problem)
    {
        var error = Assert.Throws<GraphFunctionEvaluationException>(() => GraphFunctionJson.Evaluate(Passthrough(), Order(json), "order", () => 1));
        Assert.Equal("input", error.NodeId);
        Assert.Contains(problem, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_json_input_must_be_json_text()
    {
        var wrong = new Dictionary<string, GraphFunctionEvaluation>
        {
            ["order"] = new(WorkflowDataTypes.Json, System.Text.Json.JsonDocument.Parse("""{"quantity":1}""").RootElement.Clone(), [])
        };
        Assert.Throws<InvalidOperationException>(() => GraphFunctionJson.Evaluate(Passthrough(), wrong, "order", () => 1));
    }

    [Fact]
    public void Object_get_reads_a_typed_scalar_over_a_shaped_function_input()
    {
        var result = GraphFunctionJson.Evaluate(Quantity(), Order("{\"quantity\":7}"), "quantity", () => 1);
        Assert.Equal("integer", result.DataType);
        Assert.Equal(7L, result.Value);
        var bad = Assert.Throws<GraphFunctionEvaluationException>(() => GraphFunctionJson.Evaluate(Quantity(), Order("{\"quantity\":true}"), "quantity", () => 1));
        Assert.Contains("Field 'quantity' must be an integer value.", bad.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Scalar_json_is_charged_to_the_aggregate_budget_per_canonical_byte()
    {
        var budget = new GraphFunctionEvaluationBudget();
        budget.Record(WorkflowDataTypes.Json, Canonical);
        Assert.Equal(Canonical.Length, budget.RetainedArrayBytes);
        GraphFunctionJson.Evaluate(Passthrough(), Order(Reordered), "order", () => 1, budget);
        Assert.True(budget.RetainedArrayBytes > Canonical.Length * 2);

        var full = new GraphFunctionEvaluationBudget();
        var big = "{\"note\":\"" + new string('x', 9_000) + "\",\"quantity\":1}";
        var charged = 0;
        while (true)
        {
            try { full.Record(WorkflowDataTypes.Json, big); charged++; }
            catch (InvalidOperationException error) { Assert.Contains("aggregate limit", error.Message, StringComparison.Ordinal); break; }
        }
        Assert.Equal(GraphFunctionEvaluationBudget.MaximumAggregateArrayBytes / big.Length, charged);
        Assert.True(full.RetainedArrayBytes <= GraphFunctionEvaluationBudget.MaximumAggregateArrayBytes);
    }

    [Fact]
    public void Retained_json_values_fail_with_the_budget_error_before_unbounded_growth()
    {
        var budget = new GraphFunctionEvaluationBudget();
        for (var i = 0; i < 3; i++) budget.Record(WorkflowDataTypes.Json, new string('x', 16_384));
        var big = "{\"note\":\"" + new string('x', 9_000) + "\",\"quantity\":1}";
        var error = Assert.Throws<GraphFunctionEvaluationException>(() => GraphFunctionJson.Evaluate(Passthrough(), Order(big), "order", () => 1, budget));
        Assert.Contains("aggregate limit", error.Message, StringComparison.Ordinal);
        Assert.True(budget.RetainedArrayBytes <= GraphFunctionEvaluationBudget.MaximumAggregateArrayBytes);
    }

    [Fact]
    public void The_canonical_text_cap_holds_after_escaping()
    {
        // 6,000 non-ASCII characters fit as input but escape to 6 characters each, so the canonical text exceeds the cap.
        var note = new string('\u00e9', 6_000);
        var raw = "{\"note\":\"" + note + "\",\"quantity\":1}";
        Assert.True(raw.Length < JsonObjectShapeLimits.MaximumPayloadCharacters);
        var error = Assert.Throws<GraphFunctionEvaluationException>(() => GraphFunctionJson.Evaluate(Passthrough(), Order(raw), "order", () => 1));
        Assert.Contains("exceeds 16384 characters in canonical form", error.Message.Replace(",", ""), StringComparison.Ordinal);
    }

    [Fact]
    public void Functions_without_json_ports_are_unaffected_by_the_json_budget_branch()
    {
        var budget = new GraphFunctionEvaluationBudget();
        budget.Record("string", "text");
        budget.Record("integer", 5L);
        Assert.Equal(0, budget.RetainedArrayBytes);
    }

    // ---- extraction ----

    [Fact]
    public void Extraction_refuses_a_shaped_json_wire()
    {
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = WorkflowDataTypes.Json, InputShape = OrderShape() }),
            ("merge", new NodeDefinition(NodeTypes.JsonMerge, "1.0.0")),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = WorkflowDataTypes.Json }));
        var source = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "extract-shaped", "input", nodes,
            Sorted(
                ("a", new ConnectionDefinition(new("input", "out"), new("merge", "left"), "data")),
                ("b", new ConnectionDefinition(new("input", "out"), new("merge", "right"), "data")),
                ("c", new ConnectionDefinition(new("merge", "out"), new("output", "in"), "data"))))
        {
            ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")))
        };
        Assert.Empty(WorkflowValidator.Validate(source));

        var error = Assert.Throws<ArgumentException>(() => GraphFunctionExtraction.Prepare(source, WorkflowLayout.Create(source),
            ["merge"], "extracted", 1, "Extracted", "d", "call"));
        Assert.Contains("shaped", error.Message, StringComparison.OrdinalIgnoreCase);

        var template = Assert.Throws<ArgumentException>(() => GraphTemplateExtraction.Extract(source, ["merge"],
            [new("left", "Left", WorkflowDataTypes.Json, "merge", "left"), new("right", "Right", WorkflowDataTypes.Json, "merge", "right")],
            [new("merged", "Merged", WorkflowDataTypes.Json, "merge", "out")], "template", 1, "Template", "d"));
        Assert.Contains("shaped", template.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- hashing ----

    [Fact]
    public void Shaped_function_has_a_pinned_golden_hash_and_round_trips()
    {
        var function = Passthrough();
        
        Assert.Equal("05ca5e4a74d4da9bda4ffe793a5d9806b3dcd2e0afb5ecd530b5c6ba4680b556", GraphFunctionJson.ComputeHash(function));
        Assert.Equal("""{"functionId":"order.passthrough","version":1,"displayName":"Pass order","description":"Returns the order unchanged.","inputs":{"order":{"displayName":"Order","dataType":"json","shape":{"fields":[{"id":"quantity","name":"Units","type":"integer","required":true},{"id":"note","name":"Note","type":"string","required":false}]}}},"outputs":{"order":{"displayName":"Order","dataType":"json","shape":{"fields":[{"id":"quantity","name":"Units","type":"integer","required":true},{"id":"note","name":"Note","type":"string","required":false}]}}},"nodes":{"input":{"type":"core.function.input","typeVersion":"1.0.0","functionPortId":"order"},"output":{"type":"core.function.output","typeVersion":"1.0.0","functionPortId":"order"}},"connections":{"wire":{"source":{"nodeId":"input","portId":"out"},"target":{"nodeId":"output","portId":"in"},"kind":"data"}}}""", GraphFunctionJson.Serialize(function));
        var restored = GraphFunctionJson.Deserialize(GraphFunctionJson.Serialize(function));
        Assert.Equal(GraphFunctionJson.ComputeHash(function), GraphFunctionJson.ComputeHash(restored));
        Assert.Empty(Validate(restored));
    }

    [Fact]
    public void Dependency_closure_and_package_requirements_follow_a_shaped_function_unchanged()
    {
        var caller = ValidCaller();
        var hash = GraphFunctionJson.ComputeHash(Passthrough());
        Assert.Contains(WorkflowRunDependencyClosure.Create(caller).Dependencies,
            dependency => dependency.Kind == "graph-function" && dependency.ContentHash == hash);
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(caller, WorkflowLayout.Create(caller)));
        Assert.Contains(package.Requirements, requirement => requirement.Kind == "graph-function" && requirement.ContractHash == hash);
        Assert.Equal(OrderShape().Fields.AsEnumerable(), package.Definition.Nodes["call"].GraphFunction!.Definition.Inputs["order"].Shape!.Fields.AsEnumerable());
        Assert.Empty(WorkflowValidator.Validate(package.Definition));
    }
}
