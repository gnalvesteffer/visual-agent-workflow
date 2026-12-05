using System.Collections;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0070, "Studio extract-to-child action": the designer drives the editor's extraction against a real SQLite catalog.
/// The graph edit is one undo step; undo restores the parent while the published child remains in the catalog.
/// </summary>
public sealed class ChildExtractionDesignerTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-extract-designer-" + Guid.NewGuid());

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private sealed class NoRuns : IPublishedWorkflowClient
    {
        public Task<IReadOnlyList<RunSnapshot>> ListRunsAsync() => Task.FromResult<IReadOnlyList<RunSnapshot>>([]);
        public Task<RunSnapshot?> GetRunAsync(Guid runId) => Task.FromResult<RunSnapshot?>(null);
        public Task CancelRunAsync(Guid runId) => Task.CompletedTask;
        public Task<RunSnapshot> StartRunAsync(WorkflowDefinition definition, string input) => throw new NotSupportedException();
        public Task<RunSnapshot> StartPublishedRunAsync(Guid revisionId, string input) => throw new NotSupportedException();
    }

    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static Task Call(object instance, string name, params object?[] args) =>
        (Task)instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(instance, args)!;

    [Fact]
    public async Task Extracting_then_undoing_restores_the_parent_graph_and_leaves_the_published_child_in_the_catalog()
    {
        var catalog = new SqliteWorkflowCatalog(Path.Combine(directory, "workflows.db"), "designer");
        var parent = WorkflowChildExtractionFlowTests.InlineParent();
        var parentLayout = WorkflowLayout.Create(parent);
        await catalog.SaveDesignAsync(parent, parentLayout, 0); // an inline Sequence in a For Each is an editable draft

        var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        WorkflowDesigner? designer = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowDesigner>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?>
                {
                    [nameof(WorkflowDesigner.Catalog)] = catalog,
                    [nameof(WorkflowDesigner.Client)] = new NoRuns(),
                    [nameof(WorkflowDesigner.InitialWorkflowId)] = "inline-parent",
                    [nameof(WorkflowDesigner.AllowIteratorAuthoring)] = true
                },
                ["Capture"] = (Action<WorkflowDesigner>)(value => designer = value)
            })));
        await root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));
        var html = await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        Assert.Contains("Extract to child workflow…", html); // the Problems row action for foreach.sequence.unsupported
        // The Problems list holds repeated (path, code) pairs for this shape; a second render diffs the keyed rows and must not throw.
        await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(designer, null));
        await root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));
        var before = WorkflowJson.ComputeDraftHash(Field<WorkflowDefinition>(designer!, "definition"));
        Assert.Equal(WorkflowJson.ComputeDraftHash(parent), before);

        var editor = Field<WorkflowEditor>(designer!, "editor");
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Assert.True(editor.OpenChildExtractionForIterator("each"));
            await Call(editor, "ApplyChildExtraction");
        });

        var extracted = Field<WorkflowDefinition>(designer!, "definition");
        Assert.Empty(WorkflowValidator.Validate(extracted));
        Assert.Contains(extracted.Nodes.Values, node => node.WorkflowCall?.WorkflowId == "item-workflow");
        Assert.Single(await catalog.ListRevisionsAsync("item-workflow"));
        var undo = Field<IEnumerable>(designer!, "undo").Cast<object>().ToArray();
        Assert.Single(undo); // one graph edit, one undo step

        await renderer.Dispatcher.InvokeAsync(() => designer!.GetType().GetMethod("Undo", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(designer, null));

        Assert.Equal(before, WorkflowJson.ComputeDraftHash(Field<WorkflowDefinition>(designer!, "definition")));
        Assert.Empty(Field<IEnumerable>(designer!, "undo").Cast<object>());
        Assert.NotNull(await catalog.GetDraftAsync("item-workflow"));
        Assert.Single(await catalog.ListRevisionsAsync("item-workflow"));
        Assert.Contains((await catalog.ListDraftsAsync()).Select(draft => draft.Definition.WorkflowId), id => id == "item-workflow");
    }

    [Fact]
    public async Task The_success_notice_goes_away_when_the_edit_it_describes_is_undone_and_stays_away_after_redo()
    {
        var catalog = new SqliteWorkflowCatalog(Path.Combine(directory, "notice.db"), "designer");
        var parent = WorkflowChildExtractionFlowTests.InlineParent();
        await catalog.SaveDesignAsync(parent, WorkflowLayout.Create(parent), 0);

        var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        WorkflowDesigner? designer = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowDesigner>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?>
                {
                    [nameof(WorkflowDesigner.Catalog)] = catalog,
                    [nameof(WorkflowDesigner.Client)] = new NoRuns(),
                    [nameof(WorkflowDesigner.InitialWorkflowId)] = "inline-parent",
                    [nameof(WorkflowDesigner.AllowIteratorAuthoring)] = true
                },
                ["Capture"] = (Action<WorkflowDesigner>)(value => designer = value)
            })));
        await root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));
        var editor = Field<WorkflowEditor>(designer!, "editor");
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Assert.True(editor.OpenChildExtractionForIterator("each"));
            await Call(editor, "ApplyChildExtraction");
        });
        async Task<string> Render()
        {
            await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(designer, null));
            await root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));
            return await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        }

        Assert.Contains("replaced the Sequence routes with a call to it", await Render());

        await renderer.Dispatcher.InvokeAsync(() => designer!.GetType().GetMethod("Undo", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(designer, null));
        Assert.DoesNotContain("replaced the Sequence routes", await Render());

        await renderer.Dispatcher.InvokeAsync(() => designer!.GetType().GetMethod("Redo", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(designer, null));
        Assert.DoesNotContain("replaced the Sequence routes", await Render());
    }

    private sealed record Harness(SqliteWorkflowCatalog Catalog, WorkflowDesigner Designer, WorkflowEditor Editor, HtmlRenderer Renderer,
        Func<Task<string>> Render)
    {

        public Task Designer_(string method) => Renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (Designer.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Designer, null) is Task task) await task;
        });
        public Task Editor_(string method) => Renderer.Dispatcher.InvokeAsync(() => Call(Editor, method));
    }

    private async Task<Harness> ExtractedDesigner(string database)
    {
        var catalog = new SqliteWorkflowCatalog(Path.Combine(directory, database), "designer");
        var parent = WorkflowChildExtractionFlowTests.InlineParent();
        await catalog.SaveDesignAsync(parent, WorkflowLayout.Create(parent), 0);
        var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        WorkflowDesigner? designer = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowDesigner>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?>
                {
                    [nameof(WorkflowDesigner.Catalog)] = catalog,
                    [nameof(WorkflowDesigner.Client)] = new NoRuns(),
                    [nameof(WorkflowDesigner.InitialWorkflowId)] = "inline-parent",
                    [nameof(WorkflowDesigner.AllowIteratorAuthoring)] = true
                },
                ["Capture"] = (Action<WorkflowDesigner>)(value => designer = value)
            })));
        await root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));
        var editor = Field<WorkflowEditor>(designer!, "editor");
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Assert.True(editor.OpenChildExtractionForIterator("each"));
            await Call(editor, "ApplyChildExtraction");
        });
        async Task<string> Render()
        {
            await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(designer, null));
            await root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));
            return await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        }
        return new(catalog, designer!, editor, renderer, Render);
    }

    [Fact]
    public async Task After_undo_the_unused_child_is_offered_and_is_moved_to_deleted_workflows_only_after_an_explicit_confirmation()
    {
        var h = await ExtractedDesigner("leftover.db");
        Assert.DoesNotContain("Delete the unused child", await h.Render()); // the graph still calls the child

        await h.Designer_("Undo");
        var undone = await h.Render();
        Assert.Contains("Delete the unused child", undone);
        Assert.Contains("item-workflow", undone);
        Assert.Contains("undo restored this graph", undone);

        await h.Editor_("AskDiscardUnusedChild");
        var asking = await h.Render();
        Assert.Contains("Move to Deleted workflows", asking);
        Assert.Contains("Keep the unused child workflow", asking);
        Assert.Contains("item-workflow", (await h.Catalog.ListDraftsAsync()).Select(draft => draft.Definition.WorkflowId)); // asking changed nothing

        await h.Editor_("ConfirmDiscardUnusedChild");
        var done = await h.Render();
        Assert.Contains("Moved workflow item-workflow to Deleted workflows", done);
        Assert.DoesNotContain("Delete the unused child", done);
        Assert.DoesNotContain("item-workflow", (await h.Catalog.ListDraftsAsync()).Select(draft => draft.Definition.WorkflowId));
        Assert.Equal(["item-workflow"], (await h.Catalog.ListArchivedDraftsAsync()).Select(draft => draft.Definition.WorkflowId));
        Assert.Single(await h.Catalog.ListRevisionsAsync("item-workflow"));
    }

    [Fact]
    public async Task The_offer_is_hidden_while_the_graph_calls_the_child_returns_after_undo_and_goes_away_with_keep()
    {
        var h = await ExtractedDesigner("leftover-redo.db");
        await h.Designer_("Undo");
        Assert.Contains("Delete the unused child", await h.Render());

        await h.Designer_("Redo");
        Assert.DoesNotContain("Delete the unused child", await h.Render());

        await h.Designer_("Undo");
        Assert.Contains("Delete the unused child", await h.Render());
        await h.Editor_("KeepUnusedChild");
        Assert.DoesNotContain("Delete the unused child", await h.Render());
        Assert.Contains("item-workflow", (await h.Catalog.ListDraftsAsync()).Select(draft => draft.Definition.WorkflowId));
    }

    [Fact]
    public async Task A_child_that_the_saved_parent_still_calls_is_not_removed_and_the_editor_says_why()
    {
        var h = await ExtractedDesigner("leftover-saved.db");
        await h.Designer_("Save"); // the author saved the extracted parent, then undid
        await h.Designer_("Undo");
        await h.Render();
        await h.Editor_("AskDiscardUnusedChild");
        await h.Editor_("ConfirmDiscardUnusedChild");

        var html = await h.Render();

        Assert.Contains("still calls item-workflow", html);
        Assert.Contains("item-workflow", (await h.Catalog.ListDraftsAsync()).Select(draft => draft.Definition.WorkflowId));
        Assert.Empty(await h.Catalog.ListArchivedDraftsAsync());
    }
}
