using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Evidence attribution after a top-level For Each ends (Decision 0070, public gate review): nodes that run on the
/// `completed` path belong to the root scope, not to the last pass scope `each/N`. They used to inherit the last pass
/// frame, so a pure Input read after the loop resolved the loop item ("second") instead of the run input.
/// </summary>
public sealed class ForEachContinuationScopeTests
{
    private sealed class EchoAgent : IAgentNodeExecutor
    {
        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([new("fixture", "Fixture", "fixture", false)]);
        public Task<string> ExecuteAsync(NodeInvocationContext invocation, string input, CancellationToken cancellationToken = default) =>
            Task.FromResult("r:" + input);
    }

    /// <summary>Input → For Each over [first, second] (body: agent) → completed → Output whose data comes from the run Input.</summary>
    private static WorkflowDefinition Workflow(bool breakOnSecond)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("items", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"first\",\"second\"]") })
            .Add("each", new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String })
            .Add("body", new(NodeTypes.LoopBody, "1.0.0"))
            .Add("agent", new(NodeTypes.Agent, "1.0.0", Agent: new("fixture", null, "Process input", [])))
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("items-each", new(new("items", "out"), new("each", "array"), "data"))
            .Add("item-agent", new(new("each", "item"), new("agent", "in"), "data"))
            .Add("input-output", new(new("input", "out"), new("output", "in"), "data"));
        var execution = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("start", new(new("input", "then"), new("each", "execute"), "execution"))
            .Add("body-start", new(new("each", "body"), new("body", "execute"), "execution"))
            .Add("process", new(new("body", "then"), new("agent", "execute"), "execution"))
            .Add("return", new(new("agent", "out"), new("each", "feedback"), "execution"))
            .Add("complete", new(new("each", "completed"), new("output", "execute"), "execution"));
        if (breakOnSecond)
        {
            nodes = nodes
                .Add("cond", new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", "second") })
                .Add("break", new(NodeTypes.Break, "1.0.0"));
            data = data.Add("item-cond", new(new("each", "item"), new("cond", "in"), "data"));
            execution = execution.Remove("process")
                .Add("body-cond", new(new("body", "then"), new("cond", "execute"), "execution"))
                .Add("cond-break", new(new("cond", "true"), new("break", "execute"), "execution"))
                .Add("cond-agent", new(new("cond", "false"), new("agent", "execute"), "execution"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "for-each-continuation", "input", nodes, data)
        {
            ExecutionConnections = execution
        };
    }


    private static void AssertContinuationIsRootScoped(IReadOnlyList<ExecutionEvent> events, string runInput)
    {
        var stopped = events.Select((evt, index) => (evt, index)).Single(pair => pair.evt.Kind == ExecutionEventKinds.LoopStopped).index;
        var after = events.Skip(stopped + 1).ToArray();
        Assert.NotEmpty(after);
        // Everything after loop.stopped is the continuation: the outgoing For Each/Break completion, then the Output path.
        Assert.All(after.Where(evt => evt.NodeId is "output" or "input"), evt => Assert.Null(evt.ScopeId));
        Assert.All(after.Where(evt => evt.Kind == ExecutionEventKinds.ExecutionActivated), evt => Assert.Null(evt.ScopeId));
        var evaluated = Assert.Single(after, evt => evt.Kind == ExecutionEventKinds.DataEvaluated);
        Assert.Equal("input", evaluated.NodeId);
        Assert.Null(evaluated.ScopeId);
        Assert.Equal(runInput, JsonDocument.Parse(evaluated.Data!).RootElement.GetProperty("value").GetString());
        // Pass-scoped evidence from before the stop is untouched.
        Assert.Contains(events.Take(stopped), evt => evt.ScopeId == "each/2");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Continuation_nodes_after_a_top_level_for_each_record_in_the_root_scope_and_read_the_run_input(bool breakOnSecond)
    {
        var events = new List<ExecutionEvent>();
        var result = await new WorkflowRunner(agents: new EchoAgent()).ExecuteWithOutcomeAsync(Guid.NewGuid(),
            WorkflowRevision.Create(Workflow(breakOnSecond), "for-each-continuation"), "start", null,
            evt => { lock (events) events.Add(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.False(result.Failed);
        Assert.Equal("start", result.Output);
        AssertContinuationIsRootScoped(events, "start");
    }

    [Theory]
    [InlineData("file", false)]
    [InlineData("file", true)]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    public async Task Root_scoped_continuation_evidence_survives_store_reopen(string storeKind, bool breakOnSecond)
    {
        var directory = Path.Combine(Path.GetTempPath(), "vaw-foreach-continuation-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(Workflow(breakOnSecond), "for-each-continuation");
            IWorkflowRunStore Open() => storeKind == "sqlite"
                ? new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3"))
                : new FileRunJournal(Path.Combine(directory, "runs"));
            var store = Open();
            var created = store.Create(revision, "start");
            await new WorkflowRunner(agents: new EchoAgent()).ExecuteAsync(created.Header.RunId, revision, "start",
                evt => { store.Append(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(20));

            var snapshot = Open().Get(created.Header.RunId)!;

            Assert.Equal("completed", snapshot.Status);
            AssertContinuationIsRootScoped(snapshot.Events, "start");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
