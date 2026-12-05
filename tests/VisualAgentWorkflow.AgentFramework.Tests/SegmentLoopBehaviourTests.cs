using Microsoft.Agents.AI.Workflows;
using VisualAgentWorkflow.Core;
using Xunit;
using static VisualAgentWorkflow.AgentFramework.WorkflowRunner;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0081, latent Wait increment 2b. Behavioural coverage of the segment loop's own event handling, driven by a
/// scripted stream, for the invariants no parity scenario can reach (a Break output that must survive later ordinary outputs, an
/// in-loop cancellation, a framework error). The post-stream invariants are one shared copy outside this loop, so the loop
/// cannot skip them; the end-to-end Break drain test in <see cref="ForEachBreakDrainTests"/> runs them under both loops.
/// </summary>
public sealed class SegmentLoopBehaviourTests
{
    private static GraphMessage Text(string text) => new(text, "node", "out");

    private static GraphMessage Break(string text) =>
        new(text, "break", "out", ActivationBreakRequest: new("break", Guid.NewGuid(), "each/1"));

    private static WorkflowEvent Out(GraphMessage message) => new WorkflowOutputEvent(message, "node");

    private static async IAsyncEnumerable<WorkflowEvent> Script(IEnumerable<WorkflowEvent> events, Action<int>? onYield = null)
    {
        var index = 0;
        foreach (var evt in events)
        {
            onYield?.Invoke(index++);
            yield return evt;
            await Task.Yield();
        }
    }

    [Fact]
    public async Task The_last_ordinary_output_is_selected_when_there_is_no_break()
    {
        var (output, activationBreak) = await ConsumeSegmentEventsAsync(Script([Out(Text("a")), Out(Text("b"))]), CancellationToken.None);

        Assert.Equal("b", output!.Text);
        Assert.Null(activationBreak);
    }

    [Fact]
    public async Task An_activation_break_output_is_captured_and_later_ordinary_outputs_never_replace_it()
    {
        var (output, activationBreak) = await ConsumeSegmentEventsAsync(
            Script([Out(Text("before")), Out(Break("broke")), Out(Text("after"))]), CancellationToken.None);

        Assert.Equal("before", output!.Text);
        Assert.Equal("broke", activationBreak!.Text);
    }

    [Fact]
    public async Task A_break_seen_first_keeps_every_later_ordinary_output_out()
    {
        var (output, activationBreak) = await ConsumeSegmentEventsAsync(Script([Out(Break("broke")), Out(Text("late"))]), CancellationToken.None);

        Assert.Null(output);
        Assert.NotNull(activationBreak);
    }

    [Fact]
    public async Task A_cancellation_is_observed_on_the_event_that_follows_it_not_only_after_the_stream_ends()
    {
        using var cancel = new CancellationTokenSource();
        var yielded = 0;

        // The token is cancelled while the second event is produced; the loop must stop there rather than consume the third.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConsumeSegmentEventsAsync(
            Script([Out(Text("a")), Out(Text("b")), Out(Text("c"))], index =>
            {
                yielded = index + 1;
                if (index == 1) cancel.Cancel();
            }), cancel.Token));

        Assert.Equal(2, yielded);
    }

    [Fact]
    public async Task A_framework_error_or_executor_failure_ends_the_loop_with_its_cause()
    {
        var cause = new InvalidOperationException("boom");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ConsumeSegmentEventsAsync(Script([Out(Text("a")), new WorkflowErrorEvent(cause)]), CancellationToken.None));
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ConsumeSegmentEventsAsync(Script([new ExecutorFailedEvent("node-x", cause)]), CancellationToken.None));

        Assert.Same(cause, error.InnerException);
        Assert.Contains("node-x", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stream_with_no_output_returns_nothing_for_the_shared_invariants_to_reject()
    {
        var (output, activationBreak) = await ConsumeSegmentEventsAsync(Script([]), CancellationToken.None);

        Assert.Null(output);
        Assert.Null(activationBreak);
    }
}
