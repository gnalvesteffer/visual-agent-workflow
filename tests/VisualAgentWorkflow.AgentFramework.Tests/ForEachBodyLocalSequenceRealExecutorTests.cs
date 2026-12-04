using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using VisualAgentWorkflow.Mcp;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, "Versioned validation-context contract: review outcome (2026-12-03)", step 1 (the executor-gap proof,
/// internal test seam only): the body-local Sequence barrier seam run with the REAL <see cref="AgentNodeExecutor"/> over a
/// scripted <see cref="IChatClient"/> and, for tool calls, the real <see cref="McpToolBroker"/> over the real stdio demo MCP
/// server. The earlier increments used scripted executors that skip the validation the real ones perform; the first test
/// pins that this gap is real. The other tests neutralise only that validation (see <see cref="ValidationProjectingAgents"/>)
/// and then check the seam's guarantees against the real model loop and tool broker.
/// </summary>
public sealed class ForEachBodyLocalSequenceRealExecutorTests
{
    private const string Provider = "pass-proof";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);
    private static readonly string[] AllPasses = ["each/1", "each/2", "each/3"];

    // ---- scripted model ---------------------------------------------------------------------------------------------

    private sealed record ModelTurn(string Item, bool AfterTool, string? ToolResult);

    private sealed class ScriptedModel(Func<ModelTurn, CancellationToken, Task<ChatResponse>> script) : IChatClient
    {
        public ConcurrentQueue<string> Items { get; } = new();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var all = messages.ToArray();
            var item = all.First(message => message.Role == ChatRole.User).Text;
            var result = all.SelectMany(message => message.Contents).OfType<FunctionResultContent>().LastOrDefault();
            Items.Enqueue(item);
            return script(new ModelTurn(item, result is not null, result?.Result?.ToString()), cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private static readonly UsageDetails Usage = new() { InputTokenCount = 3, OutputTokenCount = 1, TotalTokenCount = 4 };

    private static Task<ChatResponse> Text(string text) => Task.FromResult(new ChatResponse(
        new ChatMessage(ChatRole.Assistant, text)) { FinishReason = ChatFinishReason.Stop, Usage = Usage });

    private static Task<ChatResponse> ToolCall(Dictionary<string, object?> arguments) => Task.FromResult(new ChatResponse(
        new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call", "tool_0", arguments)]))
    { FinishReason = ChatFinishReason.ToolCalls, Usage = Usage });

    // ---- real executors ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The real executor over a scripted model. <paramref name="project"/> hands it a valid single-Agent projection of the
    /// invocation's revision: the real executor and broker call <c>WorkflowValidator.ThrowIfInvalid</c> on the whole
    /// revision, which still refuses the For Each + Sequence shape (the finding the first test pins). The projection keeps
    /// the node id, node definition, run id and every recorder, so only that gate differs from a production invocation.
    /// </summary>
    private static IAgentNodeExecutor RealAgents(ScriptedModel model, INodeToolBroker broker, bool project = true)
    {
        var real = new AgentNodeExecutor([new AgentProviderRegistration(
            new(Provider, "Proof", "scripted-text-v1", true), () => model)], broker);
        return project ? new ValidationProjectingAgents(real) : real;
    }

    private sealed class ValidationProjectingAgents(AgentNodeExecutor inner) : IAgentNodeExecutor
    {
        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() => inner.ListProvidersAsync();

        public Task<string> ExecuteAsync(NodeInvocationContext invocation, string input,
            CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(invocation with { Revision = Project(invocation) }, input, cancellationToken);
    }

    internal static WorkflowRevision Project(NodeInvocationContext invocation)
    {
        var node = invocation.Revision.Definition.Nodes[invocation.NodeId];
        var template = WorkflowEditing.ReplaceNode(
            WorkflowTemplates.Create("uppercase") with { SchemaVersion = "1.22" }, "step-1", node);
        var id = invocation.NodeId;
        return WorkflowRevision.Create(template with
        {
            Nodes = template.Nodes.Remove("step-1").Add(id, node),
            Connections = template.Connections
                .SetItem("link-1", new(new("input", "out"), new(id, "in"), "data"))
                .SetItem("link-output", new(new(id, "out"), new("output", "in"), "data"))
        }, "real-executor-projection");
    }

    private sealed class NoToolBroker : INodeToolBroker
    {
        public Task<IReadOnlyList<ToolBindingDescriptor>> ListBindingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);

        public INodeToolScope OpenScope(NodeInvocationContext invocation) => new Scope();

        private sealed class Scope : INodeToolScope
        {
            public Task<IReadOnlyList<ToolBindingDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);

            public Task<string> InvokeAsync(string bindingId, string input, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    // ---- real stdio MCP server --------------------------------------------------------------------------------------

    private sealed class McpFixture : IAsyncDisposable
    {
        private readonly ConcurrentQueue<McpClient> pool = new();
        private readonly ConcurrentBag<McpClient> all = [];
        private int connects;
        public McpToolBroker Broker { get; private set; } = null!;
        public ToolBindingDescriptor Binding { get; private set; } = null!;

        /// <summary>
        /// Starts the real demo server for one binding. The broker's deadline covers the connection as well as the call, so
        /// the clients are started first and handed out one per connect (the broker disposes a connection after use).
        /// </summary>
        public static async Task<McpFixture> StartAsync(string bindingId, TimeSpan timeout, int connections,
            Func<int, Task>? beforeConnect = null)
        {
            var source = Assert.Single(DemoRegistrations(bindingId));
            var fixture = new McpFixture();
            var discovery = new McpToolBroker([source], new DemoToolPolicy());
            fixture.Binding = Assert.Single(await discovery.ListBindingsAsync(), item => item.BindingId == bindingId);
            for (var index = 0; index < connections; index++)
            {
                var client = await source.Connect(CancellationToken.None);
                fixture.pool.Enqueue(client);
                fixture.all.Add(client);
            }
            fixture.Broker = new McpToolBroker([source with
            {
                Connect = async _ =>
                {
                    // A hook may hold the connect and ignore the broker's token, as a hung server handshake would.
                    if (beforeConnect is not null) await beforeConnect(Interlocked.Increment(ref fixture.connects));
                    return fixture.pool.TryDequeue(out var client)
                        ? client : throw new InvalidOperationException("The warmed MCP connections are exhausted.");
                }
            }], new DemoToolPolicy(), timeout);
            return fixture;
        }

        public ImmutableArray<ToolBindingRequest> Tools => [new(Binding.BindingId, Binding.ContractHash)
        {
            DescriptionHash = Binding.DescriptionHash
        }];

        public async ValueTask DisposeAsync()
        {
            foreach (var client in all)
            {
                try { await client.DisposeAsync(); }
                catch (Exception) { }
            }
        }
    }

    private static IReadOnlyList<McpToolRegistration> DemoRegistrations(string bindingId)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "VisualAgentWorkflow.slnx"))) root = root.Parent;
        if (root is null) throw new InvalidOperationException("Cannot locate the local MCP fixture host.");
        var configuration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!.Name;
        var studio = Path.Combine(root.FullName, "src", "VisualAgentWorkflow.Studio", "bin", configuration, "net10.0",
            "VisualAgentWorkflow.Studio.dll");
        var runtimeRoot = Directory.GetParent(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()
            .TrimEnd(Path.DirectorySeparatorChar))!.Parent!.Parent!.FullName;
        var dotnet = Path.Combine(runtimeRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        return DemoMcpServer.Registrations(dotnet, [studio, "--mcp-demo-server"])
            .Where(registration => registration.BindingId == bindingId).ToArray();
    }

    // ---- seam harness -----------------------------------------------------------------------------------------------

    private static WorkflowDefinition Workflow(ImmutableArray<ToolBindingRequest> tools)
    {
        var definition = ForEachBodyLocalSequenceHardeningTests.AgentRouteWorkflow(agentOnSecondRoute: false);
        var agent = definition.Nodes["agent-a"];
        return definition with
        {
            Nodes = definition.Nodes.SetItem("agent-a", agent with { Agent = agent.Agent! with { Tools = tools } })
        };
    }

    private sealed class RealSeam : IDisposable
    {
        private readonly object sync = new();
        private readonly List<ExecutionEvent> events = [];
        private readonly string directory = Path.Combine(Path.GetTempPath(), $"vaw-real-executor-{Guid.NewGuid():N}");
        private readonly IWorkflowRunStore? store;
        private readonly bool useSqlite;
        private readonly Guid runId;

        public RealSeam(WorkflowDefinition definition, bool? sqlite = null)
        {
            Definition = definition;
            Revision = WorkflowRevision.CreateProofOnly(definition, "for-each-sequence-barrier-real-executors");
            if (sqlite is { } chosen)
            {
                useSqlite = chosen;
                Directory.CreateDirectory(directory);
                store = Open();
                runId = store.Create(Revision, "input").Header.RunId;
            }
            else runId = Guid.NewGuid();
        }

        public WorkflowDefinition Definition { get; }
        public WorkflowRevision Revision { get; }
        public Action<ExecutionEvent>? OnEvent { get; set; }
        public WorkflowDispatchAdmissionOwner? Admission { get; private set; }
        public WorkflowRunner.StructuredActivationFrameOwner? FrameOwner { get; private set; }

        public ExecutionEvent[] Ordered
        {
            get { lock (sync) return events.OrderBy(evt => evt.Sequence).ToArray(); }
        }

        public string Trace => string.Join(" | ", Ordered.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.ScopeId}"));

        private IWorkflowRunStore Open() => useSqlite
            ? new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3"))
            : new FileRunJournal(directory);

        public Task<WorkflowExecutionResult> Start(WorkflowRunner runner, CancellationToken token = default) =>
            runner.ExecuteBodyLocalSequenceBarrierProofAsync(runId, Revision, "input", evt =>
            {
                lock (sync)
                {
                    store?.Append(runId, evt.Sequence - 1, [evt]);
                    events.Add(evt);
                }
                OnEvent?.Invoke(evt);
                return ValueTask.CompletedTask;
            }, token, ownerProbe: owner => Admission = owner, frameOwnerProbe: owner => FrameOwner = owner);

        /// <summary>Reopens the persisted run through a fresh store instance and checks it equals what the run recorded.</summary>
        public void AssertReopensIdentically()
        {
            if (store is null) throw new InvalidOperationException("The seam has no store.");
            var reopened = Open().Get(runId) ?? throw new InvalidOperationException("The run did not reopen.");
            Assert.Equal(Ordered, reopened.Events);
        }

        public void Dispose()
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(WorkflowExecutionResult? Result, Exception? Error)> Settle(Task<WorkflowExecutionResult> run)
    {
        try { return (await run.WaitAsync(Wait), null); }
        catch (TimeoutException) { throw; }
        catch (Exception exception) { return (null, exception); }
    }

    // ---- shared assertions ------------------------------------------------------------------------------------------

    private static bool IsAgentDescendantKind(string kind) =>
        kind.StartsWith("agent.", StringComparison.Ordinal) || kind.StartsWith("model.", StringComparison.Ordinal) ||
        kind.StartsWith("tool.", StringComparison.Ordinal);

    private static Guid? SequenceInvocationOf(ExecutionEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.Data)) return null;
        try
        {
            using var document = JsonDocument.Parse(evt.Data);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("sequenceLineage", out var lineage) &&
                lineage.TryGetProperty("SequenceInvocationId", out var id) ? id.GetGuid() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The seam guarantees that hold whatever the executors did: every started Sequence invocation has one terminal event
    /// in its own pass scope; no pass that never started recorded anything; every Agent, model and tool event sits in one
    /// started pass scope and names that pass's own Sequence invocation (never the root, never another pass's); and the
    /// admission owner holds nothing. Returns the terminal kind by pass scope.
    /// </summary>
    private static Dictionary<string, string> AssertSeamInvariants(RealSeam seam, string[] expectedStarted,
        bool quiescent = true)
    {
        var events = seam.Ordered;
        var trace = seam.Trace;
        Assert.Equal(expectedStarted, ForEachBodyLocalSequenceHardeningTests.StartedScopes(events));
        var terminals = ForEachBodyLocalSequenceHardeningTests.AssertEveryInvocationTerminal(events, trace);
        foreach (var unstarted in AllPasses.Except(expectedStarted))
            Assert.DoesNotContain(events, evt => evt.ScopeId is { } scope &&
                (scope == unstarted || scope.StartsWith(unstarted + "/", StringComparison.Ordinal)));
        var invocationByScope = events.Where(evt => evt.Kind == ExecutionEventKinds.SequenceStarted)
            .ToDictionary(evt => evt.ScopeId!, evt => evt.InvocationId!.Value);
        var descendants = events.Where(evt => IsAgentDescendantKind(evt.Kind)).ToArray();
        Assert.All(descendants, evt =>
        {
            Assert.True(evt.ScopeId is not null && invocationByScope.ContainsKey(evt.ScopeId),
                $"{evt.Kind} on {evt.NodeId} is in scope '{evt.ScopeId ?? "<root>"}': {trace}");
            Assert.Equal(invocationByScope[evt.ScopeId!], SequenceInvocationOf(evt));
        });
        if (quiescent)
        {
            Assert.Empty(seam.Admission!.Outstanding());
            Assert.Equal(0, seam.FrameOwner!.RunBudget.Reservation.DispatchTicketsOutstanding);
        }
        return terminals;
    }

    private static int Count(ExecutionEvent[] events, string kind, string scope) =>
        events.Count(evt => evt.Kind == kind && evt.ScopeId == scope);

    // ---- the gap ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_real_agent_executor_and_mcp_broker_revalidate_the_whole_definition_and_refuse_the_barrier_shape()
    {
        // Finding (executor-gap proof): AgentNodeExecutor.ExecuteAsync and McpToolBroker.OpenScope call
        // WorkflowValidator.ThrowIfInvalid(invocation.Revision.Definition), which rejects For Each + Sequence as
        // foreach.sequence.unsupported. Scripted executors (the earlier increments) skip that call, so the shape only
        // runs with the real executors once the public validator admits it.
        var model = new ScriptedModel((turn, _) => Text(turn.Item));
        var seam = new RealSeam(Workflow([]));
        var (result, error) = await Settle(seam.Start(new WorkflowRunner(null, RealAgents(model, new NoToolBroker(), project: false))));

        Assert.True(error is not null || result is { Failed: true }, seam.Trace);
        var refusal = error;
        while (refusal is not null && refusal is not ArgumentException) refusal = refusal.InnerException;
        Assert.Contains("foreach.sequence.unsupported", refusal?.Message, StringComparison.Ordinal);
        Assert.Empty(model.Items);

        // The seam's guarantee still holds for the refused pass: the invocation ends failed in its pass scope, pass 2 never starts.
        var terminals = AssertSeamInvariants(seam, ["each/1"]);
        Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/1"]);

        // The real broker refuses the same revision before it opens a scope.
        var context = new NodeInvocationContext(Guid.NewGuid(), seam.Revision, "agent-a", Guid.NewGuid(), (_, _) => ValueTask.CompletedTask);
        var brokerRefusal = Assert.Throws<ArgumentException>(() => new McpToolBroker([], new DemoToolPolicy()).OpenScope(context));
        Assert.Contains("foreach.sequence.unsupported", brokerRefusal.Message, StringComparison.Ordinal);
    }

    // ---- success with a real model loop and a real tool -------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_real_agent_with_a_real_mcp_tool_call_completes_every_pass_in_its_pass_scope_and_reopens_identically(bool sqlite)
    {
        await using var mcp = await McpFixture.StartAsync("demo.reverse", TimeSpan.FromSeconds(30), connections: 8);
        var model = new ScriptedModel((turn, _) => turn.AfterTool ? Text(turn.ToolResult!) : ToolCall(new() { ["text"] = turn.Item }));
        using var seam = new RealSeam(Workflow(mcp.Tools), sqlite);

        var (result, error) = await Settle(seam.Start(new WorkflowRunner(mcp.Broker, RealAgents(model, mcp.Broker))));
        var events = seam.Ordered;

        Assert.True(error is null && result is { Failed: false }, $"{error} {seam.Trace}");
        // The run's output is the Reverse step of the last item (the step reads the item, not the Agent's result).
        Assert.Equal("fe", result!.Output);
        // The real tool's result flowed back through the real model loop: each pass's Agent returns its item reversed.
        Assert.Equal(["ba", "dc", "fe"], AllPasses.Select(scope =>
        {
            using var completed = JsonDocument.Parse(Assert.Single(events, evt =>
                evt.Kind == ExecutionEventKinds.AgentCompleted && evt.ScopeId == scope).Data!);
            return completed.RootElement.GetProperty("output").GetString();
        }));
        var terminals = AssertSeamInvariants(seam, AllPasses);
        Assert.All(terminals.Values, kind => Assert.Equal(ExecutionEventKinds.SequenceCompleted, kind));
        Assert.Equal(6, model.Items.Count);
        foreach (var scope in AllPasses)
        {
            Assert.Equal(1, Count(events, ExecutionEventKinds.AgentStarted, scope));
            Assert.Equal(2, Count(events, ExecutionEventKinds.ModelRequested, scope));
            Assert.Equal(2, Count(events, ExecutionEventKinds.ModelResponded, scope));
            Assert.Equal(1, Count(events, ExecutionEventKinds.ToolRequested, scope));
            Assert.Equal(1, Count(events, ExecutionEventKinds.ToolAuthorized, scope));
            Assert.Equal(1, Count(events, ExecutionEventKinds.ToolCompleted, scope));
            Assert.Equal(1, Count(events, ExecutionEventKinds.AgentCompleted, scope));
            Assert.Equal(1, Count(events, ExecutionEventKinds.LoopIterationCompleted, scope));
        }
        // The tool call's own lineage names the first route of its pass.
        Assert.All(events.Where(evt => evt.Kind == ExecutionEventKinds.ToolCompleted), evt =>
            Assert.Contains($"\"DescendantScopeId\":\"{evt.ScopeId}/sequence/first\"", evt.Data, StringComparison.Ordinal));
        seam.AssertReopensIdentically();
    }

    // ---- failure modes ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_model_call_that_throws_in_pass_two_fails_that_pass_only_and_pass_three_never_starts(bool sqlite)
    {
        var model = new ScriptedModel((turn, _) => turn.Item == "cd"
            ? Task.FromException<ChatResponse>(new InvalidOperationException("scripted provider failure")) : Text(turn.Item));
        using var seam = new RealSeam(Workflow([]), sqlite);

        var (result, error) = await Settle(seam.Start(new WorkflowRunner(null, RealAgents(model, new NoToolBroker()))));
        var events = seam.Ordered;

        Assert.True(error is not null || result is { Failed: true }, seam.Trace);
        Assert.False(result?.OutcomeUnknown ?? false);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
        Assert.Contains(events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Failed);
        var terminals = AssertSeamInvariants(seam, ["each/1", "each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceCompleted, terminals["each/1"]);
        Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceOutputFailed,
            ForEachBodyLocalSequenceHardeningTests.OutputTerminalKind(events, "each/2", "first-agent"));
        Assert.Equal(1, Count(events, ExecutionEventKinds.AgentCompleted, "each/1"));
        Assert.Equal(1, Count(events, ExecutionEventKinds.AgentFailed, "each/2"));
        Assert.Equal(0, Count(events, ExecutionEventKinds.AgentCompleted, "each/2"));
        Assert.False(ForEachBodyLocalSequenceHardeningTests.HasIteration(events, ExecutionEventKinds.LoopIterationCompleted, "each/2"));
        Assert.Equal(["ab", "cd"], model.Items.Order(StringComparer.Ordinal));
        seam.AssertReopensIdentically();
    }

    [Fact]
    public async Task A_tool_call_that_times_out_after_dispatch_in_pass_two_records_uncertain_evidence_and_ends_the_run_outcome_unknown_like_the_root_sequence()
    {
        // Root Sequence parity (SequenceMcpEvidenceTests, allowOutcomeUnknown: true): tool.outcome-unknown evidence, a failed
        // output and a failed Sequence, and the run itself ends outcome unknown rather than failed, because the tool may
        // have run. The scripted model calls the tool again after the first failure: the real model loop tolerates exactly
        // one consecutive tool error (MaximumConsecutiveErrorsPerRequest = 1) and throws on the second.
        await using var mcp = await McpFixture.StartAsync("demo.slow", TimeSpan.FromMilliseconds(500), connections: 12);
        var model = new ScriptedModel((turn, _) => turn.Item == "cd" ? ToolCall([]) : Text(turn.Item));
        using var seam = new RealSeam(Workflow(mcp.Tools), sqlite: false);

        var (result, error) = await Settle(seam.Start(new WorkflowRunner(mcp.Broker, RealAgents(model, mcp.Broker))));
        var events = seam.Ordered;

        Assert.True(error is null && result is { OutcomeUnknown: true, Failed: true }, $"{error} {seam.Trace}");
        Assert.Contains(events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.OutcomeUnknown);
        Assert.DoesNotContain(events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Failed);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
        var terminals = AssertSeamInvariants(seam, ["each/1", "each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceCompleted, terminals["each/1"]);
        Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/2"]);
        Assert.Equal(2, Count(events, ExecutionEventKinds.ToolUncertain, "each/2"));
        Assert.Equal(0, Count(events, ExecutionEventKinds.ToolCompleted, "each/2"));
        Assert.Equal(1, Count(events, ExecutionEventKinds.AgentFailed, "each/2"));
        Assert.Equal(ExecutionEventKinds.SequenceOutputFailed,
            ForEachBodyLocalSequenceHardeningTests.OutputTerminalKind(events, "each/2", "first-agent"));
        Assert.Equal(1, Count(events, ExecutionEventKinds.AgentCompleted, "each/1"));
        Assert.Equal(0, Count(events, ExecutionEventKinds.ToolRequested, "each/1"));
        Assert.False(ForEachBodyLocalSequenceHardeningTests.HasIteration(events, ExecutionEventKinds.LoopIterationCompleted, "each/2"));
    }

    [Fact]
    public async Task One_unknown_tool_outcome_the_model_recovers_from_leaves_the_pass_completed_with_only_tool_evidence()
    {
        // Characterization of the real Agent loop, not a seam rule: after one outcome-unknown tool error the model is told
        // the call failed and may answer without it, so the Agent, the route, the Sequence and the run all complete. The
        // only trace of the unknown outcome is the tool.outcome-unknown event in the pass scope.
        await using var mcp = await McpFixture.StartAsync("demo.slow", TimeSpan.FromMilliseconds(500), connections: 12);
        var model = new ScriptedModel((turn, _) => turn.Item == "cd" && !turn.AfterTool ? ToolCall([]) : Text(turn.Item));
        using var seam = new RealSeam(Workflow(mcp.Tools), sqlite: false);

        var (result, error) = await Settle(seam.Start(new WorkflowRunner(mcp.Broker, RealAgents(model, mcp.Broker))));
        var events = seam.Ordered;

        Assert.True(error is null && result is { Failed: false, OutcomeUnknown: false }, $"{error} {seam.Trace}");
        var terminals = AssertSeamInvariants(seam, AllPasses);
        Assert.All(terminals.Values, kind => Assert.Equal(ExecutionEventKinds.SequenceCompleted, kind));
        Assert.Equal(1, Count(events, ExecutionEventKinds.ToolUncertain, "each/2"));
        Assert.Equal(1, Count(events, ExecutionEventKinds.AgentCompleted, "each/2"));
    }

    [Fact]
    public async Task Cancelling_the_host_mid_model_call_cancels_that_pass_through_the_real_model_loop()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedModel(async (turn, token) =>
        {
            if (turn.Item != "cd") return await Text(turn.Item);
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { observed.TrySetResult(); throw; }
            return await Text(turn.Item);
        });
        using var seam = new RealSeam(Workflow([]), sqlite: false);
        using var cancel = new CancellationTokenSource();
        var run = seam.Start(new WorkflowRunner(null, RealAgents(model, new NoToolBroker())), cancel.Token);
        await started.Task.WaitAsync(Wait);

        cancel.Cancel();
        var (result, error) = await Settle(run);
        var events = seam.Ordered;

        await observed.Task.WaitAsync(Wait);
        Assert.True(error is OperationCanceledException || result is { Cancelled: true }, $"{error} {seam.Trace}");
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
        Assert.Contains(events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Cancelled);
        var terminals = AssertSeamInvariants(seam, ["each/1", "each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceCompleted, terminals["each/1"]);
        Assert.Equal(ExecutionEventKinds.SequenceCancelled, terminals["each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceOutputCancelled,
            ForEachBodyLocalSequenceHardeningTests.OutputTerminalKind(events, "each/2", "first-agent"));
        Assert.Equal(0, Count(events, ExecutionEventKinds.AgentCompleted, "each/2"));
    }

    [Fact]
    public async Task Cancelling_the_host_mid_tool_call_records_uncertain_evidence_and_cancels_that_pass()
    {
        await using var mcp = await McpFixture.StartAsync("demo.slow", TimeSpan.FromSeconds(30), connections: 8);
        var model = new ScriptedModel((turn, _) => turn.Item == "cd" && !turn.AfterTool ? ToolCall([]) : Text(turn.Item));
        using var seam = new RealSeam(Workflow(mcp.Tools), sqlite: false);
        using var cancel = new CancellationTokenSource();
        seam.OnEvent = evt =>
        {
            if (evt.Kind == ExecutionEventKinds.ToolAuthorized) cancel.Cancel();
        };

        var (result, error) = await Settle(seam.Start(new WorkflowRunner(mcp.Broker, RealAgents(model, mcp.Broker)), cancel.Token));
        var events = seam.Ordered;

        Assert.True(error is OperationCanceledException || result is { Cancelled: true }, $"{error} {seam.Trace}");
        Assert.False(result?.OutcomeUnknown ?? false);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
        Assert.Contains(events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Cancelled);
        var terminals = AssertSeamInvariants(seam, ["each/1", "each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceCompleted, terminals["each/1"]);
        Assert.Equal(ExecutionEventKinds.SequenceCancelled, terminals["each/2"]);
        Assert.Equal(1, Count(events, ExecutionEventKinds.ToolUncertain, "each/2"));
        Assert.Equal(0, Count(events, ExecutionEventKinds.ToolCompleted, "each/2"));
        Assert.Equal(ExecutionEventKinds.SequenceOutputCancelled,
            ForEachBodyLocalSequenceHardeningTests.OutputTerminalKind(events, "each/2", "first-agent"));
    }

    [Fact]
    public async Task The_real_executor_stops_waiting_for_a_model_call_that_ignores_its_token_so_the_pass_is_cancelled_not_abandoned()
    {
        // The real executor races the model call against the token (RecordingClient: WaitAsync(cancellationToken)), so a
        // provider that ignores cancellation does not hold the run: the pass ends cancelled, no abandon grace is needed,
        // and the detached model call's late return reaches only a closed recorder.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedModel(async (turn, _) =>
        {
            if (turn.Item != "cd") return await Text(turn.Item);
            started.TrySetResult();
            await release.Task;
            returned.TrySetResult();
            return await Text(turn.Item);
        });
        using var seam = new RealSeam(Workflow([]), sqlite: false);
        using var cancel = new CancellationTokenSource();
        try
        {
            var run = seam.Start(new WorkflowRunner(null, RealAgents(model, new NoToolBroker())), cancel.Token);
            await started.Task.WaitAsync(Wait);
            cancel.Cancel();
            var (result, error) = await Settle(run);
            var events = seam.Ordered;

            Assert.True(error is OperationCanceledException || result is { Cancelled: true }, $"{error} {seam.Trace}");
            Assert.False(result?.OutcomeUnknown ?? false);
            var terminals = AssertSeamInvariants(seam, ["each/1", "each/2"]);
            Assert.Equal(ExecutionEventKinds.SequenceCancelled, terminals["each/2"]);

            release.SetResult();
            await returned.Task.WaitAsync(Wait);
            await Task.Delay(500);
            var after = seam.Ordered;
            Assert.Equal(events.Length, after.Length);
            Assert.Equal(0, Count(after, ExecutionEventKinds.ModelResponded, "each/2"));
            Assert.Equal(0, Count(after, ExecutionEventKinds.AgentCompleted, "each/2"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task A_tool_connection_that_ignores_its_token_is_abandoned_unknown_and_the_real_brokers_late_events_are_dropped()
    {
        // The only call the real executors cannot interrupt is one the host-supplied connect holds: the broker awaits the
        // connection with the invocation token, and a connect that ignores it keeps the real Agent (and Sequence output)
        // running past the host cancel. The seam then abandons the pass after the grace.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Connect 1 lists pass 1's tools (no tool call), 2 lists pass 2's, 3 is pass 2's dispatch: hold that one.
        await using var mcp = await McpFixture.StartAsync("demo.slow", TimeSpan.FromSeconds(30), connections: 8,
            async number =>
            {
                if (number != 3) return;
                started.TrySetResult();
                await release.Task;
                released.TrySetResult();
            });
        var model = new ScriptedModel((turn, _) => turn.Item == "cd" && !turn.AfterTool ? ToolCall([]) : Text(turn.Item));
        using var seam = new RealSeam(Workflow(mcp.Tools), sqlite: false);
        using var cancel = new CancellationTokenSource();
        try
        {
            var runner = new WorkflowRunner(mcp.Broker, RealAgents(model, mcp.Broker))
            {
                SequenceAbandonGrace = TimeSpan.FromMilliseconds(200)
            };
            var run = seam.Start(runner, cancel.Token);
            await started.Task.WaitAsync(Wait);
            seam.FrameOwner!.CancelFrame("each/2");
            cancel.Cancel();
            var result = await run.WaitAsync(Wait);
            var events = seam.Ordered;

            Assert.True(result.OutcomeUnknown && result.Failed, seam.Trace);
            Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
            Assert.Equal(ExecutionEventKinds.OutcomeUnknown, events[^1].Kind);
            var terminals = AssertSeamInvariants(seam, ["each/1", "each/2"], quiescent: false);
            Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/2"]);
            Assert.Equal(ExecutionEventKinds.SequenceOutputAbandoned,
                ForEachBodyLocalSequenceHardeningTests.OutputTerminalKind(events, "each/2", "first-agent"));
            // Pinned abandon limit (SequencePassAbandonAndPauseTests): the detached executor's tickets stay outstanding, so
            // the pass frame refuses to settle. Nothing leaks outside the abandoned pass, and pass 1 is fully settled.
            var outstanding = seam.Admission!.OutstandingIn("each/2");
            Assert.NotEmpty(outstanding);
            Assert.Empty(seam.Admission.Outstanding().Except(outstanding));
            Assert.Throws<InvalidOperationException>(() => seam.FrameOwner!.EnsureFrameSettled("each/2", null));

            // The detached connect returns, the real broker dispatches the tool and the real Agent finishes: nothing lands.
            release.SetResult();
            await released.Task.WaitAsync(Wait);
            await Task.Delay(1500);
            var after = seam.Ordered;
            Assert.Equal(events.Length, after.Length);
            Assert.Equal(ExecutionEventKinds.OutcomeUnknown, after[^1].Kind);
            Assert.Equal(0, Count(after, ExecutionEventKinds.ToolAuthorized, "each/2"));
            Assert.Equal(0, Count(after, ExecutionEventKinds.AgentCompleted, "each/2"));
        }
        finally
        {
            release.TrySetResult();
        }
    }
}
