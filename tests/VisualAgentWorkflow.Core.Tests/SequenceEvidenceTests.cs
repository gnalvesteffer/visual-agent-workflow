using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

public sealed class SequenceEvidenceTests
{
    [Fact]
    public void Lifecycle_evidence_round_trips_with_stable_identity()
    {
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var sequenceInvocationId = Guid.NewGuid();
        var activationId = Guid.NewGuid();
        var evidence = new SequenceLifecycleEvidence(sequenceInvocationId, "sequence", "first", 0,
            activationId, "connection-a");
        var evt = new ExecutionEvent(runId, revisionId, 1, DateTimeOffset.UtcNow,
            ExecutionEventKinds.SequenceOutputDispatched, "sequence", sequenceInvocationId,
            "connection-a", SequenceEvidence.Serialize(evidence));

        Assert.True(SequenceEvidence.TryRead(evt, out var parsed));
        Assert.Equal(evidence, parsed);
    }

    [Fact]
    public void Playback_reader_rejects_malformed_or_wrong_version_evidence()
    {
        var evt = new ExecutionEvent(Guid.NewGuid(), Guid.NewGuid(), 1, DateTimeOffset.UtcNow,
            ExecutionEventKinds.SequenceOutputCompleted, "sequence", Guid.NewGuid(), Data: "not-json");
        Assert.False(SequenceEvidence.TryRead(evt, out _));

        var wrongVersion = JsonSerializer.Serialize(new SequenceLifecycleEvidence(Guid.NewGuid(), "sequence", null, null, null, null, 2));
        Assert.False(SequenceEvidence.TryRead(evt with { Data = wrongVersion }, out _));
    }

    [Fact]
    public void Non_sequence_events_are_not_interpreted_as_sequence_evidence()
    {
        var evt = new ExecutionEvent(Guid.NewGuid(), Guid.NewGuid(), 1, DateTimeOffset.UtcNow,
            ExecutionEventKinds.NodeCompleted, "node", Guid.NewGuid(), Data: "{}");

        Assert.False(SequenceEvidence.TryRead(evt, out _));
        Assert.False(SequenceEvidence.IsLifecycleEvent(ExecutionEventKinds.NodeCompleted));
    }

    [Fact]
    public void Playback_reconstructs_completed_outputs_without_live_execution()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var firstActivation = Guid.NewGuid();
        var secondActivation = Guid.NewGuid();
        var events = new[]
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "first", 0, firstActivation, "connection-a")),
            Lifecycle(runId, revisionId, 3, ExecutionEventKinds.SequenceOutputCompleted, sequenceId,
                new(sequenceId, "sequence", "first", 0, firstActivation, "connection-a")),
            Lifecycle(runId, revisionId, 4, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "second", 1, secondActivation, "connection-b")),
            Lifecycle(runId, revisionId, 5, ExecutionEventKinds.SequenceOutputCompleted, sequenceId,
                new(sequenceId, "sequence", "second", 1, secondActivation, "connection-b")),
            Lifecycle(runId, revisionId, 6, ExecutionEventKinds.SequenceCompleted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null))
        };

        Assert.True(SequenceEvidence.TryReconstructPlayback(events, out var snapshot));
        Assert.Equal("completed", snapshot!.Status);
        Assert.Equal(["completed", "completed"], snapshot.Outputs.Select(output => output.State));
        Assert.Equal(["first", "second"], snapshot.Outputs.Select(output => output.OutputId));
    }

    [Fact]
    public void Playback_reconstructs_successful_break_only_after_completed_prefix_and_skipped_suffix()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var activation = Guid.NewGuid();
        var events = new[]
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "first", 0, activation, "connection-a")),
            Lifecycle(runId, revisionId, 3, ExecutionEventKinds.SequenceOutputCompleted, sequenceId,
                new(sequenceId, "sequence", "first", 0, activation, "connection-a")),
            Lifecycle(runId, revisionId, 4, ExecutionEventKinds.SequenceOutputSkipped, sequenceId,
                new(sequenceId, "sequence", "second", 1, null, "connection-b")),
            Lifecycle(runId, revisionId, 5, ExecutionEventKinds.SequenceBreakCompleted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null, Reason: "break"))
        };

        Assert.True(SequenceEvidence.TryReconstructPlayback(events, out var snapshot));
        Assert.Equal("break-completed", snapshot!.Status);
        Assert.Equal(["completed", "skipped"], snapshot.Outputs.Select(output => output.State));
        Assert.False(SequenceEvidence.TryReconstructPlayback(events.Select(evt => evt.Kind == ExecutionEventKinds.SequenceBreakCompleted
            ? evt with { Data = SequenceEvidence.Serialize(new(sequenceId, "sequence", null, null, null, null)) }
            : evt), out _));

        var earlyTerminal = events.Take(3).Append(events[^1] with { Sequence = 4,
            Data = SequenceEvidence.Serialize(new(sequenceId, "sequence", null, null, null, null, Reason: "break")) })
            .Append(events[3] with { Sequence = 5 }).ToArray();
        Assert.False(SequenceEvidence.TryReconstructPlayback(earlyTerminal, out _));
    }

    [Fact]
    public void Playback_reconstructs_attributed_break_without_skipped_outputs_and_keeps_accepted_prefix_running()
    {
        const string scope = "array-loop/0";
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var activationId = Guid.NewGuid();
        var acceptance = new SequenceBreakAcceptanceEvidence(sequenceId, "sequence", "break",
            Guid.NewGuid(), Guid.NewGuid(), scope);
        var events = new[]
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null), scope),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "first", 0, activationId, "connection-a"), scope),
            Lifecycle(runId, revisionId, 3, ExecutionEventKinds.SequenceOutputCompleted, sequenceId,
                new(sequenceId, "sequence", "first", 0, activationId, "connection-a"), scope),
            new ExecutionEvent(runId, revisionId, 4, DateTimeOffset.UtcNow,
                ExecutionEventKinds.SequenceBreakAccepted, "sequence", sequenceId,
                Data: acceptance.Serialize()) { ScopeId = scope },
            Lifecycle(runId, revisionId, 5, ExecutionEventKinds.SequenceBreakCompleted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null, Reason: "break"), scope)
        };

        Assert.True(SequenceEvidence.TryReconstructPlayback(events, out var playback));
        Assert.Equal("break-completed", playback!.Status);
        Assert.Equal(acceptance, playback.BreakAcceptance);
        Assert.Single(playback.Outputs);

        Assert.True(SequenceEvidence.TryReconstructPlayback(events.Take(4), out var prefix));
        Assert.Equal("running", prefix!.Status);
        Assert.Equal(acceptance, prefix.BreakAcceptance);

        var zeroSkipLegacy = events.Where(evt => evt.Kind != ExecutionEventKinds.SequenceBreakAccepted)
            .Select(evt => evt.Kind == ExecutionEventKinds.SequenceBreakCompleted
                ? evt with { Sequence = 4 }
                : evt).ToArray();
        Assert.False(SequenceEvidence.TryReconstructPlayback(zeroSkipLegacy, out _));
        var duplicateAcceptance = events.Take(4)
            .Append(events[3] with { Sequence = 5 })
            .Append(events[4] with { Sequence = 6 });
        Assert.False(SequenceEvidence.TryReconstructPlayback(duplicateAcceptance, out _));
        Assert.False(SequenceEvidence.TryReconstructPlayback(events.Append(events[3] with { Sequence = 6 }), out _));
        Assert.False(SequenceEvidence.TryReconstructPlayback(events.Select(evt => evt.Kind ==
                ExecutionEventKinds.SequenceBreakAccepted ? evt with { ScopeId = "wrong-scope" } : evt), out _));
        var mismatchedAcceptance = acceptance with { SequenceInvocationId = Guid.NewGuid() };
        Assert.False(SequenceEvidence.TryReconstructPlayback(events.Select(evt => evt.Kind ==
                ExecutionEventKinds.SequenceBreakAccepted ? evt with { Data = mismatchedAcceptance.Serialize() } : evt), out _));
        var lateAcceptance = events.Take(3)
            .Append(Lifecycle(runId, revisionId, 4, ExecutionEventKinds.SequenceOutputSkipped, sequenceId,
                new(sequenceId, "sequence", "suffix", 1, null, "connection-b"), scope))
            .Append(events[3] with { Sequence = 5 })
            .Append(events[4] with { Sequence = 6 });
        Assert.False(SequenceEvidence.TryReconstructPlayback(lateAcceptance, out _));
    }

    [Fact]
    public void Legacy_sequence_evidence_remains_usable_by_the_nested_reader_without_agent_events()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var activationId = Guid.NewGuid();
        var events = new[]
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "legacy", 0, activationId, "legacy-output")),
            Lifecycle(runId, revisionId, 3, ExecutionEventKinds.SequenceOutputCompleted, sequenceId,
                new(sequenceId, "sequence", "legacy", 0, activationId, "legacy-output")),
            Lifecycle(runId, revisionId, 4, ExecutionEventKinds.SequenceCompleted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null))
        };

        Assert.True(SequenceAgentEvidence.TryReconstructPlayback(events, out var playback));
        Assert.Equal("completed", playback!.Sequence.Status);
        Assert.Empty(playback.Agents);
        Assert.Empty(playback.ModelCalls);
    }

    [Fact]
    public void Agent_playback_reconstructs_nested_lineage_without_runtime_services()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var activationId = Guid.NewGuid();
        var agentInvocationId = Guid.NewGuid();
        var modelCallId = Guid.NewGuid();
        var events = new List<ExecutionEvent>
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "research", 0, activationId, "sequence-research")),
            Descendant(runId, revisionId, 3, ExecutionEventKinds.AgentStarted, "agent", agentInvocationId,
                Lineage(sequenceId, "research", 0, activationId, "sequence-research")),
            Descendant(runId, revisionId, 4, ExecutionEventKinds.ModelRequested, "agent", agentInvocationId,
                Lineage(sequenceId, "research", 0, activationId, "sequence-research", modelCallId)),
            Descendant(runId, revisionId, 5, ExecutionEventKinds.ModelResponded, "agent", agentInvocationId,
                Lineage(sequenceId, "research", 0, activationId, "sequence-research", modelCallId)),
            Descendant(runId, revisionId, 6, ExecutionEventKinds.AgentCompleted, "agent", agentInvocationId,
                Lineage(sequenceId, "research", 0, activationId, "sequence-research")),
            Lifecycle(runId, revisionId, 7, ExecutionEventKinds.SequenceOutputCompleted, sequenceId,
                new(sequenceId, "sequence", "research", 0, activationId, "sequence-research")),
            Lifecycle(runId, revisionId, 8, ExecutionEventKinds.SequenceCompleted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null))
        };

        Assert.True(SequenceAgentEvidence.TryReconstructPlayback(events, out var playback));
        Assert.Equal("completed", playback!.Sequence.Status);
        var agent = Assert.Single(playback.Agents);
        Assert.Equal("completed", agent.State);
        Assert.Equal("research", agent.OutputId);
        var model = Assert.Single(playback.ModelCalls);
        Assert.Equal(modelCallId, model.ModelCallId);
        Assert.Equal("completed", model.State);
    }

    [Fact]
    public void Agent_playback_rejects_tampered_nested_lineage()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var activationId = Guid.NewGuid();
        var agentInvocationId = Guid.NewGuid();
        var events = new List<ExecutionEvent>
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "research", 0, activationId, "sequence-research")),
            Descendant(runId, revisionId, 3, ExecutionEventKinds.AgentStarted, "agent", agentInvocationId,
                Lineage(sequenceId, "research", 0, activationId, "tampered-connection"))
        };

        Assert.False(SequenceAgentEvidence.TryReconstructPlayback(events, out _));
    }

    [Fact]
    public void Agent_playback_preserves_failed_and_cancelled_terminal_outcomes()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var failedActivation = Guid.NewGuid();
        var cancelledActivation = Guid.NewGuid();
        var failedInvocation = Guid.NewGuid();
        var cancelledInvocation = Guid.NewGuid();
        var events = new List<ExecutionEvent>
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "failed", 0, failedActivation, "connection-failed")),
            Descendant(runId, revisionId, 3, ExecutionEventKinds.AgentStarted, "failed-agent", failedInvocation,
                Lineage(sequenceId, "failed", 0, failedActivation, "connection-failed")),
            Descendant(runId, revisionId, 4, ExecutionEventKinds.AgentFailed, "failed-agent", failedInvocation,
                Lineage(sequenceId, "failed", 0, failedActivation, "connection-failed", outcome: "provider_error")),
            Lifecycle(runId, revisionId, 5, ExecutionEventKinds.SequenceOutputFailed, sequenceId,
                new(sequenceId, "sequence", "failed", 0, failedActivation, "connection-failed")),
            Lifecycle(runId, revisionId, 6, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "cancelled", 1, cancelledActivation, "connection-cancelled")),
            Descendant(runId, revisionId, 7, ExecutionEventKinds.AgentStarted, "cancelled-agent", cancelledInvocation,
                Lineage(sequenceId, "cancelled", 1, cancelledActivation, "connection-cancelled")),
            Descendant(runId, revisionId, 8, ExecutionEventKinds.AgentFailed, "cancelled-agent", cancelledInvocation,
                Lineage(sequenceId, "cancelled", 1, cancelledActivation, "connection-cancelled", outcome: "cancelled")),
            Lifecycle(runId, revisionId, 9, ExecutionEventKinds.SequenceOutputCancelled, sequenceId,
                new(sequenceId, "sequence", "cancelled", 1, cancelledActivation, "connection-cancelled")),
            Lifecycle(runId, revisionId, 10, ExecutionEventKinds.SequenceFailed, sequenceId,
                new(sequenceId, "sequence", null, null, null, null))
        };

        Assert.True(SequenceAgentEvidence.TryReconstructPlayback(events, out var playback));
        Assert.Equal(["failed", "cancelled"], playback!.Agents.OrderBy(agent => agent.Ordinal).Select(agent => agent.State));
    }

    [Fact]
    public void Playback_reconstructs_running_prefix_and_cancelled_skips()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var activation = Guid.NewGuid();
        var prefix = new[]
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "first", 0, activation, "connection-a"))
        };
        Assert.True(SequenceEvidence.TryReconstructPlayback(prefix, out var running));
        Assert.Equal("running", running!.Status);
        Assert.Equal("dispatched", Assert.Single(running.Outputs).State);

        var cancelled = prefix.Concat(new[]
        {
            Lifecycle(runId, revisionId, 3, ExecutionEventKinds.SequenceOutputCompleted, sequenceId,
                new(sequenceId, "sequence", "first", 0, activation, "connection-a")),
            Lifecycle(runId, revisionId, 4, ExecutionEventKinds.SequenceOutputSkipped, sequenceId,
                new(sequenceId, "sequence", "second", 1, null, "connection-b")),
            Lifecycle(runId, revisionId, 5, ExecutionEventKinds.SequenceCancelled, sequenceId,
                new(sequenceId, "sequence", null, null, null, null))
        }).ToArray();
        Assert.True(SequenceEvidence.TryReconstructPlayback(cancelled, out var cancelledSnapshot));
        Assert.Equal("cancelled", cancelledSnapshot!.Status);
        Assert.Equal("skipped", cancelledSnapshot.Outputs[1].State);
    }

    [Fact]
    public void Playback_keeps_completed_output_running_when_sequence_completion_event_is_missing()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var activationId = Guid.NewGuid();
        var events = new[]
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "only", 0, activationId, "connection-only")),
            Lifecycle(runId, revisionId, 3, ExecutionEventKinds.SequenceOutputCompleted, sequenceId,
                new(sequenceId, "sequence", "only", 0, activationId, "connection-only"))
        };

        Assert.True(SequenceEvidence.TryReconstructPlayback(events, out var snapshot));
        Assert.Equal("running", snapshot!.Status);
        var output = Assert.Single(snapshot.Outputs);
        Assert.Equal("completed", output.State);
        Assert.Equal(activationId, output.ActivationId);
    }

    [Fact]
    public void Playback_preserves_activation_scope_and_rejects_mixed_scope_evidence()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var activationId = Guid.NewGuid();
        const string scopeId = "outer-loop/0/inner-loop/1";
        var events = new[]
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)) with { ScopeId = scopeId },
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "only", 0, activationId, "connection-only")) with { ScopeId = scopeId },
            Lifecycle(runId, revisionId, 3, ExecutionEventKinds.SequenceOutputCompleted, sequenceId,
                new(sequenceId, "sequence", "only", 0, activationId, "connection-only")) with { ScopeId = scopeId },
            Lifecycle(runId, revisionId, 4, ExecutionEventKinds.SequenceCompleted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)) with { ScopeId = scopeId }
        };

        Assert.True(SequenceEvidence.TryReconstructPlayback(events, out var playback));
        Assert.Equal(scopeId, playback!.ScopeId);
        Assert.False(SequenceEvidence.TryReconstructPlayback(
            [.. events[..^1], events[^1] with { ScopeId = "outer-loop/1/inner-loop/1" }], out _));
    }

    [Fact]
    public void Playback_reconstructs_overlapping_outputs_that_complete_out_of_order()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var firstActivation = Guid.NewGuid();
        var secondActivation = Guid.NewGuid();
        var events = new[]
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "first", 0, firstActivation, "connection-a")),
            Lifecycle(runId, revisionId, 3, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "second", 1, secondActivation, "connection-b")),
            Lifecycle(runId, revisionId, 4, ExecutionEventKinds.SequenceOutputCompleted, sequenceId,
                new(sequenceId, "sequence", "second", 1, secondActivation, "connection-b")),
            Lifecycle(runId, revisionId, 5, ExecutionEventKinds.SequenceOutputCompleted, sequenceId,
                new(sequenceId, "sequence", "first", 0, firstActivation, "connection-a")),
            Lifecycle(runId, revisionId, 6, ExecutionEventKinds.SequenceCompleted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null))
        };

        Assert.True(SequenceEvidence.TryReconstructPlayback(events, out var snapshot));
        Assert.Equal(["completed", "completed"], snapshot!.Outputs.Select(output => output.State));
    }

    [Fact]
    public void Playback_rejects_out_of_order_dispatch_and_events_after_terminal()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var invalidDispatch = new[]
        {
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "second", 1, Guid.NewGuid(), "connection-b"))
        };
        Assert.False(SequenceEvidence.TryReconstructPlayback(invalidDispatch, out _));

        var terminal = Lifecycle(runId, revisionId, 3, ExecutionEventKinds.SequenceCompleted, sequenceId,
            new(sequenceId, "sequence", null, null, null, null));
        var afterTerminal = invalidDispatch.Take(1).Append(terminal).ToArray();
        Assert.False(SequenceEvidence.TryReconstructPlayback(afterTerminal, out _));
    }

    [Fact]
    public void Playback_rejects_tampered_invocation_or_connection_identity()
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var activationId = Guid.NewGuid();
        var started = Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
            new(sequenceId, "sequence", null, null, null, null));
        var dispatched = Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
            new(sequenceId, "sequence", "first", 0, activationId, "connection-a"));

        Assert.False(SequenceEvidence.TryReconstructPlayback(
            [started, dispatched with { InvocationId = Guid.NewGuid() }], out _));
        Assert.False(SequenceEvidence.TryReconstructPlayback(
            [started, dispatched with { ConnectionId = "connection-tampered" }], out _));
    }

    private static ExecutionEvent[] AbandonedHistory(string terminalKind, string siblingKind = ExecutionEventKinds.SequenceOutputFailed)
    {
        var sequenceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        return
        [
            Lifecycle(runId, revisionId, 1, ExecutionEventKinds.SequenceStarted, sequenceId,
                new(sequenceId, "sequence", null, null, null, null)),
            Lifecycle(runId, revisionId, 2, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "first", 0, first, "connection-a")),
            Lifecycle(runId, revisionId, 3, ExecutionEventKinds.SequenceOutputDispatched, sequenceId,
                new(sequenceId, "sequence", "second", 1, second, "connection-b")),
            Lifecycle(runId, revisionId, 4, siblingKind, sequenceId,
                new(sequenceId, "sequence", "first", 0, first, "connection-a")),
            Lifecycle(runId, revisionId, 5, ExecutionEventKinds.SequenceOutputAbandoned, sequenceId,
                new(sequenceId, "sequence", "second", 1, second, "connection-b")),
            Lifecycle(runId, revisionId, 6, terminalKind, sequenceId, new(sequenceId, "sequence", null, null, null, null))
        ];
    }

    [Fact]
    public void Playback_reconstructs_an_abandoned_output_as_a_distinct_state_under_a_failed_sequence()
    {
        Assert.True(SequenceEvidence.TryReconstructPlayback(AbandonedHistory(ExecutionEventKinds.SequenceFailed),
            out var snapshot));

        Assert.Equal("failed", snapshot!.Status);
        Assert.Equal(["failed", "abandoned"], snapshot.Outputs.Select(output => output.State));
    }

    [Fact]
    public void A_sequence_whose_only_unsuccessful_output_is_abandoned_still_ends_failed()
    {
        var history = AbandonedHistory(ExecutionEventKinds.SequenceFailed, ExecutionEventKinds.SequenceOutputCompleted);

        Assert.True(SequenceEvidence.TryReconstructPlayback(history, out var snapshot));
        Assert.Equal("failed", snapshot!.Status);
        Assert.Equal(["completed", "abandoned"], snapshot.Outputs.Select(output => output.State));
    }

    [Fact]
    public void An_abandoned_output_cannot_be_hidden_under_a_cancelled_or_completed_sequence()
    {
        Assert.False(SequenceEvidence.TryReconstructPlayback(
            AbandonedHistory(ExecutionEventKinds.SequenceCancelled, ExecutionEventKinds.SequenceOutputCancelled), out _));
        Assert.False(SequenceEvidence.TryReconstructPlayback(
            AbandonedHistory(ExecutionEventKinds.SequenceCompleted, ExecutionEventKinds.SequenceOutputCompleted), out _));
    }

    [Fact]
    public void An_abandoned_output_must_have_been_dispatched_and_settles_only_once()
    {
        var history = AbandonedHistory(ExecutionEventKinds.SequenceFailed);
        var duplicate = history.SelectMany((evt, index) => index == 4
            ? new[] { evt, evt with { Sequence = 6 } }
            : [evt with { Sequence = index < 4 ? evt.Sequence : evt.Sequence + 1 }]).ToArray();

        Assert.False(SequenceEvidence.TryReconstructPlayback(duplicate, out _));
        Assert.True(SequenceEvidence.IsLifecycleEvent(ExecutionEventKinds.SequenceOutputAbandoned));
    }

    private static ExecutionEvent[] OneInvocation(Guid runId, Guid revisionId, Guid invocation, long first, string? scope,
        string? outputScope = null)
    {
        var activation = Guid.NewGuid();
        return
        [
            Lifecycle(runId, revisionId, first, ExecutionEventKinds.SequenceStarted, invocation,
                new(invocation, "sequence", null, null, null, null), scope),
            Lifecycle(runId, revisionId, first + 1, ExecutionEventKinds.SequenceOutputDispatched, invocation,
                new(invocation, "sequence", "first", 0, activation, "connection-a"), outputScope ?? scope),
            Lifecycle(runId, revisionId, first + 2, ExecutionEventKinds.SequenceOutputCompleted, invocation,
                new(invocation, "sequence", "first", 0, activation, "connection-a"), scope),
            Lifecycle(runId, revisionId, first + 3, ExecutionEventKinds.SequenceCompleted, invocation,
                new(invocation, "sequence", null, null, null, null), scope)
        ];
    }

    [Fact]
    public void Scoped_playback_reconstructs_one_snapshot_per_pass_invocation_in_event_order()
    {
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        var events = OneInvocation(runId, revisionId, two, 5, "each/2")
            .Concat(OneInvocation(runId, revisionId, one, 1, "each/1")).ToArray();

        Assert.True(SequenceEvidence.TryReconstructScopedPlayback(events, out var snapshots));
        Assert.Equal([("each/1", one), ("each/2", two)], snapshots.Select(item => (item.ScopeId, item.SequenceInvocationId)));
        Assert.All(snapshots, item => Assert.Equal("completed", item.Status));

        // An unfinished later pass is a valid running prefix.
        Assert.True(SequenceEvidence.TryReconstructScopedPlayback(
            OneInvocation(runId, revisionId, one, 1, "each/1").Concat(OneInvocation(runId, revisionId, two, 5, "each/2").Take(2)),
            out var prefix));
        Assert.Equal(["completed", "running"], prefix.Select(item => item.Status));
    }

    [Fact]
    public void Scoped_playback_keeps_an_abandoned_pass_as_a_failed_snapshot_with_an_abandoned_output_beside_completed_passes()
    {
        // Decision 0070 increment 3: a marked For Each records pass k as an ordinary completed pass and the abandoned pass with a distinct
        // abandoned output, so a viewer can group per item and show the abandoned one as outcome-unknown without reading anything else.
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var one = Guid.NewGuid();
        var abandonedPass = AbandonedHistory(ExecutionEventKinds.SequenceFailed)
            .Select(evt => evt with { ScopeId = "each/2", Sequence = evt.Sequence + 10 }).ToArray();
        var events = OneInvocation(runId, revisionId, one, 1, "each/1").Concat(abandonedPass).ToArray();

        Assert.True(SequenceEvidence.TryReconstructScopedPlayback(events, out var snapshots));

        Assert.Equal(["each/1", "each/2"], snapshots.Select(item => item.ScopeId));
        Assert.Equal(["completed", "failed"], snapshots.Select(item => item.Status));
        Assert.Equal(["completed"], snapshots[0].Outputs.Select(output => output.State));
        Assert.Equal(["failed", "abandoned"], snapshots[1].Outputs.Select(output => output.State));
    }

    [Fact]
    public void Scoped_playback_fails_closed_for_top_level_mixed_shared_or_split_scopes()
    {
        var runId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        var passOne = OneInvocation(runId, revisionId, one, 1, "each/1");

        // Top level (no scope) is the single-invocation reader's job; the scoped reader never accepts it.
        Assert.False(SequenceEvidence.TryReconstructScopedPlayback(OneInvocation(runId, revisionId, one, 1, null), out _));
        Assert.True(SequenceEvidence.TryReconstructPlayback(OneInvocation(runId, revisionId, one, 1, null), out _));
        // Mixed top-level and scoped invocations.
        Assert.False(SequenceEvidence.TryReconstructScopedPlayback(
            passOne.Concat(OneInvocation(runId, revisionId, two, 5, null)), out _));
        // Blank scope.
        Assert.False(SequenceEvidence.TryReconstructScopedPlayback(OneInvocation(runId, revisionId, one, 1, " "), out _));
        // Two invocations claiming one pass scope are ambiguous.
        Assert.False(SequenceEvidence.TryReconstructScopedPlayback(
            passOne.Concat(OneInvocation(runId, revisionId, two, 5, "each/1")), out _));
        // One invocation split across scopes (a forged event).
        Assert.False(SequenceEvidence.TryReconstructScopedPlayback(
            OneInvocation(runId, revisionId, one, 1, "each/1", outputScope: "each/2"), out _));
        // The invocation id on the event disagrees with the evidence (cross-invocation forgery).
        Assert.False(SequenceEvidence.TryReconstructScopedPlayback(
            passOne.Select(evt => evt.Sequence == 2 ? evt with { InvocationId = two } : evt), out _));
        // Unreadable lifecycle evidence and no lifecycle events at all.
        Assert.False(SequenceEvidence.TryReconstructScopedPlayback(
            passOne.Select(evt => evt.Sequence == 3 ? evt with { Data = "not-json" } : evt), out _));
        Assert.False(SequenceEvidence.TryReconstructScopedPlayback([], out _));
        // The single-invocation reader still refuses several invocations.
        Assert.False(SequenceEvidence.TryReconstructPlayback(
            passOne.Concat(OneInvocation(runId, revisionId, two, 5, "each/2")), out _));
    }

    private static ExecutionEvent Lifecycle(Guid runId, Guid revisionId, long sequence, string kind, Guid invocationId,
        SequenceLifecycleEvidence evidence, string? scopeId = null) => new(runId, revisionId, sequence,
        DateTimeOffset.UtcNow, kind, evidence.SequenceNodeId, invocationId, evidence.ConnectionId,
        SequenceEvidence.Serialize(evidence)) { ScopeId = scopeId };

    private static ExecutionEvent Descendant(Guid runId, Guid revisionId, long sequence, string kind, string nodeId,
        Guid invocationId, string data) => new(runId, revisionId, sequence, DateTimeOffset.UtcNow, kind,
        nodeId, invocationId, Data: data);

    private static string Lineage(Guid sequenceId, string outputId, int ordinal, Guid activationId,
        string connectionId, Guid? modelCallId = null, string? outcome = null)
    {
        var lineage = new
        {
            sequenceInvocationId = sequenceId,
            sequenceNodeId = "sequence",
            outputId,
            ordinal,
            outputActivationId = activationId,
            connectionId
        };
        return JsonSerializer.Serialize(new { sequenceLineage = lineage, modelCallId, outcome });
    }
}
