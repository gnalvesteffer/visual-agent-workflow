using System.Collections.Immutable;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Studio;
using VisualAgentWorkflow.Studio.Components;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Studio authoring of a Make object inside a function body (Decision 0082, 2026-12-05): inspector, palette, node text and Problems location.</summary>
public sealed class FunctionBodyMakeEditorRenderingTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static JsonObjectShape Shape() => new([new("name", "Full name", "string", true), new("qty", "Quantity", "integer", true), new("tags", "Tags", "array", false) { Element = "string" }]);

    private static GraphFunctionDefinition Function(bool wireQty = true) => new(
        "person.make", 1, "Make person", "Assembles a person.",
        Sorted(("name", new GraphFunctionPort("Name", "string")), ("qty", new GraphFunctionPort("Qty", "integer"))),
        Sorted(("person", new GraphFunctionPort("Person", WorkflowDataTypes.Json) { Shape = Shape() })),
        Sorted(
            ("in-name", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "name", OutputDataType = "string" }),
            ("in-qty", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "qty", OutputDataType = "integer" }),
            ("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = Shape() }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "person", InputDataType = WorkflowDataTypes.Json })),
        Sorted(
            ("w-name", new ConnectionDefinition(new("in-name", "out"), new("make", "name"), "data")),
            ("w-qty", new ConnectionDefinition(new("in-qty", "out"), new("make", "qty"), "data")),
            ("w-out", new ConnectionDefinition(new("make", "out"), new("output", "in"), "data")))
            .RemoveRange(wireQty ? [] : ["w-qty"]));

    private static async Task<string> Render<TComponent>(Dictionary<string, object?> parameters) where TComponent : IComponent
    {
        using var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<TComponent>(ParameterView.FromDictionary(parameters))).ToHtmlString());
    }

    [Fact]
    public async Task The_make_inspector_offers_scalar_and_list_fields_but_no_nested_object_kind_and_names_the_output_step()
    {
        var html = await Render<FunctionMakeInspector>(new()
        {
            [nameof(FunctionMakeInspector.Function)] = Function(),
            [nameof(FunctionMakeInspector.NodeId)] = "make",
            [nameof(FunctionMakeInspector.EditFunction)] = EventCallback.Factory.Create<Func<GraphFunctionDefinition, GraphFunctionDefinition>>(new object(), _ => { })
        });
        Assert.Contains("data-shape-control=\"fmake:make:add\"", html);
        Assert.Contains("data-shape-control=\"fmake:make:remove:qty\"", html);
        Assert.Contains("Display name, field 2 Quantity", html);
        Assert.Contains("<option value=\"string\">Text</option>", html);
        Assert.Contains(">List</option>", html);
        Assert.DoesNotContain(">Object</option>", html);
        Assert.DoesNotContain("List of objects", html);
        Assert.Contains("connected shape", html);
    }

    [Fact]
    public async Task The_project_function_editor_offers_make_object_and_labels_its_pins_by_field_display_name()
    {
        var directory = Path.Combine(Path.GetTempPath(), "vaw-body-make-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, StudioProjectSourceArchive.ManifestFileName), """{"formatVersion":"1.0","projectId":"project-make","projectName":"Make","files":[]}""");
            var catalog = new StudioFolderGraphFunctionCatalog(directory);
            var manifestHash = StudioProjectSourceArchive.ComputeManifestHash(StudioProjectSourceDirectory.Read(directory).Manifest);
            var asset = catalog.SaveNewVersion(Function(), "People", manifestHash);
            var html = await Render<ProjectGraphFunctionEditor>(new()
            {
                [nameof(ProjectGraphFunctionEditor.Source)] = catalog,
                [nameof(ProjectGraphFunctionEditor.ExpectedManifestHash)] = StudioProjectSourceArchive.ComputeManifestHash(StudioProjectSourceDirectory.Read(directory).Manifest),
                [nameof(ProjectGraphFunctionEditor.Asset)] = asset
            });
            Assert.Contains(">Make object</button>", html);
            // Pins are labeled by the field display names, not the generated IDs.
            Assert.Contains("Make object, input pin Quantity, integer", html);
            Assert.Contains("Make object, input pin Tags, array&lt;string&gt;", html);
            Assert.DoesNotContain("Resolve these issues", html);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void A_function_problem_on_a_make_pin_is_located_by_the_node_and_the_field_display_name_not_the_generated_path()
    {
        var function = Function(wireQty: false);
        var issue = Assert.Single(GraphFunctionJson.Validate(function, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true),
            candidate => candidate.Code == "object.make.pin.missing");
        var draft = new WorkflowDefinition(WorkflowSchemaVersions.PureGraphFunctions, "function-editor", "make", function.Nodes, function.Connections);
        Assert.Equal("Make object · pin Quantity", IssueLocation.DescribeFunctionIssue(draft, null, issue.Path));
        Assert.Equal("graphFunction.definition.outputs.person", IssueLocation.DescribeFunctionIssue(draft, null, "graphFunction.definition.outputs.person"));
    }
    [Fact]
    public void A_function_problem_message_names_the_make_field_by_its_display_name_not_the_generated_id()
    {
        var function = Function(wireQty: false);
        var issue = Assert.Single(GraphFunctionJson.Validate(function, allowNumber: true, allowNumberAdd: true, allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true),
            candidate => candidate.Code == "object.make.pin.missing");
        var draft = new WorkflowDefinition(WorkflowSchemaVersions.PureGraphFunctions, "function-editor", "make", function.Nodes, function.Connections);
        var generated = issue.Path[(issue.Path.LastIndexOf('.') + 1)..];
        Assert.Contains(generated, issue.Message, StringComparison.Ordinal);

        var message = IssueLocation.DescribeFunctionIssueMessage(draft, issue.Path, issue.Message);

        Assert.DoesNotContain(generated, message, StringComparison.Ordinal);
        Assert.Contains("'Quantity'", message, StringComparison.Ordinal);
        Assert.Equal("The required field is unaffected", IssueLocation.DescribeFunctionIssueMessage(draft, "graphFunction.definition.outputs.person", "The required field is unaffected"));
    }
}
