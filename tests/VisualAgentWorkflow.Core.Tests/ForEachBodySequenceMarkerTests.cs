using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0070, inline Sequence in For Each, increment 1: the persisted marker and the marker-keyed validator carve-out run through
/// public <see cref="WorkflowValidator.Validate"/>. The negative cycle suite is first; every rejected shape must name a code.
/// </summary>
public sealed class ForEachBodySequenceMarkerTests
{
    private static ConnectionDefinition Execution(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "execution");

    private static WorkflowDefinition WithItemFeeds(WorkflowDefinition definition, params string[] stepIds) => definition with
    {
        Connections = stepIds.Aggregate(definition.Connections, (edges, step) =>
            edges.Add($"item-{step}", new(new("each", "item"), new(step, "in"), "data")))
    };

    /// <summary>The body-local barrier graph with the marker on its For Each; <paramref name="mark"/> false leaves it unmarked.</summary>
    internal static WorkflowDefinition Marked(
        Func<ImmutableSortedDictionary<string, NodeDefinition>.Builder, ImmutableSortedDictionary<string, NodeDefinition>.Builder>? nodes = null,
        Func<ImmutableSortedDictionary<string, ConnectionDefinition>, ImmutableSortedDictionary<string, ConnectionDefinition>>? execution = null,
        bool mark = true,
        string iteratorType = NodeTypes.ForEach)
    {
        var definition = BodyLocalSequenceBarrierTests.BarrierWorkflow(nodes, execution, iteratorType);
        return mark
            ? definition with { Nodes = definition.Nodes.SetItem("each", definition.Nodes["each"] with { ForEach = new(ForEachBodySequenceModes.PerItemBarrier) }) }
            : definition;
    }

    private static string Describe(WorkflowDefinition definition) =>
        string.Join("; ", WorkflowValidator.Validate(definition).Select(issue => $"{issue.Code}@{issue.Path}"));

    [Fact]
    public void A_correct_marked_shape_validates_cleanly_through_public_validate()
    {
        var definition = Marked();

        Assert.True(WorkflowValidator.Validate(definition).IsEmpty, Describe(definition));
        Assert.Contains(WorkflowValidator.Validate(Marked(mark: false)), issue => issue.Code == "foreach.sequence.unsupported");
    }

    [Fact]
    public void A_marker_and_agent_and_uppercase_routes_with_four_outputs_validate()
    {
        var definition = WithItemFeeds(Marked(nodes: nodes =>
        {
            nodes["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second"), new("third", "Third"), new("fourth", "Fourth")]) };
            nodes["step-c"] = new(NodeTypes.SequenceReverse, "1.0.0");
            nodes["step-d"] = new(NodeTypes.SequenceUppercase, "1.0.0");
            return nodes;
        }, execution: edges => edges
            .Add("third-c", Execution("sequence", "then.third", "step-c", "execute"))
            .Add("fourth-d", Execution("sequence", "then.fourth", "step-d", "execute"))
            .Add("return-c", Execution("step-c", "then", "each", "feedback"))
            .Add("return-d", Execution("step-d", "then", "each", "feedback"))), "step-c", "step-d");

        Assert.True(WorkflowValidator.Validate(definition).IsEmpty, Describe(definition));
    }

    // ---- Negative cycle suite (public Validate) ----

    public static TheoryData<string, string> Rejected => new()
    {
        { "route-reaches-back", "loop.feedback.cycle" },
        { "extra-feedback", "loop.feedback.cardinality" },
        { "hidden-cycle", "loop.feedback.multiple-owner" },
        { "second-sequence", "foreach.sequence.shape" },
        { "second-iterator", "foreach.sequence.shape" },
        { "nested-iterators", "foreach.sequence.shape" },
        { "break", "foreach.break.nonlinear" },
        { "marker-without-sequence", "foreach.sequence.shape" },
        { "sequence-outside-body", "loop.feedback.root" },
        { "wait-route", "foreach.sequence.route" },
        { "mcp-route", "foreach.sequence.route" },
        { "agent-with-tools", "foreach.sequence.route" },
        { "single-output", "foreach.sequence.shape" },
        { "marker-on-loop", "foreach.bodySequence.node" },
        { "marker-on-agent", "foreach.bodySequence.node" },
        { "unknown-value", "foreach.bodySequence.unknown" },
        { "empty-member", "foreach.bodySequence.unknown" },
    };

    internal static WorkflowDefinition Mutated(string name) => name switch
    {
        // step-b reaches back to the Sequence instead of returning.
        "route-reaches-back" => Marked(execution: edges => edges.SetItem("return-b", Execution("step-b", "then", "sequence", "execute"))),
        // a third feedback edge that is not a joined Sequence output return: the body anchor returns directly too.
        "extra-feedback" => Marked(execution: edges => edges.Add("direct", Execution("body", "then", "each", "feedback"))),
        // a cycle hidden between the routes: step-a feeds step-b and step-b feeds step-a.
        "hidden-cycle" => Marked(execution: edges => edges.SetItem("return-a", Execution("step-a", "then", "step-b", "execute"))
            .SetItem("return-b", Execution("step-b", "then", "step-a", "execute"))),
        "second-sequence" => Marked(nodes: nodes =>
        {
            nodes["inner"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("x", "X"), new("y", "Y")]) };
            nodes["step-c"] = new(NodeTypes.SequenceReverse, "1.0.0");
            return nodes;
        }, execution: edges => edges.SetItem("second-b", Execution("sequence", "then.second", "inner", "execute"))
            .Add("inner-b", Execution("inner", "then.x", "step-b", "execute"))
            .Add("inner-c", Execution("inner", "then.y", "step-c", "execute"))
            .Add("return-c", Execution("step-c", "then", "each", "feedback"))),
        "second-iterator" => Marked(nodes: nodes =>
        {
            nodes["each2"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String };
            nodes["body2"] = new(NodeTypes.LoopBody, "1.0.0");
            return nodes;
        }),
        "nested-iterators" => Marked(nodes: nodes =>
        {
            nodes["inner-each"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String };
            nodes["inner-body"] = new(NodeTypes.LoopBody, "1.0.0");
            return nodes;
        }, execution: edges => edges.SetItem("first-a", Execution("sequence", "then.first", "inner-each", "execute"))
            .Add("inner-start", Execution("inner-each", "body", "inner-body", "execute"))
            .Add("inner-ret", Execution("inner-body", "then", "inner-each", "feedback"))
            .Add("inner-done", Execution("inner-each", "completed", "step-a", "execute"))),
        "break" => Marked(nodes: nodes =>
        {
            nodes["stop"] = new(NodeTypes.Break, "1.0.0");
            return nodes;
        }, execution: edges => edges.SetItem("first-a", Execution("sequence", "then.first", "stop", "execute")).Remove("return-a")),
        "marker-without-sequence" => Marked(nodes: nodes => { nodes.Remove("sequence"); nodes.Remove("step-b"); return nodes; },
            execution: edges => edges.Remove("body-sequence").Remove("first-a").Remove("second-b").Remove("return-b")
                .SetItem("return-a", Execution("body", "then", "each", "feedback"))),
        "sequence-outside-body" => Marked(execution: edges => edges.SetItem("body-sequence", Execution("body", "then", "each", "feedback"))
            .Remove("first-a").Remove("second-b").Remove("return-a").Remove("return-b")
            .SetItem("start", Execution("input", "then", "sequence", "execute"))),
        "wait-route" => Marked(nodes: nodes => { nodes["step-b"] = new(NodeTypes.Wait, "1.0.0"); return nodes; }),
        "mcp-route" => Marked(nodes: nodes => { nodes["step-b"] = new(NodeTypes.McpTool, "1.0.0"); return nodes; }),
        "agent-with-tools" => AgentRoute(tools: true),
        "single-output" => Marked(nodes: nodes =>
        {
            nodes["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First")]) };
            nodes.Remove("step-b");
            return nodes;
        }, execution: edges => edges.Remove("second-b").Remove("return-b")),
        "marker-on-loop" => Marked(iteratorType: NodeTypes.Loop),
        "marker-on-agent" => Marked() with
        {
            Nodes = Marked().Nodes.SetItem("step-b", Marked().Nodes["step-b"] with { ForEach = new(ForEachBodySequenceModes.PerItemBarrier) })
        },
        "unknown-value" => Marked() with
        {
            Nodes = Marked().Nodes.SetItem("each", Marked().Nodes["each"] with { ForEach = new("per-pass-barrier") })
        },
        "empty-member" => Marked() with
        {
            Nodes = Marked().Nodes.SetItem("each", Marked().Nodes["each"] with { ForEach = new((string?)null) })
        },
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    /// <summary>The second route is an Agent (its return leaves through its <c>out</c> pin); <paramref name="tools"/> binds one tool.</summary>
    private static WorkflowDefinition AgentRoute(bool tools) => WithItemFeeds(Marked(nodes: nodes =>
    {
        nodes["step-b"] = new(NodeTypes.Agent, "1.0.0")
        {
            Agent = new("test-provider", null, "Rewrite the item.", tools ? [new("binding", new string('a', 64))] : [])
        };
        return nodes;
    }, execution: edges => edges.SetItem("return-b", Execution("step-b", "out", "each", "feedback"))));

    [Fact]
    public void An_agent_route_without_tools_validates_so_the_tool_refusal_is_the_only_difference()
    {
        var definition = AgentRoute(tools: false);

        Assert.True(WorkflowValidator.Validate(definition).IsEmpty, Describe(definition));
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public void A_marked_shape_that_is_not_the_admitted_one_is_rejected_with_a_named_code(string name, string expectedCode)
    {
        var definition = Mutated(name);

        var issues = WorkflowValidator.Validate(definition);

        Assert.Contains(issues, issue => issue.Code == expectedCode);
        Assert.Throws<ArgumentException>(() => WorkflowValidator.ThrowIfInvalid(definition));
    }

    [Theory]
    [InlineData("foreach.sequence.budget")]
    [InlineData("foreach.sequence.route")]
    [InlineData("foreach.sequence.shape")]
    [InlineData("foreach.sequence.entry")]
    public void The_refusal_codes_are_not_draftable_but_the_unmarked_inline_sequence_stays_draftable(string code)
    {
        // Draft persistence admits a definition only when every issue is draftable; unmarked foreach.sequence.unsupported stays editable.
        var unmarked = Marked(mark: false);
        Assert.True(WorkflowJson.HasOnlyDraftableIssues(unmarked));
        Assert.Contains(WorkflowValidator.Validate(unmarked), issue => issue.Code == "foreach.sequence.unsupported");
        Assert.False(WorkflowJson.IsDraftableIssue(unmarked, new(code, "nodes.each", "synthetic")));
        Assert.True(WorkflowJson.IsDraftableIssue(unmarked, new("foreach.sequence.unsupported", "nodes.each", "synthetic")));
    }

    [Fact]
    public void A_marked_definition_that_breaks_a_non_draftable_rule_cannot_be_saved_as_a_draft()
    {
        var definition = Mutated("wait-route");

        Assert.False(WorkflowJson.HasOnlyDraftableIssues(definition));
        Assert.Throws<ArgumentException>(() => WorkflowJson.SerializeDraft(definition));
    }

    [Fact]
    public void The_budget_guard_flags_a_static_bound_beyond_the_pool_and_no_admitted_shape_reaches_it()
    {
        // 64 items x (1 + N outputs) against the shared 1,024-pass pool: 4 outputs give 320, so the guard is a defence for later limit changes.
        Assert.False(ForEachBodySequence.ExceedsPool(WorkflowJsonArrayLimits.MaximumItems, ForEachBodySequence.MaximumOutputs, ForEachBodySequence.PassPool));
        Assert.False(ForEachBodySequence.ExceedsPool(64, 15, 1_024));
        Assert.True(ForEachBodySequence.ExceedsPool(64, 16, 1_024));
        Assert.True(ForEachBodySequence.ExceedsPool(65, 15, 1_024));
        Assert.Equal(1_024, ForEachBodySequence.PassPool);
        Assert.Equal(64, WorkflowJsonArrayLimits.MaximumItems);
    }
}
