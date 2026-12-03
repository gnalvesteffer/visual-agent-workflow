using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Decision 0082 shaped json: inputShape and core.object.get survive every persistence path with an identical content hash.</summary>
public sealed class ShapedJsonPersistenceTests
{
    private static WorkflowDefinition Shaped()
    {
        var shape = new JsonObjectShape([new("quantity", "Units", "integer", true), new("note", "Note", "string", false)]);
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = shape })
            .Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("quantity", "integer") })
            .Add("text", new(NodeTypes.IntegerToString, "1.0.0"))
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("get", "in"), "data"))
            .Add("b", new(new("get", "out"), new("text", "in"), "data"))
            .Add("c", new(new("text", "out"), new("output", "in"), "data"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "shaped-persist", "input", nodes, data)
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("x", new(new("input", "then"), new("output", "execute"), "execution"))
        };
    }

    private static void AssertSame(WorkflowDefinition original, WorkflowDefinition actual)
    {
        Assert.Equal(original.Nodes["input"].InputShape!.Fields.AsEnumerable(), actual.Nodes["input"].InputShape!.Fields.AsEnumerable());
        Assert.Equal(original.Nodes["get"].ObjectGet, actual.Nodes["get"].ObjectGet);
        Assert.Equal(WorkflowJson.ComputeHash(original), WorkflowJson.ComputeHash(actual));
    }

    [Fact]
    public void Shaped_definition_round_trips_through_draft_package_file_and_sqlite_with_the_same_hash()
    {
        var original = Shaped();
        WorkflowValidator.ThrowIfInvalid(original);
        AssertSame(original, WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(original)));
        AssertSame(original, WorkflowJson.Deserialize(WorkflowJson.Serialize(original)));
        AssertSame(original, WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(original, WorkflowLayout.Create(original))).Definition);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-shaped-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(original, "shaped");
            var fileId = new FileRunJournal(Path.Combine(directory, "runs")).Create(revision, "{}").Header.RunId;
            AssertSame(original, new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId)!.Header.Definition);
            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            AssertSame(original, new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId)!.Header.Definition);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    private static WorkflowDefinition ShapedChild()
    {
        var shape = new JsonObjectShape([new("quantity", "Units", "integer", true)]);
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "shaped-child", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = shape })
                .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = shape }),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("v", new(new("input", "out"), new("output", "in"), "data")))
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("x", new(new("input", "then"), new("output", "execute"), "execution"))
        };
    }

    [Fact]
    public void Output_shape_and_a_call_over_a_shaped_child_survive_package_file_and_sqlite_with_the_same_hash()
    {
        var child = WorkflowRevision.Create(ShapedChild(), "child");
        var parent = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "shaped-parent", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = child.Definition.Nodes["input"].InputShape })
                .Add("call", new(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(child.Definition.WorkflowId, child.RevisionId, 1, child.ContentHash, child.Definition) })
                .Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("quantity", "integer") })
                .Add("text", new(NodeTypes.IntegerToString, "1.0.0"))
                .Add("output", new(NodeTypes.Output, "1.0.0")),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("a", new(new("input", "out"), new("call", "in"), "data"))
                .Add("b", new(new("call", "out"), new("get", "in"), "data"))
                .Add("c", new(new("get", "out"), new("text", "in"), "data"))
                .Add("d", new(new("text", "out"), new("output", "in"), "data")))
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("x", new(new("input", "then"), new("call", "execute"), "execution"))
                .Add("y", new(new("call", "out"), new("output", "execute"), "execution"))
        };
        WorkflowValidator.ThrowIfInvalid(parent);
        void Assert2(WorkflowDefinition actual)
        {
            Assert.Equal(WorkflowJson.ComputeHash(parent), WorkflowJson.ComputeHash(actual));
            Assert.Equal(child.Definition.Nodes["output"].OutputShape!.Fields.AsEnumerable(),
                actual.Nodes["call"].WorkflowCall!.Definition.Nodes["output"].OutputShape!.Fields.AsEnumerable());
            Assert.True(WorkflowJson.MatchesHash(actual.Nodes["call"].WorkflowCall!.Definition, actual.Nodes["call"].WorkflowCall!.ContentHash));
            WorkflowValidator.ThrowIfInvalid(actual);
        }
        Assert2(WorkflowJson.Deserialize(WorkflowJson.Serialize(parent)));
        Assert2(WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(parent, WorkflowLayout.Create(parent))).Definition);
        var childPackage = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(child.Definition, WorkflowLayout.Create(child.Definition))).Definition;
        Assert.Equal(child.ContentHash, WorkflowJson.ComputeHash(childPackage));

        var directory = Path.Combine(Path.GetTempPath(), "vaw-shaped-boundary-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(parent, "shaped");
            var fileId = new FileRunJournal(Path.Combine(directory, "runs")).Create(revision, "{}").Header.RunId;
            Assert2(new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId)!.Header.Definition);
            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            Assert2(new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId)!.Header.Definition);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    private const string AppendSuffixHash = "8c554036d8b0ce9db0eb1128832d23ff9974da4fa57d72da26b23e507ac2e2b3";

    private static WorkflowDefinition WithUnshapedFunction()
    {
        static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
            items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        var function = new GraphFunctionDefinition("text.append-suffix", 1, "Append suffix", "Appends a fixed suffix to text.",
            Sorted(("text", new GraphFunctionPort("Text", "string"))),
            Sorted(("result", new GraphFunctionPort("Result", "string"))),
            Sorted(
                ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "text" }),
                ("suffix", new NodeDefinition(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("!") }),
                ("concat", new NodeDefinition(NodeTypes.TextConcat, "1.0.0")),
                ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "result" })),
            Sorted(
                ("argument", new ConnectionDefinition(new("input", "out"), new("concat", "left"), "data")),
                ("suffix", new ConnectionDefinition(new("suffix", "out"), new("concat", "right"), "data")),
                ("result", new ConnectionDefinition(new("concat", "out"), new("output", "in"), "data"))));
        return new("1.27", "function-persist", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0")),
                ("condition", new NodeDefinition(NodeTypes.BooleanConstant, "1.0.0") { BooleanConstant = new(true) }),
                ("branch", new NodeDefinition(NodeTypes.BooleanBranch, "1.0.0")),
                ("failure", new NodeDefinition(NodeTypes.Terminate, "1.0.0") { Termination = new(WorkflowTerminationOutcomes.Failure) }),
                ("call", new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) }),
                ("output", new NodeDefinition(NodeTypes.Output, "1.0.0"))),
            Sorted(
                ("condition", new ConnectionDefinition(new("condition", "out"), new("branch", "condition"), "data")),
                ("argument", new ConnectionDefinition(new("input", "out"), new("call", "text"), "data")),
                ("result", new ConnectionDefinition(new("call", "result"), new("output", "in"), "data"))))
        {
            ExecutionConnections = Sorted(
                ("activate", new ConnectionDefinition(new("input", "then"), new("branch", "execute"), "execution")),
                ("success", new ConnectionDefinition(new("branch", "true"), new("output", "execute"), "execution")),
                ("failure", new ConnectionDefinition(new("branch", "false"), new("failure", "execute"), "execution")))
        };
    }

    private static void AssertFunctionHashUnchanged(WorkflowDefinition definition)
    {
        var call = definition.Nodes["call"].GraphFunction!;
        Assert.Equal(AppendSuffixHash, call.ContentHash);
        Assert.Equal(AppendSuffixHash, GraphFunctionJson.ComputeHash(call.Definition));
        Assert.Null(call.Definition.Inputs["text"].Shape);
    }

    [Fact]
    public void Unshaped_function_keeps_its_pinned_content_hash_through_package_file_and_sqlite()
    {
        var original = WithUnshapedFunction();
        WorkflowValidator.ThrowIfInvalid(original);
        AssertFunctionHashUnchanged(original);
        AssertFunctionHashUnchanged(WorkflowJson.Deserialize(WorkflowJson.Serialize(original)));
        Assert.DoesNotContain("\"shape\"", WorkflowJson.Serialize(original), StringComparison.Ordinal);
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(original, WorkflowLayout.Create(original)));
        AssertFunctionHashUnchanged(package.Definition);
        Assert.Contains(package.Requirements, requirement => requirement.Kind == "graph-function" && requirement.ContractHash == AppendSuffixHash);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-fnhash-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(original, "function");
            var fileId = new FileRunJournal(Path.Combine(directory, "runs")).Create(revision, "{}").Header.RunId;
            AssertFunctionHashUnchanged(new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId)!.Header.Definition);
            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            AssertFunctionHashUnchanged(new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId)!.Header.Definition);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    private const string ShapedPassthroughHash = "05ca5e4a74d4da9bda4ffe793a5d9806b3dcd2e0afb5ecd530b5c6ba4680b556";

    private static WorkflowDefinition WithShapedFunction()
    {
        static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
            items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        var shape = new JsonObjectShape([new("quantity", "Units", "integer", true), new("note", "Note", "string", false)]);
        var function = new GraphFunctionDefinition("order.passthrough", 1, "Pass order", "Returns the order unchanged.",
            Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = shape })),
            Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = shape })),
            Sorted(
                ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order" }),
                ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order" })),
            Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "shaped-function-persist", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = WorkflowDataTypes.Json, InputShape = shape }),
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

    private static void AssertShapedFunction(WorkflowDefinition definition, WorkflowDefinition original)
    {
        var call = definition.Nodes["call"].GraphFunction!;
        Assert.Equal(ShapedPassthroughHash, call.ContentHash);
        Assert.Equal(ShapedPassthroughHash, GraphFunctionJson.ComputeHash(call.Definition));
        Assert.Equal(original.Nodes["call"].GraphFunction!.Definition.Inputs["order"].Shape!.Fields.AsEnumerable(),
            call.Definition.Inputs["order"].Shape!.Fields.AsEnumerable());
        Assert.Equal(original.Nodes["call"].GraphFunction!.Definition.Outputs["order"].Shape!.Fields.AsEnumerable(),
            call.Definition.Outputs["order"].Shape!.Fields.AsEnumerable());
        Assert.Equal(WorkflowJson.ComputeHash(original), WorkflowJson.ComputeHash(definition));
        WorkflowValidator.ThrowIfInvalid(definition);
    }

    [Fact]
    public void Shaped_function_ports_keep_their_content_hash_through_package_closure_file_and_sqlite()
    {
        var original = WithShapedFunction();
        WorkflowValidator.ThrowIfInvalid(original);
        AssertShapedFunction(WorkflowJson.Deserialize(WorkflowJson.Serialize(original)), original);
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(original, WorkflowLayout.Create(original)));
        AssertShapedFunction(package.Definition, original);
        Assert.Contains(package.Requirements, requirement => requirement.Kind == "graph-function" && requirement.ContractHash == ShapedPassthroughHash);
        Assert.Contains(WorkflowRunDependencyClosure.Create(original).Dependencies,
            dependency => dependency.Kind == "graph-function" && dependency.ContentHash == ShapedPassthroughHash);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-shaped-fn-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(original, "shaped function");
            var fileId = new FileRunJournal(Path.Combine(directory, "runs")).Create(revision, "{}").Header.RunId;
            AssertShapedFunction(new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId)!.Header.Definition, original);
            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            AssertShapedFunction(new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId)!.Header.Definition, original);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Shaped_function_call_evidence_round_trips_through_the_file_journal_and_sqlite_unchanged()
    {
        var definition = WithShapedFunction();
        var revision = WorkflowRevision.Create(definition, "shaped-function-run");
        var events = new List<ExecutionEvent>();
        var runId = Guid.NewGuid();
        var result = await new VisualAgentWorkflow.AgentFramework.WorkflowRunner().ExecuteWithOutcomeAsync(runId, revision,
            "{ \"note\": \"hi\", \"quantity\": 3 }", null, evt => { events.Add(evt); return ValueTask.CompletedTask; });
        Assert.False(result.Failed);
        Assert.Equal("3", result.Output);
        var evidence = events.Single(evt => evt.Kind == ExecutionEventKinds.DataEvaluated && evt.NodeId == "call").Data;
        Assert.Contains("\"value\":{\"note\":\"hi\",\"quantity\":3}", evidence, StringComparison.Ordinal);

        var directory = Path.Combine(Path.GetTempPath(), "vaw-shaped-fn-" + Guid.NewGuid());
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
