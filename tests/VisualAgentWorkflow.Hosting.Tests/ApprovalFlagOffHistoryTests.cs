using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0075 write-side slice, gate 2 (flag off). The default runtime must write the same approval history as the build
/// before the protected-payload slice, on both stores. The golden text below was produced by running this exact test on the
/// parent commit (a detached worktree of ee9c7aa7, before any protected-payload code), then compared on the implementation.
/// Volatile values (ids, timestamps, hashes) are masked; everything else is byte-compared, including the full Data of every event.
/// This test deliberately uses only APIs that exist on both builds and does not touch ProtectApprovalPayloads.
/// </summary>
public sealed class ApprovalFlagOffHistoryTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-approval-flagoff-" + Guid.NewGuid());
    private static WorkflowDefinition Definition() => GraphEditing.InsertApprovalBefore(
        WorkflowEditing.ReplaceNode(WorkflowTemplates.Create("uppercase"), "step-1", new(NodeTypes.McpTool, "1.0.0", new("fixture.tool", new string('0', 64)))), "step-1");

    public static TheoryData<bool, bool> Cases => new() { { false, true }, { true, true }, { false, false }, { true, false } };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task DefaultRuntimeWritesTheSameNormalizedApprovalHistoryAsTheParentBuild(bool sqlite, bool approve)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, sqlite ? "h.db" : "journal");
        IWorkflowRunStore store = sqlite ? new SqliteWorkflowRunStore(path) : new FileRunJournal(path);
        Guid id;
        using (var runtime = new LocalWorkflowRuntime(store, NullLogger<LocalWorkflowRuntime>.Instance, new Broker()))
        {
            await runtime.StartAsync(CancellationToken.None);
            try
            {
                id = (await runtime.StartRunAsync(Definition(), "abc \U0001F30D \"q\"")).Header.RunId;
                var waiting = await WaitFor(runtime, id, r => r.Status == "waiting-approval");
                var request = WorkflowApprovalEvidence.Pending(waiting)!;
                await runtime.DecideApprovalAsync(id, request.RequestId, request.ActionHash, approve, "host-user");
                await WaitFor(runtime, id, r => r.IsTerminal);
            }
            finally { await runtime.StopAsync(CancellationToken.None); }
        }
        var actual = Normalize(new[] { store.Get(id)! }.Single());
        var golden = approve ? ApprovedGolden : RejectedGolden;
        if (Environment.GetEnvironmentVariable("VAW_PRINT_FLAGOFF_GOLDEN") is { Length: > 0 } sink)
            File.AppendAllText(sink, $"=== {(approve ? "approve" : "reject")} {(sqlite ? "sqlite" : "file")}{Environment.NewLine}{actual}{Environment.NewLine}");
        Assert.Equal(golden.ReplaceLineEndings("\n").Trim(), actual.ReplaceLineEndings("\n").Trim());
    }

    private static string Normalize(RunSnapshot run)
    {
        static string Mask(string text) => Regex.Replace(Regex.Replace(Regex.Replace(Regex.Replace(text,
            @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})", "<ts>"),
            @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", "<guid>"),
            @"approval-[0-9a-f]{32}", "approval-<id>"),
            @"\b[0-9a-f]{64}\b", "<hash>");
        var lines = new List<string> { "header " + Mask(JsonSerializer.Serialize(new { run.Header.Input, run.Header.Author, definition = run.Header.Definition.WorkflowId })) };
        lines.AddRange(run.Events.Select(e => $"{e.Sequence} {e.Kind} node={Mask(e.NodeId ?? "-")} scope={e.ScopeId ?? "-"} data={Mask(e.Data ?? "-")}"));
        return string.Join("\n", lines);
    }

    private static async Task<RunSnapshot> WaitFor(LocalWorkflowRuntime runtime, Guid id, Func<RunSnapshot, bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var run = (await runtime.GetRunAsync(id))!;
            if (condition(run)) return run;
            await Task.Delay(10, deadline.Token);
        }
    }

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

    private const string ApprovedGolden = """
header {"Input":"abc \uD83C\uDF0D \u0022q\u0022","Author":"local-developer","definition":"text-pipeline"}
1 run.started node=- scope=- data=-
2 node.started node=input scope=- data=abc 🌍 "q"
3 node.completed node=input scope=- data=abc 🌍 "q"
4 connection.received node=approval-<id> scope=- data=abc 🌍 "q"
5 node.started node=approval-<id> scope=- data=abc 🌍 "q"
6 approval.requested node=approval-<id> scope=- data={"requestId":"<guid>","action":{"runId":"<guid>","revisionId":"<guid>","workflowHash":"<hash>","approvalNodeId":"approval-<id>","approvalInvocationId":"<guid>","targetNodeId":"step-1","targetInvocationId":"<guid>","tool":{"bindingId":"fixture.tool","contractHash":"<hash>"},"input":"abc \uD83C\uDF0D \u0022q\u0022","inputHash":"<hash>"},"actionHash":"<hash>","prompt":"Review the exact MCP call before allowing it.","requestedAt":"<ts>"}
7 approval.approved node=approval-<id> scope=- data={"requestId":"<guid>","actionHash":"<hash>","approved":true,"actor":"host-user"}
8 node.completed node=approval-<id> scope=- data=abc 🌍 "q"
9 connection.received node=step-1 scope=- data=abc 🌍 "q"
10 node.started node=step-1 scope=- data={"payloadState":"redacted","valueCharacters":10}
11 tool.requested node=step-1 scope=- data=fixture.tool
12 tool.completed node=step-1 scope=- data={"bindingId":"fixture.tool","payloadState":"redacted","outputCharacters":10}
13 node.completed node=step-1 scope=- data={"payloadState":"redacted","outputCharacters":10}
14 connection.received node=output scope=- data=ABC 🌍 "Q"
15 node.started node=output scope=- data={"payloadState":"redacted","valueCharacters":10}
16 node.completed node=output scope=- data=ABC 🌍 "Q"
17 run.completed node=- scope=- data=ABC 🌍 "Q"
""";
    private const string RejectedGolden = """
header {"Input":"abc \uD83C\uDF0D \u0022q\u0022","Author":"local-developer","definition":"text-pipeline"}
1 run.started node=- scope=- data=-
2 node.started node=input scope=- data=abc 🌍 "q"
3 node.completed node=input scope=- data=abc 🌍 "q"
4 connection.received node=approval-<id> scope=- data=abc 🌍 "q"
5 node.started node=approval-<id> scope=- data=abc 🌍 "q"
6 approval.requested node=approval-<id> scope=- data={"requestId":"<guid>","action":{"runId":"<guid>","revisionId":"<guid>","workflowHash":"<hash>","approvalNodeId":"approval-<id>","approvalInvocationId":"<guid>","targetNodeId":"step-1","targetInvocationId":"<guid>","tool":{"bindingId":"fixture.tool","contractHash":"<hash>"},"input":"abc \uD83C\uDF0D \u0022q\u0022","inputHash":"<hash>"},"actionHash":"<hash>","prompt":"Review the exact MCP call before allowing it.","requestedAt":"<ts>"}
7 approval.rejected node=approval-<id> scope=- data={"requestId":"<guid>","actionHash":"<hash>","approved":false,"actor":"host-user"}
8 node.failed node=approval-<id> scope=- data=Node execution failed.
9 run.failed node=- scope=- data=Workflow execution failed.
""";

    private sealed class Broker : INodeToolBroker
    {
        public Task<IReadOnlyList<ToolBindingDescriptor>> ListBindingsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
        public INodeToolScope OpenScope(NodeInvocationContext invocation) => new Scope(invocation);
        private sealed class Scope(NodeInvocationContext invocation) : INodeToolScope
        {
            public Task<IReadOnlyList<ToolBindingDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
            public async Task<string> InvokeAsync(string bindingId, string input, CancellationToken cancellationToken = default)
            {
                await invocation.Record(ExecutionEventKinds.ToolRequested, bindingId);
                var output = input.ToUpperInvariant();
                await invocation.Record(ExecutionEventKinds.ToolCompleted, JsonSerializer.Serialize(new { bindingId, payloadState = "redacted", outputCharacters = output.Length }));
                return output;
            }
            public Task<string> InvokeJsonAsync(string bindingId, JsonElement arguments, CancellationToken cancellationToken = default) => InvokeAsync(bindingId, arguments.GetRawText(), cancellationToken);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
