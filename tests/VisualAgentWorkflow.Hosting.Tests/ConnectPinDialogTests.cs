using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Decision 0082, "Keyboard wire creation": the node-menu Connect pin dialog, its naming, labels, commit path and announcements.</summary>
public sealed class ConnectPinDialogTests
{
    private static ImmutableSortedDictionary<string, T> Dict<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static ConnectionDefinition Edge(string s, string sp, string t, string tp, string kind) => new(new(s, sp), new(t, tp), kind);

    /// <summary>Input to Uppercase to Output with a second, unwired Uppercase and a Terminate that Input could also activate.</summary>
    private static WorkflowDefinition Graph() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "keyboard", "input",
        Dict<NodeDefinition>(("input", new(NodeTypes.Input, "1.0.0")), ("up-a", new(NodeTypes.Uppercase, "1.0.0")),
            ("up-b", new(NodeTypes.Uppercase, "1.0.0")), ("output", new(NodeTypes.Output, "1.0.0")),
            ("done", new(NodeTypes.Terminate, "1.0.0") { Termination = new(WorkflowTerminationOutcomes.Success) })),
        Dict(("in-a", Edge("input", "out", "up-a", "in", "data")), ("a-out", Edge("up-a", "out", "output", "in", "data"))))
    {
        ExecutionConnections = Dict(("run-out", Edge("input", "then", "output", "execute", "execution")))
    };

    private static WorkflowLayout Layout(WorkflowDefinition definition, params (string Id, double X, double Y, string? Label)[] nodes)
    {
        var layout = WorkflowLayout.Create(definition);
        foreach (var (id, x, y, label) in nodes)
            layout = layout with { Nodes = layout.Nodes.SetItem(id, layout.Nodes[id] with { Position = new(x, y), Label = label ?? layout.Nodes[id].Label }) };
        return layout;
    }

    /// <summary>Uppercase 1 is up-a (above) and Uppercase 2 is up-b.</summary>
    private static WorkflowLayout Placed(WorkflowDefinition definition) => Layout(definition, ("up-a", 400, 100, null), ("up-b", 400, 300, null));

    private static ImmutableArray<WorkflowPortDescriptor> Ports(NodeDefinition node) => WorkflowPorts.Explicit(node);

    // ---- naming ----

    [Fact]
    public void Nodes_that_share_a_name_get_an_ordinal_ordered_by_position_then_id_and_unique_names_get_none()
    {
        var definition = Graph();
        var layout = Layout(definition, ("up-a", 500, 100, null), ("up-b", 100, 100, null));

        var names = ConnectPinChoices.NodeNames(definition, layout);

        Assert.Equal("Uppercase 2", names["up-a"]);
        Assert.Equal("Uppercase 1", names["up-b"]);
        Assert.Equal("Input", names["input"]);
        Assert.Equal("Output", names["output"]);

        // Identical positions fall back to the id.
        var tied = ConnectPinChoices.NodeNames(definition, Layout(definition, ("up-a", 100, 100, null), ("up-b", 100, 100, null)));
        Assert.Equal("Uppercase 1", tied["up-a"]);
        Assert.Equal("Uppercase 2", tied["up-b"]);
    }

    [Fact]
    public void An_ordinal_follows_the_canvas_position_and_not_the_order_of_a_list()
    {
        var definition = Graph();
        var layout = Layout(definition, ("up-a", 500, 100, null), ("up-b", 100, 100, null));
        var pin = ConnectPinChoices.Pins(definition, Ports, "input").Single(option => option.PortId == "out");

        // Targets for Input.out come back in any order; every option names its node by the same stable ordinal.
        var targets = ConnectPinChoices.Targets(definition, layout, Ports, "input", pin);
        Assert.Contains(targets, target => target.PinName.StartsWith("Uppercase 1 ", StringComparison.Ordinal) && target.NodeId == "up-b");
        Assert.Contains(targets, target => target.PinName.StartsWith("Uppercase 2 ", StringComparison.Ordinal) && target.NodeId == "up-a");

        // Dragging the nodes past each other swaps the numbers; nothing else changes them.
        var swapped = Layout(definition, ("up-a", 100, 100, null), ("up-b", 500, 100, null));
        Assert.Equal("Uppercase 1", ConnectPinChoices.NodeNames(definition, swapped)["up-a"]);
    }

    [Fact]
    public void A_custom_label_leads_and_the_type_label_follows_in_parentheses_and_a_default_name_is_not_repeated()
    {
        var definition = Graph();
        var layout = Layout(definition, ("up-a", 100, 100, "Shout"));
        var names = ConnectPinChoices.NodeNames(definition, layout);

        Assert.Equal("Shout (Uppercase)", ConnectPinChoices.NodeLabel(definition, layout, names, "up-a"));
        Assert.Equal("Uppercase", ConnectPinChoices.NodeLabel(definition, layout, names, "up-b"));
    }

    [Fact]
    public void No_option_and_no_announcement_contains_a_node_or_connection_id()
    {
        var definition = Graph();
        var layout = Layout(definition, ("up-a", 500, 100, null), ("up-b", 100, 100, null));
        var text = new List<string>();
        foreach (var nodeId in definition.Nodes.Keys)
            foreach (var pin in ConnectPinChoices.Pins(definition, Ports, nodeId))
            {
                text.Add(pin.Label);
                text.AddRange(ConnectPinChoices.Targets(definition, layout, Ports, nodeId, pin).Select(target => target.Label));
                text.AddRange(ConnectPinChoices.Wires(definition, layout, Ports, nodeId, pin).Select(wire => wire.Label + wire.Summary));
            }
        Assert.NotEmpty(text);
        var joined = string.Join("\n", text);
        foreach (var id in definition.Nodes.Keys.Concat(definition.Connections.Keys).Concat(definition.ExecutionConnections!.Keys))
            if (id.Contains('-')) Assert.DoesNotContain(id, joined);
        Assert.DoesNotMatch(new Regex("[0-9a-f]{8}-[0-9a-f]{4}-"), joined);
    }

    // ---- target labels ----

    [Fact]
    public void An_output_pin_lists_every_matching_input_and_labels_a_replaced_wire_without_hiding_it()
    {
        var definition = Graph();
        var layout = Placed(definition);
        var pin = ConnectPinChoices.Pins(definition, Ports, "up-b").Single(option => option.PortId == "out");

        var targets = ConnectPinChoices.Targets(definition, layout, Ports, "up-b", pin);

        var occupied = Assert.Single(targets, target => target is { NodeId: "output", PortId: "in" });
        Assert.Contains("Replaces wire from Uppercase 1 out", occupied.Label);
        Assert.Equal(GraphEditing.CompatibleTargets(definition, new("up-b", "out")).Length, targets.Length);
        var replacesInput = Assert.Single(targets, target => target is { NodeId: "up-a", PortId: "in" });
        Assert.Contains("Replaces wire from Input out", replacesInput.Label);
        Assert.Equal(["in-a"], replacesInput.Replaced.Select(wire => wire.ConnectionId));
        // Uppercase 2's own input is the only target that closes a loop (self-connection); Core flags it, the dialog does not hide it.
        Assert.Equal(["Uppercase 2 in"], targets.Where(target => target.CreatesLoop).Select(target => target.PinName));
    }

    [Fact]
    public void A_target_that_closes_a_cycle_is_listed_and_labelled_creates_a_loop()
    {
        var definition = Graph();
        var layout = Placed(definition);
        var pin = ConnectPinChoices.Pins(definition, Ports, "up-a").Single(option => option.PortId == "out");

        var targets = ConnectPinChoices.Targets(definition, layout, Ports, "up-a", pin);

        var loop = Assert.Single(targets, target => target is { NodeId: "up-a", PortId: "in" });
        Assert.True(loop.CreatesLoop);
        Assert.EndsWith("Creates a loop", loop.Label);
        Assert.Equal("Replaces wire from Input out; Creates a loop.", loop.Risk);
        Assert.DoesNotContain(targets, target => target.NodeId != "up-a" && target.Label.Contains("Creates a loop"));
    }

    [Fact]
    public void An_input_pin_lists_the_matching_outputs_and_an_execution_pin_that_already_leaves_elsewhere_is_labelled_moved()
    {
        var definition = Graph();
        var layout = Placed(definition);

        var input = ConnectPinChoices.Pins(definition, Ports, "up-b").Single(option => option.PortId == "in");
        var sources = ConnectPinChoices.Targets(definition, layout, Ports, "up-b", input);
        Assert.Contains(sources, source => source is { NodeId: "input", PortId: "out" });
        Assert.Contains(sources, source => source is { NodeId: "up-a", PortId: "out" });
        Assert.All(sources, source => Assert.Contains(GraphEditing.CompatibleTargets(definition, new("up-b", "in")), item => item.NodeId == source.NodeId && item.PortId == source.PortId));

        // Input.then already activates Output; wiring it to Terminate moves that wire.
        var then = ConnectPinChoices.Pins(definition, Ports, "input").Single(option => option.PortId == "then");
        var moved = Assert.Single(ConnectPinChoices.Targets(definition, layout, Ports, "input", then), target => target is { NodeId: "done", PortId: "execute" });
        Assert.Contains("Moves wire from Input then to Output execute", moved.Label);
        Assert.Equal("Connected A to B. Moved wire from Input then; it no longer goes to Output execute.", ConnectPinChoices.Connected("A", "B", moved.Replaced));
    }

    // ---- rendered dialog and commit path ----

    public sealed class EditorHost : ComponentBase
    {
        [Parameter] public WorkflowDefinition Definition { get; set; } = default!;
        [Parameter] public WorkflowLayout? Layout { get; set; }
        [Parameter] public bool ReadOnly { get; set; }
        public WorkflowEditor? Editor { get; private set; }
        public List<WorkflowDefinition> History { get; } = [];
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<WorkflowEditor>(0);
            builder.AddAttribute(1, nameof(WorkflowEditor.Definition), Definition);
            builder.AddAttribute(2, nameof(WorkflowEditor.Layout), Layout);
            builder.AddAttribute(3, nameof(WorkflowEditor.ReadOnly), ReadOnly);
            builder.AddAttribute(4, nameof(WorkflowEditor.GraphEdited), EventCallback.Factory.Create<WorkflowGraphEdit>(this, edit =>
            {
                History.Add(Definition);
                Definition = edit.Definition;
                Layout = edit.Layout;
                StateHasChanged();
            }));
            builder.AddComponentReferenceCapture(5, value => Editor = (WorkflowEditor)value);
            builder.CloseComponent();
        }

        public void Undo() { Definition = History[^1]; History.RemoveAt(History.Count - 1); StateHasChanged(); }
    }

    private sealed record Rendered(HtmlRenderer Renderer, EditorHost Host, Func<Task<string>> Html) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Renderer.DisposeAsync();
        public WorkflowEditor Editor => Host.Editor!;
        public Task Run(Func<Task> action) => Renderer.Dispatcher.InvokeAsync(action);
        public async Task<string> Settled()
        {
            // A handler that runs outside a Blazor event does not re-render by itself.
            await Run(() => { typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Editor, null); return Task.CompletedTask; });
            return await Html();
        }
    }

    private static async Task<Rendered> Render(WorkflowDefinition definition, WorkflowLayout layout, bool readOnly = false)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        EditorHost? host = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<EditorHost>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?>
                {
                    [nameof(EditorHost.Definition)] = definition,
                    [nameof(EditorHost.Layout)] = layout,
                    [nameof(EditorHost.ReadOnly)] = readOnly
                },
                ["Capture"] = (Action<EditorHost>)(value => host = value)
            })));
        await root.QuiescenceTask;
        return new(renderer, host!, () => renderer.Dispatcher.InvokeAsync(root.ToHtmlString));
    }

    private static T Call<T>(object instance, string name, params object?[] args) =>
        (T)instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(instance, args)!;

    private static WorkflowGraphCanvas Canvas(WorkflowEditor editor) =>
        (WorkflowGraphCanvas)typeof(WorkflowEditor).GetField("canvas", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor)!;

    private static async Task OpenNodeMenu(Rendered rendered, string nodeId) =>
        await rendered.Run(() => Canvas(rendered.Editor).OpenContextMenu(nodeId, null, 0, 100, 100, 100, 100));

    private static async Task OpenDialog(Rendered rendered, string nodeId)
    {
        await OpenNodeMenu(rendered, nodeId);
        var context = new GraphContextRequest("menu", nodeId, null, 0, new(0, 0), 0, 0);
        await rendered.Run(() => Call<Task>(rendered.Editor, "OpenConnectPin", context, nodeId));
    }

    private static string Region(string html, string attribute)
    {
        var match = Regex.Match(html, "<p [^>]*" + attribute + "[^>]*>(.*?)</p>");
        Assert.True(match.Success, attribute + " region missing");
        return System.Net.WebUtility.HtmlDecode(Regex.Replace(match.Groups[1].Value, "<[^>]+>|<!--.*?-->", ""));
    }

    private static string Normalised(WorkflowDefinition definition) => JsonSerializer.Serialize(new
    {
        Nodes = definition.Nodes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (pair.Key, JsonSerializer.Serialize(pair.Value))),
        Data = definition.Connections.Values.Select(edge => $"{edge.Source}>{edge.Target}").Order(StringComparer.Ordinal),
        Execution = (definition.ExecutionConnections ?? ImmutableSortedDictionary<string, ConnectionDefinition>.Empty).Values.Select(edge => $"{edge.Source}>{edge.Target}").Order(StringComparer.Ordinal)
    });

    [Fact]
    public async Task The_node_menu_offers_Connect_pin_first_and_the_dialog_opens_on_the_first_pin_with_both_labelled_selects()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));
        await OpenDialog(rendered, "up-b");
        var html = await rendered.Settled();

        Assert.Matches(new Regex("<button[^>]*data-connect-pin[^>]*>Connect pin…</button>"), html);
        Assert.Matches(new Regex("<dialog[^>]*aria-labelledby=\"connect-pin-title\""), html);
        Assert.Contains("Connect pin on Uppercase 2", html.Replace("<!--!-->", ""));
        Assert.Matches(new Regex("<select[^>]*aria-label=\"Source pin\"[^>]*autofocus|<select[^>]*autofocus[^>]*aria-label=\"Source pin\""), html);
        Assert.Contains("aria-label=\"Target pin\"", html);
        Assert.Contains("data-connect-apply", html);
        Assert.DoesNotMatch(new Regex("<button[^>]*data-connect-apply[^>]*disabled"), html); // a disabled button would leave the Tab order
        Assert.Contains("Choose a target pin…", System.Net.WebUtility.HtmlDecode(html));
    }

    [Fact]
    public async Task Connect_without_a_target_keeps_the_dialog_open_and_says_what_is_missing()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));
        await OpenDialog(rendered, "up-b");

        await rendered.Run(() => Call<Task>(rendered.Editor, "ApplyConnectPin"));
        var html = await rendered.Settled();

        Assert.Matches(new Regex("<p role=\"alert\"[^>]*>Choose a target pin first\\.</p>"), html);
        Assert.Contains("connect-pin-title", html);
        Assert.Same(definition, rendered.Host.Definition);
    }

    [Fact]
    public async Task The_menu_item_is_absent_from_a_read_only_editor_and_the_dialog_will_not_open()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition), readOnly: true);
        await OpenNodeMenu(rendered, "up-b");
        var html = await rendered.Settled();
        Assert.DoesNotContain("Connect pin…", html);

        var context = new GraphContextRequest("menu", "up-b", null, 0, new(0, 0), 0, 0);
        await rendered.Run(() => Call<Task>(rendered.Editor, "OpenConnectPin", context, "up-b"));
        Assert.DoesNotContain("connect-pin-title", await rendered.Settled());
    }

    private static async Task SelectAndConnect(Rendered rendered, string sourceNode, string sourcePort, string targetNode, string targetPort)
    {
        await rendered.Run(async () =>
        {
            var pins = Call<ImmutableArray<ConnectPinOption>>(rendered.Editor, "ConnectPinOptions", sourceNode);
            typeof(WorkflowEditor).GetMethod("ConnectPinSourceChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(rendered.Editor, [pins.ToList().FindIndex(pin => pin.PortId == sourcePort)]);
            var targets = Call<ImmutableArray<ConnectTargetOption>>(rendered.Editor, "ConnectPinTargets", sourceNode);
            typeof(WorkflowEditor).GetField("connectPinTarget", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(rendered.Editor, targets.ToList().FindIndex(target => target.NodeId == targetNode && target.PortId == targetPort));
            await Call<Task>(rendered.Editor, "ApplyConnectPin");
        });
    }

    [Fact]
    public async Task Connecting_through_the_dialog_produces_the_same_definition_as_the_pointer_path_and_announces_it()
    {
        var definition = Graph();
        var layout = Placed(definition);
        await using var rendered = await Render(definition, layout);
        await OpenDialog(rendered, "input");

        await SelectAndConnect(rendered, "input", "out", "up-b", "in");
        var html = await rendered.Settled();

        var expected = GraphEditing.ConnectPins(definition, "input", "out", "up-b", "in");
        Assert.Equal(Normalised(expected), Normalised(rendered.Host.Definition));
        Assert.Equal("Connected Input out to Uppercase 2 in.", Region(html, "data-connection-status"));
        Assert.Equal("", Region(html, "data-connection-alert"));
        Assert.DoesNotContain("connect-pin-title", html); // closed after the commit
    }

    [Fact]
    public async Task A_replaced_wire_is_always_part_of_the_announcement()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));
        await OpenDialog(rendered, "up-b");

        await SelectAndConnect(rendered, "up-b", "out", "output", "in");
        var html = await rendered.Settled();

        Assert.Equal("Connected Uppercase 2 out to Output in. Replaced wire from Uppercase 1 out.", Region(html, "data-connection-status"));
        Assert.Single(rendered.Host.Definition.Connections.Values, edge => edge.Target == new PortReference("output", "in"));
    }

    [Fact]
    public async Task A_risky_connection_is_allowed_like_the_pointer_path_and_the_loop_is_labelled_in_the_dialog()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));
        await OpenDialog(rendered, "up-a");
        await rendered.Run(async () =>
        {
            var pins = Call<ImmutableArray<ConnectPinOption>>(rendered.Editor, "ConnectPinOptions", "up-a");
            typeof(WorkflowEditor).GetMethod("ConnectPinSourceChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(rendered.Editor, [pins.ToList().FindIndex(pin => pin is { PortId: "out", Direction: WorkflowPortDirection.Output })]);
            await Task.CompletedTask;
        });
        var html = System.Net.WebUtility.HtmlDecode(await rendered.Settled());
        Assert.Matches(new Regex("<option[^>]*>Uppercase 1 · in — Replaces wire from Input out; Creates a loop</option>"), html.Replace("<!--!-->", ""));
    }

    [Fact]
    public async Task The_chosen_targets_risk_is_also_shown_in_full_because_a_narrow_select_clips_the_option_text()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));
        await OpenDialog(rendered, "up-b");
        Assert.DoesNotContain("data-connect-risk", await rendered.Settled()); // nothing chosen

        await rendered.Run(() =>
        {
            var pins = Call<ImmutableArray<ConnectPinOption>>(rendered.Editor, "ConnectPinOptions", "up-b");
            typeof(WorkflowEditor).GetMethod("ConnectPinSourceChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(rendered.Editor, [pins.ToList().FindIndex(pin => pin.PortId == "out")]);
            var targets = Call<ImmutableArray<ConnectTargetOption>>(rendered.Editor, "ConnectPinTargets", "up-b");
            typeof(WorkflowEditor).GetField("connectPinTarget", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(rendered.Editor, targets.ToList().FindIndex(target => target.CreatesLoop));
            return Task.CompletedTask;
        });
        var html = await rendered.Settled();

        var risk = Regex.Match(html, "<p id=\"connect-pin-target-risk\"[^>]*data-connect-risk>(.*?)</p>", RegexOptions.Singleline);
        Assert.True(risk.Success);
        Assert.Equal("Check before connecting: Creates a loop.", System.Net.WebUtility.HtmlDecode(Regex.Replace(risk.Groups[1].Value, "<[^>]+>|<!--.*?-->", "")));
        Assert.Contains("aria-describedby=\"connect-pin-target-help connect-pin-target-risk\"", html);
    }

    [Fact]
    public async Task Disconnect_removes_the_wire_through_the_same_path_and_announces_it()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));
        await OpenDialog(rendered, "up-a");
        var html = await rendered.Settled();
        Assert.Contains("Existing wires on this pin", html);

        await rendered.Run(() => Call<Task>(rendered.Editor, "ApplyDisconnectPin", "in-a"));
        html = await rendered.Settled();

        Assert.DoesNotContain("in-a", rendered.Host.Definition.Connections.Keys);
        Assert.Equal("Disconnected Input out from Uppercase 1 in.", Region(html, "data-connection-status"));
    }

    [Fact]
    public async Task Undoing_a_connection_announces_it_in_the_same_live_region()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));
        await OpenDialog(rendered, "input");
        await SelectAndConnect(rendered, "input", "out", "up-b", "in");

        await rendered.Run(() => { rendered.Host.Undo(); return Task.CompletedTask; });
        // HtmlRenderer never runs OnAfterRenderAsync, where the editor announces; run that step the way the browser circuit does.
        await rendered.Run(() => Call<Task>(rendered.Editor, "AfterConnectPinRenderAsync"));
        var html = await rendered.Settled();

        Assert.Equal("Undid connection.", Region(html, "data-connection-status"));
        Assert.Same(definition, rendered.Host.Definition);
    }

    // ---- per-pin keyboard focus (decision 0082) ----

    private static string NodeHtml(string html, string nodeId)
    {
        var start = html.IndexOf($"data-node-id=\"{nodeId}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, nodeId + " missing");
        var end = html.IndexOf("</li>", start, StringComparison.Ordinal);
        return html[start..end];
    }

    private static List<string> PinItems(string nodeHtml) =>
        Regex.Matches(nodeHtml, "<span [^>]*data-pin-item[^>]*>").Select(match => match.Value).ToList();

    private static string Attribute(string tag, string name) =>
        System.Net.WebUtility.HtmlDecode(Regex.Match(tag, "\\s" + Regex.Escape(name) + "=\"([^\"]*)\"").Groups[1].Value);

    [Fact]
    public async Task Each_node_exposes_its_pins_as_one_group_with_a_single_tab_stop()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));
        var node = NodeHtml(await rendered.Settled(), "up-a");

        Assert.Contains("role=\"group\"", node);
        Assert.Equal("Uppercase 1 pins", Attribute(Regex.Match(node, "<div [^>]*role=\"group\"[^>]*>").Value, "aria-label"));
        var pins = PinItems(node);
        Assert.True(pins.Count >= 2);
        Assert.All(pins, pin => Assert.Equal("button", Attribute(pin, "role")));
        // Inputs come first in the DOM, and only the first pin is a Tab stop; the others are reached with the arrow keys.
        Assert.Equal("input", Attribute(pins[0], "data-pin-direction"));
        Assert.Equal(["0"], pins.Select(pin => Attribute(pin, "tabindex")).Where(value => value == "0").ToList());
        Assert.All(pins.Skip(1), pin => Assert.Equal("-1", Attribute(pin, "tabindex")));
    }

    [Fact]
    public async Task A_pin_is_named_by_its_node_direction_name_type_and_what_it_is_wired_to()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));
        var html = await rendered.Settled();

        var connectedInput = PinItems(NodeHtml(html, "up-a")).Single(pin => Attribute(pin, "data-pin-direction") == "input");
        Assert.Equal("Uppercase 1, input pin in, string, connected to Input out", Attribute(connectedInput, "aria-label"));
        Assert.Equal("true", Attribute(connectedInput, "data-pin-connected"));

        var loneInput = PinItems(NodeHtml(html, "up-b")).Single(pin => Attribute(pin, "data-pin-direction") == "input");
        Assert.Equal("Uppercase 2, input pin in, string, not connected", Attribute(loneInput, "aria-label"));

        var output = PinItems(NodeHtml(html, "up-a")).Single(pin => Attribute(pin, "data-pin-direction") == "output");
        Assert.Equal("Uppercase 1, output pin out, string, connected to Output in", Attribute(output, "aria-label"));
    }

    [Fact]
    public async Task A_make_object_pin_is_named_with_the_displayed_nested_type_not_the_wire_type()
    {
        var shape = new JsonObjectShape([
            new("name", "Name", "string", true),
            new("address", "Address", "object", true) { Shape = new([new("street", "Street", "string", true)]) },
            new("orders", "Orders", "array", false) { ElementShape = new([new("sku", "Sku", "string", true), new("qty", "Qty", "integer", false)]) }]);
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "make", "input",
            Dict<NodeDefinition>(("input", new(NodeTypes.Input, "1.0.0")), ("make", new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = shape }),
                ("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" })),
            Dict(("o", Edge("make", "out", "output", "in", "data"))))
        { ExecutionConnections = Dict(("x", Edge("input", "then", "output", "execute", "execution"))) };
        await using var rendered = await Render(definition, Layout(definition, ("make", 400, 100, null)));
        var pins = PinItems(NodeHtml(await rendered.Settled(), "make")).Where(pin => Attribute(pin, "data-pin-direction") == "input").ToList();

        Assert.Contains("Make object, input pin Address, object, not connected", pins.Select(pin => Attribute(pin, "aria-label")));
        Assert.Contains("Make object, input pin Orders, list of objects (2 fields), not connected", pins.Select(pin => Attribute(pin, "aria-label")));
        Assert.Contains("Make object, input pin Name, string, not connected", pins.Select(pin => Attribute(pin, "aria-label")));

        // The dialog's own pin list reads the same type text as the canvas.
        var options = ConnectPinChoices.Pins(definition, Ports, "make").Select(option => option.Label).ToList();
        Assert.Contains("Address · object input", options);
        Assert.Contains("Orders · list of objects (2 fields) input", options);
        Assert.Contains("out · json output", options);
    }

    [Fact]
    public async Task A_pin_name_follows_an_edit_without_changing_the_roving_tab_stop()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));
        await OpenDialog(rendered, "input");
        await SelectAndConnect(rendered, "input", "out", "up-b", "in");

        var pin = PinItems(NodeHtml(await rendered.Settled(), "up-b")).Single(item => Attribute(item, "data-pin-direction") == "input");
        Assert.Equal("Uppercase 2, input pin in, string, connected to Input out", Attribute(pin, "aria-label"));
    }

    [Fact]
    public async Task A_read_only_graph_keeps_pins_inspectable_but_marks_them_disabled()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition), readOnly: true);
        var pins = PinItems(NodeHtml(await rendered.Settled(), "up-a"));

        Assert.NotEmpty(pins);
        Assert.All(pins, pin =>
        {
            Assert.Equal("true", Attribute(pin, "aria-disabled"));
            Assert.DoesNotContain("aria-haspopup", pin);
        });
    }

    private static Task ActivatePin(Rendered rendered, string nodeId, string portId, string direction) =>
        rendered.Run(() => Call<Task>(Canvas(rendered.Editor), "ActivatePin", nodeId, portId, direction));

    private static Task DisconnectPin(Rendered rendered, string nodeId, string portId, string direction) =>
        rendered.Run(() => Call<Task>(Canvas(rendered.Editor), "DisconnectPin", nodeId, portId, direction));

    [Fact]
    public async Task Enter_on_a_pin_opens_the_connect_dialog_already_on_that_pin()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));

        await ActivatePin(rendered, "up-a", "out", "output");
        var html = await rendered.Settled();

        Assert.Contains("connect-pin-title", html);
        var chosen = Call<ConnectPinOption>(rendered.Editor, "ChosenConnectPin", "up-a");
        Assert.Equal(("out", WorkflowPortDirection.Output), (chosen.PortId, chosen.Direction));
        Assert.Contains("Existing wires on this pin", html);
    }

    [Fact]
    public async Task Enter_on_a_pin_of_a_read_only_graph_announces_and_opens_nothing()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition), readOnly: true);

        await ActivatePin(rendered, "up-a", "out", "output");
        var html = await rendered.Settled();

        Assert.DoesNotContain("connect-pin-title", html);
        Assert.Contains("read-only", Region(html, "data-connection-status"));
    }

    [Fact]
    public async Task Delete_on_a_connected_pin_disconnects_through_the_editor_path_and_announces()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));

        await DisconnectPin(rendered, "up-a", "in", "input");
        var html = await rendered.Settled();

        Assert.DoesNotContain("in-a", rendered.Host.Definition.Connections.Keys);
        Assert.Equal("Disconnected Input out from Uppercase 1 in.", Region(html, "data-connection-status"));
    }

    [Fact]
    public async Task Delete_on_a_pin_without_a_wire_or_with_several_wires_changes_nothing_and_says_why()
    {
        var definition = Graph();
        var fanOut = GraphEditing.ConnectPins(definition, "up-a", "out", "up-b", "in");
        await using var rendered = await Render(fanOut, Placed(fanOut));

        await DisconnectPin(rendered, "up-b", "out", "output");
        Assert.Equal("Uppercase 2 out is not connected.", Region(await rendered.Settled(), "data-connection-status"));

        await DisconnectPin(rendered, "up-a", "out", "output");
        Assert.Equal("Uppercase 1 out has 2 wires. Press Enter to choose which one to disconnect.", Region(await rendered.Settled(), "data-connection-status"));
        Assert.Same(fanOut, rendered.Host.Definition);
    }

    [Fact]
    public async Task Closing_the_dialog_opened_from_a_pin_returns_focus_to_that_pin_and_not_the_node()
    {
        var definition = Graph();
        await using var rendered = await Render(definition, Placed(definition));
        await ActivatePin(rendered, "up-a", "out", "output");

        await rendered.Run(() => Call<Task>(rendered.Editor, "CancelConnectPin"));

        var focus = (GraphPinReference?)typeof(WorkflowEditor).GetField("pendingPinFocus", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rendered.Editor);
        Assert.Equal(new GraphPinReference("up-a", "out", WorkflowPortDirection.Output), focus);
        Assert.Null(typeof(WorkflowEditor).GetField("pendingNodeFocus", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rendered.Editor));
    }
}
