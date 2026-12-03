using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;
using VisualAgentWorkflow.Hosting;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Worked example and contract pins for accumulating results across For Each passes (Decision 0070, public gate review):
/// there is no automatic collection and no typed results pin; a body appends to a run-scoped array variable and the path
/// after <c>completed</c> reads it. What <c>completed</c> itself carries is the execution message only.
/// </summary>
public sealed class ForEachAccumulationTests
{
    private sealed class EchoAgent : IAgentNodeExecutor
    {
        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([new("fixture", "Fixture", "fixture", false)]);
        public Task<string> ExecuteAsync(NodeInvocationContext invocation, string input, CancellationToken cancellationToken = default) =>
            Task.FromResult("r:" + input);
    }

    internal static WorkflowDefinition Accumulating(bool summary, string itemsJson = "[\"a\",\"b\",\"c\"]", bool breakOnB = false)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("items", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, itemsJson) })
            .Add("each", new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String })
            .Add("body", new(NodeTypes.LoopBody, "1.0.0"))
            .Add("agent", new(NodeTypes.Agent, "1.0.0", Agent: new("fixture", null, "Process input", [])))
            .Add("get", new(NodeTypes.VariableGet, "1.0.0") { VariableId = "results", OutputDataType = "array<string>" })
            .Add("append", new(NodeTypes.ArrayAppend, "1.0.0") { ArrayElementType = WorkflowDataTypes.String })
            .Add("set", new(NodeTypes.VariableSet, "1.0.0") { VariableId = "results", InputDataType = "array<string>" })
            .Add("final-get", new(NodeTypes.VariableGet, "1.0.0") { VariableId = "results", OutputDataType = "array<string>" })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = summary ? WorkflowDataTypes.String : "array<string>" });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("items-each", new(new("items", "out"), new("each", "array"), "data"))
            .Add("item-agent", new(new("each", "item"), new("agent", "in"), "data"))
            .Add("get-append", new(new("get", "out"), new("append", "array"), "data"))
            .Add("agent-append", new(new("agent", "out"), new("append", "item"), "data"))
            .Add("append-set", new(new("append", "out"), new("set", "value"), "data"));
        if (summary)
        {
            nodes = nodes
                .Add("length", new(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = WorkflowDataTypes.String })
                .Add("format", new(NodeTypes.IntegerToString, "1.0.0"))
                .Add("prefix", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("processed ") })
                .Add("text", new(NodeTypes.TextConcat, "1.0.0"));
            data = data
                .Add("final-length", new(new("final-get", "out"), new("length", "in"), "data"))
                .Add("length-format", new(new("length", "out"), new("format", "in"), "data"))
                .Add("prefix-text", new(new("prefix", "out"), new("text", "left"), "data"))
                .Add("format-text", new(new("format", "out"), new("text", "right"), "data"))
                .Add("text-output", new(new("text", "out"), new("output", "in"), "data"));
        }
        else data = data.Add("final-output", new(new("final-get", "out"), new("output", "in"), "data"));
        var execution = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("start", new(new("input", "then"), new("each", "execute"), "execution"))
            .Add("body-start", new(new("each", "body"), new("body", "execute"), "execution"))
            .Add("process", new(new("body", "then"), new("agent", "execute"), "execution"))
            .Add("agent-get", new(new("agent", "out"), new("get", "execute"), "execution"))
            .Add("get-set", new(new("get", "then"), new("set", "execute"), "execution"))
            .Add("return", new(new("set", "then"), new("each", "feedback"), "execution"))
            .Add("complete", new(new("each", "completed"), new("final-get", "execute"), "execution"))
            .Add("final-output-exec", new(new("final-get", "then"), new("output", "execute"), "execution"));
        if (breakOnB)
        {
            nodes = nodes
                .Add("cond", new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", "b") })
                .Add("break", new(NodeTypes.Break, "1.0.0"));
            data = data.Add("agent-cond-data", new(new("agent", "out"), new("cond", "in"), "data"));
            execution = execution
                .SetItem("agent-get", new(new("cond", "false"), new("get", "execute"), "execution"))
                .Add("agent-cond", new(new("agent", "out"), new("cond", "execute"), "execution"))
                .Add("cond-break", new(new("cond", "true"), new("break", "execute"), "execution"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "for-each-accumulate", "input", nodes, data)
        {
            Variables = ImmutableSortedDictionary<string, WorkflowVariableDefinition>.Empty
                .Add("results", new("Results", "[]") { Type = "array<string>" }),
            ExecutionConnections = execution
        };
    }

    private static async Task<(WorkflowExecutionResult Result, List<ExecutionEvent> Events)> RunAsync(
        WorkflowDefinition definition, Action<ExecutionEvent>? sink = null)
    {
        WorkflowValidator.ThrowIfInvalid(definition);
        var events = new List<ExecutionEvent>();
        var result = await new WorkflowRunner(agents: new EchoAgent()).ExecuteWithOutcomeAsync(Guid.NewGuid(),
            WorkflowRevision.Create(definition, "for-each-accumulate"), "start", null, evt =>
            {
                lock (events) events.Add(evt);
                sink?.Invoke(evt);
                return ValueTask.CompletedTask;
            }).WaitAsync(TimeSpan.FromSeconds(20));
        return (result, events);
    }

    [Fact]
    public async Task A_for_each_body_appends_each_result_to_an_array_variable_and_the_completed_path_reads_all_of_them()
    {
        var (result, events) = await RunAsync(Accumulating(summary: true));

        Assert.False(result.Failed);
        Assert.Equal("processed 3", result.Output);
        lock (events)
        {
            var writes = events.Where(evt => evt.Kind == ExecutionEventKinds.VariableWritten).ToArray();
            Assert.Equal(3, writes.Length);
            Assert.Equal(["[\"r:a\"]", "[\"r:a\",\"r:b\"]", "[\"r:a\",\"r:b\",\"r:c\"]"],
                writes.Select(evt => JsonDocument.Parse(evt.Data!).RootElement.GetProperty("value").GetRawText()));
            // The variable read after completed sees every pass's append, in item order.
            var finalRead = events.Last(evt => evt.Kind == ExecutionEventKinds.VariableRead && evt.NodeId == "final-get");
            Assert.Equal("[\"r:a\",\"r:b\",\"r:c\"]", JsonDocument.Parse(finalRead.Data!).RootElement.GetProperty("value").GetRawText());
            Assert.True(VariableEvidence.TryReconstructPlayback(events, out var playback));
            Assert.Equal("[\"r:a\",\"r:b\",\"r:c\"]", playback!.Values["results"].Value);
        }
    }

    [Fact]
    public async Task The_array_variable_itself_can_be_the_run_output()
    {
        var (result, _) = await RunAsync(Accumulating(summary: false));

        Assert.False(result.Failed);
        Assert.Equal("[\"r:a\",\"r:b\",\"r:c\"]", result.Output);
    }

    [Fact]
    public async Task A_break_keeps_the_results_appended_before_it_and_the_completed_path_reads_them()
    {
        var (result, events) = await RunAsync(Accumulating(summary: false, breakOnB: true));

        Assert.False(result.Failed);
        Assert.Equal("[\"r:a\"]", result.Output);
        lock (events) Assert.Contains("\"reason\":\"break\"", Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.LoopStopped).Data);
    }

    [Fact]
    public async Task An_empty_array_leaves_the_variable_at_its_default_for_the_completed_path()
    {
        var (result, events) = await RunAsync(Accumulating(summary: false, itemsJson: "[]"));

        Assert.False(result.Failed);
        Assert.Equal("[]", result.Output);
        lock (events) Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.VariableWritten);
    }

    /// <summary>
    /// Characterization (Decision 0070, public gate review): `completed` is an execution continuation. The message text
    /// that reaches the next node is the last pass's feedback message (or the Break node's incoming message, or the For
    /// Each's own incoming message for an empty array). It is a plain string, there is no typed results pin, and no data
    /// from earlier passes travels on it; collect with an array variable instead.
    /// </summary>
    [Theory]
    [InlineData("[\"a\",\"b\",\"c\"]", false, "r:c")]
    [InlineData("[\"a\",\"b\",\"c\"]", true, "r:b")]
    [InlineData("[]", false, "start")]
    public async Task The_message_carried_by_completed_is_the_last_execution_message_not_a_collection(string items, bool breakOnB, string carried)
    {
        var (_, events) = await RunAsync(Accumulating(summary: false, itemsJson: items, breakOnB: breakOnB));

        lock (events)
        {
            var stopped = events.Single(evt => evt.Kind == ExecutionEventKinds.LoopStopped);
            Assert.Equal(breakOnB ? "break" : "array-exhausted", JsonDocument.Parse(stopped.Data!).RootElement.GetProperty("reason").GetString());
            Assert.Contains(events, evt => evt.Kind == ExecutionEventKinds.NodeCompleted &&
                (breakOnB ? evt.NodeId == "break" && evt.Data == carried : evt.NodeId == "each" && evt.Data!.Contains("\"port\":\"completed\"")));
            var next = events.Single(evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.NodeId == "final-get");
            Assert.Equal(carried, next.Data);
            Assert.Equal(carried, events.Single(evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.NodeId == "output").Data);
        }
    }

    [Theory]
    [InlineData("file")]
    [InlineData("sqlite")]
    public async Task The_accumulated_array_and_summary_survive_store_reopen(string storeKind)
    {
        var directory = Path.Combine(Path.GetTempPath(), "vaw-foreach-accumulate-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var definition = Accumulating(summary: true);
            var revision = WorkflowRevision.Create(definition, "for-each-accumulate");
            IWorkflowRunStore Open() => storeKind == "sqlite"
                ? new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3"))
                : new FileRunJournal(Path.Combine(directory, "runs"));
            var store = Open();
            var created = store.Create(revision, "start");
            await new WorkflowRunner(agents: new EchoAgent()).ExecuteAsync(created.Header.RunId, revision, "start",
                evt => { store.Append(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(20));

            var snapshot = Open().Get(created.Header.RunId)!;

            Assert.Equal("completed", snapshot.Status);
            Assert.Equal("processed 3", snapshot.Events[^1].Data);
            Assert.True(VariableEvidence.TryReconstructPlayback(snapshot.Events, out var playback));
            Assert.Equal("[\"r:a\",\"r:b\",\"r:c\"]", playback!.Values["results"].Value);
            Assert.Equal(snapshot.Events.Select((_, index) => (long)index + 1), snapshot.Events.Select(evt => evt.Sequence));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
