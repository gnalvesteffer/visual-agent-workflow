using System.Collections.Immutable;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// ADR 0070 slice (b) increment 7: Sequence evidence scoped to an iterator pass is not rendered as per-pass playback yet, so
/// the viewer must say so plainly instead of dropping it or presenting root playback as the whole story.
/// </summary>
public sealed class SequencePassScopedViewerTests
{
    private static readonly DateTimeOffset Recorded = new(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);

    private static WorkflowDefinition Definition(string iteratorType) => new(WorkflowSchemaVersions.UnifiedWorkflowGraph,
        "sequence-pass-view", "input",
        ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("each", new(iteratorType, "1.0.0"))
            .Add("sequence", new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) })
            .Add("output", new(NodeTypes.Output, "1.0.0")),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("v", new(new("input", "out"), new("output", "in"), "data")));

    private static IEnumerable<ExecutionEvent> Invocation(RunHeader header, Func<long> next, string? scope, Guid? invocationId = null)
    {
        var invocation = invocationId ?? Guid.NewGuid();
        var activation = Guid.NewGuid();
        ExecutionEvent Lifecycle(string kind, SequenceLifecycleEvidence evidence) => new(header.RunId, header.RevisionId, next(),
            Recorded, kind, "sequence", invocation, evidence.ConnectionId, SequenceEvidence.Serialize(evidence)) { ScopeId = scope };
        yield return Lifecycle(ExecutionEventKinds.SequenceStarted, new(invocation, "sequence", null, null, null, null));
        yield return Lifecycle(ExecutionEventKinds.SequenceOutputDispatched, new(invocation, "sequence", "first", 0, activation, "path-first"));
        yield return Lifecycle(ExecutionEventKinds.SequenceOutputCompleted, new(invocation, "sequence", "first", 0, activation, "path-first"));
        yield return Lifecycle(ExecutionEventKinds.SequenceCompleted, new(invocation, "sequence", null, null, null, null));
    }

    private static async Task<string> Render(string iteratorType, Func<RunHeader, Func<long>, IEnumerable<ExecutionEvent>> sequenceEvents)
    {
        var definition = Definition(iteratorType);
        // Slice (b) is still closed, so the validator refuses this shape; the viewer reads recorded evidence only and never
        // validates, which is exactly the situation a host that opts into pass-scoped evidence (or a forged log) presents.
        var header = new RunHeader(Guid.NewGuid(), Guid.NewGuid(), null, "test", Recorded, "unvalidated", definition, "in");
        long sequence = 0;
        var events = ImmutableArray.CreateBuilder<ExecutionEvent>();
        events.Add(new(header.RunId, header.RevisionId, ++sequence, Recorded, ExecutionEventKinds.Started));
        events.AddRange(sequenceEvents(header, () => ++sequence));
        var snapshot = new RunSnapshot(header, events.ToImmutable());
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<WorkflowRunViewer>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(WorkflowRunViewer.Snapshot)] = snapshot }))).ToHtmlString());
    }

    [Fact]
    public async Task Root_sequence_evidence_still_renders_its_recorded_paths()
    {
        var html = await Render(NodeTypes.ForEach, (header, next) => Invocation(header, next, null));

        Assert.Contains("aria-label=\"Recorded Sequence path evidence\"", html, StringComparison.Ordinal);
        Assert.Contains("vaw-sequence-path is-completed", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Runs once per", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pass_scoped_sequence_evidence_of_a_for_each_renders_per_item_playback_not_the_not_shown_notice()
    {
        var html = await Render(NodeTypes.ForEach, (header, next) =>
            Invocation(header, next, "each/1").Concat(Invocation(header, next, "each/2")).ToArray());

        Assert.Contains("aria-label=\"Sequence per-item playback\"", html, StringComparison.Ordinal);
        Assert.Contains("data-sequence-passes=\"2\"", html, StringComparison.Ordinal);
        Assert.Contains("Runs once per item. 2 items recorded at this position: 2 completed.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("recorded but not shown here", html, StringComparison.Ordinal);
        Assert.DoesNotContain("evidence not shown", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Root_playback_is_not_presented_as_complete_when_pass_scoped_evidence_also_exists()
    {
        var html = await Render(NodeTypes.ForEach, (header, next) =>
            Invocation(header, next, null).Concat(Invocation(header, next, "each/1")).ToArray());

        Assert.Contains("Runs once per item.", html, StringComparison.Ordinal);
        Assert.Contains("1 item recorded at this position: 1 completed.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-label=\"Recorded Sequence path evidence\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_loop_pass_scope_is_described_per_pass()
    {
        var html = await Render(NodeTypes.Loop, (header, next) => Invocation(header, next, "each/1").ToArray());

        Assert.Contains("Runs once per loop pass. Per-pass paths are recorded but not shown here.", html, StringComparison.Ordinal);
        Assert.Contains("1 per-pass run recorded at this position.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unreadable_pass_scoped_evidence_is_still_reported_rather_than_dropped()
    {
        // Two invocations claiming one pass scope are refused by the scoped reader; the state must still appear.
        var html = await Render(NodeTypes.ForEach, (header, next) =>
            Invocation(header, next, "each/1").Concat(Invocation(header, next, "each/1")).ToArray());

        Assert.Contains("data-sequence-passes=\"1\"", html, StringComparison.Ordinal);
        Assert.Contains("could not be read as one complete run", html, StringComparison.Ordinal);
        Assert.DoesNotContain("vaw-sequence-path ", html, StringComparison.Ordinal);
    }
}
