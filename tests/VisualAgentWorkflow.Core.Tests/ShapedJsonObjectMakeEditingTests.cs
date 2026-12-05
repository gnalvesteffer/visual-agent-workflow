using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082, 2026-12-03 ruling "Typed core.object.make reopened", gate (4): the edit helpers a host needs (add a make, add, remove, retype,
/// require, rename and move a field), the guards (retype and remove are refused while a wire is attached to the pin or a get reads the field),
/// immutable snapshots for undo and redo, and the dynamic-pin refusals of clipboard, extraction and insert-on-wire.
/// </summary>
public sealed class ShapedJsonObjectMakeEditingTests
{
    private static WorkflowDefinition Graph(IEnumerable<string>? skip = null) => ShapedJsonObjectMakeTests.MakeGraph(skip: skip);
    private static string[] Codes(WorkflowDefinition definition) => [.. WorkflowValidator.Validate(definition).Select(issue => issue.Code)];
    private static JsonObjectShape MakeShape(WorkflowDefinition definition) => definition.Nodes["make"].ObjectMake!;

    // ---- creating a make --------------------------------------------------------------------------------------------

    [Fact]
    public void Adding_a_make_creates_an_unconnected_node_with_one_generated_required_string_field_that_is_a_draft_state()
    {
        var empty = Graph();
        var added = GraphEditing.AddObjectMake(empty);
        var node = added.Definition.Nodes[added.NodeId];
        Assert.StartsWith("object-make-", added.NodeId, StringComparison.Ordinal);
        Assert.Equal(NodeTypes.ObjectMake, node.Type);
        var field = Assert.Single(node.ObjectMake!.Fields);
        Assert.Equal(("string", true), (field.Type, field.Required));
        Assert.StartsWith("field-", field.Id, StringComparison.Ordinal);
        // The new make is unwired, so its required pin is the draftable, unpublishable state.
        Assert.Contains("object.make.pin.missing", Codes(added.Definition));
        Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(added.Definition));
        // The original is untouched.
        Assert.False(empty.Nodes.ContainsKey(added.NodeId));
    }

    [Fact]
    public void Adding_a_make_with_a_given_shape_validates_it_and_refuses_what_a_make_cannot_assemble_and_other_schemas()
    {
        var shape = ShapedJsonObjectMakeTests.Shape(ShapedJsonObjectMakeTests.Scalar("a", "integer", false));
        var added = GraphEditing.AddObjectMake(Graph(), shape);
        Assert.Equal(shape, added.Definition.Nodes[added.NodeId].ObjectMake);
        Assert.Empty(WorkflowValidator.Validate(added.Definition).Where(issue => issue.Code != "object.make.pin.missing"));
        // A nested object field is a make field now; one nested too deep is still refused.
        var nested = ShapedJsonObjectMakeTests.Shape(new JsonObjectFieldShape("o", "O", "object", true) { Shape = shape });
        var madeNested = GraphEditing.AddObjectMake(Graph(), nested);
        Assert.Equal(nested, madeNested.Definition.Nodes[madeNested.NodeId].ObjectMake);
        var tooDeep = ShapedJsonObjectMakeTests.Shape(new JsonObjectFieldShape("o", "O", "object", true) { Shape = nested });
        Assert.Contains("nests deeper", Assert.Throws<ArgumentException>(() => GraphEditing.AddObjectMake(Graph(), tooDeep)).Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => GraphEditing.AddObjectMake(Graph(), new JsonObjectShape([])));
        Assert.Throws<ArgumentException>(() => GraphEditing.AddObjectMake(Graph() with { SchemaVersion = "1.56" }));
    }

    [Fact]
    public void Adding_a_field_appends_a_generated_required_string_pin_up_to_the_field_limit()
    {
        var added = GraphEditing.AddObjectMakeField(Graph(), "make");
        var field = MakeShape(added).Fields[^1];
        Assert.Equal(5, MakeShape(added).Fields.Length);
        Assert.Equal(("string", true), (field.Type, field.Required));
        Assert.Contains(new WorkflowPort(field.Id, "string"), WorkflowPorts.ExplicitDataInputs(added.Nodes["make"]).ToArray());
        Assert.Contains("object.make.pin.missing", Codes(added));
        var full = GraphEditing.AddObjectMake(Graph(), new JsonObjectShape([.. Enumerable.Range(0, 32).Select(index => ShapedJsonObjectMakeTests.Scalar($"f{index:00}", "string", false))]));
        Assert.Throws<ArgumentException>(() => GraphEditing.AddObjectMakeField(full.Definition, full.NodeId));
    }

    [Fact]
    public void Every_helper_refuses_a_node_that_is_not_a_make_an_unknown_field_and_a_non_unified_workflow()
    {
        var graph = Graph();
        Assert.Throws<ArgumentException>(() => GraphEditing.AddObjectMakeField(graph, "output"));
        Assert.Throws<ArgumentException>(() => GraphEditing.AddObjectMakeField(graph, "missing"));
        Assert.Throws<ArgumentException>(() => GraphEditing.RemoveObjectMakeField(graph, "make", "nope"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldType(graph, "make", "nope", "string"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldRequired(graph, "make", "nope", true));
        Assert.Throws<ArgumentException>(() => GraphEditing.RenameObjectMakeField(graph, "make", "nope", "x"));
        Assert.Throws<ArgumentException>(() => GraphEditing.MoveObjectMakeField(graph, "make", "nope", 1));
        Assert.Throws<ArgumentException>(() => GraphEditing.AddObjectMakeField(graph with { SchemaVersion = "1.56" }, "make"));
    }

    // ---- remove --------------------------------------------------------------------------------------------------------

    [Fact]
    public void Removing_an_unwired_field_removes_its_pin_and_removing_a_wired_one_is_refused_until_the_wire_is_gone()
    {
        var graph = Graph(skip: ["note"]);
        var removed = GraphEditing.RemoveObjectMakeField(graph, "make", "note");
        Assert.DoesNotContain(MakeShape(removed).Fields, field => field.Id == "note");
        Assert.DoesNotContain(WorkflowPorts.ExplicitDataInputs(removed.Nodes["make"]), port => port.Id == "note");
        Assert.Empty(WorkflowValidator.Validate(removed));

        var wired = Assert.Throws<ArgumentException>(() => GraphEditing.RemoveObjectMakeField(Graph(), "make", "qty"));
        Assert.Contains("'qty'", wired.Message, StringComparison.Ordinal);
        Assert.Contains("wire is connected to its pin", wired.Message, StringComparison.Ordinal);
        Assert.Contains("disconnect", wired.Message, StringComparison.Ordinal);
        // Disconnecting the pin first makes the same removal legal.
        var disconnected = Graph() with { Connections = Graph().Connections.Remove("w-qty") };
        Assert.DoesNotContain(MakeShape(GraphEditing.RemoveObjectMakeField(disconnected, "make", "qty")).Fields, field => field.Id == "qty");
    }

    [Fact]
    public void Removing_the_last_field_leaves_the_node_unconfigured_as_a_draft_state()
    {
        var one = GraphEditing.AddObjectMake(Graph());
        var fieldId = one.Definition.Nodes[one.NodeId].ObjectMake!.Fields[0].Id;
        var cleared = GraphEditing.RemoveObjectMakeField(one.Definition, one.NodeId, fieldId);
        Assert.Null(cleared.Nodes[one.NodeId].ObjectMake);
        Assert.Contains("object.make.configuration", Codes(cleared));
    }

    [Fact]
    public void A_field_read_by_a_get_over_the_make_output_cannot_be_removed_or_retyped_even_when_the_pin_is_unwired()
    {
        var graph = ShapedJsonObjectMakeTests.GetOverMake("note", "string", skip: ["note", "tags"]);
        Assert.DoesNotContain(graph.Connections.Values, edge => edge.Target is { NodeId: "make", PortId: "note" });
        var remove = Assert.Throws<ArgumentException>(() => GraphEditing.RemoveObjectMakeField(graph, "make", "note"));
        Assert.Contains("get", remove.Message, StringComparison.Ordinal);
        Assert.Contains("reads it", remove.Message, StringComparison.Ordinal);
        var retype = Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldType(graph, "make", "note", "integer"));
        Assert.Contains("retyped", retype.Message, StringComparison.Ordinal);
        // An unread field is unaffected, and so is a no-op retype of the read one.
        Assert.NotNull(GraphEditing.RemoveObjectMakeField(graph, "make", "tags"));
        Assert.NotNull(GraphEditing.SetObjectMakeFieldType(graph, "make", "note", "string"));
    }

    // ---- retype --------------------------------------------------------------------------------------------------------

    [Fact]
    public void Retyping_an_unwired_field_changes_the_pin_type_and_a_wired_pin_refuses_a_type_or_element_change()
    {
        var graph = Graph(skip: ["note", "tags"]);
        var retyped = GraphEditing.SetObjectMakeFieldType(graph, "make", "note", "integer");
        Assert.Contains(new WorkflowPort("note", "integer"), WorkflowPorts.ExplicitDataInputs(retyped.Nodes["make"]).ToArray());
        var array = GraphEditing.SetObjectMakeFieldType(graph, "make", "tags", "array", "integer");
        Assert.Contains(new WorkflowPort("tags", "array<integer>"), WorkflowPorts.ExplicitDataInputs(array.Nodes["make"]).ToArray());
        Assert.Equal("integer", MakeShape(array).Fields.Single(field => field.Id == "tags").Element);
        var scalar = GraphEditing.SetObjectMakeFieldType(array, "make", "tags", "string");
        Assert.Null(MakeShape(scalar).Fields.Single(field => field.Id == "tags").Element);

        var wired = Graph();
        var error = Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldType(wired, "make", "qty", "string"));
        Assert.Contains("'qty'", error.Message, StringComparison.Ordinal);
        Assert.Contains("retyped while a wire is connected to its pin", error.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldType(wired, "make", "tags", "array", "integer"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldType(wired, "make", "tags", "string"));
        // Restating the same type of a wired field is not a retype.
        Assert.Equal(MakeShape(wired), MakeShape(GraphEditing.SetObjectMakeFieldType(wired, "make", "qty", "integer")));
        Assert.Equal(MakeShape(wired), MakeShape(GraphEditing.SetObjectMakeFieldType(wired, "make", "tags", "array", "string")));
    }

    [Fact]
    public void A_make_field_is_never_an_unknown_type_or_an_array_without_an_element()
    {
        var graph = Graph(skip: ["note"]);
        // An object is a make field type now (it gets a nested shape with one generated field); lists of objects have their own helper.
        Assert.Equal("object", GraphEditing.SetObjectMakeFieldType(graph, "make", "note", "object").Nodes["make"].ObjectMake!.Fields.Single(field => field.Id == "note").Type);
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldType(graph, "make", "note", "array"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldType(graph, "make", "note", "array", "json"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldType(graph, "make", "note", "string", "string"));
        Assert.Throws<ArgumentException>(() => GraphEditing.SetObjectMakeFieldType(graph, "make", "note", "json"));
    }

    // ---- required, rename, move ----------------------------------------------------------------------------------------

    [Fact]
    public void The_required_flag_toggles_while_the_pin_is_wired_and_an_unwired_required_pin_is_the_draftable_issue()
    {
        var graph = Graph();
        var optional = GraphEditing.SetObjectMakeFieldRequired(graph, "make", "qty", false);
        Assert.False(MakeShape(optional).Fields.Single(field => field.Id == "qty").Required);
        Assert.Contains(graph.Connections.Values, edge => edge.Target is { NodeId: "make", PortId: "qty" });
        Assert.Empty(WorkflowValidator.Validate(optional));
        // Optional to required on an unwired pin is allowed and reported as the named draft state.
        var required = GraphEditing.SetObjectMakeFieldRequired(Graph(skip: ["note"]), "make", "note", true);
        Assert.Equal(["object.make.pin.missing"], Codes(required));
        Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(required));
    }

    [Fact]
    public void Renaming_changes_the_pin_label_only_and_moving_keeps_every_wire()
    {
        var graph = Graph();
        var renamed = GraphEditing.RenameObjectMakeField(graph, "make", "qty", "  Quantity  ");
        Assert.Equal("Quantity", MakeShape(renamed).Fields.Single(field => field.Id == "qty").Name);
        Assert.Equal("Quantity", WorkflowPorts.Explicit(renamed.Nodes["make"]).Single(port => port.Id == "qty").DisplayName);
        Assert.Equal(graph.Connections, renamed.Connections);
        Assert.Empty(WorkflowValidator.Validate(renamed));
        Assert.Throws<ArgumentException>(() => GraphEditing.RenameObjectMakeField(graph, "make", "qty", "   "));

        var moved = GraphEditing.MoveObjectMakeField(graph, "make", "qty", -1);
        Assert.Equal(["qty", "name", "note", "tags"], MakeShape(moved).Fields.Select(field => field.Id).ToArray());
        Assert.Equal(graph.Connections, moved.Connections);
        Assert.Empty(WorkflowValidator.Validate(moved));
        Assert.Throws<ArgumentException>(() => GraphEditing.MoveObjectMakeField(graph, "make", "name", -1));
        // The canonical value does not depend on declaration order, so the hash of the value shape equality is the only thing that moves.
        Assert.NotEqual(WorkflowJson.ComputeHash(graph), WorkflowJson.ComputeHash(moved));
    }

    // ---- undo and redo --------------------------------------------------------------------------------------------------

    [Fact]
    public void Every_edit_returns_a_new_snapshot_so_undo_and_redo_restore_exact_earlier_definitions()
    {
        var s0 = Graph(skip: ["note", "tags"]);
        var text0 = WorkflowJson.Serialize(s0);
        var s1 = GraphEditing.AddObjectMakeField(s0, "make");
        var s2 = GraphEditing.SetObjectMakeFieldType(s1, "make", MakeShape(s1).Fields[^1].Id, "array", "number");
        var s3 = GraphEditing.RemoveObjectMakeField(s2, "make", "note");
        var states = new[] { s0, s1, s2, s3 };
        var texts = states.Select(state => WorkflowJson.SerializeDraft(state)).ToArray();
        Assert.Equal(4, texts.Distinct(StringComparer.Ordinal).Count());
        // Undo is returning to an earlier reference; nothing later changed it.
        Assert.Equal(text0, WorkflowJson.Serialize(s0));
        Assert.Equal(texts[1], WorkflowJson.SerializeDraft(s1));
        Assert.Equal(texts[2], WorkflowJson.SerializeDraft(s2));
        // Redo from the undone snapshot applies the same edit to the same starting point and reaches an equivalent shape.
        var redone = GraphEditing.RemoveObjectMakeField(s2, "make", "note");
        Assert.Equal(MakeShape(s3), MakeShape(redone));
        Assert.Equal(WorkflowJson.SerializeDraft(s3), WorkflowJson.SerializeDraft(redone));
        // Each intermediate state survives a draft round trip with equal shapes.
        foreach (var state in states)
            Assert.Equal(MakeShape(state), WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(state)).Nodes["make"].ObjectMake);
    }

    // ---- wiring and shape-source helpers --------------------------------------------------------------------------------

    [Fact]
    public void Connecting_pins_reaches_a_publishable_make_and_a_mistyped_connection_is_refused()
    {
        var added = GraphEditing.AddObjectMake(Graph(skip: ["name", "qty", "note", "tags"]) with
        {
            Nodes = Graph(skip: ["name", "qty", "note", "tags"]).Nodes.Remove("make"),
            Connections = Graph(skip: ["name", "qty", "note", "tags"]).Connections.Remove("out")
        });
        var fieldId = added.Definition.Nodes[added.NodeId].ObjectMake!.Fields[0].Id;
        var with = GraphEditing.AddUnconnectedNode(added.Definition, new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("v") });
        var constantId = with.Nodes.Keys.Except(added.Definition.Nodes.Keys, StringComparer.Ordinal).Single();
        var wired = GraphEditing.ConnectPins(with, constantId, "out", added.NodeId, fieldId);
        var finished = GraphEditing.ConnectPins(wired, added.NodeId, "out", "output", "in");
        Assert.Empty(WorkflowValidator.Validate(finished));
        // An integer source cannot feed the string pin.
        var integer = GraphEditing.AddUnconnectedNode(added.Definition, new(NodeTypes.IntegerConstant, "1.0.0") { IntegerConstant = new(1) });
        var integerId = integer.Nodes.Keys.Except(added.Definition.Nodes.Keys, StringComparer.Ordinal).Single();
        Assert.Throws<ArgumentException>(() => GraphEditing.ConnectPins(integer, integerId, "out", added.NodeId, fieldId));
    }

    [Fact]
    public void A_get_over_a_make_lists_the_make_fields_and_a_shaped_output_copies_the_make_shape()
    {
        var graph = ShapedJsonObjectMakeTests.GetOverMake("name", "string");
        var choices = GraphEditing.ObjectGetFieldChoices(graph, "get");
        Assert.Equal(["name", "qty", "note", "tags"], choices.Select(field => field.Id).ToArray());
        var selected = GraphEditing.SetObjectGetPath(graph, "get", ["qty"]);
        Assert.Equal(new ObjectGetConfiguration("qty", "integer"), selected.Nodes["get"].ObjectGet);
        Assert.Equal(["name", "qty", "note", "tags"], GraphEditing.ObjectGetLeafChoices(graph, "get").Select(choice => choice.Path[0]).ToArray());

        var shaped = GraphEditing.SetOutputShapeFromSource(Graph(), "output");
        Assert.Equal(Person(), shaped.Nodes["output"].OutputShape);
        Assert.Empty(WorkflowValidator.Validate(shaped));
        static JsonObjectShape Person() => ShapedJsonObjectMakeTests.Person;
    }

    [Fact]
    public void Duplicating_and_removing_a_make_node_work_like_any_data_node()
    {
        var duplicated = GraphEditing.DuplicateNode(Graph(), "make");
        Assert.Equal(Graph().Nodes["make"], duplicated.Definition.Nodes[duplicated.NodeId]);
        Assert.True(WorkflowDraftEditing.HasOnlyDraftableIssues(duplicated.Definition));
        var removed = GraphEditing.RemoveNode(Graph(), "make");
        Assert.DoesNotContain("make", removed.Nodes.Keys);
        Assert.DoesNotContain(removed.Connections.Values, edge => edge.Source.NodeId == "make" || edge.Target.NodeId == "make");
    }

    // ---- dynamic-pin refusals --------------------------------------------------------------------------------------------

    [Fact]
    public void Insert_on_wire_clipboard_and_extraction_refuse_a_make_node_with_messages_that_name_the_cause()
    {
        var graph = Graph();
        var insert = Assert.Throws<ArgumentException>(() => GraphEditing.InsertPureNodeBetween(graph, "w-name", graph.Nodes["make"]));
        Assert.Contains("static, pure data nodes", insert.Message, StringComparison.Ordinal);
        Assert.Contains("pins", insert.Message, StringComparison.Ordinal);

        var fragment = new GraphClipboardFragment(graph.SchemaVersion,
            ImmutableSortedDictionary<string, NodeDefinition>.Empty.Add("make", graph.Nodes["make"]),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty,
            ImmutableSortedDictionary<string, GraphClipboardNodePresentation>.Empty.Add("make", new(new(0, 0))), [], []);
        var clipboard = Assert.Single(GraphClipboardEditing.Validate(fragment), issue => issue.Code == "clipboard.node.ineligible");
        Assert.Contains("dynamic", clipboard.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => GraphClipboardJson.Serialize(fragment));

        var layout = WorkflowLayout.Create(graph);
        var extract = Assert.Throws<ArgumentException>(() => GraphFunctionExtraction.Prepare(graph, layout, ["make"], "make.fn", 1, "Make", "", "call-make"));
        Assert.Contains("not a supported stateless pure data node", extract.Message, StringComparison.Ordinal);
        Assert.Contains("pins come from their configuration", extract.Message, StringComparison.Ordinal);
        // A static pure node that reads the make output is refused because the shaped wire crosses the selection boundary.
        var selector = graph with
        {
            Nodes = graph.Nodes.SetItem("output", new(NodeTypes.Output, "1.0.0")).Add("select", new(NodeTypes.JsonSelectString, "1.0.0") { JsonPropertySelection = new("/name") }),
            Connections = graph.Connections.SetItem("out", new(new("make", "out"), new("select", "in"), "data")).Add("sel-out", new(new("select", "out"), new("output", "in"), "data"))
        };
        Assert.Empty(WorkflowValidator.Validate(selector));
        var shapedCrossing = Assert.Throws<ArgumentException>(() => GraphFunctionExtraction.Prepare(selector, WorkflowLayout.Create(selector), ["select"], "sel.fn", 1, "Sel", "", "call-sel"));
        Assert.Contains("shaped JSON object wire crosses", shapedCrossing.Message, StringComparison.Ordinal);
    }
}
