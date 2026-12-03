using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.AgentFramework;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>Decision 0082 function-port shapes, step 3: a shaped json function-call node runs through the real runner.</summary>
public sealed class ShapedJsonFunctionRuntimeTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static readonly JsonObjectShape Order = new([new("quantity", "Units", "integer", true), new("note", "Note", "string", false)]);

    private static GraphFunctionDefinition Passthrough() => new("order.passthrough", 1, "Pass order", "Returns the order unchanged.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = Order })),
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = Order })),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order" })),
        Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))));

    private static WorkflowDefinition Caller(JsonObjectShape? inputShape)
    {
        var function = Passthrough();
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "shaped-function-run", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = WorkflowDataTypes.Json, InputShape = inputShape }),
                ("call", new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) }),
                ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("quantity", "integer") }),
                ("text", new NodeDefinition(NodeTypes.IntegerToString, "1.0.0")),
                ("output", new NodeDefinition(NodeTypes.Output, "1.0.0"))),
            Sorted(
                ("a", new ConnectionDefinition(new("input", "out"), new("call", "order"), "data")),
                ("b", new ConnectionDefinition(new("call", "order"), new("get", "in"), "data")),
                ("c", new ConnectionDefinition(new("get", "out"), new("text", "in"), "data")),
                ("d", new ConnectionDefinition(new("text", "out"), new("output", "in"), "data"))))
        {
            ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")))
        };
    }

    private static async Task<(WorkflowExecutionResult? Result, Exception? Error, List<ExecutionEvent> Events)> Run(WorkflowDefinition graph, string input, bool validate = true)
    {
        if (validate) WorkflowValidator.ThrowIfInvalid(graph);
        var events = new List<ExecutionEvent>();
        var revision = validate ? WorkflowRevision.Create(graph, "shaped-function") : WorkflowRevision.CreateProofOnly(graph, "shaped-function");
        try
        {
            var result = await new WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(), revision, input, null,
                evt => { events.Add(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(30));
            return (result, null, events);
        }
        catch (InvalidOperationException exception) { return (null, exception, events); }
    }

    private const string Reordered = "{ \"quantity\": 3, \"note\": \"hi\" }";
    private const string Canonical = "{\"note\":\"hi\",\"quantity\":3}";

    private static string CallEvidence(List<ExecutionEvent> events) =>
        Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "call").Data!;

    [Fact]
    public async Task A_shaped_function_call_runs_and_the_caller_reads_a_typed_field_of_its_canonical_output()
    {
        var (result, error, events) = await Run(Caller(Order), Reordered);
        Assert.Null(error);
        Assert.False(result!.Failed, string.Join(" | ", events.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.Data}")));
        Assert.Equal("3", result.Output);

        using var evidence = JsonDocument.Parse(CallEvidence(events));
        var function = evidence.RootElement.GetProperty("function");
        Assert.Equal(GraphFunctionJson.ComputeHash(Passthrough()), function.GetProperty("contentHash").GetString());
        Assert.Equal(Canonical, function.GetProperty("inputs").GetProperty("order").GetString());
        Assert.All(function.GetProperty("evaluatedValues").EnumerateArray(),
            value => Assert.Equal(Canonical, value.GetProperty("value").GetString()));
    }

    [Fact]
    public async Task The_same_shaped_call_twice_produces_identical_evidence()
    {
        var first = await Run(Caller(Order), Reordered);
        var second = await Run(Caller(Order), "{\"note\":\"hi\",\"quantity\":3}");
        Assert.Equal(CallEvidence(first.Events), CallEvidence(second.Events));
    }

    [Fact]
    public async Task The_16_KiB_cap_applies_to_the_canonical_function_input_text()
    {
        var wide = "{\"note\":\"" + new string('é', 6_000) + "\",\"quantity\":1}";
        var (result, error, events) = await Run(Caller(Order), wide);
        // The static Input check passes (about 6,000 characters), so the function entry is where the canonical text is rejected;
        // the failure names the field-level cause, the run ends without completing and nothing downstream of the call evaluates.
        Assert.True(error is not null || result!.Failed);
        Assert.Contains(events, evt => evt.Data?.Contains("16384 characters in canonical form", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId is "call" or "get" or "text");
    }
}
