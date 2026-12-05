using Microsoft.Extensions.Logging.Abstractions;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.Mcp.Tests;

/// <summary>
/// Decision 0075 Stage 0(a), real-broker leg: the Hosting scan uses a fixture broker, so this runs an approved
/// Approval-to-MCP run through the production McpToolBroker (stdio demo.reverse) and pins which event kinds persist the
/// approved input or the tool's result. Result text is included because the demo tool reverses its input.
/// </summary>
[Collection(McpStdioCollection.Name)]
public sealed class ApprovalRealBrokerSinkTests : IDisposable
{
    private const string Sentinel = "sentinel-7c1e9a52b04d";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-approval-real-" + Guid.NewGuid());

    // "kind@node" of every persisted event whose serialized form contains the input or its reversal, approved run.
    private static readonly string[] ConfirmedEventSinks =
    [
        "approval.requested@approval",
        "connection.received@approval",
        "connection.received@output",
        "connection.received@step-1",
        "node.completed@approval",
        "node.completed@input",
        "node.completed@output",
        "node.started@approval",
        "node.started@input",
        "run.completed@"
    ];

    [Fact]
    public async Task RealBrokerKeepsTheApprovedInputAndResultOutOfToolEventsButNotOutOfNodeAndRunEvents()
    {
        var broker = BrokerTests.CreateBroker();
        var binding = (await broker.ListBindingsAsync()).Single(b => b.BindingId == "demo.reverse");
        var definition = GraphEditing.InsertApprovalBefore(WorkflowEditing.ReplaceNode(WorkflowTemplates.Create("uppercase"), "step-1",
            new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest(binding.BindingId, binding.ContractHash) { DescriptionHash = binding.DescriptionHash })), "step-1");
        var store = new FileRunJournal(directory);
        using var runtime = new LocalWorkflowRuntime(store, NullLogger<LocalWorkflowRuntime>.Instance, broker);
        await runtime.StartAsync(CancellationToken.None);
        Guid runId;
        try
        {
            runId = (await runtime.StartRunAsync(definition, Sentinel)).Header.RunId;
            var waiting = await WaitFor(runtime, runId, r => r.Status == "waiting-approval");
            var request = WorkflowApprovalEvidence.Pending(waiting)!;
            await runtime.DecideApprovalAsync(runId, request.RequestId, request.ActionHash, true);
            Assert.Equal("completed", (await WaitFor(runtime, runId, r => r.IsTerminal)).Status);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }

        var reversed = new string(Sentinel.Reverse().ToArray());
        var sinks = store.Get(runId)!.Events.Where(e => Mentions(e, Sentinel) || Mentions(e, reversed))
            .Select(e => $"{e.Kind}@{System.Text.RegularExpressions.Regex.Replace(e.NodeId ?? "", "approval-[0-9a-f]{32}", "approval")}")
            .Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.True(ConfirmedEventSinks.SequenceEqual(sinks),
            $"Decision 0075 real-broker sink list changed. Expected [{string.Join("; ", ConfirmedEventSinks)}] observed [{string.Join("; ", sinks)}]");
        Assert.Contains(store.Get(runId)!.Events, e => e.Kind == ExecutionEventKinds.ToolAuthorized);
        Assert.Contains(store.Get(runId)!.Events, e => e.Kind == ExecutionEventKinds.ToolCompleted);
    }

    private static bool Mentions(ExecutionEvent e, string text) => System.Text.Json.JsonSerializer.Serialize(e, System.Text.Json.JsonSerializerOptions.Web).Contains(text, StringComparison.OrdinalIgnoreCase);

    private static async Task<RunSnapshot> WaitFor(LocalWorkflowRuntime runtime, Guid id, Func<RunSnapshot, bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var run = (await runtime.GetRunAsync(id))!;
            if (condition(run)) return run;
            await Task.Delay(20, deadline.Token);
        }
    }

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
}
