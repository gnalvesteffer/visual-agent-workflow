using System.Collections.Immutable;
using System.Text.RegularExpressions;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;
using Arrays = VisualAgentWorkflow.Hosting.Tests.ShapedJsonArrayFieldEditorRenderingTests;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Studio authoring for a list of objects in shapes (Decision 0082, arrays-of-objects gate 6): the shared editor, Describe, the Get node and the For Each item pin.</summary>
public sealed class ShapedJsonObjectListEditorRenderingTests
{
    private static JsonObjectFieldShape Orders() => new("orders", "Orders", "array", true)
    {
        ElementShape = new([new("sku", "Sku", "string", true), new("qty", "Quantity", "integer", false), new("tags", "Labels", "array", true) { Element = "string" }])
    };

    private static JsonObjectShape Shape() => new([new("title", "Title", "string", true), Orders()]);

    /// <summary>Input(shaped) → Get(orders, itemShape) → For Each(array); item → Get(sku) → Output(string). The body is not wired: rendering needs no run.</summary>
    private static WorkflowDefinition Pipeline(ObjectGetConfiguration? itemGet = null, bool withItemGet = true)
    {
        var nodes = Arrays.Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Shape() }),
            ("list", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("orders", "array<json>") { ItemShape = Orders().ElementShape } }),
            ("each", new NodeDefinition(NodeTypes.ForEach, "1.0.0") { ArrayElementType = "json" }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "string" }));
        var data = Arrays.Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("list", "in"), "data")),
            ("b", new ConnectionDefinition(new("list", "out"), new("each", "array"), "data")));
        if (withItemGet)
        {
            nodes = nodes.Add("pick", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = itemGet ?? new("sku", "string") });
            data = data.Add("c", new ConnectionDefinition(new("each", "item"), new("pick", "in"), "data")).Add("d", new ConnectionDefinition(new("pick", "out"), new("output", "in"), "data"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "orders", "input", nodes, data)
        {
            ExecutionConnections = Arrays.Sorted(("x", new ConnectionDefinition(new("input", "then"), new("each", "execute"), "execution")),
                ("y", new ConnectionDefinition(new("each", "completed"), new("output", "execute"), "execution")))
        };
    }

    private static string Decoded(string html) => System.Net.WebUtility.HtmlDecode(html);
    private static string[] Attribute(string html, string name) =>
        [.. Regex.Matches(html, name + "=\"([^\"]*)\"").Select(match => System.Net.WebUtility.HtmlDecode(match.Groups[1].Value))];

    [Fact]
    public void Describe_reads_list_of_objects_with_the_field_count_and_never_a_question_mark()
    {
        Assert.Equal("list of objects (3 fields)", JsonObjectFieldKinds.Describe(Orders()));
        var single = Orders() with { ElementShape = new([new("sku", "Sku", "string", true)]) };
        Assert.Equal("list of objects (1 field)", JsonObjectFieldKinds.Describe(single));
        Assert.Equal(JsonObjectFieldKinds.ObjectList, JsonObjectFieldKinds.KindOf(Orders()));
        Assert.Equal("array", JsonObjectFieldKinds.KindOf(new("t", "T", "array", true) { Element = "string" }));
    }

    [Fact]
    public async Task The_input_editor_offers_list_of_objects_at_the_top_level_only_and_selects_it_for_an_object_list()
    {
        var html = (await Arrays.Render(Pipeline(), "input")).Html;
        var top = Regex.Match(html, "<select aria-label=\"Type, field 2 Orders\".*?</select>", RegexOptions.Singleline).Value;
        Assert.Contains("<option value=\"objects\" selected", top.Replace("selected=\"\"", "selected"));
        Assert.Contains(">List of objects</option>", top);
        var element = Regex.Match(html, "<select aria-label=\"Type, field 1 Sku in field 2 Orders\".*?</select>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(element);
        Assert.DoesNotContain("value=\"objects\"", element);
        Assert.DoesNotContain("value=\"object\"", element);
        Assert.Contains("value=\"array\"", element);
        // A list of objects has no scalar item type.
        Assert.DoesNotContain("Item type, field 2 Orders", html);
    }

    [Fact]
    public async Task A_function_port_editor_never_offers_list_of_objects()
    {
        var html = await Arrays.RenderComponent<JsonObjectShapeEditor>(new() { [nameof(JsonObjectShapeEditor.Fields)] = ImmutableArray.Create(new JsonObjectFieldShape("a", "A", "string", true)) }, out _);
        Assert.DoesNotContain("List of objects", html);
        var host = await Arrays.RenderComponent<JsonObjectShapeEditor>(new()
        {
            [nameof(JsonObjectShapeEditor.Fields)] = ImmutableArray.Create(new JsonObjectFieldShape("a", "A", "string", true)),
            [nameof(JsonObjectShapeEditor.AllowObjectList)] = true
        }, out _);
        Assert.Contains(">List of objects</option>", host);
    }

    [Fact]
    public async Task The_element_fields_render_in_an_indented_labelled_fieldset_with_their_own_add_and_remove_controls()
    {
        var html = (await Arrays.Render(Pipeline(), "input")).Html;
        Assert.Contains("<legend>Fields of each item in Orders</legend>", html);
        var names = Attribute(html, "aria-label");
        Assert.DoesNotContain(names, name => name.Contains("field-", StringComparison.Ordinal));
        Assert.Contains("Display name, field 2 Quantity in field 2 Orders", names);
        Assert.Contains("Item type, field 3 Labels in field 2 Orders", names);
        Assert.Contains("Required, field 1 Sku in field 2 Orders", names);
        Assert.Contains("Remove, field 1 Sku in field 2 Orders", names);
        Assert.Contains("Add field to each item in Orders", names);
        Assert.Equal(names.Length, names.Distinct().Count());
        var keys = Attribute(html, "data-shape-control");
        Assert.Contains("add:orders", keys);
        Assert.Contains("remove:orders/sku", keys);
        Assert.Equal(keys.Length, keys.Distinct().Count());
    }

    [Fact]
    public async Task Choosing_list_of_objects_creates_a_one_field_element_shape_and_choosing_another_kind_drops_it()
    {
        var empty = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "plain", "input",
            Arrays.Sorted(("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json" }), ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "json" })),
            Arrays.Sorted(("a", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))))
        { ExecutionConnections = Arrays.Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution"))) };
        var plain = GraphEditing.AddInputShapeField(empty, "input");
        var field = plain.Nodes["input"].InputShape!.Fields[0];
        var rendered = await Arrays.Render(plain, "input");
        await rendered.Call("ChangeInputShapeFieldToObjectList", ["input", ImmutableArray.Create(field.Id)]);
        var edited = rendered.Edit()!.Definition.Nodes["input"].InputShape!.Fields[0];
        Assert.True(JsonObjectShapes.IsObjectListField(edited));
        Assert.Single(edited.ElementShape!.Fields);
        var html = (await Arrays.Render(rendered.Edit()!.Definition, "input")).Html;
        Assert.Contains("<legend>Fields of each item in", html);
        Assert.Equal("list of objects (1 field)", JsonObjectFieldKinds.Describe(edited));

        var back = await Arrays.Render(rendered.Edit()!.Definition, "input");
        await back.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create(field.Id), "array", (string?)"integer")]);
        var scalar = back.Edit()!.Definition.Nodes["input"].InputShape!.Fields[0];
        Assert.Equal(("array", "integer"), (scalar.Type, scalar.Element));
        Assert.Null(scalar.ElementShape);
    }

    [Fact]
    public async Task Retyping_a_list_that_a_get_reads_or_an_element_field_a_for_each_item_get_reads_is_refused_with_readable_alert_text()
    {
        var list = await Arrays.Render(Pipeline(), "input");
        await list.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create("orders"), "array", (string?)"string")]);
        Assert.Null(list.Edit());
        var html = Decoded(await list.Refresh());
        Assert.Matches("<p role=\"alert\" class=\"vaw-error\">The graph edit is invalid: [^<]*cannot be retyped", html);
        Assert.DoesNotContain("(Parameter '", html);

        // The element field is read only through the For Each item pin: the derived reader must still block it.
        var element = await Arrays.Render(Pipeline(), "input");
        await element.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create("orders", "sku"), "integer", (string?)null)]);
        Assert.Null(element.Edit());
        Assert.Matches("role=\"alert\" class=\"vaw-error\">The graph edit is invalid: [^<]*cannot be retyped", Decoded(await element.Refresh()));
    }

    [Fact]
    public async Task The_get_object_field_select_offers_the_list_of_objects_and_selecting_it_sets_an_item_shape_equal_to_the_element_shape()
    {
        var unconfigured = Pipeline() with { Nodes = Pipeline().Nodes.SetItem("list", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("title", "string") }) };
        var rendered = await Arrays.Render(unconfigured, "list");
        Assert.Contains("Orders (list of objects (3 fields))", Decoded(rendered.Html));
        Assert.DoesNotContain("list of ?", rendered.Html);
        await rendered.Call("SelectObjectGetLeaf", ["list", "orders"]);
        var get = rendered.Edit()!.Definition.Nodes["list"].ObjectGet!;
        Assert.Equal("array<json>", get.DataType);
        Assert.Equal(Orders().ElementShape, get.ItemShape);

        var configured = Decoded((await Arrays.Render(Pipeline(), "list")).Html);
        Assert.Contains("Outputs list of objects (3 fields) (wire type array<json>)", configured);
        Assert.Contains("Get Orders · list of objects (3 fields)", configured);
    }

    [Fact]
    public async Task A_get_on_the_for_each_item_pin_lists_the_element_fields_and_selecting_one_writes_a_typed_read()
    {
        var html = Decoded((await Arrays.Render(Pipeline(), "pick")).Html);
        Assert.Contains("Sku (string)", html);
        Assert.Contains("Quantity (integer)", html);
        Assert.Contains("Labels (list of string)", html);
        Assert.DoesNotContain("Wire the <strong>in</strong> pin directly from a JSON Input", html);
        var rendered = await Arrays.Render(Pipeline(), "pick");
        await rendered.Call("SelectObjectGetLeaf", ["pick", "qty"]);
        Assert.Equal(new("qty", "integer"), rendered.Edit()!.Definition.Nodes["pick"].ObjectGet);
    }

    [Fact]
    public async Task The_for_each_inspector_explains_the_typed_item_pin_only_when_its_array_comes_from_a_get_with_an_item_shape()
    {
        var html = Decoded((await Arrays.Render(Pipeline(), "each")).Html);
        Assert.Contains("Each item has 3 fields: Sku, Quantity, Labels", html);
        Assert.Contains("Get object field", html);
        var plain = Pipeline() with { Nodes = Pipeline().Nodes.SetItem("list", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("title", "string") }) };
        Assert.DoesNotContain("Each item has", Decoded((await Arrays.Render(plain, "each")).Html));
    }

    [Fact]
    public async Task Summaries_and_the_output_copy_view_list_element_fields_indented_and_read_only()
    {
        var summary = Decoded(await Arrays.RenderComponent<JsonObjectShapeSummary>(new() { [nameof(JsonObjectShapeSummary.Fields)] = Shape().Fields }, out _));
        Assert.Contains("Orders · list of objects (3 fields)", summary);
        Assert.Contains("aria-label=\"Fields of each item in Orders\"", summary);
        Assert.Contains("Quantity · integer · optional", summary);
        Assert.DoesNotContain("list of ?", summary);
        var output = Decoded(await Arrays.RenderComponent<JsonObjectOutputShapeEditor>(new() { [nameof(JsonObjectOutputShapeEditor.Fields)] = Shape().Fields }, out _));
        Assert.Contains("Orders · list of objects (3 fields)", output);
    }

    [Fact]
    public void Removing_the_last_item_field_names_the_list_of_objects_not_an_object()
    {
        var single = Pipeline(withItemGet: false) with
        {
            Nodes = Pipeline().Nodes.SetItem("input", Pipeline().Nodes["input"] with { InputShape = new([Orders() with { ElementShape = new([new("sku", "Sku", "string", true)]) }]) }).Remove("list").Remove("pick"),
            Connections = Pipeline().Connections.Clear()
        };
        var refused = Assert.Throws<ArgumentException>(() => GraphEditing.RemoveInputShapeField(single, "input", ["orders", "sku"]));
        var text = ArgumentGuidance.Of(refused);
        Assert.Contains("list of objects", text);
        Assert.DoesNotContain("retype or remove the object", text);
    }
}
