using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0082, 2026-12-05 ruling "Nested and list-of-object make pins", gate (5): a make with a nested object pin (fed by another make) and
/// a list-of-objects pin (fed by a get that carries the item shape) survives the package, run dependency closure, file journal and SQLite paths
/// with an identical content hash, adds no reader row, and its run evidence round-trips through both stores.
/// </summary>
public sealed class ShapedJsonObjectMakeNestedPersistenceTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static readonly JsonObjectShape Customer = new([new("name", "Name", "string", true), new("age", "Age", "integer", false)]);
    private static readonly JsonObjectShape Line = new([new("sku", "SKU", "string", true), new("qty", "Quantity", "integer", true)]);
    private static readonly JsonObjectShape Order = new([
        new("title", "Title", "string", true),
        new("customer", "Customer", "object", true) { Shape = Customer },
        new("lines", "Lines", "array", true) { ElementShape = Line }]);
    private static readonly JsonObjectShape OrderInput = new([
        new("title", "Title", "string", true),
        new("lines", "Lines", "array", true) { ElementShape = Line }]);

    /// <summary>Input(title, lines) → get(title) → make.title ; get(lines, itemShape) → make.lines ; name → inner make(Customer) → make.customer ; make → get(customer.name) → Output.</summary>
    private static WorkflowDefinition Made() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "nested-make-persist", "input",
        Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = OrderInput }),
            ("get-title", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("title", "string") }),
            ("get-lines", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("lines", "array<json>") { ItemShape = Line } }),
            ("name", new NodeDefinition(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("Ada") }),
            ("inner", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Customer }),
            ("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Order }),
            ("read", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("customer", "string") { Path = ["name"] } }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0"))),
        Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("get-title", "in"), "data")),
            ("b", new ConnectionDefinition(new("input", "out"), new("get-lines", "in"), "data")),
            ("c", new ConnectionDefinition(new("get-title", "out"), new("make", "title"), "data")),
            ("d", new ConnectionDefinition(new("get-lines", "out"), new("make", "lines"), "data")),
            ("e", new ConnectionDefinition(new("name", "out"), new("inner", "name"), "data")),
            ("f", new ConnectionDefinition(new("inner", "out"), new("make", "customer"), "data")),
            ("g", new ConnectionDefinition(new("make", "out"), new("read", "in"), "data")),
            ("h", new ConnectionDefinition(new("read", "out"), new("output", "in"), "data"))))
    {
        ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")))
    };

    private const string WorkflowHash = "08873fd65cf40c8f7dd31d0c9483bc9a5d8ec71428cbd40396879e212e8aa588";

    private static void AssertSame(WorkflowDefinition actual, WorkflowDefinition original)
    {
        Assert.Equal(Order, actual.Nodes["make"].ObjectMake);
        Assert.Equal(Customer, actual.Nodes["inner"].ObjectMake);
        Assert.Equal(original.Nodes["get-lines"].ObjectGet, actual.Nodes["get-lines"].ObjectGet);
        Assert.Equal(WorkflowJson.ComputeHash(original), WorkflowJson.ComputeHash(actual));
        WorkflowValidator.ThrowIfInvalid(actual);
    }

    [Fact]
    public void A_nested_make_workflow_keeps_the_hash_through_package_closure_file_and_sqlite_and_adds_no_reader_row()
    {
        var original = Made();
        WorkflowValidator.ThrowIfInvalid(original);
        Assert.Equal(WorkflowHash, WorkflowJson.ComputeHash(original));
        Assert.Equal(WorkflowHash, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(WorkflowJson.Serialize(original)))));
        AssertSame(WorkflowJson.Deserialize(WorkflowJson.Serialize(original)), original);
        AssertSame(WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(original)), original);
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(original, WorkflowLayout.Create(original)));
        AssertSame(package.Definition, original);
        Assert.Equal(WorkflowHash, WorkflowJson.ComputeHash(package.Definition));
        // The make rows (and the earlier shape rows the shapes already used) name it; no row exists for nested make pins.
        var required = WorkflowRequiredFeatures.Of(package);
        Assert.Contains("object-make-node", required);
        Assert.Contains("object-make-shape", required);
        Assert.Equal(["shaped-json-output", "shaped-json-function-ports", "shaped-json-array-fields", "shaped-json-nested-fields", "shaped-json-array-of-objects", "for-each", "for-each-body-sequence", "object-make-node", "object-make-shape", "latent-wait"],
            ReaderFeatureRegistry.Default.Features.Select(feature => feature.Id).ToArray());
        Assert.Empty(WorkflowRunDependencyClosure.Create(original).Dependencies);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-nested-make-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(original, "nested make");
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
    public void The_scalar_make_persistence_golden_is_unchanged_by_the_nested_slice()
    {
        // The earlier make persistence workflow keeps its hash (same constant as ShapedJsonObjectMakePersistenceTests).
        var scalar = new JsonObjectShape([new("name", "Name", "string", true), new("qty", "Quantity", "integer", true), new("tags", "Tags", "array", false) { Element = "string" }]);
        var graph = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "make-persist", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0")),
                ("qty", new NodeDefinition(NodeTypes.IntegerConstant, "1.0.0") { IntegerConstant = new(7) }),
                ("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = scalar }),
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
        Assert.Equal("175c415575b11986e99a9a92a991742d94e89f19eef47f919774824ca26752a5", WorkflowJson.ComputeHash(graph));
    }

    [Fact]
    public async Task Nested_make_run_evidence_round_trips_through_the_file_journal_and_sqlite_unchanged()
    {
        var revision = WorkflowRevision.Create(Made(), "nested-make-run");
        var events = new List<ExecutionEvent>();
        var result = await new VisualAgentWorkflow.AgentFramework.WorkflowRunner().ExecuteWithOutcomeAsync(Guid.NewGuid(), revision,
            """{"title":"Order 7","lines":[{"sku":"a","qty":2}]}""", null, evt => { events.Add(evt); return ValueTask.CompletedTask; });
        Assert.False(result.Failed);
        Assert.Equal("Ada", result.Output);
        var evidence = events.Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "make").Data;
        Assert.Contains("\"value\":{\"customer\":{\"name\":\"Ada\"},\"lines\":[{\"qty\":2,\"sku\":\"a\"}],\"title\":\"Order 7\"}", evidence, StringComparison.Ordinal);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-nested-make-evidence-" + Guid.NewGuid());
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
