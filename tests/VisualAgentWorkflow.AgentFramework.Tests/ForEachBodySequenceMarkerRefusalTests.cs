using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, inline Sequence in For Each, increment 1: validation admits a correctly shaped marker so it can be edited, saved and
/// packaged, but nothing runs it. Every run entry must refuse a marked definition with <c>foreach.sequence.entry</c>, including a revision
/// that was rehydrated from storage without validation (so the publish-time refusal in <c>WorkflowRevision.Create</c> was skipped).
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
    public void The_marked_definition_is_valid_to_edit_but_cannot_become_a_revision()
    {
        var definition = Marked();

        Assert.Empty(WorkflowValidator.Validate(definition));
        Assert.Contains(Code, Assert.Throws<ArgumentException>(() => WorkflowRevision.Create(definition, "author")).Message);
        // Unmarked definitions are untouched: the same graph without the marker is still a plain validation failure, not an entry refusal.
        Assert.DoesNotContain(Code, Assert.Throws<ArgumentException>(() => WorkflowRevision.Create(Marked(mark: false), "author")).Message);
    }

    [Fact]
    public async Task Every_public_runner_entry_refuses_a_rehydrated_marked_revision_before_any_event()
    {
        var revision = Rehydrated(Marked());
        var events = 0;
        ValueTask Count(ExecutionEvent _) { events++; return ValueTask.CompletedTask; }
        var runner = new WorkflowRunner();

        Assert.Contains(Code, (await Assert.ThrowsAsync<ArgumentException>(() => runner.ExecuteAsync(Guid.NewGuid(), revision, "in", Count))).Message);
        Assert.Contains(Code, (await Assert.ThrowsAnyAsync<ArgumentException>(() => runner.ExecuteWithOutcomeAsync(Guid.NewGuid(), revision, "in", null, Count))).Message);
        // The internal body-local barrier seam and the proof seams share the same funnel and are refused too.
        Assert.Contains(Code, (await Assert.ThrowsAsync<ArgumentException>(() => runner.ExecuteBodyLocalSequenceBarrierProofAsync(Guid.NewGuid(), revision, "in", Count))).Message);
        Assert.Equal(0, events);
    }

    [Fact]
    public void Checkpoint_admission_refuses_a_marked_definition_with_the_named_code()
    {
        Assert.Contains(Code, Assert.Throws<ArgumentException>(() => WorkflowRunner.ValidateCheckpointGraph(Marked(), allowLoopCheckpointRecovery: true,
            allowForEachCheckpointRecovery: true)).Message);
    }

    [Fact]
    public async Task The_agent_executor_refuses_a_marked_revision_at_its_own_entry()
    {
        var executor = new AgentNodeExecutor([], null!);
        var invocation = new NodeInvocationContext(Guid.NewGuid(), Rehydrated(Marked()), "step-a", Guid.NewGuid(), (_, _) => ValueTask.CompletedTask);

        Assert.Contains(Code, (await Assert.ThrowsAsync<ArgumentException>(() => executor.ExecuteAsync(invocation, "in"))).Message);
    }

    [Fact]
    public void The_execution_refusal_names_the_node_and_member_and_leaves_unmarked_definitions_alone()
    {
        var refusal = Assert.IsType<ValidationIssue>(WorkflowValidator.ExecutionRefusal(Marked()));

        Assert.Equal(Code, refusal.Code);
        Assert.Equal("nodes.each.forEach", refusal.Path);
        Assert.Null(WorkflowValidator.ExecutionRefusal(Marked(mark: false)));
    }
}
