using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0081, "Wait in Sequence outputs and Fork branches: review outcome (2026-12-03)". A Sequence whose outputs can
/// reach a Wait runs its outputs one at a time, so a Wait on a linear Sequence output path is legal. Fork branches, nested
/// regions, regions in loop bodies or child calls, and calls that reach a Wait inside a region stay rejected.
/// </summary>
public sealed class SequenceOutputWaitPlacementTests
{
    private static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) => new(new(from, fromPin), new(to, toPin), "execution");

    private static NodeDefinition Tool(string binding) =>
        new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest(binding, new string('a', 64))) { McpArgumentsJson = "{}" };

    private static NodeDefinition Wait(long milliseconds = 1_000) => new(NodeTypes.Wait, "1.0.0") { Wait = new(milliseconds) };

    /// <summary>input -> Sequence[first, second] -> Output. Each output is a linear chain of the given node IDs.</summary>
    private static WorkflowDefinition Sequence(string[] first, string[] second, Action<ImmutableSortedDictionary<string, NodeDefinition>.Builder>? nodes = null,
        string workflowId = "sequence-wait")
    {
        var builder = ImmutableSortedDictionary.CreateBuilder<string, NodeDefinition>(StringComparer.Ordinal);
        builder["input"] = new(NodeTypes.Input, "1.0.0");
        builder["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) };
        builder["output"] = new(NodeTypes.Output, "1.0.0");
        foreach (var id in first.Concat(second))
            builder[id] = id.StartsWith("wait", StringComparison.Ordinal) ? Wait() : Tool("demo." + id);
        nodes?.Invoke(builder);
        var execution = ImmutableSortedDictionary.CreateBuilder<string, ConnectionDefinition>(StringComparer.Ordinal);
        execution["input-sequence"] = Exec("input", "then", "sequence", "execute");
        void Chain(string outputId, string[] ids)
        {
            var previous = ("sequence", SequenceOutputLimits.PinId(outputId));
            foreach (var id in ids)
            {
                execution[$"{previous.Item1}-{id}"] = Exec(previous.Item1, previous.Item2, id, "execute");
                previous = (id, "then");
            }
            execution[$"{previous.Item1}-output"] = Exec(previous.Item1, previous.Item2, "output", "execute");
        }
        Chain("first", first);
        Chain("second", second);
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, workflowId, "input", builder.ToImmutable(),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
        {
            ExecutionConnections = execution.ToImmutable()
        };
    }

    // ---- Increment 1: the shared predicate ------------------------------------------------------------------------

    [Fact]
    public void A_sequence_with_a_wait_in_one_output_is_named()
    {
        var definition = Sequence(["wait", "first-tool"], ["second-tool"]);

        Assert.Equal(["sequence"], WorkflowWaitPlacement.SequencesWithWaitingOutputs(definition).ToArray());
        Assert.True(WorkflowWaitPlacement.RunsOutputsOneAtATime(definition, "sequence"));
    }

    [Fact]
    public void A_sequence_without_a_wait_is_not_named()
    {
        var definition = Sequence(["first-tool"], ["second-tool"]);

        Assert.Empty(WorkflowWaitPlacement.SequencesWithWaitingOutputs(definition));
        Assert.False(WorkflowWaitPlacement.RunsOutputsOneAtATime(definition, "sequence"));
        // A Wait before the Sequence is on the root path, not in an output.
        var before = Sequence(["first-tool"], ["second-tool"]) is var plain
            ? plain with
            {
                Nodes = plain.Nodes.Add("wait", Wait()),
                ExecutionConnections = plain.ExecutionConnections!.Remove("input-sequence")
                    .Add("input-wait", Exec("input", "then", "wait", "execute"))
                    .Add("wait-sequence", Exec("wait", "then", "sequence", "execute"))
            }
            : null!;
        Assert.Empty(WorkflowWaitPlacement.SequencesWithWaitingOutputs(before));
    }

    [Fact]
    public void A_sequence_whose_output_reaches_a_wait_through_a_nested_region_is_named()
    {
        // first: fork -> [branch-a -> wait, branch-b] -> join -> output.
        var definition = Sequence([], ["second-tool"], nodes =>
        {
            nodes["fork"] = new(NodeTypes.ParallelFork, "1.0.0") { ParallelFork = new([new("a", "A", "branch-a"), new("b", "B", "branch-b")]) };
            nodes["branch-a"] = new(NodeTypes.ParallelBranch, "1.0.0");
            nodes["branch-b"] = new(NodeTypes.ParallelBranch, "1.0.0");
            nodes["join"] = new(NodeTypes.ParallelJoin, "1.0.0") { ParallelJoin = new("fork", ["a", "b"]) };
            nodes["wait"] = Wait();
        });
        definition = definition with
        {
            ExecutionConnections = definition.ExecutionConnections!.Remove("sequence-output")
                .Add("s-fork", Exec("sequence", SequenceOutputLimits.PinId("first"), "fork", "execute"))
                .Add("fork-a", Exec("fork", ParallelBranchLimits.PinId("a"), "branch-a", "execute"))
                .Add("fork-b", Exec("fork", ParallelBranchLimits.PinId("b"), "branch-b", "execute"))
                .Add("a-wait", Exec("branch-a", "then", "wait", "execute"))
                .Add("wait-join", Exec("wait", "then", "join", ParallelBranchLimits.PinId("a")))
                .Add("b-join", Exec("branch-b", "then", "join", ParallelBranchLimits.PinId("b")))
                .Add("join-output", Exec("join", "then", "output", "execute"))
        };

        Assert.Equal(["sequence"], WorkflowWaitPlacement.SequencesWithWaitingOutputs(definition).ToArray());
        // ...and the Wait itself stays rejected: it is in a Fork branch.
        Assert.Equal(["wait"], WorkflowWaitPlacement.NodesInsideRegions(definition).ToArray());
    }

    [Fact]
    public void Without_an_edge_table_every_sequence_is_named_when_a_wait_exists()
    {
        var definition = Sequence(["wait"], ["second-tool"]) with { ExecutionConnections = null };

        Assert.Equal(["sequence"], WorkflowWaitPlacement.SequencesWithWaitingOutputs(definition).ToArray());
        Assert.Empty(WorkflowWaitPlacement.SequencesWithWaitingOutputs(Sequence(["first-tool"], ["second-tool"]) with { ExecutionConnections = null }));
    }

    // ---- Increment 3: placement accept/reject matrix --------------------------------------------------------------

    [Theory]
    [InlineData(new[] { "wait", "first-tool" }, new[] { "second-tool" })]
    [InlineData(new[] { "first-tool", "wait" }, new[] { "second-tool" })]
    [InlineData(new[] { "wait" }, new[] { "second-tool" })]
    [InlineData(new[] { "wait", "first-tool" }, new[] { "wait-second", "second-tool" })]
    public void A_wait_on_a_linear_sequence_output_path_validates(string[] first, string[] second)
    {
        var definition = Sequence(first, second);

        Assert.Empty(WorkflowWaitPlacement.NodesInsideRegions(definition));
        Assert.Empty(WorkflowValidator.Validate(definition));
        Assert.NotNull(WorkflowRevision.Create(definition, "test"));
    }

    [Fact]
    public void A_wait_on_a_linear_sequence_output_path_gets_a_non_blocking_note_on_the_sequence()
    {
        var definition = Sequence(["wait", "first-tool"], ["second-tool"]);

        var note = Assert.Single(WorkflowValidator.Notes(definition));
        Assert.Equal("sequence.outputs.sequential", note.Code);
        Assert.Equal("nodes.sequence", note.Path);
        Assert.Contains("one at a time", note.Message, StringComparison.Ordinal);
        Assert.Empty(WorkflowValidator.Notes(Sequence(["first-tool"], ["second-tool"])));
    }

    [Fact]
    public void A_wait_in_a_fork_branch_inside_a_sequence_output_stays_rejected()
    {
        var definition = Sequence([], ["second-tool"], nodes =>
        {
            nodes["fork"] = new(NodeTypes.ParallelFork, "1.0.0") { ParallelFork = new([new("a", "A", "branch-a"), new("b", "B", "branch-b")]) };
            nodes["branch-a"] = new(NodeTypes.ParallelBranch, "1.0.0");
            nodes["branch-b"] = new(NodeTypes.ParallelBranch, "1.0.0");
            nodes["join"] = new(NodeTypes.ParallelJoin, "1.0.0") { ParallelJoin = new("fork", ["a", "b"]) };
            nodes["wait"] = Wait();
            nodes["after"] = Wait();
        });
        definition = definition with
        {
            ExecutionConnections = definition.ExecutionConnections!.Remove("sequence-output")
                .Add("s-fork", Exec("sequence", SequenceOutputLimits.PinId("first"), "fork", "execute"))
                .Add("fork-a", Exec("fork", ParallelBranchLimits.PinId("a"), "branch-a", "execute"))
                .Add("fork-b", Exec("fork", ParallelBranchLimits.PinId("b"), "branch-b", "execute"))
                .Add("a-wait", Exec("branch-a", "then", "wait", "execute"))
                .Add("wait-join", Exec("wait", "then", "join", ParallelBranchLimits.PinId("a")))
                .Add("b-join", Exec("branch-b", "then", "join", ParallelBranchLimits.PinId("b")))
                .Add("join-after", Exec("join", "then", "after", "execute"))
                .Add("after-output", Exec("after", "then", "output", "execute"))
        };

        // Both the branch Wait and the Wait after the nested Join: the output path is not linear.
        Assert.Equal(["after", "wait"], WorkflowWaitPlacement.NodesInsideRegions(definition).ToArray());
        Assert.Contains(WorkflowValidator.Validate(definition), issue => issue.Code == "wait.placement" && issue.Path == "nodes.wait");
        Assert.Contains(WorkflowValidator.Validate(definition), issue => issue.Code == "wait.placement" && issue.Path == "nodes.after");
    }

    [Fact]
    public void A_wait_in_a_sequence_output_inside_a_fork_branch_stays_rejected()
    {
        var nodes = ImmutableSortedDictionary.CreateBuilder<string, NodeDefinition>(StringComparer.Ordinal);
        nodes["input"] = new(NodeTypes.Input, "1.0.0");
        nodes["output"] = new(NodeTypes.Output, "1.0.0");
        nodes["fork"] = new(NodeTypes.ParallelFork, "1.0.0") { ParallelFork = new([new("a", "A", "branch-a"), new("b", "B", "branch-b")]) };
        nodes["branch-a"] = new(NodeTypes.ParallelBranch, "1.0.0");
        nodes["branch-b"] = new(NodeTypes.ParallelBranch, "1.0.0");
        nodes["join"] = new(NodeTypes.ParallelJoin, "1.0.0") { ParallelJoin = new("fork", ["a", "b"]) };
        nodes["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) };
        nodes["wait"] = Wait();
        nodes["tool"] = Tool("demo.tool");
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "nested", "input", nodes.ToImmutable(),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("in", Exec("input", "then", "fork", "execute"))
                .Add("fork-a", Exec("fork", ParallelBranchLimits.PinId("a"), "branch-a", "execute"))
                .Add("fork-b", Exec("fork", ParallelBranchLimits.PinId("b"), "branch-b", "execute"))
                .Add("a-seq", Exec("branch-a", "then", "sequence", "execute"))
                .Add("s1", Exec("sequence", SequenceOutputLimits.PinId("first"), "wait", "execute"))
                .Add("s2", Exec("sequence", SequenceOutputLimits.PinId("second"), "tool", "execute"))
                .Add("w-join", Exec("wait", "then", "join", ParallelBranchLimits.PinId("a")))
                .Add("t-join", Exec("tool", "then", "join", ParallelBranchLimits.PinId("a")))
                .Add("b-join", Exec("branch-b", "then", "join", ParallelBranchLimits.PinId("b")))
                .Add("join-out", Exec("join", "then", "output", "execute"))
        };

        Assert.Equal(["wait"], WorkflowWaitPlacement.NodesInsideRegions(definition).ToArray());
    }

    [Fact]
    public void A_wait_in_a_loop_body_inside_a_sequence_output_stays_rejected()
    {
        var definition = Sequence([], ["second-tool"], nodes =>
        {
            nodes["loop"] = new(NodeTypes.Loop, "1.0.0") { Loop = new(new("equals", "again"), 2) };
            nodes["body"] = new(NodeTypes.LoopBody, "1.0.0");
            nodes["wait"] = Wait();
        });
        definition = definition with
        {
            ExecutionConnections = definition.ExecutionConnections!.Remove("sequence-output")
                .Add("s-loop", Exec("sequence", SequenceOutputLimits.PinId("first"), "loop", "execute"))
                .Add("loop-body", Exec("loop", "body", "body", "execute"))
                .Add("body-wait", Exec("body", "then", "wait", "execute"))
                .Add("wait-feedback", Exec("wait", "then", "loop", "feedback"))
                .Add("loop-done", Exec("loop", "done", "output", "execute"))
        };

        Assert.Equal(["wait"], WorkflowWaitPlacement.NodesInsideRegions(definition).ToArray());
        Assert.Contains(WorkflowValidator.Validate(definition), issue => issue.Code == "wait.placement" && issue.Path == "nodes.wait");
    }

    [Fact]
    public void A_wait_in_a_fork_branch_stays_rejected()
    {
        var nodes = ImmutableSortedDictionary.CreateBuilder<string, NodeDefinition>(StringComparer.Ordinal);
        nodes["input"] = new(NodeTypes.Input, "1.0.0");
        nodes["output"] = new(NodeTypes.Output, "1.0.0");
        nodes["fork"] = new(NodeTypes.ParallelFork, "1.0.0") { ParallelFork = new([new("a", "A", "branch-a"), new("b", "B", "branch-b")]) };
        nodes["branch-a"] = new(NodeTypes.ParallelBranch, "1.0.0");
        nodes["branch-b"] = new(NodeTypes.ParallelBranch, "1.0.0");
        nodes["join"] = new(NodeTypes.ParallelJoin, "1.0.0") { ParallelJoin = new("fork", ["a", "b"]) };
        nodes["wait"] = Wait();
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "fork", "input", nodes.ToImmutable(),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("in", Exec("input", "then", "fork", "execute"))
                .Add("fork-a", Exec("fork", ParallelBranchLimits.PinId("a"), "branch-a", "execute"))
                .Add("fork-b", Exec("fork", ParallelBranchLimits.PinId("b"), "branch-b", "execute"))
                .Add("a-wait", Exec("branch-a", "then", "wait", "execute"))
                .Add("wait-join", Exec("wait", "then", "join", ParallelBranchLimits.PinId("a")))
                .Add("b-join", Exec("branch-b", "then", "join", ParallelBranchLimits.PinId("b")))
                .Add("join-out", Exec("join", "then", "output", "execute"))
        };

        Assert.Equal(["wait"], WorkflowWaitPlacement.NodesInsideRegions(definition).ToArray());
        Assert.Contains(WorkflowValidator.Validate(definition), issue => issue.Code == "wait.placement");
        Assert.Empty(WorkflowValidator.Notes(definition));
    }

    // A Wait on a linear Sequence output of a child workflow stays rejected inside the child: SubWorkflowWaitTests
    // A_wait_in_a_child_Sequence_output_is_still_rejected_inside_the_child pins it.
}
