using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0075 write-side slice, gate 2: the experimental, default-off live path. The runner generates the salt and
/// commitment, ControlledRun holds the input in memory only while the request is pending, and the reader returns it only
/// to the owning process. Development containment only; nothing here is a production control.
/// </summary>
public sealed class ApprovalProtectedLiveTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-approval-protected-" + Guid.NewGuid());
    private static WorkflowDefinition Definition() => GraphEditing.InsertApprovalBefore(
        WorkflowEditing.ReplaceNode(WorkflowTemplates.Create("uppercase"), "step-1", new(NodeTypes.McpTool, "1.0.0", new("fixture.tool", new string('0', 64)))), "step-1");

    public static TheoryData<bool> Stores => new() { false, true };
    private IWorkflowRunStore Store(bool sqlite, string name = "store") =>
        sqlite ? new SqliteWorkflowRunStore(Path.Combine(directory, name + ".db")) : new FileRunJournal(Path.Combine(directory, name));
    private static LocalWorkflowRuntime Runtime(IWorkflowRunStore store, RecordingBroker broker, bool protect) =>
        new(store, NullLogger<LocalWorkflowRuntime>.Instance, broker) { ProtectApprovalPayloads = protect };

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

    private const string Sentinel = "sentinel-3b9e \U0001F30D \"quoted\"\nline2 \\ <b>";

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task ReviewerReadsExactlyTheBytesTheToolReceivesAndTheEvidenceCopyCarriesNoInput(bool sqlite)
    {
        var broker = new RecordingBroker();
        using var runtime = Runtime(Store(sqlite), broker, protect: true);
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var run = await runtime.StartRunAsync(Definition(), Sentinel);
            var waiting = await WaitFor(runtime, run.Header.RunId, r => r.Status == "waiting-approval");
            var request = WorkflowApprovalEvidence.Pending(waiting)!;
            Assert.Equal(ApprovalPayloadState.Protected, WorkflowApprovalEvidence.Classify(request));
            Assert.Null(request.Action.Input);
            var data = waiting.Events.Single(e => e.Kind == ExecutionEventKinds.ApprovalRequested).Data!;
            Assert.DoesNotContain("sentinel-3b9e", data);
            Assert.Contains("\"payload\":{\"state\":\"protected\"", data);
            Assert.Equal(request.Action.ComputeProtectedHash(request.Payload!), request.ActionHash);

            var read = (await ((IWorkflowApprovalPayloadReader)runtime).ReadApprovalPayloadAsync(run.Header.RunId, request.RequestId))!;
            Assert.Equal(ApprovalPayloadState.Protected, read.State);
            Assert.Equal(Sentinel, read.Input);
            Assert.Equal(request.ActionHash, read.ActionHash);
            Assert.Equal(request.Payload!.Commitment, read.Commitment);
            Assert.Equal(0, broker.Calls);

            await runtime.DecideApprovalAsync(run.Header.RunId, request.RequestId, request.ActionHash, true);
            var finished = await WaitFor(runtime, run.Header.RunId, r => r.IsTerminal);
            Assert.Equal("completed", finished.Status);
            // Displayed bytes equal dispatched bytes (ordinal), and the reserved invocation id is unchanged.
            Assert.Equal(read.Input, broker.LastInput, StringComparer.Ordinal);
            Assert.Equal(1, broker.Calls);
            Assert.Equal(request.Action.TargetInvocationId, broker.LastInvocation);
            Assert.Equal(Sentinel.ToUpperInvariant(), finished.Events[^1].Data);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("cancel")]
    [InlineData("stop")]
    public async Task CustodyIsClearedAndTheReaderStopsReturningTheInputOnEveryExit(string exit)
    {
        var broker = new RecordingBroker();
        using var runtime = Runtime(Store(false), broker, protect: true);
        await runtime.StartAsync(CancellationToken.None);
        Guid id;
        WorkflowApprovalRequest request;
        ControlledRun owned;
        try
        {
            var run = await runtime.StartRunAsync(Definition(), Sentinel);
            id = run.Header.RunId;
            request = WorkflowApprovalEvidence.Pending(await WaitFor(runtime, id, r => r.Status == "waiting-approval"))!;
            owned = runtime.OwnedRunForTest(id)!;
            Assert.True(owned.HoldsApprovalPayload);
            switch (exit)
            {
                case "approve": await runtime.DecideApprovalAsync(id, request.RequestId, request.ActionHash, true); break;
                case "reject": await runtime.DecideApprovalAsync(id, request.RequestId, request.ActionHash, false); break;
                case "cancel": await runtime.CancelRunAsync(id); break;
            }
            if (exit != "stop") await WaitFor(runtime, id, r => r.IsTerminal);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
        Assert.False(owned.HoldsApprovalPayload);
        var after = (await ((IWorkflowApprovalPayloadReader)runtime).ReadApprovalPayloadAsync(id, request.RequestId))!;
        Assert.Equal(ApprovalPayloadState.ProtectedUnavailable, after.State);
        Assert.Null(after.Input);
        Assert.Equal(exit == "approve" ? 1 : 0, broker.Calls);
    }

    [Fact]
    public async Task ASettledRequestAndAnUnknownRunOrRequestReturnNoPayload()
    {
        var broker = new RecordingBroker();
        var firstGraph = Definition();
        var graph = GraphEditing.InsertNodeAfter(firstGraph, "step-1", "out", new(NodeTypes.McpTool, "1.0.0", new("fixture.tool", new string('0', 64))));
        graph = GraphEditing.InsertApprovalBefore(graph, graph.Nodes.Keys.Except(firstGraph.Nodes.Keys).Single());
        using var runtime = Runtime(Store(false), broker, protect: true);
        var reader = (IWorkflowApprovalPayloadReader)runtime;
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var run = await runtime.StartRunAsync(graph, "first-input");
            var first = WorkflowApprovalEvidence.Pending(await WaitFor(runtime, run.Header.RunId, r => r.Status == "waiting-approval"))!;
            Assert.Null(await reader.ReadApprovalPayloadAsync(Guid.NewGuid(), first.RequestId));
            Assert.Null(await reader.ReadApprovalPayloadAsync(run.Header.RunId, Guid.NewGuid()));
            await runtime.DecideApprovalAsync(run.Header.RunId, first.RequestId, first.ActionHash, true);
            var second = WorkflowApprovalEvidence.Pending(await WaitFor(runtime, run.Header.RunId,
                r => r.Status == "waiting-approval" && WorkflowApprovalEvidence.Pending(r)?.RequestId != first.RequestId))!;
            // The first request is settled while the second is live: no payload for the first, the second still readable.
            var stale = (await reader.ReadApprovalPayloadAsync(run.Header.RunId, first.RequestId))!;
            Assert.Equal(ApprovalPayloadState.ProtectedUnavailable, stale.State);
            Assert.Null(stale.Input);
            Assert.Equal("FIRST-INPUT", (await reader.ReadApprovalPayloadAsync(run.Header.RunId, second.RequestId))!.Input);
            await runtime.DecideApprovalAsync(run.Header.RunId, second.RequestId, second.ActionHash, true);
            await WaitFor(runtime, run.Header.RunId, r => r.IsTerminal);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task ASecondRuntimeInstanceOverTheSameHistoryReportsProtectedUnavailableAndCannotDecide(bool sqlite)
    {
        var broker = new RecordingBroker();
        var store = Store(sqlite);
        using var runtime = Runtime(store, broker, protect: true);
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var run = await runtime.StartRunAsync(Definition(), Sentinel);
            var request = WorkflowApprovalEvidence.Pending(await WaitFor(runtime, run.Header.RunId, r => r.Status == "waiting-approval"))!;
            // A fresh store handle on the same history reads the protected request verbatim (File and SQLite round trip).
            var reader = Store(sqlite);
            var read = reader.Get(run.Header.RunId)!;
            Assert.Equal(request, WorkflowApprovalEvidence.Pending(read));
            Assert.Equal(ApprovalPayloadState.Protected, WorkflowApprovalEvidence.Classify(WorkflowApprovalEvidence.Pending(read)));
            Assert.DoesNotContain("sentinel-3b9e", read.Events.Single(e => e.Kind == ExecutionEventKinds.ApprovalRequested).Data!);
            var second = new LocalWorkflowRuntime(reader, NullLogger<LocalWorkflowRuntime>.Instance, broker) { ProtectApprovalPayloads = true };
            var result = (await ((IWorkflowApprovalPayloadReader)second).ReadApprovalPayloadAsync(run.Header.RunId, request.RequestId))!;
            Assert.Equal(ApprovalPayloadState.ProtectedUnavailable, result.State);
            Assert.Null(result.Input);
            Assert.Throws<WorkflowApprovalConflictException>(() => { _ = second.DecideApprovalAsync(run.Header.RunId, request.RequestId, request.ActionHash, true); });
            Assert.Equal(0, broker.Calls);
            await runtime.CancelRunAsync(run.Header.RunId);
            await WaitFor(runtime, run.Header.RunId, r => r.IsTerminal);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task AnInterruptedProtectedHistoryReadsAsUnavailableAfterRestart()
    {
        var broker = new RecordingBroker();
        var path = Path.Combine(directory, "restart");
        Guid id; WorkflowApprovalRequest request;
        using (var runtime = Runtime(new FileRunJournal(path), broker, protect: true))
        {
            await runtime.StartAsync(CancellationToken.None);
            id = (await runtime.StartRunAsync(Definition(), Sentinel)).Header.RunId;
            request = WorkflowApprovalEvidence.Pending(await WaitFor(runtime, id, r => r.Status == "waiting-approval"))!;
            await runtime.StopAsync(CancellationToken.None);
        }
        using var restarted = Runtime(new FileRunJournal(path), broker, protect: true);
        await restarted.StartAsync(CancellationToken.None);
        try
        {
            var result = (await ((IWorkflowApprovalPayloadReader)restarted).ReadApprovalPayloadAsync(id, request.RequestId))!;
            Assert.Equal(ApprovalPayloadState.ProtectedUnavailable, result.State);
            Assert.Null(result.Input);
            Assert.Throws<WorkflowApprovalConflictException>(() => { _ = restarted.DecideApprovalAsync(id, request.RequestId, request.ActionHash, true); });
            Assert.Equal(0, broker.Calls);
        }
        finally { await restarted.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task LegacyAndFlagOffRequestsReportLegacyPlaintextWithoutReturningAnInput()
    {
        var broker = new RecordingBroker();
        using var runtime = Runtime(Store(false), broker, protect: false);
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var run = await runtime.StartRunAsync(Definition(), "plain");
            var request = WorkflowApprovalEvidence.Pending(await WaitFor(runtime, run.Header.RunId, r => r.Status == "waiting-approval"))!;
            Assert.Equal("plain", request.Action.Input);
            Assert.Null(request.Payload);
            Assert.Equal(request.Action.ComputeHash(), request.ActionHash);
            var result = (await ((IWorkflowApprovalPayloadReader)runtime).ReadApprovalPayloadAsync(run.Header.RunId, request.RequestId))!;
            Assert.Equal(ApprovalPayloadState.LegacyPlaintext, result.State);
            Assert.Null(result.Input);
            await runtime.CancelRunAsync(run.Header.RunId);
            await WaitFor(runtime, run.Header.RunId, r => r.IsTerminal);
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    private static (ControlledRun Run, WorkflowApprovalAction Action, string Prompt) DirectRun(IWorkflowRunStore store, string input)
    {
        var graph = Definition();
        var run = store.Create(WorkflowRevision.Create(graph, "fixture"), "x");
        var approvalId = graph.Nodes.Single(n => n.Value.Type == NodeTypes.Approval).Key;
        var action = new WorkflowApprovalAction(run.Header.RunId, run.Header.RevisionId, run.Header.ContentHash, approvalId, Guid.NewGuid(),
            "step-1", Guid.NewGuid(), graph.Nodes["step-1"].Tool!, input, WorkflowApprovalAction.HashInput(input)) { Protection = ApprovalPayloadProtection.Create(input) };
        return (new ControlledRun(store, run.Header, new SemaphoreSlim(1, 1), protectApprovalPayloads: true), action, graph.Nodes[approvalId].Approval!.Prompt);
    }

    private static async Task<WorkflowApprovalRequest> PendingRequest(IWorkflowRunStore store, Guid runId)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            if (WorkflowApprovalEvidence.Pending(store.Get(runId)!) is { } request) return request;
            await Task.Delay(5, deadline.Token);
        }
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("cancel")]
    [InlineData("dispose")]
    public async Task TheWaitItselfClearsCustodyOnEveryExitBeforeTheRunIsDisposed(string exit)
    {
        var store = Store(false, "direct-" + exit);
        var (run, action, prompt) = DirectRun(store, Sentinel);
        using var cancel = new CancellationTokenSource();
        var wait = run.WaitForApprovalAsync(action, prompt, cancel.Token).AsTask();
        var request = await PendingRequest(store, action.RunId);
        try
        {
            Assert.True(run.HoldsApprovalPayload);
            Assert.False(run.TryReadApprovalPayload(Guid.NewGuid(), out _));
            Assert.True(run.TryReadApprovalPayload(request.RequestId, out var live));
            Assert.Equal(Sentinel, live!.Input);
            switch (exit)
            {
                case "approve": run.DecideApproval(request.RequestId, request.ActionHash, true, "host"); await wait; break;
                case "reject": run.DecideApproval(request.RequestId, request.ActionHash, false, "host"); await Assert.ThrowsAsync<WorkflowApprovalRejectedException>(() => wait); break;
                case "cancel": cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait); break;
                case "dispose": run.Dispose(); break;
            }
            Assert.False(run.HoldsApprovalPayload);
            Assert.False(run.TryReadApprovalPayload(request.RequestId, out var after));
            Assert.Null(after);
        }
        finally { cancel.Cancel(); run.Dispose(); try { await wait; } catch { } }
    }

    [Fact]
    public async Task ARunnerThatCommitsToADifferentInputIsRefusedBeforeAnythingIsRecorded()
    {
        var store = Store(false);
        var graph = Definition();
        var run = store.Create(WorkflowRevision.Create(graph, "fixture"), "x");
        var approvalId = graph.Nodes.Single(n => n.Value.Type == NodeTypes.Approval).Key;
        var protection = ApprovalPayloadProtection.Create("some other input");
        var action = new WorkflowApprovalAction(run.Header.RunId, run.Header.RevisionId, run.Header.ContentHash, approvalId, Guid.NewGuid(),
            "step-1", Guid.NewGuid(), graph.Nodes["step-1"].Tool!, "dispatched input", WorkflowApprovalAction.HashInput("dispatched input")) { Protection = protection };
        using var gateRun = new ControlledRun(store, run.Header, new SemaphoreSlim(1, 1), protectApprovalPayloads: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gateRun.WaitForApprovalAsync(action, graph.Nodes[approvalId].Approval!.Prompt, CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain(store.Get(run.Header.RunId)!.Events, e => e.Kind == ExecutionEventKinds.ApprovalRequested);
        Assert.False(gateRun.HoldsApprovalPayload);
        // A host that asked for protection never records a plaintext request either.
        var plain = action with { Protection = null };
        await Assert.ThrowsAsync<InvalidOperationException>(() => gateRun.WaitForApprovalAsync(plain, graph.Nodes[approvalId].Approval!.Prompt, CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain(store.Get(run.Header.RunId)!.Events, e => e.Kind == ExecutionEventKinds.ApprovalRequested);
    }

    [Fact]
    public void TheOptionIsOffByDefaultInTheRuntimeAndInLocalRuntimeRegistration()
    {
        using var runtime = new LocalWorkflowRuntime(new FileRunJournal(Path.Combine(directory, "default")), NullLogger<LocalWorkflowRuntime>.Instance);
        Assert.False(runtime.ProtectApprovalPayloads);

        var defaultServices = new ServiceCollection().AddLocalWorkflowRuntime(Path.Combine(directory, "di-default"));
        using var defaultProvider = defaultServices.BuildServiceProvider();
        Assert.False(defaultProvider.GetRequiredService<LocalWorkflowRuntime>().ProtectApprovalPayloads);
        Assert.Same(defaultProvider.GetRequiredService<LocalWorkflowRuntime>(), defaultProvider.GetRequiredService<IWorkflowApprovalPayloadReader>());

        var services = new ServiceCollection().AddSingleton(new ApprovalPayloadProtectionOptions { ProtectApprovalPayloads = true })
            .AddLocalWorkflowRuntime(Path.Combine(directory, "di-on"));
        using var provider = services.BuildServiceProvider();
        Assert.True(provider.GetRequiredService<LocalWorkflowRuntime>().ProtectApprovalPayloads);
    }

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

    internal sealed class RecordingBroker : INodeToolBroker
    {
        public int Calls { get; private set; }
        public string? LastInput { get; private set; }
        public Guid LastInvocation { get; private set; }
        public Task<IReadOnlyList<ToolBindingDescriptor>> ListBindingsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
        public INodeToolScope OpenScope(NodeInvocationContext invocation) => new Scope(this, invocation);
        private sealed class Scope(RecordingBroker owner, NodeInvocationContext invocation) : INodeToolScope
        {
            public Task<IReadOnlyList<ToolBindingDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default) => owner.ListBindingsAsync(cancellationToken);
            public async Task<string> InvokeAsync(string bindingId, string input, CancellationToken cancellationToken = default)
            {
                await invocation.Record(ExecutionEventKinds.ToolRequested, bindingId);
                owner.Calls++;
                owner.LastInput = input;
                owner.LastInvocation = invocation.InvocationId;
                var output = input.ToUpperInvariant();
                await invocation.Record(ExecutionEventKinds.ToolCompleted, JsonSerializer.Serialize(new { bindingId, payloadState = "redacted", outputCharacters = output.Length }));
                return output;
            }
            public Task<string> InvokeJsonAsync(string bindingId, JsonElement arguments, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
