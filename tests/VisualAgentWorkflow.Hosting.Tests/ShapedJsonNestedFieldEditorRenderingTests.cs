using System.Collections.Immutable;
using System.Text.RegularExpressions;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Studio.Components;
using Xunit;
using Arrays = VisualAgentWorkflow.Hosting.Tests.ShapedJsonArrayFieldEditorRenderingTests;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Studio authoring for nested object fields in shapes (Decision 0082, nested increment 4): one shared editor, Input, function port, summaries and Get object field.</summary>
public sealed class ShapedJsonNestedFieldEditorRenderingTests
{
    private static JsonObjectShape Customer() => new(
    [
        new("name", "Name", "string", true),
        new("address", "Address", "object", true) { Shape = new([new("street", "Street", "string", true), new("zip", "Zip", "integer", false), new("tags", "Labels", "array", true) { Element = "string" }]) },
        new("tags", "Tags", "array", true) { Element = "string" }
    ]);

    /// <summary>Input (shaped, nested address) → Get object field(address.zip) → integer Output; <paramref name="path"/> null leaves the get on the top-level name.</summary>
    private static WorkflowDefinition Pipeline(string[]? path = null) => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "customer", "input",
        Arrays.Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Customer() }),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = path is null ? new("name", "string") : new("address", "integer") { Path = [.. path] } }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = path is null ? "string" : "integer" })),
        Arrays.Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("get", "in"), "data")),
            ("b", new ConnectionDefinition(new("get", "out"), new("output", "in"), "data"))))
    { ExecutionConnections = Arrays.Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution"))) };

    private static string Decoded(string html) => System.Net.WebUtility.HtmlDecode(html);

    private static string[] Attribute(string html, string name) =>
        [.. Regex.Matches(html, name + "=\"([^\"]*)\"").Select(match => System.Net.WebUtility.HtmlDecode(match.Groups[1].Value))];

    [Fact]
    public async Task The_input_editor_renders_an_object_field_with_an_indented_labelled_fieldset_of_its_own_fields()
    {
        var html = (await Arrays.Render(Pipeline(), "input")).Html;
        Assert.Contains("<legend>Fields of Address</legend>", html);
        Assert.Contains("<option value=\"object\">Object</option>", html);
        // Nested controls are named by position and parent, never by a generated id, and still contain their visible label text.
        var names = Attribute(html, "aria-label");
        Assert.DoesNotContain(names, name => name.Contains("field-", StringComparison.Ordinal));
        Assert.Contains("Display name, field 2 Zip in field 2 Address", names);
        Assert.Contains("Type, field 3 Labels in field 2 Address", names);
        Assert.Contains("Item type, field 3 Labels in field 2 Address", names);
        Assert.Contains("Required, field 1 Street in field 2 Address", names);
        Assert.Contains("Remove, field 2 Zip in field 2 Address", names);
        Assert.Contains("Add field to Address", names);
        Assert.Equal(names.Length, names.Distinct().Count());
    }

    [Fact]
    public async Task The_object_kind_is_offered_at_the_top_level_only_so_depth_stays_at_two()
    {
        var html = (await Arrays.Render(Pipeline(), "input")).Html;
        var nestedSelect = Regex.Match(html, "<select aria-label=\"Type, field 2 Zip in field 2 Address\".*?</select>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(nestedSelect);
        Assert.DoesNotContain("value=\"object\"", nestedSelect);
        Assert.Contains("value=\"array\"", nestedSelect);
        var topSelect = Regex.Match(html, "<select aria-label=\"Type, field 1 Name\".*?</select>", RegexOptions.Singleline).Value;
        Assert.Contains("value=\"object\"", topSelect);
    }

    [Fact]
    public async Task Focus_targets_include_the_id_path_so_two_nested_editors_on_one_page_stay_unique()
    {
        // Two object fields whose inner field ids are identical (ids are unique per level only).
        JsonObjectFieldShape Group(string id) => new(id, id, "object", true) { Shape = new([new("a", "A", "string", true), new("b", "B", "string", true)]) };
        var shape = new JsonObjectShape([Group("one"), Group("two")]);
        var html = await Arrays.RenderComponent<JsonObjectShapeEditor>(new() { [nameof(JsonObjectShapeEditor.Fields)] = shape.Fields }, out _);
        var keys = Attribute(html, "data-shape-control");
        Assert.Equal(keys.Length, keys.Distinct().Count());
        foreach (var key in new[] { "add", "add:one", "add:two", "remove:one", "remove:one/a", "remove:two/a", "up:two/b", "down:one/a" })
            Assert.Contains(key, keys);
        var port = await Arrays.RenderComponent<JsonObjectShapeEditor>(new() { [nameof(JsonObjectShapeEditor.Fields)] = shape.Fields, [nameof(JsonObjectShapeEditor.KeyPrefix)] = "in:order:" }, out _);
        Assert.Contains("in:order:remove:two/b", Attribute(port, "data-shape-control"));
    }

    [Fact]
    public async Task Choosing_the_object_kind_creates_a_one_field_nested_shape_()
    {
        var rendered = await Arrays.Render(GraphEditing.RemoveInputShapeField(Pipeline(), "input", "address"), "input");
        await rendered.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create("tags"), "object", (string?)null)]);
        var edited = rendered.Edit()!.Definition.Nodes["input"].InputShape!.Fields.Single(field => field.Id == "tags");
        Assert.Equal("object", edited.Type);
        Assert.Single(edited.Shape!.Fields);
        var html = (await Arrays.Render(rendered.Edit()!.Definition, "input")).Html;
        Assert.Contains("<legend>Fields of Tags</legend>", html);
    }

    [Fact]
    public async Task A_nested_retype_or_removal_is_refused_while_a_get_reads_it_with_readable_text()
    {
        var rendered = await Arrays.Render(Pipeline(["zip"]), "input");
        await rendered.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create("address", "zip"), "string", (string?)null)]);
        Assert.Null(rendered.Edit());
        var html = await rendered.Refresh();
        Assert.Contains("The graph edit is invalid", html);
        Assert.Contains("cannot be retyped while get reads it", html);
        Assert.DoesNotContain("(Parameter '", html);

        // The object itself cannot be retyped either, because a get reads a field inside it.
        var parent = await Arrays.Render(Pipeline(["zip"]), "input");
        await parent.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create("address"), "string", (string?)null)]);
        Assert.Null(parent.Edit());
        Assert.Contains("a field inside it", await parent.Refresh());
    }

    [Fact]
    public async Task The_get_object_field_select_lists_leaves_with_arrow_labels_and_selects_a_nested_leaf()
    {
        var fresh = await Arrays.Render(Pipeline(), "get");
        fresh = fresh with { Html = Decoded(fresh.Html) };
        Assert.Contains("Address › Street (string)", fresh.Html);
        Assert.Contains("Address › Zip (integer)", fresh.Html);
        Assert.Contains("Address › Labels (list of string)", fresh.Html);
        Assert.Contains("Name (string)", fresh.Html);
        Assert.DoesNotContain("Address (object", fresh.Html);   // an object field is not selectable
        Assert.DoesNotContain("field-", Regex.Replace(fresh.Html, "aria-label=\"Display name[^\"]*\"", ""));

        // Selecting writes ObjectGetConfiguration.Path through the Core API and derives the wire type.
        var street = Pipeline() with { Nodes = Pipeline().Nodes.SetItem("output", Pipeline().Nodes["output"] with { OutputDataType = "string" }) };
        var selecting = await Arrays.Render(street, "get");
        await selecting.Call("SelectObjectGetLeaf", ["get", "address/street"]);
        var configured = selecting.Edit()!.Definition.Nodes["get"].ObjectGet!;
        Assert.Equal("address", configured.FieldId);
        Assert.Equal(["street"], configured.Path!.Value.ToArray());
        Assert.Equal("string", configured.DataType);
    }

    [Fact]
    public async Task A_nested_get_shows_the_derived_type_and_the_canvas_summary_names_the_leaf()
    {
        var html = Decoded((await Arrays.Render(Pipeline(["zip"]), "get")).Html);
        Assert.Contains("Outputs integer (wire type integer); this field is optional", html);
        Assert.Contains("Get Zip · integer", html);
        Assert.Contains("<option value=\"address/zip\" selected", html.Replace("selected=\"\"", "selected"));
    }

    [Fact]
    public async Task Summaries_read_object_field_counts_and_nested_fields_are_listed_indented_and_read_only()
    {
        var summary = Decoded(await Arrays.RenderComponent<JsonObjectShapeSummary>(new() { [nameof(JsonObjectShapeSummary.Fields)] = Customer().Fields }, out _));
        Assert.Contains("Address · object (3 fields)", summary);
        Assert.Contains("Labels · list of string", summary);
        Assert.Contains("aria-label=\"Fields of Address\"", summary);
        Assert.Contains("Zip · integer · optional", summary);
        Assert.Equal("object (1 field)", JsonObjectFieldKinds.Describe(new("a", "A", "object", true) { Shape = new([new("b", "B", "string", true)]) }));
        var output = await Arrays.RenderComponent<JsonObjectOutputShapeEditor>(new() { [nameof(JsonObjectOutputShapeEditor.Fields)] = Customer().Fields }, out _);
        Assert.Contains("Address · object (3 fields)", output);
        Assert.Contains("aria-label=\"Output shape fields\"", output);
    }

    [Fact]
    public async Task A_function_input_port_edits_nested_fields_with_port_scoped_path_keys()
    {
        var function = GraphFunctionShapeEditing.SetOutputShapeFromSource(GraphFunctionShapeEditing.SetFieldType(Function(), "order", "address", "object"), "order");
        var html = await Arrays.RenderPort(function, isInput: true);
        Assert.Contains("<legend>Fields of Address</legend>", html);
        Assert.Contains("data-shape-control=\"in:order:remove:address/field", html);
        Assert.Contains("data-shape-control=\"in:order:add:address\"", html);
        var output = Decoded(await Arrays.RenderPort(function, isInput: false));
        Assert.Contains("Address · object (1 field)", output);
    }

    private static GraphFunctionDefinition Function()
    {
        var shape = new JsonObjectShape([new("name", "Name", "string", true), new("address", "Address", "string", true)]);
        return new("order.nested", 1, "Nested", "Passes an order.",
            Arrays.Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = shape })),
            Arrays.Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = shape })),
            Arrays.Sorted(("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order", OutputDataType = WorkflowDataTypes.Json }),
                ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order", InputDataType = WorkflowDataTypes.Json })),
            Arrays.Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))));
    }

    [Fact]
    public async Task The_call_site_inspector_lists_a_nested_port_shape_read_only()
    {
        var function = GraphFunctionShapeEditing.SetOutputShapeFromSource(GraphFunctionShapeEditing.SetFieldType(Function(), "order", "address", "object"), "order");
        var shape = function.Inputs["order"].Shape!;
        var caller = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "caller", "input",
            Arrays.Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = shape }),
                ("call", new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) }),
                ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = shape })),
            Arrays.Sorted(
                ("a", new ConnectionDefinition(new("input", "out"), new("call", "order"), "data")),
                ("b", new ConnectionDefinition(new("call", "order"), new("output", "in"), "data"))))
        { ExecutionConnections = Arrays.Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution"))) };
        var html = Decoded((await Arrays.Render(caller, "call")).Html);
        Assert.Contains("Address · object (1 field)", html);
        Assert.Contains("aria-label=\"Fields of Address\"", html);
    }

    [Fact]
    public void A_cap_refusal_reads_plainly_once_the_argument_name_suffix_is_stripped()
    {
        var group = new JsonObjectFieldShape("one", "One", "object", true)
        { Shape = new([.. Enumerable.Range(0, 32).Select(index => new JsonObjectFieldShape($"f{index}", $"F{index}", "string", true))]) };
        var other = group with { Id = "two", Name = "Two" };
        var graph = Pipeline() with { Nodes = Pipeline().Nodes.SetItem("input", Pipeline().Nodes["input"] with { InputShape = new([group, other]) }) };
        var refused = Assert.Throws<ArgumentException>(() => GraphEditing.AddInputShapeField(graph, "input", ["one"]));
        Assert.Contains("32", ArgumentGuidance.Of(refused));
        Assert.DoesNotContain("(Parameter", ArgumentGuidance.Of(refused));
    }
}
