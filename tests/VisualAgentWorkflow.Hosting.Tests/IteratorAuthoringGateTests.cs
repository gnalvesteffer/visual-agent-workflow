using System.Collections.Immutable;
using System.Reflection;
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
/// The editor/host-level preview gate on creating For each and Break (adversarial review 2026-12-03).
/// It gates creation only: existing iterator nodes keep loading, rendering, editing, validating and running.
/// </summary>
public sealed class IteratorAuthoringGateTests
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

    private static WorkflowDefinition WithForEach() => GraphEditing.InsertForEachAtExecutionConnection(Plain(), "execution-path");

    private static ServiceProvider Services() => new ServiceCollection().AddLogging()
        .AddSingleton<Microsoft.JSInterop.IJSRuntime, NoopJsRuntime>().BuildServiceProvider();

    private static async Task<(string Html, WorkflowEditor Editor, Func<WorkflowGraphEdit?> Edit)> Render(
        WorkflowDefinition definition, bool? allow, string? selected = null)
    {
        using var services = Services();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        WorkflowEditor? editor = null;
        WorkflowGraphEdit? edit = null;
        var child = new Dictionary<string, object?>
        {
            [nameof(WorkflowEditor.Definition)] = definition,
            [nameof(WorkflowEditor.GraphEdited)] = EventCallback.Factory.Create<WorkflowGraphEdit>(new object(), value => edit = value)
        };
        if (allow is { } value) child["AllowIteratorAuthoring"] = value;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowEditor>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = child,
                ["Capture"] = (Action<WorkflowEditor>)(component => editor = component)
            })));
        await root.QuiescenceTask;
        if (selected is not null)
        {
            await renderer.Dispatcher.InvokeAsync(async () =>
                await (Task)typeof(WorkflowEditor).GetMethod("SelectNode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [selected])!);
            await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null));
        }
        return (await renderer.Dispatcher.InvokeAsync(root.ToHtmlString), editor!, () => edit);
    }

    private static GraphContextRequest WireMenu() =>
        new("wire-menu", null, "execution:execution-path", 0, new(400, 240), 0, 0);

    private static T Invoke<T>(WorkflowEditor editor, string method, params object?[] args) =>
        (T)typeof(WorkflowEditor).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, args)!;

    [Fact]
    public void The_option_is_a_public_editor_parameter_that_defaults_to_on()
    {
        var property = typeof(WorkflowEditor).GetProperty("AllowIteratorAuthoring");
        Assert.NotNull(property);
        Assert.Equal(typeof(bool), property.PropertyType);
        Assert.NotNull(property.GetCustomAttribute<ParameterAttribute>());
        Assert.True((bool)property.GetValue(Activator.CreateInstance(typeof(WorkflowEditor))!)!);
    }

    [Theory]
    [InlineData(typeof(WorkflowDesigner))]
    [InlineData(typeof(WorkflowStudio))]
    public void The_host_option_passes_through_every_component_that_wraps_the_editor(Type wrapper)
    {
        var property = wrapper.GetProperty("AllowIteratorAuthoring");
        Assert.NotNull(property);
        Assert.NotNull(property.GetCustomAttribute<ParameterAttribute>());
        Assert.True((bool)property.GetValue(Activator.CreateInstance(wrapper)!)!);
    }

    [Fact]
    public async Task The_palette_omits_for_each_and_break_when_the_operator_switches_creation_off_but_keeps_loop_and_loop_body()
    {
        var (html, _, _) = await Render(Plain(), false);
        Assert.DoesNotContain($"data-node-key=\"{NodeTypes.ForEach}\"", html);
        Assert.DoesNotContain($"data-node-key=\"{NodeTypes.Break}\"", html);
        Assert.Contains($"data-node-key=\"{NodeTypes.Loop}\"", html);
        Assert.Contains($"data-node-key=\"{NodeTypes.LoopBody}\"", html);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public async Task The_palette_offers_for_each_and_break_by_default_and_when_the_option_is_on(bool? allow)
    {
        var (html, _, _) = await Render(Plain(), allow);
        Assert.Contains($"data-node-key=\"{NodeTypes.ForEach}\"", html);
        Assert.Contains($"data-node-key=\"{NodeTypes.Break}\"", html);
    }

    [Theory]
    [InlineData(NodeTypes.ForEach)]
    [InlineData(NodeTypes.Break)]
    public async Task Adding_an_iterator_node_is_refused_when_the_option_is_off_and_allowed_when_on(string type)
    {
        var (_, off, offEdit) = await Render(Plain(), false);
        await Invoke<Task>(off, "AddLibraryNode", type, null);
        Assert.Null(offEdit());

        var (_, on, onEdit) = await Render(Plain(), true);
        await Invoke<Task>(on, "AddLibraryNode", type, null);
        Assert.Contains(onEdit()!.Definition.Nodes.Values, node => node.Type == type);
    }

    [Fact]
    public async Task The_wire_menu_hides_the_insert_for_each_region_action_when_switched_off_and_shows_it_when_on()
    {
        var (_, off, _) = await Render(Plain(), false);
        Assert.False(Invoke<bool>(off, "ShowsForEachRegionAction", WireMenu()));
        await Invoke<Task>(off, "InsertForEachRegion", WireMenu());
        Assert.DoesNotContain(off.Definition.Nodes.Values, node => node.Type == NodeTypes.ForEach);

        var (_, on, _) = await Render(Plain(), true);
        Assert.True(Invoke<bool>(on, "ShowsForEachRegionAction", WireMenu()));
        Assert.True(Invoke<bool>(on, "CanInsertForEachRegion", WireMenu()));
    }

    [Fact]
    public async Task Inserting_a_region_is_a_no_op_while_gated_and_edits_the_graph_when_on()
    {
        var (_, off, offEdit) = await Render(Plain(), false);
        await Invoke<Task>(off, "InsertForEachRegion", WireMenu());
        Assert.Null(offEdit());

        var (_, on, onEdit) = await Render(Plain(), true);
        await Invoke<Task>(on, "InsertForEachRegion", WireMenu());
        var edit = onEdit();
        Assert.NotNull(edit);
        Assert.Contains(edit.Definition.Nodes.Values, node => node.Type == NodeTypes.ForEach);
    }

    [Fact]
    public async Task An_existing_for_each_workflow_still_loads_renders_validates_and_edits_with_the_option_off()
    {
        var definition = WithForEach();
        Assert.Empty(WorkflowValidator.Validate(definition));
        var eachId = definition.Nodes.Single(pair => pair.Value.Type == NodeTypes.ForEach).Key;

        var (html, editor, _) = await Render(definition, false, eachId);

        Assert.Contains("For each", html);
        Assert.Contains($"Array element type for {eachId}", html);
        Assert.Contains("Runs the body once per array item in order.", html);
        Assert.Contains($"data-node-key=\"{NodeTypes.Loop}\"", html);
        Assert.DoesNotContain($"data-node-key=\"{NodeTypes.ForEach}\"", html);

        var change = Invoke<Task>(editor, "ChangeArrayElementType", eachId, new ChangeEventArgs { Value = WorkflowDataTypes.Integer });
        await change;
    }

    [Fact]
    public async Task Existing_iterator_nodes_can_still_be_removed_when_the_option_is_off()
    {
        var definition = WithForEach();
        var eachId = definition.Nodes.Single(pair => pair.Value.Type == NodeTypes.ForEach).Key;
        var (_, editor, _) = await Render(definition, false);
        Assert.True(Invoke<bool>(editor, "CanRemove", eachId));
    }
}
