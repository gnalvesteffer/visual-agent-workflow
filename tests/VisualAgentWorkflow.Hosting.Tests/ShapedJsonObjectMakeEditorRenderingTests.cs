using System.Collections.Immutable;
using System.Text.RegularExpressions;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;
using Arrays = VisualAgentWorkflow.Hosting.Tests.ShapedJsonArrayFieldEditorRenderingTests;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Studio authoring for the typed Make object node (Decision 0082, make gate 7): palette, canvas pins, inspector, refusals, Get and Output copy.</summary>
public sealed class ShapedJsonObjectMakeEditorRenderingTests
{
    private static JsonObjectShape MakeShape() => new([new("name", "Customer name", "string", true), new("tags", "Labels", "array", false) { Element = "string" }]);

    /// <summary>Input(string) → Make(name) ; Make → Get(name) → Output(string). The optional list pin stays unwired.</summary>
    private static WorkflowDefinition Pipeline(bool wired = true, bool withGet = true, string outputType = "string", JsonObjectShape? outputShape = null)
    {
        var nodes = Arrays.Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0")),
            ("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = MakeShape() }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = outputType, OutputShape = outputShape }));
        var data = Arrays.Sorted<ConnectionDefinition>();
        if (wired) data = data.Add("w", new ConnectionDefinition(new("input", "out"), new("make", "name"), "data"));
        if (withGet)
        {
            nodes = nodes.Add("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("name", "string") });
            data = data.Add("g", new ConnectionDefinition(new("make", "out"), new("get", "in"), "data"))
                .Add("o", new ConnectionDefinition(new("get", "out"), new("output", "in"), "data"));
        }
        else data = data.Add("o", new ConnectionDefinition(new("make", "out"), new("output", "in"), "data"));
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "make", "input", nodes, data)
        {
            ExecutionConnections = Arrays.Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution")))
        };
    }

    private static string Decoded(string html) => System.Net.WebUtility.HtmlDecode(html);

    [Fact]
    public async Task The_library_offers_Make_object_and_the_canvas_labels_it_with_pins_named_by_display_name()
    {
        var html = Decoded((await Arrays.Render(Pipeline(), "input")).Html);
        Assert.Contains($"data-node-key=\"{NodeTypes.ObjectMake}\"", html);
        Assert.Contains("Make object", html);
        Assert.Contains("Customer name · string", html);
        Assert.Contains("Labels · array&lt;string&gt;".Replace("&lt;", "<").Replace("&gt;", ">"), html);
        Assert.Contains("Make object · 2 fields", html);
        // The pin is addressed by its generated field ID, never by the display name.
        Assert.Contains("data-socket=\"name\"", html);
    }

    [Fact]
    public async Task Adding_Make_object_from_the_library_creates_one_required_text_field_and_selects_the_node()
    {
        var plain = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "plain", "input",
            Arrays.Sorted(("input", new NodeDefinition(NodeTypes.Input, "1.0.0")), ("output", new NodeDefinition(NodeTypes.Output, "1.0.0"))),
            Arrays.Sorted<ConnectionDefinition>())
        { ExecutionConnections = Arrays.Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution"))) };
        var rendered = await Arrays.Render(plain, "input");
        await rendered.Call("AddLibraryNode", [NodeTypes.ObjectMake, null]);
        var made = Assert.Single(rendered.Edit()!.Definition.Nodes.Values, node => node.Type == NodeTypes.ObjectMake);
        var field = Assert.Single(made.ObjectMake!.Fields);
        Assert.Equal(("string", true), (field.Type, field.Required));
        Assert.Null(GraphEditing.AddObjectMake(plain).Definition.Nodes.Values.Single(node => node.Type == NodeTypes.ObjectMake).ObjectMake!.Fields[0].Shape);
    }

    [Fact]
    public async Task The_make_inspector_lists_each_field_with_labels_and_namespaced_focus_keys()
    {
        var html = Decoded((await Arrays.Render(Pipeline(), "make")).Html);
        Assert.Contains("Object shape (2 of 32 fields)", html);
        foreach (var label in new[] { "Display name, field 1 Customer name", "Type, field 2 Labels", "Item type, field 2 Labels", "Required, field 1 Customer name", "Move down, field 1 Customer name", "Remove, field 2 Labels" })
            Assert.Contains($"aria-label=\"{label}\"", html);
        var keys = Regex.Matches(html, "data-shape-control=\"([^\"]*)\"").Select(match => match.Groups[1].Value).ToArray();
        Assert.All(keys, key => Assert.StartsWith("make:make:", key));
        Assert.Contains("make:make:add", keys);
        Assert.Equal(keys.Length, keys.Distinct().Count());
    }

    [Fact]
    public async Task The_make_kind_select_offers_scalars_and_list_but_never_object_or_list_of_objects()
    {
        var html = (await Arrays.Render(Pipeline(), "make")).Html;
        var type = Regex.Match(html, "<select aria-label=\"Type, field 1 Customer name\".*?</select>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(type);
        foreach (var kind in new[] { "string", "integer", "number", "boolean", "array" }) Assert.Contains($"value=\"{kind}\"", type);
        Assert.DoesNotContain("value=\"object\"", type);
        Assert.DoesNotContain("value=\"objects\"", type);
        // A shaped Input still offers both: the restriction belongs to the make owner, not the shared editor.
        var input = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "shaped", "input",
            Arrays.Sorted(("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = MakeShape() }), ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "json" })),
            Arrays.Sorted<ConnectionDefinition>());
        var inputHtml = (await Arrays.Render(input, "input")).Html;
        Assert.Contains("value=\"object\"", inputHtml);
        Assert.Contains("value=\"objects\"", inputHtml);
    }

    [Fact]
    public async Task Adding_removing_renaming_and_retyping_unwired_fields_edit_the_make_node()
    {
        var plain = Pipeline(wired: false, withGet: false);
        var rendered = await Arrays.Render(plain, "make");
        await rendered.Call("AddMakeField", ["make"]);
        Assert.Equal(3, rendered.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields.Length);

        var typed = await Arrays.Render(plain, "make");
        await typed.Call("ChangeMakeFieldType", ["make", "name", "integer", null]);
        Assert.Equal("integer", typed.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields[0].Type);

        var renamed = await Arrays.Render(plain, "make");
        await renamed.Call("RenameMakeField", ["make", "name", "Buyer"]);
        Assert.Equal("Buyer", renamed.Edit()!.Definition.Nodes["make"].ObjectMake!.Fields[0].Name);
    }

    [Fact]
    public async Task Retyping_or_removing_a_wired_field_or_one_a_get_reads_is_refused_as_a_readable_alert_and_leaves_the_definition_alone()
    {
        var wired = await Arrays.Render(Pipeline(withGet: false), "make");
        await wired.Call("ChangeMakeFieldType", ["make", "name", "integer", null]);
        Assert.Null(wired.Edit());
        Assert.Matches("<p role=\"alert\" class=\"vaw-error\">The graph edit is invalid: [^<]*cannot be retyped", Decoded(await wired.Refresh()));

        var removed = await Arrays.Render(Pipeline(withGet: false), "make");
        await removed.Call("RemoveMakeField", ["make", "name"]);
        Assert.Null(removed.Edit());
        var alert = Decoded(await removed.Refresh());
        Assert.Matches("role=\"alert\" class=\"vaw-error\">The graph edit is invalid: [^<]*cannot be removed", alert);
        Assert.DoesNotContain("(Parameter '", alert);

        // The get reads the optional list field; with its pin unwired only the reader blocks the edit.
        var read = Pipeline() with { };
        read = read with { Nodes = read.Nodes.SetItem("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("tags", "array<string>") }) };
        var reader = await Arrays.Render(read, "make");
        await reader.Call("RemoveMakeField", ["make", "tags"]);
        Assert.Null(reader.Edit());
        Assert.Matches("role=\"alert\" class=\"vaw-error\">The graph edit is invalid: [^<]*cannot be removed", Decoded(await reader.Refresh()));
    }

    [Fact]
    public void A_required_field_with_no_wire_is_a_draftable_problem_located_by_the_pin_display_name()
    {
        var definition = Pipeline(wired: false, withGet: false);
        var issue = Assert.Single(WorkflowValidator.Validate(definition), item => item.Code == JsonObjectShapes.MakeMissingPinCode);
        Assert.Equal("Make object · pin Customer name", IssueLocation.Describe(definition, null, issue.Path));
    }

    [Fact]
    public async Task A_get_over_a_make_lists_the_make_fields_by_display_name()
    {
        var html = Decoded((await Arrays.Render(Pipeline(), "get")).Html);
        Assert.Contains("Customer name (string)", html);
        Assert.Contains("Labels (list of string)", html);
    }

    [Fact]
    public async Task A_shaped_json_output_wired_from_a_make_can_copy_the_make_shape()
    {
        var definition = Pipeline(withGet: false, outputType: WorkflowDataTypes.Json);
        var html = Decoded((await Arrays.Render(definition, "output")).Html);
        Assert.DoesNotMatch("<button[^>]*disabled[^>]*>Use the connected shape", html);
        var rendered = await Arrays.Render(definition, "output");
        await rendered.Call("Edit", [(Func<WorkflowDefinition>)(() => GraphEditing.SetOutputShapeFromSource(definition, "output")), null, null, null, null]);
        Assert.Equal(MakeShape().Fields.Select(field => field.Id), rendered.Edit()!.Definition.Nodes["output"].OutputShape!.Fields.Select(field => field.Id));
    }

    [Fact]
    public async Task A_read_only_editor_shows_the_make_fields_without_mutating_controls()
    {
        var html = Decoded((await Arrays.RenderComponent<JsonObjectShapeEditor>(new()
        {
            [nameof(JsonObjectShapeEditor.Fields)] = MakeShape().Fields,
            [nameof(JsonObjectShapeEditor.ReadOnly)] = true,
            [nameof(JsonObjectShapeEditor.AllowObject)] = false
        }, out _)));
        Assert.Contains("Customer name", html);
        Assert.DoesNotContain("Move up, field", html);
        Assert.DoesNotContain(">Add field<", html);
    }
}
