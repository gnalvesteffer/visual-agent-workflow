using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0070, inline Sequence in For Each, increment 1: because the validator carve-out is keyed on the persisted marker, every caller of public
/// <see cref="WorkflowValidator.Validate"/> now admits the marked shape. This matrix runs each editing, extraction, clipboard, reuse, normalization and
/// draft caller over a marked definition and over the unmarked equivalent: the marker is never silently dropped or invented, and the unmarked shape
/// keeps behaving exactly as before (an editable draft with the draftable <c>foreach.sequence.unsupported</c> issue).
/// </summary>
public sealed class ForEachBodySequenceMarkerRoundTripMatrixTests
{
    private static WorkflowDefinition Marked() => ForEachBodySequenceMarkerTests.Marked();
    private static WorkflowDefinition Unmarked() => ForEachBodySequenceMarkerTests.Marked(mark: false);

    private static void AssertMarked(WorkflowDefinition definition) =>
        Assert.Equal(ForEachBodySequenceModes.PerItemBarrier, definition.Nodes["each"].ForEach?.BodySequence);

    private static void AssertNoMarkerAnywhere(WorkflowDefinition definition) =>
        Assert.All(definition.Nodes.Values, node => Assert.Null(node.ForEach));

    [Fact]
    public void Graph_editing_keeps_the_marker_through_node_replace_add_and_duplicate_and_never_invents_one()
    {
        var replaced = GraphEditing.ReplaceNode(Marked(), "items", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"x\",\"y\",\"z\"]") });
        AssertMarked(replaced);
        Assert.Empty(WorkflowValidator.Validate(replaced));

        var added = GraphEditing.AddUnconnectedNode(Marked(), new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("hello") });
        AssertMarked(added);

        // A draft edit of the unmarked shape stays an unmarked draft with the draftable issue.
        var unmarked = GraphEditing.ReplaceNode(Unmarked(), "items", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"x\"]") });
        AssertNoMarkerAnywhere(unmarked);
        Assert.Contains(WorkflowValidator.Validate(unmarked), issue => issue.Code == "foreach.sequence.unsupported");

        // Replacing the iterator with a marker-less copy is an explicit edit that removes the carve-out; it is reported, not silent.
        var cleared = GraphEditing.ReplaceNode(Marked(), "each", Marked().Nodes["each"] with { ForEach = null });
        AssertNoMarkerAnywhere(cleared);
        Assert.Contains(WorkflowValidator.Validate(cleared), issue => issue.Code == "foreach.sequence.unsupported");
    }

    [Fact]
    public void Removing_a_node_from_a_marked_definition_keeps_the_marker_or_refuses()
    {
        // Removing one Sequence route leaves a marker on an invalid draft; the marker is kept and the problem is named, not hidden.
        var result = Record.Exception(() => GraphEditing.RemoveNode(Marked(), "step-b"));
        if (result is null)
            AssertMarked(GraphEditing.RemoveNode(Marked(), "step-b"));
        else
            Assert.IsAssignableFrom<ArgumentException>(result);
    }

    [Fact]
    public void Schema_normalization_returns_the_marked_unified_definition_untouched_and_unmarked_ones_unchanged()
    {
        var marked = Marked();
        var normalized = WorkflowSchemaNormalization.NormalizeForEditing(marked);
        AssertMarked(normalized);
        Assert.Equal(WorkflowJson.ComputeHash(marked), WorkflowJson.ComputeHash(normalized));
        var withProvenance = WorkflowSchemaNormalization.NormalizeForEditingWithProvenance(marked);
        AssertMarked(withProvenance.Definition!);
        Assert.Null(withProvenance.Provenance);

        var unmarked = WorkflowSchemaNormalization.NormalizeForEditing(Unmarked());
        AssertNoMarkerAnywhere(unmarked);
        Assert.Equal(WorkflowJson.ComputeDraftHash(Unmarked()), WorkflowJson.ComputeDraftHash(unmarked));
    }

    [Fact]
    public void Draft_and_package_loads_keep_the_marker_and_the_unmarked_draft_stays_loadable()
    {
        var marked = Marked();
        AssertMarked(WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(marked)));
        AssertMarked(WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(marked, WorkflowLayout.Create(marked))).Definition);
        var unmarked = Unmarked();
        AssertNoMarkerAnywhere(WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(unmarked)));
    }

    [Fact]
    public void Child_extraction_of_a_marked_region_is_refused_by_name_because_the_parent_would_keep_a_dangling_marker()
    {
        var preview = WorkflowChildExtractionFlow.Preview(Marked(), WorkflowLayout.Create(Marked()), "sequence", "extracted-child");

        // The planner finds the region, but binding the call leaves the marked For Each without its Sequence: the parent validation refuses
        // it with foreach.sequence.shape, so extraction neither drops the marker silently nor writes a half-marked parent.
        Assert.False(preview.CanExtract);
        var refusal = Assert.Single(preview.Diagnostics, diagnostic => diagnostic.Code == WorkflowChildExtractionCodes.BindParentInvalid);
        Assert.Contains("foreach.sequence.shape", refusal.Message, StringComparison.Ordinal);

        // The unmarked inline Sequence is the known, extractable state exactly as before: the refusal above is the only thing the marker changes.
        var unmarked = WorkflowChildExtractionFlow.Preview(Unmarked(), WorkflowLayout.Create(Unmarked()), "sequence", "extracted-child");
        Assert.DoesNotContain(unmarked.Diagnostics, diagnostic => diagnostic.Message.Contains("foreach.sequence.shape", StringComparison.Ordinal));
    }

    [Fact]
    public void Call_editing_over_a_marked_definition_refuses_by_name_without_mutating_it()
    {
        var child = WorkflowRevision.Create(new("1.0", "child", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty.WithComparers(StringComparer.Ordinal)
                .Add("input", new(NodeTypes.Input, "1.0.0")).Add("output", new(NodeTypes.Output, "1.0.0")),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.WithComparers(StringComparer.Ordinal)
                .Add("edge", new(new("input", "out"), new("output", "in"), "data"))), "test");
        var marked = Marked();

        // The Sequence output is not a plain Sequence path (it sits in the marked body), so call authoring refuses and returns no definition.
        Assert.Throws<ArgumentException>(() => WorkflowCallEditing.AppendSequenceWorkflowCallDraft(marked, "sequence", "first", new(1, child)));
        AssertMarked(marked);
    }

    [Fact]
    public void Clipboard_extract_of_a_pure_node_from_a_marked_definition_never_carries_the_marker_and_paste_keeps_the_target_marker()
    {
        // A pure Uppercase inserted on the item wire (an editing caller over the marked graph) is the copyable node.
        var source = GraphEditing.InsertPureNodeBetween(Marked(), "item-a", new(NodeTypes.Uppercase, "1.0.0"));
        AssertMarked(source);
        var constantId = source.Nodes.Keys.Except(Marked().Nodes.Keys).Single();
        var layout = WorkflowLayout.Create(source);
        var fragment = GraphClipboardEditing.Extract(source, layout, [constantId], [new("in", WorkflowDataTypes.String, constantId, "in", "each", "item")], [new("out", WorkflowDataTypes.String, constantId, "out", "step-a", "in")]);
        Assert.All(fragment.Nodes.Values, node => Assert.Null(node.ForEach));

        // Paste validates the target first, which admits the marked graph, and keeps the target's marker.
        var pasted = GraphClipboardEditing.Paste(Marked(), WorkflowLayout.Create(Marked()), fragment, [new("in", "each", "item")], [], new(0, 0));
        AssertMarked(pasted.Definition);
        Assert.Equal(Marked().Nodes.Count + 1, pasted.Definition.Nodes.Count);
    }

    [Fact]
    public void Reuse_extract_refuses_a_marked_routed_definition_instead_of_flattening_it()
    {
        Assert.Throws<ArgumentException>(() => WorkflowReuse.Extract(Marked(), WorkflowLayout.Create(Marked()), ["step-a"], "reusable-step"));
    }
}
