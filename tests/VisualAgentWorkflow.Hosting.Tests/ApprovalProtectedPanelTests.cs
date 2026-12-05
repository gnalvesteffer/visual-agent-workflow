// The harness below needs Renderer/RenderBatch; this is a test-only use of those framework-internal-ish types (BL0006).
#pragma warning disable BL0006
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0075 write-side slice, gate 5 (panel). The panel fetches the exact input of a protected request on demand and keeps
/// the decision controls disabled until a verified input for exactly this request has been read. Static server rendering only;
/// pointer and keyboard behaviour is checked in a real browser separately.
/// </summary>
public sealed class ApprovalProtectedPanelTests
{
    private const string Input = "<script>panel-input</script> \U0001F30D";

    private static (RunSnapshot Snapshot, WorkflowApprovalRequest Request) Waiting(bool protect = true, string input = Input)
    {
        var graph = GraphEditing.InsertApprovalBefore(WorkflowEditing.ReplaceNode(WorkflowTemplates.Create("uppercase"), "step-1",
            new(NodeTypes.McpTool, "1.0.0", new("fixture.tool", new string('0', 64)))), "step-1");
        var approval = graph.Nodes.Single(n => n.Value.Type == NodeTypes.Approval).Key;
        var revision = WorkflowRevision.Create(graph, "fixture");
        var id = Guid.NewGuid();
        var invocation = Guid.NewGuid();
        var protection = protect ? ApprovalPayloadProtection.Create(input) : null;
        var action = new WorkflowApprovalAction(id, revision.RevisionId, revision.ContentHash, approval, invocation,
            "step-1", Guid.NewGuid(), graph.Nodes["step-1"].Tool!, input, WorkflowApprovalAction.HashInput(input)) { Protection = protection };
        var prompt = graph.Nodes[approval].Approval!.Prompt;
        var request = new WorkflowApprovalRequest(Guid.NewGuid(), protect ? action.ForEvidence() : action, action.ComputeBoundHash(), prompt, DateTimeOffset.UtcNow) { Payload = protection?.Descriptor };
        var snapshot = new RunSnapshot(new(id, revision.RevisionId, null, "fixture", revision.CreatedAt, revision.ContentHash, graph, "input"),
            [new(id, revision.RevisionId, 1, DateTimeOffset.UtcNow, ExecutionEventKinds.ApprovalRequested, approval, invocation,
                Data: JsonSerializer.Serialize(request, JsonSerializerOptions.Web))]);
        Assert.Equal(request, WorkflowApprovalEvidence.Pending(snapshot));
        return (snapshot, request);
    }

    private static async Task<string> Render(RunSnapshot snapshot, IWorkflowApprovalClient? client, IWorkflowApprovalPayloadReader? reader, bool canDecide)
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<WorkflowApprovalPanel>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(WorkflowApprovalPanel.Snapshot)] = snapshot, [nameof(WorkflowApprovalPanel.Client)] = client,
                [nameof(WorkflowApprovalPanel.PayloadReader)] = reader, [nameof(WorkflowApprovalPanel.CanDecide)] = canDecide
            }));
            return root.ToHtmlString();
        });
    }

    private static bool ButtonsDisabled(string html) =>
        Regex.Matches(html, @"<button[^>]*>(Approve|Reject) recorded action</button>").All(m => m.Value.Contains("disabled"));
    private static int ButtonCount(string html) => Regex.Matches(html, @"(Approve|Reject) recorded action</button>").Count;

    [Fact]
    public async Task LiveProtectedRequestFetchesAndShowsTheExactEscapedInputAndNoInputFingerprint()
    {
        var (snapshot, request) = Waiting();
        var reader = new Reader(new(ApprovalPayloadState.Protected, request.RequestId, request.ActionHash, request.Payload!.Commitment, Input));
        var html = await Render(snapshot, new Client(), reader, canDecide: true);
        Assert.Equal(1, reader.Calls);
        Assert.Contains("&lt;script&gt;panel-input&lt;/script&gt;", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("Input commitment: " + request.Payload.Commitment, html);
        Assert.DoesNotContain("Input fingerprint", html);
        Assert.Contains("<details open>", html);
        Assert.Equal(2, ButtonCount(html));
    }

    [Theory]
    [InlineData("unavailable-state")]
    [InlineData("null-result")]
    [InlineData("throws")]
    [InlineData("other-request")]
    [InlineData("other-hash")]
    [InlineData("other-commitment")]
    [InlineData("wrong-length")]
    [InlineData("no-reader")]
    public async Task UnavailableOrMismatchedPayloadNeverShowsAnInputAndKeepsTheControlsDisabled(string scenario)
    {
        var (snapshot, request) = Waiting();
        var good = new ApprovalPayloadReadResult(ApprovalPayloadState.Protected, request.RequestId, request.ActionHash, request.Payload!.Commitment, "attacker-supplied");
        var reader = scenario switch
        {
            "unavailable-state" => new Reader(good with { State = ApprovalPayloadState.ProtectedUnavailable, Input = null }),
            "null-result" => new Reader(null),
            "throws" => new Reader(null, throws: true),
            "other-request" => new Reader(good with { RequestId = Guid.NewGuid() }),
            "other-hash" => new Reader(good with { ActionHash = new string('0', 64) }),
            "other-commitment" => new Reader(good with { Commitment = new string('1', 64) }),
            "wrong-length" => new Reader(good),
            _ => null
        };
        var html = await Render(snapshot, new Client(), reader, canDecide: true);
        Assert.DoesNotContain("attacker-supplied", html);
        Assert.DoesNotContain("panel-input", html);
        Assert.Contains("The exact input is not available from this process", html);
        Assert.Equal(2, ButtonCount(html));
        Assert.True(ButtonsDisabled(html));
    }

    [Fact]
    public async Task HistoricalPositionOrReadOnlyClientNeverFetchesAndExplainsTheInputIsNotStored()
    {
        var (snapshot, request) = Waiting();
        var reader = new Reader(new(ApprovalPayloadState.Protected, request.RequestId, request.ActionHash, request.Payload!.Commitment, Input));
        var scrubbed = await Render(snapshot, new Client(), reader, canDecide: false);
        var readOnly = await Render(snapshot, null, reader, canDecide: true);
        Assert.Equal(0, reader.Calls);
        foreach (var html in new[] { scrubbed, readOnly })
        {
            Assert.Contains("The exact input is not stored in this history", html);
            Assert.DoesNotContain("panel-input", html);
            Assert.Equal(0, ButtonCount(html));
            Assert.Contains("Input commitment", html);
        }
    }

    [Fact]
    public async Task LegacyRequestStillShowsItsInputFingerprintAndInputWithoutAReader()
    {
        var (snapshot, _) = Waiting(protect: false);
        var html = await Render(snapshot, new Client(), reader: null, canDecide: true);
        Assert.Contains("Input fingerprint: " + WorkflowApprovalAction.HashInput(Input), html);
        Assert.Contains("&lt;script&gt;panel-input&lt;/script&gt;", html);
        Assert.DoesNotContain("Input commitment", html);
        Assert.Equal(2, ButtonCount(html));
    }

    /// <summary>
    /// Static HtmlRenderer never runs after-render, so the panel stays "not interactive" and every button is disabled. This harness
    /// renders the real component through a bare Renderer, which does run it, then calls the panel's own Decide handler.
    /// </summary>
    private sealed class InteractiveRenderer(IServiceProvider services, ILoggerFactory loggers) : Renderer(services, loggers)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override void HandleException(Exception exception) => throw exception;
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public async Task<WorkflowApprovalPanel> Mount(RunSnapshot snapshot, IWorkflowApprovalClient client, IWorkflowApprovalPayloadReader? reader)
        {
            var panel = new WorkflowApprovalPanel();
            await Dispatcher.InvokeAsync(async () =>
            {
                var id = AssignRootComponentId(panel);
                await RenderRootComponentAsync(id, ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(WorkflowApprovalPanel.Snapshot)] = snapshot, [nameof(WorkflowApprovalPanel.Client)] = client,
                    [nameof(WorkflowApprovalPanel.PayloadReader)] = reader, [nameof(WorkflowApprovalPanel.CanDecide)] = true
                }));
            });
            return panel;
        }
        public Task Decide(WorkflowApprovalPanel panel, bool approve) => Dispatcher.InvokeAsync(() =>
            (Task)typeof(WorkflowApprovalPanel).GetMethod("Decide", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(panel, [approve])!);
    }

    [Theory]
    [InlineData("good", true)]
    [InlineData("unavailable", false)]
    [InlineData("no-reader", false)]
    [InlineData("other-hash", false)]
    public async Task ADecisionIsSubmittedOnlyAfterAVerifiedInputForExactlyThisRequestWasRead(string scenario, bool expectDecision)
    {
        var (snapshot, request) = Waiting();
        var good = new ApprovalPayloadReadResult(ApprovalPayloadState.Protected, request.RequestId, request.ActionHash, request.Payload!.Commitment, Input);
        IWorkflowApprovalPayloadReader? reader = scenario switch
        {
            "good" => new Reader(good),
            "unavailable" => new Reader(good with { State = ApprovalPayloadState.ProtectedUnavailable, Input = null }),
            "other-hash" => new Reader(good with { ActionHash = new string('0', 64) }),
            _ => null
        };
        var client = new Client();
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var renderer = new InteractiveRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var panel = await renderer.Mount(snapshot, client, reader);
        await renderer.Decide(panel, true);
        Assert.Equal(expectDecision ? 1 : 0, client.Decisions);
        if (expectDecision) Assert.Equal((request.RequestId, request.ActionHash, true), client.Last);
    }

    [Fact]
    public async Task ALegacyRequestCanStillBeDecidedWithoutAReader()
    {
        var (snapshot, request) = Waiting(protect: false);
        var client = new Client();
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var renderer = new InteractiveRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Decide(await renderer.Mount(snapshot, client, null), false);
        Assert.Equal((request.RequestId, request.ActionHash, false), client.Last);
    }

    private sealed class Client : IWorkflowApprovalClient
    {
        public int Decisions { get; private set; }
        public (Guid, string, bool) Last { get; private set; }
        public Task DecideApprovalAsync(Guid runId, Guid requestId, string actionHash, bool approve)
        {
            Decisions++; Last = (requestId, actionHash, approve);
            return Task.CompletedTask;
        }
    }

    private sealed class Reader(ApprovalPayloadReadResult? result, bool throws = false) : IWorkflowApprovalPayloadReader
    {
        public int Calls { get; private set; }
        public Task<ApprovalPayloadReadResult?> ReadApprovalPayloadAsync(Guid runId, Guid requestId, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (throws) throw new InvalidOperationException("reader failed: secret detail");
            return Task.FromResult(result);
        }
    }
}
