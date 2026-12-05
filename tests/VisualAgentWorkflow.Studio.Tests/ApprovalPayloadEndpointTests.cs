using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.Studio.Tests;

/// <summary>
/// Decision 0075 write-side slice, gate 5 (route). Drives the real route handler over Kestrel on an ephemeral loopback port with a
/// real runtime. The development containment middleware lives in Program.cs and is not mounted here; it is checked against the
/// running Studio separately. Nothing here is a production control.
/// </summary>
public sealed class ApprovalPayloadEndpointTests : IAsyncLifetime
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-studio-payload-" + Guid.NewGuid());
    private WebApplication app = null!;
    private LocalWorkflowRuntime runtime = null!;
    private HttpClient http = null!;

    private static WorkflowDefinition Definition() => GraphEditing.InsertApprovalBefore(
        WorkflowEditing.ReplaceNode(WorkflowTemplates.Create("uppercase"), "step-1", new(NodeTypes.McpTool, "1.0.0", new("fixture.tool", new string('0', 64)))), "step-1");

    public async Task InitializeAsync()
    {
        runtime = new LocalWorkflowRuntime(new FileRunJournal(Path.Combine(directory, "runs")), NullLogger<LocalWorkflowRuntime>.Instance, new Broker()) { ProtectApprovalPayloads = true };
        await runtime.StartAsync(CancellationToken.None);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IWorkflowApprovalPayloadReader>(runtime);
        app = builder.Build();
        app.MapApprovalPayloadRoute();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        http = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        http.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        await runtime.StopAsync(CancellationToken.None);
        runtime.Dispose();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private async Task<(Guid RunId, WorkflowApprovalRequest Request)> WaitingRun(string input)
    {
        var run = await runtime.StartRunAsync(Definition(), input);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            if (WorkflowApprovalEvidence.Pending((await runtime.GetRunAsync(run.Header.RunId))!) is { } request) return (run.Header.RunId, request);
            await Task.Delay(10, deadline.Token);
        }
    }

    private static string Path_(Guid run, Guid request) => $"/api/runs/{run}/approvals/{request}/payload";

    [Fact]
    public async Task LivePendingProtectedRequestReturnsTheExactInputWithNoStore()
    {
        var (runId, request) = await WaitingRun("sentinel-8e41 \U0001F30D \"q\"");
        var response = await http.GetAsync(Path_(runId, request.RequestId));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains("no-cache", response.Headers.Pragma.ToString());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("sentinel-8e41 \U0001F30D \"q\"", body.RootElement.GetProperty("input").GetString());
        Assert.Equal(request.ActionHash, body.RootElement.GetProperty("actionHash").GetString());
        Assert.Equal(request.Payload!.Commitment, body.RootElement.GetProperty("commitment").GetString());
        await runtime.CancelRunAsync(runId);
    }

    [Fact]
    public async Task SettledOrStaleRequestReturnsNoPayloadAndUnknownIdsReturn404EachWithNoStore()
    {
        var (runId, request) = await WaitingRun("settle-me-5c0d");
        await runtime.DecideApprovalAsync(runId, request.RequestId, request.ActionHash, true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!(await runtime.GetRunAsync(runId))!.IsTerminal) await Task.Delay(10, deadline.Token);

        var settled = await http.GetAsync(Path_(runId, request.RequestId));
        Assert.Equal(HttpStatusCode.Conflict, settled.StatusCode);
        Assert.Equal("no-store", settled.Headers.CacheControl?.ToString());
        var text = await settled.Content.ReadAsStringAsync();
        Assert.DoesNotContain("settle-me-5c0d", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("protected-unavailable", text);

        foreach (var path in new[] { Path_(Guid.NewGuid(), request.RequestId), Path_(runId, Guid.NewGuid()) })
        {
            var missing = await http.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("no-store", missing.Headers.CacheControl?.ToString());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/runs/not-a-guid/approvals/x/payload")).StatusCode);
    }

    [Fact]
    public async Task AFlagOffRuntimeNeverServesAnInputThroughTheRoute()
    {
        using var plain = new LocalWorkflowRuntime(new FileRunJournal(Path.Combine(directory, "plain")), NullLogger<LocalWorkflowRuntime>.Instance, new Broker());
        await plain.StartAsync(CancellationToken.None);
        try
        {
            var run = await plain.StartRunAsync(Definition(), "plain-input-77");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            WorkflowApprovalRequest? request;
            while ((request = WorkflowApprovalEvidence.Pending((await plain.GetRunAsync(run.Header.RunId))!)) is null) await Task.Delay(10, deadline.Token);
            var result = await ((IWorkflowApprovalPayloadReader)plain).ReadApprovalPayloadAsync(run.Header.RunId, request.RequestId);
            Assert.Equal(ApprovalPayloadState.LegacyPlaintext, result!.State);
            Assert.Null(result.Input);
            await plain.CancelRunAsync(run.Header.RunId);
        }
        finally { await plain.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public void TheStudioSettingIsOffUnlessAnOperatorOptsIntoTheExperiment()
    {
        IConfiguration Config(params (string, string)[] values) => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Item1, v => (string?)v.Item2)).Build();
        Assert.False(StudioApprovalPayloadSetting.FromConfiguration(Config()).ProtectApprovalPayloads);
        Assert.False(StudioApprovalPayloadSetting.FromConfiguration(Config(("WorkflowStudio:ExperimentalProtectApprovalPayloads", "false"))).ProtectApprovalPayloads);
        Assert.True(StudioApprovalPayloadSetting.FromConfiguration(Config(("WorkflowStudio:ExperimentalProtectApprovalPayloads", "true"))).ProtectApprovalPayloads);
        // The unrelated Studio keys never enable it.
        Assert.False(StudioApprovalPayloadSetting.FromConfiguration(Config(("WorkflowStudio:AllowIteratorAuthoring", "true"), ("WorkflowStudio:RunStore", "sqlite"))).ProtectApprovalPayloads);
    }

    private sealed class Broker : INodeToolBroker
    {
        public Task<IReadOnlyList<ToolBindingDescriptor>> ListBindingsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
        public INodeToolScope OpenScope(NodeInvocationContext invocation) => new Scope();
        private sealed class Scope : INodeToolScope
        {
            public Task<IReadOnlyList<ToolBindingDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
            public Task<string> InvokeAsync(string bindingId, string input, CancellationToken cancellationToken = default) => Task.FromResult(input.ToUpperInvariant());
            public Task<string> InvokeJsonAsync(string bindingId, JsonElement arguments, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
