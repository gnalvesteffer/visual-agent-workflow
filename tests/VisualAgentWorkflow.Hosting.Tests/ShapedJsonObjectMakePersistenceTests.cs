using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0082, 2026-12-03 ruling "Typed core.object.make reopened", gate (6): a make node and its shape survive the package, run dependency
/// closure, file journal and SQLite paths with an identical content hash, and the make evidence of a run round-trips through both stores.
/// </summary>
public sealed class ShapedJsonObjectMakePersistenceTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static readonly JsonObjectShape Person = new([
        new("name", "Name", "string", true),
        new("qty", "Quantity", "integer", true),
        new("tags", "Tags", "array", false) { Element = "string" }]);

    /// <summary>Input(text) → make.name, IntegerConstant → make.qty ; make → get(name) → Output.</summary>
    private static WorkflowDefinition Made() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "make-persist", "input",
        Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0")),
            ("qty", new NodeDefinition(NodeTypes.IntegerConstant, "1.0.0") { IntegerConstant = new(7) }),
            ("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Person }),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("name", "string") }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0"))),
        Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("make", "name"), "data")),
            ("b", new ConnectionDefinition(new("qty", "out"), new("make", "qty"), "data")),
            ("c", new ConnectionDefinition(new("make", "out"), new("get", "in"), "data")),
            ("d", new ConnectionDefinition(new("get", "out"), new("output", "in"), "data"))))
    {
        ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")))
    };

    private const string WorkflowHash = "175c415575b11986e99a9a92a991742d94e89f19eef47f919774824ca26752a5";

    private static void AssertSame(WorkflowDefinition actual, WorkflowDefinition original)
    {
        Assert.Equal(Person, actual.Nodes["make"].ObjectMake);
        Assert.Equal(["name", "qty", "tags"], actual.Nodes["make"].ObjectMake!.Fields.Select(field => field.Id).ToArray());
        Assert.Equal(original.Nodes["get"].ObjectGet, actual.Nodes["get"].ObjectGet);
        Assert.Equal(WorkflowJson.ComputeHash(original), WorkflowJson.ComputeHash(actual));
        WorkflowValidator.ThrowIfInvalid(actual);
    }

    [Fact]
    public void A_make_node_keeps_the_workflow_hash_through_package_closure_file_and_sqlite()
    {
        var original = Made();
        WorkflowValidator.ThrowIfInvalid(original);
        Assert.Equal(WorkflowHash, WorkflowJson.ComputeHash(original));
        AssertSame(WorkflowJson.Deserialize(WorkflowJson.Serialize(original)), original);
        AssertSame(WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(original)), original);
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(original, WorkflowLayout.Create(original)));
        AssertSame(package.Definition, original);
        Assert.Equal(WorkflowHash, WorkflowJson.ComputeHash(package.Definition));
        Assert.Contains("object-make-node", WorkflowRequiredFeatures.Of(package));
        Assert.Contains("object-make-shape", WorkflowRequiredFeatures.Of(package));
        Assert.Empty(WorkflowRunDependencyClosure.Create(original).Dependencies);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-make-fields-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(original, "make fields");
            var fileId = new FileRunJournal(Path.Combine(directory, "runs")).Create(revision, "{}").Header.RunId;
            var fromFile = new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId)!.Header.Definition;
            AssertSame(fromFile, original);
            Assert.Equal(WorkflowHash, WorkflowJson.ComputeHash(fromFile));
            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            var fromSqlite = new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId)!.Header.Definition;
            AssertSame(fromSqlite, original);
            Assert.Equal(WorkflowHash, WorkflowJson.ComputeHash(fromSqlite));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Make_run_evidence_round_trips_through_the_file_journal_and_sqlite_unchanged()
    {
        var revision = WorkflowRevision.Create(Made(), "make-run");
        var events = new List<ExecutionEvent>();
        var result = await new VisualAgentWorkflow.AgentFramework.WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(), revision,
            "Ada", null, evt => { events.Add(evt); return ValueTask.CompletedTask; });
        Assert.False(result.Failed);
        Assert.Equal("Ada", result.Output);
        var evidence = events.Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "make").Data;
        Assert.Contains("\"value\":{\"name\":\"Ada\",\"qty\":7}", evidence, StringComparison.Ordinal);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-make-evidence-" + Guid.NewGuid());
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
                .Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "make").Data);
            Assert.Equal(evidence, new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3")).Get(sqliteRun)!.Events
                .Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "make").Data);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }
}
