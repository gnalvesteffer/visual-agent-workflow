using System.Collections.Immutable;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>The Problems panel must name a node by what the author sees, not by its generated id (For each exposure review item 6).</summary>
public sealed class IssueLocationTests
{
    private static WorkflowDefinition TwoBreaks() =>
        new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "w", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0"))
                .Add("break-0c66f611c3d24b2999438d70137035d1", new(NodeTypes.Break, "1.0.0"))
                .Add("break-9ea82358f3374993bb21caa12d4b67e9", new(NodeTypes.Break, "1.0.0"))
                .Add("output", new(NodeTypes.Output, "1.0.0")),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty);

    [Fact]
    public void NodePathsUseTheFriendlyNameAndDistinguishRepeatedKinds()
    {
        var definition = TwoBreaks();
        var first = IssueLocation.Describe(definition, null, "nodes.break-0c66f611c3d24b2999438d70137035d1");
        var second = IssueLocation.Describe(definition, null, "nodes.break-9ea82358f3374993bb21caa12d4b67e9");
        Assert.Equal("Break 1 of 2", first);
        Assert.Equal("Break 2 of 2", second);
        Assert.DoesNotContain("0c66f6", first + second);
    }

    [Fact]
    public void UniqueKindsAndTrailingPortPathsAreReadable()
    {
        var definition = TwoBreaks();
        Assert.Equal("Input", IssueLocation.Describe(definition, null, "nodes.input"));
        Assert.Equal("Output · inputs.in", IssueLocation.Describe(definition, null, "nodes.output.inputs.in"));
    }

    [Fact]
    public void UnknownOrNonNodePathsAreLeftUnchanged()
    {
        var definition = TwoBreaks();
        Assert.Equal("nodes.gone", IssueLocation.Describe(definition, null, "nodes.gone"));
        Assert.Equal("connections.link-1", IssueLocation.Describe(definition, null, "connections.link-1"));
    }

    [Fact]
    public void AnAuthorLabelWinsOverTheKindName()
    {
        var definition = TwoBreaks();
        var layout = WorkflowLayout.Create(definition);
        var id = "break-0c66f611c3d24b2999438d70137035d1";
        layout = layout with { Nodes = layout.Nodes.SetItem(id, layout.Nodes[id] with { Label = "Stop on b" }) };
        Assert.Equal("Stop on b", IssueLocation.Describe(definition, layout, "nodes." + id));
    }

    [Fact]
    public void RefusalBannersNameTheNodeKindInsteadOfAGeneratedId()
    {
        var definition = TwoBreaks();
        // A palette Break refused outside a For each body is not in the definition yet: only its kind can be named.
        Assert.Equal("The graph edit is invalid: Draft structure is invalid at Break: A Break is legal only inside a For each body.",
            IssueLocation.Humanize("The graph edit is invalid: Draft structure is invalid at nodes.core.break-8eb6bace25b4484391d6f821bd9d4edc: A Break is legal only inside a For each body.", definition, null));
    }

    [Fact]
    public void BannersDropValidatorCodesAndResolveKnownNodes()
    {
        var definition = TwoBreaks();
        var text = IssueLocation.Humanize(
            "data.degree at nodes.break-9ea82358f3374993bb21caa12d4b67e9.inputs.in: Every required data input must have exactly one compatible data edge.; graph.unreachable at executionConnections: Every executable node must be reachable.",
            definition, null);
        Assert.Equal("Break 2 of 2 · inputs.in: Every required data input must have exactly one compatible data edge.; graph.unreachable at executionConnections: Every executable node must be reachable.", text);
        Assert.DoesNotContain("9ea823", text);
    }
}
