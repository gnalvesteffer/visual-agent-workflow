using System.Text;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Studio;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0070, "Studio extract-to-child action: shipped, and the draftability ruling (2026-12-03)": the inline For Each +
/// Sequence draft is saveable and portable, but never becomes a revision. The runner side is pinned in AgentFramework.Tests
/// (<c>ForEachBodyLocalSequenceRunnerTests.Production_validation_and_runners_still_refuse_the_same_definition_before_any_event</c>).
/// </summary>
public sealed class ForEachSequenceDraftRefusalTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-foreach-draft-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    [Fact]
    public async Task Saving_the_inline_draft_succeeds_but_publishing_it_throws_and_never_creates_a_revision()
    {
        var catalog = new SqliteWorkflowCatalog(Path.Combine(directory, "workflows.db"), "foreach-draft");
        var parent = WorkflowChildExtractionFlowTests.InlineParent();

        var saved = await catalog.SaveDesignAsync(parent, WorkflowLayout.Create(parent), 0);

        Assert.Equal(WorkflowJson.ComputeDraftHash(parent), WorkflowJson.ComputeDraftHash(saved.Draft.Definition));
        var failure = await Assert.ThrowsAnyAsync<ArgumentException>(() => catalog.PublishAsync(parent.WorkflowId, saved.Draft.Generation));
        Assert.Contains("foreach.sequence.unsupported", failure.Message, StringComparison.Ordinal);
        Assert.Empty(await catalog.ListRevisionsAsync(parent.WorkflowId));
        // The draft survives the refused publish unchanged.
        var after = await catalog.GetDraftAsync(parent.WorkflowId);
        Assert.Equal(saved.Draft.Generation, after!.Generation);
        Assert.Equal(WorkflowJson.ComputeDraftHash(parent), WorkflowJson.ComputeDraftHash(after.Definition));
    }

    [Fact]
    public async Task The_project_archive_round_trips_the_inline_draft_as_a_draft_and_import_never_creates_a_revision()
    {
        var parent = WorkflowChildExtractionFlowTests.InlineParent();
        var layout = WorkflowLayout.Create(parent);

        var bytes = Encoding.UTF8.GetBytes(StudioProjectSourceArchive.SerializeWorkflowSource(parent, layout));
        var source = StudioProjectSourceArchive.DeserializeWorkflowSource(bytes);
        Assert.Equal(WorkflowJson.ComputeDraftHash(parent), WorkflowJson.ComputeDraftHash(source.Definition));
        Assert.Equal(StudioProjectSourceArchive.SerializeWorkflowSource(parent, layout),
            StudioProjectSourceArchive.SerializeWorkflowSource(source.Definition, source.Layout));

        var (sourceWorkspace, _) = Workspace("source");
        await Assert.IsAssignableFrom<IWorkflowDesignCatalog>(sourceWorkspace.Catalog).SaveDesignAsync(parent, layout, 0);
        var archive = await StudioProjectSourceArchive.CreateAsync(sourceWorkspace);

        var (target, targetStore) = Workspace("target");
        await StudioProjectSourceArchive.ImportAsNewProjectAsync(archive, targetStore, target);

        var imported = await target.Catalog.GetDraftAsync(parent.WorkflowId);
        Assert.NotNull(imported);
        Assert.Equal(WorkflowJson.ComputeDraftHash(parent), WorkflowJson.ComputeDraftHash(imported.Definition));
        Assert.Empty(await target.Catalog.ListRevisionsAsync(parent.WorkflowId));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => target.Catalog.PublishAsync(parent.WorkflowId, imported.Generation));
    }

    private (StudioProjectWorkspace Workspace, StudioProjectStore Store) Workspace(string name)
    {
        var data = Path.Combine(directory, name);
        var store = new StudioProjectStore(data);
        var project = store.Create("Inline draft " + name);
        var runtime = new LocalWorkflowRuntime(new FileRunJournal(Path.Combine(data, "runs")),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalWorkflowRuntime>.Instance);
        var workspace = new StudioProjectWorkspace(data, store, runtime);
        workspace.Select(project.Id);
        return (workspace, store);
    }
}
