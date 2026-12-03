using System.Collections.Immutable;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Run-viewer playback of a plain For each (Decision 0070 exit rows "Studio render tests"): body nodes and the
/// continuation recorded under pass scopes (<c>each/N</c>) are read per item, the For each card says which item
/// it is on and why it stopped, and an Agent's per-item evidence is reachable through View events.
/// The event shapes copy a run recorded by the runner on 2026-12-03 (two items, then array-exhausted).
/// </summary>
public sealed class ForEachRunViewerTests
{
    private static readonly DateTimeOffset Recorded = new(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);
    private const string Each = "each";

    private static WorkflowDefinition Definition() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "each-view", "input",
        ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("items", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"a\",\"b\"]") })
            .Add(Each, new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String })
            .Add("body", new(NodeTypes.LoopBody, "1.0.0"))
            .Add("agent", new(NodeTypes.Agent, "1.0.0", Agent: new("demo.scripted", null, "Instructions", [])))
            .Add("output", new(NodeTypes.Output, "1.0.0")),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("items-each", new(new("items", "out"), new(Each, "array"), "data"))
            .Add("item-agent", new(new(Each, "item"), new("agent", "in"), "data"))
            .Add("result", new(new("agent", "out"), new("output", "in"), "data")))
    {
        ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("start", new(new("input", "then"), new(Each, "execute"), "execution"))
            .Add("body-start", new(new(Each, "body"), new("body", "execute"), "execution"))
            .Add("body-agent", new(new("body", "then"), new("agent", "execute"), "execution"))
            .Add("return", new(new("agent", "then"), new(Each, "feedback"), "execution"))
            .Add("done", new(new(Each, "completed"), new("output", "execute"), "execution"))
    };

    /// <summary>Events of a two-item run. <paramref name="stop"/> is the loop.stopped data of the end of the run.</summary>
    private static ImmutableArray<ExecutionEvent> Events(RunHeader header, string? stopData, bool breakAfterFirst = false)
    {
        var list = new List<ExecutionEvent>();
        long sequence = 0;
        void Add(string kind, string node, string? scope, string? data = null, Guid? invocation = null) =>
            list.Add(new ExecutionEvent(header.RunId, header.RevisionId, ++sequence, Recorded, kind, node, invocation ?? Guid.NewGuid(), null, data) { ScopeId = scope });
        list.Add(new ExecutionEvent(header.RunId, header.RevisionId, ++sequence, Recorded, ExecutionEventKinds.Started));
        Add(ExecutionEventKinds.NodeStarted, "input", null, "x");
        Add(ExecutionEventKinds.NodeCompleted, "input", null, "x");
        Add(ExecutionEventKinds.NodeStarted, Each, null);
        var items = breakAfterFirst ? 1 : 2;
        for (var item = 1; item <= items; item++)
        {
            var scope = $"{Each}/{item}";
            Add(ExecutionEventKinds.LoopIterationStarted, Each, scope, $"{{\"iteration\":{item},\"maximumIterations\":2}}");
            Add(ExecutionEventKinds.NodeCompleted, Each, item == 1 ? null : $"{Each}/{item - 1}", $"{{\"port\":\"body\",\"iteration\":{item - 1}}}");
            Add(ExecutionEventKinds.NodeStarted, "body", scope);
            Add(ExecutionEventKinds.NodeCompleted, "body", scope);
            var agent = Guid.NewGuid();
            Add(ExecutionEventKinds.NodeStarted, "agent", scope, "in", agent);
            Add(ExecutionEventKinds.AgentStarted, "agent", scope, null, agent);
            Add(ExecutionEventKinds.NodeCompleted, "agent", scope, $"out-{item}", agent);
            Add(ExecutionEventKinds.LoopIterationCompleted, Each, scope, $"{{\"iteration\":{item}}}");
        }
        if (stopData is not null)
        {
            var last = $"{Each}/{items}";
            Add(ExecutionEventKinds.LoopStopped, Each, last, stopData);
            Add(ExecutionEventKinds.NodeCompleted, Each, last, "{\"port\":\"completed\"}");
            Add(ExecutionEventKinds.NodeStarted, "output", last);
            Add(ExecutionEventKinds.NodeCompleted, "output", last, "out-2");
            list.Add(new ExecutionEvent(header.RunId, header.RevisionId, ++sequence, Recorded, ExecutionEventKinds.Completed));
        }
        return [.. list];
    }

    private static async Task<(string Html, Func<string, Task<string>> OpenEvents)> Render(string? stopData, bool breakAfterFirst = false, int? upTo = null)
    {
        var definition = Definition();
        var header = new RunHeader(Guid.NewGuid(), Guid.NewGuid(), null, "test", Recorded, "unvalidated", definition, "in");
        var events = Events(header, stopData, breakAfterFirst);
        if (upTo is { } count) events = events.Take(count).ToImmutableArray();
        var snapshot = new RunSnapshot(header, events);
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        WorkflowRunViewer? viewer = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowRunViewer>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?> { [nameof(WorkflowRunViewer.Snapshot)] = snapshot },
                ["Capture"] = (Action<WorkflowRunViewer>)(component => viewer = component)
            })));
        await root.QuiescenceTask;
        return (await renderer.Dispatcher.InvokeAsync(root.ToHtmlString), async node =>
        {
            await renderer.Dispatcher.InvokeAsync(() => (Task)typeof(WorkflowRunViewer).GetMethod("OpenNodeEvents", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(viewer, [node])!);
            await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(viewer, null));
            return await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        });
    }

    private static string Chip(string html, string node) =>
        Regex.Match(html, $"aria-label=\"\\s*{node} [^\"]*\"", RegexOptions.None).Value;

    private const string Exhausted = "{\"reason\":\"array-exhausted\",\"iterations\":2,\"maximumIterations\":2}";

    [Theory]
    [InlineData("body")]
    [InlineData("agent")]
    [InlineData("output")]
    public async Task Body_nodes_and_the_continuation_recorded_in_pass_scopes_are_not_shown_as_not_executed(string node)
    {
        var (html, _) = await Render(Exhausted);

        var chip = Regex.Match(html, $"aria-label=\" {node} [^\"]*\"").Value;
        Assert.EndsWith("Completed\"", chip);
    }

    [Fact]
    public async Task The_for_each_card_says_all_items_were_processed_when_the_array_was_exhausted()
    {
        var (html, _) = await Render(Exhausted);

        Assert.Contains("All 2 items processed", html);
    }

    [Fact]
    public async Task The_for_each_card_says_the_break_stopped_it_early()
    {
        var (html, _) = await Render("{\"reason\":\"break\",\"iterations\":1}", breakAfterFirst: true);

        Assert.Contains("Stopped early by Break after item 1", html);
    }

    [Fact]
    public async Task Mid_run_the_for_each_card_shows_the_item_and_zero_based_index_in_progress()
    {
        // Through the second loop.iteration.started: item 2 of 2 has begun, so the body of item 1 is already recorded.
        var header = new RunHeader(Guid.NewGuid(), Guid.NewGuid(), null, "test", Recorded, "unvalidated", Definition(), "in");
        var cut = Events(header, null).ToList().FindIndex(evt => evt.Kind == ExecutionEventKinds.LoopIterationStarted && evt.ScopeId == $"{Each}/2") + 1;
        var (html, _) = await Render(null, upTo: cut);

        Assert.Contains("Item 2 of 2 · index 1", System.Net.WebUtility.HtmlDecode(html));
    }

    [Fact]
    public async Task A_body_node_names_the_item_pass_it_last_ran_in_and_the_continuation_does_not()
    {
        var (html, _) = await Render(Exhausted);
        var text = Regex.Replace(html, "<[^>]+>", " ");

        Assert.Contains("Latest run: item 2", text);
        Assert.Equal(2, Regex.Matches(text, "Latest run: item 2").Count);   // the Loop body anchor and the agent, never Output
    }

    [Fact]
    public async Task View_events_for_an_agent_in_the_body_lists_its_events_from_every_item()
    {
        var (_, open) = await Render(Exhausted);
        var html = await open("agent");

        var dialog = Regex.Match(html, "<dialog.*</dialog>", RegexOptions.Singleline).Value;
        Assert.Contains("each/1", dialog);
        Assert.Contains("each/2", dialog);
        Assert.Equal(6, Regex.Matches(dialog, "<time ").Count);
        Assert.DoesNotContain("<td>output</td>", dialog);
    }
}
