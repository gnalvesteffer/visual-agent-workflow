using System.Collections.Immutable;
using System.Reflection;
using System.Text.RegularExpressions;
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

/// <summary>Decision 0082, "Per-pin keyboard focus", for function bodies: Enter on a pin of the function editor's canvas opens the Connect pin dialog, which commits through the editor's guarded edit.</summary>
public sealed class FunctionEditorKeyboardWiringTests
{
    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static JsonObjectShape Shape() => new([new("name", "Full name", "string", true), new("qty", "Quantity", "integer", false)]);

    /// <summary>A saved, valid Make object body; tests unwire Quantity through the editor first so the keyboard path has something to connect.</summary>
    private static GraphFunctionDefinition Function() => new(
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
            ("w-out", new ConnectionDefinition(new("make", "out"), new("output", "in"), "data"))));

    private sealed record Rendered(HtmlRenderer Renderer, ProjectGraphFunctionEditor Editor, Func<Task<string>> Html, string Directory) : IAsyncDisposable
    {
        public Task Run(Func<Task> action) => Renderer.Dispatcher.InvokeAsync(action);
        public WorkflowGraphCanvas Canvas => Field<WorkflowGraphCanvas>(Editor, "canvas");
        public GraphConnectPinHost Host => Field<GraphConnectPinHost>(Editor, "connectPins");
        public WorkflowDefinition Draft => Field<WorkflowDefinition>(Editor, "editor");
        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeAsync();
            if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true);
        }
    }

    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static async Task<Rendered> Render()
    {
        var directory = Path.Combine(Path.GetTempPath(), "vaw-fn-keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, StudioProjectSourceArchive.ManifestFileName), """{"formatVersion":"1.0","projectId":"project-keys","projectName":"Keys","files":[]}""");
        var catalog = new StudioFolderGraphFunctionCatalog(directory);
        var manifestHash = StudioProjectSourceArchive.ComputeManifestHash(StudioProjectSourceDirectory.Read(directory).Manifest);
        var asset = catalog.SaveNewVersion(Function(), "People", manifestHash);
        var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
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
        return new(renderer, editor!, () => renderer.Dispatcher.InvokeAsync(root.ToHtmlString), directory);
    }

    private static async Task Unwire(Rendered rendered, string connectionId)
    {
        await Call(rendered, rendered.Editor, "DisconnectGuarded", connectionId);
        await Settled(rendered);
    }

    private static async Task<string> Settled(Rendered rendered)
    {
        await rendered.Run(() => { typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(rendered.Editor, null); return Task.CompletedTask; });
        return await rendered.Html();
    }

    private static Task Call(Rendered rendered, object instance, string name, params object?[] args) =>
        rendered.Run(() => (Task)instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(instance, args)!);

    private static Task Press(Rendered rendered, string method, string nodeId, string portId, string direction) =>
        Call(rendered, rendered.Canvas, method, nodeId, portId, direction);

    private static void Choose(Rendered rendered, string targetStartsWith)
    {
        var targets = (ImmutableArray<ConnectTargetOption>)rendered.Host.GetType().GetMethod("Targets", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(rendered.Host, ["make"])!;
        rendered.Host.GetType().GetField("targetIndex", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(rendered.Host, targets.ToList().FindIndex(target => target.PinName.StartsWith(targetStartsWith, StringComparison.Ordinal)));
    }

    private static string Region(string html, string attribute)
    {
        var match = Regex.Match(html, "<p [^>]*" + attribute + "[^>]*>(.*?)</p>");
        return match.Success ? System.Net.WebUtility.HtmlDecode(Regex.Replace(match.Groups[1].Value, "<[^>]+>|<!--.*?-->", "")) : "";
    }

    [Fact]
    public async Task Enter_on_a_function_body_pin_opens_the_connect_dialog_preselected_on_that_pin()
    {
        await using var rendered = await Render();
        await Unwire(rendered, "w-qty");

        await Press(rendered, "ActivatePin", "make", "qty", "input");
        var html = await Settled(rendered);

        Assert.Contains("connect-pin-title", html);
        Assert.Contains("Connect pin on Make object", html);
        Assert.DoesNotContain("cannot be connected here", Region(html, "data-connection-status"));
        // The pin is chosen and the compatible counterpart (integer Function input) is offered; nothing is connected yet.
        Assert.Matches("<option value=\"\\d+\"[^>]*selected[^>]*>Quantity &#xB7; integer input", html);
        Assert.Contains("Qty (Function input)", html);
        Assert.DoesNotContain(rendered.Draft.Connections.Values, edge => edge.Target is { NodeId: "make", PortId: "qty" });
    }

    [Fact]
    public async Task Connecting_by_keyboard_creates_the_edge_through_the_editor_path_and_announces_it()
    {
        await using var rendered = await Render();
        await Unwire(rendered, "w-qty");
        await Press(rendered, "ActivatePin", "make", "qty", "input");
        Choose(rendered, "Qty");
        var before = rendered.Draft;

        await Call(rendered, rendered.Host, "ApplyConnect");
        // The dialog's own click re-renders the host; the editor (parent) is not nudged, so the wire and pin state must repaint from the commit itself.
        await rendered.Run(() => { typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(rendered.Host, null); return Task.CompletedTask; });
        var html = await rendered.Html();

        Assert.Contains("Make object, input pin Quantity, integer, connected to Qty", html);
        Assert.Contains(rendered.Draft.Connections.Values, edge => edge.Source is { NodeId: "in-qty", PortId: "out" } && edge.Target is { NodeId: "make", PortId: "qty" });
        Assert.NotSame(before, rendered.Draft);
        Assert.DoesNotContain("connect-pin-title", html);
        Assert.StartsWith("Connected ", Region(html, "data-connection-status"));
        Assert.Contains("Quantity", Region(html, "data-connection-status"));
    }

    [Fact]
    public async Task A_refused_keyboard_connection_shows_in_the_dialog_alert_and_the_canvas_alert_and_changes_nothing()
    {
        await using var rendered = await Render();
        await Unwire(rendered, "w-qty");
        await Press(rendered, "ActivatePin", "make", "qty", "input");
        // An integer pin wired to a string source: not offered by the dialog, but the same guarded edit must still refuse it if a stale choice reaches it.
        var refuse = EventCallback.Factory.Create<(string SourceId, string SourcePort, string TargetId, string TargetPort)>(new object(), pins => { GraphEditing.ConnectPins(rendered.Draft, "in-name", "out", pins.TargetId, pins.TargetPort); });
        rendered.Host.GetType().GetProperty(nameof(GraphConnectPinHost.Connect))!.SetValue(rendered.Host, refuse);
        Choose(rendered, "Qty");
        var before = rendered.Draft;

        await Call(rendered, rendered.Host, "ApplyConnect");
        var html = await Settled(rendered);

        Assert.Contains("connect-pin-title", html);
        Assert.Contains("role=\"alert\" class=\"vaw-error vaw-function-extraction-error\"", html);
        Assert.Same(before, rendered.Draft);
        Assert.NotEmpty(Region(html, "data-connection-alert"));
    }

    [Fact]
    public async Task A_pointer_connection_the_editor_refuses_shows_the_page_alert_and_is_announced_as_a_failure()
    {
        await using var rendered = await Render();

        await Call(rendered, rendered.Canvas, "ConnectPins", "in-name", "out", "make", "qty");
        var html = await Settled(rendered);

        Assert.Contains("class=\"vaw-error\" role=\"alert\"", html);
        Assert.DoesNotContain("Connected ", Region(html, "data-connection-status"));
        Assert.NotEmpty(Region(html, "data-connection-alert"));
    }

    [Fact]
    public async Task Delete_on_a_lone_wired_pin_disconnects_through_the_editor_path_and_announces()
    {
        await using var rendered = await Render();

        await Press(rendered, "DisconnectPin", "make", "name", "input");
        var html = await Settled(rendered);

        Assert.DoesNotContain(rendered.Draft.Connections.Values, edge => edge.Target is { NodeId: "make", PortId: "name" });
        Assert.StartsWith("Disconnected ", Region(html, "data-connection-status"));
    }

    [Fact]
    public async Task Delete_on_an_unwired_pin_announces_and_changes_nothing()
    {
        await using var rendered = await Render();
        await Unwire(rendered, "w-qty");
        var before = rendered.Draft;

        await Press(rendered, "DisconnectPin", "make", "qty", "input");
        var html = await Settled(rendered);

        Assert.Same(before, rendered.Draft);
        Assert.Contains("is not connected", Region(html, "data-connection-status"));
    }

    [Fact]
    public void The_connect_dialog_carries_its_own_tokens_so_it_is_opaque_outside_a_workflow_editor_root()
    {
        // The function editors render the dialog beside the canvas, outside the .vaw-workflow-editor token scope; without its own tokens it was transparent.
        var css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "VisualAgentWorkflow.Blazor", "wwwroot", "workflow.css"));
        Assert.Matches(@":where\([^)]*\.vaw-connect-pin-dialog[^)]*\)\s*\{", css);
    }
}
