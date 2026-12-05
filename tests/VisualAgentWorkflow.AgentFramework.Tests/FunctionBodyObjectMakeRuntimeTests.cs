using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.AgentFramework;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0082, 2026-12-05 ruling "Make inside function bodies", gate (3), runtime: the body evaluator is a separate path from the workflow
/// runner's make, so a shared corpus proves the two (and the direct <see cref="JsonObjectShapes.TryMake"/>) emit byte-identical canonical text,
/// and a function call whose body makes runs through the real runner with the same bytes and a failure attributed to the body make node.
/// </summary>
public sealed class FunctionBodyObjectMakeRuntimeTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static JsonObjectFieldShape Scalar(string id, string type, bool required = true) => new(id, $"Display {id}", type, required);
    private static JsonObjectFieldShape Array(string id, string element, bool required = true) => new(id, $"Display {id}", "array", required) { Element = element };

    /// <summary>Declared out of ordinal order on purpose.</summary>
    private static readonly JsonObjectShape Shape = new([
        Scalar("s", "string"), Scalar("i", "integer"), Scalar("n", "number"), Scalar("b", "boolean"),
        Array("tags", "string", false), Array("nums", "number", false), Scalar("note", "string", false)]);

    /// <summary>One corpus row: the JSON text of each present field (absent optional fields are left out).</summary>
    private sealed record Row(string Name, params (string Field, string Json)[] Values);

    private static readonly Row[] Corpus =
    [
        new("minimal", ("s", "\"\""), ("i", "0"), ("n", "0"), ("b", "false")),
        new("plain", ("s", "\"Ada\""), ("i", "3"), ("n", "1.5"), ("b", "true")),
        new("escapes", ("s", "\"quote \\\" slash \\\\ nl \\n tab \\t <&>'\""), ("i", "-1"), ("n", "0.1"), ("b", "true")),
        new("unicode", ("s", "\"é 日本語 😀\""), ("i", "9223372036854775807"), ("n", "123456789.125"), ("b", "false")),
        new("exponent", ("s", "\"x\""), ("i", "-9223372036854775808"), ("n", "1E-7"), ("b", "true")),
        new("large-number", ("s", "\"x\""), ("i", "1"), ("n", "1E21"), ("b", "true")),
        new("arrays", ("s", "\"x\""), ("i", "1"), ("n", "2"), ("b", "true"), ("tags", "[\"b\",\"a\",\"é\"]"), ("nums", "[2,1.5,1E-7]")),
        new("empty-arrays", ("s", "\"x\""), ("i", "1"), ("n", "2"), ("b", "false"), ("tags", "[]"), ("nums", "[]")),
        new("optional-note", ("s", "\"x\""), ("i", "1"), ("n", "2"), ("b", "true"), ("note", "\"n\""))
    ];

    private static object Typed(JsonObjectFieldShape field, string json)
    {
        var element = JsonDocument.Parse(json).RootElement.Clone();
        return field.Type switch
        {
            "string" => element.GetString()!,
            "integer" => element.GetInt64(),
            "number" => element.GetDouble(),
            "boolean" => element.GetBoolean(),
            _ => element
        };
    }

    private static string WireType(JsonObjectFieldShape field) => JsonObjectShapes.MakeWireType(field)!;

    private static NodeDefinition ConstantFor(JsonObjectFieldShape field, string json) => field.Type switch
    {
        "string" => new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new(JsonDocument.Parse(json).RootElement.GetString()!) },
        "integer" => new(NodeTypes.IntegerConstant, "1.0.0") { IntegerConstant = new(JsonDocument.Parse(json).RootElement.GetInt64()) },
        "number" => new(NodeTypes.NumberConstant, "1.0.0") { NumberConstant = new(JsonDocument.Parse(json).RootElement.GetDouble()) },
        "boolean" => new(NodeTypes.BooleanConstant, "1.0.0") { BooleanConstant = new(JsonDocument.Parse(json).RootElement.GetBoolean()) },
        _ => new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(field.Element!, json) }
    };

    private static readonly ImmutableSortedDictionary<string, ConnectionDefinition> Flow = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
        .Add("x", new(new("input", "then"), new("output", "execute"), "execution"));

    /// <summary>Constants → workflow make → json Output: the workflow runner's own make path.</summary>
    private static WorkflowDefinition WorkflowMake(Row row)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Shape })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("out", new(new("make", "out"), new("output", "in"), "data"));
        foreach (var (fieldId, json) in row.Values)
        {
            nodes = nodes.Add("src-" + fieldId, ConstantFor(JsonObjectShapes.Find(Shape, fieldId)!, json));
            data = data.Add("w-" + fieldId, new(new("src-" + fieldId, "out"), new("make", fieldId), "data"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "workflow-make", "input", nodes, data) { ExecutionConnections = Flow };
    }

    /// <summary>A function whose inputs are the present fields, wired to a body make that feeds a shaped json output.</summary>
    private static GraphFunctionDefinition BodyMake(Row row)
    {
        var present = row.Values.Select(value => value.Field).ToHashSet(StringComparer.Ordinal);
        var inputs = ImmutableSortedDictionary<string, GraphFunctionPort>.Empty;
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Shape })
            .Add("output", new(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "made" });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("w-out", new(new("make", "out"), new("output", "in"), "data"));
        foreach (var field in Shape.Fields.Where(field => present.Contains(field.Id)))
        {
            inputs = inputs.Add(field.Id, new(field.Name, WireType(field)));
            nodes = nodes.Add("in-" + field.Id, new(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = field.Id });
            data = data.Add("w-" + field.Id, new(new("in-" + field.Id, "out"), new("make", field.Id), "data"));
        }
        return new("corpus.make", 1, "Corpus make", "Makes the corpus object.", inputs,
            Sorted(("made", new GraphFunctionPort("Made", WorkflowDataTypes.Json) { Shape = Shape })), nodes, data);
    }

    private static Dictionary<string, GraphFunctionEvaluation> FunctionInputs(Row row) =>
        row.Values.ToDictionary(value => value.Field, value =>
        {
            var field = JsonObjectShapes.Find(Shape, value.Field)!;
            return new GraphFunctionEvaluation(WireType(field), Typed(field, value.Json), []);
        }, StringComparer.Ordinal);

    /// <summary>Constants → function call (the body make) → json Output.</summary>
    private static WorkflowDefinition CallerOf(Row row, GraphFunctionDefinition function)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("call", new(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = Shape });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("out", new(new("call", "made"), new("output", "in"), "data"));
        foreach (var (fieldId, json) in row.Values)
        {
            nodes = nodes.Add("src-" + fieldId, ConstantFor(JsonObjectShapes.Find(Shape, fieldId)!, json));
            data = data.Add("w-" + fieldId, new(new("src-" + fieldId, "out"), new("call", fieldId), "data"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "function-make", "input", nodes, data) { ExecutionConnections = Flow };
    }

    private static async Task<(WorkflowExecutionResult? Result, Exception? Error, List<ExecutionEvent> Events)> Run(WorkflowDefinition graph)
    {
        WorkflowValidator.ThrowIfInvalid(graph);
        var events = new List<ExecutionEvent>();
        try
        {
            var result = await new WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(),
                WorkflowRevision.Create(WorkflowJson.Deserialize(WorkflowJson.Serialize(graph)), "function-make"), "x", null,
                evt => { lock (events) events.Add(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(30));
            return (result, null, events);
        }
        catch (InvalidOperationException exception) { return (null, exception, events); }
    }

    private static string Log(List<ExecutionEvent> events) => string.Join(" | ", events.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.Data}"));

    [Fact]
    public async Task The_body_evaluator_the_workflow_make_and_a_function_call_emit_byte_identical_canonical_text_over_a_shared_corpus()
    {
        foreach (var row in Corpus)
        {
            var values = row.Values.ToDictionary(value => value.Field, value => (object?)Typed(JsonObjectShapes.Find(Shape, value.Field)!, value.Json), StringComparer.Ordinal);
            Assert.True(JsonObjectShapes.TryMake(Shape, values, out var direct, out var error), $"{row.Name}: {error}");

            var function = BodyMake(row);
            Assert.Empty(GraphFunctionJson.Validate(function, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true));
            var body = GraphFunctionJson.Evaluate(function, FunctionInputs(row), "made", () => 1);
            Assert.Equal(direct, body.Value);

            var (workflow, workflowError, workflowEvents) = await Run(WorkflowMake(row));
            Assert.Null(workflowError);
            Assert.False(workflow!.Failed, $"{row.Name}: {Log(workflowEvents)}");
            Assert.Equal(direct, workflow.Output);

            var (call, callError, callEvents) = await Run(CallerOf(row, function));
            Assert.Null(callError);
            Assert.False(call!.Failed, $"{row.Name}: {Log(callEvents)}");
            Assert.Equal(direct, call.Output);
        }
    }

    [Fact]
    public async Task A_body_make_that_overflows_the_cap_fails_the_call_naming_the_make_node_and_emits_nothing_downstream()
    {
        var row = new Row("wide", ("s", "\"" + new string('x', 16_300) + "\""), ("i", "1"), ("n", "2"), ("b", "true"), ("note", "\"" + new string('y', 200) + "\""));
        var function = BodyMake(row);
        var (result, error, events) = await Run(CallerOf(row, function));
        Assert.True(error is not null || result!.Failed, Log(events));
        Assert.True(events.Any(evt => evt.Data?.Contains("failed at internal node 'make'", StringComparison.Ordinal) == true), Log(events));
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "call");
        var thrown = Assert.Throws<GraphFunctionEvaluationException>(() => GraphFunctionJson.Evaluate(function, FunctionInputs(row), "made", () => 1));
        Assert.Equal("make", thrown.NodeId);
    }

    [Fact]
    public async Task The_same_body_make_call_twice_produces_identical_evidence_that_records_the_make_value()
    {
        var row = Corpus[6];
        var function = BodyMake(row);
        var first = await Run(CallerOf(row, function));
        var second = await Run(CallerOf(row, function));
        string Evidence(List<ExecutionEvent> events) => Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "call").Data!;
        Assert.Equal(Evidence(first.Events), Evidence(second.Events));
        using var evidence = JsonDocument.Parse(Evidence(first.Events));
        var evaluated = evidence.RootElement.GetProperty("function").GetProperty("evaluatedValues").EnumerateArray()
            .Single(value => value.GetProperty("nodeId").GetString() == "make");
        Assert.Equal(first.Result!.Output, evaluated.GetProperty("value").GetString());
    }
}
