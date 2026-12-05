using System.Collections.Immutable;
using System.Reflection;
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
/// Decision 0081, 2026-12-05, increment 3. The Sequence note and the Wait inspector are driven by the same Core predicates the runner uses: a Sequence
/// whose outputs reach only latent Waits says "Outputs start together; a Wait yields", a serial Wait keeps "Outputs currently run one at a time", and
/// the Wait inspector offers a Serial (default) or Latent mode with the honest sentence that a latent resume waits for sibling work and is not Delay parity.
/// </summary>
public sealed class LatentWaitRenderingTests
{
    private const string Serial = "Outputs currently run one at a time";
    private const string Together = "Outputs start together; a Wait yields";
    private const string Honest = "Latent Wait lets sibling outputs run during the wait. Resume waits for sibling work to halt; this is not Delay parity.";
    private static readonly DateTimeOffset Recorded = new(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) => new(new(from, fromPin), new(to, toPin), "execution");

    /// <summary>input -> Sequence[first: [wait], second: [wait-second]]; each Wait is absent, serial (null) or has the mode given.</summary>
    private static WorkflowDefinition Definition(bool waitInFirst, string? firstMode, bool waitInSecond = false, string? secondMode = null)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("sequence", new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) })
            .Add("first-tool", new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest("demo.first", new string('a', 64))) { McpArgumentsJson = "{}" })
            .Add("second-tool", new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest("demo.second", new string('a', 64))) { McpArgumentsJson = "{}" })
            .Add("output", new(NodeTypes.Output, "1.0.0"));
        var execution = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("input-sequence", Exec("input", "then", "sequence", "execute"))
            .Add("first-output", Exec("first-tool", "then", "output", "execute"))
            .Add("second-output", Exec("second-tool", "then", "output", "execute"));
        if (waitInFirst)
        {
            nodes = nodes.Add("wait", new(NodeTypes.Wait, "1.0.0") { Wait = new(60_000) { Mode = firstMode } });
            execution = execution.Add("sequence-first", Exec("sequence", "then.first", "wait", "execute")).Add("wait-tool", Exec("wait", "then", "first-tool", "execute"));
        }
        else execution = execution.Add("sequence-first", Exec("sequence", "then.first", "first-tool", "execute"));
        if (waitInSecond)
        {
            nodes = nodes.Add("wait-second", new(NodeTypes.Wait, "1.0.0") { Wait = new(30_000) { Mode = secondMode } });
            execution = execution.Add("sequence-second", Exec("sequence", "then.second", "wait-second", "execute")).Add("wait-second-tool", Exec("wait-second", "then", "second-tool", "execute"));
        }
        else execution = execution.Add("sequence-second", Exec("sequence", "then.second", "second-tool", "execute"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "latent-note", "input", nodes,
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty) { ExecutionConnections = execution };
    }

    private static ServiceProvider Services() => new ServiceCollection().AddLogging()
        .AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();

    private static async Task<string> RenderEditor(WorkflowDefinition definition)
    {
        using var services = Services();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<WorkflowEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(WorkflowEditor.Definition)] = definition
            }))).ToHtmlString());
    }

    private static async Task<string> RenderViewer(WorkflowDefinition definition)
    {
        var header = new RunHeader(Guid.NewGuid(), Guid.NewGuid(), null, "test", Recorded, "hash", definition, "in");
        var snapshot = new RunSnapshot(header, [new(header.RunId, header.RevisionId, 1, Recorded, ExecutionEventKinds.Started)]);
        using var services = Services();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<WorkflowRunViewer>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(WorkflowRunViewer.Snapshot)] = snapshot }))).ToHtmlString());
    }

    // ---- The note follows the shared Core predicate ----------------------------------------------------------------------

    [Theory]
    [InlineData(false, null, false, null, "none")]
    [InlineData(true, null, false, null, "one-at-a-time")]
    [InlineData(true, WorkflowWaitModes.Latent, false, null, "together")]
    [InlineData(true, WorkflowWaitModes.Latent, true, WorkflowWaitModes.Latent, "together")]
    [InlineData(true, WorkflowWaitModes.Latent, true, null, "one-at-a-time")]
    public async Task The_editor_and_the_run_viewer_show_the_note_the_core_predicate_names(bool waitInFirst, string? firstMode, bool waitInSecond, string? secondMode, string expected)
    {
        var definition = Definition(waitInFirst, firstMode, waitInSecond, secondMode);
        Assert.Empty(WorkflowValidator.Validate(definition));
        Assert.Equal(expected == "one-at-a-time", WorkflowWaitPlacement.RunsOutputsOneAtATime(definition, "sequence"));
        Assert.Equal(expected == "together", WorkflowWaitPlacement.StartsOutputsTogetherWithYieldingWait(definition, "sequence"));

        foreach (var html in new[] { await RenderEditor(definition), await RenderViewer(definition) })
        {
            Assert.Equal(expected == "one-at-a-time", html.Contains("data-sequence-outputs=\"one-at-a-time\"", StringComparison.Ordinal));
            Assert.Equal(expected == "one-at-a-time", html.Contains(Serial, StringComparison.Ordinal));
            Assert.Equal(expected == "together", html.Contains("data-sequence-outputs=\"together\"", StringComparison.Ordinal));
            Assert.Equal(expected == "together", html.Contains(Together, StringComparison.Ordinal));
        }
    }

    // ---- The Wait inspector ------------------------------------------------------------------------------------------------

    private static async Task<(HtmlRenderer Renderer, ServiceProvider Services, WorkflowEditor Editor, Func<WorkflowGraphEdit?> Edit, Func<Task<string>> Html)> OpenInspector(WorkflowDefinition definition, string selected)
    {
        var services = Services();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        WorkflowEditor? editor = null;
        WorkflowGraphEdit? edit = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowEditor>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?>
                {
                    [nameof(WorkflowEditor.Definition)] = definition,
                    [nameof(WorkflowEditor.GraphEdited)] = EventCallback.Factory.Create<WorkflowGraphEdit>(new object(), change => edit = change)
                },
                ["Capture"] = (Action<WorkflowEditor>)(component => editor = component)
            })));
        await root.QuiescenceTask;
        await renderer.Dispatcher.InvokeAsync(async () =>
            await (Task)typeof(WorkflowEditor).GetMethod("SelectNode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [selected])!);
        return (renderer, services, editor!, () => edit, async () =>
        {
            await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null));
            return await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        });
    }

    [Fact]
    public async Task The_wait_inspector_offers_serial_by_default_with_the_honest_latent_text()
    {
        var (renderer, services, _, _, html) = await OpenInspector(Definition(true, null), "wait");
        await using var _r = renderer; using var _s = services;
        var text = await html();

        Assert.Contains("aria-label=\"Wait mode for wait\"", text, StringComparison.Ordinal);
        Assert.Contains("<option value=\"serial\" selected>Serial</option>", text, StringComparison.Ordinal);
        Assert.Contains("<option value=\"latent\">Latent</option>", text, StringComparison.Ordinal);
        Assert.Contains(Honest, text, StringComparison.Ordinal);
        Assert.Contains("data-wait-mode-help=\"serial\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Delay parity.\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_latent_wait_shows_latent_selected_and_says_it_is_in_process_only()
    {
        var (renderer, services, _, _, html) = await OpenInspector(Definition(true, WorkflowWaitModes.Latent), "wait");
        await using var _r = renderer; using var _s = services;
        var text = await html();

        Assert.Contains("<option value=\"latent\" selected>Latent</option>", text, StringComparison.Ordinal);
        Assert.Contains("data-wait-mode-help=\"latent\"", text, StringComparison.Ordinal);
        Assert.Contains(Honest, text, StringComparison.Ordinal);
        Assert.Contains("no durable or checkpoint form", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Choosing_latent_stores_the_mode_choosing_serial_removes_it_and_a_duration_edit_keeps_the_mode()
    {
        var definition = Definition(true, null);
        var (renderer, services, editor, edit, _) = await OpenInspector(definition, "wait");
        await using var _r = renderer; using var _s = services;
        var hash = WorkflowJson.ComputeHash(definition);

        await renderer.Dispatcher.InvokeAsync(async () => await (Task)typeof(WorkflowEditor).GetMethod("WaitMode", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(editor, ["wait", new ChangeEventArgs { Value = "latent" }])!);
        var latent = edit()!.Definition;
        Assert.Equal(WorkflowWaitModes.Latent, latent.Nodes["wait"].Wait!.Mode);
        Assert.Equal(60_000, latent.Nodes["wait"].Wait!.DurationMilliseconds);
        Assert.Empty(WorkflowValidator.Validate(latent));
        Assert.NotEqual(hash, WorkflowJson.ComputeHash(latent));

        // Back to serial: the member is absent again, so the definition hashes exactly as the original serial one.
        var (renderer2, services2, editor2, edit2, _) = await OpenInspector(latent, "wait");
        await using var _r2 = renderer2; using var _s2 = services2;
        await renderer2.Dispatcher.InvokeAsync(async () => await (Task)typeof(WorkflowEditor).GetMethod("WaitDuration", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(editor2, ["wait", new ChangeEventArgs { Value = "2500" }])!);
        var resized = edit2()!.Definition;
        Assert.Equal(WorkflowWaitModes.Latent, resized.Nodes["wait"].Wait!.Mode);
        Assert.Equal(2_500, resized.Nodes["wait"].Wait!.DurationMilliseconds);
        var (renderer3, services3, editor3, edit3, _) = await OpenInspector(resized, "wait");
        await using var _r3 = renderer3; using var _s3 = services3;
        await renderer3.Dispatcher.InvokeAsync(async () => await (Task)typeof(WorkflowEditor).GetMethod("WaitMode", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(editor3, ["wait", new ChangeEventArgs { Value = "serial" }])!);
        var back = edit3()!.Definition;
        Assert.Null(back.Nodes["wait"].Wait!.Mode);
        Assert.Equal(2_500, back.Nodes["wait"].Wait!.DurationMilliseconds);
        Assert.DoesNotContain("\"mode\"", WorkflowJson.Serialize(back), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_latent_wait_on_an_ineligible_path_stays_a_visible_validation_error()
    {
        // input -> wait(latent) -> output: no Sequence reaches it.
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "latent-top", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0"))
                .Add("wait", new(NodeTypes.Wait, "1.0.0") { Wait = new(1_000) { Mode = WorkflowWaitModes.Latent } })
                .Add("output", new(NodeTypes.Output, "1.0.0")),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("value", new(new("input", "out"), new("output", "in"), "data")))
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("a", Exec("input", "then", "wait", "execute")).Add("b", Exec("wait", "then", "output", "execute"))
        };
        Assert.Contains(WorkflowValidator.Validate(definition), issue => issue.Code == WorkflowLatentWaitCodes.NotInSequence);
        var html = await RenderEditor(definition);
        Assert.DoesNotContain("data-sequence-outputs=\"together\"", html, StringComparison.Ordinal);
    }
}
