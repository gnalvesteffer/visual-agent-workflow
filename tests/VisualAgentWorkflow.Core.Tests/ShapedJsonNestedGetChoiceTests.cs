using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>Decision 0082, nested object fields, increment 4 (Studio): what a Get object field node can offer an author to select.</summary>
public sealed class ShapedJsonNestedGetChoiceTests
{
    private static WorkflowDefinition Graph() => ShapedJsonNestedFieldTests.GetGraph(ShapedJsonNestedFieldTests.Order, "note", null, "string");

    [Fact]
    public void Direct_field_choices_exclude_object_fields_because_a_get_cannot_select_them()
    {
        var choices = GraphEditing.ObjectGetFieldChoices(Graph(), "get");
        Assert.Equal(["note"], choices.Select(field => field.Id));
        Assert.DoesNotContain(choices, field => field.Type == "object");
    }

    [Fact]
    public void Leaf_choices_list_scalar_and_list_leaves_by_id_path_with_readable_labels_in_declaration_order()
    {
        var choices = GraphEditing.ObjectGetLeafChoices(Graph(), "get");
        Assert.Equal(
            ["customer.name", "customer.tier", "customer.tags", "shipTo.city", "shipTo.zip", "note"],
            choices.Select(choice => string.Join('.', choice.Path)));
        Assert.Equal(
            ["Display customer › Display name", "Display customer › Display tier", "Display customer › Display tags", "Display shipTo › Display city", "Display shipTo › Display zip", "Display note"],
            choices.Select(choice => choice.Label));
    }

    [Fact]
    public void Leaf_choices_are_empty_without_a_shaped_source()
    {
        Assert.Empty(GraphEditing.ObjectGetLeafChoices(ShapedJsonNestedFieldTests.GetGraph(null, "x", null, "string"), "get"));
    }

    [Fact]
    public void Every_leaf_choice_can_be_selected_and_derives_its_wire_type()
    {
        var graph = Graph();
        foreach (var choice in GraphEditing.ObjectGetLeafChoices(graph, "get"))
        {
            var selected = GraphEditing.SetObjectGetPath(graph, "get", choice.Path);
            Assert.Equal(JsonObjectShapes.WireType(choice.Field), selected.Nodes["get"].ObjectGet!.DataType);
        }
    }
}

/// <summary>The caps a nested editor can hit surface as refusals naming the limit (Studio shows them without the argument-name suffix).</summary>
public sealed class ShapedJsonNestedCapRefusalTests
{
    private static WorkflowDefinition WithShape(JsonObjectShape shape) =>
        ShapedJsonNestedFieldTests.GetGraph(shape, "note", null, "string");

    [Fact]
    public void Adding_the_sixty_fifth_leaf_is_refused_with_a_readable_message()
    {
        // Two objects of 32 leaves hold 64 leaves; a top-level scalar would be the 65th.
        JsonObjectFieldShape Group(string id) => new(id, id, "object", true)
        {
            Shape = new([.. Enumerable.Range(0, 32).Select(index => new JsonObjectFieldShape($"f{index}", $"F{index}", "string", true))])
        };
        var graph = WithShape(new([Group("one"), Group("two")]));
        var refused = Assert.Throws<ArgumentException>(() => GraphEditing.AddInputShapeField(graph, "input"));
        Assert.Contains("64", refused.Message);
        var level = Assert.Throws<ArgumentException>(() => GraphEditing.AddInputShapeField(graph, "input", ["one"]));
        Assert.Contains("32", level.Message);
    }
}
