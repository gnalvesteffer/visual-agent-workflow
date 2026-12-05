using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Hosting;
using VisualAgentWorkflow.Studio.Components;
using Xunit;

namespace VisualAgentWorkflow.Studio.Tests;

/// <summary>Decision 0070 increment 3: Settings tells the operator whether the host-wide Sequence abandon grace is set and how to set it.</summary>
public sealed class RunHostPolicyRenderingTests
{
    private static async Task<string> Render(SequenceDrainOptions options)
    {
        using var services = new ServiceCollection().AddLogging().AddSingleton(options).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return System.Net.WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<RunHostPolicy>(ParameterView.Empty)).ToHtmlString()));
    }

    [Fact]
    public async Task An_unset_grace_says_marked_workflows_are_refused_and_names_the_setting_and_the_environment_variable()
    {
        var html = await Render(new SequenceDrainOptions());

        Assert.Contains("data-sequence-abandon-grace=\"unset\"", html);
        Assert.Contains("Not set.", html);
        Assert.Contains("is refused when a run starts", html);
        Assert.Contains("WorkflowStudio:SequenceAbandonGrace", html);
        Assert.Contains("WorkflowStudio__SequenceAbandonGrace=30", html);
        Assert.Contains("at most 24 hours", html);
    }

    [Fact]
    public async Task A_configured_grace_shows_its_seconds_and_the_outcome_unknown_warning()
    {
        var html = await Render(new SequenceDrainOptions(TimeSpan.FromSeconds(5)));

        Assert.Contains("data-sequence-abandon-grace=\"5\"", html);
        Assert.Contains("5 seconds.", html);
        Assert.Contains("read reconciliation, not run status", html);
        Assert.DoesNotContain("Not set.", html);
    }

    [Fact]
    public async Task The_grace_reads_the_same_configuration_key_the_host_uses()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [StudioSequenceDrainSetting.Key] = "7.5" }).Build();

        var html = await Render(StudioSequenceDrainSetting.FromConfiguration(configuration));

        Assert.Contains("7.5 seconds.", html);
    }
}
