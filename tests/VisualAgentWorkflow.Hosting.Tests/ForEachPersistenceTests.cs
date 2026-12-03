using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Decision 0070 increment A: a For Each + Break workflow keeps its content and revision hash through File and SQLite stores.</summary>
public sealed class ForEachPersistenceTests
{
    private static WorkflowDefinition Definition()
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("items", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"a\",\"stop\"]") })
            .Add("each", new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String })
            .Add("body", new(NodeTypes.LoopBody, "1.0.0"))
            .Add("cond", new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", "stop") })
            .Add("break", new(NodeTypes.Break, "1.0.0"))
            .Add("step", new(NodeTypes.SequenceReverse, "1.0.0"))
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("items-each", new(new("items", "out"), new("each", "array"), "data"))
            .Add("item-cond", new(new("each", "item"), new("cond", "in"), "data"))
            .Add("item-step", new(new("each", "item"), new("step", "in"), "data"))
            .Add("result", new(new("step", "out"), new("output", "in"), "data"));
        var execution = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("start", new(new("input", "then"), new("each", "execute"), "execution"))
            .Add("body-start", new(new("each", "body"), new("body", "execute"), "execution"))
            .Add("body-cond", new(new("body", "then"), new("cond", "execute"), "execution"))
            .Add("cond-break", new(new("cond", "true"), new("break", "execute"), "execution"))
            .Add("cond-step", new(new("cond", "false"), new("step", "execute"), "execution"))
            .Add("return", new(new("step", "then"), new("each", "feedback"), "execution"))
            .Add("done", new(new("each", "completed"), new("output", "execute"), "execution"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "for-each-persist", "input", nodes, data) { ExecutionConnections = execution };
    }

    [Fact]
    public async Task For_each_and_break_keep_content_and_revision_hashes_through_file_sqlite_and_the_catalog()
    {
        var original = Definition();
        WorkflowValidator.ThrowIfInvalid(original);
        var revision = WorkflowRevision.Create(original, "for-each");
        var directory = Path.Combine(Path.GetTempPath(), "vaw-for-each-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var fileStore = new FileRunJournal(Path.Combine(directory, "runs"));
            var fileId = fileStore.Create(revision, "{}").Header.RunId;
            var sqlitePath = Path.Combine(directory, "runs.sqlite3");
            var sqliteId = new SqliteWorkflowRunStore(sqlitePath).Create(revision, "{}").Header.RunId;
            foreach (var header in new[]
            {
                new FileRunJournal(Path.Combine(directory, "runs")).Get(fileId)!.Header,
                new SqliteWorkflowRunStore(sqlitePath).Get(sqliteId)!.Header
            })
            {
                Assert.Equal(WorkflowJson.ComputeHash(original), WorkflowJson.ComputeHash(header.Definition));
                Assert.Equal(revision.ContentHash, WorkflowRevision.Create(header.Definition, "for-each").ContentHash);
                Assert.Equal(new[] { "for-each" }, WorkflowRequiredFeatures.Of(header.Definition).ToArray());
            }

            var catalog = new SqliteWorkflowCatalog(Path.Combine(directory, "workflows.db"));
            var saved = await catalog.SaveDesignAsync(original, WorkflowLayout.Create(original), 0);
            var published = await catalog.PublishAsync(original.WorkflowId, saved.Draft.Generation);
            var reread = await catalog.GetRevisionAsync(published.Revision.RevisionId);
            Assert.Equal(WorkflowJson.ComputeHash(original), WorkflowJson.ComputeHash(reread!.Revision.Definition));
            Assert.Equal(published.Revision.ContentHash, reread.Revision.ContentHash);
            Assert.Equal(published.Revision.ContentHash, WorkflowRevision.Create(original, "for-each").ContentHash);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }
}
