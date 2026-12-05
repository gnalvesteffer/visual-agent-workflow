using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082, 2026-12-05 ruling "Nested and list-of-object make pins", gate (1): the edit helpers for nested and list fields of a make
/// (id-path overloads like the shaped Input's) and every guard that must hold while a wire is attached to the pin or a get reads the field,
/// directly or through a For Each over a list of objects. Rename and move stay allowed where a wire survives them.
/// </summary>
public sealed class ShapedJsonObjectMakeNestedEditingTests
{
    private static JsonObjectShape Outer(WorkflowDefinition graph) => graph.Nodes["make"].ObjectMake!;
    private static JsonObjectFieldShape Field(WorkflowDefinition graph, string id) => Outer(graph).Fields.Single(field => field.Id == id);
    private static string[] Codes(WorkflowDefinition definition) => [.. WorkflowValidator.Validate(definition).Select(issue => issue.Code)];
    private static WorkflowDefinition Wired() => ShapedJsonObjectMakeNestedTests.NestedGraph();

    /// <summary>The same graph with the title, customer and lines pins unwired (a draft state); nothing guards them.</summary>
    private static WorkflowDefinition Unwired() => Wired() with { Connections = Wired().Connections.RemoveRange(["c", "d", "f"]) };

    private static ArgumentException Refused(Action edit) => Assert.Throws<ArgumentException>(edit);

    // ---- creating nested and list fields ------------------------------------------------------------------------------

    [Fact]
    public void A_scalar_field_becomes_a_nested_object_or_a_list_of_objects_with_one_generated_field_and_the_matching_pin()
    {
        var graph = Unwired();
        var scalar = Field(graph, "title");
        var asObject = GraphEditing.SetObjectMakeFieldType(graph, "make", "title", "object");
        var nested = Field(asObject, "title");
        Assert.Equal("object", nested.Type);
        var generated = Assert.Single(nested.Shape!.Fields);
        Assert.StartsWith("field-", generated.Id, StringComparison.Ordinal);
        Assert.Contains(new WorkflowPort("title", "json"), WorkflowPorts.ExplicitDataInputs(asObject.Nodes["make"]).ToArray());
        var asList = GraphEditing.SetObjectMakeFieldToObjectList(graph, "make", "title");
        Assert.True(JsonObjectShapes.IsObjectListField(Field(asList, "title")));
        Assert.Single(Field(asList, "title").ElementShape!.Fields);
        Assert.Contains(new WorkflowPort("title", "array<json>"), WorkflowPorts.ExplicitDataInputs(asList.Nodes["make"]).ToArray());
        // Restating an object keeps its nested shape; the originals are untouched snapshots (undo and redo).
        Assert.Equal(Field(Unwired(), "customer").Shape, Field(GraphEditing.SetObjectMakeFieldType(graph, "make", "customer", "object"), "customer").Shape);
        Assert.Equal(scalar, Field(graph, "title"));
        // Back to a scalar drops the nested shape and the element shape.
        Assert.Null(Field(GraphEditing.SetObjectMakeFieldType(asObject, "make", "title", "string"), "title").Shape);
        Assert.Null(Field(GraphEditing.SetObjectMakeFieldType(asList, "make", "title", "string"), "title").ElementShape);
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldToObjectList(graph, "make", "nope"));
    }

    [Fact]
    public void Fields_inside_a_nested_object_or_an_element_shape_are_added_removed_retyped_and_edited_by_id_path_when_nothing_is_wired()
    {
        var graph = Unwired();
        var added = GraphEditing.AddObjectMakeField(graph, "make", ["customer"]);
        Assert.Equal(Field(graph, "customer").Shape!.Fields.Length + 1, Field(added, "customer").Shape!.Fields.Length);
        var addedItem = GraphEditing.AddObjectMakeField(graph, "make", ["lines"]);
        Assert.Equal(Field(graph, "lines").ElementShape!.Fields.Length + 1, Field(addedItem, "lines").ElementShape!.Fields.Length);
        var removed = GraphEditing.RemoveObjectMakeField(graph, "make", ["customer", "age"]);
        Assert.DoesNotContain(Field(removed, "customer").Shape!.Fields, field => field.Id == "age");
        var retyped = GraphEditing.SetObjectMakeFieldType(graph, "make", ["customer", "age"], "string");
        Assert.Equal("string", Field(retyped, "customer").Shape!.Fields.Single(field => field.Id == "age").Type);
        var required = GraphEditing.SetObjectMakeFieldRequired(graph, "make", ["lines", "note"], true);
        Assert.True(Field(required, "lines").ElementShape!.Fields.Single(field => field.Id == "note").Required);
        var renamed = GraphEditing.RenameObjectMakeField(graph, "make", ["customer", "name"], "Full name");
        Assert.Equal("Full name", Field(renamed, "customer").Shape!.Fields.Single(field => field.Id == "name").Name);
        var moved = GraphEditing.MoveObjectMakeField(graph, "make", ["customer", "age"], -1);
        Assert.Equal(["age", "name", "tags"], Field(moved, "customer").Shape!.Fields.Select(field => field.Id).ToArray());
        // Id paths must resolve, and a nested object may not lose its last field.
        Refused(() => GraphEditing.RemoveObjectMakeField(graph, "make", ["customer", "nope"]));
        Refused(() => GraphEditing.RemoveObjectMakeField(graph, "make", ["title", "x"]));
        var single = GraphEditing.RemoveObjectMakeField(GraphEditing.RemoveObjectMakeField(graph, "make", ["customer", "age"]), "make", ["customer", "tags"]);
        Assert.Contains("needs at least one field", Refused(() => GraphEditing.RemoveObjectMakeField(single, "make", ["customer", "name"])).Message, StringComparison.Ordinal);
        // Depth is unchanged: no object or list inside a nested object, no object inside an element shape.
        Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", ["customer", "age"], "object"));
        Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", ["lines", "note"], "object"));
        Assert.Contains("nests deeper", Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", ["customer", "age"], "object")).Message, StringComparison.Ordinal);
    }

    // ---- wire guards -------------------------------------------------------------------------------------------------------

    [Fact]
    public void Retype_and_remove_of_a_wired_nested_or_list_pin_are_refused_and_restating_is_not_a_retype()
    {
        var graph = Wired();
        foreach (var id in new[] { "customer", "lines" })
        {
            Assert.Contains("removed while a wire is connected to its pin", Refused(() => GraphEditing.RemoveObjectMakeField(graph, "make", id)).Message, StringComparison.Ordinal);
            Assert.Contains("retyped while a wire is connected to its pin", Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", id, "string")).Message, StringComparison.Ordinal);
        }
        Refused(() => GraphEditing.SetObjectMakeFieldToObjectList(graph, "make", "customer"));
        Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", "lines", "object"));
        Assert.Equal(Outer(graph), Outer(GraphEditing.SetObjectMakeFieldType(graph, "make", "customer", "object")));
        Assert.Equal(Outer(graph), Outer(GraphEditing.SetObjectMakeFieldToObjectList(graph, "make", "lines")));
    }

    [Fact]
    public void An_inner_change_that_the_wire_depends_on_is_refused_while_the_pin_is_wired()
    {
        var graph = Wired();
        // Nested object: the source shape must equal the field shape in ids, types, element types and requiredness.
        Assert.Contains("while a wire is connected to its pin", Refused(() => GraphEditing.AddObjectMakeField(graph, "make", ["customer"])).Message, StringComparison.Ordinal);
        Refused(() => GraphEditing.RemoveObjectMakeField(graph, "make", ["customer", "age"]));
        Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", ["customer", "age"], "string"));
        Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", ["customer", "tags"], "array", "integer"));
        Refused(() => GraphEditing.SetObjectMakeFieldRequired(graph, "make", ["customer", "age"], true));
        // List: the item shape of the wired get is a copy and must equal the element shape, so every inner edit is refused.
        Refused(() => GraphEditing.AddObjectMakeField(graph, "make", ["lines"]));
        Refused(() => GraphEditing.RemoveObjectMakeField(graph, "make", ["lines", "note"]));
        Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", ["lines", "qty"], "string"));
        Refused(() => GraphEditing.SetObjectMakeFieldRequired(graph, "make", ["lines", "note"], true));
        Refused(() => GraphEditing.RenameObjectMakeField(graph, "make", ["lines", "sku"], "SKU"));
        Refused(() => GraphEditing.MoveObjectMakeField(graph, "make", ["lines", "sku"], 1));
    }

    [Fact]
    public void Rename_and_move_inside_a_wired_nested_object_and_top_level_edits_never_break_the_wires()
    {
        var graph = Wired();
        var renamed = GraphEditing.RenameObjectMakeField(graph, "make", ["customer", "name"], "Full name");
        var moved = GraphEditing.MoveObjectMakeField(renamed, "make", ["customer", "age"], -1);
        Assert.Empty(WorkflowValidator.Validate(moved));
        Assert.Equal(graph.Connections, moved.Connections);
        // Top-level display name, order and requiredness of the wired pins: the wire survives (as for a shaped Input).
        var top = GraphEditing.MoveObjectMakeField(GraphEditing.RenameObjectMakeField(GraphEditing.SetObjectMakeFieldRequired(graph, "make", "customer", false), "make", "lines", "Order lines"), "make", "customer", 1);
        Assert.Empty(WorkflowValidator.Validate(top));
        Assert.Equal(graph.Connections, top.Connections);
        // A new top-level field adds a pin and the existing wires stay.
        var added = GraphEditing.AddObjectMakeField(graph, "make");
        Assert.Equal(Outer(graph).Fields.Length + 1, Outer(added).Fields.Length);
        Assert.Equal(graph.Connections, added.Connections);
    }

    // ---- readers: gets over the make output -------------------------------------------------------------------------------

    /// <summary>The nested graph without the customer wire, with a get that reads customer.name from the make output.</summary>
    private static WorkflowDefinition ReadingNested()
    {
        var graph = Unwired();
        return graph with
        {
            Nodes = graph.Nodes.Add("read", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("customer", "string") { Path = ["name"] } }),
            Connections = graph.Connections.Add("r1", new(new("make", "out"), new("read", "in"), "data"))
        };
    }

    [Fact]
    public void A_get_that_reads_a_nested_field_of_the_make_output_guards_retype_and_remove_of_it_and_of_its_object()
    {
        var graph = ReadingNested();
        Assert.Contains("read", Refused(() => GraphEditing.RemoveObjectMakeField(graph, "make", ["customer", "name"])).Message, StringComparison.Ordinal);
        Assert.Contains("retyped", Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", ["customer", "name"], "integer")).Message, StringComparison.Ordinal);
        Refused(() => GraphEditing.RemoveObjectMakeField(graph, "make", "customer"));
        Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", "customer", "string"));
        // Another field of the same object is free to change.
        Assert.DoesNotContain(Field(GraphEditing.RemoveObjectMakeField(graph, "make", ["customer", "age"]), "customer").Shape!.Fields, field => field.Id == "age");
    }

    /// <summary>
    /// make(title, items:list) → get(items, itemShape) → For Each → get(sku) in the body: the typed read of the item is a derived reader of the make
    /// list field, reached only through the get and the For Each. The make pins are unwired (draft state), so only readers can refuse an edit.
    /// </summary>
    private static WorkflowDefinition DerivedReader()
    {
        var made = ShapedJsonObjectMakeNestedTests.Shape(
            ShapedJsonObjectMakeTests.Scalar("title", "string"), ShapedJsonObjectMakeNestedTests.List("items", true, ShapedJsonObjectMakeNestedTests.Line));
        var list = ShapedJsonArrayOfObjectsTests.ListGraph(shape: ShapedJsonArrayOfObjectsTests.Lines, listGet: new("items", "array<json>") { ItemShape = ShapedJsonObjectMakeNestedTests.Line },
            itemGet: new("sku", "string"));
        return list with
        {
            Nodes = list.Nodes.Add("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = made }),
            Connections = list.Connections.SetItem("a", new(new("make", "out"), new("list", "in"), "data"))
        };
    }

    [Fact]
    public void A_typed_read_of_an_item_through_a_for_each_is_a_derived_reader_that_guards_the_list_field_and_its_element_fields()
    {
        var graph = DerivedReader();
        Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(graph));
        var removed = Refused(() => GraphEditing.RemoveObjectMakeField(graph, "make", ["items", "sku"])).Message;
        Assert.Contains("pick (items.[].sku through For Each)", removed, StringComparison.Ordinal);
        Assert.Contains("pick (items.[].sku through For Each)", Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", ["items", "sku"], "integer")).Message, StringComparison.Ordinal);
        // The list get carries a copy of the element shape, so even a rename or a requiredness change inside it is refused.
        Assert.Contains("reads the items of 'items'", Refused(() => GraphEditing.RenameObjectMakeField(graph, "make", ["items", "qty"], "Quantity")).Message, StringComparison.Ordinal);
        Refused(() => GraphEditing.SetObjectMakeFieldRequired(graph, "make", ["items", "note"], true));
        Refused(() => GraphEditing.AddObjectMakeField(graph, "make", ["items"]));
        Refused(() => GraphEditing.MoveObjectMakeField(graph, "make", ["items", "qty"], -1));
        // The list field itself cannot be removed or retyped while a get reads it.
        Refused(() => GraphEditing.RemoveObjectMakeField(graph, "make", "items"));
        Refused(() => GraphEditing.SetObjectMakeFieldType(graph, "make", "items", "string"));
        // The unrelated top-level field is free.
        Assert.DoesNotContain(Outer(GraphEditing.RemoveObjectMakeField(graph, "make", "title")).Fields, field => field.Id == "title");
    }
}
