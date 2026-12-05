using System.Collections.Immutable;
using System.Text.RegularExpressions;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using Xunit;
using Arrays = VisualAgentWorkflow.Hosting.Tests.ShapedJsonArrayFieldEditorRenderingTests;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Studio authoring for nested-object and list-of-object fields on the Make object node (Decision 0082, nested make pins, gate 6).</summary>
public sealed class ShapedJsonObjectMakeNestedEditorRenderingTests
{
    private static JsonObjectShape Address() => new([new("street", "Street", "string", true), new("zip", "Zip", "string", false)]);
    private static JsonObjectShape Item() => new([new("sku", "Sku", "string", true), new("qty", "Quantity", "integer", false)]);

    private static JsonObjectShape MakeShape() => new([
        new("name", "Customer name", "string", true),
        new("address", "Address", "object", true) { Shape = Address() },
        new("orders", "Orders", "array", false) { ElementShape = Item() }]);

    private static string Decoded(string html) => System.Net.WebUtility.HtmlDecode(html);

    /// <summary>
    /// Make(name, address, orders) → Output. <paramref name="addressSource"/> feeds the address pin: "make" from an inner Make object that declares the address shape,
    /// "unshaped" from the entry Input declared as plain JSON, "mismatch" from the entry Input declared with a different shape (a workflow has one Input). <paramref name="wireOrders"/>
    /// feeds the orders pin from a Get over the entry Input that carries the item shape; <paramref name="readAddress"/> adds a Get that reads address.street from the make output.
    /// </summary>
    private static WorkflowDefinition Pipeline(string? addressSource = null, bool wireOrders = false, bool readAddress = false)
    {
        var entry = addressSource switch
        {
            "unshaped" => new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json" },
            "mismatch" => new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = new([new("other", "Other", "string", true)]) },
            _ when wireOrders => new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = new([new("orders", "Orders", "array", true) { ElementShape = Item() }]) },
            _ => new NodeDefinition(NodeTypes.Input, "1.0.0")
        };
        var nodes = Arrays.Sorted(
            ("input", entry),
            ("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = MakeShape() }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "json" }));
        var data = Arrays.Sorted(("o", new ConnectionDefinition(new("make", "out"), new("output", "in"), "data")));
        if (addressSource == "make")
        {
            nodes = nodes.Add("addr", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Address() });
            data = data.Add("wa", new ConnectionDefinition(new("addr", "out"), new("make", "address"), "data"));
        }
        else if (addressSource is "unshaped" or "mismatch") data = data.Add("wa", new ConnectionDefinition(new("input", "out"), new("make", "address"), "data"));
        if (wireOrders)
        {
            nodes = nodes.Add("list", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("orders", "array<json>") { ItemShape = Item() } });
            data = data.Add("wl", new ConnectionDefinition(new("input", "out"), new("list", "in"), "data"))
                .Add("wo", new ConnectionDefinition(new("list", "out"), new("make", "orders"), "data"));
        }
        if (readAddress)
        {
            nodes = nodes.Add("read", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("address", "string") { Path = ["street"] } });
            data = data.Add("wr", new ConnectionDefinition(new("make", "out"), new("read", "in"), "data"));
        }
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "make", "input", nodes, data)
        {
            ExecutionConnections = Arrays.Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")))
        };
    }

    private static ImmutableArray<string> Path(params string[] ids) => [.. ids];

    [Fact]
    public async Task The_make_kind_select_offers_object_and_list_of_objects_at_the_top_level_only()
    {
        var html = (await Arrays.Render(Pipeline(), "make")).Html;
        var top = Regex.Match(html, "<select aria-label=\"Type, field 1 Customer name\".*?</select>", RegexOptions.Singleline).Value;
        Assert.Contains("value=\"object\"", top);
        Assert.Contains("value=\"objects\"", top);
        var inner = Regex.Match(Decoded(html), "<select aria-label=\"Type, field 1 Street in field 2 Address\".*?</select>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(inner);
        Assert.DoesNotContain("value=\"object\"", inner);
        Assert.DoesNotContain("value=\"objects\"", inner);
        var itemInner = Regex.Match(Decoded(html), "<select aria-label=\"Type, field 1 Sku in field 3 Orders\".*?</select>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(itemInner);
        Assert.DoesNotContain("value=\"object", itemInner);
    }

    [Fact]
    public async Task The_make_inspector_renders_nested_levels_with_labels_and_unique_namespaced_focus_keys()
    {
        var html = Decoded((await Arrays.Render(Pipeline(), "make")).Html);
        Assert.Contains("Fields of Address", html);
        Assert.Contains("Fields of each item in Orders", html);
        foreach (var label in new[] { "Add field to Address", "Add field to each item in Orders", "Display name, field 2 Zip in field 2 Address", "Remove, field 1 Sku in field 3 Orders", "Required, field 2 Quantity in field 3 Orders" })
            Assert.Contains($"aria-label=\"{label}\"", html);
        var keys = Regex.Matches(html, "data-shape-control=\"([^\"]*)\"").Select(match => match.Groups[1].Value).ToArray();
        Assert.All(keys, key => Assert.StartsWith("make:make:", key));
        Assert.Equal(keys.Length, keys.Distinct().Count());
    }

    [Fact]
    public async Task Pins_show_display_names_with_the_object_and_list_of_objects_type_text_while_sockets_keep_the_wire_type()
    {
        var html = Decoded((await Arrays.Render(Pipeline(), "input")).Html);
        Assert.Matches("Address · object<", html);
        Assert.Contains("Orders · list of objects (2 fields)", html);
        Assert.DoesNotContain("Address · json", html);
        Assert.DoesNotContain("Orders · array<json>", html);
        Assert.Matches("data-socket=\"address\"[^>]*data-socket-type=\"json\"", html);
        Assert.Matches("data-socket=\"orders\"[^>]*data-socket-type=\"array&lt;json&gt;\"|data-socket=\"orders\"[^>]*data-socket-type=\"array<json>\"", html);
    }

    [Fact]
    public async Task Inner_field_edits_by_id_path_edit_the_make_node()
    {
        var rendered = await Arrays.Render(Pipeline(), "make");
        await rendered.Call("AddMakeField", ["make", Path("address")]);
        Assert.Equal(3, rendered.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields[1].Shape!.Fields.Length);

        var item = await Arrays.Render(Pipeline(), "make");
        await item.Call("AddMakeField", ["make", Path("orders")]);
        Assert.Equal(3, item.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields[2].ElementShape!.Fields.Length);

        var removed = await Arrays.Render(Pipeline(), "make");
        await removed.Call("RemoveMakeField", ["make", Path("address", "zip")]);
        Assert.Equal(["street"], removed.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields[1].Shape!.Fields.Select(field => field.Id));

        var renamed = await Arrays.Render(Pipeline(), "make");
        await renamed.Call("RenameMakeField", ["make", Path("address", "street"), "Road"]);
        Assert.Equal("Road", renamed.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields[1].Shape!.Fields[0].Name);

        var typed = await Arrays.Render(Pipeline(), "make");
        await typed.Call("ChangeMakeFieldType", ["make", Path("orders", "qty"), "number", (string?)null]);
        Assert.Equal("number", typed.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields[2].ElementShape!.Fields[1].Type);

        var required = await Arrays.Render(Pipeline(), "make");
        await required.Call("ChangeMakeFieldRequired", ["make", Path("address", "zip"), true]);
        Assert.True(required.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields[1].Shape!.Fields[1].Required);

        var moved = await Arrays.Render(Pipeline(), "make");
        await moved.Call("MoveMakeField", ["make", Path("address", "zip"), -1]);
        Assert.Equal(["zip", "street"], moved.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields[1].Shape!.Fields.Select(field => field.Id));
    }

    [Fact]
    public async Task Changing_a_top_level_field_to_object_or_list_of_objects_uses_the_core_helpers()
    {
        var toObject = await Arrays.Render(Pipeline(), "make");
        await toObject.Call("ChangeMakeFieldType", ["make", Path("name"), "object", (string?)null]);
        var objectField = toObject.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields[0];
        Assert.Equal("object", objectField.Type);
        Assert.Single(objectField.Shape!.Fields);

        var toList = await Arrays.Render(Pipeline(), "make");
        await toList.Call("ChangeMakeFieldToObjectList", ["make", Path("name")]);
        Assert.True(JsonObjectShapes.IsObjectListField(toList.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields[0]));

        var inner = await Arrays.Render(Pipeline(), "make");
        await inner.Call("ChangeMakeFieldToObjectList", ["make", Path("address", "street")]);
        Assert.Null(inner.Edit());
        Assert.Contains("top-level", Decoded(await inner.Refresh()));
    }

    [Theory]
    [InlineData("add")]
    [InlineData("remove")]
    [InlineData("retype")]
    [InlineData("required")]
    public async Task Inner_edits_of_a_wired_nested_pin_are_refused_as_a_readable_alert(string edit)
    {
        var rendered = await Arrays.Render(Pipeline("make"), "make");
        await (edit switch
        {
            "add" => rendered.Call("AddMakeField", ["make", Path("address")]),
            "remove" => rendered.Call("RemoveMakeField", ["make", Path("address", "zip")]),
            "retype" => rendered.Call("ChangeMakeFieldType", ["make", Path("address", "zip"), "integer", (string?)null]),
            _ => rendered.Call("ChangeMakeFieldRequired", ["make", Path("address", "zip"), true])
        });
        Assert.Null(rendered.Edit());
        var html = Decoded(await rendered.Refresh());
        Assert.Matches("<p role=\"alert\" class=\"vaw-error\">The graph edit is invalid: [^<]*while a wire is connected to its pin", html);
        Assert.DoesNotContain("(Parameter '", html);
    }

    [Fact]
    public async Task Retyping_or_removing_a_nested_field_a_get_reads_or_whose_pin_is_wired_is_refused()
    {
        var read = await Arrays.Render(Pipeline(readAddress: true), "make");
        await read.Call("RemoveMakeField", ["make", Path("address")]);
        Assert.Null(read.Edit());
        Assert.Matches("role=\"alert\" class=\"vaw-error\">The graph edit is invalid: [^<]*cannot be removed", Decoded(await read.Refresh()));

        var retyped = await Arrays.Render(Pipeline(readAddress: true), "make");
        await retyped.Call("ChangeMakeFieldType", ["make", Path("address"), "string", (string?)null]);
        Assert.Null(retyped.Edit());
        Assert.Matches("role=\"alert\" class=\"vaw-error\">The graph edit is invalid: [^<]*cannot be retyped", Decoded(await retyped.Refresh()));

        var wired = await Arrays.Render(Pipeline(wireOrders: true), "make");
        await wired.Call("ChangeMakeFieldType", ["make", Path("orders"), "string", (string?)null]);
        Assert.Null(wired.Edit());
        Assert.DoesNotContain("(Parameter '", Decoded(await wired.Refresh()));
    }

    [Fact]
    public async Task An_unwired_nested_or_list_pin_says_which_sources_can_feed_it_and_a_wired_one_does_not()
    {
        var bare = Decoded((await Arrays.Render(Pipeline(), "make")).Html);
        Assert.Matches("Address[^<]*needs a source that declares a shape", bare);
        Assert.Contains("shaped Input", bare);
        Assert.Contains("child Output", bare);
        Assert.Contains("another Make object", bare);
        Assert.Matches("Orders[^<]*Get object field with an item shape", bare);

        var wired = Decoded((await Arrays.Render(Pipeline("make", wireOrders: true), "make")).Html);
        Assert.DoesNotContain("needs a source that declares a shape", wired);
    }

    [Fact]
    public void Problems_locate_nested_pin_refusals_by_display_name_and_the_messages_carry_no_parameter_suffix()
    {
        var unshaped = Pipeline("unshaped");
        var shapeIssue = Assert.Single(WorkflowValidator.Validate(unshaped), item => item.Code == JsonObjectShapes.MakePinShapeCode);
        Assert.Equal("Make object · pin Address", IssueLocation.Describe(unshaped, null, shapeIssue.Path));

        var mismatched = Pipeline("mismatch");
        var mismatch = Assert.Single(WorkflowValidator.Validate(mismatched), item => item.Code == "object.shape.incompatible");
        Assert.Equal("Make object · pin Address", IssueLocation.Describe(mismatched, null, mismatch.Path));
        Assert.DoesNotContain("(Parameter", mismatch.Message);

        var missing = Pipeline();
        var missingIssue = Assert.Single(WorkflowValidator.Validate(missing), item => item.Code == JsonObjectShapes.MakeMissingPinCode && item.Path.EndsWith("address", StringComparison.Ordinal));
        Assert.Equal("Make object · pin Address", IssueLocation.Describe(missing, null, missingIssue.Path));
    }

    [Fact]
    public async Task A_wired_pin_whose_source_shape_differs_offers_to_copy_it_and_the_copy_makes_the_wire_valid()
    {
        var mismatch = Decoded((await Arrays.Render(Pipeline("mismatch"), "make")).Html);
        Assert.Contains("Use the connected shape for Address", mismatch);
        Assert.Matches("pin Address has a different shape", mismatch);

        var rendered = await Arrays.Render(Pipeline("mismatch"), "make");
        await rendered.Call("AdoptMakePinShape", ["make", Pipeline("mismatch").Nodes["make"].ObjectMake!.Fields[1], 1]);
        var adopted = rendered.Edit()!.Definition;
        Assert.Equal(["other"], adopted.Nodes["make"].ObjectMake!.Fields[1].Shape!.Fields.Select(field => field.Id));
        Assert.DoesNotContain(WorkflowValidator.Validate(adopted), issue => issue.Code == "object.shape.incompatible");

        // A matching wire, an unwired pin and a source with no shape never offer it.
        Assert.DoesNotContain("Use the connected shape for", Decoded((await Arrays.Render(Pipeline("make"), "make")).Html));
        Assert.DoesNotContain("Use the connected shape for", Decoded((await Arrays.Render(Pipeline(), "make")).Html));
        Assert.DoesNotContain("Use the connected shape for", Decoded((await Arrays.Render(Pipeline("unshaped"), "make")).Html));
    }

    [Fact]
    public async Task A_wired_list_pin_whose_get_carries_a_different_item_shape_offers_to_copy_it()
    {
        var other = Pipeline(wireOrders: true);
        other = other with { Nodes = other.Nodes.SetItem("make", other.Nodes["make"] with { ObjectMake = new([MakeShape().Fields[0], MakeShape().Fields[1], MakeShape().Fields[2] with { ElementShape = new([new("sku", "Sku", "string", true)]) }]) }) };
        Assert.Contains("Use the connected shape for Orders", Decoded((await Arrays.Render(other, "make")).Html));
        Assert.DoesNotContain("Use the connected shape for", Decoded((await Arrays.Render(Pipeline(wireOrders: true), "make")).Html));
    }
}
