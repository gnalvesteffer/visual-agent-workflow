using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// CompatibleTargets must list exactly the counterpart pins GraphEditing.ConnectPins accepts. "Accepts" means ConnectPins returns
/// without throwing ArgumentException: it edits drafts and deliberately does not validate the resulting graph, so a cyclic or
/// otherwise invalid-but-wired result is accepted and therefore listed (flagged, never hidden).
/// </summary>
public sealed class CompatibleTargetsTests
{
    public static TheoryData<string> FixtureNames => new() { "linear-1.23", "branch-1.26", "unified-typed", "mcp-pins", "legacy-1.0" };

    private static WorkflowDefinition Fixture(string name) => name switch
    {
        "linear-1.23" => Linear(),
        "branch-1.26" => Branch(),
        "unified-typed" => UnifiedTyped(),
        "mcp-pins" => McpPins(),
        "legacy-1.0" => Legacy(),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    [Theory]
    [MemberData(nameof(FixtureNames))]
    public void Enumerated_targets_equal_the_connections_ConnectPins_accepts_for_every_pin(string fixture)
    {
        var definition = Fixture(fixture);
        var explicitGraph = WorkflowSchemaVersions.UsesExplicitGraph(definition);
        var pins = AllPins(definition, explicitGraph);
        Assert.NotEmpty(pins);
        var checkedCandidates = 0;

        foreach (var pin in pins)
        {
            var expected = new Dictionary<(string, string, WorkflowPortDirection), (ImmutableArray<string> Replaced, bool Cycle)>();
            foreach (var candidate in pins.Where(c => c.Direction != pin.Direction))
            {
                var (source, target) = pin.Direction == WorkflowPortDirection.Output ? (pin, candidate) : (candidate, pin);
                var result = TryConnect(definition, source, target);
                checkedCandidates++;
                if (result is null) continue;
                var table = explicitGraph && pin.Kind == WorkflowPortKind.Execution
                    ? (definition.ExecutionConnections!, result.ExecutionConnections!) : (definition.Connections, result.Connections);
                var replaced = table.Item1.Keys.Except(table.Item2.Keys).Order(StringComparer.Ordinal).ToImmutableArray();
                var channel = table.Item2.Where(edge => !table.Item1.ContainsKey(edge.Key)).Single().Value;
                var others = table.Item2.Values.Where(edge => edge != channel);
                expected[(candidate.NodeId, candidate.PortId, candidate.Direction)] =
                    (replaced, Reaches(others, channel.Target.NodeId, channel.Source.NodeId));
            }

            var actual = GraphEditing.CompatibleTargets(definition, new(pin.NodeId, pin.PortId));
            var ownDirection = actual.Where(item => item.Direction != pin.Direction).ToArray();
            // A pin id declared in both directions on one node enumerates both interpretations; compare the ConnectPins-checked one.
            Assert.Equal(expected.Keys.OrderBy(k => k).ToArray(), ownDirection.Select(i => (i.NodeId, i.PortId, i.Direction)).OrderBy(k => k).ToArray());
            foreach (var item in ownDirection)
            {
                var (replaced, cycle) = expected[(item.NodeId, item.PortId, item.Direction)];
                Assert.Equal(replaced.ToArray(), item.ReplacedConnectionIds.Order(StringComparer.Ordinal).ToArray());
                Assert.Equal(!replaced.IsEmpty, item.IsOccupied);
                Assert.Equal(cycle, item.WouldCreateCycle);
            }
        }
        Assert.True(checkedCandidates > 8);
    }

    [Fact]
    public void Unknown_pins_and_nodes_have_no_targets()
    {
        var definition = Linear();
        Assert.Empty(GraphEditing.CompatibleTargets(definition, new("ghost", "out")));
        Assert.Empty(GraphEditing.CompatibleTargets(definition, new("input", "ghost")));
    }

    [Fact]
    public void An_occupied_data_input_reports_the_wire_it_would_replace_and_not_a_cycle()
    {
        var targets = GraphEditing.CompatibleTargets(Linear(), new("constant", "out"));

        var left = Assert.Single(targets, item => item is { NodeId: "concat", PortId: "left" });
        Assert.True(left.IsOccupied);
        Assert.Equal(new[] { "input-value" }, left.ReplacedConnectionIds.ToArray());
        Assert.False(left.WouldCreateCycle);
        Assert.Equal(WorkflowPortKind.Data, left.Kind);
        Assert.Equal("string", left.DataType);
        Assert.Contains(targets, item => item is { NodeId: "output", PortId: "in" });
    }

    [Fact]
    public void A_data_pin_never_lists_execution_pins_or_other_types()
    {
        var targets = GraphEditing.CompatibleTargets(Unified(), new("count", "out"));
        Assert.All(targets, item => Assert.Equal(WorkflowPortKind.Data, item.Kind));
        Assert.All(targets, item => Assert.NotEqual("string", item.DataType));
    }

    [Fact]
    public void Back_edges_and_self_connections_are_listed_and_flagged_as_cycles()
    {
        var targets = GraphEditing.CompatibleTargets(Linear(), new("concat", "out"));

        Assert.True(Assert.Single(targets, item => item is { NodeId: "concat", PortId: "left" }).WouldCreateCycle);
        Assert.False(Assert.Single(targets, item => item is { NodeId: "output", PortId: "in" }).WouldCreateCycle);
    }

    [Fact]
    public void Moving_an_execution_output_reports_the_wire_it_replaces_but_alternatives_are_kept()
    {
        var targets = GraphEditing.CompatibleTargets(Branch(), new("root", "true"));

        var move = Assert.Single(targets, item => item is { NodeId: "failure", PortId: "execute" });
        Assert.Equal(new[] { "root-true" }, move.ReplacedConnectionIds.ToArray());
        Assert.Equal(WorkflowPortKind.Execution, move.Kind);

        // Output/Terminate/BooleanBranch accept alternative incoming edges in this schema: only the source pin's own wire is replaced.
        var fromInput = GraphEditing.CompatibleTargets(Branch(), new("input", "then"));
        Assert.Equal(new[] { "activate-root" }, Assert.Single(fromInput, item => item is { NodeId: "nested", PortId: "execute" }).ReplacedConnectionIds.ToArray());
        var alt = Assert.Single(GraphEditing.CompatibleTargets(Branch(), new("nested", "false")), item => item is { NodeId: "failure", PortId: "execute" });
        Assert.Equal(new[] { "nested-false" }, alt.ReplacedConnectionIds.ToArray());
        Assert.Contains(GraphEditing.CompatibleTargets(Branch(), new("nested", "true")), item => item is { NodeId: "root", PortId: "execute" } && item.WouldCreateCycle);
    }

    [Fact]
    public void Execution_inputs_without_alternatives_also_report_the_displaced_incoming_wire()
    {
        var targets = GraphEditing.CompatibleTargets(Linear(), new("input", "then"));

        // Schema 1.23 keeps one incoming execution edge per input, and the source pin already has this one wire.
        Assert.Equal(new[] { "activate-output" }, Assert.Single(targets, item => item is { NodeId: "output", PortId: "execute" }).ReplacedConnectionIds.ToArray());
    }

    [Fact]
    public void An_output_data_input_accepts_any_data_type_in_a_retargeting_schema_and_reports_the_adopted_type()
    {
        var targets = GraphEditing.CompatibleTargets(Unified(), new("array", "out"));

        var output = Assert.Single(targets, item => item is { NodeId: "output", PortId: "in" });
        Assert.Equal("array<string>", output.DataType);
        Assert.Contains(GraphEditing.CompatibleTargets(Unified(), new("input", "out")), item => item is { NodeId: "output", PortId: "in", DataType: "json" });
    }

    [Fact]
    public void An_output_data_input_keeps_its_declared_type_in_a_non_retargeting_schema()
    {
        var targets = GraphEditing.CompatibleTargets(Branch() with { SchemaVersion = "1.24" }, new("input", "out"));
        Assert.Contains(targets, item => item is { NodeId: "output", PortId: "in", DataType: "string" });
        Assert.DoesNotContain(GraphEditing.CompatibleTargets(McpPins(), new("max", "out")), item => item.NodeId == "output");
    }

    [Fact]
    public void Legacy_schemas_mirror_ConnectPins_including_self_connection_rejection()
    {
        var legacy = Legacy();
        var targets = GraphEditing.CompatibleTargets(legacy, new("upper", "out"));

        Assert.DoesNotContain(targets, item => item.NodeId == "upper");
        var output = Assert.Single(targets, item => item is { NodeId: "output", PortId: "in" });
        Assert.True(output.IsOccupied);
        Assert.Equal(new[] { "e2" }, output.ReplacedConnectionIds.ToArray());
        // Legacy Output accepts any single occupant to be replaced? No: Output inputs keep existing wires, only the source pin's wire moves.
        Assert.Contains(GraphEditing.CompatibleTargets(legacy, new("input", "out")), item => item is { NodeId: "reverse", PortId: "in", IsOccupied: true });
    }

    // ---- oracle helpers ----

    private sealed record Pin(string NodeId, string PortId, WorkflowPortDirection Direction, WorkflowPortKind Kind);

    private static ImmutableArray<Pin> AllPins(WorkflowDefinition definition, bool explicitGraph) =>
    [
        .. definition.Nodes.SelectMany(node => explicitGraph
            ? WorkflowPorts.Explicit(node.Value).Select(port => new Pin(node.Key, port.Id, port.Direction, port.Kind))
            : WorkflowPorts.Inputs(node.Value).Select(port => new Pin(node.Key, port.Id, WorkflowPortDirection.Input, WorkflowPortKind.Data))
                .Concat(WorkflowPorts.Outputs(node.Value).Select(port => new Pin(node.Key, port.Id, WorkflowPortDirection.Output, WorkflowPortKind.Data))))
    ];

    private static WorkflowDefinition? TryConnect(WorkflowDefinition definition, Pin source, Pin target)
    {
        try { return GraphEditing.ConnectPins(definition, source.NodeId, source.PortId, target.NodeId, target.PortId); }
        catch (ArgumentException) { return null; }
    }

    private static bool Reaches(IEnumerable<ConnectionDefinition> edges, string from, string to)
    {
        var list = edges.ToArray();
        var seen = new HashSet<string>();
        var stack = new Stack<string>([from]);
        while (stack.TryPop(out var node))
        {
            if (node == to) return true;
            if (!seen.Add(node)) continue;
            foreach (var edge in list.Where(edge => edge.Source.NodeId == node)) stack.Push(edge.Target.NodeId);
        }
        return false;
    }

    // ---- fixtures ----

    private static ImmutableSortedDictionary<string, T> Dict<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static ConnectionDefinition Edge(string s, string sp, string t, string tp, string kind) => new(new(s, sp), new(t, tp), kind);

    private static WorkflowDefinition Linear() => new("1.23", "linear", "input",
        Dict<NodeDefinition>(("input", new(NodeTypes.Input, "1.0.0")), ("constant", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("!") }),
            ("concat", new(NodeTypes.TextConcat, "1.0.0")), ("output", new(NodeTypes.Output, "1.0.0"))),
        Dict(("input-value", Edge("input", "out", "concat", "left", "data")), ("suffix", Edge("constant", "out", "concat", "right", "data")),
            ("result", Edge("concat", "out", "output", "in", "data"))))
    { ExecutionConnections = Dict(("activate-output", Edge("input", "then", "output", "execute", "execution"))) };

    private static WorkflowDefinition Branch() => new("1.26", "branch", "input",
        Dict<NodeDefinition>(("input", new(NodeTypes.Input, "1.0.0")), ("root-value", new(NodeTypes.BooleanConstant, "1.0.0") { BooleanConstant = new(true) }),
            ("nested-value", new(NodeTypes.BooleanConstant, "1.0.0") { BooleanConstant = new(false) }), ("root", new(NodeTypes.BooleanBranch, "1.0.0")),
            ("nested", new(NodeTypes.BooleanBranch, "1.0.0")), ("output", new(NodeTypes.Output, "1.0.0")),
            ("failure", new(NodeTypes.Terminate, "1.0.0") { Termination = new(WorkflowTerminationOutcomes.Failure) }),
            ("success", new(NodeTypes.Terminate, "1.0.0") { Termination = new(WorkflowTerminationOutcomes.Success) })),
        Dict(("root-condition", Edge("root-value", "out", "root", "condition", "data")), ("nested-condition", Edge("nested-value", "out", "nested", "condition", "data")),
            ("output-value", Edge("input", "out", "output", "in", "data"))))
    {
        ExecutionConnections = Dict(("activate-root", Edge("input", "then", "root", "execute", "execution")), ("root-true", Edge("root", "true", "nested", "execute", "execution")),
            ("root-false", Edge("root", "false", "failure", "execute", "execution")), ("nested-true", Edge("nested", "true", "output", "execute", "execution")),
            ("nested-false", Edge("nested", "false", "success", "execute", "execution")))
    };

    private static WorkflowDefinition Unified() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "typed", "input",
        Dict<NodeDefinition>(
            ("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = new([new("name", "Name", "string", true), new("age", "Age", "integer", false)]) }),
            ("array", new(NodeTypes.Input, "1.0.0") { InputDataType = "array<string>" }),
            ("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("name", "string") }),
            ("count", new(NodeTypes.IntegerConstant, "1.0.0") { IntegerConstant = new(3) }),
            ("text", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("x") }),
            ("concat", new(NodeTypes.TextConcat, "1.0.0")),
            ("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" })),
        Dict(("c1", Edge("input", "out", "get", "in", "data")), ("c2", Edge("get", "out", "concat", "left", "data")), ("c3", Edge("text", "out", "concat", "right", "data")),
            ("c4", Edge("input", "out", "output", "in", "data"))))
    { ExecutionConnections = Dict(("x", Edge("input", "then", "output", "execute", "execution"))) };

    private static WorkflowDefinition UnifiedTyped() => Unified();

    private static WorkflowDefinition McpPins() => new(WorkflowSchemaVersions.DirectMcpPinsGraph, "mcp", "input",
        Dict<NodeDefinition>(("input", new(NodeTypes.Input, "1.0.0")), ("path", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("README.md") }),
            ("max", new(NodeTypes.IntegerConstant, "1.0.0") { IntegerConstant = new(50000) }),
            ("tool", new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest("demo.read", new string('a', 64)))
            { McpInputPorts = [new("arg.path", "path", "string", true), new("arg.maxBytes", "maxBytes", "integer", false)] }),
            ("output", new(NodeTypes.Output, "1.0.0"))),
        Dict(("path", Edge("path", "out", "tool", "arg.path", "data")), ("max", Edge("max", "out", "tool", "arg.maxBytes", "data")),
            ("output-value", Edge("tool", "out", "output", "in", "data"))))
    {
        ExecutionConnections = Dict(("a", Edge("input", "then", "tool", "execute", "execution")), ("b", Edge("tool", "then", "output", "execute", "execution")))
    };

    private static WorkflowDefinition Legacy() => new("1.0", "legacy", "input",
        Dict<NodeDefinition>(("input", new(NodeTypes.Input, "1.0.0")), ("upper", new(NodeTypes.Uppercase, "1.0.0")),
            ("reverse", new(NodeTypes.Reverse, "1.0.0")), ("output", new(NodeTypes.Output, "1.0.0"))),
        Dict(("e1", Edge("input", "out", "upper", "in", "data")), ("e2", Edge("upper", "out", "output", "in", "data"))));
}
