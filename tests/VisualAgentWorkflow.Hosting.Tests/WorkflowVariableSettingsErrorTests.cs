using System.Collections.Immutable;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Found while driving the For each accumulation guide in the real Studio: choosing Add variable with no ID showed
/// the C# argument name ("(Parameter 'id')") after the author guidance. The Core editing helpers throw
/// <see cref="ArgumentException"/>, whose Message ends with that suffix, and the settings panel printed it verbatim.
/// </summary>
public sealed class WorkflowVariableSettingsErrorTests
{
    [Fact]
    public async Task Adding_a_variable_without_an_id_shows_the_guidance_without_the_c_sharp_argument_name()
    {
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "w", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty.Add("input", new(NodeTypes.Input, "1.0.0")),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty);
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var renderer = new HtmlRenderer(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        WorkflowVariableSettings? panel = null;
        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent<ComponentLifecycleTests.CaptureHost<WorkflowVariableSettings>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["ChildParameters"] = new Dictionary<string, object?> { [nameof(WorkflowVariableSettings.Definition)] = definition },
                ["Capture"] = (Action<WorkflowVariableSettings>)(component => panel = component)
            })));
        await root.QuiescenceTask;

        await renderer.Dispatcher.InvokeAsync(() => (Task)typeof(WorkflowVariableSettings)
            .GetMethod("AddVariable", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null)!);
        await renderer.Dispatcher.InvokeAsync(() => typeof(ComponentBase)
            .GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null));
        var html = System.Net.WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(root.ToHtmlString));

        Assert.Contains("Variable IDs use lowercase letters, digits, dashes, and underscores", html);
        Assert.DoesNotContain("(Parameter '", html);
    }
}
