using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Decision 0082 nested object fields (2026-12-03 ruling), increment 3: a nested shape and a get path survive every persistence path with an identical content hash.</summary>
public sealed class ShapedJsonNestedPersistenceTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static readonly JsonObjectShape Basket = new([
        new("customer", "Customer", "object", true) { Shape = new([
            new("name", "Name", "string", true),
            new("tags", "Tags", "array", true) { Element = "string" }]) },
        new("note", "Note", "string", false)]);

    private const string FunctionHash = "c36ebfc3d76f316ed84729f47e09336a28f19d0be8d036d28e4aac76eb02adac";

    private static GraphFunctionDefinition Passthrough() => new("order.nested-passthrough", 1, "Pass tags", "Returns the order unchanged.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = Basket })),
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = Basket })),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order" })),
        Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))));

    private static WorkflowDefinition Shaped()
    {
        var function = Passthrough();
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "nested-persist", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Basket }),
                ("call", new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) }),
                ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("customer", "array<string>") { Path = ["tags"] } }),
                ("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" }),
                ("text", new NodeDefinition(NodeTypes.IntegerToString, "1.0.0")),
                ("output", new NodeDefinition(NodeTypes.Output, "1.0.0"))),
            Sorted(
                ("a", new ConnectionDefinition(new("input", "out"), new("call", "order"), "data")),
                ("b", new ConnectionDefinition(new("call", "order"), new("get", "in"), "data")),
                ("c", new ConnectionDefinition(new("get", "out"), new("length", "in"), "data")),
                ("d", new ConnectionDefinition(new("length", "out"), new("text", "in"), "data")),
                ("e", new ConnectionDefinition(new("text", "out"), new("output", "in"), "data"))))
        {
            ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")))
        };
    }

    private static void AssertSame(WorkflowDefinition actual, WorkflowDefinition original)
    {
        Assert.Equal(Basket, actual.Nodes["input"].InputShape);
        Assert.Equal("tags", actual.Nodes["input"].InputShape!.Fields[0].Shape!.Fields[1].Id);
        Assert.Equal("object", actual.Nodes["input"].InputShape!.Fields[0].Type);
        var call = actual.Nodes["call"].GraphFunction!;
        Assert.Equal(GraphFunctionJson.ComputeHash(Passthrough()), call.ContentHash);
        Assert.Equal(call.ContentHash, GraphFunctionJson.ComputeHash(call.Definition));
        Assert.Equal(Basket, call.Definition.Inputs["order"].Shape);
        Assert.Equal(Basket, call.Definition.Outputs["order"].Shape);
        Assert.Equal(["tags"], actual.Nodes["get"].ObjectGet!.Path!.Value.ToArray());
        Assert.Equal(original.Nodes["get"].ObjectGet, actual.Nodes["get"].ObjectGet);
        Assert.Equal(WorkflowJson.ComputeHash(original), WorkflowJson.ComputeHash(actual));
        WorkflowValidator.ThrowIfInvalid(actual);
    }

    [Fact]
    public void A_nested_shape_and_get_path_keep_workflow_and_function_hashes_through_package_closure_file_and_sqlite()
    {
        var original = Shaped();
        WorkflowValidator.ThrowIfInvalid(original);
        Assert.Equal(FunctionHash, GraphFunctionJson.ComputeHash(Passthrough()));
        AssertSame(WorkflowJson.Deserialize(WorkflowJson.Serialize(original)), original);
        AssertSame(WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(original)), original);
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(original, WorkflowLayout.Create(original)));
        AssertSame(package.Definition, original);
        Assert.Contains(package.Requirements, requirement => requirement.Kind == "graph-function" && requirement.ContractHash == FunctionHash);
        Assert.Contains(WorkflowRunDependencyClosure.Create(original).Dependencies,
            dependency => dependency.Kind == "graph-function" && dependency.ContentHash == FunctionHash);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-nested-fields-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(original, "nested fields");
            var fileId = new FileRunJournal(Path.Combine(directory, "runs")).Create(revision, "{}").Header.RunId;
            AssertSame(new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId)!.Header.Definition, original);
            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            AssertSame(new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId)!.Header.Definition, original);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Nested_run_evidence_round_trips_through_the_file_journal_and_sqlite_unchanged()
    {
        var revision = WorkflowRevision.Create(Shaped(), "nested-run");
        var events = new List<ExecutionEvent>();
        var result = await new VisualAgentWorkflow.AgentFramework.WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(), revision,
            "{ \"note\": \"hi\", \"customer\": { \"tags\": [\"b\", \"a\"], \"name\": \"n\" } }", null, evt => { events.Add(evt); return ValueTask.CompletedTask; });
        Assert.False(result.Failed);
        Assert.Equal("2", result.Output);
        var evidence = events.Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "call").Data;
        Assert.Contains("\"value\":{\"customer\":{\"name\":\"n\",\"tags\":[\"b\",\"a\"]},\"note\":\"hi\"}", evidence, StringComparison.Ordinal);
        var arrayEvidence = events.Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "get").Data;
        Assert.Contains("\"value\":[\"b\",\"a\"]", arrayEvidence, StringComparison.Ordinal);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-nested-evidence-" + Guid.NewGuid());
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
            foreach (var node in new[] { "call", "get" })
            {
                var expected = events.Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == node).Data;
                Assert.Equal(expected, new FileRunJournal(Path.Combine(directory, "runs")).Get(fileRun)!.Events
                    .Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == node).Data);
                Assert.Equal(expected, new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3")).Get(sqliteRun)!.Events
                    .Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == node).Data);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }
}
