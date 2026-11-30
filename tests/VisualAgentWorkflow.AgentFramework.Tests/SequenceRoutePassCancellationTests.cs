using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070 slice (b) enablement review, increment 2 (internal pass-scope seam only): Sequence-route executors
/// observe the pass frame's cancellation token, so a Break or frame cancel stops them, and a cancelled or abandoned
/// pass surfaces as a failure instead of a silent continue. No For Each runs a Sequence here; validation and the runner
/// still refuse the shape.
/// </summary>
public sealed class SequenceRoutePassCancellationTests
{
    private const string PassScope = "each/1";

    private static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "execution");

    private static NodeDefinition Tool(string binding) =>
        new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest(binding, new string('a', 64))) { McpArgumentsJson = "{}" };

    private static WorkflowDefinition TwoOutputGraph() =>
        new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "sequence-route-pass-cancel", "input",
            new Dictionary<string, NodeDefinition>
            {
                ["input"] = new(NodeTypes.Input, "1.0.0"),
                ["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) },
                ["first-tool"] = Tool("demo.first"),
                ["second-tool"] = Tool("demo.second"),
                ["output"] = new(NodeTypes.Output, "1.0.0")
            }.ToImmutableSortedDictionary(), ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
        {
            ExecutionConnections = new Dictionary<string, ConnectionDefinition>
            {
                ["input-sequence"] = Exec("input", "then", "sequence", "execute"),
                ["sequence-first"] = Exec("sequence", "then.first", "first-tool", "execute"),
                ["sequence-second"] = Exec("sequence", "then.second", "second-tool", "execute"),
                ["first-output"] = Exec("first-tool", "then", "output", "execute"),
                ["second-output"] = Exec("second-tool", "then", "output", "execute")
            }.ToImmutableSortedDictionary()
        };

    private sealed class HeldBroker(bool honorCancellation, string? failBinding = null) : INodeToolBroker
    {
        public ConcurrentDictionary<string, TaskCompletionSource<string>> Release { get; } = new();
        public ConcurrentDictionary<string, TaskCompletionSource> Started { get; } = new();
        public ConcurrentDictionary<string, bool> ObservedCancellation { get; } = new();

        public TaskCompletionSource<string> ReleaseFor(string id) =>
            Release.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        public TaskCompletionSource StartedFor(string id) =>
            Started.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public Task<IReadOnlyList<ToolBindingDescriptor>> ListBindingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
        public INodeToolScope OpenScope(NodeInvocationContext invocation) => new Scope(this);

        private sealed class Scope(HeldBroker owner) : INodeToolScope
        {
            public Task<IReadOnlyList<ToolBindingDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
            public Task<string> InvokeAsync(string bindingId, string input, CancellationToken cancellationToken = default) =>
                Invoke(bindingId, cancellationToken);
            public Task<string> InvokeJsonAsync(string bindingId, JsonElement arguments, CancellationToken cancellationToken = default) =>
                Invoke(bindingId, cancellationToken);
            private async Task<string> Invoke(string bindingId, CancellationToken cancellationToken)
            {
                owner.StartedFor(bindingId).TrySetResult();
                if (bindingId == owner.failBinding) throw new InvalidOperationException("tool failed");
                var release = owner.ReleaseFor(bindingId).Task;
                if (!owner.honorCancellation) return await release;
                try { return await release.WaitAsync(cancellationToken); }
                catch (OperationCanceledException)
                {
                    owner.ObservedCancellation[bindingId] = true;
                    throw;
                }
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private readonly bool honorCancellation = honorCancellation;
        private readonly string? failBinding = failBinding;
    }

    private sealed class Seam
    {
        public ConcurrentQueue<ExecutionEvent> Events { get; } = new();
        public WorkflowRunner.StructuredActivationFrameOwner? FrameOwner { get; private set; }
        public WorkflowDispatchAdmissionOwner? Admission { get; private set; }

        public Task<WorkflowExecutionResult> Start(WorkflowRunner runner, string? passScope, CancellationToken token = default) =>
            runner.ExecuteWithProductionDispatchAdmissionProofAsync(Guid.NewGuid(),
                WorkflowRevision.Create(TwoOutputGraph(), "sequence-route-pass-cancel"), "hello", _ => { },
                evt => { Events.Enqueue(evt); return ValueTask.CompletedTask; }, token,
                ownerProbe: owner => Admission = owner, frameOwnerProbe: owner => FrameOwner = owner,
                sequencePassScopeId: passScope);

        public string Kinds => string.Join(",", Events.Select(evt => evt.Kind));
    }

    private static async Task BothStarted(HeldBroker broker)
    {
        await broker.StartedFor("demo.first").Task.WaitAsync(TimeSpan.FromSeconds(10));
        await broker.StartedFor("demo.second").Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task<(WorkflowExecutionResult? Result, Exception? Error)> Settle(Task<WorkflowExecutionResult> run)
    {
        try { return (await run.WaitAsync(TimeSpan.FromSeconds(10)), null); }
        catch (TimeoutException) { throw; }
        catch (Exception exception) { return (null, exception); }
    }

    [Theory]
    [InlineData(PassScope)]
    [InlineData("each")]
    public async Task Cancelling_the_pass_frame_or_its_parent_stops_running_sequence_route_executors_and_fails_the_seam_run(
        string cancelledScope)
    {
        var broker = new HeldBroker(honorCancellation: true);
        var seam = new Seam();
        var run = seam.Start(new WorkflowRunner(broker), PassScope);
        await BothStarted(broker);

        seam.FrameOwner!.CancelFrame(cancelledScope);
        var (result, error) = await Settle(run);

        Assert.True(broker.ObservedCancellation.ContainsKey("demo.first") && broker.ObservedCancellation.ContainsKey("demo.second"),
            seam.Kinds);
        // Never a completed run: either a failed result or a thrown failure, with a Failed lifecycle event.
        Assert.True(error is not null || result is { Failed: true }, seam.Kinds);
        Assert.DoesNotContain(seam.Events, evt => evt.Kind == ExecutionEventKinds.Completed);
        Assert.Contains(seam.Events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Failed);
        Assert.Empty(seam.Admission!.Outstanding());
        seam.FrameOwner.EnsureFrameSettled(PassScope, null);
    }

    [Fact]
    public async Task A_sibling_scope_cancel_does_not_touch_the_running_sequence_routes()
    {
        var broker = new HeldBroker(honorCancellation: true);
        var seam = new Seam();
        var run = seam.Start(new WorkflowRunner(broker), PassScope);
        await BothStarted(broker);

        seam.FrameOwner!.CancelFrame("each/2");
        seam.FrameOwner.CancelFrame("each/10");
        broker.ReleaseFor("demo.first").TrySetResult("one");
        broker.ReleaseFor("demo.second").TrySetResult("two");
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(result.Failed);
        Assert.Empty(broker.ObservedCancellation);
        Assert.Contains(seam.Events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Completed);
    }

    [Fact]
    public async Task Without_a_pass_scope_a_frame_cancel_does_not_reach_a_production_sequence()
    {
        var broker = new HeldBroker(honorCancellation: true);
        var seam = new Seam();
        var run = seam.Start(new WorkflowRunner(broker), passScope: null);
        await BothStarted(broker);

        seam.FrameOwner!.CancelFrame(PassScope);
        seam.FrameOwner.CancelFrame("each");
        broker.ReleaseFor("demo.first").TrySetResult("one");
        broker.ReleaseFor("demo.second").TrySetResult("two");
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(result.Failed);
        Assert.Empty(broker.ObservedCancellation);
    }

    [Fact]
    public async Task A_failing_output_fails_the_seam_run_and_the_pass_frame_does_not_report_settled_work_as_completed()
    {
        var broker = new HeldBroker(honorCancellation: true, failBinding: "demo.first");
        var seam = new Seam();
        var run = seam.Start(new WorkflowRunner(broker), PassScope);

        var (result, error) = await Settle(run);

        Assert.True(error is not null || result is { Failed: true }, seam.Kinds);
        Assert.DoesNotContain(seam.Events, evt => evt.Kind == ExecutionEventKinds.Completed);
        Assert.Contains(seam.Events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Failed);
    }

    [Fact]
    public async Task A_frame_cancel_that_a_token_ignoring_route_never_observes_ends_unknown_and_leaves_the_pass_unsettled()
    {
        var broker = new HeldBroker(honorCancellation: false);
        var seam = new Seam();
        using var cancel = new CancellationTokenSource();
        var run = seam.Start(new WorkflowRunner(broker) { SequenceAbandonGrace = TimeSpan.FromMilliseconds(200) },
            PassScope, cancel.Token);
        await BothStarted(broker);

        seam.FrameOwner!.CancelFrame(PassScope);
        cancel.Cancel();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        // Abandoned: unknown outcome, never a completed run, and the unsettled pass is not silently treated as settled.
        Assert.True(result.OutcomeUnknown, seam.Kinds);
        Assert.True(result.Failed);
        Assert.DoesNotContain(seam.Events, evt => evt.Kind == ExecutionEventKinds.Completed);
        Assert.Throws<InvalidOperationException>(() => seam.FrameOwner.EnsureFrameSettled(PassScope, null));
    }
}
