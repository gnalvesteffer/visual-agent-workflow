using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0075 Stage 0 (b) and (c). These pin today's behaviour on purpose and pass before any protected-payload
/// implementation exists: the legacy approval.requested bytes and action hash, and how a reader that is strict in
/// today's way treats a protected-shaped request. The protected shape is hypothetical (Decision 0075 proposal, not a
/// shipped contract) and the "older reader" is a simulation, not a real older build.
/// </summary>
public sealed class ApprovalPayloadCharacterizationTests
{
    private static readonly Guid RunId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid RevisionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ApprovalInvocation = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid TargetInvocation = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid RequestId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly DateTimeOffset RequestedAt = new(2026, 12, 5, 10, 11, 12, TimeSpan.Zero);
    private const string Input = "abc \U0001F30D \"quoted\"";

    private static WorkflowApprovalAction GoldenAction() => new(RunId, RevisionId, new string('a', 64), "approval-1", ApprovalInvocation,
        "tool", TargetInvocation, new("fixture.tool", new string('0', 64)), Input, WorkflowApprovalAction.HashInput(Input));

    private static WorkflowApprovalAction GoldenNestedAction() => new(RunId, RevisionId, new string('a', 64), "approval-1", ApprovalInvocation,
        "tool", TargetInvocation, new("fixture.tool", new string('0', 64)) { DescriptionHash = new string('d', 64) }, Input, WorkflowApprovalAction.HashInput(Input))
    {
        ExecutingRevisionId = Guid.Parse("66666666-6666-6666-6666-666666666666"),
        ExecutingWorkflowHash = new string('c', 64),
        WorkflowPath = [new("call-1", Guid.Parse("66666666-6666-6666-6666-666666666666"), new string('c', 64))]
    };

    // Legacy bytes: System.Text.Json Web defaults, default (HTML-safe) escaping, member order of the records.
    private const string GoldenActionJson = """{"runId":"11111111-1111-1111-1111-111111111111","revisionId":"22222222-2222-2222-2222-222222222222","workflowHash":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","approvalNodeId":"approval-1","approvalInvocationId":"33333333-3333-3333-3333-333333333333","targetNodeId":"tool","targetInvocationId":"44444444-4444-4444-4444-444444444444","tool":{"bindingId":"fixture.tool","contractHash":"0000000000000000000000000000000000000000000000000000000000000000"},"input":"abc \uD83C\uDF0D \u0022quoted\u0022","inputHash":"438744864ebdef35bb074bb2a6482c5c65904d499fbcbf697ca0f464ba097d43"}""";
    private const string GoldenActionHash = "9cb6ee402a5c4fc0d8fc6c0b3d0c814c7e43a2d855cc9de7b15c746d4268cd14";
    private const string GoldenRequestJson = """{"requestId":"55555555-5555-5555-5555-555555555555","action":{"runId":"11111111-1111-1111-1111-111111111111","revisionId":"22222222-2222-2222-2222-222222222222","workflowHash":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","approvalNodeId":"approval-1","approvalInvocationId":"33333333-3333-3333-3333-333333333333","targetNodeId":"tool","targetInvocationId":"44444444-4444-4444-4444-444444444444","tool":{"bindingId":"fixture.tool","contractHash":"0000000000000000000000000000000000000000000000000000000000000000"},"input":"abc \uD83C\uDF0D \u0022quoted\u0022","inputHash":"438744864ebdef35bb074bb2a6482c5c65904d499fbcbf697ca0f464ba097d43"},"actionHash":"9cb6ee402a5c4fc0d8fc6c0b3d0c814c7e43a2d855cc9de7b15c746d4268cd14","prompt":"Review it","requestedAt":"2026-12-05T10:11:12+00:00"}""";
    private const string GoldenNestedActionJson = """{"runId":"11111111-1111-1111-1111-111111111111","revisionId":"22222222-2222-2222-2222-222222222222","workflowHash":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","approvalNodeId":"approval-1","approvalInvocationId":"33333333-3333-3333-3333-333333333333","targetNodeId":"tool","targetInvocationId":"44444444-4444-4444-4444-444444444444","tool":{"bindingId":"fixture.tool","contractHash":"0000000000000000000000000000000000000000000000000000000000000000","descriptionHash":"dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"},"input":"abc \uD83C\uDF0D \u0022quoted\u0022","inputHash":"438744864ebdef35bb074bb2a6482c5c65904d499fbcbf697ca0f464ba097d43","executingRevisionId":"66666666-6666-6666-6666-666666666666","executingWorkflowHash":"cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc","workflowPath":[{"callNodeId":"call-1","revisionId":"66666666-6666-6666-6666-666666666666","contentHash":"cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"}]}""";
    private const string GoldenNestedActionHash = "bdf2fa075836e5cd32063df68bda2d9a16e1d75e6cda737e5f0d66c2ec354907";

    /// <summary>The exact legacy request, as ControlledRun writes it into approval.requested Data.</summary>
    public static WorkflowApprovalRequest GoldenRequest() { var a = GoldenAction(); return new(RequestId, a, a.ComputeHash(), "Review it", RequestedAt); }

    [Fact]
    public void LegacyActionAndRequestBytesAndActionHashAreGolden()
    {
        var action = GoldenAction();
        Assert.Equal(GoldenActionJson, JsonSerializer.Serialize(action, JsonSerializerOptions.Web));
        Assert.Equal(GoldenActionHash, action.ComputeHash());
        Assert.Equal(GoldenRequestJson, JsonSerializer.Serialize(GoldenRequest(), JsonSerializerOptions.Web));
        Assert.Equal(GoldenActionHash, GoldenRequest().ActionHash);
        Assert.Equal(GoldenNestedActionJson, JsonSerializer.Serialize(GoldenNestedAction(), JsonSerializerOptions.Web));
        Assert.Equal(GoldenNestedActionHash, GoldenNestedAction().ComputeHash());
        Assert.Equal("438744864ebdef35bb074bb2a6482c5c65904d499fbcbf697ca0f464ba097d43", WorkflowApprovalAction.HashInput(Input));
    }

    [Fact]
    public void LegacyRequestBytesReadBackToTheSameRequestAndHash()
    {
        var read = JsonSerializer.Deserialize<WorkflowApprovalRequest>(GoldenRequestJson, JsonSerializerOptions.Web)!;
        Assert.Equal(GoldenRequest(), read);
        Assert.Equal(GoldenActionHash, read.Action.ComputeHash());
        Assert.Equal(GoldenRequestJson, JsonSerializer.Serialize(read, JsonSerializerOptions.Web));
    }

    // ---- (b) simulated older reader on a protected-shaped request -------------------------------------------------

    /// <summary>
    /// A slim record that is strict in today's way: the input is a plain required-by-validation string and nothing
    /// models a payload member. Stands in for "a build before Decision 0075 Stage 1"; it is NOT a real older build.
    /// </summary>
    private sealed record SlimRequest(Guid RequestId, SlimAction Action, string ActionHash, string Prompt, DateTimeOffset RequestedAt);
    private sealed record SlimAction(Guid RunId, string ApprovalNodeId, string TargetNodeId, string Input, string InputHash);

    private static string ProtectedShapedData(WorkflowApprovalRequest legacy, JsonObject? payload = null)
    {
        var node = JsonNode.Parse(JsonSerializer.Serialize(legacy, JsonSerializerOptions.Web))!.AsObject();
        var action = node["action"]!.AsObject();
        Assert.True(action.Remove("input"));
        Assert.True(action.Remove("inputHash"));
        node["payload"] = payload ?? new JsonObject { ["state"] = "protected", ["commitment"] = new string('e', 64), ["hashVersion"] = 2 };
        return node.ToJsonString();
    }

    private static (RunSnapshot Snapshot, WorkflowApprovalRequest Request) RunWithApproval(Func<WorkflowApprovalRequest, string> data)
    {
        var graph = GraphEditing.InsertApprovalBefore(new WorkflowDefinition("1.1", "approval-stage0", "input",
            new Dictionary<string, NodeDefinition>
            {
                ["input"] = new(NodeTypes.Input, "1.0.0"), ["tool"] = new(NodeTypes.McpTool, "1.0.0", new("fixture.tool", new string('0', 64))),
                ["output"] = new(NodeTypes.Output, "1.0.0")
            }.ToImmutableSortedDictionary(), new Dictionary<string, ConnectionDefinition>
            {
                ["a"] = new(new("input", "out"), new("tool", "in"), "data"), ["b"] = new(new("tool", "out"), new("output", "in"), "data")
            }.ToImmutableSortedDictionary()), "tool");
        var approvalId = graph.Nodes.Single(n => n.Value.Type == NodeTypes.Approval).Key;
        var revision = WorkflowRevision.Create(graph, "fixture");
        var runId = Guid.NewGuid();
        var invocation = Guid.NewGuid();
        var action = new WorkflowApprovalAction(runId, revision.RevisionId, revision.ContentHash, approvalId, invocation, "tool", Guid.NewGuid(),
            graph.Nodes["tool"].Tool!, Input, WorkflowApprovalAction.HashInput(Input));
        var request = new WorkflowApprovalRequest(RequestId, action, action.ComputeHash(), graph.Nodes[approvalId].Approval!.Prompt, RequestedAt);
        var header = new RunHeader(runId, revision.RevisionId, null, revision.Author, revision.CreatedAt, revision.ContentHash, graph, "caller");
        ExecutionEvent Event(long sequence, string kind, string? node = null, Guid? inv = null, string? payload = null) =>
            new(runId, revision.RevisionId, sequence, RequestedAt, kind, node, inv, Data: payload);
        return (new RunSnapshot(header, [Event(1, ExecutionEventKinds.Started), Event(2, ExecutionEventKinds.ApprovalRequested, approvalId, invocation, data(request))]), request);
    }

    [Fact]
    public void ControlSimulatedOlderReaderStillAcceptsTheLegacyShape()
    {
        var (snapshot, request) = RunWithApproval(r => JsonSerializer.Serialize(r, JsonSerializerOptions.Web));
        Assert.Equal(request, WorkflowApprovalEvidence.Pending(snapshot));
        var slim = JsonSerializer.Deserialize<SlimRequest>(snapshot.Events[^1].Data!, JsonSerializerOptions.Web)!;
        Assert.Equal(Input, slim.Action.Input);
    }

    [Fact]
    public void SimulatedOlderReaderTreatsAProtectedShapedRequestAsNonActionableButStillWaitingAndUnresolved()
    {
        var (snapshot, request) = RunWithApproval(r => ProtectedShapedData(r));
        var data = snapshot.Events[^1].Data!;
        Assert.DoesNotContain("\"input\"", data);
        Assert.Contains("\"payload\":{\"state\":\"protected\"", data);

        // Slim strict-as-today record under Web defaults: the unknown payload member is ignored, no exception, Input is null.
        var slim = JsonSerializer.Deserialize<SlimRequest>(data, JsonSerializerOptions.Web)!;
        Assert.Equal(request.RequestId, slim.RequestId);
        Assert.Null(slim.Action.Input);
        Assert.Null(slim.Action.InputHash);

        // The real (today's) reader: unknown member tolerated, missing input makes the request non-actionable.
        Assert.NotNull(WorkflowApprovalEvidence.ReadRequest(snapshot.Events[^1]));
        Assert.Null(WorkflowApprovalEvidence.ReadRequest(snapshot.Events[^1])!.Action.Input);
        Assert.Null(WorkflowApprovalEvidence.Pending(snapshot));

        // Status derives from the event kind alone.
        Assert.Equal("waiting-approval", snapshot.Status);
        Assert.False(snapshot.IsTerminal);

        // Reconciliation keys the unresolved approval by requestId without reading the payload shape.
        var report = WorkflowWorkEvidence.Read(snapshot);
        var work = Assert.Single(report.UnresolvedWork);
        Assert.Equal(UnresolvedWorkKind.Approval, work.Kind);
        Assert.Equal(UnresolvedWorkState.AwaitingDecision, work.State);
        Assert.Equal(request.RequestId, work.CallId);
        Assert.False(report.HasIncompleteCorrelation);
    }

    [Fact]
    public void SimulatedOlderReaderIgnoresAnyPayloadMemberShapeAndStillFailsClosed()
    {
        foreach (var payload in new JsonNode?[] { new JsonObject { ["state"] = "protected-unavailable" }, JsonValue.Create("opaque"), JsonValue.Create(7), null })
        {
            var (snapshot, _) = RunWithApproval(r =>
            {
                var node = JsonNode.Parse(ProtectedShapedData(r))!.AsObject();
                node["payload"] = payload?.DeepClone();
                return node.ToJsonString();
            });
            Assert.Null(WorkflowApprovalEvidence.Pending(snapshot));
            Assert.Equal("waiting-approval", snapshot.Status);
        }
    }

    [Fact]
    public void ReaderFailsClosedWhenOnlyTheLegacyInputIsStrippedAndTheHashIsStale()
    {
        // An input-less request that keeps the v1 hash cannot be recomputed by a v1 reader; it must not become actionable.
        var (snapshot, _) = RunWithApproval(r =>
        {
            var node = JsonNode.Parse(JsonSerializer.Serialize(r, JsonSerializerOptions.Web))!.AsObject();
            node["action"]!.AsObject().Remove("input");
            return node.ToJsonString();
        });
        Assert.Null(WorkflowApprovalEvidence.Pending(snapshot));
        Assert.Equal("waiting-approval", snapshot.Status);
    }
}
