using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>Decision 0082 function-port shapes, step 1 (hash seam; the step 2 contract lives in GraphFunctionJsonPortTests): the optional port shape is a hash seam that must not move any existing function hash.</summary>
public sealed class GraphFunctionPortShapeSeamTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    /// <summary>Existing representative function: string ports, fixed suffix.</summary>
    internal static GraphFunctionDefinition AppendSuffix() => new(
        "text.append-suffix", 1, "Append suffix", "Appends a fixed suffix to text.",
        Sorted(("text", new GraphFunctionPort("Text", "string"))),
        Sorted(("result", new GraphFunctionPort("Result", "string"))),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "text" }),
            ("suffix", new NodeDefinition(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("!") }),
            ("concat", new NodeDefinition(NodeTypes.TextConcat, "1.0.0")),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "result" })),
        Sorted(
            ("argument", new ConnectionDefinition(new("input", "out"), new("concat", "left"), "data")),
            ("suffix", new ConnectionDefinition(new("suffix", "out"), new("concat", "right"), "data")),
            ("result", new ConnectionDefinition(new("concat", "out"), new("output", "in"), "data"))));

    /// <summary>Existing representative function: array and number ports.</summary>
    internal static GraphFunctionDefinition ArrayContains() => new(
        "array.contains", 1, "Array contains", "Checks membership in a primitive array.",
        Sorted(("items", new GraphFunctionPort("Items", "array<number>")), ("item", new GraphFunctionPort("Item", "number"))),
        Sorted(("contains", new GraphFunctionPort("Contains", WorkflowDataTypes.Boolean))),
        Sorted(
            ("items", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "items", OutputDataType = "array<number>" }),
            ("item", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "item", OutputDataType = WorkflowDataTypes.Number }),
            ("contains", new NodeDefinition(NodeTypes.ArrayContains, "1.0.0") { ArrayElementType = WorkflowDataTypes.Number }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "contains", InputDataType = WorkflowDataTypes.Boolean })),
        Sorted(
            ("array", new ConnectionDefinition(new("items", "out"), new("contains", "array"), "data")),
            ("item", new ConnectionDefinition(new("item", "out"), new("contains", "item"), "data")),
            ("result", new ConnectionDefinition(new("contains", "out"), new("output", "in"), "data"))));

    /// <summary>Existing representative function: json-array input and integer output.</summary>
    internal static GraphFunctionDefinition JsonArrayLength() => new(
        "json.length", 2, "JSON length", "Counts json array elements.",
        Sorted(("items", new GraphFunctionPort("Items", WorkflowDataTypes.JsonArray))),
        Sorted(("count", new GraphFunctionPort("Count", "integer"))),
        Sorted(
            ("items", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "items", OutputDataType = WorkflowDataTypes.JsonArray }),
            ("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = WorkflowDataTypes.Json }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "count", InputDataType = "integer" })),
        Sorted(
            ("array", new ConnectionDefinition(new("items", "out"), new("length", "array"), "data")),
            ("result", new ConnectionDefinition(new("length", "out"), new("output", "in"), "data"))));

    [Fact]
    public void Existing_function_hashes_are_pinned()
    {
        Assert.Equal(
            "8c554036d8b0ce9db0eb1128832d23ff9974da4fa57d72da26b23e507ac2e2b3",
            GraphFunctionJson.ComputeHash(AppendSuffix()));
        Assert.Equal(
            "2e5ec4b408ddbbba40af4fe351f039e95a4fab52f0a7ad391664ceda4a0671fb",
            GraphFunctionJson.ComputeHash(ArrayContains()));
        Assert.Equal(
            "a146960ab1caa9553dc9dbb1232f7044e5a277713ef535b7a8347311eb3003bd",
            GraphFunctionJson.ComputeHash(JsonArrayLength()));
    }

    [Fact]
    public void Existing_function_canonical_port_bytes_are_pinned()
    {
        Assert.Equal(
            """{"functionId":"text.append-suffix","version":1,"displayName":"Append suffix","description":"Appends a fixed suffix to text.","inputs":{"text":{"displayName":"Text","dataType":"string"}},"outputs":{"result":{"displayName":"Result","dataType":"string"}},"nodes":{"concat":{"type":"core.text.concat","typeVersion":"1.0.0"},"input":{"type":"core.function.input","typeVersion":"1.0.0","functionPortId":"text"},"output":{"type":"core.function.output","typeVersion":"1.0.0","functionPortId":"result"},"suffix":{"type":"core.constant.string","typeVersion":"1.0.0","stringConstant":{"value":"!"}}},"connections":{"argument":{"source":{"nodeId":"input","portId":"out"},"target":{"nodeId":"concat","portId":"left"},"kind":"data"},"result":{"source":{"nodeId":"concat","portId":"out"},"target":{"nodeId":"output","portId":"in"},"kind":"data"},"suffix":{"source":{"nodeId":"suffix","portId":"out"},"target":{"nodeId":"concat","portId":"right"},"kind":"data"}}}""",
            GraphFunctionJson.Serialize(AppendSuffix()));
    }

    private const string ShapedPortBytes =
        """{"displayName":"Order","dataType":"json","shape":{"fields":[{"id":"quantity","name":"Units","type":"integer","required":true},{"id":"note","name":"Note","type":"string","required":false}]}}""";

    private static JsonObjectShape OrderShape() =>
        new([new("quantity", "Units", "integer", true), new("note", "Note", "string", false)]);

    private static GraphFunctionDefinition WithShapedInput(string portId = "text") =>
        AppendSuffix() with
        {
            Inputs = AppendSuffix().Inputs.SetItem(portId, new("Order", WorkflowDataTypes.Json) { Shape = OrderShape() })
        };

    // Probe: why the member must be an init property with an omit-when-null attribute. A positional parameter with a plain
    // [JsonIgnore] or no attribute writes "shape":null under Web defaults, which would move every existing function hash.
    private sealed record PlainParameterPort(string DisplayName, string DataType, JsonObjectShape? Shape = null);
    private sealed record OmittingInitPort(string DisplayName, string DataType)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonObjectShape? Shape { get; init; }
    }

    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Probe_a_plain_nullable_parameter_would_change_existing_bytes()
    {
        const string existing = """{"displayName":"Text","dataType":"string"}""";
        Assert.Equal("""{"displayName":"Text","dataType":"string","shape":null}""",
            JsonSerializer.Serialize(new PlainParameterPort("Text", "string"), WebOptions));
        Assert.Equal(existing, JsonSerializer.Serialize(new OmittingInitPort("Text", "string"), WebOptions));
        Assert.Equal(existing, JsonSerializer.Serialize(new GraphFunctionPort("Text", "string"), WebOptions));
    }

    [Fact]
    public void Unshaped_port_omits_the_shape_member()
    {
        Assert.DoesNotContain("shape", GraphFunctionJson.Serialize(AppendSuffix()), StringComparison.Ordinal);
        Assert.Null(new GraphFunctionPort("Text", "string").Shape);
    }

    [Fact]
    public void Shape_inside_a_function_port_has_pinned_canonical_bytes()
    {
        var port = new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = OrderShape() };
        Assert.Equal(ShapedPortBytes, JsonSerializer.Serialize(port, WebOptions));
        Assert.Contains($"\"text\":{ShapedPortBytes}", GraphFunctionJson.Serialize(WithShapedInput()), StringComparison.Ordinal);
    }

    [Fact]
    public void Shaped_function_round_trips_with_a_stable_hash()
    {
        var function = WithShapedInput();
        var restored = GraphFunctionJson.Deserialize(GraphFunctionJson.Serialize(function));
        Assert.Equal(OrderShape().Fields.AsEnumerable(), restored.Inputs["text"].Shape!.Fields.AsEnumerable());
        Assert.Equal(GraphFunctionJson.ComputeHash(function), GraphFunctionJson.ComputeHash(restored));
        Assert.NotEqual(GraphFunctionJson.ComputeHash(AppendSuffix()), GraphFunctionJson.ComputeHash(function));
        Assert.Null(restored.Outputs["result"].Shape);
    }

    [Fact]
    public void Validator_rejects_a_shape_without_a_json_port_and_a_json_port_below_the_gate()
    {
        Assert.Empty(GraphFunctionJson.Validate(AppendSuffix()));
        Assert.Empty(GraphFunctionJson.Validate(ArrayContains(), allowNumber: true, allowNumberAdd: false, allowPrimitiveArrays: true));

        // WithShapedInput declares a shaped json port, which is a type error without the schema 2.0 gate.
        Assert.Contains(GraphFunctionJson.Validate(WithShapedInput(), allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true),
            issue => issue.Code == "function.port.type" && issue.Path == "graphFunction.definition.inputs.text.dataType");

        var shapedOutput = AppendSuffix() with
        {
            Outputs = AppendSuffix().Outputs.SetItem("result", new("Result", "string") { Shape = OrderShape() })
        };
        var output = Assert.Single(GraphFunctionJson.Validate(shapedOutput), issue => issue.Code == "object.shape.unexpected");
        Assert.Equal("graphFunction.definition.outputs.result.shape", output.Path);
    }

    [Fact]
    public void Agent_function_tool_snapshot_with_a_shaped_port_is_rejected()
    {
        static WorkflowDefinition Agent(GraphFunctionDefinition function) => new(
            WorkflowSchemaVersions.AgentGraphFunctionTools, "agent-function", "input",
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

        Assert.DoesNotContain(WorkflowValidator.Validate(Agent(AppendSuffix())), issue => issue.Code == "agent.graphFunctionTools");
        Assert.Contains(WorkflowValidator.Validate(Agent(WithShapedInput())), issue => issue.Code == "agent.graphFunctionTools");
    }

    private sealed record PreChangePort(string DisplayName, string DataType);
    private sealed record PreChangeFunction(string FunctionId, int Version, string DisplayName, string Description,
        ImmutableSortedDictionary<string, PreChangePort> Inputs, ImmutableSortedDictionary<string, PreChangePort> Outputs,
        JsonElement Nodes, JsonElement Connections);

    [Fact]
    public void A_reader_with_the_pre_change_port_shape_fails_closed_on_a_shaped_function()
    {
        var oldReader = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            MaxDepth = 32
        };
        Assert.NotNull(JsonSerializer.Deserialize<PreChangeFunction>(GraphFunctionJson.Serialize(AppendSuffix()), oldReader));
        var error = Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<PreChangeFunction>(GraphFunctionJson.Serialize(WithShapedInput()), oldReader));
        Assert.Contains("shape", error.Message, StringComparison.Ordinal);
    }
}
