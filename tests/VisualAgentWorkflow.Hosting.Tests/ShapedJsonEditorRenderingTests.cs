using System.Collections.Immutable;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Rendered Studio authoring for the shaped json Input and core.object.get (Decision 0082 authoring slice).</summary>
public sealed class ShapedJsonEditorRenderingTests
{
    private static WorkflowDefinition Definition(bool shaped = true) => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "shape", "input",
        ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0")
            {
                InputDataType = "json",
                InputShape = shaped ? new JsonObjectShape([new("name", "Name", "string", true), new("age", "Age", "integer", false)]) : null
            })
            .Add("get", new(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("age", "integer") })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "integer" }),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("a", new(new("input", "out"), new("get", "in"), "data"))
            .Add("b", new(new("get", "out"), new("output", "in"), "data")))
    {
        ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("x", new(new("input", "then"), new("output", "execute"), "execution"))
    };

    private static async Task<string> RenderSelected(WorkflowDefinition definition, string selected, bool readOnly = false)
    {
        using var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        WorkflowEditor? editor = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowEditor>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?>
                {
                    [nameof(WorkflowEditor.Definition)] = definition,
                    [nameof(WorkflowEditor.ReadOnly)] = readOnly
                },
                ["Capture"] = (Action<WorkflowEditor>)(component => editor = component)
            })));
        await root.QuiescenceTask;
        await renderer.Dispatcher.InvokeAsync(async () =>
            await (Task)typeof(WorkflowEditor).GetMethod("SelectNode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [selected])!);
        await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null));
        return await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
    }

    [Fact]
    public async Task The_library_offers_object_get_and_the_canvas_labels_it()
    {
        var html = await RenderSelected(Definition(), "input");
        Assert.Contains($"data-node-key=\"{NodeTypes.ObjectGet}\"", html);
        Assert.Contains("Get object field", html);
    }

    [Fact]
    public async Task A_shaped_input_inspector_lists_each_field_with_its_stable_id_and_ordered_controls()
    {
        var html = await RenderSelected(Definition(), "input");
        Assert.Contains("Object shape (2 of 32 fields)", html);
        foreach (var label in new[] { "Display name, field 1 Name", "Type, field 2 Age", "Required, field 2 Age", "Move down, field 1 Name", "Remove, field 2 Age" })
            Assert.Contains(label, html);
        Assert.Contains("<code>name</code>", html);
        Assert.Contains("Add field", html);
        var firstUp = html[html.IndexOf("Move up, field 1 Name", StringComparison.Ordinal)..];
        Assert.StartsWith("Move up, field 1 Name\" disabled", firstUp[..Math.Min(firstUp.Length, 40)]);
    }

    [Fact]
    public async Task A_plain_json_input_offers_to_declare_a_shape()
    {
        var html = await RenderSelected(Definition(shaped: false), "input");
        Assert.Contains("Declare object shape", html);
        Assert.DoesNotContain("Display name, field", html);
    }

    [Fact]
    public async Task A_read_only_editor_shows_the_shape_without_mutating_controls()
    {
        var html = await RenderSelected(Definition(), "input", readOnly: true);
        Assert.DoesNotContain("Move up, field", html);
        Assert.DoesNotContain("Declare object shape", html);
        Assert.DoesNotContain(">Add field<", html);
    }

    [Fact]
    public async Task The_object_get_inspector_picks_the_field_from_the_connected_shape()
    {
        var html = await RenderSelected(Definition(), "get");
        Assert.Contains("Field to read for get", html);
        Assert.Contains("Name (string)", html);
        Assert.Contains("Age (integer)", html);
        Assert.Contains("Outputs integer", html);
        Assert.Contains("optional", html);
    }

    private static WorkflowDefinition ShapedPassThrough(bool outputShaped)
    {
        var shape = new JsonObjectShape([new("name", "Name", "string", true), new("age", "Age", "integer", false)]);
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "pass", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = shape })
                .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = outputShaped ? shape : null }),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("a", new(new("input", "out"), new("output", "in"), "data")))
        { ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("x", new(new("input", "then"), new("output", "execute"), "execution")) };
    }

    [Fact]
    public async Task A_json_output_inspector_offers_the_connected_shape_and_lists_a_declared_one()
    {
        var plain = await RenderSelected(ShapedPassThrough(outputShaped: false), "output");
        Assert.Contains("Output shape (0 of 32 fields)", plain);
        Assert.Contains("Use the connected shape", plain);
        Assert.DoesNotContain("Remove output shape", plain);
        var declared = await RenderSelected(ShapedPassThrough(outputShaped: true), "output");
        Assert.Contains("Output shape (2 of 32 fields)", declared);
        Assert.Contains("<code>name</code>", declared);
        Assert.Contains("Replace with the connected shape", declared);
        Assert.Contains("Remove output shape", declared);
    }

    [Fact]
    public async Task Removing_an_output_shape_has_a_focus_target_that_survives_the_removed_button()
    {
        var declared = await RenderSelected(ShapedPassThrough(outputShaped: true), "output");
        Assert.Matches("<button[^>]*data-shape-control=\"output-copy\"[^>]*>Replace with the connected shape", declared);
        var definition = ShapedPassThrough(outputShaped: true);
        definition = definition with { Nodes = definition.Nodes.SetItem("input", definition.Nodes["input"] with { InputShape = null }) };
        var unsourced = await RenderSelected(definition, "output");
        Assert.Matches("<p[^>]*tabindex=\"-1\"[^>]*data-shape-control=\"output-copy\"|<p[^>]*data-shape-control=\"output-copy\"[^>]*tabindex=\"-1\"", unsourced);
        // A disabled button cannot take focus and used to match first, so focus fell to the page body after Remove output shape.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(unsourced, "data-shape-control=\"output-copy\""));
    }

    [Fact]
    public async Task A_json_output_without_a_shaped_source_cannot_copy_a_shape_and_says_how()
    {
        var definition = ShapedPassThrough(outputShaped: false);
        definition = definition with { Nodes = definition.Nodes.SetItem("input", definition.Nodes["input"] with { InputShape = null }) };
        var html = await RenderSelected(definition, "output");
        Assert.Contains("Wire this Output from a shaped JSON Input", html);
        Assert.Matches("<button[^>]*disabled[^>]*>Use the connected shape", html);
    }

    [Fact]
    public async Task A_read_only_editor_shows_no_output_shape_controls()
    {
        var html = await RenderSelected(ShapedPassThrough(outputShaped: true), "output", readOnly: true);
        Assert.DoesNotContain("Remove output shape", html);
        Assert.DoesNotContain("Use the connected shape", html);
    }

    [Fact]
    public async Task An_unconnected_object_get_explains_how_to_connect_instead_of_offering_fields()
    {
        var definition = Definition();
        definition = definition with { Connections = definition.Connections.Remove("a") };
        var html = await RenderSelected(definition, "get");
        Assert.DoesNotContain("Field to read for get", html);
        Assert.Contains("Wire the", html);
    }

    [Fact]
    public async Task A_rejected_inspector_edit_recreates_the_inspector_controls_so_they_show_the_stored_value()
    {
        var definition = Definition();
        definition = definition with { Nodes = definition.Nodes.Add("length", new(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = WorkflowDataTypes.String }) };
        using var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        WorkflowEditor? editor = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowEditor>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?> { [nameof(WorkflowEditor.Definition)] = definition },
                ["Capture"] = (Action<WorkflowEditor>)(component => editor = component)
            })));
        await root.QuiescenceTask;
        var counter = typeof(WorkflowEditor).GetField("rejectedEdits", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await (Task)typeof(WorkflowEditor).GetMethod("SelectNode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, ["length"])!;
            await (Task)typeof(WorkflowEditor).GetMethod("ChangeArrayElementType", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(editor, ["length", new ChangeEventArgs { Value = "not-a-type" }])!;
        });
        Assert.Equal(1, counter.GetValue(editor));
        await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null));
        var html = await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        Assert.Contains("The graph edit is invalid", html);
        Assert.Contains("Array element type for length", html);
    }

    private static WorkflowDefinition FunctionCaller(JsonObjectShape? inputShape)
    {
        var function = ShapedFunctionPortEditorRenderingTests.Passthrough();
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "caller", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = inputShape })
                .Add("call", new(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) })
                .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = inputShape }),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("a", new(new("input", "out"), new("call", "order"), "data"))
                .Add("b", new(new("call", "order"), new("output", "in"), "data")))
        { ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("x", new(new("input", "then"), new("output", "execute"), "execution")) };
    }

    [Fact]
    public async Task An_input_wired_to_a_shaped_function_call_offers_to_adopt_the_shape_the_call_requires()
    {
        var html = await RenderSelected(FunctionCaller(inputShape: null), "input");
        Assert.Contains("Use the shape the connected call requires", html);
        Assert.Contains("data-shape-control=\"adopt\"", html);
        var matching = await RenderSelected(FunctionCaller(ShapedFunctionPortEditorRenderingTests.Shape()), "input");
        Assert.DoesNotContain("Use the shape the connected call requires", matching);
    }

    [Fact]
    public async Task The_function_call_inspector_lists_each_port_shape_read_only()
    {
        var html = await RenderSelected(FunctionCaller(ShapedFunctionPortEditorRenderingTests.Shape()), "call");
        Assert.Contains("JSON object", html);
        Assert.Contains("Shape of input Order", html);
        Assert.Contains("Shape of output Order", html);
        Assert.Contains("<code>quantity</code>", html);
        Assert.Contains("read-only here", html);
        Assert.DoesNotContain("Display name, field", html);
    }

    [Fact]
    public async Task The_function_call_inspector_headings_follow_the_node_title_without_skipping_a_level()
    {
        // The selected node's title is an h3: the Inputs/Outputs lists below it are h4, never h5 (WCAG 1.3.1 heading order, measured in the browser audit).
        var html = await RenderSelected(FunctionCaller(ShapedFunctionPortEditorRenderingTests.Shape()), "call");
        Assert.Contains("<h4>Inputs</h4>", html);
        Assert.Contains("<h4>Outputs</h4>", html);
        Assert.DoesNotContain("<h5", html);
    }

    [Fact]
    public async Task The_sequence_output_buttons_are_named_with_their_visible_labels_first()
    {
        // WCAG 2.5.3: the accessible name contains the visible text ("Move up", "Remove"), then says which output it applies to.
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "sequence", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0"))
                .Add("sequence", new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) })
                .Add("output", new(NodeTypes.Output, "1.0.0")),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("a", new(new("input", "then"), new("sequence", "execute"), "execution"))
                .Add("b", new(new("sequence", "then.first"), new("output", "execute"), "execution"))
        };
        var html = await RenderSelected(definition, "sequence");
        foreach (var label in new[] { "Move up, Sequence output first", "Move down, Sequence output second", "Remove, Sequence output first", "Add output to Sequence" })
            Assert.Contains($"aria-label=\"{label}\"", html);
    }
}
