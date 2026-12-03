using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>Decision 0082 function-port shapes, step 4: port-based shape editing used by the Studio function editor.</summary>
public sealed class GraphFunctionShapeEditingTests
{
    private static ImmutableArray<ValidationIssue> Validate(GraphFunctionDefinition function) =>
        GraphFunctionJson.Validate(function, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true);

    private static GraphFunctionDefinition Unshaped() => GraphFunctionJsonPortTests.Passthrough() with
    {
        Inputs = ImmutableSortedDictionary<string, GraphFunctionPort>.Empty.WithComparers(StringComparer.Ordinal).Add("order", new("Order", "string")),
        Outputs = ImmutableSortedDictionary<string, GraphFunctionPort>.Empty.WithComparers(StringComparer.Ordinal).Add("order", new("Order", "string"))
    };

    [Fact]
    public void Retyping_a_port_to_json_updates_the_boundary_and_retyping_away_drops_the_shape()
    {
        var json = GraphFunctionShapeEditing.SetPortType(Unshaped(), isInput: true, "order", WorkflowDataTypes.Json);
        Assert.Equal(WorkflowDataTypes.Json, json.Inputs["order"].DataType);
        Assert.Equal(WorkflowDataTypes.Json, json.Nodes["input"].OutputDataType);
        Assert.Null(json.Inputs["order"].Shape);
        Assert.Contains(Validate(json), issue => issue.Code == "graphFunction.port.json.shape-required");

        var back = GraphFunctionShapeEditing.SetPortType(GraphFunctionJsonPortTests.Passthrough(), isInput: true, "order", "string");
        Assert.Null(back.Inputs["order"].Shape);
        Assert.Equal("string", back.Nodes["input"].OutputDataType);
    }

    [Fact]
    public void Input_shape_fields_get_generated_ids_and_support_the_whole_edit_family()
    {
        var function = GraphFunctionShapeEditing.SetPortType(Unshaped(), true, "order", WorkflowDataTypes.Json);
        function = GraphFunctionShapeEditing.AddField(function, "order");
        function = GraphFunctionShapeEditing.AddField(function, "order");
        var fields = function.Inputs["order"].Shape!.Fields;
        Assert.Equal(2, fields.Length);
        Assert.StartsWith("field-", fields[0].Id);
        Assert.NotEqual(fields[0].Id, fields[1].Id);

        function = GraphFunctionShapeEditing.RenameField(function, "order", fields[0].Id, "  Units ");
        function = GraphFunctionShapeEditing.SetFieldType(function, "order", fields[0].Id, "integer");
        function = GraphFunctionShapeEditing.SetFieldRequired(function, "order", fields[1].Id, false);
        function = GraphFunctionShapeEditing.MoveField(function, "order", fields[1].Id, -1);
        var edited = function.Inputs["order"].Shape!.Fields;
        Assert.Equal(fields[1].Id, edited[0].Id);
        Assert.False(edited[0].Required);
        Assert.Equal(("Units", "integer"), (edited[1].Name, edited[1].Type));

        function = GraphFunctionShapeEditing.RemoveField(function, "order", fields[1].Id);
        function = GraphFunctionShapeEditing.RemoveField(function, "order", fields[0].Id);
        Assert.Null(function.Inputs["order"].Shape);
    }

    [Fact]
    public void Editing_a_field_that_a_body_object_get_reads_is_rejected_for_type_and_removal()
    {
        var function = GraphFunctionJsonPortTests.Quantity();
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.RemoveField(function, "order", "quantity"));
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.SetFieldType(function, "order", "quantity", "string"));
        var renamed = GraphFunctionShapeEditing.RenameField(function, "order", "quantity", "Count");
        Assert.Equal("Count", renamed.Inputs["order"].Shape!.Fields[0].Name);
        Assert.Empty(Validate(renamed));
    }

    [Fact]
    public void Field_limits_and_unknown_ports_are_rejected()
    {
        var function = GraphFunctionShapeEditing.SetPortType(Unshaped(), true, "order", WorkflowDataTypes.Json);
        for (var index = 0; index < JsonObjectShapeLimits.MaximumFields; index++) function = GraphFunctionShapeEditing.AddField(function, "order");
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.AddField(function, "order"));
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.AddField(function, "missing"));
        var stringPort = Unshaped();
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.AddField(stringPort, "order"));
    }

    [Fact]
    public void An_output_copies_the_shape_wired_to_it_and_can_drop_it()
    {
        var shape = GraphFunctionJsonPortTests.OrderShape();
        var function = GraphFunctionJsonPortTests.Passthrough(outputShape: new JsonObjectShape([new("quantity", "Units", "integer", true)]));
        Assert.Contains(Validate(function), issue => issue.Code == "object.shape.incompatible");
        var copied = GraphFunctionShapeEditing.SetOutputShapeFromSource(function, "order");
        Assert.Equal(shape.Fields.ToArray(), copied.Outputs["order"].Shape!.Fields.ToArray());
        Assert.Empty(Validate(copied));
        var removed = GraphFunctionShapeEditing.RemoveOutputShape(copied, "order");
        Assert.Null(removed.Outputs["order"].Shape);
        Assert.Contains(Validate(removed), issue => issue.Code == "graphFunction.port.json.shape-required");
        var unwired = copied with { Connections = copied.Connections.Clear() };
        Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.SetOutputShapeFromSource(unwired, "order"));
    }

    [Fact]
    public void The_connected_shape_is_reported_for_an_output_and_agent_tools_still_reject_json_ports()
    {
        Assert.Equal(GraphFunctionJsonPortTests.OrderShape().Fields.ToArray(), GraphFunctionShapeEditing.ConnectedShape(GraphFunctionJsonPortTests.Passthrough(), "order")!.Fields.ToArray());
        Assert.Null(GraphFunctionShapeEditing.ConnectedShape(GraphFunctionJsonPortTests.Quantity(), "quantity"));
        Assert.Contains(GraphFunctionJson.Validate(GraphFunctionJsonPortTests.Passthrough(), true, true, true, true), issue => issue.Code == "function.port.type");
    }

    private static WorkflowDefinition CallerWithUnshapedInput()
    {
        var caller = GraphFunctionJsonPortTests.ValidCaller();
        return caller with { Nodes = caller.Nodes.SetItem("input", caller.Nodes["input"] with { InputShape = null }) };
    }

    [Fact]
    public void A_workflow_input_adopts_the_shape_a_connected_function_call_requires()
    {
        var caller = CallerWithUnshapedInput();
        Assert.Contains(WorkflowValidator.Validate(caller), issue => issue.Code == "graphFunction.shape.source-required");
        Assert.NotNull(GraphEditing.RequiredShapeFromSink(caller, "input"));
        var adopted = GraphEditing.SetInputShapeFromSink(caller, "input");
        Assert.Equal(GraphFunctionJsonPortTests.OrderShape().Fields.ToArray(), adopted.Nodes["input"].InputShape!.Fields.ToArray());
        Assert.Empty(WorkflowValidator.Validate(adopted));
    }

    [Fact]
    public void Adopting_a_sink_shape_needs_a_json_input_with_a_shape_requiring_sink()
    {
        var caller = CallerWithUnshapedInput();
        var unwired = caller with { Connections = caller.Connections.Remove("a") };
        Assert.Null(GraphEditing.RequiredShapeFromSink(unwired, "input"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFromSink(unwired, "input"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetInputShapeFromSink(caller, "call"));
    }
}
