using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0081, "Sub-workflow Wait (2026-11-30)": a <c>core.wait</c> may sit on a legal path of a pinned child of a
/// WorkflowCall or WorkflowInterfaceCall. Every other placement rule still holds inside a child, and a call whose child
/// contains a Wait is itself refused inside a Sequence output or Fork/Join branch, because those paths run concurrently.
/// </summary>
public sealed class SubWorkflowWaitTests
{
    private static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "execution");

    private static NodeDefinition Wait(long milliseconds = 1_000) => new(NodeTypes.Wait, "1.0.0") { Wait = new(milliseconds) };

    private static void Edge(ImmutableSortedDictionary<string, ConnectionDefinition>.Builder edges, string from, string fromPin, string to, string toPin) =>
        edges[$"{from}-{fromPin}-{to}-{toPin}"] = Exec(from, fromPin, to, toPin);

    private static WorkflowDefinition Skeleton(string id, Action<ImmutableSortedDictionary<string, NodeDefinition>.Builder, ImmutableSortedDictionary<string, ConnectionDefinition>.Builder> build,
        Action<ImmutableSortedDictionary<string, ConnectionDefinition>.Builder>? wire = null)
    {
        var nodes = ImmutableSortedDictionary.CreateBuilder<string, NodeDefinition>(StringComparer.Ordinal);
        var execution = ImmutableSortedDictionary.CreateBuilder<string, ConnectionDefinition>(StringComparer.Ordinal);
        var data = ImmutableSortedDictionary.CreateBuilder<string, ConnectionDefinition>(StringComparer.Ordinal);
        nodes["input"] = new(NodeTypes.Input, "1.0.0");
        nodes["output"] = new(NodeTypes.Output, "1.0.0");
        build(nodes, execution);
        if (wire is null) data["value"] = new(new("input", "out"), new("output", "in"), "data");
        else wire(data);
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, id, "input", nodes.ToImmutable(), data.ToImmutable())
        {
            ExecutionConnections = execution.ToImmutable()
        };
    }

    /// <summary>input.out -> call.in and call.out -> output.in, the data wiring of a single call on the main path.</summary>
    private static void CallData(ImmutableSortedDictionary<string, ConnectionDefinition>.Builder data)
    {
        data["in"] = new(new("input", "out"), new("call", "in"), "data");
        data["out"] = new(new("call", "out"), new("output", "in"), "data");
    }

    /// <summary>input -> wait -> output.</summary>
    private static WorkflowDefinition WaitChild(string id, long milliseconds = 1_000) => Skeleton(id, (nodes, execution) =>
    {
        nodes["wait"] = Wait(milliseconds);
        Edge(execution, "input", "then", "wait", "execute");
        Edge(execution, "wait", "then", "output", "execute");
    });

    private static WorkflowDefinition PlainChild(string id) => Skeleton(id, (_, execution) => Edge(execution, "input", "then", "output", "execute"));

    /// <summary>Pins a child by its real revision when it is valid; an intentionally invalid child is attached as-is.</summary>
    private static NodeDefinition Call(WorkflowDefinition childDefinition)
    {
        try
        {
            var child = WorkflowRevision.Create(childDefinition, "test");
            return new(NodeTypes.WorkflowCall, "1.0.0")
            {
                WorkflowCall = new(child.Definition.WorkflowId, child.RevisionId, 1, child.ContentHash, child.Definition)
            };
        }
        catch (ArgumentException)
        {
            return new(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new(childDefinition.WorkflowId, Guid.NewGuid(), 1, "unvalidated", childDefinition) };
        }
    }

    /// <summary>input -> call -> output; the call node is the whole top-level path.</summary>
    private static WorkflowDefinition ParentCalling(string id, WorkflowDefinition child) => Skeleton(id, (nodes, execution) =>
    {
        nodes["call"] = Call(child);
        Edge(execution, "input", "then", "call", "execute");
        Edge(execution, "call", "out", "output", "execute");
    }, CallData);

    private static WorkflowDefinition ForkWith(string id, NodeDefinition call) => Skeleton(id, (nodes, execution) =>
    {
        nodes["fork"] = new(NodeTypes.ParallelFork, "1.0.0") { ParallelFork = new([new("a", "A", "branch-a"), new("b", "B", "branch-b")]) };
        nodes["branch-a"] = new(NodeTypes.ParallelBranch, "1.0.0");
        nodes["branch-b"] = new(NodeTypes.ParallelBranch, "1.0.0");
        nodes["join"] = new(NodeTypes.ParallelJoin, "1.0.0") { ParallelJoin = new("fork", ["a", "b"]) };
        nodes["call"] = call;
        Edge(execution, "input", "then", "fork", "execute");
        Edge(execution, "fork", ParallelBranchLimits.PinId("a"), "branch-a", "execute");
        Edge(execution, "fork", ParallelBranchLimits.PinId("b"), "branch-b", "execute");
        Edge(execution, "branch-a", "then", "call", "execute");
        Edge(execution, "call", "out", "join", ParallelBranchLimits.PinId("a"));
        Edge(execution, "branch-b", "then", "join", ParallelBranchLimits.PinId("b"));
        Edge(execution, "join", "then", "output", "execute");
    });

    private static WorkflowDefinition SequenceWith(string id, NodeDefinition call) => Skeleton(id, (nodes, execution) =>
    {
        nodes["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) };
        nodes["call"] = call;
        Edge(execution, "input", "then", "sequence", "execute");
        Edge(execution, "sequence", SequenceOutputLimits.PinId("first"), "call", "execute");
        Edge(execution, "call", "out", "output", "execute");
        Edge(execution, "sequence", SequenceOutputLimits.PinId("second"), "output", "execute");
    });

    // ---- (1) the child rejection is lifted, nothing else ---------------------------------------------------------

    [Fact]
    public void A_wait_on_a_top_level_path_of_a_pinned_child_is_accepted()
    {
        var parent = ParentCalling("parent", WaitChild("child"));

        Assert.DoesNotContain(WorkflowValidator.Validate(parent), issue => issue.Code.StartsWith("wait.", StringComparison.Ordinal));
        Assert.Empty(WorkflowValidator.Validate(parent));
    }

    [Fact]
    public void A_wait_two_levels_down_is_accepted_and_the_closure_names_its_full_path()
    {
        var parent = ParentCalling("parent", ParentCalling("middle", WaitChild("leaf")));

        Assert.Empty(WorkflowValidator.Validate(parent));
        var found = Assert.Single(WorkflowWaitClosure.Enumerate(parent));
        Assert.Equal("nodes.call.workflowCall.definition.nodes.call.workflowCall.definition.nodes.wait", found.Path);
        Assert.Equal(3, found.Depth);
    }

    [Fact]
    public void A_wait_in_a_child_Sequence_output_is_still_rejected_inside_the_child()
    {
        var child = Skeleton("child", (nodes, execution) =>
        {
            nodes["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) };
            nodes["wait"] = Wait();
            Edge(execution, "input", "then", "sequence", "execute");
            Edge(execution, "sequence", SequenceOutputLimits.PinId("first"), "wait", "execute");
            Edge(execution, "wait", "then", "output", "execute");
            Edge(execution, "sequence", SequenceOutputLimits.PinId("second"), "output", "execute");
        });

        var issues = WorkflowValidator.Validate(ParentCalling("parent", child));

        Assert.Contains(issues, issue => issue.Code == "wait.placement" && issue.Path == "nodes.call.workflowCall.definition.nodes.wait");
    }

    [Fact]
    public void A_wait_in_a_child_Fork_branch_is_still_rejected_inside_the_child()
    {
        var child = Skeleton("child", (nodes, execution) =>
        {
            nodes["fork"] = new(NodeTypes.ParallelFork, "1.0.0") { ParallelFork = new([new("a", "A", "branch-a"), new("b", "B", "branch-b")]) };
            nodes["branch-a"] = new(NodeTypes.ParallelBranch, "1.0.0");
            nodes["branch-b"] = new(NodeTypes.ParallelBranch, "1.0.0");
            nodes["join"] = new(NodeTypes.ParallelJoin, "1.0.0") { ParallelJoin = new("fork", ["a", "b"]) };
            nodes["wait"] = Wait();
            Edge(execution, "input", "then", "fork", "execute");
            Edge(execution, "fork", ParallelBranchLimits.PinId("a"), "branch-a", "execute");
            Edge(execution, "fork", ParallelBranchLimits.PinId("b"), "branch-b", "execute");
            Edge(execution, "branch-a", "then", "wait", "execute");
            Edge(execution, "wait", "then", "join", ParallelBranchLimits.PinId("a"));
            Edge(execution, "branch-b", "then", "join", ParallelBranchLimits.PinId("b"));
            Edge(execution, "join", "then", "output", "execute");
        });

        var issues = WorkflowValidator.Validate(ParentCalling("parent", child));

        Assert.Contains(issues, issue => issue.Code == "wait.placement" && issue.Path == "nodes.call.workflowCall.definition.nodes.wait");
    }

    [Fact]
    public void A_child_wait_keeps_the_other_wait_rules_such_as_the_schema_and_duration_bounds()
    {
        var tooLong = ParentCalling("parent", WaitChild("child", WorkflowWaitLimits.MaximumDurationMilliseconds + 1));

        Assert.Contains(WorkflowValidator.Validate(tooLong), issue => issue.Code == "wait.duration" &&
            issue.Path.StartsWith("nodes.call.workflowCall.definition.", StringComparison.Ordinal));
    }

    // ---- concurrency: a call that reaches a Wait inherits the region rules of a Wait ---------------------------------

    [Fact]
    public void A_call_whose_child_waits_is_rejected_in_a_parent_Fork_branch()
    {
        var issues = WorkflowValidator.Validate(ForkWith("parent", Call(WaitChild("child"))));

        Assert.Contains(issues, issue => issue.Code == "wait.placement" && issue.Path == "nodes.call");
    }

    [Fact]
    public void A_call_whose_child_waits_is_rejected_in_a_parent_Sequence_output()
    {
        var issues = WorkflowValidator.Validate(SequenceWith("parent", Call(WaitChild("child"))));

        Assert.Contains(issues, issue => issue.Code == "wait.placement" && issue.Path == "nodes.call");
    }

    [Fact]
    public void A_call_whose_grandchild_waits_is_rejected_in_a_Fork_branch_of_the_child_and_a_plain_call_is_not()
    {
        var middle = ForkWith("middle", Call(WaitChild("leaf")));
        var withWait = WorkflowValidator.Validate(ParentCalling("parent", middle));
        var plain = WorkflowValidator.Validate(ParentCalling("parent", ForkWith("middle", Call(PlainChild("leaf")))));

        Assert.Contains(withWait, issue => issue.Code == "wait.placement" && issue.Path == "nodes.call.workflowCall.definition.nodes.call");
        Assert.DoesNotContain(plain, issue => issue.Code.StartsWith("wait.", StringComparison.Ordinal));
    }

    [Fact]
    public void A_call_whose_child_has_no_wait_stays_legal_in_every_region()
    {
        Assert.DoesNotContain(WorkflowValidator.Validate(ForkWith("fork-parent", Call(PlainChild("child")))), issue => issue.Code.StartsWith("wait.", StringComparison.Ordinal));
        Assert.DoesNotContain(WorkflowValidator.Validate(SequenceWith("seq-parent", Call(PlainChild("child")))), issue => issue.Code.StartsWith("wait.", StringComparison.Ordinal));
    }

    // ---- (7) loop bounds multiply into the budget -------------------------------------------------------------------

    /// <summary>input -> loop; body -> inner (a call or a Wait) -> feedback; done -> output.</summary>
    private static WorkflowDefinition LoopAround(string id, int iterations, NodeDefinition inner) => Skeleton(id, (nodes, execution) =>
    {
        nodes["loop"] = new(NodeTypes.Loop, "1.0.0") { Loop = new(new("equals", "again"), iterations) };
        nodes["body"] = new(NodeTypes.LoopBody, "1.0.0");
        nodes["inner"] = inner;
        Edge(execution, "input", "then", "loop", "execute");
        Edge(execution, "loop", "body", "body", "execute");
        Edge(execution, "body", "then", "inner", "execute");
        Edge(execution, "inner", inner.Type == NodeTypes.WorkflowCall ? "out" : "then", "loop", "feedback");
        Edge(execution, "loop", "done", "output", "execute");
    });

    [Fact]
    public void The_child_loop_bound_multiplies_the_parent_loop_bound_into_the_static_wait_budget()
    {
        var child = LoopAround("child", iterations: 3, Wait(1_000));
        var parent = LoopAround("parent", iterations: 4, Call(child));

        var found = Assert.Single(WorkflowWaitClosure.Enumerate(parent));

        Assert.Equal(12, found.Executions);
        var exact = new WorkflowWaitOptions(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(12), 2);
        var short1 = new WorkflowWaitOptions(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(11), 2);
        Assert.Empty(exact.Check(parent));
        Assert.Contains(short1.Check(parent), issue => issue.Code == "wait.budget" && issue.Path == "nodes");
    }

    [Fact]
    public void A_child_wait_called_from_a_for_each_body_is_charged_at_the_item_ceiling()
    {
        var parent = Skeleton("parent", (nodes, execution) =>
        {
            nodes["items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"a\"]") };
            nodes["each"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String };
            nodes["body"] = new(NodeTypes.LoopBody, "1.0.0");
            nodes["call"] = Call(WaitChild("child", 1_000));
            Edge(execution, "input", "then", "each", "execute");
            Edge(execution, "each", "body", "body", "execute");
            Edge(execution, "body", "then", "call", "execute");
            Edge(execution, "call", "out", "each", "feedback");
            Edge(execution, "each", "completed", "output", "execute");
        });

        var found = Assert.Single(WorkflowWaitClosure.Enumerate(parent));

        Assert.Equal(WorkflowJsonArrayLimits.MaximumItems, found.Executions);
        Assert.Empty(WorkflowValidator.Validate(parent).Where(issue => issue.Code.StartsWith("wait.", StringComparison.Ordinal)));
    }

    [Fact]
    public void Admission_reports_the_child_wait_path_when_the_per_wait_maximum_is_exceeded_and_never_clamps()
    {
        var parent = ParentCalling("parent", WaitChild("child", 61_000));
        var options = new WorkflowWaitOptions(TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5), 2);

        Assert.Contains(options.Check(parent), issue => issue.Code == "wait.bound" &&
            issue.Path == "nodes.call.workflowCall.definition.nodes.wait.wait.durationMilliseconds");
    }

    // ---- (5) the waiting-run cap must see child waits ----------------------------------------------------------------

    [Fact]
    public void The_waiting_run_cap_counts_a_workflow_whose_only_wait_is_in_a_child_at_any_depth()
    {
        Assert.True(WorkflowWaitOptions.ContainsWait(ParentCalling("parent", WaitChild("child"))));
        Assert.True(WorkflowWaitOptions.ContainsWait(ParentCalling("parent", ParentCalling("middle", WaitChild("leaf")))));
        Assert.False(WorkflowWaitOptions.ContainsWait(ParentCalling("parent", PlainChild("child"))));
    }

    [Fact]
    public void An_uninspectable_sibling_child_is_reported_as_unverifiable_whenever_the_workflow_has_any_wait_even_only_in_a_child()
    {
        var nodes = ParentCalling("parent", WaitChild("child")).Nodes
            .SetItem("cycle", new(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new("parent", Guid.NewGuid(), 1, "hash", PlainChild("parent")) });
        var parent = ParentCalling("parent", WaitChild("child")) with { Nodes = nodes };

        Assert.Contains(WorkflowWaitOptions.Default.Check(parent), issue => issue.Code == "wait.unverifiable");
    }

    // ---- (3) the host validates the request against the owning definition -----------------------------------------

    private static ImmutableArray<WorkflowApprovalScope> PathTo(WorkflowDefinition parent, string callId)
    {
        var call = parent.Nodes[callId].WorkflowCall!;
        return [new(callId, call.RevisionId, call.ContentHash)];
    }

    [Fact]
    public void A_call_path_resolves_to_the_pinned_child_definition_that_owns_the_wait()
    {
        var parent = ParentCalling("parent", WaitChild("child"));

        Assert.True(WorkflowWaitClosure.TryResolveCallPath(parent, PathTo(parent, "call"), out var owner));

        Assert.Equal("child", owner.WorkflowId);
        Assert.Equal(NodeTypes.Wait, owner.Nodes["wait"].Type);
    }

    [Fact]
    public void A_call_path_resolves_through_two_levels_and_the_empty_path_is_the_root()
    {
        var parent = ParentCalling("parent", ParentCalling("middle", WaitChild("leaf")));
        var middle = parent.Nodes["call"].WorkflowCall!;
        var leaf = middle.Definition.Nodes["call"].WorkflowCall!;
        ImmutableArray<WorkflowApprovalScope> path = [new("call", middle.RevisionId, middle.ContentHash), new("call", leaf.RevisionId, leaf.ContentHash)];

        Assert.True(WorkflowWaitClosure.TryResolveCallPath(parent, path, out var owner));
        Assert.Equal("leaf", owner.WorkflowId);
        Assert.True(WorkflowWaitClosure.TryResolveCallPath(parent, [], out var root));
        Assert.Same(parent, root);
    }

    [Fact]
    public void A_call_path_with_an_unknown_node_a_wrong_pin_or_a_non_call_node_does_not_resolve()
    {
        var parent = ParentCalling("parent", WaitChild("child"));
        var good = PathTo(parent, "call")[0];

        Assert.False(WorkflowWaitClosure.TryResolveCallPath(parent, [good with { CallNodeId = "missing" }], out _));
        Assert.False(WorkflowWaitClosure.TryResolveCallPath(parent, [good with { CallNodeId = "output" }], out _));
        Assert.False(WorkflowWaitClosure.TryResolveCallPath(parent, [good with { RevisionId = Guid.NewGuid() }], out _));
        Assert.False(WorkflowWaitClosure.TryResolveCallPath(parent, [good with { ContentHash = new string('0', 64) }], out _));
        Assert.False(WorkflowWaitClosure.TryResolveCallPath(parent, [good with { CallNodeId = "a/b" }], out _));
    }

    [Fact]
    public void A_call_path_longer_than_the_call_depth_limit_does_not_resolve()
    {
        var parent = ParentCalling("parent", WaitChild("child"));
        var good = PathTo(parent, "call")[0];
        var path = Enumerable.Repeat(good, WorkflowCallLimits.MaximumDepth).ToImmutableArray();

        Assert.False(WorkflowWaitClosure.TryResolveCallPath(parent, path, out _));
    }

    // ---- (2) every way a child can be pinned: WorkflowInterfaceCall ------------------------------------------------------

    private static NodeDefinition InterfaceCall(WorkflowDefinition childDefinition)
    {
        var childRevision = WorkflowRevision.Create(childDefinition, "test");
        var operation = new WorkflowInterfaceOperation("Lookup", WorkflowDataTypes.String, WorkflowDataTypes.String);
        var contract = WorkflowInterfaceRevision.Create(new WorkflowInterfaceDefinition("lookup.api", "Lookup", "Lookup operation.",
            ImmutableSortedDictionary<string, WorkflowInterfaceOperation>.Empty.Add("lookup", operation)));
        var pin = WorkflowInterfaceWorkflowPin.From(new PublishedWorkflowRevision(1, childRevision));
        var implementation = WorkflowInterfaceImplementationRevision.Create(new WorkflowInterfaceImplementation("lookup.impl", contract,
            ImmutableSortedDictionary<string, WorkflowInterfaceWorkflowPin>.Empty.Add("lookup", pin)));
        return new(NodeTypes.WorkflowInterfaceCall, "1.0.0") { WorkflowInterfaceCall = new(implementation, "lookup") };
    }

    [Fact]
    public void A_wait_in_an_interface_implementation_is_visible_to_the_closure_the_cap_and_the_region_rule()
    {
        var parent = Skeleton("parent", (nodes, execution) =>
        {
            nodes["call"] = InterfaceCall(WaitChild("impl-child"));
            Edge(execution, "input", "then", "call", "execute");
            Edge(execution, "call", "then", "output", "execute");
        }, data =>
        {
            data["in"] = new(new("input", "out"), new("call", "in"), "data");
            data["out"] = new(new("call", "out"), new("output", "in"), "data");
        });
        var found = Assert.Single(WorkflowWaitClosure.Enumerate(parent));

        Assert.Equal("nodes.call.workflowInterfaceCall.definition.nodes.wait", found.Path);
        Assert.True(WorkflowWaitOptions.ContainsWait(parent));
        Assert.DoesNotContain(WorkflowValidator.Validate(parent), issue => issue.Code.StartsWith("wait.", StringComparison.Ordinal));
        var inFork = ForkWith("fork-parent", InterfaceCall(WaitChild("impl-child")));
        var callMessage = Assert.Single(WorkflowValidator.Validate(inFork), issue => issue.Code == "wait.placement" && issue.Path == "nodes.call").Message;
        Assert.Contains("before the Sequence or Fork", callMessage, StringComparison.Ordinal);
        Assert.Contains("top-level path", callMessage, StringComparison.Ordinal);
        var inSequence = SequenceWith("seq-parent", InterfaceCall(WaitChild("impl-child")));
        Assert.Contains(WorkflowValidator.Validate(inSequence), issue => issue.Code == "wait.placement" && issue.Path == "nodes.call");
    }

    [Fact]
    public void An_interface_call_path_resolves_to_the_pinned_implementation_and_rejects_a_wrong_pin()
    {
        var call = InterfaceCall(WaitChild("impl-child"));
        var parent = Skeleton("parent", (nodes, execution) =>
        {
            nodes["call"] = call;
            Edge(execution, "input", "then", "call", "execute");
            Edge(execution, "call", "then", "output", "execute");
        });
        var resolved = WorkflowInterfaceResolver.ResolveOperation(call.WorkflowInterfaceCall!.Implementation, "lookup");
        var good = new WorkflowApprovalScope("call", resolved.Workflow.RevisionId, resolved.Workflow.ContentHash);

        Assert.True(WorkflowWaitClosure.TryResolveCallPath(parent, [good], out var owner));
        Assert.Equal("impl-child", owner.WorkflowId);
        Assert.False(WorkflowWaitClosure.TryResolveCallPath(parent, [good with { RevisionId = Guid.NewGuid() }], out _));
    }

    // ---- review fixes: saturating budget and the scope grammar -------------------------------------------------------

    [Fact]
    public void A_huge_duration_under_nested_multipliers_is_reported_not_thrown_by_the_host_check()
    {
        var child = LoopAround("child", iterations: 16, Wait(long.MaxValue / 4));
        var parent = LoopAround("parent", iterations: 16, Call(child));
        var options = new WorkflowWaitOptions(TimeSpan.FromHours(1), TimeSpan.FromHours(2), 2);

        var issues = options.Check(parent);

        Assert.Contains(issues, issue => issue.Code == "wait.bound");
        Assert.Contains(issues, issue => issue.Code == "wait.budget" && issue.Path == "nodes");
    }

    [Fact]
    public void Two_huge_waits_saturate_the_total_instead_of_overflowing()
    {
        var parent = Skeleton("two", (nodes, execution) =>
        {
            nodes["a"] = Wait(long.MaxValue);
            nodes["b"] = Wait(long.MaxValue);
            Edge(execution, "input", "then", "a", "execute");
            Edge(execution, "a", "then", "b", "execute");
            Edge(execution, "b", "then", "output", "execute");
        });

        var issues = WorkflowWaitOptions.Default.Check(parent);

        Assert.Contains(issues, issue => issue.Code == "wait.budget" && issue.Path == "nodes");
    }

    [Theory]
    [InlineData("call", true)]
    [InlineData("loop/1/call", true)]
    [InlineData("call/loop/2", true)]
    [InlineData("loop/1/call/loop/2/inner", false)]
    [InlineData("x/call", false)]
    [InlineData("call/x", false)]
    [InlineData("call/call", false)]
    [InlineData("other", false)]
    [InlineData("", false)]
    public void A_single_call_scope_must_be_the_call_node_with_only_frame_pairs_around_it(string scope, bool expected) =>
        Assert.Equal(expected, WorkflowWaitScope.NamesCalls(scope, ["call"]));

    [Theory]
    [InlineData("outer/inner", true)]
    [InlineData("outer/loop/3/inner", true)]
    [InlineData("inner/outer", false)]
    [InlineData("outer/x/inner", false)]
    [InlineData("outer", false)]
    public void A_nested_scope_names_the_calls_in_order_without_stray_segments(string scope, bool expected) =>
        Assert.Equal(expected, WorkflowWaitScope.NamesCalls(scope, ["outer", "inner"]));

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("each/2", true)]
    [InlineData("loop/1/each/3", true)]
    [InlineData("call", false)]
    [InlineData("call/loop/1", false)]
    public void Only_frame_pair_scopes_belong_to_the_root_definition(string? scope, bool expected) =>
        Assert.Equal(expected, WorkflowWaitScope.IsRootScope(scope));
}
