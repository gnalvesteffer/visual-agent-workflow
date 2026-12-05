#pragma warning disable BL0006 // The simulated browser must read the render batch; there is no public alternative.
using System.Collections.Immutable;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Studio.Components;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// A refused shape edit must leave the control showing the stored value. The browser keeps what the user picked while the model is
/// unchanged and Blazor sends no update for an unchanged value, so the shared editor has to recreate the control. These tests
/// simulate the browser's form state on top of the real render batches.
/// </summary>
public sealed class ShapedEditorRefusedEditTests
{
    /// <summary>A renderer that plays the browser: it remembers each labelled control's displayed value and takes new values only from batches that (re)create the control or update its value.</summary>
    private sealed class BrowserRenderer(IServiceProvider services) : Renderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        private Dictionary<string, (string Value, ulong Handler)> current = [];
        public Dictionary<string, string> Shown { get; } = [];
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override void HandleException(Exception exception) => throw exception;

        /// <summary>Every labelled control as the component trees now render it (value or checked state, and its change handler).</summary>
        private Dictionary<string, (string Value, ulong Handler)> Snapshot()
        {
            var snapshot = new Dictionary<string, (string, ulong)>();
            for (var componentId = 0; componentId < 400; componentId++)
            {
                ArrayRange<RenderTreeFrame> frames;
                try { frames = GetCurrentRenderTreeFrames(componentId); }
                catch (ArgumentException) { continue; }
                for (var index = 0; index < frames.Count; index++)
                    if (Describe(frames, index) is { } control) snapshot[control.Label] = (control.Value, control.Handler);
            }
            return snapshot;
        }

        private static (string Label, string Value, ulong Handler, string Element)? Describe(ArrayRange<RenderTreeFrame> frames, int index)
        {
            if (frames.Array[index].FrameType != RenderTreeFrameType.Element) return null;
            string? label = null, value = null, type = null; ulong? handler = null; var element = frames.Array[index].ElementName;
            for (var next = index + 1; next < frames.Count && frames.Array[next].FrameType == RenderTreeFrameType.Attribute; next++)
            {
                var attribute = frames.Array[next];
                if (attribute.AttributeName == "aria-label") label = attribute.AttributeValue?.ToString();
                else if (attribute.AttributeName is "value" or "checked") value = attribute.AttributeValue?.ToString();
                else if (attribute.AttributeName == "type") type = attribute.AttributeValue?.ToString();
                else if (attribute.AttributeName == "onchange") handler = attribute.AttributeEventHandlerId;
            }
            if (label is null || handler is null) return null;
            var shown = type == "checkbox" ? (value is "True" or "true" ? "true" : "false") : value ?? "";
            return (label, shown, handler.Value, element);
        }

        protected override Task UpdateDisplayAsync(in RenderBatch batch)
        {
            // A control takes the rendered value when its element is created in this batch or its value attribute changed; otherwise the browser keeps what the user set.
            var frames = batch.ReferenceFrames;
            var created = new HashSet<string>();
            for (var index = 0; index < frames.Count; index++)
                if (Describe(frames, index) is { } control) created.Add(control.Label);
            var next = Snapshot();
            foreach (var (label, now) in next)
                if (created.Contains(label) || !current.TryGetValue(label, out var before) || before.Value != now.Value) Shown[label] = now.Value;
            current = next;
            return Task.CompletedTask;
        }

        public async Task<T> Mount<T>(Dictionary<string, object?> parameters) where T : IComponent
        {
            T component = default!;
            await Dispatcher.InvokeAsync(async () =>
            {
                var instance = InstantiateComponent(typeof(T));
                component = (T)instance;
                await RenderRootComponentAsync(AssignRootComponentId(instance), ParameterView.FromDictionary(parameters));
            });
            return component;
        }

        /// <summary>The user changes a control: the browser shows the new value at once, then the change event runs the host's handler.</summary>
        public Task UserChanges(string label, object value)
        {
            Shown[label] = value is bool flag ? (flag ? "true" : "false") : value.ToString()!;
            return Dispatcher.InvokeAsync(() => DispatchEventAsync(current[label].Handler, null, new ChangeEventArgs { Value = value }))
                .ContinueWith(_ => Task.Delay(50)).Unwrap(); // let the renders the event queued, and their after-render work, finish
        }
    }

    /// <summary>JS interop with a module that answers every call with its default, as a browser with nothing focused would.</summary>
    private sealed class QuietModule : Microsoft.JSInterop.IJSRuntime, Microsoft.JSInterop.IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(typeof(TValue) == typeof(Microsoft.JSInterop.IJSObjectReference) ? (TValue)(object)this : default!);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<TValue>(identifier, args);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static IServiceProvider Services() => new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime>(new QuietModule()).BuildServiceProvider();

    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static JsonObjectShape Basket() => new([new("name", "Name", "string", true), new("tags", "Tags", "array", true) { Element = "integer" }]);

    /// <summary>Input(shaped) → Get(tags) → Length → Output: the Get reads the list field, so retyping it is refused.</summary>
    private static WorkflowDefinition InputPipeline() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "basket", "input",
        Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = Basket() }),
            ("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("tags", "array<integer>") }),
            ("length", new NodeDefinition(NodeTypes.ArrayLength, "1.0.0") { ArrayElementType = "integer" }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "integer" })),
        Sorted(
            ("a", new ConnectionDefinition(new("input", "out"), new("get", "in"), "data")),
            ("b", new ConnectionDefinition(new("get", "out"), new("length", "in"), "data")),
            ("c", new ConnectionDefinition(new("length", "out"), new("output", "in"), "data"))))
    { ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution"))) };

    /// <summary>Input(string) → Make(name) → Output: the name pin is wired, so retyping the field is refused.</summary>
    private static WorkflowDefinition MakePipeline() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "make", "input",
        Sorted(
            ("input", new NodeDefinition(NodeTypes.Input, "1.0.0")),
            ("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = new([new("name", "Customer name", "string", true)]) }),
            ("output", new NodeDefinition(NodeTypes.Output, "1.0.0") { OutputDataType = "json" })),
        Sorted(
            ("w", new ConnectionDefinition(new("input", "out"), new("make", "name"), "data")),
            ("o", new ConnectionDefinition(new("make", "out"), new("output", "in"), "data"))))
    { ExecutionConnections = Sorted(("x", new ConnectionDefinition(new("input", "then"), new("output", "execute"), "execution"))) };

    private static async Task<BrowserRenderer> MountWorkflowEditor(WorkflowDefinition definition, string selected)
    {
        var renderer = new BrowserRenderer(Services());
        WorkflowEditor? editor = null;
        await renderer.Mount<ComponentLifecycleTests.CaptureHost<WorkflowEditor>>(new()
        {
            ["ChildParameters"] = new Dictionary<string, object?>
            {
                [nameof(WorkflowEditor.Definition)] = definition,
                [nameof(WorkflowEditor.GraphEdited)] = EventCallback.Factory.Create<WorkflowGraphEdit>(new object(), _ => { })
            },
            ["Capture"] = (Action<WorkflowEditor>)(component => editor = component)
        });
        await renderer.Dispatcher.InvokeAsync(async () =>
            await (Task)typeof(WorkflowEditor).GetMethod("SelectNode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [selected])!);
        await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null));
        await Task.Delay(100); // the inspector is a child component that renders in a following batch
        return renderer;
    }

    [Fact]
    public async Task A_refused_retype_in_the_workflow_Input_shape_editor_leaves_the_select_on_the_stored_kind()
    {
        var renderer = await MountWorkflowEditor(InputPipeline(), "input");
        const string label = "Type, field 2 Tags";
        Assert.Equal("array", renderer.Shown[label]);
        await renderer.UserChanges(label, "string");
        Assert.Equal("array", renderer.Shown[label]);
    }

    [Fact]
    public async Task A_refused_retype_in_the_workflow_Make_inspector_leaves_the_select_on_the_stored_kind()
    {
        var renderer = await MountWorkflowEditor(MakePipeline(), "make");
        const string label = "Type, field 1 Customer name";
        Assert.Equal("string", renderer.Shown[label]);
        await renderer.UserChanges(label, "integer");
        Assert.Equal("string", renderer.Shown[label]);
    }

    private static GraphFunctionDefinition FunctionWithWiredMake() => new(
        "person.make", 1, "Make person", "Assembles a person.",
        Sorted(("name", new GraphFunctionPort("Name", "string"))),
        Sorted(("person", new GraphFunctionPort("Person", WorkflowDataTypes.Json) { Shape = new([new("name", "Full name", "string", true)]) })),
        Sorted(
            ("in-name", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "name", OutputDataType = "string" }),
            ("make", new NodeDefinition(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = new([new("name", "Full name", "string", true)]) }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "person", InputDataType = WorkflowDataTypes.Json })),
        Sorted(
            ("w-name", new ConnectionDefinition(new("in-name", "out"), new("make", "name"), "data")),
            ("w-out", new ConnectionDefinition(new("make", "out"), new("output", "in"), "data"))));

    /// <summary>Holds a function draft the way the Studio function editors do: each edit applies to the draft and a refusal is swallowed into a message.</summary>
    private sealed class FunctionDraftHost<TInner> : ComponentBase where TInner : ComponentBase
    {
        [Parameter] public GraphFunctionDefinition Initial { get; set; } = null!;
        [Parameter] public string EditParameter { get; set; } = "";
        [Parameter] public Dictionary<string, object?> Extra { get; set; } = [];
        private GraphFunctionDefinition? draft;

        private Task Edit(Func<GraphFunctionDefinition, GraphFunctionDefinition> change)
        {
            try { draft = change(draft ?? Initial); }
            catch (ArgumentException) { }
            return Task.CompletedTask;
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<TInner>(0);
            builder.AddAttribute(1, nameof(FunctionMakeInspector.Function), draft ?? Initial);
            builder.AddAttribute(2, EditParameter, EventCallback.Factory.Create<Func<GraphFunctionDefinition, GraphFunctionDefinition>>(this, Edit));
            builder.AddMultipleAttributes(3, Extra.Select(pair => new KeyValuePair<string, object>(pair.Key, pair.Value!)));
            builder.CloseComponent();
        }
    }

    [Fact]
    public async Task A_refused_retype_in_the_function_Make_inspector_leaves_the_select_on_the_stored_kind()
    {
        var renderer = new BrowserRenderer(Services());
        await renderer.Mount<FunctionDraftHost<FunctionMakeInspector>>(new()
        {
            ["Initial"] = FunctionWithWiredMake(),
            ["EditParameter"] = nameof(FunctionMakeInspector.EditFunction),
            ["Extra"] = new Dictionary<string, object?> { [nameof(FunctionMakeInspector.NodeId)] = "make" }
        });
        const string label = "Type, field 1 Full name";
        Assert.Equal("string", renderer.Shown[label]);
        await renderer.UserChanges(label, "integer");
        Assert.Equal("string", renderer.Shown[label]);
    }

    [Fact]
    public async Task A_refused_retype_in_the_function_port_shape_editor_leaves_the_select_on_the_stored_kind()
    {
        // The port's wired Output copy makes the shaped input read by a Get in the body; a Get on the port field refuses the retype.
        var function = FunctionWithWiredMake();
        var shaped = new JsonObjectShape([new("name", "Full name", "string", true)]);
        function = function with
        {
            Inputs = Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = shaped })),
            Nodes = function.Nodes.Remove("in-name")
                .Add("in-order", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order", OutputDataType = WorkflowDataTypes.Json })
                .Add("get", new NodeDefinition(NodeTypes.ObjectGet, "1.0.0") { ObjectGet = new("name", "string") }),
            Connections = function.Connections.Remove("w-name")
                .Add("a", new ConnectionDefinition(new("in-order", "out"), new("get", "in"), "data"))
                .Add("b", new ConnectionDefinition(new("get", "out"), new("make", "name"), "data"))
        };
        var renderer = new BrowserRenderer(Services());
        await renderer.Mount<FunctionDraftHost<FunctionPortShape>>(new()
        {
            ["Initial"] = function,
            ["EditParameter"] = nameof(FunctionPortShape.EditShape),
            ["Extra"] = new Dictionary<string, object?> { [nameof(FunctionPortShape.PortId)] = "order", [nameof(FunctionPortShape.IsInput)] = true }
        });
        const string label = "Type, field 1 Full name";
        Assert.Equal("string", renderer.Shown[label]);
        await renderer.UserChanges(label, "integer");
        Assert.Equal("string", renderer.Shown[label]);
    }

    /// <summary>A host whose every edit is refused, so each control kind is exercised without depending on a particular Core guard.</summary>
    private sealed class RefusingHost : ComponentBase
    {
        public int Edits;
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<JsonObjectShapeEditor>(0);
            builder.AddAttribute(1, nameof(JsonObjectShapeEditor.Fields), Basket().Fields);
            builder.AddAttribute(2, nameof(JsonObjectShapeEditor.ChangeType), EventCallback.Factory.Create<(ImmutableArray<string> Path, string Type, string? Element)>(this, _ => Edits++));
            builder.AddAttribute(3, nameof(JsonObjectShapeEditor.ChangeRequired), EventCallback.Factory.Create<(ImmutableArray<string> Path, bool Required)>(this, _ => Edits++));
            builder.AddAttribute(4, nameof(JsonObjectShapeEditor.Rename), EventCallback.Factory.Create<(ImmutableArray<string> Path, string Name)>(this, _ => Edits++));
            builder.CloseComponent();
        }
    }

    [Fact]
    public async Task Every_refusable_control_shows_the_stored_value_after_a_refused_edit()
    {
        var renderer = new BrowserRenderer(Services());
        var host = await renderer.Mount<RefusingHost>([]);
        await renderer.UserChanges("Item type, field 2 Tags", "boolean");
        Assert.Equal("integer", renderer.Shown["Item type, field 2 Tags"]);
        await renderer.UserChanges("Required, field 1 Name", false);
        Assert.Equal("true", renderer.Shown["Required, field 1 Name"]);
        await renderer.UserChanges("Display name, field 1 Name", "Renamed");
        Assert.Equal("Name", renderer.Shown["Display name, field 1 Name"]);
        await renderer.UserChanges("Type, field 1 Name", "number");
        Assert.Equal("string", renderer.Shown["Type, field 1 Name"]);
        Assert.Equal(4, host.Edits);
    }
}
