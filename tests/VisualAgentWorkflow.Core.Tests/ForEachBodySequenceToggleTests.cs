using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0070, inline Sequence in For Each, increment 3: the Studio toggle is <see cref="GraphEditing.SetForEachBodySequence"/>. It writes or
/// clears the persisted marker, refuses a node that is not a For Each and a graph the marker would not make valid, and the marker survives the editing
/// round trips the Studio inspector exercises (retype, normalization, duplication, serialization).
/// </summary>
public sealed class ForEachBodySequenceToggleTests
{
    private static WorkflowDefinition Marked() => ForEachBodySequenceMarkerTests.Marked();
    private static WorkflowDefinition Unmarked() => ForEachBodySequenceMarkerTests.Marked(mark: false);

    private static WorkflowDefinition Unmark(WorkflowDefinition definition) => definition with
    {
        Nodes = definition.Nodes.SetItem("each", definition.Nodes["each"] with { ForEach = null })
    };

    private static void AssertMarked(WorkflowDefinition definition) =>
        Assert.Equal(ForEachBodySequenceModes.PerItemBarrier, definition.Nodes["each"].ForEach?.BodySequence);

    [Fact]
    public void Enabling_writes_the_marker_on_an_eligible_unmarked_graph_and_the_graph_then_validates()
    {
        Assert.Null(GraphEditing.ForEachBodySequenceProblem(Unmarked(), "each"));

        var enabled = GraphEditing.SetForEachBodySequence(Unmarked(), "each", true);

        AssertMarked(enabled);
        Assert.True(WorkflowValidator.Validate(enabled).IsEmpty);
        Assert.Equal(WorkflowJson.ComputeHash(Marked()), WorkflowJson.ComputeHash(enabled));
    }

    [Fact]
    public void Disabling_clears_the_marker_and_returns_to_the_draftable_unsupported_issue()
    {
        var disabled = GraphEditing.SetForEachBodySequence(Marked(), "each", false);

        Assert.Null(disabled.Nodes["each"].ForEach);
        Assert.Contains(WorkflowValidator.Validate(disabled), issue => issue.Code == "foreach.sequence.unsupported");
        Assert.Equal(WorkflowJson.ComputeDraftHash(Unmarked()), WorkflowJson.ComputeDraftHash(disabled));
    }

    [Fact]
    public void Setting_the_state_it_already_has_returns_the_same_definition()
    {
        var marked = Marked();
        var unmarked = Unmarked();

        Assert.Same(marked, GraphEditing.SetForEachBodySequence(marked, "each", true));
        Assert.Same(unmarked, GraphEditing.SetForEachBodySequence(unmarked, "each", false));
    }

    [Theory]
    [InlineData("sequence")]
    [InlineData("step-a")]
    [InlineData("items")]
    public void A_node_that_is_not_a_for_each_is_refused_in_both_directions(string nodeId)
    {
        Assert.Throws<ArgumentException>(() => GraphEditing.SetForEachBodySequence(Unmarked(), nodeId, true));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetForEachBodySequence(Marked(), nodeId, false));
        Assert.NotNull(GraphEditing.ForEachBodySequenceProblem(Unmarked(), nodeId));
    }

    [Fact]
    public void An_unknown_node_is_refused()
    {
        Assert.Throws<ArgumentException>(() => GraphEditing.SetForEachBodySequence(Unmarked(), "missing", true));
    }

    [Fact]
    public void A_loop_cannot_carry_the_marker()
    {
        var loop = ForEachBodySequenceMarkerTests.Marked(mark: false, iteratorType: NodeTypes.Loop);

        Assert.Throws<ArgumentException>(() => GraphEditing.SetForEachBodySequence(loop, "each", true));
    }

    [Theory]
    [InlineData("second-sequence", "foreach.sequence.shape")]
    [InlineData("second-iterator", "foreach.sequence.shape")]
    [InlineData("nested-iterators", "foreach.sequence.shape")]
    [InlineData("wait-route", "foreach.sequence.route")]
    [InlineData("mcp-route", "foreach.sequence.route")]
    [InlineData("agent-with-tools", "foreach.sequence.route")]
    [InlineData("single-output", "foreach.sequence.shape")]
    [InlineData("marker-without-sequence", "foreach.sequence.shape")]
    [InlineData("route-reaches-back", "loop.feedback.cycle")]
    public void Enabling_a_graph_the_marker_would_not_make_valid_is_refused_with_the_validator_wording_and_changes_nothing(string shape, string code)
    {
        var graph = Unmark(ForEachBodySequenceMarkerTests.Mutated(shape));
        var expected = WorkflowValidator.Validate(graph with
        {
            Nodes = graph.Nodes.SetItem("each", graph.Nodes["each"] with { ForEach = new(ForEachBodySequenceModes.PerItemBarrier) })
        }).First(issue => issue.Code == code);

        var problem = GraphEditing.ForEachBodySequenceProblem(graph, "each");
        var thrown = Assert.Throws<ArgumentException>(() => GraphEditing.SetForEachBodySequence(graph, "each", true));

        Assert.NotNull(problem);
        Assert.Contains(expected.Message, problem);
        Assert.Contains(expected.Message, thrown.Message);
        Assert.Null(graph.Nodes["each"].ForEach);
    }

    [Fact]
    public void Disabling_works_on_a_marked_graph_that_is_no_longer_valid_so_the_author_can_always_back_out()
    {
        var broken = ForEachBodySequenceMarkerTests.Mutated("wait-route");
        Assert.Contains(WorkflowValidator.Validate(broken), issue => issue.Code == "foreach.sequence.route");

        // The route code is not draftable, so ReplaceNode refuses to edit the broken graph; the toggle still has to clear the marker.
        var cleared = GraphEditing.SetForEachBodySequence(broken, "each", false);

        Assert.Null(cleared.Nodes["each"].ForEach);
        Assert.DoesNotContain(WorkflowValidator.Validate(cleared), issue => issue.Code == "foreach.sequence.route");
    }

    // ---- Round trip matrix for the Studio toggle ----

    [Fact]
    public void Retyping_the_array_element_type_and_replacing_other_nodes_keeps_the_marker()
    {
        var retyped = GraphEditing.ReplaceNode(Marked(), "each", Marked().Nodes["each"] with { ArrayElementType = WorkflowDataTypes.String });
        AssertMarked(retyped);

        var replaced = GraphEditing.ReplaceNode(retyped, "step-a", new(NodeTypes.SequenceUppercase, "1.0.0"));
        AssertMarked(replaced);
        Assert.True(WorkflowValidator.Validate(replaced).IsEmpty);
    }

    [Fact]
    public void Normalizing_and_serializing_a_toggled_definition_keeps_the_marker()
    {
        var enabled = GraphEditing.SetForEachBodySequence(Unmarked(), "each", true);

        AssertMarked(WorkflowSchemaNormalization.NormalizeForEditing(enabled));
        AssertMarked(WorkflowSchemaNormalization.NormalizeForEditingWithProvenance(enabled).Definition!);
        AssertMarked(WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(enabled)));
        AssertMarked(WorkflowJson.Deserialize(WorkflowJson.Serialize(enabled)));
        Assert.Equal(WorkflowJson.ComputeHash(enabled), WorkflowJson.ComputeHash(WorkflowSchemaNormalization.NormalizeForEditing(enabled)));
    }

    [Fact]
    public void Duplicating_the_marked_for_each_keeps_the_original_marker_and_does_not_mark_the_unconnected_copy()
    {
        var duplicated = GraphEditing.DuplicateNode(Marked(), "each");

        AssertMarked(duplicated.Definition);
        Assert.Null(duplicated.Definition.Nodes[duplicated.NodeId].ForEach);
        Assert.Equal(1, duplicated.Definition.Nodes.Values.Count(node => node.ForEach is not null));
    }

    [Fact]
    public void Toggling_off_and_on_is_reversible_snapshot_to_snapshot_for_undo()
    {
        var history = new Stack<WorkflowDefinition>();
        var current = Unmarked();
        history.Push(current);
        current = GraphEditing.SetForEachBodySequence(current, "each", true);
        history.Push(current);
        current = GraphEditing.SetForEachBodySequence(current, "each", false);

        Assert.Null(current.Nodes["each"].ForEach);
        Assert.Equal(WorkflowJson.ComputeHash(Marked()), WorkflowJson.ComputeHash(history.Pop()));
        Assert.Equal(WorkflowJson.ComputeDraftHash(Unmarked()), WorkflowJson.ComputeDraftHash(history.Pop()));
    }
}
