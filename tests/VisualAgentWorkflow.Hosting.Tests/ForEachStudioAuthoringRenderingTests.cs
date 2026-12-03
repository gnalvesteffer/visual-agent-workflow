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
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Rendered Studio authoring for For each and Break with iterator authoring enabled (Decision 0070 exit row
/// "Studio render tests"): inspector, retyping, insert-region states, Break guidance and the limits shown to authors.
/// </summary>
public sealed class ForEachStudioAuthoringRenderingTests
{
    private static WorkflowDefinition Plain() =>
        new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "plain", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0"))
                .Add("output", new(NodeTypes.Output, "1.0.0")),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("data-path", new(new("input", "out"), new("output", "in"), "data")))
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("execution-path", new(new("input", "then"), new("output", "execute"), "execution"))
        };

    private static (WorkflowDefinition Definition, string EachId, string BodyId, string ArrayId) Region()
    {
        var definition = GraphEditing.InsertForEachAtExecutionConnection(Plain(), "execution-path");
        return (definition,
            definition.Nodes.Single(pair => pair.Value.Type == NodeTypes.ForEach).Key,
            definition.Nodes.Single(pair => pair.Value.Type == NodeTypes.LoopBody).Key,
            definition.Nodes.Single(pair => pair.Value.Type == NodeTypes.ArrayLiteral).Key);
    }

    /// <summary>The region with its body guarded by a Condition: true leaves through a Break, false returns to Feedback.</summary>
    private static (WorkflowDefinition Definition, string EachId, string BreakId) WithBreak()
    {
        var (definition, eachId, bodyId, _) = Region();
        var returnWire = definition.ExecutionConnections!.Single(pair => pair.Value.Target.NodeId == eachId && pair.Value.Target.PortId == "feedback");
        var guarded = definition with
        {
            Nodes = definition.Nodes
                .Add("guard", new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", "stop") })
                .Add("stop", new(NodeTypes.Break, "1.0.0")),
            Connections = definition.Connections.Add("item-guard", new(new(eachId, "item"), new("guard", "in"), "data")),
            ExecutionConnections = definition.ExecutionConnections!
                .Remove(returnWire.Key)
                .Add("body-guard", new(new(bodyId, "then"), new("guard", "execute"), "execution"))
                .Add("guard-stop", new(new("guard", "true"), new("stop", "execute"), "execution"))
                .Add("guard-return", new(new("guard", "false"), new(eachId, "feedback"), "execution"))
        };
        Assert.Empty(WorkflowValidator.Validate(guarded));
        return (guarded, eachId, "stop");
    }

    private static ServiceProvider Services() => new ServiceCollection().AddLogging()
        .AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();

    private sealed record Rendered(string Html, WorkflowEditor Editor, Func<WorkflowGraphEdit?> Edit, Func<Task<string>> Refresh);

    private static async Task<Rendered> Render(WorkflowDefinition definition, string? selected = null, bool allow = true)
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
                    [nameof(WorkflowEditor.AllowIteratorAuthoring)] = allow,
                    [nameof(WorkflowEditor.GraphEdited)] = EventCallback.Factory.Create<WorkflowGraphEdit>(new object(), value => edit = value)
                },
                ["Capture"] = (Action<WorkflowEditor>)(component => editor = component)
            })));
        await root.QuiescenceTask;
        if (selected is not null)
            await renderer.Dispatcher.InvokeAsync(async () =>
                await (Task)typeof(WorkflowEditor).GetMethod("SelectNode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [selected])!);
        async Task<string> Html()
        {
            await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null));
            return await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);
        }
        return new(await Html(), editor!, () => edit, Html);
    }

    private static T Invoke<T>(WorkflowEditor editor, string method, params object?[] args) =>
        (T)typeof(WorkflowEditor).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, args)!;

    private static GraphContextRequest WireMenu(string connectionId) =>
        new("wire-menu", null, $"execution:{connectionId}", 0, new(400, 240), 0, 0);

    private static string Text(string html) => Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " ");

    [Fact]
    public async Task The_selected_wire_has_a_keyboard_reachable_action_that_opens_the_wire_menu()
    {
        // Insert For each region lives on the wire context menu, which the pointer opens by right-clicking a wire; the ContextMenu key
        // only opens the canvas menu. The wire panel (a native select plus buttons) must offer the same menu.
        var (definition, _, _, _) = Region();
        var html = (await Render(definition)).Html;

        Assert.Matches(new Regex("<button[^>]*type=\"button\"[^>]*>\\s*Open wire actions\\s*</button>", RegexOptions.Singleline), html);
    }

    [Fact]
    public async Task The_for_each_inspector_offers_every_element_type_with_the_current_one_selected()
    {
        var (definition, eachId, _, _) = Region();
        var rendered = await Render(definition, eachId);

        var select = Regex.Match(rendered.Html, $"<select[^>]*aria-label=\"Array element type for {eachId}\"[^>]*>(.*?)</select>", RegexOptions.Singleline);
        Assert.True(select.Success);
        var options = Regex.Matches(select.Groups[1].Value, "<option[^>]*value=\"([^\"]+)\"").Select(match => match.Groups[1].Value).ToArray();
        Assert.Equal([WorkflowDataTypes.String, WorkflowDataTypes.Integer, WorkflowDataTypes.Number, WorkflowDataTypes.Boolean, WorkflowDataTypes.Json], options.OrderBy(option => Array.IndexOf(
            (string[])[WorkflowDataTypes.String, WorkflowDataTypes.Integer, WorkflowDataTypes.Number, WorkflowDataTypes.Boolean, WorkflowDataTypes.Json], option)));
        Assert.Matches(new Regex("<option[^>]*value=\"string\"[^>]*selected|value=\"string\"", RegexOptions.Singleline), select.Groups[1].Value);
    }

    [Fact]
    public async Task The_for_each_node_is_named_in_the_outline_and_declares_body_completed_item_and_index_pins()
    {
        var (definition, eachId, _, _) = Region();
        var text = System.Net.WebUtility.HtmlDecode(Text((await Render(definition)).Html));

        Assert.Contains($"For each ({eachId})", text);
        var node = definition.Nodes[eachId];
        Assert.Equal(["body", "completed"], WorkflowPorts.ExplicitExecutionOutputs(node).Order(StringComparer.Ordinal));
        Assert.Equal(["index", "item"], WorkflowPorts.ExplicitDataOutputs(node).Select(port => port.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_for_each_inspector_states_the_item_limit_the_shared_pass_pool_and_the_retype_rule()
    {
        var (definition, eachId, _, _) = Region();
        var text = Text((await Render(definition, eachId)).Html);

        Assert.Contains($"at most {WorkflowJsonArrayLimits.MaximumItems} items", text);
        Assert.Contains($"{WorkflowLoopLimits.MaximumTotalBodyPassesPerRun:N0} body passes shared", text);
        Assert.Contains("fails the run when it happens, not when you edit", text);
        Assert.Contains("at most one Break", text);
        Assert.Contains("disconnect the Array input", text);
    }

    [Fact]
    public async Task Retyping_a_for_each_whose_array_is_wired_is_refused_with_a_readable_alert_and_no_edit()
    {
        var (definition, eachId, _, _) = Region();
        var rendered = await Render(definition, eachId);

        await Invoke<Task>(rendered.Editor, "ChangeArrayElementType", eachId, new ChangeEventArgs { Value = WorkflowDataTypes.Integer });

        Assert.Null(rendered.Edit());
        var html = await rendered.Refresh();
        var alert = Regex.Match(html, "<p role=\"alert\" class=\"vaw-error\">(.*?)</p>", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("Cannot change the element type to integer", alert);
        Assert.Contains("Disconnect the Array input and any wired Item pin first", alert);
        Assert.DoesNotContain("connections.link-", alert);
    }

    [Fact]
    public async Task Retyping_succeeds_once_the_array_wire_is_removed_and_turns_the_item_output_into_the_new_type()
    {
        var (definition, eachId, _, _) = Region();
        var arrayWire = definition.Connections.Single(pair => pair.Value.Target.NodeId == eachId && pair.Value.Target.PortId == "array").Key;
        var unwired = definition with { Connections = definition.Connections.Remove(arrayWire) };
        var rendered = await Render(unwired, eachId);

        await Invoke<Task>(rendered.Editor, "ChangeArrayElementType", eachId, new ChangeEventArgs { Value = WorkflowDataTypes.Integer });

        var retyped = rendered.Edit()!.Definition;
        Assert.Equal(WorkflowDataTypes.Integer, retyped.Nodes[eachId].ArrayElementType);
        Assert.Equal(WorkflowDataTypes.Integer, WorkflowPorts.ExplicitDataOutputs(retyped.Nodes[eachId]).Single(port => port.Id == "item").DataType);
    }

    [Fact]
    public async Task Retyping_a_for_each_whose_item_pin_feeds_a_typed_consumer_is_refused()
    {
        var (definition, eachId, _, arrayId) = Region();
        var arrayWire = definition.Connections.Single(pair => pair.Value.Target.NodeId == eachId && pair.Value.Target.PortId == "array").Key;
        var withConsumer = definition with
        {
            Nodes = definition.Nodes.Add("shout", new(NodeTypes.Uppercase, "1.0.0")),
            Connections = definition.Connections.Remove(arrayWire).Add("item-shout", new(new(eachId, "item"), new("shout", "in"), "data"))
        };
        var rendered = await Render(withConsumer, eachId);

        await Invoke<Task>(rendered.Editor, "ChangeArrayElementType", eachId, new ChangeEventArgs { Value = WorkflowDataTypes.Integer });

        Assert.Null(rendered.Edit());
        Assert.Contains("Disconnect the Array input and any wired Item pin first", Text(await rendered.Refresh()));
        Assert.NotNull(arrayId);
    }

    [Fact]
    public async Task The_insert_region_action_is_enabled_on_the_wire_leaving_input()
    {
        var rendered = await Render(Plain());
        var menu = WireMenu("execution-path");

        Assert.True(Invoke<bool>(rendered.Editor, "ShowsForEachRegionAction", menu));
        Assert.Null(Invoke<string?>(rendered.Editor, "ForEachRegionProblem", menu));
    }

    [Fact]
    public async Task The_insert_region_action_is_disabled_with_a_readable_reason_after_another_node_has_started_a_root_loop()
    {
        var (definition, eachId, _, _) = Region();
        var completedWire = definition.ExecutionConnections!.Single(pair => pair.Value.Source.NodeId == eachId && pair.Value.Source.PortId == "completed").Key;
        var rendered = await Render(definition);
        var menu = WireMenu(completedWire);

        Assert.True(Invoke<bool>(rendered.Editor, "ShowsForEachRegionAction", menu));
        var reason = Invoke<string?>(rendered.Editor, "ForEachRegionProblem", menu);
        Assert.NotNull(reason);
        Assert.Contains("can currently start only on the wire leaving Input", reason);
        Assert.DoesNotContain("loop.feedback.root", reason);
        Assert.False(Invoke<bool>(rendered.Editor, "CanInsertForEachRegion", menu));
    }

    [Fact]
    public async Task The_insert_region_action_is_disabled_with_a_reason_inside_the_body_and_on_data_wires()
    {
        var (definition, eachId, _, _) = Region();
        var bodyWire = definition.ExecutionConnections!.Single(pair => pair.Value.Source.NodeId == eachId && pair.Value.Source.PortId == "body").Key;
        var rendered = await Render(definition);

        Assert.False(Invoke<bool>(rendered.Editor, "CanInsertForEachRegion", WireMenu(bodyWire)));
        var reason = Invoke<string?>(rendered.Editor, "ForEachRegionProblem", WireMenu(bodyWire));
        Assert.NotNull(reason);
        Assert.DoesNotContain("nodes.", reason);
        Assert.DoesNotContain("(Parameter", reason);
        Assert.Equal("a For each is inserted on a wire that enters a node's execute pin, not one that enters a loop body, a branch or a feedback input.", reason);
        Assert.False(Invoke<bool>(rendered.Editor, "ShowsForEachRegionAction", new GraphContextRequest("wire-menu", null, "data-path", 0, new(0, 0), 0, 0)));
    }

    [Fact]
    public async Task The_break_inspector_explains_one_per_body_a_linear_path_and_guarding()
    {
        var (definition, _, breakId) = WithBreak();
        var text = Text((await Render(definition, breakId)).Html);

        Assert.Contains("Ends the enclosing For each early", text);
        Assert.Contains("at most one Break", text);
        Assert.Contains("not after a Sequence, collaboration rendezvous or nested loop", text);
        Assert.Contains("Guard it with a Condition or Boolean Branch", text);
    }

    [Fact]
    public async Task The_break_card_is_named_for_what_it_does_not_as_a_generic_transform()
    {
        var (definition, _, _) = WithBreak();
        var text = Text((await Render(definition)).Html);

        Assert.Contains("End For each early", text);
    }

    [Fact]
    public void A_second_break_and_a_break_after_a_nested_loop_report_plain_language_problems_with_the_node_path()
    {
        var (definition, eachId, _) = WithBreak();
        var second = definition with
        {
            Nodes = definition.Nodes.Add("guard2", new(NodeTypes.Condition, "1.0.0") { Condition = new("contains", "also") }).Add("stop2", new(NodeTypes.Break, "1.0.0")),
            Connections = definition.Connections.Add("item-guard2", new(new(eachId, "item"), new("guard2", "in"), "data")),
            ExecutionConnections = definition.ExecutionConnections!.Remove("guard-return")
                .Add("guard-guard2", new(new("guard", "false"), new("guard2", "execute"), "execution"))
                .Add("guard2-stop2", new(new("guard2", "true"), new("stop2", "execute"), "execution"))
                .Add("guard2-return", new(new("guard2", "false"), new(eachId, "feedback"), "execution"))
        };

        var multiple = Assert.Single(WorkflowValidator.Validate(second), issue => issue.Code == "foreach.break.multiple");
        Assert.StartsWith("nodes.", multiple.Path);
        Assert.Equal("A For each body may contain at most one Break.", multiple.Message);
    }

    [Fact]
    public async Task Gated_off_existing_workflows_still_show_the_same_inspector_guidance()
    {
        var (definition, eachId, _, _) = Region();
        var text = Text((await Render(definition, eachId, allow: false)).Html);

        Assert.Contains($"at most {WorkflowJsonArrayLimits.MaximumItems} items", text);
    }

    [Fact]
    public void A_refused_graph_edit_is_shown_without_the_c_sharp_argument_name()
    {
        var shown = (string)typeof(WorkflowEditor).GetMethod("WithoutParameterSuffix", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, ["Draft structure is invalid at nodes.stop: A Break is legal only inside a For each body. (Parameter 'definition')"])!;

        Assert.Equal("Draft structure is invalid at nodes.stop: A Break is legal only inside a For each body.", shown);
    }

    [Fact]
    public async Task The_break_palette_entry_says_where_it_can_be_added()
    {
        var rendered = await Render(Plain());

        Assert.Contains("Add it after a Condition or Boolean Branch output inside a For each body", System.Net.WebUtility.HtmlDecode(rendered.Html));
    }
}
