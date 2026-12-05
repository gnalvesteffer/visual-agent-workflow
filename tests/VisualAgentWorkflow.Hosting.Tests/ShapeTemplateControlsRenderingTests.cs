using System.Collections.Immutable;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Studio.Components;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Decision 0082, "Records first slice": the labelled, keyboard-operable template controls beside the shared shape editors.</summary>
public sealed class ShapeTemplateControlsRenderingTests
{
    private sealed class FakeCatalog(params ShapeTemplate[] templates) : IShapeTemplateCatalog
    {
        public IReadOnlyList<ShapeTemplate> List() => templates;
        public ShapeTemplate Save(string name, JsonObjectShape shape) => new("new", name, shape);
        public bool Delete(string id) => true;
    }

    private static readonly ShapeTemplate Order = new("shape-1", "Order intake", ShapedFunctionPortEditorRenderingTests.Shape());

    private static async Task<string> RenderPort(IShapeTemplateCatalog? catalog, bool isInput = true)
    {
        using var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<FunctionPortShape>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(FunctionPortShape.Function)] = ShapedFunctionPortEditorRenderingTests.Passthrough(),
            [nameof(FunctionPortShape.PortId)] = "order",
            [nameof(FunctionPortShape.IsInput)] = isInput,
            [nameof(FunctionPortShape.ShapeTemplates)] = catalog,
            [nameof(FunctionPortShape.EditShape)] = EventCallback.Factory.Create<Func<GraphFunctionDefinition, GraphFunctionDefinition>>(new object(), _ => { })
        }))).ToHtmlString());
    }

    [Fact]
    public async Task An_input_port_with_a_catalog_offers_labelled_insert_save_and_delete_controls_scoped_to_the_port()
    {
        var html = await RenderPort(new FakeCatalog(Order));
        Assert.Contains("Shape templates", html);
        Assert.Contains("aria-label=\"Shape template for input port order\"", html);
        Assert.Contains("aria-label=\"Insert shape from the chosen template into input port order\"", html);
        Assert.Contains("aria-label=\"Delete the chosen shape template\"", html);
        Assert.Contains("aria-label=\"Name for a new shape template from input port order\"", html);
        Assert.Contains("data-shape-control=\"in:order:tpl-insert\"", html);
        Assert.Contains("data-shape-control=\"in:order:tpl-save\"", html);
        Assert.Contains("Order intake", html);
        Assert.Contains("not a record type", html);
        Assert.DoesNotContain("type=\"submit\"", html);
    }

    [Fact]
    public async Task Without_a_catalog_or_on_an_output_port_no_template_controls_render()
    {
        Assert.DoesNotContain("Shape templates", await RenderPort(null));
        Assert.DoesNotContain("Shape templates", await RenderPort(new FakeCatalog(Order), isInput: false));
    }

    [Fact]
    public async Task An_unreadable_library_shows_an_alert_and_leaves_the_editor_usable()
    {
        var html = await RenderPort(new ThrowingCatalog());
        Assert.Contains("role=\"alert\"", html);
        Assert.Contains("cannot be read", html);
        Assert.Contains("Object shape (2 of 32 fields)", html);
    }

    private sealed class ThrowingCatalog : IShapeTemplateCatalog
    {
        public IReadOnlyList<ShapeTemplate> List() => throw new InvalidDataException("The file is broken.");
        public ShapeTemplate Save(string name, JsonObjectShape shape) => throw new InvalidDataException("no");
        public bool Delete(string id) => throw new InvalidDataException("no");
    }
}
