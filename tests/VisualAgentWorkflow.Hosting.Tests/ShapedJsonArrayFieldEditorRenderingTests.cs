using System.Collections.Immutable;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Studio;
using VisualAgentWorkflow.Studio.Components;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Studio authoring for list (array) fields in shapes (Decision 0082, array increment A): one shared editor, Input, function port, summaries and Get object field.</summary>
public sealed class ShapedJsonArrayFieldEditorRenderingTests
{
    internal static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static JsonObjectShape Basket() => new([new("name", "Name", "string", true), new("tags", "Tags", "array", true) { Element = "integer" }]);

    /// <summary>Input(shaped, list field) → Get object field → Array length → Output; <paramref name="configured"/> false leaves the get unconfigured.</summary>
    private static WorkflowDefinition Pipeline(bool configured = true) => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "basket", "input",
        Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Basket() }),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = configured ? new("tags", "array<integer>") : new("name", "string") }),
            ("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "integer" }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "integer" })),
        Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("get", "in"), "data")),
            ("b", new ConnectionDefinition(new("get", "out"), new("length", "in"), "data")),
            ("c", new ConnectionDefinition(new("length", "out"), new("output", "in"), "data"))))
    { ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution"))) };

    internal static ServiceProvider Services() => new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();

    internal sealed record Rendered(string Html, WorkflowEditor Editor, Func<WorkflowGraphEdit?> Edit, Func<Task<string>> Refresh, Func<string, object?[], Task> Call);

    internal static async Task<Rendered> Render(WorkflowDefinition definition, string selected)
    {
        var services = Services();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        WorkflowEditor? editor = null;
        WorkflowGraphEdit? edit = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowEditor>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?>
                {
                    [nameof(WorkflowEditor.Definition)] = definition,
                    [nameof(WorkflowEditor.GraphEdited)] = EventCallback.Factory.Create<WorkflowGraphEdit>(new object(), value => edit = value)
                },
                ["Capture"] = (Action<WorkflowEditor>)(component => editor = component)
            })));
        await root.QuiescenceTask;
        await renderer.Dispatcher.InvokeAsync(async () =>
            await (Task)typeof(WorkflowEditor).GetMethod("SelectNode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [selected])!);
        async Task<string> Html()
        {
            await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null));
            return await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        }
        Task Call(string method, object?[] args) => renderer.Dispatcher.InvokeAsync(async () =>
            await (Task)typeof(WorkflowEditor).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, args)!);
        return new(await Html(), editor!, () => edit, Html, Call);
    }

    internal static Task<string> RenderComponent<T>(Dictionary<string, object?> parameters, out Func<T> instance) where T : ComponentBase
    {
        T? captured = null;
        instance = () => captured!;
        var services = Services();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<T>>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = parameters,
                ["Capture"] = (Action<T>)(component => captured = component)
            }));
            await root.QuiescenceTask;
            return root.ToHtmlString();
        });
    }

    [Fact]
    public async Task The_shaped_input_editor_offers_a_list_kind_and_an_item_type_only_on_list_fields()
    {
        var html = (await Render(Pipeline(), "input")).Html;
        Assert.Contains("aria-label=\"Type, field 2 Tags\"", html);
        Assert.Matches("<option value=\"array\">List</option>", html);
        Assert.Contains("aria-label=\"Item type, field 2 Tags\"", html);
        Assert.DoesNotContain("Item type, field 1", html);
        foreach (var label in new[] { "Text", "Integer", "Number", "Boolean" }) Assert.Contains($">{label}</option>", html);
    }

    [Fact]
    public async Task Switching_kind_and_item_type_map_to_the_core_type_and_element()
    {
        var tags = Basket().Fields[1];
        var name = Basket().Fields[0];
        Assert.Equal(("array", "string"), JsonObjectFieldKinds.ChangeKind(name, "array"));
        Assert.Equal(("array", "integer"), JsonObjectFieldKinds.ChangeKind(tags, "array"));
        Assert.Equal(("boolean", (string?)null), JsonObjectFieldKinds.ChangeKind(tags, "boolean"));
        Assert.Equal(("array", "number"), JsonObjectFieldKinds.ChangeElement("number"));
        Assert.Equal("list of integer", JsonObjectFieldKinds.Describe(tags));
        Assert.Equal("string", JsonObjectFieldKinds.Describe(name));

        // The component reports the same pairs through its one ChangeType callback.
        var changes = new List<(ImmutableArray<string> Path, string Type, string? Element)>();
        await RenderComponent<JsonObjectShapeEditor>(new()
        {
            [nameof(JsonObjectShapeEditor.Fields)] = Basket().Fields,
            [nameof(JsonObjectShapeEditor.ChangeType)] = EventCallback.Factory.Create<(ImmutableArray<string> Path, string Type, string? Element)>(new object(), change => changes.Add(change))
        }, out var editor);
        await Task.Run(async () =>
        {
            await (Task)typeof(JsonObjectShapeEditor).GetMethod("ChangeKind", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor(), [ImmutableArray.Create(name.Id), name, "array"])!;
            await (Task)typeof(JsonObjectShapeEditor).GetMethod("ChangeElement", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor(), [ImmutableArray.Create(tags.Id), "boolean"])!;
            await (Task)typeof(JsonObjectShapeEditor).GetMethod("ChangeKind", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor(), [ImmutableArray.Create(tags.Id), tags, "string"])!;
        });
        Assert.Equal([("name", "array", "string"), ("tags", "array", "boolean"), ("tags", "string", null)], changes.Select(change => (string.Join('/', change.Path), change.Type, change.Element)));
    }

    [Fact]
    public async Task Adding_a_field_then_making_it_a_list_edits_the_shaped_input()
    {
        var plain = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "plain", "input",
            Sorted(("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json" }), ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "json" })),
            Sorted(("a", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))))
        { ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution"))) };
        var added = GraphEditing.AddInputShapeField(plain, "input");
        var field = added.Nodes["input"].InputShape!.Fields[0];
        var rendered = await Render(added, "input");
        await rendered.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create(field.Id), "array", (string?)"boolean")]);
        var edited = rendered.Edit()!.Definition.Nodes["input"].InputShape!.Fields[0];
        Assert.Equal(("array", "boolean"), (edited.Type, edited.Element));
        Assert.Contains("Item type, field 1", (await Render(rendered.Edit()!.Definition, "input")).Html);

        // Back to a scalar clears the element, and an element change on a list updates only the element.
        var element = rendered.Edit()!.Definition;
        var again = await Render(element, "input");
        await again.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create(field.Id), "array", (string?)"number")]);
        Assert.Equal("number", again.Edit()!.Definition.Nodes["input"].InputShape!.Fields[0].Element);
        await again.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create(field.Id), "integer", (string?)null)]);
        var scalar = again.Edit()!.Definition.Nodes["input"].InputShape!.Fields[0];
        Assert.Equal(("integer", (string?)null), (scalar.Type, scalar.Element));
    }

    [Fact]
    public async Task A_field_a_get_reads_cannot_change_kind_or_item_type_and_the_refusal_reads_plainly()
    {
        var rendered = await Render(Pipeline(), "input");
        await rendered.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create("tags"), "array", (string?)"string")]);
        Assert.Null(rendered.Edit());
        var html = await rendered.Refresh();
        Assert.Contains("The graph edit is invalid", html);
        Assert.Contains("Field &#x27;tags&#x27; cannot be retyped while get reads it", html);
        Assert.DoesNotContain("(Parameter '", html);

        var toScalar = await Render(Pipeline(), "input");
        await toScalar.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create("tags"), "string", (string?)null)]);
        Assert.Null(toScalar.Edit());

        // Choosing the type it already has is not a retype.
        var same = await Render(Pipeline(), "input");
        await same.Call("ChangeInputShapeFieldType", ["input", (ImmutableArray.Create("tags"), "array", (string?)"integer")]);
        Assert.NotNull(same.Edit());
    }

    [Fact]
    public async Task The_get_object_field_inspector_offers_list_fields_and_derives_the_array_wire_type_into_array_length()
    {
        // A fresh Get reads the Input's text field and feeds nothing yet; the author then picks the list field.
        var fresh = Pipeline() with
        {
            Nodes = Pipeline().Nodes.Remove("length").SetItem("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("name", "string") })
                .SetItem("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "string" }),
            Connections = Sorted(("a", new ConnectionDefinition(new("input", "out"), new("get", "in"), "data")), ("c", new ConnectionDefinition(new("get", "out"), new("output", "in"), "data")))
        };
        Assert.Empty(WorkflowValidator.Validate(fresh));
        var rendered = await Render(fresh, "get");
        Assert.Contains("Tags (list of integer)", rendered.Html);
        Assert.Contains("Outputs string", rendered.Html);
        // Choosing the list field would break the text Output, so the unwired draft is built from a Get that feeds no consumer.
        var unwired = fresh with { Connections = fresh.Connections.Remove("c"), Nodes = fresh.Nodes.SetItem("output", fresh.Nodes["output"] with { OutputDataType = null }) };
        var selecting = await Render(unwired, "get");
        await selecting.Call("SelectObjectGetLeaf", ["get", "tags"]);
        Assert.True(selecting.Edit() is not null, await selecting.Refresh());
        var configured = selecting.Edit()!.Definition;
        Assert.Equal(new ObjectGetConfiguration("tags", "array<integer>"), configured.Nodes["get"].ObjectGet);

        // Wired into Array length (integer elements) and an integer Output, the whole graph is valid.
        var wired = Pipeline();
        Assert.Equal(configured.Nodes["get"].ObjectGet, wired.Nodes["get"].ObjectGet);
        Assert.Empty(WorkflowValidator.Validate(wired));
        var html = (await Render(wired, "get")).Html;
        Assert.Contains("Outputs list of integer (wire type array&lt;integer&gt;)", html);
    }

    [Fact]
    public async Task The_read_only_summaries_name_list_fields()
    {
        var summary = await RenderComponent<JsonObjectShapeSummary>(new() { [nameof(JsonObjectShapeSummary.Fields)] = Basket().Fields }, out _);
        Assert.Contains("Tags · list of integer", summary);
        Assert.Contains("Name · string", summary);
        var output = await RenderComponent<JsonObjectOutputShapeEditor>(new() { [nameof(JsonObjectOutputShapeEditor.Fields)] = Basket().Fields }, out _);
        Assert.Contains("Tags · list of integer", output);
    }

    [Fact]
    public async Task The_call_site_inspector_lists_a_list_field_of_a_function_port()
    {
        var function = TagsFunction();
        var caller = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "caller", "input",
            Sorted(
                ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = TagsShape() }),
                ("call", new NodeDefinition(NodeTypes.FunctionCall, "1.0.0") { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) }),
                ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = TagsShape() })),
            Sorted(
                ("a", new ConnectionDefinition(new("input", "out"), new("call", "order"), "data")),
                ("b", new ConnectionDefinition(new("call", "order"), new("output", "in"), "data"))))
        { ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution"))) };
        var html = (await Render(caller, "call")).Html;
        Assert.Contains("Shape of input Order", html);
        Assert.Contains("Tags · list of string", html);
    }

    private static JsonObjectShape TagsShape() => new([new("tags", "Tags", "array", true) { Element = "string" }]);

    private static GraphFunctionDefinition TagsFunction(bool reader = false)
    {
        var nodes = Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order", OutputDataType = WorkflowDataTypes.Json }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order", InputDataType = WorkflowDataTypes.Json }));
        var wires = Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data")));
        if (reader)
        {
            nodes = nodes.Add("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("tags", "array<string>") })
                .Add("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "string" })
                .Add("count", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "count" });
            wires = wires.Add("w1", new(new("input", "out"), new("get", "in"), "data")).Add("w2", new(new("get", "out"), new("length", "in"), "data"))
                .Add("w3", new(new("length", "out"), new("count", "in"), "data"));
        }
        var outputs = Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = TagsShape() }));
        if (reader) outputs = outputs.Add("count", new("Count", WorkflowDataTypes.Integer));
        return new("order.tags", 1, "Tags", "Counts tags.", Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = TagsShape() })), outputs, nodes, wires);
    }

    internal static async Task<string> RenderPort(GraphFunctionDefinition function, bool isInput)
    {
        var edits = new List<Func<GraphFunctionDefinition, GraphFunctionDefinition>>();
        return await RenderComponent<FunctionPortShape>(new()
        {
            [nameof(FunctionPortShape.Function)] = function,
            [nameof(FunctionPortShape.PortId)] = "order",
            [nameof(FunctionPortShape.IsInput)] = isInput,
            [nameof(FunctionPortShape.EditShape)] = EventCallback.Factory.Create<Func<GraphFunctionDefinition, GraphFunctionDefinition>>(new object(), edits.Add)
        }, out _);
    }

    [Fact]
    public async Task A_function_input_port_shares_the_list_controls_with_port_scoped_focus_targets()
    {
        var html = await RenderPort(TagsFunction(), isInput: true);
        Assert.Contains("aria-label=\"Item type, field 1 Tags\"", html);
        Assert.Contains("data-shape-control=\"in:order:remove:tags\"", html);
        Assert.Contains("data-shape-control=\"in:order:add\"", html);
        var output = await RenderPort(TagsFunction(), isInput: false);
        Assert.Contains("Tags · list of string", output);
    }

    [Fact]
    public void The_function_port_edit_retypes_a_list_field_and_refuses_while_a_body_get_reads_it()
    {
        var free = GraphFunctionShapeEditing.SetFieldType(TagsFunction(), "order", "tags", "array", "boolean");
        Assert.Equal("boolean", free.Inputs["order"].Shape!.Fields[0].Element);
        var refused = Assert.Throws<ArgumentException>(() => GraphFunctionShapeEditing.SetFieldType(TagsFunction(reader: true), "order", "tags", "array", "integer"));
        Assert.Contains("cannot be retyped", refused.Message);
        Assert.Contains("(Parameter '", refused.Message);
        Assert.DoesNotContain("(Parameter '", ArgumentGuidance.Of(refused));
    }

    [Fact]
    public async Task The_function_editor_shows_a_shape_refusal_without_the_argument_name_suffix()
    {
        var directory = Path.Combine(Path.GetTempPath(), "vaw-array-editor-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, StudioProjectSourceArchive.ManifestFileName), """{"formatVersion":"1.0","projectId":"project-arrays","projectName":"Arrays","files":[]}""");
            var catalog = new StudioFolderGraphFunctionCatalog(directory);
            var manifestHash = StudioProjectSourceArchive.ComputeManifestHash(StudioProjectSourceDirectory.Read(directory).Manifest);
            var asset = catalog.SaveNewVersion(TagsFunction(reader: true), "Orders", manifestHash);
            var services = Services();
            var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            ProjectGraphFunctionEditor? editor = null;
            var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<ProjectGraphFunctionEditor>>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?>
                {
                    [nameof(ProjectGraphFunctionEditor.Source)] = catalog,
                    [nameof(ProjectGraphFunctionEditor.ExpectedManifestHash)] = manifestHash,
                    [nameof(ProjectGraphFunctionEditor.Asset)] = asset
                },
                ["Capture"] = (Action<ProjectGraphFunctionEditor>)(component => editor = component)
            })));
            await root.QuiescenceTask;
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                await (Task)typeof(ProjectGraphFunctionEditor).GetMethod("EditShape", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(editor, [(Func<GraphFunctionDefinition, GraphFunctionDefinition>)(function => GraphFunctionShapeEditing.SetFieldType(function, "order", "tags", "array", "integer"))])!;
                typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null);
            });
            var html = await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
            Assert.Contains("cannot be retyped while get reads it", html);
            Assert.DoesNotContain("(Parameter", html);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Removing_a_list_field_keeps_the_focus_targets_of_its_neighbours()
    {
        var html = await RenderComponent<JsonObjectShapeEditor>(new() { [nameof(JsonObjectShapeEditor.Fields)] = Basket().Fields }, out _);
        foreach (var key in new[] { "up:name", "down:name", "remove:name", "up:tags", "down:tags", "remove:tags", "add" })
            Assert.Contains($"data-shape-control=\"{key}\"", html);
        // The list's item select sits before the controls and carries no focus key, so a removal always lands on a button that exists.
        Assert.DoesNotMatch("<select[^>]*data-shape-control", html);
    }
}
