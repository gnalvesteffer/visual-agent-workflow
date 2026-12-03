using System.Collections.Immutable;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Studio;
using VisualAgentWorkflow.Studio.Components;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Studio authoring for shaped json function ports (Decision 0082, function-port shapes step 4): the shared port shape controls.</summary>
public sealed class ShapedFunctionPortEditorRenderingTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    internal static JsonObjectShape Shape() => new([new("quantity", "Units", "integer", true), new("note", "Note", "string", false)]);

    internal static GraphFunctionDefinition Passthrough(bool outputShaped = true) => new(
        "order.passthrough", 1, "Pass order", "Returns the order unchanged.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = Shape() })),
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = outputShaped ? Shape() : null })),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order", OutputDataType = WorkflowDataTypes.Json }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order", InputDataType = WorkflowDataTypes.Json })),
        Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))));

    private static async Task<string> Render(GraphFunctionDefinition function, string portId, bool isInput)
    {
        using var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<FunctionPortShape>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(FunctionPortShape.Function)] = function,
                [nameof(FunctionPortShape.PortId)] = portId,
                [nameof(FunctionPortShape.IsInput)] = isInput,
                [nameof(FunctionPortShape.EditShape)] = EventCallback.Factory.Create<Func<GraphFunctionDefinition, GraphFunctionDefinition>>(new object(), _ => { })
            }));
            return output.ToHtmlString();
        });
    }

    [Fact]
    public async Task A_shaped_input_port_shows_the_shared_field_controls_with_port_scoped_focus_targets()
    {
        var html = await Render(Passthrough(), "order", isInput: true);
        Assert.Contains("Object shape (2 of 32 fields)", html);
        Assert.Contains("Display name for field quantity", html);
        Assert.Contains("Field note is required", html);
        Assert.Contains("data-shape-control=\"in:order:add\"", html);
        Assert.Contains("data-shape-control=\"in:order:remove:note\"", html);
        Assert.Contains("new content hash", html);
    }

    [Fact]
    public async Task A_json_input_port_without_fields_asks_for_a_shape()
    {
        var function = Passthrough();
        function = function with { Inputs = function.Inputs.SetItem("order", new("Order", WorkflowDataTypes.Json)) };
        var html = await Render(function, "order", isInput: true);
        Assert.Contains("Declare object shape", html);
        Assert.Contains("needs a shape", html);
    }

    [Fact]
    public async Task A_json_output_port_offers_the_connected_shape_and_lists_a_declared_one()
    {
        var plain = await Render(Passthrough(outputShaped: false), "order", isInput: false);
        Assert.Contains("Use the connected shape", plain);
        Assert.DoesNotContain("Remove output shape", plain);
        Assert.Matches("<button[^>]*data-shape-control=\"out:order:output-copy\"", plain);
        var declared = await Render(Passthrough(), "order", isInput: false);
        Assert.Contains("Replace with the connected shape", declared);
        Assert.Contains("Remove output shape", declared);
        Assert.Contains("<code>quantity</code>", declared);
    }

    [Fact]
    public async Task An_unwired_json_output_explains_how_to_get_a_shape_and_keeps_a_focus_target()
    {
        var function = Passthrough(outputShaped: false);
        function = function with { Connections = function.Connections.Clear() };
        var html = await Render(function, "order", isInput: false);
        Assert.Contains("Wire this Output directly from a shaped JSON input", html);
        Assert.Matches("<p[^>]*data-shape-control=\"out:order:output-copy\"", html);
    }

    [Fact]
    public async Task Ports_that_are_not_json_render_no_shape_controls()
    {
        var function = Passthrough();
        function = function with { Inputs = function.Inputs.SetItem("order", new("Order", "string")) };
        Assert.DoesNotContain("vaw-object-shape", await Render(function, "order", isInput: true));
    }

    [Fact]
    public async Task The_project_function_editor_renders_the_shape_controls_for_each_json_port_it_loads()
    {
        var directory = Path.Combine(Path.GetTempPath(), "vaw-shaped-editor-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, StudioProjectSourceArchive.ManifestFileName),
                """{"formatVersion":"1.0","projectId":"project-shaped","projectName":"Shaped","files":[]}""");
            var catalog = new StudioFolderGraphFunctionCatalog(directory);
            var manifestHash = StudioProjectSourceArchive.ComputeManifestHash(StudioProjectSourceDirectory.Read(directory).Manifest);
            var asset = catalog.SaveNewVersion(Passthrough(), "Orders", manifestHash);
            using var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
            await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var output = await renderer.RenderComponentAsync<ProjectGraphFunctionEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(ProjectGraphFunctionEditor.Source)] = catalog,
                    [nameof(ProjectGraphFunctionEditor.ExpectedManifestHash)] = StudioProjectSourceArchive.ComputeManifestHash(StudioProjectSourceDirectory.Read(directory).Manifest),
                    [nameof(ProjectGraphFunctionEditor.Asset)] = asset
                }));
                return output.ToHtmlString();
            });
            // The port ID must reach the shared component (a literal attribute value once silently rendered nothing).
            Assert.Contains("data-shape-control=\"in:order:add\"", html);
            Assert.Contains("data-shape-control=\"out:order:output-copy\"", html);
            Assert.Contains("JSON object", html);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
