using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

public sealed class StartContextViewerTests
{
    private static async Task<string> Render(WorkflowStartContext? context)
    {
        var revision = WorkflowRevision.Create(WorkflowTemplates.Create("reverse"), "test");
        var header = new RunHeader(Guid.NewGuid(), revision.RevisionId, null, "test", DateTimeOffset.UtcNow, revision.ContentHash,
            revision.Definition, "in") { StartContext = context };
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<WorkflowRunViewer>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(WorkflowRunViewer.Snapshot)] = new RunSnapshot(header, []) }))).ToHtmlString());
    }

    [Fact]
    public async Task StartContextLineIsLabelledHostAssertedAndEncodesLabels()
    {
        var html = await Render(new(WorkflowStartContext.CurrentSchema, "sample.api", Guid.NewGuid(), Guid.NewGuid(), "echo")
        { RequestId = "req-<b>1</b>", Actor = "alice" });
        Assert.Contains("Start context (host-asserted)", html);
        Assert.Contains("operation echo of sample.api", html);
        Assert.Contains("actor alice", html);
        Assert.Contains("req-&lt;b&gt;1&lt;/b&gt;", html);
        Assert.DoesNotContain("<b>1</b>", html);
    }

    [Fact]
    public async Task OrdinaryRunRendersNoStartContextLine() =>
        Assert.DoesNotContain("Start context", await Render(null));
}
