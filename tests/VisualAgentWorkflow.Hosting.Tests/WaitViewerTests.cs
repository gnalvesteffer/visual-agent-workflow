using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Decision 0081 viewer minimum: a recorded wait renders a readable state from its own evidence, never the clock.</summary>
public sealed class WaitViewerTests
{
    private static readonly DateTimeOffset Recorded = new(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private static WorkflowDefinition Definition() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "wait-view", "input",
        ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("wait1", new(NodeTypes.Wait, "1.0.0") { Wait = new(90_000) })
            .Add("output", new(NodeTypes.Output, "1.0.0")),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("v", new(new("input", "out"), new("output", "in"), "data")))
    {
        ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "then"), new("wait1", "execute"), "execution"))
            .Add("b", new(new("wait1", "then"), new("output", "execute"), "execution"))
    };

    private static async Task<string> Render(params string[] kinds)
    {
        var definition = Definition();
        var revision = WorkflowRevision.Create(definition, "test");
        var header = new RunHeader(Guid.NewGuid(), revision.RevisionId, null, "test", Recorded, revision.ContentHash, definition, "in");
        var invocation = Guid.NewGuid();
        var waitId = Guid.NewGuid();
        var events = ImmutableArray.CreateBuilder<ExecutionEvent>();
        events.Add(new(header.RunId, header.RevisionId, 1, Recorded, ExecutionEventKinds.Started));
        events.Add(new(header.RunId, header.RevisionId, 2, Recorded, ExecutionEventKinds.NodeStarted, "wait1", invocation));
        foreach (var kind in kinds)
            events.Add(new(header.RunId, header.RevisionId, events.Count + 1, Recorded, kind, "wait1", invocation, Data: kind == ExecutionEventKinds.WaitRequested
                ? JsonSerializer.Serialize(new { waitId, durationMilliseconds = 90_000, deadlineUtc = Recorded.AddSeconds(90) })
                : JsonSerializer.Serialize(new { waitId })));
        var snapshot = new RunSnapshot(header, events.ToImmutable());
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var component = await renderer.RenderComponentAsync<WorkflowRunViewer>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(WorkflowRunViewer.Snapshot)] = snapshot }));
            return component.ToHtmlString();
        });
    }

    [Fact]
    public async Task A_pending_wait_shows_the_recorded_duration_and_deadline_not_a_clock_derived_countdown()
    {
        var html = await Render(ExecutionEventKinds.WaitRequested);

        Assert.Contains("Waiting 00:01:30", html, StringComparison.Ordinal);
        Assert.Contains("recorded deadline 2031-05-06 07:09:39 UTC (display only)", html, StringComparison.Ordinal);
        Assert.Contains(">Waiting<", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ExecutionEventKinds.WaitElapsed, "Wait elapsed")]
    [InlineData(ExecutionEventKinds.WaitCancelled, "Wait cancelled")]
    [InlineData(ExecutionEventKinds.WaitInterrupted, "Wait interrupted by host shutdown")]
    public async Task A_settled_wait_shows_its_settlement(string settlement, string label)
    {
        var html = await Render(ExecutionEventKinds.WaitRequested, settlement);

        Assert.Contains(label, html, StringComparison.Ordinal);
        Assert.DoesNotContain("recorded deadline", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wait_in_a_loop_iteration_scope_shows_the_pending_iteration_and_correlates_by_wait_id()
    {
        var definition = Definition();
        var revision = WorkflowRevision.Create(definition, "test");
        var header = new RunHeader(Guid.NewGuid(), revision.RevisionId, null, "test", Recorded, revision.ContentHash, definition, "in");
        var events = ImmutableArray.CreateBuilder<ExecutionEvent>();
        void Add(string kind, Guid invocation, Guid? waitId, int iteration) => events.Add(new(header.RunId, header.RevisionId, events.Count + 1, Recorded, kind, "wait1", invocation,
            Data: waitId is null ? null : kind == ExecutionEventKinds.WaitRequested
                ? JsonSerializer.Serialize(new { waitId, durationMilliseconds = 90_000, deadlineUtc = Recorded.AddSeconds(90), loopIteration = iteration })
                : JsonSerializer.Serialize(new { waitId, loopIteration = iteration })) { ScopeId = $"each/{iteration}" });
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        Add(ExecutionEventKinds.WaitRequested, Guid.NewGuid(), first, 1);
        Add(ExecutionEventKinds.WaitElapsed, events[0].InvocationId!.Value, first, 1);
        Add(ExecutionEventKinds.WaitRequested, Guid.NewGuid(), second, 2);
        var snapshot = new RunSnapshot(header, events.ToImmutable());
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<WorkflowRunViewer>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(WorkflowRunViewer.Snapshot)] = snapshot }))).ToHtmlString());

        Assert.Contains("Waiting 00:01:30 &#xB7; iteration 2", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Wait elapsed", html, StringComparison.Ordinal);
    }

    /// <summary>A parent whose call node runs a child that waits; the child's events carry the call's scope.</summary>
    private static async Task<string> RenderChildWait(params string[] kinds) => await RenderChildWait(rootWait: false, kinds);

    private static async Task<string> RenderChildWait(bool rootWait, params string[] kinds)
    {
        var child = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "child-wait", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0"))
                .Add("wait", new(NodeTypes.Wait, "1.0.0") { Wait = new(90_000) })
                .Add("output", new(NodeTypes.Output, "1.0.0")),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("v", new(new("input", "out"), new("output", "in"), "data")))
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("a", new(new("input", "then"), new("wait", "execute"), "execution"))
                .Add("b", new(new("wait", "then"), new("output", "execute"), "execution"))
        };
        var childRevision = WorkflowRevision.Create(child, "test");
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "parent", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0"))
                .Add("call", new(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(child.WorkflowId, childRevision.RevisionId, 1, childRevision.ContentHash, childRevision.Definition) })
                .Add("wait", new(NodeTypes.Wait, "1.0.0") { Wait = new(30_000) })
                .Add("output", new(NodeTypes.Output, "1.0.0")),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("in", new(new("input", "out"), new("call", "in"), "data"))
                .Add("out", new(new("call", "out"), new("output", "in"), "data")))
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("a", new(new("input", "then"), new("call", "execute"), "execution"))
                .Add("b", new(new("call", "out"), new("wait", "execute"), "execution"))
                .Add("c", new(new("wait", "then"), new("output", "execute"), "execution"))
        };
        var revision = WorkflowRevision.Create(definition, "test");
        var header = new RunHeader(Guid.NewGuid(), revision.RevisionId, null, "test", Recorded, revision.ContentHash, definition, "in");
        var (callInvocation, waitInvocation, waitId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var events = ImmutableArray.CreateBuilder<ExecutionEvent>();
        events.Add(new(header.RunId, header.RevisionId, 1, Recorded, ExecutionEventKinds.Started));
        events.Add(new(header.RunId, header.RevisionId, 2, Recorded, ExecutionEventKinds.NodeStarted, "call", callInvocation));
        events.Add(new(header.RunId, header.RevisionId, 3, Recorded, ExecutionEventKinds.NodeStarted, "wait", waitInvocation) { ScopeId = "call" });
        if (rootWait)
            events.Add(new(header.RunId, header.RevisionId, events.Count + 1, Recorded, ExecutionEventKinds.WaitRequested, "wait", Guid.NewGuid(),
                Data: JsonSerializer.Serialize(new { waitId = Guid.NewGuid(), durationMilliseconds = 30_000, deadlineUtc = Recorded.AddSeconds(30) })));
        foreach (var kind in kinds)
            events.Add(new(header.RunId, header.RevisionId, events.Count + 1, Recorded, kind, "wait", waitInvocation, Data: kind == ExecutionEventKinds.WaitRequested
                ? JsonSerializer.Serialize(new { waitId, durationMilliseconds = 90_000, deadlineUtc = Recorded.AddSeconds(90), callInvocationId = callInvocation })
                : JsonSerializer.Serialize(new { waitId, callInvocationId = callInvocation })) { ScopeId = "call" });
        var snapshot = new RunSnapshot(header, events.ToImmutable());
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<WorkflowRunViewer>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(WorkflowRunViewer.Snapshot)] = snapshot }))).ToHtmlString());
    }

    [Fact]
    public async Task A_pending_child_wait_shows_on_the_call_node_with_the_recorded_duration_and_deadline()
    {
        var html = await RenderChildWait(ExecutionEventKinds.WaitRequested);

        Assert.Contains("Child waiting 00:01:30", html, StringComparison.Ordinal);
        Assert.Contains("recorded deadline 2031-05-06 07:09:39 UTC (display only)", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ExecutionEventKinds.WaitElapsed, "Child wait elapsed")]
    [InlineData(ExecutionEventKinds.WaitCancelled, "Child wait cancelled")]
    [InlineData(ExecutionEventKinds.WaitInterrupted, "Child wait interrupted by host shutdown")]
    public async Task A_settled_child_wait_shows_its_settlement_on_the_call_node(string settlement, string label)
    {
        var html = await RenderChildWait(ExecutionEventKinds.WaitRequested, settlement);

        Assert.Contains(label, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_child_wait_event_with_the_same_node_id_as_a_root_wait_does_not_color_the_root_node()
    {
        var html = await RenderChildWait(rootWait: false, ExecutionEventKinds.WaitRequested, ExecutionEventKinds.WaitElapsed);

        // The root "wait" node never ran; only the child's did. The root node must not claim the child's settlement.
        Assert.DoesNotContain("Wait elapsed", html, StringComparison.Ordinal);
        Assert.Contains("Child wait elapsed", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pending_root_wait_is_not_overridden_by_a_settled_child_wait_with_the_same_node_id()
    {
        var html = await RenderChildWait(rootWait: true, ExecutionEventKinds.WaitRequested, ExecutionEventKinds.WaitElapsed);

        Assert.Contains("Waiting 00:00:30", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Wait elapsed", html, StringComparison.Ordinal);
    }
}
