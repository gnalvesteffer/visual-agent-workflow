using System.Collections.Immutable;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0081 (2026-12-03): a Sequence whose outputs can reach a Wait currently runs its outputs one at a time. The editor
/// and the run viewer show that state on the Sequence node, from the shared Core predicate only.
/// </summary>
public sealed class SequenceOneAtATimeRenderingTests
{
    private const string Label = "Outputs currently run one at a time";
    private static readonly DateTimeOffset Recorded = new(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) => new(new(from, fromPin), new(to, toPin), "execution");

    private static WorkflowDefinition Definition(bool waitInFirst)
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
            .Add("sequence-second", Exec("sequence", "then.second", "second-tool", "execute"))
            .Add("second-output", Exec("second-tool", "then", "output", "execute"));
        if (waitInFirst)
        {
            nodes = nodes.Add("wait", new(NodeTypes.Wait, "1.0.0") { Wait = new(60_000) });
            execution = execution.Add("sequence-first", Exec("sequence", "then.first", "wait", "execute"))
                .Add("wait-tool", Exec("wait", "then", "first-tool", "execute"));
        }
        else execution = execution.Add("sequence-first", Exec("sequence", "then.first", "first-tool", "execute"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "sequence-one-at-a-time", "input", nodes,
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

    [Fact]
    public async Task The_editor_marks_a_sequence_whose_output_contains_a_wait()
    {
        Assert.Empty(WorkflowValidator.Validate(Definition(waitInFirst: true)));
        var html = await RenderEditor(Definition(waitInFirst: true));

        Assert.Contains("data-sequence-outputs=\"one-at-a-time\"", html, StringComparison.Ordinal);
        Assert.Contains(Label, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_editor_does_not_mark_a_sequence_without_a_wait()
    {
        var html = await RenderEditor(Definition(waitInFirst: false));

        Assert.DoesNotContain("data-sequence-outputs=\"one-at-a-time\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(Label, html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_run_viewer_marks_the_sequence_only_when_an_output_contains_a_wait(bool waitInFirst)
    {
        var html = await RenderViewer(Definition(waitInFirst));

        Assert.Equal(waitInFirst, html.Contains("data-sequence-outputs=\"one-at-a-time\"", StringComparison.Ordinal));
        Assert.Equal(waitInFirst, html.Contains(Label, StringComparison.Ordinal));
    }
}
