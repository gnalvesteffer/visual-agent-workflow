using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0070 increment 3: the For each inspector toggle ("Run a Sequence once per item (experimental)") and the Problems row action.
/// The toggle is off by default, honest about its limits, disabled with the validator's reason when the graph is not eligible, and every
/// change is one undoable edit that writes or clears the persisted marker.
/// </summary>
public sealed class ForEachSequenceToggleRenderingTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-foreach-toggle-" + Guid.NewGuid());

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private static WorkflowDefinition Eligible() => WorkflowChildExtractionFlowTests.InlineParent();

    private static WorkflowDefinition Marked() => GraphEditing.SetForEachBodySequence(Eligible(), "each", true);

    private static string Text(string html) => System.Net.WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " "));

    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private sealed class NoRuns : IPublishedWorkflowClient
    {
        public Task<IReadOnlyList<RunSnapshot>> ListRunsAsync() => Task.FromResult<IReadOnlyList<RunSnapshot>>([]);
        public Task<RunSnapshot?> GetRunAsync(Guid runId) => Task.FromResult<RunSnapshot?>(null);
        public Task CancelRunAsync(Guid runId) => Task.CompletedTask;
        public Task<RunSnapshot> StartRunAsync(WorkflowDefinition definition, string input) => throw new NotSupportedException();
        public Task<RunSnapshot> StartPublishedRunAsync(Guid revisionId, string input) => throw new NotSupportedException();
    }

    private sealed record Rendered(string Html, WorkflowEditor Editor, Func<WorkflowGraphEdit?> Edit, Func<Task<string>> Refresh);

    private static async Task<Rendered> RenderEditor(WorkflowDefinition definition, string selected, bool readOnly = false)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        WorkflowEditor? editor = null;
        WorkflowGraphEdit? edit = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowEditor>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?>
                {
                    [nameof(WorkflowEditor.Definition)] = definition,
                    [nameof(WorkflowEditor.AllowIteratorAuthoring)] = true,
                    [nameof(WorkflowEditor.ReadOnly)] = readOnly,
                    [nameof(WorkflowEditor.GraphEdited)] = EventCallback.Factory.Create<WorkflowGraphEdit>(new object(), value => edit = value)
                },
                ["Capture"] = (Action<WorkflowEditor>)(component => editor = component)
            })));
        await root.QuiescenceTask;
        await renderer.Dispatcher.InvokeAsync(async () =>
            await (Task)typeof(WorkflowEditor).GetMethod("SelectNode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [selected])!);
        async Task<string> Html()
        {
            await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null));
            return await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        }
        return new(await Html(), editor!, () => edit, Html);
    }

    private static Task Toggle(Rendered rendered, string id, bool on) => rendered.Editor.GetType()
        .GetMethod("SetPerItemSequence", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(rendered.Editor, [id, new ChangeEventArgs { Value = on }]) as Task ?? Task.CompletedTask;

    private static string ToggleMarkup(string html) =>
        Regex.Match(html, "<fieldset class=\"vaw-foreach-sequence\".*?</fieldset>", RegexOptions.Singleline).Value;

    [Fact]
    public async Task The_toggle_is_off_by_default_enabled_for_an_eligible_graph_and_states_its_limits_honestly()
    {
        var rendered = await RenderEditor(Eligible(), "each");

        var markup = ToggleMarkup(rendered.Html);
        Assert.Contains("data-per-item-sequence=\"off\"", markup);
        Assert.Matches(new Regex("<input type=\"checkbox\"(?![^>]*checked)(?![^>]*disabled)[^>]*>", RegexOptions.Singleline), markup);
        var text = Text(markup);
        Assert.Contains("Run a Sequence once per item (experimental)", text);
        Assert.Contains("one linear Sequence of 2 to 4 outputs", text);
        Assert.Contains("Agent (no tools), Reverse or Uppercase", text);
        Assert.Contains("abandon grace", text);
        Assert.Contains("WorkflowStudio:SequenceAbandonGrace", text);
        Assert.Contains("no pause, step or breakpoints", text);
        Assert.Contains("no checkpoint, resume or pinned child workflow", text);
        Assert.Contains("read reconciliation, not run status", text);
        Assert.DoesNotContain("Not available for this graph", text);
        Assert.Contains("aria-describedby=\"per-item-sequence-help-each\"", markup);
        Assert.Contains("id=\"per-item-sequence-help-each\"", markup);
    }

    [Fact]
    public async Task A_marked_for_each_shows_the_toggle_on()
    {
        var markup = ToggleMarkup((await RenderEditor(Marked(), "each")).Html);

        Assert.Contains("data-per-item-sequence=\"on\"", markup);
        Assert.Matches(new Regex("<input type=\"checkbox\"[^>]*checked", RegexOptions.Singleline), markup);
    }

    [Fact]
    public async Task A_for_each_with_no_sequence_in_its_body_disables_the_toggle_with_the_validator_reason_and_the_recovery_guidance()
    {
        var plain = GraphEditing.InsertForEachAtExecutionConnection(
            new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "plain", "input",
                System.Collections.Immutable.ImmutableSortedDictionary<string, NodeDefinition>.Empty
                    .Add("input", new(NodeTypes.Input, "1.0.0")).Add("output", new(NodeTypes.Output, "1.0.0")),
                System.Collections.Immutable.ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                    .Add("data-path", new(new("input", "out"), new("output", "in"), "data")))
            {
                ExecutionConnections = System.Collections.Immutable.ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                    .Add("execution-path", new(new("input", "then"), new("output", "execute"), "execution"))
            }, "execution-path");
        var eachId = plain.Nodes.Single(pair => pair.Value.Type == NodeTypes.ForEach).Key;

        var markup = ToggleMarkup((await RenderEditor(plain, eachId)).Html);

        Assert.Matches(new Regex("<input type=\"checkbox\"[^>]*disabled", RegexOptions.Singleline), markup);
        var text = Text(markup);
        Assert.Contains("Not available for this graph.", text);
        Assert.Contains("requires one Sequence in its body", text);
    }

    [Fact]
    public async Task A_graph_the_marker_would_not_make_valid_names_the_validator_problem_and_the_extract_alternative()
    {
        var withWait = Eligible() with { Nodes = Eligible().Nodes.SetItem("upper", new(NodeTypes.Wait, "1.0.0") { Wait = new(1_000) }) };

        var text = Text(ToggleMarkup((await RenderEditor(withWait, "each")).Html));

        Assert.Contains("Not available for this graph.", text);
        Assert.Contains("is not allowed on an inline For Each Sequence route", text);
        Assert.Contains("keep Run a Sequence once per item off and use Extract to child workflow", text);
    }

    [Fact]
    public async Task A_read_only_editor_shows_the_toggle_state_but_cannot_change_it()
    {
        var markup = ToggleMarkup((await RenderEditor(Marked(), "each", readOnly: true)).Html);

        Assert.Matches(new Regex("<input type=\"checkbox\"[^>]*checked[^>]*disabled|<input type=\"checkbox\"[^>]*disabled[^>]*checked", RegexOptions.Singleline), markup);
    }

    [Fact]
    public async Task Changing_the_toggle_writes_and_clears_the_marker_as_one_edit_each_and_refuses_an_ineligible_graph_with_no_edit()
    {
        var rendered = await RenderEditor(Eligible(), "each");

        await Toggle(rendered, "each", true);
        var enabled = rendered.Edit()!.Definition;
        Assert.Equal(ForEachBodySequenceModes.PerItemBarrier, enabled.Nodes["each"].ForEach?.BodySequence);
        Assert.Empty(WorkflowValidator.Validate(enabled));

        var marked = await RenderEditor(enabled, "each");
        await Toggle(marked, "each", false);
        Assert.Null(marked.Edit()!.Definition.Nodes["each"].ForEach);

        var refused = await RenderEditor(Eligible() with { Nodes = Eligible().Nodes.SetItem("upper", new(NodeTypes.Wait, "1.0.0") { Wait = new(1_000) }) }, "each");
        await Toggle(refused, "each", true);
        Assert.Null(refused.Edit());
        Assert.Contains("is not allowed on an inline For Each Sequence route", Text(await refused.Refresh()));
    }

    // ---- Designer: the Problems row, undo and the marked round trip ----

    private async Task<(WorkflowDesigner Designer, Func<Task<string>> Html, Microsoft.AspNetCore.Components.Web.HtmlRenderer Renderer)> OpenDesigner(WorkflowDefinition definition, string name)
    {
        var catalog = new SqliteWorkflowCatalog(Path.Combine(directory, name + ".db"), "designer");
        await catalog.SaveDesignAsync(definition, WorkflowLayout.Create(definition), 0);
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
                    [nameof(WorkflowDesigner.InitialWorkflowId)] = definition.WorkflowId,
                    [nameof(WorkflowDesigner.AllowIteratorAuthoring)] = true
                },
                ["Capture"] = (Action<WorkflowDesigner>)(value => designer = value)
            })));
        await root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));
        async Task<string> Html()
        {
            await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(designer, null));
            await root.QuiescenceTask.WaitAsync(TimeSpan.FromSeconds(10));
            return await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        }
        return (designer!, Html, renderer);
    }

    [Fact]
    public async Task The_problems_row_offers_enable_for_an_eligible_graph_and_enabling_clears_the_problem_in_one_undoable_step()
    {
        var (designer, html, renderer) = await OpenDesigner(Eligible(), "eligible");
        var before = await html();
        Assert.Contains("Enable per-item Sequence", before);
        Assert.Contains("Extract to child workflow…", before);
        var hash = WorkflowJson.ComputeDraftHash(Field<WorkflowDefinition>(designer, "definition"));

        await renderer.Dispatcher.InvokeAsync(() => designer.GetType().GetMethod("SetPerItemSequence", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(designer, ["each", true]));

        var after = Field<WorkflowDefinition>(designer, "definition");
        Assert.Equal(ForEachBodySequenceModes.PerItemBarrier, after.Nodes["each"].ForEach?.BodySequence);
        Assert.Empty(WorkflowValidator.Validate(after));
        Assert.Single(Field<IEnumerable>(designer, "undo").Cast<object>());
        var markup = await html();
        Assert.DoesNotContain("Enable per-item Sequence", markup);
        Assert.Contains("No workflow issues.", markup);

        await renderer.Dispatcher.InvokeAsync(() => designer.GetType().GetMethod("Undo", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(designer, null));
        Assert.Equal(hash, WorkflowJson.ComputeDraftHash(Field<WorkflowDefinition>(designer, "definition")));
        Assert.Null(Field<WorkflowDefinition>(designer, "definition").Nodes["each"].ForEach);
        Assert.Contains("Enable per-item Sequence", await html());
    }

    [Fact]
    public async Task The_problems_row_keeps_only_extract_when_marking_would_not_make_the_graph_valid()
    {
        // An Agent route that binds a tool: a draftable unmarked graph, but tool approval is unproven inside the barrier.
        var ineligible = Eligible() with { Nodes = Eligible().Nodes.SetItem("agent", new(NodeTypes.Agent, "1.0.0", Agent: new("fixture", null, "Process input", [new("binding", new string('a', 64))]))) };
        Assert.Equal("foreach.sequence.route", GraphEditing.ForEachBodySequenceBlockingIssue(ineligible, "each")?.Code);
        var (_, html, _) = await OpenDesigner(ineligible, "ineligible");

        var markup = await html();

        Assert.DoesNotContain("Enable per-item Sequence", markup);
        Assert.Contains("Extract to child workflow…", markup);
    }

    [Fact]
    public async Task A_marked_graph_with_a_refusal_code_shows_actionable_guidance_and_a_way_to_turn_the_marker_off()
    {
        var (designer, html, renderer) = await OpenDesigner(Eligible(), "refused");
        var broken = Marked() with { Nodes = Marked().Nodes.SetItem("upper", new(NodeTypes.Wait, "1.0.0") { Wait = new(1_000) }) };
        Assert.Contains(WorkflowValidator.Validate(broken), issue => issue.Code == "foreach.sequence.route");
        // A stored or imported marked graph the validator now refuses: the row must say what to do (the inspector's edit guards keep authors from creating one).
        await renderer.Dispatcher.InvokeAsync(() => designer.GetType().GetField("definition", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(designer, broken));

        var markup = await html();

        Assert.Contains("data-issue-guidance=\"foreach.sequence.route\"", markup);
        Assert.Contains("Each Sequence output may only hold an Agent without tools, Reverse or Uppercase", Text(markup));
        Assert.Contains("Turn off per-item Sequence", markup);
        Assert.DoesNotContain("Enable per-item Sequence", markup);
    }

    [Theory]
    [InlineData("foreach.sequence.shape", "one linear Sequence of 2 to 4 outputs")]
    [InlineData("foreach.sequence.route", "Agent without tools, Reverse or Uppercase")]
    [InlineData("foreach.sequence.budget", "body-pass pool")]
    [InlineData("foreach.sequence.entry", "WorkflowStudio:SequenceAbandonGrace")]
    public void Every_refusal_code_has_recovery_guidance_and_unrelated_codes_have_none(string code, string expected)
    {
        Assert.True(ForEachSequenceGuidance.Covers(code));
        Assert.Contains(expected, ForEachSequenceGuidance.Recovery(code));
        Assert.Null(ForEachSequenceGuidance.Recovery("foreach.sequence.unsupported"));
        Assert.Null(ForEachSequenceGuidance.Recovery("data.unused"));
    }
}
