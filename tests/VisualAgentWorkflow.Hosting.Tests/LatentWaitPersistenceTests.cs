using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0081, 2026-12-05, latent Wait increments 1 and 3: a serial Wait definition keeps its content hash through the package, revision, file
/// journal and SQLite paths with no <c>mode</c> member and no <c>latent-wait</c> reader row. The latent form (which increment 3 made a valid,
/// runnable definition) has a stable draft golden and a stable strict golden, and round-trips through the package, the file journal and SQLite with
/// its <c>latent-wait</c> reader row, so the stored copy of a run hashes to what the author published.
/// </summary>
public sealed class LatentWaitPersistenceTests
{
    private const string SerialSequenceHash = "c590235ed4bd9251ca9e0f222cb749449a6758b3fca208a514dc32c35ed2faa8";
    private const string LatentDraftHash = "8127e348301dc25211db46132cb2bb3573fe51ce007bd7e3cdd973fe34740bc1";

    private static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) => new(new(from, fromPin), new(to, toPin), "execution");

    private static NodeDefinition Tool(string binding) =>
        new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest(binding, new string('a', 64))) { McpArgumentsJson = "{}" };

    /// <summary>input -> Sequence[first: wait -> t1, second: t2] -> Output; the wait is serial unless <paramref name="mode"/> is given.</summary>
    private static WorkflowDefinition Graph(string? mode = null)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty.WithComparers(StringComparer.Ordinal)
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("sequence", new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) })
            .Add("output", new(NodeTypes.Output, "1.0.0"))
            .Add("wait", new(NodeTypes.Wait, "1.0.0") { Wait = new(1_000) { Mode = mode } })
            .Add("t1", Tool("demo.t1")).Add("t2", Tool("demo.t2"));
        var execution = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.WithComparers(StringComparer.Ordinal)
            .Add("input-sequence", Exec("input", "then", "sequence", "execute"))
            .Add("sequence-wait", Exec("sequence", SequenceOutputLimits.PinId("first"), "wait", "execute"))
            .Add("wait-t1", Exec("wait", "then", "t1", "execute"))
            .Add("t1-output", Exec("t1", "then", "output", "execute"))
            .Add("sequence-t2", Exec("sequence", SequenceOutputLimits.PinId("second"), "t2", "execute"))
            .Add("t2-output", Exec("t2", "then", "output", "execute"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "latent-seq", "input", nodes, ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
        {
            ExecutionConnections = execution
        };
    }

    [Fact]
    public void A_serial_wait_keeps_its_hash_through_package_revision_file_journal_and_sqlite_without_a_mode_member_or_reader_row()
    {
        var original = Graph();
        WorkflowValidator.ThrowIfInvalid(original);
        Assert.Equal(SerialSequenceHash, WorkflowJson.ComputeHash(original));
        Assert.DoesNotContain("\"mode\"", WorkflowJson.Serialize(original), StringComparison.Ordinal);
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(original, WorkflowLayout.Create(original)));
        Assert.Equal(SerialSequenceHash, WorkflowJson.ComputeHash(package.Definition));
        Assert.Null(package.Definition.Nodes["wait"].Wait!.Mode);
        Assert.DoesNotContain("latent-wait", WorkflowRequiredFeatures.Of(package));

        var directory = Path.Combine(Path.GetTempPath(), "vaw-latent-wait-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(original, "serial wait");
            var fileJournal = new FileRunJournal(Path.Combine(directory, "runs"));
            var fileId = fileJournal.Create(revision, "{}").Header.RunId;
            var fromFile = new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId)!.Header.Definition;
            Assert.Equal(SerialSequenceHash, WorkflowJson.ComputeHash(fromFile));
            Assert.Null(fromFile.Nodes["wait"].Wait!.Mode);
            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            var fromSqlite = new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId)!.Header.Definition;
            Assert.Equal(SerialSequenceHash, WorkflowJson.ComputeHash(fromSqlite));
            Assert.Null(fromSqlite.Nodes["wait"].Wait!.Mode);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    private const string LatentStrictHash = "8127e348301dc25211db46132cb2bb3573fe51ce007bd7e3cdd973fe34740bc1"; // equals the draft golden: a valid draft and its strict form serialize identically

    [Fact]
    public void The_latent_form_has_draft_and_strict_goldens_and_round_trips_through_package_file_journal_and_sqlite()
    {
        var latent = Graph(WorkflowWaitModes.Latent);
        WorkflowValidator.ThrowIfInvalid(latent);
        Assert.Equal(LatentDraftHash, WorkflowJson.ComputeDraftHash(latent));
        var draft = WorkflowJson.SerializeDraft(latent);
        Assert.Contains("\"mode\": \"latent\"", draft, StringComparison.Ordinal);
        Assert.Equal(WorkflowWaitModes.Latent, WorkflowJson.DeserializeDraft(draft).Nodes["wait"].Wait!.Mode);
        Assert.Contains("latent-wait", WorkflowRequiredFeatures.Of(latent));
        Assert.Equal(LatentStrictHash, WorkflowJson.ComputeHash(latent));
        // The latent and serial forms differ, so the member is part of the content identity.
        Assert.NotEqual(SerialSequenceHash, WorkflowJson.ComputeHash(latent));

        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(latent, WorkflowLayout.Create(latent)));
        Assert.Equal(LatentStrictHash, WorkflowJson.ComputeHash(package.Definition));
        Assert.Equal(WorkflowWaitModes.Latent, package.Definition.Nodes["wait"].Wait!.Mode);
        Assert.Contains("latent-wait", WorkflowRequiredFeatures.Of(package));

        var directory = Path.Combine(Path.GetTempPath(), "vaw-latent-wait-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var revision = WorkflowRevision.Create(latent, "latent wait");
            Assert.Equal(LatentStrictHash, revision.ContentHash);
            var fileJournal = new FileRunJournal(Path.Combine(directory, "runs"));
            var fileId = fileJournal.Create(revision, "{}").Header.RunId;
            var fromFile = new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId)!.Header.Definition;
            Assert.Equal(LatentStrictHash, WorkflowJson.ComputeHash(fromFile));
            Assert.Equal(WorkflowWaitModes.Latent, fromFile.Nodes["wait"].Wait!.Mode);
            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            var fromSqlite = new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId)!.Header.Definition;
            Assert.Equal(LatentStrictHash, WorkflowJson.ComputeHash(fromSqlite));
            Assert.Equal(WorkflowWaitModes.Latent, fromSqlite.Nodes["wait"].Wait!.Mode);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void An_unknown_mode_value_in_a_package_is_refused_on_load_and_a_non_sequence_latent_wait_is_never_publishable()
    {
        // A package carrying a mode this build does not know is refused, not accepted.
        var serial = Graph();
        var tamperedNode = System.Text.Json.Nodes.JsonNode.Parse(WorkflowPackageJson.Serialize(serial, WorkflowLayout.Create(serial)))!;
        tamperedNode["definition"]!["nodes"]!["wait"]!["wait"]!["mode"] = "eager";
        Assert.Contains("wait.mode.invalid", Assert.ThrowsAny<ArgumentException>(() => WorkflowPackageJson.Deserialize(tamperedNode.ToJsonString())).Message, StringComparison.Ordinal);
        // A latent Wait off a Sequence output path has no valid form.
        var misplaced = Graph(WorkflowWaitModes.Latent);
        misplaced = misplaced with { ExecutionConnections = misplaced.ExecutionConnections!.Remove("sequence-wait").Remove("wait-t1")
            .Add("sequence-t1", Exec("sequence", SequenceOutputLimits.PinId("first"), "t1", "execute")) };
        Assert.Throws<ArgumentException>(() => WorkflowRevision.Create(misplaced, "misplaced"));
    }
}
