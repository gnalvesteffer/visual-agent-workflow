using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, "Atomic shared reservation" open item 1 (increment B of the For Each public-gate plan). Every For Each
/// item activation draws one per-owner activation and one run-wide body pass in ONE atomic reservation, so the run-wide
/// pass pool is the one pool that binds. These are labelled CHARACTERIZATION tests: the investigation found no gap (the
/// per-owner activation cap is the graph-derived bound, which a pass pool of at most 1,024 always reaches first), so
/// nothing in the runtime changed. They pin, through the real For Each executor, that concurrent sibling iterators (two
/// Sequence outputs calling pinned children) and a child run reached from a parent For Each body exhaust the one pool
/// exactly: admitted passes equal the pool size, the over-budget pass fails closed with the existing message and
/// records nothing, and no pass is charged twice or not at all.
/// A For Each cannot sit in a Fork branch (the validator rejects loops with parallel regions outside a loop body and a
/// Fork in any workflow with two loops), so the production concurrency is Sequence outputs plus child runs.
/// </summary>
public sealed class ForEachSharedActivationPoolTests
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    private const string PoolMessage = "aggregate Loop body-pass limit (1024)";

    private sealed class EchoAgent : IAgentNodeExecutor
    {
        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([new("fixture", "Fixture", "fixture", false)]);

        public Task<string> ExecuteAsync(NodeInvocationContext invocation, string input,
            CancellationToken cancellationToken = default) => Task.FromResult(input);
    }

    private static ConnectionDefinition Execution(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "execution");

    private static ConnectionDefinition Data(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "data");

    private static string ItemsJson(int count) => JsonSerializer.Serialize(Enumerable.Range(0, count).Select(index => $"i{index}"));

    /// <summary>Input to For Each over a constant array of <paramref name="count"/> items; body is one Agent; completed to Output.</summary>
    private static WorkflowDefinition ForEachChild(string workflowId, int count, int inner = 0) => inner == 0 ? FlatChild(workflowId, count) : NestedChild(workflowId, count, inner);

    /// <summary>Outer For Each of <paramref name="count"/> items; each pass runs an inner For Each of <paramref name="inner"/> items: count x (1 + inner) passes.</summary>
    private static WorkflowDefinition NestedChild(string workflowId, int count, int inner)
    {
        var flat = FlatChild(workflowId, count);
        var nodes = flat.Nodes.ToBuilder();
        nodes["inner-items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, ItemsJson(inner)) };
        nodes["inner"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String };
        nodes["inner-body"] = new(NodeTypes.LoopBody, "1.0.0");
        var data = flat.Connections.ToBuilder();
        data["inner-array"] = Data("inner-items", "out", "inner", "array");
        data["item-agent"] = Data("inner", "item", "agent", "in");
        var execution = flat.ExecutionConnections!.ToBuilder();
        execution["enter-inner"] = Execution("body", "then", "inner", "execute");
        execution["inner-start"] = Execution("inner", "body", "inner-body", "execute");
        execution["process"] = Execution("inner-body", "then", "agent", "execute");
        execution["return"] = Execution("inner", "completed", "each", "feedback");
        execution["inner-return"] = Execution("agent", "out", "inner", "feedback");
        return flat with { Nodes = nodes.ToImmutable(), Connections = data.ToImmutable(), ExecutionConnections = execution.ToImmutable() };
    }

    private static WorkflowDefinition FlatChild(string workflowId, int count) => new(
        WorkflowSchemaVersions.UnifiedWorkflowGraph, workflowId, "input",
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, ItemsJson(count)) },
            ["each"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String },
            ["body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["agent"] = new(NodeTypes.Agent, "1.0.0", Agent: new("fixture", null, "Process input", [])),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        }.ToImmutableSortedDictionary(),
        new Dictionary<string, ConnectionDefinition>
        {
            ["items-each"] = Data("items", "out", "each", "array"),
            ["item-agent"] = Data("each", "item", "agent", "in"),
            ["result"] = Data("agent", "out", "output", "in")
        }.ToImmutableSortedDictionary())
    {
        ExecutionConnections = new Dictionary<string, ConnectionDefinition>
        {
            ["start"] = Execution("input", "then", "each", "execute"),
            ["body-start"] = Execution("each", "body", "body", "execute"),
            ["process"] = Execution("body", "then", "agent", "execute"),
            ["return"] = Execution("agent", "out", "each", "feedback"),
            ["complete"] = Execution("each", "completed", "output", "execute")
        }.ToImmutableSortedDictionary()
    };

    private static NodeDefinition Call(WorkflowRevision child) => new(NodeTypes.WorkflowCall, "1.0.0")
    {
        WorkflowCall = new(child.Definition.WorkflowId, child.RevisionId, 1, child.ContentHash, child.Definition)
    };

    /// <summary>Two concurrent Sequence outputs, each calling its own pinned child (each child runs its own For Each).</summary>
    private static WorkflowDefinition SiblingParent(string id, WorkflowRevision first, WorkflowRevision second) => new(
        WorkflowSchemaVersions.UnifiedWorkflowGraph, id, "input",
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("call", "First"), new("sibling", "Second")]) },
            ["call"] = Call(first),
            ["sibling"] = Call(second),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        }.ToImmutableSortedDictionary(),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
    {
        ExecutionConnections = new Dictionary<string, ConnectionDefinition>
        {
            ["input-sequence"] = Execution("input", "then", "sequence", "execute"),
            ["sequence-call"] = Execution("sequence", "then.call", "call", "execute"),
            ["call-output"] = Execution("call", "out", "output", "execute"),
            ["sequence-sibling"] = Execution("sequence", "then.sibling", "sibling", "execute"),
            ["sibling-output"] = Execution("sibling", "out", "output", "execute")
        }.ToImmutableSortedDictionary()
    };

    /// <summary>A parent For Each over <paramref name="count"/> items whose body calls the pinned child once per pass.</summary>
    private static WorkflowDefinition LoopCallParent(string id, int count, WorkflowRevision child) => new(
        WorkflowSchemaVersions.UnifiedWorkflowGraph, id, "input",
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, ItemsJson(count)) },
            ["each"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String },
            ["body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["call"] = Call(child),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        }.ToImmutableSortedDictionary(),
        new Dictionary<string, ConnectionDefinition>
        {
            ["items-each"] = Data("items", "out", "each", "array"),
            ["item-call"] = Data("each", "item", "call", "in"),
            ["result"] = Data("call", "out", "output", "in")
        }.ToImmutableSortedDictionary())
    {
        ExecutionConnections = new Dictionary<string, ConnectionDefinition>
        {
            ["start"] = Execution("input", "then", "each", "execute"),
            ["body-start"] = Execution("each", "body", "body", "execute"),
            ["process"] = Execution("body", "then", "call", "execute"),
            ["return"] = Execution("call", "out", "each", "feedback"),
            ["complete"] = Execution("each", "completed", "output", "execute")
        }.ToImmutableSortedDictionary()
    };

    private static WorkflowRevision Revision(WorkflowDefinition definition) => WorkflowRevision.Create(definition, "test");

    private static WorkflowDefinition Siblings(string id, int first, int second, int firstInner = 0, int secondInner = 0) => SiblingParent(id,
        Revision(ForEachChild(id + "-a", first, firstInner)), Revision(ForEachChild(id + "-b", second, secondInner)));

    private static WorkflowDefinition NestedCall(string id, int outer, int inner, int innerInner = 0) =>
        LoopCallParent(id, outer, Revision(ForEachChild(id + "-child", inner, innerInner)));

    private sealed record Observed(WorkflowExecutionResult? Result, Exception? Failure, ExecutionEvent[] Events,
        WorkflowRunner.StructuredActivationFrameOwner[] FrameOwners, WorkflowRunBudget? Budget)
    {
        public int Started => Events.Count(evt => evt.Kind == ExecutionEventKinds.LoopIterationStarted);
        public int BodyPasses => Budget!.Reservation.BodyPassesUsed;
        public long OwnerActivations => FrameOwners.Sum(owner => owner.LoopActivations);
    }

    /// <summary>Runs through the real executors with a run-wide pass pool of <paramref name="pool"/> (null: the default 1,024).</summary>
    private static async Task<Observed> RunAsync(WorkflowDefinition definition, int? pool = null, Action<ExecutionEvent>? sink = null)
    {
        var revision = WorkflowRevision.Create(WorkflowJson.Deserialize(WorkflowJson.Serialize(definition)), "shared-pool");
        var events = new ConcurrentQueue<ExecutionEvent>();
        var owners = new List<WorkflowRunner.StructuredActivationFrameOwner>();
        ValueTask Record(ExecutionEvent evt) { events.Enqueue(evt); sink?.Invoke(evt); return ValueTask.CompletedTask; }
        WorkflowExecutionResult? result = null;
        Exception? failure = null;
        try
        {
            var runner = new WorkflowRunner(agents: new EchoAgent());
            result = await (pool is { } limit
                ? runner.ExecuteWithLoopBudgetsProofAsync(Guid.NewGuid(), revision, "start", limit, 65_536, Record,
                    frameOwnerProbe: owner => { lock (owners) owners.Add(owner); })
                : runner.ExecuteWithProductionDispatchAdmissionProofAsync(Guid.NewGuid(), revision, "start", _ => { }, Record,
                    frameOwnerProbe: owner => { lock (owners) owners.Add(owner); })).WaitAsync(Window);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        lock (owners) return new(result, failure, events.ToArray(), [.. owners], owners.FirstOrDefault()?.RunBudget);
    }

    private static string Chain(Exception? exception)
    {
        var parts = new List<string>();
        for (; exception is not null; exception = exception.InnerException)
            parts.Add($"{exception.GetType().Name}: {exception.Message}");
        return string.Join(" <- ", parts);
    }

    private static void AssertExhaustedExactly(Observed run, int pool = 1024, string message = PoolMessage)
    {
        Assert.NotNull(run.Failure);
        Assert.Null(run.Result);
        Assert.Contains(message, Chain(run.Failure), StringComparison.Ordinal);
        Assert.True(run.BodyPasses == pool, Chain(run.Failure));
        // The over-budget pass fails closed: it draws nothing and records no iteration-started event.
        Assert.Equal(pool, run.BodyPasses);
        Assert.Equal(pool, run.Started);
        // One started event per drawn pass: nothing double-charged, nothing drawn without a pass or leaked by the refusal.
        Assert.Equal(pool, run.Events.Count(evt => evt.Kind == ExecutionEventKinds.LoopIterationStarted));
        Assert.Single(run.Events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Failed);
        Assert.DoesNotContain(run.Events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Completed);
    }

    [Fact]
    public async Task Characterization_two_concurrent_sibling_for_each_children_that_exactly_fit_the_pool_complete_and_use_it_fully()
    {
        // 16 x (1 + 31) = 512 passes per child: two children exactly fill the 1,024 pool.
        var run = await RunAsync(Siblings("sibling-fit", 16, 16, 31, 31));

        Assert.True(run.Failure is null, Chain(run.Failure));
        Assert.False(run.Result!.Failed);
        Assert.Equal(1024, run.BodyPasses);
        Assert.Equal(1024, run.Started);
        Assert.Equal(1024, run.Events.Count(evt => evt.Kind == ExecutionEventKinds.LoopIterationCompleted));
    }

    [Fact]
    public async Task Characterization_two_concurrent_sibling_for_each_children_one_pass_over_the_pool_fail_closed_at_exactly_the_pool_size()
    {
        // 512 + 513 (19 x (1 + 26)) = 1,025: exactly one pass over.
        var run = await RunAsync(Siblings("sibling-over", 16, 19, 31, 26));

        AssertExhaustedExactly(run);
        // Both children really drew before the refusal: each child's iteration scopes appear.
        Assert.Contains(run.Events, evt => evt.Kind == ExecutionEventKinds.LoopIterationStarted && evt.ScopeId!.StartsWith("call/", StringComparison.Ordinal));
        Assert.Contains(run.Events, evt => evt.Kind == ExecutionEventKinds.LoopIterationStarted && evt.ScopeId!.StartsWith("sibling/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Characterization_a_for_each_in_a_called_child_draws_from_the_pool_that_the_parent_for_each_already_used()
    {
        // Parent 4 passes; each call runs a child of 5 x (1 + 50) = 255 passes: 4 + 4 x 255 = 1,024, exactly the pool.
        var fit = await RunAsync(NestedCall("call-fit", 4, 5, 50));
        Assert.True(fit.Failure is null, Chain(fit.Failure));
        Assert.Equal(1024, fit.BodyPasses);
        Assert.Equal(4, fit.OwnerActivations); // the root owner counts only the parent's own passes
        Assert.Equal(1024, fit.Started);

        // 5 parent passes x (1 + 4 x (1 + 50) = 204) = 1,025: exactly one pass over; it is refused and records nothing.
        var over = await RunAsync(NestedCall("call-over", 5, 4, 50));
        AssertExhaustedExactly(over);
        // The parent's own For Each counted its passes in its own account, the children in theirs, all against one pool.
        Assert.Equal(5, over.OwnerActivations);
    }

    [Fact]
    public async Task Characterization_a_small_run_wide_pool_is_shared_by_sibling_children_and_the_refusal_keeps_the_existing_message()
    {
        var run = await RunAsync(Siblings("sibling-small", 5, 5), pool: 9);

        AssertExhaustedExactly(run, pool: 9);
    }

    [Fact]
    public async Task Concurrent_sibling_for_each_exhaustion_is_atomic_across_many_races()
    {
        // Each child alone fits (5 <= 7) but together they need 10 of 7: whichever child wins each draw, exactly 7 passes
        // are admitted, exactly 7 recorded, the other 3 refused, repeated to expose any lost or doubled draw.
        for (var iteration = 0; iteration < 150; iteration++)
        {
            var run = await RunAsync(Siblings("sibling-race", 5, 5), pool: 7);
            AssertExhaustedExactly(run, pool: 7);
        }
        // An exact fit under the same race always completes with the pool fully used.
        for (var iteration = 0; iteration < 150; iteration++)
        {
            var run = await RunAsync(Siblings("sibling-race-fit", 5, 5), pool: 10);
            Assert.True(run.Failure is null, Chain(run.Failure));
            Assert.Equal(10, run.BodyPasses);
            Assert.Equal(10, run.Started);
        }
    }

    public static TheoryData<bool> Stores => new() { false, true };

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task A_pool_exhausted_run_settles_as_failed_in_the_file_journal_and_sqlite_store(bool sqlite)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"vaw-shared-pool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var definition = Siblings("settle", 5, 5);
            var revision = WorkflowRevision.Create(WorkflowJson.Deserialize(WorkflowJson.Serialize(definition)), "settle");
            IWorkflowRunStore store = sqlite
                ? new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3"))
                : new FileRunJournal(directory);
            var runId = store.Create(revision, "start").Header.RunId;
            var gate = new object();
            ValueTask Persist(ExecutionEvent evt)
            {
                lock (gate) store.Append(runId, evt.Sequence - 1, [evt]);
                return ValueTask.CompletedTask;
            }

            var failure = await Record.ExceptionAsync(() => new WorkflowRunner(agents: new EchoAgent())
                .ExecuteWithLoopBudgetsProofAsync(runId, revision, "start", 7, 65_536, Persist).WaitAsync(Window));
            Assert.Contains("aggregate Loop body-pass limit", Chain(failure), StringComparison.Ordinal);

            var reopened = (sqlite
                ? new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3")) as IWorkflowRunStore
                : new FileRunJournal(directory)).Get(runId)!;
            Assert.Equal("failed", reopened.Status);
            Assert.Equal(Enumerable.Range(1, reopened.Events.Length).Select(value => (long)value),
                reopened.Events.Select(evt => evt.Sequence));
            Assert.Equal(7, reopened.Events.Count(evt => evt.Kind == ExecutionEventKinds.LoopIterationStarted));
            Assert.Single(reopened.Events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Failed);
            Assert.Equal(RunRecoveryDisposition.Terminal, WorkflowRunReconciliation.Assess(reopened, null).Disposition);
            Assert.Equal(0, WorkflowWorkEvidence.Read(reopened).TotalUnresolvedWork);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }
}
