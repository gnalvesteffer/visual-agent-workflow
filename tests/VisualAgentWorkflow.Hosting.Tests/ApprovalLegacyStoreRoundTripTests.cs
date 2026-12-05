using System.Text.Json;
using System.Text.Json.Nodes;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0075 Stage 0 (b) and (c) over the real File and SQLite stores (both read with JsonSerializerDefaults.Web):
/// a legacy approval.requested event round-trips byte-for-byte and stays actionable, and a hypothetical protected-shaped
/// request (no input, a payload member) is preserved verbatim, derives waiting-approval, is not actionable to today's
/// reader, and is still reported as an unresolved approval keyed by requestId. The protected shape is a simulation of
/// the Decision 0075 proposal; no real older build is involved.
/// </summary>
public sealed class ApprovalLegacyStoreRoundTripTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-approval-legacy-" + Guid.NewGuid());

    private static WorkflowDefinition Definition() => GraphEditing.InsertApprovalBefore(
        WorkflowEditing.ReplaceNode(WorkflowTemplates.Create("uppercase"), "step-1", new(NodeTypes.McpTool, "1.0.0", new("fixture.tool", new string('0', 64)))), "step-1");

    private IWorkflowRunStore Store(bool sqlite, string name = "store") =>
        sqlite ? new SqliteWorkflowRunStore(Path.Combine(directory, name + ".db")) : new FileRunJournal(Path.Combine(directory, name));

    public static TheoryData<bool> Stores => new() { false, true };

    private static (RunSnapshot Run, WorkflowApprovalRequest Request, ExecutionEvent Requested) Create(IWorkflowRunStore store, Func<WorkflowApprovalRequest, string> data)
    {
        var graph = Definition();
        var run = store.Create(WorkflowRevision.Create(graph, "fixture"), "caller input");
        var approvalId = graph.Nodes.Single(n => n.Value.Type == NodeTypes.Approval).Key;
        var invocation = Guid.NewGuid();
        var action = new WorkflowApprovalAction(run.Header.RunId, run.Header.RevisionId, run.Header.ContentHash, approvalId, invocation,
            "step-1", Guid.NewGuid(), graph.Nodes["step-1"].Tool!, "abc \U0001F30D \"q\"", WorkflowApprovalAction.HashInput("abc \U0001F30D \"q\""));
        var request = new WorkflowApprovalRequest(Guid.NewGuid(), action, action.ComputeHash(), graph.Nodes[approvalId].Approval!.Prompt,
            new(2026, 12, 5, 10, 11, 12, TimeSpan.Zero));
        var requested = new ExecutionEvent(run.Header.RunId, run.Header.RevisionId, 2, request.RequestedAt, ExecutionEventKinds.ApprovalRequested,
            approvalId, invocation, Data: data(request));
        store.Append(run.Header.RunId, 0, [new(run.Header.RunId, run.Header.RevisionId, 1, request.RequestedAt, ExecutionEventKinds.Started), requested]);
        return (run, request, requested);
    }

    private static string Legacy(WorkflowApprovalRequest request) => JsonSerializer.Serialize(request, JsonSerializerOptions.Web);

    private static string ProtectedShaped(WorkflowApprovalRequest request)
    {
        var node = JsonNode.Parse(Legacy(request))!.AsObject();
        var action = node["action"]!.AsObject();
        action.Remove("input");
        action.Remove("inputHash");
        node["payload"] = new JsonObject { ["state"] = "protected", ["commitment"] = new string('e', 64), ["hashVersion"] = 2 };
        return node.ToJsonString();
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task LegacyRequestRoundTripsUnchangedAndStaysActionable(bool sqlite)
    {
        var store = Store(sqlite);
        var (run, request, requested) = Create(store, Legacy);
        foreach (var reader in new[] { store, Store(sqlite) })
        {
            var read = reader.Get(run.Header.RunId)!;
            Assert.Equal(requested.Data, read.Events[1].Data);
            Assert.Equal(requested, read.Events[1]);
            Assert.Equal("waiting-approval", read.Status);
            Assert.Equal(request, WorkflowApprovalEvidence.Pending(read));
            Assert.Equal(request.Action.Input, WorkflowApprovalEvidence.Pending(read)!.Action.Input);
        }
        var work = Assert.Single((await JournalRunObserver.FromStore(store).GetReconciliationAsync(run.Header.RunId))!.UnresolvedWork);
        Assert.Equal((UnresolvedWorkKind.Approval, request.RequestId), (work.Kind, work.CallId));
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task ProtectedShapedRequestSurvivesTheStoreVerbatimAndTodaysReaderFailsClosed(bool sqlite)
    {
        var store = Store(sqlite);
        var (run, request, requested) = Create(store, ProtectedShaped);
        Assert.DoesNotContain("\"input\"", requested.Data);
        foreach (var reader in new[] { store, Store(sqlite) })
        {
            var read = reader.Get(run.Header.RunId)!;
            Assert.Equal(requested.Data, read.Events[1].Data);
            Assert.Equal("waiting-approval", read.Status);
            Assert.Null(WorkflowApprovalEvidence.Pending(read));
            Assert.Equal(request.RequestId, WorkflowApprovalEvidence.ReadRequest(read.Events[1])!.RequestId);
            Assert.Contains(reader.List(), listed => listed.Header.RunId == run.Header.RunId && listed.Status == "waiting-approval");
        }
        var report = (await JournalRunObserver.FromStore(store).GetReconciliationAsync(run.Header.RunId))!;
        var work = Assert.Single(report.UnresolvedWork);
        Assert.Equal((UnresolvedWorkKind.Approval, UnresolvedWorkState.AwaitingDecision, request.RequestId), (work.Kind, work.State, work.CallId));
        Assert.False(report.HasIncompleteCorrelation);

        // An append by a reader that does not understand the member (a later event) preserves Data verbatim.
        store.Append(run.Header.RunId, 2, [new(run.Header.RunId, run.Header.RevisionId, 3, request.RequestedAt, ExecutionEventKinds.Interrupted)]);
        var after = store.Get(run.Header.RunId)!;
        Assert.Equal(requested.Data, after.Events[1].Data);
        Assert.Equal("interrupted", after.Status);
    }

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
}
