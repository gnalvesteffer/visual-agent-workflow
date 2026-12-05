using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>Studio authoring of a Make object inside a function body (Decision 0082, 2026-12-05): the pure Core helpers and their guards.</summary>
public sealed class FunctionBodyObjectMakeEditingTests
{
    private static ImmutableArray<ValidationIssue> Validate(GraphFunctionDefinition function) =>
        GraphFunctionJson.Validate(function, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true);

    private static GraphFunctionDefinition Person() => FunctionBodyObjectMakeTests.MakePerson();

    private static GraphFunctionDefinition WithGet(GraphFunctionDefinition function, string fieldId, string type) => function with
    {
        Nodes = function.Nodes.Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new(fieldId, type) }),
        Connections = function.Connections.Add("w-get", new(new("make", "out"), new("get", "in"), "data"))
    };

    private static ArgumentException Refused(Action edit) => Assert.Throws<ArgumentException>(edit);

    [Fact]
    public void Adding_a_make_creates_one_unconnected_required_string_field_that_is_only_a_missing_pin_draft()
    {
        var empty = Person() with { Nodes = Person().Nodes.Remove("make"), Connections = Person().Connections.RemoveRange(["w-name", "w-qty", "w-tags", "w-out"]) };
        var added = GraphFunctionObjectMakeEditing.AddObjectMake(empty);
        var node = added.Function.Nodes[added.NodeId];
        Assert.Equal(NodeTypes.ObjectMake, node.Type);
        var field = Assert.Single(node.ObjectMake!.Fields);
        Assert.Equal(("string", true), (field.Type, field.Required));
        Assert.Contains(Validate(added.Function), issue => issue.Code == "object.make.pin.missing" && issue.Path.EndsWith($"{added.NodeId}.inputs.{field.Id}", StringComparison.Ordinal));
        Assert.DoesNotContain(Validate(added.Function), issue => issue.Code == JsonObjectShapes.MakeFunctionCode);
    }

    [Fact]
    public void A_nested_or_list_shape_is_refused_in_a_body_with_the_named_code()
    {
        var nested = ShapedJsonObjectMakeNestedTests.Shape(ShapedJsonObjectMakeNestedTests.Nested("addr", true, ShapedJsonObjectMakeNestedTests.Customer));
        Assert.Contains(JsonObjectShapes.MakeFunctionCode, Refused(() => GraphFunctionObjectMakeEditing.AddObjectMake(Person(), nested)).Message, StringComparison.Ordinal);
        var added = GraphFunctionObjectMakeEditing.AddObjectMake(Person());
        var field = added.Function.Nodes[added.NodeId].ObjectMake!.Fields[0].Id;
        Assert.Contains(JsonObjectShapes.MakeFunctionCode, Refused(() => GraphFunctionObjectMakeEditing.SetFieldType(added.Function, added.NodeId, field, "object")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Fields_are_added_renamed_moved_retyped_and_toggled_by_generated_id_while_the_pin_is_unwired()
    {
        var added = GraphFunctionObjectMakeEditing.AddObjectMake(Person());
        var id = added.NodeId;
        var function = GraphFunctionObjectMakeEditing.AddField(added.Function, id);
        var (first, second) = (function.Nodes[id].ObjectMake!.Fields[0].Id, function.Nodes[id].ObjectMake!.Fields[1].Id);
        function = GraphFunctionObjectMakeEditing.RenameField(function, id, second, "Tags");
        function = GraphFunctionObjectMakeEditing.SetFieldType(function, id, second, "array", "integer");
        function = GraphFunctionObjectMakeEditing.SetFieldRequired(function, id, second, false);
        function = GraphFunctionObjectMakeEditing.MoveField(function, id, second, -1);
        var fields = function.Nodes[id].ObjectMake!.Fields;
        Assert.Equal([second, first], fields.Select(field => field.Id));
        Assert.Equal(("Tags", "array", "integer", false), (fields[0].Name, fields[0].Type, fields[0].Element, fields[0].Required));
        function = GraphFunctionObjectMakeEditing.RemoveField(function, id, second);
        Assert.Equal([first], function.Nodes[id].ObjectMake!.Fields.Select(field => field.Id));
        Assert.Contains("remove the node", Refused(() => GraphFunctionObjectMakeEditing.RemoveField(function, id, first)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Retype_and_remove_are_refused_while_the_pin_is_wired_but_required_rename_and_move_are_not()
    {
        var function = Person();
        Assert.Contains("Field 'Display qty' cannot be retyped while a wire is connected", Refused(() => GraphFunctionObjectMakeEditing.SetFieldType(function, "make", "qty", "string")).Message, StringComparison.Ordinal);
        Assert.Contains("wire is connected", Refused(() => GraphFunctionObjectMakeEditing.RemoveField(function, "make", "name")).Message, StringComparison.Ordinal);
        // The same type is not a retype; required, rename and move never invalidate a wire.
        function = GraphFunctionObjectMakeEditing.SetFieldType(function, "make", "qty", "integer");
        function = GraphFunctionObjectMakeEditing.SetFieldRequired(function, "make", "name", false);
        function = GraphFunctionObjectMakeEditing.RenameField(function, "make", "name", "Full name");
        function = GraphFunctionObjectMakeEditing.MoveField(function, "make", "name", 1);
        Assert.Equal(["qty", "name", "note", "tags"], function.Nodes["make"].ObjectMake!.Fields.Select(field => field.Id));
    }

    [Fact]
    public void Retype_and_remove_are_refused_while_a_body_get_reads_the_field_even_with_the_pin_unwired()
    {
        var function = WithGet(Person(), "note", "string"); // the note pin has no wire, only a reader
        var reader = Refused(() => GraphFunctionObjectMakeEditing.SetFieldType(function, "make", "note", "integer"));
        Assert.Contains("get", reader.Message, StringComparison.Ordinal);
        Assert.Contains("reads", reader.Message, StringComparison.Ordinal);
        Assert.Contains("reads", Refused(() => GraphFunctionObjectMakeEditing.RemoveField(function, "make", "note")).Message, StringComparison.Ordinal);
        // A field nothing reads and nothing wires stays editable.
        Assert.DoesNotContain("tags", GraphFunctionObjectMakeEditing.RemoveField(WithGet(Person() with { Connections = Person().Connections.Remove("w-tags") }, "note", "string"), "make", "tags").Nodes["make"].ObjectMake!.Fields.Select(field => field.Id));
    }

    [Fact]
    public void The_shaped_output_follows_the_make_through_the_connected_shape_and_a_stale_pair_is_refused_until_it_is_copied_again()
    {
        var function = Person();
        Assert.Equal(FunctionBodyObjectMakeTests.Person.Fields.Select(field => field.Id), GraphFunctionShapeEditing.ConnectedShape(function, "person")!.Fields.Select(field => field.Id));
        // Make the optional note field required: the output still declares it optional, and an optional-to-required mismatch is reported.
        var edited = GraphFunctionObjectMakeEditing.SetFieldRequired(function, "make", "note", true);
        Assert.Contains(Validate(edited), issue => issue.Code is "object.shape.incompatible" or "object.make.pin.missing");
        var rewired = edited with { Connections = edited.Connections.Add("w-note", new(new("in-name", "out"), new("make", "note"), "data")) };
        var copied = GraphFunctionShapeEditing.SetOutputShapeFromSource(rewired, "person");
        Assert.True(copied.Outputs["person"].Shape!.Fields.Single(field => field.Id == "note").Required);
        Assert.DoesNotContain(Validate(copied), issue => issue.Code == "object.shape.incompatible");
    }

    [Fact]
    public void A_missing_or_wrong_node_is_refused()
    {
        Assert.Throws<ArgumentException>(() => GraphFunctionObjectMakeEditing.AddField(Person(), "in-name"));
        Assert.Throws<ArgumentException>(() => GraphFunctionObjectMakeEditing.AddField(Person(), "absent"));
        Assert.Throws<ArgumentException>(() => GraphFunctionObjectMakeEditing.RenameField(Person(), "make", "absent", "x"));
    }
}

/// <summary>The Studio function editor wires its body through <see cref="GraphEditing.ConnectPins"/> on a pure-function draft; a make's pins must be connectable there.</summary>
public sealed class FunctionBodyObjectMakeDraftWiringTests
{
    [Fact]
    public void A_function_draft_connects_scalar_inputs_to_make_pins_and_the_make_to_a_json_output()
    {
        var function = FunctionBodyObjectMakeTests.MakePerson();
        // The editor stamps each boundary with its port type, as ProjectGraphFunctionEditor.AddPort does.
        var nodes = function.Nodes.SetItem("in-name", function.Nodes["in-name"] with { OutputDataType = "string" })
            .SetItem("in-qty", function.Nodes["in-qty"] with { OutputDataType = "integer" })
            .SetItem("output", function.Nodes["output"] with { InputDataType = WorkflowDataTypes.Json });
        var draft = new WorkflowDefinition(WorkflowSchemaVersions.PureGraphFunctions, "function-editor", "make", nodes, function.Connections.Clear());
        draft = GraphEditing.ConnectPins(draft, "in-name", "out", "make", "name");
        draft = GraphEditing.ConnectPins(draft, "in-qty", "out", "make", "qty");
        draft = GraphEditing.ConnectPins(draft, "make", "out", "output", "in");
        Assert.Equal(3, draft.Connections.Count);
        Assert.Throws<ArgumentException>(() => GraphEditing.ConnectPins(draft, "in-qty", "out", "make", "name"));
    }
}
