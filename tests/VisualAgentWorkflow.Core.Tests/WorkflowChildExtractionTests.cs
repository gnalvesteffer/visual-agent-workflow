using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0070, "Extract selection to child workflow: review outcome (2026-12-03)": the Core-only planner. The source is a
/// For Each whose body holds one inline Sequence (a shape public validation still rejects); the plan returns a child draft,
/// and Bind swaps the region for a pinned call.
/// </summary>
public sealed class WorkflowChildExtractionTests
{
    private static readonly string[] Selection = ["sequence", "agent", "upper"];

    private static ConnectionDefinition Execution(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "execution");

    private static ConnectionDefinition Data(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "data");

    /// <summary>For Each over three items; its body runs a Sequence whose two routes (an Agent and an uppercase step) return to the feedback pin.</summary>
    internal static WorkflowDefinition InlineSource(string workflowId = "inline-parent") => new(WorkflowSchemaVersions.UnifiedWorkflowGraph,
        workflowId, "input",
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"a\",\"b\",\"c\"]") },
            ["each"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String },
            ["body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "Agent"), new("second", "Transform")]) },
            ["agent"] = new(NodeTypes.Agent, "1.0.0", Agent: new("fixture", null, "Process input", [])),
            ["upper"] = new(NodeTypes.SequenceUppercase, "1.0.0"),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        }.ToImmutableSortedDictionary(),
        new Dictionary<string, ConnectionDefinition>
        {
            ["items-each"] = Data("items", "out", "each", "array"),
            ["item-agent"] = Data("each", "item", "agent", "in"),
            ["item-upper"] = Data("each", "item", "upper", "in"),
            ["result"] = Data("agent", "out", "output", "in")
        }.ToImmutableSortedDictionary())
    {
        ExecutionConnections = new Dictionary<string, ConnectionDefinition>
        {
            ["start"] = Execution("input", "then", "each", "execute"),
            ["body-start"] = Execution("each", "body", "body", "execute"),
            ["body-sequence"] = Execution("body", "then", "sequence", "execute"),
            ["sequence-first"] = Execution("sequence", "then.first", "agent", "execute"),
            ["sequence-second"] = Execution("sequence", "then.second", "upper", "execute"),
            ["first-return"] = Execution("agent", "out", "each", "feedback"),
            ["second-return"] = Execution("upper", "then", "each", "feedback"),
            ["complete"] = Execution("each", "completed", "output", "execute")
        }.ToImmutableSortedDictionary()
    };

    private static WorkflowChildExtractionPlan Prepare(WorkflowDefinition source, IEnumerable<string>? selection = null,
        string childId = "extracted-child") =>
        WorkflowChildExtraction.Prepare(source, WorkflowLayout.Create(source), selection ?? Selection, childId);

    private static WorkflowDefinition With(WorkflowDefinition source, Func<ImmutableSortedDictionary<string, NodeDefinition>, ImmutableSortedDictionary<string, NodeDefinition>>? nodes = null,
        Func<ImmutableSortedDictionary<string, ConnectionDefinition>, ImmutableSortedDictionary<string, ConnectionDefinition>>? data = null,
        Func<ImmutableSortedDictionary<string, ConnectionDefinition>, ImmutableSortedDictionary<string, ConnectionDefinition>>? execution = null) =>
        source with
        {
            Nodes = nodes?.Invoke(source.Nodes) ?? source.Nodes,
            Connections = data?.Invoke(source.Connections) ?? source.Connections,
            ExecutionConnections = execution?.Invoke(source.ExecutionConnections!) ?? source.ExecutionConnections
        };

    private static string[] Errors(WorkflowChildExtractionPlan plan) =>
        [.. plan.Diagnostics.Where(diagnostic => diagnostic.Severity == "error").Select(diagnostic => diagnostic.Code)];

    private static PublishedWorkflowRevision Publish(WorkflowDefinition draft, int version = 1) =>
        new(version, WorkflowRevision.Create(draft, "test"));

    [Fact]
    public void The_inline_source_is_not_publicly_valid_so_the_planner_cannot_rely_on_validation_of_its_input()
    {
        Assert.Contains(WorkflowValidator.Validate(InlineSource()), issue => issue.Code == "foreach.sequence.unsupported");
    }

    [Fact]
    public void The_inline_source_is_an_editable_draft_but_never_strictly_serializable_publishable_or_runnable()
    {
        var source = InlineSource();

        // The Studio extract action starts from this shape, so editing and saving a draft must accept it.
        var draft = WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(source));
        Assert.Equal(WorkflowJson.ComputeDraftHash(source), WorkflowJson.ComputeDraftHash(draft));
        // Strict serialization, revisions (publish, run) still refuse it.
        Assert.Throws<ArgumentException>(() => WorkflowJson.Serialize(source));
        Assert.Throws<ArgumentException>(() => WorkflowRevision.Create(source, "test"));
        // Only that one rule was relaxed: a For Each in a graph with a Sequence still fails for any other structural error.
        var broken = source with { Nodes = source.Nodes.SetItem("each", source.Nodes["each"] with { ArrayElementType = null }) };
        Assert.Throws<ArgumentException>(() => WorkflowJson.SerializeDraft(broken with { Connections = broken.Connections.SetItem("result", Data("agent", "out", "agent", "in")) }));
    }

    [Fact]
    public void Prepare_returns_a_valid_child_draft_boundary_layout_and_budget_preview()
    {
        var plan = Prepare(InlineSource());

        Assert.True(plan.IsExtractable, string.Join("; ", plan.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.Empty(Errors(plan));
        var child = plan.ChildDraft!;
        Assert.Empty(WorkflowValidator.Validate(child));
        Assert.Equal(WorkflowSchemaVersions.UnifiedWorkflowGraph, child.SchemaVersion);
        Assert.Equal("extracted-child", child.WorkflowId);
        Assert.Equal(["agent", "input", "output", "sequence", "upper"], child.Nodes.Keys);
        Assert.Equal("input", child.EntryNodeId);
        WorkflowLayoutJson.Validate(plan.ChildLayout!, child);

        var boundary = plan.Boundary!;
        Assert.Equal((WorkflowDataTypes.String, WorkflowDataTypes.String), (boundary.InputDataType, boundary.OutputDataType));
        Assert.Equal(new PortReference("each", "item"), boundary.InputSource);
        Assert.Equal(new PortReference("agent", "out"), boundary.OutputSource);
        Assert.Equal(("each", "call"), (boundary.ForEachNodeId, boundary.CallNodeId));
        Assert.Empty(boundary.ParameterIds);
        Assert.Equal(WorkflowJson.ComputeHash(WorkflowRevision.Create(child, "x").Definition), plan.ExpectedContentHash);

        // Both routes of the Sequence now end at the child Output, and the entry is the child Input.
        Assert.Contains(child.ExecutionConnections!.Values, edge => edge.Source == new PortReference("input", "then") && edge.Target == new PortReference("sequence", "execute"));
        Assert.Equal(2, child.ExecutionConnections!.Values.Count(edge => edge.Target == new PortReference("output", "execute")));
        Assert.Contains(child.Connections.Values, edge => edge.Source == new PortReference("input", "out") && edge.Target == new PortReference("agent", "in"));
        Assert.Contains(child.Connections.Values, edge => edge.Source == new PortReference("agent", "out") && edge.Target == new PortReference("output", "in"));

        var preview = Assert.Single(plan.Diagnostics, diagnostic => diagnostic.Code == WorkflowChildExtractionCodes.PreviewBudget);
        Assert.Equal("info", preview.Severity);
        Assert.Contains("1,024-pass", preview.Message, StringComparison.Ordinal);
        Assert.Contains("each/N/call", preview.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Prepare_is_deterministic_and_independent_of_selection_order()
    {
        var source = InlineSource();
        var layout = WorkflowLayout.Create(source);

        var first = WorkflowChildExtraction.Prepare(source, layout, Selection, "extracted-child");
        var second = WorkflowChildExtraction.Prepare(source, layout, Selection.Reverse(), "extracted-child");

        Assert.Equal(first.ExpectedContentHash, second.ExpectedContentHash);
        Assert.Equal(WorkflowJson.Serialize(first.ChildDraft!), WorkflowJson.Serialize(second.ChildDraft!));
    }

    [Fact]
    public void Round_trip_publish_then_bind_gives_a_valid_parent_with_one_pinned_call()
    {
        var source = InlineSource();
        var plan = Prepare(source);
        var published = Publish(plan.ChildDraft!, version: 3);

        var binding = plan.Bind(published);

        Assert.True(binding.IsBound, string.Join("; ", binding.Diagnostics.Select(diagnostic => diagnostic.Message)));
        var parent = binding.Definition!;
        Assert.Empty(WorkflowValidator.Validate(parent));
        Assert.Empty(WorkflowValidator.Validate(plan.ChildDraft!));
        WorkflowLayoutJson.Validate(binding.Layout!, parent);
        Assert.Equal("call", binding.CallNodeId);
        Assert.DoesNotContain(parent.Nodes.Keys, id => id is "sequence" or "agent" or "upper");
        var call = parent.Nodes["call"].WorkflowCall!;
        Assert.Equal(("extracted-child", published.Revision.RevisionId, 3, published.Revision.ContentHash),
            (call.WorkflowId, call.RevisionId, call.Version, call.ContentHash));

        // The entry, the single item input, the single data exit and the single feedback return are rewired.
        Assert.Equal([new PortReference("body", "then")], parent.ExecutionConnections!.Values
            .Where(edge => edge.Target == new PortReference("call", "execute")).Select(edge => edge.Source));
        Assert.Equal([new PortReference("each", "feedback")], parent.ExecutionConnections.Values
            .Where(edge => edge.Source.NodeId == "call").Select(edge => edge.Target));
        Assert.Equal([new PortReference("each", "item")], parent.Connections.Values
            .Where(edge => edge.Target == new PortReference("call", "in")).Select(edge => edge.Source));
        Assert.Equal([new PortReference("output", "in")], parent.Connections.Values
            .Where(edge => edge.Source == new PortReference("call", "out")).Select(edge => edge.Target));
        Assert.Equal(source.Nodes.Count - 3 + 1, parent.Nodes.Count);
    }

    [Fact]
    public void A_region_that_reads_parameters_declares_and_maps_them()
    {
        var parts = ImmutableArray.Create(new PromptPart("literal", "Say "), new PromptPart("parameter", "tone"), new PromptPart("input", ""));
        var source = InlineSource();
        source = With(source, nodes: nodes => nodes.SetItem("agent", nodes["agent"] with
            { Agent = nodes["agent"].Agent! with { UserMessage = new(parts) } })) with
        {
            Parameters = new Dictionary<string, WorkflowParameterDefinition>
            {
                ["tone"] = new("Tone", "calm"),
                ["unused"] = new("Unused", "x")
            }.ToImmutableSortedDictionary()
        };
        var plan = Prepare(source);

        Assert.True(plan.IsExtractable, string.Join("; ", plan.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.Equal(["tone"], plan.ChildDraft!.Parameters!.Keys.ToArray());
        Assert.Equal(["tone"], plan.Boundary!.ParameterIds.ToArray());
        var binding = plan.Bind(Publish(plan.ChildDraft));
        Assert.True(binding.IsBound, string.Join("; ", binding.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.Equal([new WorkflowCallParameterMapping("tone", "tone")], binding.Definition!.Nodes["call"].WorkflowCall!.ParameterMappings);
        Assert.Contains("unused", binding.Definition.Parameters!.Keys);
    }

    [Fact]
    public void A_region_without_a_data_exit_still_extracts_with_a_pass_through_output()
    {
        var source = With(InlineSource(),
            nodes: nodes => nodes.Add("constant", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("done") }),
            data: data => data.SetItem("result", Data("constant", "out", "output", "in")));
        var plan = Prepare(source);

        Assert.True(plan.IsExtractable, string.Join("; ", plan.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.Equal(new PortReference("each", "item"), plan.Boundary!.InputSource);
        Assert.Null(plan.Boundary.OutputSource);
        Assert.Contains(plan.ChildDraft!.Connections.Values, edge =>
            edge.Source == new PortReference("input", "out") && edge.Target == new PortReference("output", "in"));
        var binding = plan.Bind(Publish(plan.ChildDraft!));
        Assert.True(binding.IsBound, string.Join("; ", binding.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.DoesNotContain(binding.Definition!.Connections.Values, edge => edge.Source.NodeId == "call");
    }

    [Fact]
    public void Bind_refuses_a_revision_whose_content_differs_from_the_plan()
    {
        var plan = Prepare(InlineSource());
        var tampered = plan.ChildDraft! with
        {
            Nodes = plan.ChildDraft.Nodes.SetItem("agent", plan.ChildDraft.Nodes["agent"] with
                { Agent = plan.ChildDraft.Nodes["agent"].Agent! with { Instructions = "Something else" } })
        };

        var binding = plan.Bind(Publish(tampered));

        Assert.False(binding.IsBound);
        Assert.Equal([WorkflowChildExtractionCodes.BindHash], binding.Diagnostics.Select(diagnostic => diagnostic.Code));
    }

    [Fact]
    public void Bind_refuses_a_revision_whose_boundary_differs_from_the_plan()
    {
        var plan = Prepare(InlineSource());
        var childDraft = plan.ChildDraft!;
        var wrongBoundary = childDraft with
        {
            WorkflowId = "another-child",
            Parameters = new Dictionary<string, WorkflowParameterDefinition> { ["extra"] = new("Extra", "x") }.ToImmutableSortedDictionary()
        };

        var binding = plan.Bind(Publish(wrongBoundary));

        Assert.False(binding.IsBound);
        Assert.Contains(WorkflowChildExtractionCodes.BindBoundary, binding.Diagnostics.Select(diagnostic => diagnostic.Code));
        Assert.Contains(WorkflowChildExtractionCodes.BindHash, binding.Diagnostics.Select(diagnostic => diagnostic.Code));
    }

    [Fact]
    public void Bind_reports_a_parent_that_does_not_validate_instead_of_returning_it()
    {
        var source = With(InlineSource(), nodes: nodes => nodes.SetItem("output", new(NodeTypes.Output, "9.9.9")));
        var plan = Prepare(source);

        var binding = plan.Bind(Publish(plan.ChildDraft!));

        Assert.False(binding.IsBound);
        Assert.Equal([WorkflowChildExtractionCodes.BindParentInvalid], binding.Diagnostics.Select(diagnostic => diagnostic.Code));
    }

    [Fact]
    public void Bind_on_a_refused_plan_and_a_null_revision_fail_loudly()
    {
        var refused = Prepare(InlineSource(), selection: []);
        Assert.False(refused.IsExtractable);
        Assert.Throws<InvalidOperationException>(() => refused.Bind(Publish(Prepare(InlineSource()).ChildDraft!)));
        Assert.Throws<ArgumentNullException>(() => Prepare(InlineSource()).Bind(null!));
    }

    public static TheoryData<string, string> NodeTypeRefusals => new()
    {
        { NodeTypes.Wait, WorkflowChildExtractionCodes.UnsupportedNode },
        { NodeTypes.Condition, WorkflowChildExtractionCodes.UnsupportedNode },
        { NodeTypes.Break, WorkflowChildExtractionCodes.UnsupportedNode },
        { NodeTypes.ParallelFork, WorkflowChildExtractionCodes.UnsupportedNode },
        { NodeTypes.Loop, WorkflowChildExtractionCodes.UnsupportedNode },
        { NodeTypes.ForEach, WorkflowChildExtractionCodes.UnsupportedNode },
        { NodeTypes.Input, WorkflowChildExtractionCodes.UnsupportedNode },
        { NodeTypes.Output, WorkflowChildExtractionCodes.UnsupportedNode },
        { NodeTypes.VariableGet, WorkflowChildExtractionCodes.VariableAccess },
        { NodeTypes.VariableSet, WorkflowChildExtractionCodes.VariableAccess }
    };

    [Theory]
    [MemberData(nameof(NodeTypeRefusals))]
    public void Prepare_refuses_a_region_node_of_an_unsupported_type(string type, string code)
    {
        var plan = Prepare(With(InlineSource(), nodes: nodes => nodes.SetItem("upper", new(type, "1.0.0"))));

        Assert.False(plan.IsExtractable);
        Assert.Equal([code], Errors(plan));
        Assert.Null(plan.ChildDraft);
    }

    [Fact]
    public void Prepare_refuses_an_empty_unknown_or_sequence_less_selection()
    {
        Assert.Equal([WorkflowChildExtractionCodes.NotRegion], Errors(Prepare(InlineSource(), selection: [])));
        Assert.Equal([WorkflowChildExtractionCodes.NotRegion], Errors(Prepare(InlineSource(), selection: ["sequence", "missing"])));
        Assert.Equal([WorkflowChildExtractionCodes.NotRegion], Errors(Prepare(InlineSource(), selection: ["agent", "upper"])));
    }

    [Fact]
    public void Prepare_refuses_a_selected_node_that_is_not_on_a_route_of_the_sequence()
    {
        var plan = Prepare(InlineSource(), selection: ["sequence", "agent", "upper", "items"]);

        Assert.Equal([WorkflowChildExtractionCodes.NotRegion], Errors(plan));
    }

    [Fact]
    public void Prepare_refuses_a_second_execution_entry_into_the_region()
    {
        var plan = Prepare(With(InlineSource(), execution: edges => edges.Add("side-entry", Execution("body", "then", "upper", "execute"))));

        Assert.Equal([WorkflowChildExtractionCodes.NotRegion], Errors(plan));
    }

    [Fact]
    public void Prepare_refuses_routes_that_merge_before_returning()
    {
        // Both routes pass through one shared step, so the region is ambiguous.
        var source = With(InlineSource(),
            nodes: nodes => nodes.Add("shared", new(NodeTypes.SequenceReverse, "1.0.0")),
            execution: edges => edges.SetItem("first-return", Execution("agent", "out", "shared", "execute"))
                .SetItem("second-return", Execution("upper", "then", "shared", "execute"))
                .Add("shared-return", Execution("shared", "then", "each", "feedback")));

        Assert.Equal([WorkflowChildExtractionCodes.NotRegion], Errors(Prepare(source, [.. Selection, "shared"])));
    }

    [Fact]
    public void Prepare_refuses_a_sequence_whose_selection_leaves_a_route_outside()
    {
        Assert.Equal([WorkflowChildExtractionCodes.RouteLeavesRegion], Errors(Prepare(InlineSource(), selection: ["sequence", "agent"])));
    }

    [Fact]
    public void Prepare_refuses_a_route_that_continues_to_something_other_than_the_for_each_feedback()
    {
        var source = With(InlineSource(), execution: edges => edges.SetItem("second-return", Execution("upper", "then", "output", "execute")));

        Assert.Equal([WorkflowChildExtractionCodes.RouteLeavesRegion], Errors(Prepare(source)));
    }

    [Fact]
    public void Prepare_refuses_a_sequence_output_with_no_route_and_a_route_that_ends()
    {
        Assert.Equal([WorkflowChildExtractionCodes.RouteLeavesRegion],
            Errors(Prepare(With(InlineSource(), execution: edges => edges.Remove("sequence-second").Remove("second-return")))));
        Assert.Equal([WorkflowChildExtractionCodes.RouteLeavesRegion],
            Errors(Prepare(With(InlineSource(), execution: edges => edges.Remove("second-return")))));
    }

    [Fact]
    public void Prepare_refuses_a_sequence_that_is_not_in_a_for_each_body()
    {
        var source = With(InlineSource(), execution: edges => edges.SetItem("body-sequence", Execution("input", "then", "sequence", "execute")));

        Assert.Equal([WorkflowChildExtractionCodes.NotRegion], Errors(Prepare(source)));
    }

    [Fact]
    public void Prepare_refuses_shaped_json_crossing_the_boundary()
    {
        var shape = new JsonObjectShape([new("name", "name", WorkflowDataTypes.String, true)]);
        var source = With(InlineSource(),
            nodes: nodes => nodes.SetItem("input", new(NodeTypes.Input, "1.0.0") { InputDataType = WorkflowDataTypes.Json, InputShape = shape }),
            data: data => data.SetItem("item-upper", Data("input", "out", "upper", "in")));

        Assert.Equal([WorkflowChildExtractionCodes.ShapedJson], Errors(Prepare(source)));
    }

    [Fact]
    public void Prepare_refuses_a_crossing_wire_that_is_not_string_or_json()
    {
        // The only outside value is the integer index. Two or more outside values may include scalars (packed), a lone integer may not.
        var source = With(InlineSource(), data: data => data.SetItem("item-upper", Data("each", "index", "upper", "in")).SetItem("item-agent", Data("each", "index", "agent", "in")));

        var plan = Prepare(source);

        Assert.Equal([WorkflowChildExtractionCodes.CrossingType], Errors(plan));
        Assert.Contains("Integer", plan.Diagnostics.Single(diagnostic => diagnostic.Severity == "error").Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The Sequence's second route reads a constant instead of the item, so the region reads two outside strings.</summary>
    private static WorkflowDefinition TwoInputs() => With(InlineSource(),
        nodes: nodes => nodes.Add("constant", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("x") }),
        data: data => data.SetItem("item-upper", Data("constant", "out", "upper", "in")));

    [Fact]
    public void Prepare_packs_two_outside_inputs_into_one_shaped_child_input_read_back_by_typed_gets()
    {
        var plan = Prepare(TwoInputs());

        Assert.True(plan.IsExtractable, string.Join("; ", plan.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.Empty(Errors(plan));
        var boundary = plan.Boundary!;
        Assert.Equal(WorkflowDataTypes.Json, boundary.InputDataType);
        Assert.Null(boundary.InputSource);
        Assert.Equal([new PortReference("constant", "out"), new PortReference("each", "item")], boundary.PackedInputs.Select(input => input.Source));
        Assert.All(boundary.PackedInputs, input => Assert.Matches("^field-[0-9a-f]{8}$", input.FieldId));
        Assert.All(boundary.PackedInputs, input => Assert.Equal(WorkflowDataTypes.String, input.DataType));
        Assert.Equal("pack", boundary.PackNodeId);

        var child = plan.ChildDraft!;
        Assert.Empty(WorkflowValidator.Validate(child));
        var input = child.Nodes["input"];
        Assert.Equal(WorkflowDataTypes.Json, input.InputDataType);
        Assert.Equal(boundary.PackedInputs.Select(packed => packed.FieldId), input.InputShape!.Fields.Select(field => field.Id));
        Assert.All(input.InputShape.Fields, field => Assert.True(field.Required));
        var gets = child.Nodes.Where(pair => pair.Value.Type == NodeTypes.ObjectGet).ToArray();
        Assert.Equal(2, gets.Length);
        Assert.Equal(boundary.PackedInputs.Select(packed => packed.FieldId).Order(), gets.Select(pair => pair.Value.ObjectGet!.FieldId).Order());
        // Every read hangs off the Input, and the region reads only from the reads (never from the Input directly).
        Assert.All(gets, pair => Assert.Contains(child.Connections.Values, edge => edge.Source == new PortReference("input", "out") && edge.Target == new PortReference(pair.Key, "in")));
        Assert.DoesNotContain(child.Connections.Values, edge => edge.Source == new PortReference("input", "out") && edge.Target.NodeId is "agent" or "upper");
        Assert.Equal(2, plan.ChildDraft!.Connections.Values.Count(edge => edge.Source.NodeId.StartsWith("pack-get", StringComparison.Ordinal) && edge.Target.NodeId is "agent" or "upper"));
        WorkflowLayoutJson.Validate(plan.ChildLayout!, child);
        var info = Assert.Single(plan.Diagnostics, diagnostic => diagnostic.Code == WorkflowChildExtractionCodes.PreviewPacking);
        Assert.Equal("info", info.Severity);
    }

    [Fact]
    public void Bind_adds_one_make_object_node_that_feeds_the_pinned_call_and_the_parent_validates()
    {
        var source = TwoInputs();
        var plan = Prepare(source);
        var binding = plan.Bind(Publish(plan.ChildDraft!));

        Assert.True(binding.IsBound, string.Join("; ", binding.Diagnostics.Select(diagnostic => diagnostic.Message)));
        var parent = binding.Definition!;
        Assert.Empty(WorkflowValidator.Validate(parent));
        WorkflowLayoutJson.Validate(binding.Layout!, parent);
        Assert.Equal(NodeTypes.ObjectMake, parent.Nodes["pack"].Type);
        Assert.Equal(plan.Boundary!.InputShape, parent.Nodes["pack"].ObjectMake);
        Assert.Equal([new PortReference("pack", "out")], parent.Connections.Values.Where(edge => edge.Target == new PortReference("call", "in")).Select(edge => edge.Source));
        foreach (var packed in plan.Boundary.PackedInputs)
            Assert.Contains(parent.Connections.Values, edge => edge.Source == packed.Source && edge.Target == new PortReference("pack", packed.FieldId));
        Assert.Equal(source.Nodes.Count - 3 + 2, parent.Nodes.Count);
        Assert.Equal("Pack inputs", binding.Layout!.Nodes["pack"].Label);
    }

    [Fact]
    public void Packed_inputs_are_deterministic_and_the_ids_come_from_the_source_port_not_a_counter()
    {
        var first = Prepare(TwoInputs());
        var second = Prepare(TwoInputs(), selection: ["upper", "agent", "sequence"]);

        Assert.Equal(first.ExpectedContentHash, second.ExpectedContentHash);
        Assert.Equal(first.Boundary!.PackedInputs.Select(packed => packed.FieldId), second.Boundary!.PackedInputs.Select(packed => packed.FieldId));
        // A different second source gives a different field ID for it and keeps the item field.
        var other = With(TwoInputs(), nodes: nodes => nodes.Remove("constant").Add("other", new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("x") }),
            data: data => data.SetItem("item-upper", Data("other", "out", "upper", "in")));
        var itemField = first.Boundary.PackedInputs.Single(packed => packed.Source.NodeId == "each").FieldId;
        Assert.Equal(itemField, Prepare(other).Boundary!.PackedInputs.Single(packed => packed.Source.NodeId == "each").FieldId);
        Assert.NotEqual(first.Boundary.PackedInputs.Single(packed => packed.Source.NodeId == "constant").FieldId,
            Prepare(other).Boundary!.PackedInputs.Single(packed => packed.Source.NodeId == "other").FieldId);
    }

    [Fact]
    public void One_packed_source_feeding_two_region_nodes_gets_one_read_and_one_pin()
    {
        var source = With(TwoInputs(),
            nodes: nodes => nodes.Add("upper2", new(NodeTypes.SequenceUppercase, "1.0.0")),
            data: data => data.Add("constant-upper2", Data("constant", "out", "upper2", "in")),
            execution: edges => edges.SetItem("second-return", Execution("upper2", "then", "each", "feedback")).Add("upper-upper2", Execution("upper", "then", "upper2", "execute")));

        var plan = Prepare(source, ["sequence", "agent", "upper", "upper2"]);

        Assert.True(plan.IsExtractable, string.Join("; ", plan.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.Equal(2, plan.Boundary!.PackedInputs.Length);
        var constantRead = plan.ChildDraft!.Nodes.Single(pair => pair.Value.ObjectGet?.FieldId == plan.Boundary.PackedInputs.Single(packed => packed.Source.NodeId == "constant").FieldId).Key;
        Assert.Equal(["upper", "upper2"], plan.ChildDraft.Connections.Values.Where(edge => edge.Source.NodeId == constantRead && edge.Target.NodeId != "input")
            .Select(edge => edge.Target.NodeId).Order());
        var binding = plan.Bind(Publish(plan.ChildDraft));
        Assert.True(binding.IsBound, string.Join("; ", binding.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.Equal(2, binding.Definition!.Connections.Values.Count(edge => edge.Target.NodeId == "pack"));
    }

    [Fact]
    public void Prepare_refuses_to_pack_a_json_input_and_names_the_wire_and_the_supported_types()
    {
        var source = With(InlineSource(),
            nodes: nodes => nodes.Add("raw", new(NodeTypes.Input, "1.0.0") { InputDataType = WorkflowDataTypes.Json }),
            data: data => data.SetItem("item-upper", Data("raw", "out", "upper", "in")));

        var plan = Prepare(source);

        Assert.Equal([WorkflowChildExtractionCodes.MultipleCrossingInputs], Errors(plan));
        var message = plan.Diagnostics.Single(diagnostic => diagnostic.Severity == "error").Message;
        Assert.Contains("item-upper", message, StringComparison.Ordinal);
        Assert.Contains("'json'", message, StringComparison.Ordinal);
        Assert.Contains("string, integer, number and boolean", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Prepare_refuses_more_than_thirty_two_packed_inputs()
    {
        var nodes = InlineSource().Nodes.Remove("upper").Remove("agent");
        var data = InlineSource().Connections.Remove("item-agent").Remove("item-upper").Remove("result");
        var execution = InlineSource().ExecutionConnections!.Remove("sequence-first").Remove("sequence-second").Remove("first-return").Remove("second-return");
        var sequence = new NodeDefinition(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("a", "A"), new("b", "B"), new("c", "C")]) };
        nodes = nodes.SetItem("sequence", sequence);
        for (var route = 0; route < 3; route++)
        {
            var previous = ("sequence", $"then.{"abc"[route]}");
            for (var step = 0; step < 11; step++)
            {
                var id = $"u{route}-{step}";
                var constant = $"k{route}-{step}";
                nodes = nodes.Add(id, new(NodeTypes.SequenceUppercase, "1.0.0")).Add(constant, new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("x") });
                data = data.Add($"d-{id}", Data(constant, "out", id, "in"));
                execution = execution.Add($"e-{id}", Execution(previous.Item1, previous.Item2, id, "execute"));
                previous = (id, "then");
            }
            execution = execution.Add($"ret-{route}", Execution(previous.Item1, previous.Item2, "each", "feedback"));
        }
        var source = InlineSource() with { Nodes = nodes, Connections = data, ExecutionConnections = execution };
        var selection = nodes.Keys.Where(id => id == "sequence" || id.StartsWith('u'));

        var plan = Prepare(source, selection);

        Assert.Equal([WorkflowChildExtractionCodes.MultipleCrossingInputs], Errors(plan));
        Assert.Contains("at most 32", plan.Diagnostics.Single(diagnostic => diagnostic.Severity == "error").Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Bind_refuses_a_single_input_child_for_a_packed_plan()
    {
        var packed = Prepare(TwoInputs());
        var plain = Prepare(InlineSource()).ChildDraft!;

        var binding = packed.Bind(Publish(plain));

        Assert.False(binding.IsBound);
        Assert.Contains(binding.Diagnostics, diagnostic => diagnostic.Code == WorkflowChildExtractionCodes.BindBoundary);
    }

    [Fact]
    public void Prepare_refuses_more_than_one_data_exit()
    {
        var source = With(InlineSource(),
            nodes: nodes => nodes.Add("sink", new(NodeTypes.Uppercase, "1.0.0")),
            data: data => data.Add("other-result", Data("upper", "out", "sink", "in")));

        Assert.Equal([WorkflowChildExtractionCodes.MultipleExits], Errors(Prepare(source)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("-leading-dash")]
    [InlineData("inline-parent")]
    public void Prepare_refuses_an_invalid_or_colliding_child_id(string childId)
    {
        Assert.Equal([WorkflowChildExtractionCodes.ChildId], Errors(Prepare(InlineSource(), childId: childId)));
    }

    [Fact]
    public void Prepare_refuses_a_child_id_already_pinned_by_a_call_in_the_source()
    {
        var existing = WorkflowRevision.Create(Prepare(InlineSource()).ChildDraft!, "test");
        var source = With(InlineSource(), nodes: nodes => nodes.Add("older-call", new(NodeTypes.WorkflowCall, "1.0.0")
            { WorkflowCall = new(existing.Definition.WorkflowId, existing.RevisionId, 1, existing.ContentHash, existing.Definition) }));

        Assert.Equal([WorkflowChildExtractionCodes.ChildId], Errors(Prepare(source)));
    }

    [Fact]
    public void Prepare_refuses_a_child_over_the_node_limit_before_validating_it()
    {
        // Sequence paths are validated at 16 nodes each, so the 256-node guard is defensive for this slice: it fires first.
        var source = InlineSource();
        var nodes = source.Nodes.Remove("upper");
        var execution = source.ExecutionConnections!.Remove("sequence-second").Remove("second-return");
        var previous = new PortReference("sequence", "then.second");
        const int steps = 254;
        for (var index = 0; index < steps; index++)
        {
            nodes = nodes.Add($"step-{index:000}", new(NodeTypes.SequenceReverse, "1.0.0"));
            execution = execution.Add($"chain-{index:000}", new(previous, new($"step-{index:000}", "execute"), "execution"));
            previous = new($"step-{index:000}", "then");
        }
        execution = execution.Add("chain-return", new(previous, new("each", "feedback"), "execution"));
        var long_ = source with { Nodes = nodes, ExecutionConnections = execution, Connections = source.Connections.Remove("item-upper") };

        var plan = Prepare(long_, ["sequence", "agent", .. Enumerable.Range(0, steps).Select(index => $"step-{index:000}")]);

        Assert.Equal([WorkflowChildExtractionCodes.Limit], Errors(plan));
        Assert.Contains("256", plan.Diagnostics.Single(diagnostic => diagnostic.Severity == "error").Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Prepare_reports_a_route_longer_than_the_sequence_path_limit_as_an_invalid_child()
    {
        var source = InlineSource();
        var nodes = source.Nodes.Remove("upper");
        var execution = source.ExecutionConnections!.Remove("sequence-second").Remove("second-return");
        var previous = new PortReference("sequence", "then.second");
        for (var index = 0; index < 17; index++)
        {
            nodes = nodes.Add($"step-{index:000}", new(NodeTypes.SequenceReverse, "1.0.0"));
            execution = execution.Add($"chain-{index:000}", new(previous, new($"step-{index:000}", "execute"), "execution"));
            previous = new($"step-{index:000}", "then");
        }
        execution = execution.Add("chain-return", new(previous, new("each", "feedback"), "execution"));
        var longRoute = source with { Nodes = nodes, ExecutionConnections = execution, Connections = source.Connections.Remove("item-upper") };

        var plan = Prepare(longRoute, ["sequence", "agent", .. Enumerable.Range(0, 17).Select(index => $"step-{index:000}")]);

        Assert.Equal([WorkflowChildExtractionCodes.ChildInvalid], Errors(plan));
    }

    [Fact]
    public void Prepare_refuses_more_than_sixty_four_parameters()
    {
        WorkflowDefinition WithParameters(int count)
        {
            var parts = Enumerable.Range(0, count).Select(index => new PromptPart("parameter", $"p{index:000}")).ToImmutableArray();
            return With(InlineSource(), nodes: nodes => nodes.SetItem("agent", nodes["agent"] with
                { Agent = nodes["agent"].Agent! with { UserMessage = new(parts) } })) with
            {
                Parameters = Enumerable.Range(0, count).ToImmutableSortedDictionary(index => $"p{index:000}",
                    index => new WorkflowParameterDefinition($"P{index}", "v"), StringComparer.Ordinal)
            };
        }

        Assert.True(Prepare(WithParameters(64)).IsExtractable);
        Assert.Equal([WorkflowChildExtractionCodes.Limit], Errors(Prepare(WithParameters(65))));
    }

    [Fact]
    public void Prepare_reports_a_child_that_does_not_validate_instead_of_returning_it()
    {
        // The agent references a skill the source does not declare, so the child cannot validate.
        var source = With(InlineSource(), nodes: nodes => nodes.SetItem("agent", nodes["agent"] with
            { Agent = nodes["agent"].Agent! with { Skills = [new SkillReference("missing", "1", new string('a', 64))] } }));

        var plan = Prepare(source);

        Assert.Equal([WorkflowChildExtractionCodes.ChildInvalid], Errors(plan));
        Assert.Null(plan.ChildDraft);
    }

    [Fact]
    public void Prepare_carries_agent_skills_into_the_child()
    {
        var skill = WorkflowSkill.Create("tone", "1", "Tone", "Be calm.");
        var source = With(InlineSource(), nodes: nodes => nodes.SetItem("agent", nodes["agent"] with
            { Agent = nodes["agent"].Agent! with { Skills = [new SkillReference("tone", "1", skill.ContentHash)] } })) with
        {
            Skills = new Dictionary<string, WorkflowSkill> { ["tone@1"] = skill }.ToImmutableSortedDictionary()
        };

        var plan = Prepare(source);

        Assert.True(plan.IsExtractable, string.Join("; ", plan.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.Equal(["tone@1"], plan.ChildDraft!.Skills!.Keys);
    }

    [Fact]
    public void Prepare_keeps_the_layout_positions_and_replaces_the_region_with_the_call_in_the_parent_layout()
    {
        var source = InlineSource();
        var layout = WorkflowLayout.Create(source);
        var plan = WorkflowChildExtraction.Prepare(source, layout, Selection, "extracted-child");

        var binding = plan.Bind(Publish(plan.ChildDraft!));

        Assert.Equal(binding.Definition!.Nodes.Keys.Order(StringComparer.Ordinal), binding.Layout!.Nodes.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(layout.Nodes["each"], binding.Layout.Nodes["each"]);
        Assert.Equal(["agent", "input", "output", "sequence", "upper"], plan.ChildLayout!.Nodes.Keys);
    }
}
