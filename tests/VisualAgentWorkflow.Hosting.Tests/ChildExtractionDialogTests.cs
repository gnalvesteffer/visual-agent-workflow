using System.Collections.Immutable;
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

/// <summary>Decision 0070, "Studio extract-to-child action": the dialog's rendered states, wording and accessibility contract.</summary>
public sealed class ChildExtractionDialogTests
{
    private static readonly WorkflowDefinition Parent = WorkflowChildExtractionFlowTests.InlineParent();

    private static async Task<string> Render(WorkflowChildExtractionPreview preview, WorkflowDefinition? definition = null,
        bool busy = false, string? operationError = null, string name = "Process item", string childId = "process-item")
    {
        var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ChildExtractionDialog>(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                [nameof(ChildExtractionDialog.Open)] = true,
                [nameof(ChildExtractionDialog.Preview)] = preview,
                [nameof(ChildExtractionDialog.Definition)] = definition ?? Parent,
                [nameof(ChildExtractionDialog.Layout)] = WorkflowLayout.Create(definition ?? Parent),
                [nameof(ChildExtractionDialog.Name)] = name,
                [nameof(ChildExtractionDialog.ChildId)] = childId,
                [nameof(ChildExtractionDialog.OperationBusy)] = busy,
                [nameof(ChildExtractionDialog.OperationError)] = operationError
            })));
        await root.QuiescenceTask;
        return await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
    }

    private static string Text(string html) => System.Net.WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " "));

    private static bool PrimaryDisabled(string html) =>
        Regex.Match(html, "<button[^>]*class=\"vaw-primary\"[^>]*>", RegexOptions.Singleline).Value.Contains("disabled", StringComparison.Ordinal);

    private static WorkflowChildExtractionPreview Extractable(string childId = "process-item") =>
        WorkflowChildExtractionFlow.Preview(Parent, WorkflowLayout.Create(Parent), "sequence", childId);

    public static TheoryData<string> RefusalCodes => new(typeof(WorkflowChildExtractionCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static).Where(member => member.IsLiteral)
        .Select(member => (string)member.GetRawConstantValue()!).Where(code => code is not (WorkflowChildExtractionCodes.PreviewBudget or WorkflowChildExtractionCodes.PreviewPacking))
        .Append(WorkflowChildExtractionFlowCodes.NoRegion));

    [Fact]
    public async Task An_extractable_region_shows_boundary_budget_tool_permissions_consent_and_an_enabled_button()
    {
        var preview = Extractable();
        Assert.True(preview.CanExtract);

        var html = await Render(preview);
        var text = Text(html);

        Assert.Contains("aria-labelledby=\"child-extraction-title\"", html);
        Assert.Contains("aria-describedby=\"child-extraction-description\"", html);
        Assert.Matches(new Regex("<input[^>]*aria-label=\"Child workflow name\"[^>]*autofocus|<input[^>]*autofocus[^>]*aria-label=\"Child workflow name\""), html);
        Assert.Contains("aria-label=\"Child workflow ID\"", html);
        Assert.Contains("aria-label=\"Close child workflow extraction\"", html);
        Assert.Contains(ChildExtractionText.Consent("process-item", 3), text);
        Assert.Contains("Creates and publishes workflow process-item (version 1) and replaces 3 nodes with a call to it. Undo restores this graph and offers to delete the unused workflow; if you skip that, the published workflow remains and can be deleted from Deleted workflows.", text);
        Assert.Contains("1,024-pass", text);
        Assert.Contains("each/N/call", text);
        Assert.Contains(ChildExtractionText.ToolPermissions, text);
        Assert.Contains("Create, publish and replace", text);
        Assert.False(PrimaryDisabled(html));
        Assert.DoesNotContain("role=\"alert\"", html);
        // The consent sits next to the button, in the footer, and the button points at it.
        Assert.Matches(new Regex("<footer[^>]*>.*id=\"child-extraction-consent\".*aria-describedby=\"child-extraction-consent\".*</footer>", RegexOptions.Singleline), html);
        Assert.Matches(new Regex("string.*string", RegexOptions.Singleline), text);
    }

    [Fact]
    public async Task A_packed_region_lists_each_packed_value_and_says_the_parent_gets_a_make_object_node()
    {
        var parent = WorkflowChildExtractionFlowTests.InlineParent(packedInput: true);
        var preview = WorkflowChildExtractionFlow.Preview(parent, WorkflowLayout.Create(parent), "sequence", "process-item");
        Assert.True(preview.CanExtract, string.Join("; ", preview.Diagnostics.Select(diagnostic => diagnostic.Message)));

        var html = await Render(preview, parent);
        var text = Text(html);

        Assert.Contains("object, 2 fields", text);
        Assert.Matches(new Regex("<section[^>]*aria-label=\"Packed input fields\""), html);
        Assert.Contains(ChildExtractionText.Packing(2), text);
        Assert.Contains("Pack inputs", text);
        Assert.Contains("constant", text); // the packed names come from the source nodes
        Assert.Contains("each item", text);
        Assert.False(PrimaryDisabled(html));
    }

    [Fact]
    public async Task A_busy_dialog_disables_the_button_and_the_fields()
    {
        var html = await Render(Extractable(), busy: true);

        Assert.True(PrimaryDisabled(html));
        Assert.Contains("Creating child workflow…", Text(html));
        Assert.Equal(2, Regex.Matches(html, "<input[^>]*disabled").Count);
    }

    [Fact]
    public async Task A_blank_name_disables_the_button()
    {
        Assert.True(PrimaryDisabled(await Render(Extractable(), name: " ")));
    }

    [Fact]
    public async Task A_failed_operation_is_announced_and_leaves_the_dialog_open_for_a_retry()
    {
        var html = await Render(Extractable(), operationError: "Child draft process-item was saved; nothing published: boom");

        Assert.Matches(new Regex("<p[^>]*role=\"alert\"[^>]*>Child draft process-item was saved; nothing published: boom</p>"), html);
        Assert.False(PrimaryDisabled(html));
    }

    [Theory]
    [MemberData(nameof(RefusalCodes))]
    public async Task Every_refusal_code_has_a_plain_sentence_with_the_code_as_secondary_detail_and_a_disabled_button(string code)
    {
        const string raw = "RAW-PLANNER-MESSAGE node 'sequence-0123456789abcdef0123456789abcdef' and 0123456789abcdef0123456789abcdef";
        var diagnostic = new WorkflowChildExtractionDiagnostic(code, "error", "selection", raw);
        var plain = ChildExtractionText.Plain(diagnostic);
        var html = await Render(new(null, [], [diagnostic]));
        var text = Text(html);

        Assert.NotEqual(raw, plain);
        Assert.NotEqual(diagnostic.Message, plain);
        Assert.EndsWith(".", plain);
        Assert.Contains(plain, text);
        Assert.Contains($"<code>{code}</code>", html);
        Assert.Matches(new Regex("<section[^>]*role=\"alert\""), html);
        Assert.True(PrimaryDisabled(html));
        Assert.DoesNotContain("Creates and publishes workflow", text);
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef-", text); // no raw generated suffixes
    }

    [Fact]
    public async Task A_real_refusal_shows_a_plain_sentence_the_code_and_no_generated_ids()
    {
        var parent = WorkflowChildExtractionFlowTests.InlineParent();
        var preview = WorkflowChildExtractionFlow.Preview(parent, WorkflowLayout.Create(parent), "sequence", "inline-parent");

        var html = await Render(preview, parent);
        var text = Text(html);

        Assert.False(preview.CanExtract);
        Assert.Contains("Choose a child workflow ID", text);
        Assert.Contains("extract.child-id", text);
        Assert.True(PrimaryDisabled(html));
        Assert.DoesNotMatch(new Regex("[0-9a-f]{32}"), text);
    }

    [Fact]
    public async Task A_parent_with_another_problem_names_that_problem_in_plain_words()
    {
        var broken = Parent with { Connections = Parent.Connections.Remove("items-each") };
        var preview = WorkflowChildExtractionFlow.Preview(broken, WorkflowLayout.Create(broken), "sequence", "process-item");

        var text = Text(await Render(preview, broken));

        Assert.False(preview.CanExtract);
        Assert.Contains("other problems that would remain after the extraction", text);
    }

    [Fact]
    public async Task Parameters_the_region_uses_are_listed_as_copied()
    {
        var withParameter = Parent with
        {
            Parameters = ImmutableSortedDictionary<string, WorkflowParameterDefinition>.Empty.Add("tone", new("Tone", "calm")),
            Nodes = Parent.Nodes.SetItem("agent", Parent.Nodes["agent"] with { Agent = Parent.Nodes["agent"].Agent! with
                { UserMessage = new([new PromptPart("parameter", "tone"), new PromptPart("input", "")]) } })
        };
        var preview = WorkflowChildExtractionFlow.Preview(withParameter, WorkflowLayout.Create(withParameter), "sequence", "process-item");

        Assert.True(preview.CanExtract, string.Join("; ", preview.Diagnostics.Select(d => d.Message)));
        Assert.Contains("tone", Text(await Render(preview, withParameter)));
    }

    private static async Task<string> RenderEditor(WorkflowDefinition definition, string selected, WorkflowChildExtractionFlow? flow)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        WorkflowEditor? editor = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowEditor>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?>
                {
                    [nameof(WorkflowEditor.Definition)] = definition,
                    [nameof(WorkflowEditor.AllowIteratorAuthoring)] = true,
                    [nameof(WorkflowEditor.ChildExtraction)] = flow
                },
                ["Capture"] = (Action<WorkflowEditor>)(component => editor = component)
            })));
        await root.QuiescenceTask;
        await renderer.Dispatcher.InvokeAsync(async () =>
            await (Task)typeof(WorkflowEditor).GetMethod("SelectNode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [selected])!);
        await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null));
        return await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
    }

    [Fact]
    public async Task The_selected_sequence_in_a_for_each_body_offers_a_keyboard_reachable_extract_button()
    {
        using var directory = new TempCatalog();
        var html = await RenderEditor(Parent, "sequence", new WorkflowChildExtractionFlow(directory.Catalog));

        Assert.Matches(new Regex("<button[^>]*type=\"button\"(?![^>]*disabled)[^>]*>\\s*Extract to child workflow…\\s*</button>", RegexOptions.Singleline), html);
        Assert.DoesNotContain("no workflow catalog to publish the child into", html);
        // Other nodes never offer it.
        Assert.DoesNotContain("Extract to child workflow…", await RenderEditor(Parent, "agent", new WorkflowChildExtractionFlow(directory.Catalog)));
    }

    [Fact]
    public async Task Without_a_publishing_catalog_the_button_is_disabled_and_says_why()
    {
        var html = await RenderEditor(Parent, "sequence", null);

        Assert.Matches(new Regex("<button[^>]*disabled[^>]*>\\s*Extract to child workflow…\\s*</button>", RegexOptions.Singleline), html);
        var text = Text(html);
        Assert.Contains(ChildExtractionText.FolderProjectUnavailable, text);
        // The reason names the real cause (no revisions to pin, no catalog to publish into) and the way forward in Studio.
        Assert.Contains("no workflow catalog to publish the child into", text);
        Assert.Contains("folder projects keep draft source files only", text);
        Assert.Contains("Download source snapshot", text);
        Assert.Contains("Import as new project", text);
        Assert.DoesNotContain("Open the project's workflow in a catalog project", text);
        Assert.Matches(new Regex("<button[^>]*aria-describedby=\"child-extraction-unavailable-inspector\""), html);
    }

    private sealed class TempCatalog : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-extract-dialog-" + Guid.NewGuid());
        public TempCatalog() { Directory.CreateDirectory(directory); Catalog = new SqliteWorkflowCatalog(Path.Combine(directory, "w.db")); }
        public SqliteWorkflowCatalog Catalog { get; }
        public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(directory, true); } catch (IOException) { } }
    }
}
