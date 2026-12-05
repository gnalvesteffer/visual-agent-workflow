using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0070, inline Sequence in For Each, increment 1: a marked definition is persisted shape only. Nothing runs it, but a stored header
/// (reached here through a rehydrated revision, since publishing is refused) survives the File and SQLite stores with one content hash, and a
/// reader that drops the unknown member fails the stores' hash guard instead of reading a different definition.
/// </summary>
public sealed class ForEachBodySequenceMarkerPersistenceTests
{
    private const string Golden = "e66bf99ce24071350cb19f22724297a803f8dde1aa6beea8b08dd21be60cd62c";

    private static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) => new(new(from, fromPin), new(to, toPin), "execution");

    private static WorkflowDefinition Marked() => new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "for-each-sequence-barrier", "input",
        ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("items", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"a\",\"b\"]") })
            .Add("each", new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String, ForEach = new(ForEachBodySequenceModes.PerItemBarrier) })
            .Add("body", new(NodeTypes.LoopBody, "1.0.0"))
            .Add("sequence", new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) })
            .Add("step-a", new(NodeTypes.SequenceReverse, "1.0.0"))
            .Add("step-b", new(NodeTypes.SequenceUppercase, "1.0.0"))
            .Add("output", new(NodeTypes.Output, "1.0.0")),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("items-each", new(new("items", "out"), new("each", "array"), "data"))
            .Add("item-a", new(new("each", "item"), new("step-a", "in"), "data"))
            .Add("item-b", new(new("each", "item"), new("step-b", "in"), "data"))
            .Add("result", new(new("step-a", "out"), new("output", "in"), "data")))
    {
        ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("start", Exec("input", "then", "each", "execute"))
            .Add("body-start", Exec("each", "body", "body", "execute"))
            .Add("body-sequence", Exec("body", "then", "sequence", "execute"))
            .Add("first-a", Exec("sequence", "then.first", "step-a", "execute"))
            .Add("second-b", Exec("sequence", "then.second", "step-b", "execute"))
            .Add("return-a", Exec("step-a", "then", "each", "feedback"))
            .Add("return-b", Exec("step-b", "then", "each", "feedback"))
            .Add("done", Exec("each", "completed", "output", "execute"))
    };

    private static WorkflowRevision Stored(WorkflowDefinition definition) =>
        WorkflowRevision.Rehydrate(Guid.NewGuid(), definition, "stored", null, DateTimeOffset.UtcNow, WorkflowJson.ComputeHash(definition));

    private static string TempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "vaw-foreach-marker-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        return directory;
    }

    [Fact]
    public void The_marked_definition_has_one_golden_hash_through_package_draft_file_and_sqlite()
    {
        var definition = Marked();
        Assert.Empty(WorkflowValidator.Validate(definition));
        Assert.Equal(Golden, WorkflowJson.ComputeHash(definition));
        Assert.Equal(Golden, WorkflowJson.ComputeHash(WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(definition))));
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(definition, WorkflowLayout.Create(definition)));
        Assert.Equal(Golden, WorkflowJson.ComputeHash(package.Definition));
        Assert.Contains("for-each-body-sequence", WorkflowRequiredFeatures.Of(package));
        // Publishing is allowed (the run entry decides who may run it).
        Assert.NotNull(WorkflowRevision.Create(definition, "author"));

        var directory = TempDirectory();
        try
        {
            var revision = Stored(definition);
            var fileId = new FileRunJournal(Path.Combine(directory, "runs")).Create(revision, "{}").Header.RunId;
            var fromFile = new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId)!.Header.Definition;
            Assert.Equal(ForEachBodySequenceModes.PerItemBarrier, fromFile.Nodes["each"].ForEach!.BodySequence);
            Assert.Equal(Golden, WorkflowJson.ComputeHash(fromFile));
            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            var fromSqlite = new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId)!.Header.Definition;
            Assert.Equal(ForEachBodySequenceModes.PerItemBarrier, fromSqlite.Nodes["each"].ForEach!.BodySequence);
            Assert.Equal(Golden, WorkflowJson.ComputeHash(fromSqlite));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void A_reader_that_drops_the_member_fails_the_file_and_sqlite_hash_guard()
    {
        var directory = TempDirectory();
        try
        {
            var revision = Stored(Marked());
            var file = new FileRunJournal(Path.Combine(directory, "runs"));
            var fileId = file.Create(revision, "{}").Header.RunId;
            var headerPath = Path.Combine(directory, "runs", $"{fileId:D}.snapshot.json");
            File.WriteAllText(headerPath, Strip(File.ReadAllText(headerPath)));
            Assert.Throws<InvalidDataException>(() => new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId));

            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            using (var connection = new SqliteConnection($"Data Source={sqlitePath}"))
            {
                connection.Open();
                using var read = connection.CreateCommand();
                read.CommandText = "SELECT header_json FROM runs WHERE run_id=$id;";
                read.Parameters.AddWithValue("$id", sqliteId.ToString("D"));
                var stripped = Strip((string)read.ExecuteScalar()!);
                using var write = connection.CreateCommand();
                write.CommandText = "UPDATE runs SET header_json=$json WHERE run_id=$id;";
                write.Parameters.AddWithValue("$json", stripped);
                write.Parameters.AddWithValue("$id", sqliteId.ToString("D"));
                Assert.Equal(1, write.ExecuteNonQuery());
            }
            Assert.Throws<InvalidDataException>(() => new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>Removes the member from the stored definition, in a snapshot file (<c>header.definition</c>) or a bare header (<c>definition</c>).</summary>
    private static string Strip(string json)
    {
        var root = JsonNode.Parse(json)!;
        var definition = (root["header"] ?? root)["definition"]!;
        Assert.True(definition["nodes"]!["each"]!.AsObject().Remove("forEach"));
        return root.ToJsonString();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_local_workflow_runtime_service_refuses_a_marked_revision_by_name_before_anything_is_written(bool withGrace)
    {
        // Decision 0070 increment 2: every service run is controlled (pause, step, breakpoints), which the narrow slice does not support, so the
        // service refuses even with a nonzero host abandon grace, before it admits or writes anything.
        var directory = TempDirectory();
        try
        {
            var store = new FileRunJournal(directory);
            using var runtime = withGrace
                ? new LocalWorkflowRuntime(store, Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalWorkflowRuntime>.Instance, null, null, null, null,
                    new SequenceDrainOptions(TimeSpan.FromSeconds(1)))
                : new LocalWorkflowRuntime(store, Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalWorkflowRuntime>.Instance);
            var revision = WorkflowRevision.Create(Marked(), "author");

            var error = await Assert.ThrowsAsync<ArgumentException>(() => runtime.StartRevisionAsync(revision, "input"));
            var paused = await Assert.ThrowsAsync<ArgumentException>(() => runtime.StartRevisionPausedAsync(revision, "input"));

            Assert.Contains("foreach.sequence.entry", error.Message);
            Assert.Contains("controlled runs", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("foreach.sequence.entry", paused.Message);
            Assert.Empty(store.List());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
