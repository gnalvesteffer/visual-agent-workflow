using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0082, 2026-12-05 ruling "Make inside function bodies", gate (4) and persistence: a workflow that pins a function whose body makes an
/// object keeps both content hashes through the package, run dependency closure, file journal and SQLite, and the call evidence (which records the
/// body make value) round-trips through both stores.
/// </summary>
public sealed class FunctionBodyObjectMakePersistenceTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static readonly JsonObjectShape Person = new([
        new("name", "Name", "string", true),
        new("qty", "Quantity", "integer", true),
        new("note", "Note", "string", false)]);

    /// <summary>name and qty wired to a body make; the optional note pin is unwired; the made object is the shaped json output.</summary>
    private static GraphFunctionDefinition MakeFunction() => new("person.make", 1, "Make person", "Assembles a person object.",
        Sorted(("name", new GraphFunctionPort("Name", "string")), ("qty", new GraphFunctionPort("Quantity", "integer"))),
        Sorted(("person", new GraphFunctionPort("Person", WorkflowDataTypes.Json) { Shape = Person })),
        Sorted(
            ("in-name", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "name" }),
            ("in-qty", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "qty" }),
            ("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Person }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "person" })),
        Sorted(
            ("w-name", new ConnectionDefinition(new("in-name", "out"), new("make", "name"), "data")),
            ("w-qty", new ConnectionDefinition(new("in-qty", "out"), new("make", "qty"), "data")),
            ("w-out", new ConnectionDefinition(new("make", "out"), new("output", "in"), "data"))));

    /// <summary>Input(text) → call.name, IntegerConstant → call.qty; call → get(name) → Output.</summary>
    private static WorkflowDefinition Calling()
    {
        var function = MakeFunction();
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "function-make-persist", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0")),
                ("qty", new NodeDefinition(NodeTypes.IntegerConstant, "1.0.0") { IntegerConstant = new(7) }),
                ("call", new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) }),
                ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("name", "string") }),
                ("output", new NodeDefinition(NodeTypes.Output, "1.0.0"))),
            Sorted(
                ("a", new ConnectionDefinition(new("input", "out"), new("call", "name"), "data")),
                ("b", new ConnectionDefinition(new("qty", "out"), new("call", "qty"), "data")),
                ("c", new ConnectionDefinition(new("call", "person"), new("get", "in"), "data")),
                ("d", new ConnectionDefinition(new("get", "out"), new("output", "in"), "data"))))
        {
            ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")))
        };
    }

    private const string FunctionHash = "8ed3ee93e1af5f7918df434d57614c524da1d8b80ddc909100b19b57094fd7c5";
    private const string WorkflowHash = "29df1a2e5be6a97856c8b037590231684994cc4150f1b038db7a67c88a7aecd7";

    private static void AssertSame(WorkflowDefinition actual)
    {
        var function = actual.Nodes["call"].GraphFunction!;
        Assert.Equal(MakeFunction().Nodes["make"].ObjectMake, function.Definition.Nodes["make"].ObjectMake);
        Assert.Equal(FunctionHash, GraphFunctionJson.ComputeHash(function.Definition));
        Assert.Equal(FunctionHash, function.ContentHash);
        Assert.Equal(WorkflowHash, WorkflowJson.ComputeHash(actual));
        WorkflowValidator.ThrowIfInvalid(actual);
    }

    [Fact]
    public void A_function_with_a_body_make_keeps_both_hashes_through_package_closure_file_and_sqlite()
    {
        var original = Calling();
        WorkflowValidator.ThrowIfInvalid(original);
        AssertSame(original);
        AssertSame(WorkflowJson.Deserialize(WorkflowJson.Serialize(original)));
        AssertSame(WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(original)));
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(original, WorkflowLayout.Create(original)));
        AssertSame(package.Definition);
        Assert.Contains("object-make-node", WorkflowRequiredFeatures.Of(package));
        Assert.Contains("object-make-shape", WorkflowRequiredFeatures.Of(package));
        Assert.Contains("shaped-json-function-ports", WorkflowRequiredFeatures.Of(package));
        Assert.Contains(WorkflowRunDependencyClosure.Create(original).Dependencies, dependency => dependency.ToString()!.Contains("person.make", StringComparison.Ordinal));

        var directory = Path.Combine(Path.GetTempPath(), "vaw-fn-make-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(original, "function make");
            var fileId = new FileRunJournal(Path.Combine(directory, "runs")).Create(revision, "{}").Header.RunId;
            AssertSame(new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId)!.Header.Definition);
            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            AssertSame(new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId)!.Header.Definition);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Body_make_call_evidence_round_trips_through_the_file_journal_and_sqlite_unchanged()
    {
        var revision = WorkflowRevision.Create(Calling(), "function-make-run");
        var events = new List<ExecutionEvent>();
        var result = await new VisualAgentWorkflow.AgentFramework.WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(), revision,
            "Ada", null, evt => { events.Add(evt); return ValueTask.CompletedTask; });
        Assert.False(result.Failed);
        Assert.Equal("Ada", result.Output);
        var evidence = events.Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "call").Data;
        using (var document = System.Text.Json.JsonDocument.Parse(evidence!))
            Assert.Equal("{\"name\":\"Ada\",\"qty\":7}", document.RootElement.GetProperty("function").GetProperty("evaluatedValues").EnumerateArray()
                .Single(value => value.GetProperty("nodeId").GetString() == "make").GetProperty("value").GetString());

        var directory = Path.Combine(Path.GetTempPath(), "vaw-fn-make-evidence-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var file = new FileRunJournal(Path.Combine(directory, "runs"));
            var fileRun = file.Create(revision, "{}").Header.RunId;
            var sqlite = new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3"));
            var sqliteRun = sqlite.Create(revision, "{}").Header.RunId;
            foreach (var evt in events)
            {
                file.Append(evt with { RunId = fileRun, RevisionId = revision.RevisionId });
                sqlite.Append(evt with { RunId = sqliteRun, RevisionId = revision.RevisionId });
            }
            Assert.Equal(evidence, new FileRunJournal(Path.Combine(directory, "runs")).Get(fileRun)!.Events
                .Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "call").Data);
            Assert.Equal(evidence, new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3")).Get(sqliteRun)!.Events
                .Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "call").Data);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }
}
