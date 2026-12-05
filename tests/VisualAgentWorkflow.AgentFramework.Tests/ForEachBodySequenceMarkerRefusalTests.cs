using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, inline Sequence in For Each, increment 2: validation admits a correctly shaped marker, and a revision may be published or
/// rehydrated from storage, but only the ordinary top-level runner entry with a nonzero abandon grace runs it. Every other entry (and the
/// ordinary entry without a grace) refuses with <c>foreach.sequence.entry</c> before any event, including a rehydrated revision.
/// </summary>
public sealed class ForEachBodySequenceMarkerRefusalTests
{
    private const string Code = "foreach.sequence.entry";

    private static WorkflowDefinition Marked(bool mark = true)
    {
        var definition = ForEachBodyLocalSequenceRunnerTests.ThreeItemBarrierWorkflow();
        return mark
            ? definition with { Nodes = definition.Nodes.SetItem("each", definition.Nodes["each"] with { ForEach = new(ForEachBodySequenceModes.PerItemBarrier) }) }
            : definition;
    }

    private static WorkflowRevision Rehydrated(WorkflowDefinition definition) => WorkflowRevision.Rehydrate(Guid.NewGuid(), definition,
        "stored", null, DateTimeOffset.UtcNow, WorkflowJson.ComputeHash(definition));

    [Fact]
    public void The_marked_definition_is_valid_to_edit_and_publishes_while_the_unmarked_shape_is_still_a_plain_validation_failure()
    {
        var definition = Marked();

        Assert.Empty(WorkflowValidator.Validate(definition));
        Assert.NotNull(WorkflowRevision.Create(definition, "author"));
        Assert.DoesNotContain(Code, Assert.Throws<ArgumentException>(() => WorkflowRevision.Create(Marked(mark: false), "author")).Message);
    }

    [Fact]
    public async Task Every_public_runner_entry_without_a_grace_refuses_a_rehydrated_marked_revision_before_any_event()
    {
        var revision = Rehydrated(Marked());
        var events = 0;
        ValueTask Count(ExecutionEvent _) { events++; return ValueTask.CompletedTask; }
        var runner = new WorkflowRunner();

        Assert.Contains(Code, (await Assert.ThrowsAnyAsync<ArgumentException>(() => runner.ExecuteAsync(Guid.NewGuid(), revision, "in", Count))).Message);
        Assert.Contains(Code, (await Assert.ThrowsAnyAsync<ArgumentException>(() => runner.ExecuteWithOutcomeAsync(Guid.NewGuid(), revision, "in", null, Count))).Message);
        // The internal body-local barrier seam and the proof seams share the same funnel and are refused too.
        Assert.Contains(Code, (await Assert.ThrowsAnyAsync<ArgumentException>(() => runner.ExecuteBodyLocalSequenceBarrierProofAsync(Guid.NewGuid(), revision, "in", Count))).Message);
        // With a grace the ordinary entry would run it, but the internal proof seams stay refused for a marked definition.
        Assert.Contains(Code, (await Assert.ThrowsAnyAsync<ArgumentException>(() => new WorkflowRunner() { SequenceAbandonGrace = TimeSpan.FromSeconds(1) }
            .ExecuteBodyLocalSequenceBarrierProofAsync(Guid.NewGuid(), revision, "in", Count))).Message);
        Assert.Equal(0, events);
    }

    [Fact]
    public void Checkpoint_admission_refuses_a_marked_definition_with_the_named_code_ahead_of_the_allowlist()
    {
        Assert.Contains(Code, Assert.ThrowsAny<ArgumentException>(() => WorkflowRunner.ValidateCheckpointGraph(Marked(), allowLoopCheckpointRecovery: true,
            allowForEachCheckpointRecovery: true)).Message);
    }

    [Fact]
    public async Task The_agent_executor_does_not_refuse_a_marked_revision_at_its_own_entry_because_the_run_entry_decides()
    {
        // The executor runs inside a run whose entry already applied the rules; it only validates the definition, which admits the marker.
        var executor = new AgentNodeExecutor([], null!);
        var invocation = new NodeInvocationContext(Guid.NewGuid(), Rehydrated(Marked()), "agent-a", Guid.NewGuid(), (_, _) => ValueTask.CompletedTask);

        var error = await Record.ExceptionAsync(() => executor.ExecuteAsync(invocation, "in"));

        Assert.DoesNotContain(Code, error?.Message ?? "");
    }

    [Theory]
    [InlineData(ForEachSequenceEntry.Ordinary, null, "nonzero abandon grace")]
    [InlineData(ForEachSequenceEntry.Ordinary, 0, "nonzero abandon grace")]
    [InlineData(ForEachSequenceEntry.Service, null, "SequenceDrainOptions")]
    [InlineData(ForEachSequenceEntry.Service, 0, "WorkflowStudio:SequenceAbandonGrace")]
    [InlineData(ForEachSequenceEntry.Controlled, 5, "controlled runs")]
    [InlineData(ForEachSequenceEntry.Checkpoint, 5, "checkpoint runs")]
    [InlineData(ForEachSequenceEntry.Resume, 5, "resuming a run")]
    [InlineData(ForEachSequenceEntry.ChildCall, 5, "child workflow run")]
    [InlineData(ForEachSequenceEntry.Nested, 5, "top-level run")]
    public void The_execution_refusal_names_the_node_and_the_reason_per_entry(ForEachSequenceEntry entry, int? graceSeconds, string reason)
    {
        var refusal = Assert.IsType<ValidationIssue>(WorkflowValidator.ExecutionRefusal(Marked(), entry, graceSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null));

        Assert.Equal(Code, refusal.Code);
        Assert.Equal("nodes.each.forEach", refusal.Path);
        Assert.Contains(reason, refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(WorkflowValidator.ExecutionRefusal(Marked(mark: false), entry, null));
    }

    [Fact]
    public void Only_the_ordinary_and_service_entries_with_a_nonzero_grace_may_run_a_marked_definition()
    {
        Assert.Null(WorkflowValidator.ExecutionRefusal(Marked(), ForEachSequenceEntry.Service, TimeSpan.FromMilliseconds(1)));
        Assert.NotNull(WorkflowValidator.ExecutionRefusal(Marked(), ForEachSequenceEntry.Service));
        Assert.NotNull(WorkflowValidator.ExecutionRefusal(Marked(), ForEachSequenceEntry.Service, TimeSpan.Zero));
        Assert.NotNull(WorkflowValidator.ExecutionRefusal(Marked(), ForEachSequenceEntry.Controlled, TimeSpan.FromSeconds(5)));
        Assert.Null(WorkflowValidator.ExecutionRefusal(Marked(), ForEachSequenceEntry.Ordinary, TimeSpan.FromMilliseconds(1)));
        Assert.NotNull(WorkflowValidator.ExecutionRefusal(Marked(), ForEachSequenceEntry.Ordinary));
        Assert.NotNull(WorkflowValidator.ExecutionRefusal(Marked(), ForEachSequenceEntry.Ordinary, TimeSpan.Zero));
        Assert.NotNull(WorkflowValidator.ExecutionRefusal(Marked(), ForEachSequenceEntry.Ordinary, TimeSpan.FromSeconds(-1)));
    }
}
