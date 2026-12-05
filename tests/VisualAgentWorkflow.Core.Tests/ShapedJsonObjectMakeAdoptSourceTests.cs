using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Studio gate 6 of the nested make pins ruling: field IDs are generated, so an author can never type a shape that matches a source. The pin of a nested object or
/// list-of-objects field adopts the connected source's shape (the make-side counterpart of <c>SetOutputShapeFromSource</c>), so a wired draft can be made compatible.
/// </summary>
public sealed class ShapedJsonObjectMakeAdoptSourceTests
{
    private static readonly JsonObjectShape Source = ShapedJsonObjectMakeNestedTests.Shape(
new JsonObjectFieldShape("street", "Street", "string", false), new JsonObjectFieldShape("zip", "Zip", "string", false));
    private static readonly JsonObjectShape Item = ShapedJsonObjectMakeNestedTests.Shape(new JsonObjectFieldShape("sku", "Sku", "string", true));

    private static WorkflowDefinition Graph(bool wired = true, bool reader = false)
    {
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = ShapedJsonObjectMakeNestedTests.Shape(ShapedJsonObjectMakeNestedTests.List("orders", true, Item)) })
            .Add("addr", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Source })
            .Add("list", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("orders", "array<json>") { ItemShape = Item } })
            .Add("make", new(NodeTypes.ObjectMake, "1.0.0")
            {
                ObjectMake = ShapedJsonObjectMakeNestedTests.Shape(
                    ShapedJsonObjectMakeNestedTests.Nested("address", true, ShapedJsonObjectMakeNestedTests.Shape(new JsonObjectFieldShape("other", "Other", "string", true))),
                    ShapedJsonObjectMakeNestedTests.List("orders", true, ShapedJsonObjectMakeNestedTests.Shape(new JsonObjectFieldShape("line", "Line", "string", true))))
            })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("o", new(new("make", "out"), new("output", "in"), "data"))
            .Add("l", new(new("input", "out"), new("list", "in"), "data"));
        if (wired) data = data.Add("a", new(new("addr", "out"), new("make", "address"), "data")).Add("b", new(new("list", "out"), new("make", "orders"), "data"));
        if (reader)
        {
            nodes = nodes.Add("read", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("address", "string") { Path = ["other"] } });
            data = data.Add("r", new(new("make", "out"), new("read", "in"), "data"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "adopt", "input", nodes, data)
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("x", new(new("input", "then"), new("output", "execute"), "execution"))
        };
    }

    private static string[] Codes(WorkflowDefinition definition) => [.. WorkflowValidator.Validate(definition).Select(issue => issue.Code)];

    [Fact]
    public void A_wired_nested_pin_adopts_the_source_shape_and_the_draft_becomes_valid()
    {
        var graph = Graph();
        Assert.Contains("object.shape.incompatible", Codes(graph));
        var adopted = GraphEditing.SetObjectMakeFieldShapeFromSource(graph, "make", "address");
        Assert.Equal(Source, adopted.Nodes["make"].ObjectMake!.Fields[0].Shape);
        Assert.DoesNotContain(WorkflowValidator.Validate(adopted), issue => issue.Path.EndsWith("inputs.address", StringComparison.Ordinal));
    }

    [Fact]
    public void A_wired_list_pin_adopts_the_item_shape_of_the_connected_get()
    {
        var adopted = GraphEditing.SetObjectMakeFieldShapeFromSource(Graph(), "make", "orders");
        Assert.Equal(Item, adopted.Nodes["make"].ObjectMake!.Fields[1].ElementShape);
        Assert.Empty(WorkflowValidator.Validate(GraphEditing.SetObjectMakeFieldShapeFromSource(adopted, "make", "address")));
    }

    [Fact]
    public void Adoption_is_refused_without_a_wire_for_a_scalar_field_with_an_unshaped_source_and_while_a_get_reads_the_field()
    {
        Assert.Contains("Connect", Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldShapeFromSource(Graph(wired: false), "make", "address")).Message);
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldShapeFromSource(Graph(), "make", "nope"));
        var unshaped = Graph();
        unshaped = unshaped with
        {
            Nodes = unshaped.Nodes.Remove("list").Remove("addr").SetItem("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json" }),
            Connections = unshaped.Connections.Remove("l").Remove("b").SetItem("a", new(new("input", "out"), new("make", "address"), "data"))
        };
        Assert.Contains("declares a shape", Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldShapeFromSource(unshaped, "make", "address")).Message);
        Assert.Contains("read", Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldShapeFromSource(Graph(reader: true), "make", "address")).Message);
        var scalar = Graph() with { };
        scalar = scalar with { Nodes = scalar.Nodes.SetItem("make", scalar.Nodes["make"] with { ObjectMake = ShapedJsonObjectMakeNestedTests.Shape(new JsonObjectFieldShape("address", "Address", "string", true)) }) };
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldShapeFromSource(scalar, "make", "address"));
    }
}
