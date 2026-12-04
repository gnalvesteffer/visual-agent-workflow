using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Decision 0082 arrays of objects (2026-12-03 ruling), gate 2 persistence: an element shape and a get item shape survive every persistence path with an identical content hash.</summary>
public sealed class ShapedJsonArrayOfObjectsPersistenceTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static readonly JsonObjectShape Element = new([
        new("sku", "SKU", "string", true),
        new("qty", "Quantity", "integer", true),
        new("tags", "Tags", "array", false) { Element = "string" }]);

    private static readonly JsonObjectShape Lines = new([
        new("title", "Title", "string", true),
        new("items", "Items", "array", true) { ElementShape = Element }]);

    /// <summary>Input(list shape) → get(items, itemShape) → ArrayLength(json) → IntegerToString → Output.</summary>
    private static WorkflowDefinition Shaped() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "list-persist", "input",
        Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Lines }),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("items", "array<json>") { ItemShape = Element } }),
            ("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "json" }),
            ("text", new NodeDefinition(NodeTypes.IntegerToString, "1.0.0")),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0"))),
        Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("get", "in"), "data")),
            ("b", new ConnectionDefinition(new("get", "out"), new("length", "in"), "data")),
            ("c", new ConnectionDefinition(new("length", "out"), new("text", "in"), "data")),
            ("d", new ConnectionDefinition(new("text", "out"), new("output", "in"), "data"))))
    {
        ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")))
    };

    private const string WorkflowHash = "724aa3731329496cc651b3aa36468893d3c2da47ba0888ea0ad17bbcd620cc0a";

    private static void AssertSame(WorkflowDefinition actual, WorkflowDefinition original)
    {
        Assert.Equal(Lines, actual.Nodes["input"].InputShape);
        var items = actual.Nodes["input"].InputShape!.Fields[1];
        Assert.Equal(("array", null), (items.Type, items.Element));
        Assert.Equal(["sku", "qty", "tags"], items.ElementShape!.Fields.Select(field => field.Id).ToArray());
        Assert.Equal(original.Nodes["get"].ObjectGet, actual.Nodes["get"].ObjectGet);
        Assert.Equal(Element, actual.Nodes["get"].ObjectGet!.ItemShape);
        Assert.Equal(WorkflowJson.ComputeHash(original), WorkflowJson.ComputeHash(actual));
        WorkflowValidator.ThrowIfInvalid(actual);
    }

    [Fact]
    public void A_list_shape_and_an_item_shape_keep_the_workflow_hash_through_package_closure_file_and_sqlite()
    {
        var original = Shaped();
        WorkflowValidator.ThrowIfInvalid(original);
        Assert.Equal(WorkflowHash, WorkflowJson.ComputeHash(original));
        AssertSame(WorkflowJson.Deserialize(WorkflowJson.Serialize(original)), original);
        AssertSame(WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(original)), original);
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(original, WorkflowLayout.Create(original)));
        AssertSame(package.Definition, original);
        Assert.Equal(WorkflowHash, WorkflowJson.ComputeHash(package.Definition));
        Assert.Contains("shaped-json-array-of-objects", WorkflowRequiredFeatures.Of(package));
        Assert.Empty(WorkflowRunDependencyClosure.Create(original).Dependencies);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-list-fields-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(original, "list fields");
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
    public async Task List_run_evidence_round_trips_through_the_file_journal_and_sqlite_unchanged()
    {
        var revision = WorkflowRevision.Create(Shaped(), "list-run");
        var events = new List<ExecutionEvent>();
        var result = await new VisualAgentWorkflow.AgentFramework.WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(), revision,
            "{ \"title\": \"t\", \"items\": [ {\"qty\": 1, \"sku\": \"a\"}, {\"sku\": \"b\", \"qty\": 2, \"tags\": [\"x\"]} ] }", null, evt => { events.Add(evt); return ValueTask.CompletedTask; });
        Assert.False(result.Failed);
        Assert.Equal("2", result.Output);
        var evidence = events.Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "get").Data;
        Assert.Contains("\"value\":[{", evidence, StringComparison.Ordinal);
        Assert.Contains("\"sku\":\"b\"", evidence, StringComparison.Ordinal);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-list-evidence-" + Guid.NewGuid());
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
                .Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "get").Data);
            Assert.Equal(evidence, new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3")).Get(sqliteRun)!.Events
                .Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "get").Data);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }
}
