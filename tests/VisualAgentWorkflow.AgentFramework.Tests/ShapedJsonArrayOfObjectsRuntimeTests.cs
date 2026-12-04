using System.Collections.Concurrent;
using System.Collections.Immutable;
using VisualAgentWorkflow.AgentFramework;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0082 arrays of objects (2026-12-03 ruling), runtime: a shaped Input with a list of objects runs through get (itemShape) into
/// For Each, a typed get on the item reads one field per pass, a malformed list fails at the Input with an indexed path, and the For Each
/// contract (item pin json, the typed element set, ordering and indexes) is exactly as before.
/// </summary>
public sealed class ShapedJsonArrayOfObjectsRuntimeTests
{
    private sealed class RecordingAgent : IAgentNodeExecutor
    {
        public ConcurrentQueue<string> Inputs { get; } = new();

        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([new("fixture", "Fixture", "fixture", false)]);

        public Task<string> ExecuteAsync(NodeInvocationContext invocation, string input, CancellationToken cancellationToken = default)
        {
            Inputs.Enqueue(input);
            return Task.FromResult(input);
        }
    }

    private static JsonObjectFieldShape Scalar(string id, string type, bool required = true) => new(id, $"Display {id}", type, required);

    private static readonly JsonObjectShape Element = new([
        Scalar("sku", "string"), Scalar("qty", "integer"), Scalar("note", "string", false),
        new("tags", "Tags", "array", false) { Element = "string" }]);

    private static readonly JsonObjectShape Lines = new([
        Scalar("title", "string"),
        new("items", "Items", "array", true) { ElementShape = Element }]);

    private static ImmutableSortedDictionary<string, T> Sorted<T>(IEnumerable<(string Key, T Value)> items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    /// <summary>Input(shaped) → get(items, itemShape) → For Each ; item → get(itemField) → body agent ; completed → Output("done").</summary>
    private static WorkflowDefinition Graph(string itemField = "sku", string itemType = "string", JsonObjectShape? inputShape = null, JsonObjectShape? itemShape = null)
    {
        var nodes = Sorted<NodeDefinition>([
            ("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = inputShape ?? Lines }),
            ("list", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("items", "array<json>") { ItemShape = itemShape ?? Element } }),
            ("each", new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = "json" }),
            ("body", new(NodeTypes.LoopBody, "1.0.0")),
            ("pick", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(itemField, itemType) }),
            ("agent", new(NodeTypes.Agent, "1.0.0", Agent: new("fixture", null, "Process input", []))),
            ("done", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("done") }),
            ("output", new(NodeTypes.Output, "1.0.0"))]);
        var data = Sorted<ConnectionDefinition>([
            ("a", new(new("input", "out"), new("list", "in"), "data")),
            ("b", new(new("list", "out"), new("each", "array"), "data")),
            ("c", new(new("each", "item"), new("pick", "in"), "data")),
            ("d", new(new("pick", "out"), new("agent", "in"), "data")),
            ("r", new(new("done", "out"), new("output", "in"), "data"))]);
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "list-run", "input", nodes, data)
        {
            ExecutionConnections = Sorted<ConnectionDefinition>([
                ("start", new(new("input", "then"), new("each", "execute"), "execution")),
                ("body-start", new(new("each", "body"), new("body", "execute"), "execution")),
                ("process", new(new("body", "then"), new("agent", "execute"), "execution")),
                ("return", new(new("agent", "out"), new("each", "feedback"), "execution")),
                ("complete", new(new("each", "completed"), new("output", "execute"), "execution"))])
        };
    }

    private static async Task<(WorkflowExecutionResult? Result, Exception? Error, List<ExecutionEvent> Events)> Run(WorkflowDefinition graph, RecordingAgent agent, string input)
    {
        WorkflowValidator.ThrowIfInvalid(graph);
        var events = new List<ExecutionEvent>();
        try
        {
            var result = await new WorkflowRunner(agents: agent).ExecuteWithOutcomeAsync(Guid.NewGuid(),
                WorkflowRevision.Create(WorkflowJson.Deserialize(WorkflowJson.Serialize(graph)), "list-run"), input, null,
                evt => { lock (events) events.Add(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(30));
            return (result, null, events);
        }
        catch (InvalidOperationException exception) { return (null, exception, events); }
    }

    private static string Log(List<ExecutionEvent> events) => string.Join(" | ", events.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.Data}"));

    [Fact]
    public async Task A_list_of_objects_flows_through_get_for_each_and_a_typed_get_on_the_item_one_pass_per_item_in_order()
    {
        var agent = new RecordingAgent();
        var (result, error, events) = await Run(Graph(), agent, """{"title":"t","items":[{"sku":"a","qty":1},{"qty":2,"sku":"b","note":"n"},{"sku":"c","qty":3,"tags":["x"]}]}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal("done", result.Output);
        Assert.Equal(["a", "b", "c"], agent.Inputs);
        lock (events)
        {
            Assert.Equal(3, events.Count(evt => evt.Kind == ExecutionEventKinds.LoopIterationStarted));
            var list = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "list").Data!;
            using var evidence = System.Text.Json.JsonDocument.Parse(list);
            Assert.Equal("array<json>", evidence.RootElement.GetProperty("dataType").GetString());
            // One typed read per pass, each evaluated as a string, none of them failed.
            Assert.Equal(3, events.Count(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "pick"));
            Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.NodeFailed);
        }
    }

    [Theory]
    [InlineData("qty", "integer", "1|2")]
    public async Task Another_item_leaf_type_reads_end_to_end_through_the_same_derived_shape(string field, string type, string expected)
    {
        var graph = Graph(field, type);
        // The agent wants text, so route the integer through IntegerToString.
        graph = graph with
        {
            Nodes = graph.Nodes.Add("text", new(NodeTypes.IntegerToString, "1.0.0")),
            Connections = graph.Connections.SetItem("d", new(new("pick", "out"), new("text", "in"), "data")).Add("e", new(new("text", "out"), new("agent", "in"), "data"))
        };
        var agent = new RecordingAgent();
        var (result, error, events) = await Run(graph, agent, """{"title":"t","items":[{"sku":"a","qty":1},{"sku":"b","qty":2}]}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal(expected, string.Join('|', agent.Inputs));
    }

    [Fact]
    public async Task An_empty_list_runs_no_body_pass_and_completes()
    {
        var agent = new RecordingAgent();
        var (result, error, events) = await Run(Graph(), agent, """{"title":"t","items":[]}""");
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Empty(agent.Inputs);
        Assert.Equal("done", result.Output);
    }

    [Fact]
    public async Task A_full_list_of_sixty_four_items_runs_and_sixty_five_fail_at_the_input()
    {
        string With(int count) => "{\"title\":\"t\",\"items\":[" + string.Join(',', Enumerable.Range(0, count).Select(i => $"{{\"sku\":\"s{i}\",\"qty\":{i}}}")) + "]}";
        var agent = new RecordingAgent();
        var (result, error, events) = await Run(Graph(), agent, With(64));
        Assert.Null(error);
        Assert.False(result!.Failed, Log(events));
        Assert.Equal(64, agent.Inputs.Count);
        Assert.Equal("s0", agent.Inputs.First());
        Assert.Equal("s63", agent.Inputs.Last());

        var (_, tooMany, tooManyEvents) = await Run(Graph(), new RecordingAgent(), With(65));
        Assert.NotNull(tooMany);
        var failure = Assert.Single(tooManyEvents, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId == "input");
        Assert.Contains("Field 'items' may hold at most 64 items.", failure.Data, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"title":"t"}""", "Required field 'items' is missing.")]
    [InlineData("""{"title":"t","items":["a"]}""", "Field 'items' item 0 must be an object.")]
    [InlineData("""{"title":"t","items":[{"sku":"a","qty":1},null]}""", "Field 'items' item 1 must be an object.")]
    [InlineData("""{"title":"t","items":[{"sku":"a","qty":1},{"sku":"b"}]}""", "Required field 'items[1].qty' is missing.")]
    [InlineData("""{"title":"t","items":[{"sku":"a","qty":"x"}]}""", "Field 'items[0].qty' must be an integer value.")]
    [InlineData("""{"title":"t","items":[{"sku":"a","qty":1,"zzz":true}]}""", "Field 'items[0].zzz' is not declared by the shape.")]
    public async Task A_malformed_list_fails_at_the_input_with_the_indexed_error_before_any_get_runs(string input, string problem)
    {
        var agent = new RecordingAgent();
        var (result, error, events) = await Run(Graph(), agent, input);
        Assert.True(error is not null || result!.Failed);
        var failure = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId == "input");
        Assert.Contains(problem, failure.Data, StringComparison.Ordinal);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.NodeCompleted && evt.NodeId is "list" or "pick");
        Assert.Empty(agent.Inputs);
    }

    [Fact]
    public async Task Reading_an_absent_optional_item_field_fails_the_typed_read_naming_the_field_and_stops_the_run()
    {
        var agent = new RecordingAgent();
        var (_, error, events) = await Run(Graph("note", "string"), agent, """{"title":"t","items":[{"sku":"a","qty":1,"note":"first"},{"sku":"b","qty":2}]}""");
        Assert.NotNull(error);
        Assert.Equal(["first"], agent.Inputs);
        var failure = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId == "pick");
        Assert.Contains("Object get could not read field 'note': Field 'note' is absent from the object.", failure.Data, StringComparison.Ordinal);
    }

    [Fact]
    public void The_runtime_does_not_trust_the_annotation_a_typed_read_validates_the_whole_item_against_the_derived_shape()
    {
        // The Input admits an item without qty (optional there); the get's item shape in this hand-built definition declares it required.
        // The shared derived arm hands the stricter shape to the typed read, which refuses the item with the named error.
        var lenient = new JsonObjectShape([Scalar("sku", "string"), Scalar("qty", "integer", false)]);
        var strict = new JsonObjectShape([Scalar("sku", "string"), Scalar("qty", "integer")]);
        var graph = Graph(inputShape: new([Scalar("title", "string"), new("items", "Items", "array", true) { ElementShape = lenient }]), itemShape: strict);
        Assert.Contains(WorkflowValidator.Validate(graph), issue => issue.Code == "object.get.source");
        var evaluator = JsonObjectShapes.ForEachItemShape(graph, "each");
        Assert.Equal(strict, evaluator);
        Assert.False(JsonObjectShapes.TryReadField(evaluator!, """{"sku":"a"}""", "sku", out _, out var error));
        Assert.Equal("Required field 'qty' is missing.", error);
        Assert.False(JsonObjectShapes.TryReadField(evaluator!, """{"sku":1,"qty":1}""", "sku", out _, out var typed));
        Assert.Equal("Field 'sku' must be a string value.", typed);
        Assert.False(JsonObjectShapes.TryReadField(evaluator!, """["a"]""", "sku", out _, out var notObject));
        Assert.Equal("The value must be a JSON object.", notObject);
    }

    [Fact]
    public async Task A_malformed_item_cannot_reach_the_typed_item_read_through_the_runner_because_the_whole_list_is_validated_at_the_get_and_a_mismatched_item_shape_is_refused_at_admission()
    {
        // Why no run reaches the item-level typed-read failure: (1) the get that feeds For Each validates the WHOLE source value, items
        // included, against the source field's element shape before it returns the list, so an item that violates the shape fails at
        // that get (or earlier at the Input), never at the item read; (2) the one way the derived item shape could differ from what the
        // list was validated against (the get's itemShape differing from the source field's element shape) is refused by the validator,
        // and the runner re-validates every revision at admission, even one built without the revision check.
        var lenient = new JsonObjectShape([Scalar("sku", "string"), Scalar("qty", "integer", false)]);
        var strict = new JsonObjectShape([Scalar("sku", "string"), Scalar("qty", "integer")]);
        var graph = Graph(inputShape: new([Scalar("title", "string"), new("items", "Items", "array", true) { ElementShape = lenient }]), itemShape: strict);
        var agent = new RecordingAgent();
        var events = new List<ExecutionEvent>();
        var refusal = await Assert.ThrowsAsync<ArgumentException>(() => new WorkflowRunner(agents: agent).ExecuteWithOutcomeAsync(
            Guid.NewGuid(), WorkflowRevision.CreateProofOnly(graph, "mismatch"), """{"title":"t","items":[{"sku":"a"}]}""", null,
            evt => { lock (events) events.Add(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("object.get.source", refusal.Message, StringComparison.Ordinal);
        Assert.Empty(agent.Inputs);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.NodeCompleted);

        // With the shapes agreed, an item that is bad for that shape never gets past the list read.
        var matched = Graph(inputShape: new([Scalar("title", "string"), new("items", "Items", "array", true) { ElementShape = strict }]), itemShape: strict);
        var (_, _, matchedEvents) = await Run(matched, agent, """{"title":"t","items":[{"sku":"a","qty":1},{"sku":"b"}]}""");
        Assert.DoesNotContain(matchedEvents, evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "pick");
        Assert.Empty(agent.Inputs);
    }

    [Fact]
    public async Task A_shaped_output_canonicalizes_every_item_of_the_list_with_ordinal_keys()
    {
        var nodes = Sorted<NodeDefinition>([
            ("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json" }),
            ("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = Lines })]);
        var graph = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "list-output", "input", nodes,
            Sorted<ConnectionDefinition>([("v", new(new("input", "out"), new("output", "in"), "data"))]))
        {
            ExecutionConnections = Sorted<ConnectionDefinition>([("x", new(new("input", "then"), new("output", "execute"), "execution"))])
        };
        var (result, error, _) = await Run(graph, new RecordingAgent(), """{ "items": [ {"qty": -0, "sku": "z", "tags": ["b","a"]}, {"sku":"y","note":"n","qty":2} ], "title": "t" }""");
        Assert.Null(error);
        Assert.Equal("{\"items\":[{\"qty\":0,\"sku\":\"z\",\"tags\":[\"b\",\"a\"]},{\"note\":\"n\",\"qty\":2,\"sku\":\"y\"}],\"title\":\"t\"}", result!.Output);
        var (_, bad, badEvents) = await Run(graph, new RecordingAgent(), """{"title":"t","items":[{"sku":"z","qty":1},{"sku":"y","qty":"x"}]}""");
        Assert.NotNull(bad);
        Assert.Contains(badEvents, evt => evt.Data?.Contains("Field 'items[1].qty' must be an integer value.", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void The_for_each_contract_is_unchanged_pins_element_types_and_serialization()
    {
        var graph = Graph();
        var each = graph.Nodes["each"];
        Assert.Equal(["item", "index"], WorkflowPorts.ExplicitDataOutputs(each).Select(port => port.Id).ToArray());
        Assert.Equal("json", WorkflowPorts.ExplicitDataOutputs(each).First().DataType);
        Assert.Equal("array<json>", Assert.Single(WorkflowPorts.ExplicitDataInputs(each)).DataType);
        Assert.Equal(["execute", "feedback"], WorkflowPorts.ExplicitExecutionInputs(each).ToArray());
        foreach (var element in new[] { "string", "integer", "number", "boolean", "json" })
        {
            var typed = each with { ArrayElementType = element };
            Assert.Equal(WorkflowDataTypes.ArrayOf(element), Assert.Single(WorkflowPorts.ExplicitDataInputs(typed)).DataType);
            Assert.Equal(element, WorkflowPorts.ExplicitDataOutputs(typed).First().DataType);
        }
        // The node serializes with no new member: the item shape is derived and persisted nowhere.
        var text = WorkflowJson.Serialize(graph);
        using var document = System.Text.Json.JsonDocument.Parse(text);
        var members = document.RootElement.GetProperty("nodes").GetProperty("each").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["arrayElementType", "type", "typeVersion"], members);
    }
}
