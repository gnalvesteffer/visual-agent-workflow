using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Accessible names of the shared shape editors, from the measured accessibility audit (WCAG 4.1.2, 2.5.3): a control's name never exposes
/// the generated field ID, always carries its field position and display name, and always contains the visible label text.
/// </summary>
public sealed class ShapedEditorAccessibleNamesTests
{
    private static readonly ImmutableArray<JsonObjectFieldShape> Fields =
    [
        new("field-1a2b3c4d5e6f", "Customer name", "string", true),
        new("field-7a8b9c0d1e2f", "Order tags", "array", true) { Element = "integer" },
        new("field-0f1e2d3c4b5a", "", "string", false)
    ];

    private static async Task<string> Render<T>(Dictionary<string, object?> parameters) where T : IComponent
    {
        using var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString());
    }

    private static Task<string> Editor() => Render<JsonObjectShapeEditor>(new() { [nameof(JsonObjectShapeEditor.Fields)] = Fields });

    [Fact]
    public async Task No_control_name_exposes_a_generated_field_id()
    {
        var html = await Editor();
        var names = Regex.Matches(html, "aria-label=\"([^\"]*)\"").Select(match => match.Groups[1].Value).ToArray();
        Assert.NotEmpty(names);
        Assert.DoesNotContain(names, name => name.Contains("field-", StringComparison.Ordinal));
        Assert.Contains("Display name, field 1 Customer name", names);
        Assert.Contains("Type, field 2 Order tags", names);
        Assert.Contains("Item type, field 2 Order tags", names);
        Assert.Contains("Required, field 3", names);
        Assert.Contains("Move up, field 3", names);
        Assert.Contains("Remove, field 1 Customer name", names);
    }

    [Fact]
    public async Task Every_named_button_and_field_contains_its_visible_label()
    {
        var html = await Editor();
        var buttons = Regex.Matches(html, "<button[^>]*aria-label=\"([^\"]*)\"[^>]*>([^<]*)</button>");
        Assert.Equal(9, buttons.Count);
        foreach (Match button in buttons)
            Assert.Contains(button.Groups[2].Value.Trim(), button.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
        // Labelled fields: the wrapping label's own text (Display name, Type, Item type, Required) appears in each name.
        foreach (Match field in Regex.Matches(html, "<label[^>]*>\\s*([A-Za-z ]+?)\\s*<(?:input|select)[^>]*aria-label=\"([^\"]*)\""))
            Assert.Contains(field.Groups[1].Value.Trim(), field.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_output_shape_list_names_its_fields_by_display_name()
    {
        var html = await Render<JsonObjectOutputShapeEditor>(new() { [nameof(JsonObjectOutputShapeEditor.Fields)] = Fields, [nameof(JsonObjectOutputShapeEditor.HasConnectedShape)] = true });
        Assert.Contains("aria-label=\"Output shape fields\"", html);
        Assert.Contains("Replace with the connected shape", html);
    }
}
