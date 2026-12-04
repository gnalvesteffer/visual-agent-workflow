using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0070, "Studio extract-to-child action: shipped, and the draftability ruling (2026-12-03)": the inline Sequence in a
/// For Each body (<c>foreach.sequence.unsupported</c>, unified schema) is an editable, saveable draft and nothing more. These
/// tests pin the "draftable but still refused" matrix at Core, plus the negative pins that keep the rule an exact-code match.
/// </summary>
public sealed class ForEachSequenceDraftabilityTests
{
    private const string Code = "foreach.sequence.unsupported";

    private static ConnectionDefinition Execution(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "execution");

    private static ConnectionDefinition Data(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "data");

    [Fact]
    public void The_inline_draft_round_trips_stably_and_canonically()
    {
        var source = WorkflowChildExtractionTests.InlineSource();

        var first = WorkflowJson.SerializeDraft(source);
        var restored = WorkflowJson.DeserializeDraft(first);
        var second = WorkflowJson.SerializeDraft(restored);

        Assert.Equal(first, second);
        Assert.Equal(WorkflowJson.ComputeDraftHash(source), WorkflowJson.ComputeDraftHash(restored));
        Assert.Equal(first, WorkflowJson.SerializeDraft(WorkflowJson.DeserializeDraft(second)));
    }

    [Fact]
    public void Strict_serialization_and_revision_creation_refuse_the_inline_draft_with_the_diagnostic()
    {
        var source = WorkflowChildExtractionTests.InlineSource();
        Assert.NotEmpty(WorkflowJson.SerializeDraft(source)); // the draft path accepts it

        var strict = Assert.Throws<ArgumentException>(() => WorkflowJson.Serialize(source));
        Assert.Contains(Code, strict.Message, StringComparison.Ordinal);
        var revision = Assert.Throws<ArgumentException>(() => WorkflowRevision.Create(source, "test"));
        Assert.Contains(Code, revision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Draft_promotion_creates_a_candidate_but_refuses_to_promote_the_inline_draft()
    {
        var source = WorkflowChildExtractionTests.InlineSource();

        var candidate = WorkflowDraftPromotionCandidate.Create(source, WorkflowLayout.Create(source), 1);

        Assert.Contains(candidate.Diagnostics, issue => issue.Code == Code);
        Assert.Equal(WorkflowSchemaVersions.UnifiedWorkflowGraph, candidate.Definition.SchemaVersion);
        var refusal = Assert.Throws<ArgumentException>(() => WorkflowDraftPromotion.TryPromote(candidate, "test"));
        Assert.Contains("1.49 or 1.50", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Draft_validation_lists_the_code_as_the_only_issue_and_it_is_draftable_while_strict_validation_still_reports_it()
    {
        var source = WorkflowChildExtractionTests.InlineSource();

        var issues = WorkflowValidator.Validate(source);

        // The inline shape also trips other structural codes (graph.cycle, sequence.*); every one of them is already draftable.
        var issue = Assert.Single(issues, candidate => candidate.Code == Code);
        Assert.Equal("nodes.each", issue.Path);
        Assert.True(WorkflowJson.HasOnlyDraftableIssues(source));
        Assert.Throws<ArgumentException>(() => WorkflowValidator.ThrowIfInvalid(source));
    }

    /// <summary>Two Breaks in one For Each body: <c>foreach.break.multiple</c>, an exact other <c>foreach.*</c> code that must stay non-draftable.</summary>
    private static WorkflowDefinition TwoBreaks() =>
        ForEachNodeTests.BreakWorkflow(nodes: nodes =>
        {
            nodes["cond2"] = new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", "also") };
            nodes["break2"] = new(NodeTypes.Break, "1.0.0");
            return nodes;
        }, execution: edges => edges.Remove("cond-step")
            .Add("cond-cond2", Execution("cond", "false", "cond2", "execute"))
            .Add("cond2-break", Execution("cond2", "true", "break2", "execute"))
            .Add("cond2-step", Execution("cond2", "false", "step", "execute"))) is var definition
            ? definition with { Connections = definition.Connections.Add("item-cond2", Data("each", "item", "cond2", "in")) }
            : throw new InvalidOperationException();

    [Fact]
    public void Another_foreach_code_stays_non_draftable()
    {
        var definition = TwoBreaks();
        Assert.Contains(WorkflowValidator.Validate(definition), issue => issue.Code == "foreach.break.multiple");

        Assert.False(WorkflowJson.HasOnlyDraftableIssues(definition));
        var refusal = Assert.Throws<ArgumentException>(() => WorkflowJson.SerializeDraft(definition));
        Assert.Contains("Draft structure is invalid", refusal.Message, StringComparison.Ordinal);
    }
}
