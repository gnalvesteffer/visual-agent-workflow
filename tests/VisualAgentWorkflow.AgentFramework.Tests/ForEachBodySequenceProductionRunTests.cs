using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.AI;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, inline Sequence in For Each, increment 2: a definition marked <c>forEach.bodySequence = per-item-barrier</c> runs on
/// the ordinary dispatcher through the public runner entry, with the real <see cref="AgentNodeExecutor"/> over a scripted model. The
/// definition goes through the PUBLIC <see cref="WorkflowValidator.Validate"/> and <see cref="WorkflowRevision.Create"/> (no projection,
/// no proof seam, no <c>allowOutcomeUnknown</c> hack). The runner needs a nonzero abandon grace; every other entry is refused by name.
/// </summary>
public sealed class ForEachBodySequenceProductionRunTests
{
    private const string Code = "foreach.sequence.entry";
    private const string Provider = "pass-proof";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(250);
    private static readonly string[] AllPasses = ["each/1", "each/2", "each/3"];

    // ---- definition -------------------------------------------------------------------------------------------------

    internal static WorkflowDefinition Marked(int? agentTimeoutSeconds = null, bool agentOnSecondRoute = false)
    {
        var definition = ForEachBodyLocalSequenceHardeningTests.AgentRouteWorkflow(agentOnSecondRoute);
        var agent = definition.Nodes["agent-a"];
        if (agentOnSecondRoute)
            definition = definition with
            {
                Nodes = definition.Nodes.SetItem("agent-b", definition.Nodes["agent-b"] with
                {
                    Agent = definition.Nodes["agent-b"].Agent! with { Instructions = "second route" }
                })
            };
        return definition with
        {
            Nodes = definition.Nodes
                .SetItem("each", definition.Nodes["each"] with { ForEach = new(ForEachBodySequenceModes.PerItemBarrier) })
                .SetItem("agent-a", agent with { Agent = agent.Agent! with { TimeoutSeconds = agentTimeoutSeconds } })
        };
    }

    // ---- scripted model and real executor -----------------------------------------------------------------------------

    private sealed class ScriptedModel(Func<string, CancellationToken, Task<ChatResponse>> script) : IChatClient
    {
        public ConcurrentQueue<string> Items { get; } = new();
        /// <summary>True while the call being scripted is the second route's Agent (it carries the "second route" instructions).</summary>
        public static readonly AsyncLocal<bool> SecondRoute = new();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var all = messages.ToArray();
            var item = all.First(message => message.Role == ChatRole.User).Text;
            var second = options?.Instructions?.Contains("second route") == true ||
                all.Any(message => message.Role == ChatRole.System && message.Text.Contains("second route"));
            var keyed = second ? "second:" + item : item;
            Items.Enqueue(keyed);
            return script(keyed, cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private static readonly UsageDetails Usage = new() { InputTokenCount = 3, OutputTokenCount = 1, TotalTokenCount = 4 };

    private static Task<ChatResponse> Text(string text) => Task.FromResult(new ChatResponse(
        new ChatMessage(ChatRole.Assistant, text)) { FinishReason = ChatFinishReason.Stop, Usage = Usage });

    private static AgentNodeExecutor RealAgents(ScriptedModel model) => new([new AgentProviderRegistration(
        new(Provider, "Proof", "scripted-text-v1", true), () => model)], new NoToolBroker());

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

    /// <summary>The real executor behind a decorator that drops the invocation token, as an executor that ignores cancellation would.</summary>
    private sealed class TokenIgnoringAgents(AgentNodeExecutor inner) : IAgentNodeExecutor
    {
        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() => inner.ListProvidersAsync();

        public Task<string> ExecuteAsync(NodeInvocationContext invocation, string input,
            CancellationToken cancellationToken = default) => inner.ExecuteAsync(invocation, input, CancellationToken.None);
    }

    // ---- harness ----------------------------------------------------------------------------------------------------

    private sealed class Harness : IDisposable
    {
        private readonly object sync = new();
        private readonly List<ExecutionEvent> events = [];
        private readonly string directory = Path.Combine(Path.GetTempPath(), $"vaw-fe-seq-{Guid.NewGuid():N}");
        private readonly IWorkflowRunStore? store;
        private readonly bool sqlite;
        private readonly Guid runId;

        public Harness(WorkflowDefinition definition, bool? sqlite = null)
        {
            Revision = WorkflowRevision.Create(definition, "for-each-sequence-production");
            if (sqlite is { } chosen)
            {
                this.sqlite = chosen;
                Directory.CreateDirectory(directory);
                store = Open();
                runId = store.Create(Revision, "input").Header.RunId;
            }
            else runId = Guid.NewGuid();
        }

        public WorkflowRevision Revision { get; }
        public Action<ExecutionEvent>? OnEvent { get; set; }
        public WorkflowDispatchAdmissionOwner? Admission { get; private set; }
        public WorkflowRunner.StructuredActivationFrameOwner? FrameOwner { get; private set; }
        public void SetOwner(WorkflowRunner.StructuredActivationFrameOwner owner) => FrameOwner = owner;

        public ExecutionEvent[] Ordered
        {
            get { lock (sync) return events.OrderBy(evt => evt.Sequence).ToArray(); }
        }

        public string Trace => string.Join(" | ", Ordered.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.ScopeId}"));

        private IWorkflowRunStore Open() => sqlite
            ? new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3"))
            : new FileRunJournal(directory);

        private ValueTask Record(ExecutionEvent evt)
        {
            lock (sync)
            {
                store?.Append(runId, evt.Sequence - 1, [evt]);
                events.Add(evt);
            }
            OnEvent?.Invoke(evt);
            return ValueTask.CompletedTask;
        }

        /// <summary>Runs through the public runner entry (no probes).</summary>
        public Task<WorkflowExecutionResult> StartPublic(WorkflowRunner runner, CancellationToken token = default) =>
            runner.ExecuteWithOutcomeAsync(runId, Revision, "input", null, Record, token);

        /// <summary>Runs through the same ordinary entry, with observers of the run's admission owner and frame owner.</summary>
        public Task<WorkflowExecutionResult> Start(WorkflowRunner runner, CancellationToken token = default) =>
            runner.ExecuteWithProductionDispatchAdmissionProofAsync(runId, Revision, "input", _ => { }, Record, token,
                ownerProbe: owner => Admission = owner, frameOwnerProbe: owner => FrameOwner = owner);

        public RunSnapshot Reopen() => Open().Get(runId) ?? throw new InvalidOperationException("The run did not reopen.");

        public void AssertReopensIdentically() => Assert.Equal(Ordered, Reopen().Events);

        public void Dispose()
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static WorkflowRunner Runner(IAgentNodeExecutor agents, TimeSpan? grace = null) =>
        new(null, agents) { SequenceAbandonGrace = grace ?? Grace };

    private static async Task<(WorkflowExecutionResult? Result, Exception? Error)> Settle(Task<WorkflowExecutionResult> run)
    {
        try { return (await run.WaitAsync(Wait), null); }
        catch (TimeoutException) { throw; }
        catch (Exception exception) { return (null, exception); }
    }

    private static int Count(ExecutionEvent[] events, string kind, string scope) =>
        events.Count(evt => evt.Kind == kind && evt.ScopeId == scope);

    /// <summary>Every started invocation ends with one terminal event in its own pass scope; unstarted passes record nothing.</summary>
    private static Dictionary<string, string> AssertInvariants(Harness run, string[] expectedStarted, bool quiescent = true)
    {
        var events = run.Ordered;
        Assert.Equal(expectedStarted, ForEachBodyLocalSequenceHardeningTests.StartedScopes(events));
        var terminals = ForEachBodyLocalSequenceHardeningTests.AssertEveryInvocationTerminal(events, run.Trace);
        foreach (var unstarted in AllPasses.Except(expectedStarted))
            Assert.DoesNotContain(events, evt => evt.ScopeId is { } scope &&
                (scope == unstarted || scope.StartsWith(unstarted + "/", StringComparison.Ordinal)));
        if (quiescent)
        {
            Assert.Empty(run.Admission!.Outstanding());
            Assert.Equal(0, run.FrameOwner!.RunBudget.Reservation.DispatchTicketsOutstanding);
        }
        return terminals;
    }

    // ---- validation and publish -------------------------------------------------------------------------------------

    [Fact]
    public void The_marked_definition_passes_public_validation_and_publishes()
    {
        Assert.Empty(WorkflowValidator.Validate(Marked()));
        Assert.NotNull(WorkflowRevision.Create(Marked(), "author"));
    }

    // ---- completion -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_marked_definition_runs_three_passes_with_the_real_executor_and_reconciles_terminal_after_reopen(bool sqlite)
    {
        var model = new ScriptedModel((item, _) => Text(item));
        using var run = new Harness(Marked(), sqlite);

        var (result, error) = await Settle(run.Start(Runner(RealAgents(model))));
        var events = run.Ordered;

        Assert.True(error is null && result is { Failed: false, Cancelled: false, OutcomeUnknown: false }, $"{error} {run.Trace}");
        Assert.Equal("fe", result!.Output);
        var terminals = AssertInvariants(run, AllPasses);
        Assert.All(terminals.Values, kind => Assert.Equal(ExecutionEventKinds.SequenceCompleted, kind));
        Assert.Equal(["ab", "cd", "ef"], model.Items.Order(StringComparer.Ordinal));
        foreach (var scope in AllPasses)
        {
            Assert.Equal(1, Count(events, ExecutionEventKinds.AgentCompleted, scope));
            Assert.Equal(1, Count(events, ExecutionEventKinds.LoopIterationCompleted, scope));
            Assert.Equal(2, Count(events, ExecutionEventKinds.SequenceOutputCompleted, scope));
        }
        Assert.Equal(ExecutionEventKinds.Completed, events[^1].Kind);
        // One shared 1 + N charge pool: three passes at 1 + 2 outputs.
        Assert.Equal(9, run.FrameOwner!.RunBudget.Reservation.BodyPassesUsed);
        run.AssertReopensIdentically();

        var snapshot = run.Reopen();
        var reconciliation = WorkflowRunReconciliation.Assess(snapshot, null);
        Assert.Equal(RunRecoveryDisposition.Terminal, reconciliation.Disposition);
        Assert.Equal(0, reconciliation.TotalUnresolvedWork);
        Assert.False(reconciliation.HasIncompleteCorrelation);
    }

    [Fact]
    public async Task The_public_runner_entry_runs_a_marked_definition_without_any_probe()
    {
        var model = new ScriptedModel((item, _) => Text(item));
        using var run = new Harness(Marked());

        var (result, error) = await Settle(run.StartPublic(Runner(RealAgents(model))));

        Assert.True(error is null && result is { Failed: false, Output: "fe" }, $"{error} {run.Trace}");
    }

    /// <summary>
    /// A failed or cancelled model call recorded <c>model.requested</c> and never <c>model.responded</c>, and the reader (existing behaviour,
    /// the same for an unmarked run) cannot tell whether the provider acted: exactly one unresolved Model item on the Agent, nothing else.
    /// </summary>
    private static void AssertModelCallUnresolved(RunReconciliation reconciliation, Harness run)
    {
        Assert.True(reconciliation.Disposition == RunRecoveryDisposition.UnresolvedWork, $"{reconciliation.Disposition} {run.Trace}");
        Assert.False(reconciliation.CanResume);
        Assert.False(reconciliation.HasIncompleteCorrelation);
        var work = Assert.Single(reconciliation.UnresolvedWork);
        Assert.Equal(UnresolvedWorkKind.Model, work.Kind);
        Assert.Equal(UnresolvedWorkState.AwaitingOutcome, work.State);
        Assert.Equal("agent-a", work.NodeId);
        Assert.Equal(1, reconciliation.TotalUnresolvedWork);
    }

    // ---- failure ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_model_failure_in_pass_two_fails_the_item_pass_three_never_starts_and_reconciliation_reports_the_unanswered_model_call(bool sqlite)
    {
        var model = new ScriptedModel((item, _) => item == "cd"
            ? Task.FromException<ChatResponse>(new InvalidOperationException("scripted provider failure")) : Text(item));
        using var run = new Harness(Marked(), sqlite);

        var (result, error) = await Settle(run.Start(Runner(RealAgents(model))));
        var events = run.Ordered;

        Assert.True(error is not null || result is { Failed: true }, run.Trace);
        Assert.False(result?.OutcomeUnknown ?? false);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
        Assert.Contains(events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Failed);
        var terminals = AssertInvariants(run, ["each/1", "each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceCompleted, terminals["each/1"]);
        Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceOutputFailed,
            ForEachBodyLocalSequenceHardeningTests.OutputTerminalKind(events, "each/2", "first-agent"));
        // Pass 2 failed, so pass 3 never starts: its item never reaches the model.
        Assert.Equal(["ab", "cd"], model.Items.Order(StringComparer.Ordinal));
        // Failed charges are not refunded: two passes at 1 + 2 each, nothing drawn for pass 3.
        Assert.Equal(6, run.FrameOwner!.RunBudget.Reservation.BodyPassesUsed);
        run.AssertReopensIdentically();
        var reconciliation = WorkflowRunReconciliation.Assess(run.Reopen(), null);
        AssertModelCallUnresolved(reconciliation, run);
    }

    [Fact]
    public async Task A_model_call_that_times_out_in_pass_two_fails_the_item_and_pass_three_never_starts()
    {
        var model = new ScriptedModel(async (item, _) =>
        {
            if (item == "cd") await Task.Delay(Timeout.InfiniteTimeSpan);
            return await Text(item);
        });
        using var run = new Harness(Marked(agentTimeoutSeconds: 1));

        var (result, error) = await Settle(run.Start(Runner(RealAgents(model))));
        var events = run.Ordered;

        Assert.True(error is not null || result is { Failed: true }, run.Trace);
        Assert.False(result?.OutcomeUnknown ?? false);
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.Completed);
        var terminals = AssertInvariants(run, ["each/1", "each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/2"]);
        Assert.Equal(1, Count(events, ExecutionEventKinds.AgentFailed, "each/2"));
        Assert.Equal(["ab", "cd"], model.Items.Order(StringComparer.Ordinal));
    }

    // ---- cancel -----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_the_host_mid_model_call_is_an_ordinary_cancel_within_the_grace_and_reconciliation_reports_the_unanswered_model_call(bool sqlite)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedModel(async (item, token) =>
        {
            if (item != "cd") return await Text(item);
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return await Text(item);
        });
        using var run = new Harness(Marked(), sqlite);
        using var cancel = new CancellationTokenSource();
        var task = run.Start(Runner(RealAgents(model), TimeSpan.FromSeconds(20)), cancel.Token);
        await started.Task.WaitAsync(Wait);

        cancel.Cancel();
        var (result, error) = await Settle(task);
        var events = run.Ordered;

        Assert.True(error is OperationCanceledException || result is { Cancelled: true }, $"{error} {run.Trace}");
        Assert.False(result?.OutcomeUnknown ?? false);
        Assert.DoesNotContain(events, evt => evt.Kind is ExecutionEventKinds.Completed or ExecutionEventKinds.OutcomeUnknown);
        Assert.Contains(events, evt => evt.NodeId is null && evt.Kind == ExecutionEventKinds.Cancelled);
        var terminals = AssertInvariants(run, ["each/1", "each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceCancelled, terminals["each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceOutputCancelled,
            ForEachBodyLocalSequenceHardeningTests.OutputTerminalKind(events, "each/2", "first-agent"));
        run.AssertReopensIdentically();
        var reconciliation = WorkflowRunReconciliation.Assess(run.Reopen(), null);
        AssertModelCallUnresolved(reconciliation, run);
    }

    [Fact]
    public async Task A_failing_second_route_cancels_the_hung_first_route_through_the_pass_frame_link()
    {
        // Route two's Agent fails on item 2 while route one's Agent is held waiting for its token. The pass frame token reaches
        // route one, so it ends cancelled (never abandoned) and the run ends an ordinary failure with no grace elapsing.
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedModel(async (item, token) =>
        {
            if (item == "cd")
            {
                firstStarted.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) { firstObserved.TrySetResult(); throw; }
            }
            if (item == "second:cd")
            {
                await firstStarted.Task;
                throw new InvalidOperationException("scripted second route failure");
            }
            return await Text(item.Replace("second:", ""));
        });
        using var run = new Harness(Marked(agentOnSecondRoute: true));

        var (result, error) = await Settle(run.Start(Runner(RealAgents(model), TimeSpan.FromSeconds(20))));

        await firstObserved.Task.WaitAsync(Wait);
        Assert.True(error is not null || result is { Failed: true }, run.Trace);
        Assert.False(result?.OutcomeUnknown ?? false);
        var events = run.Ordered;
        var terminals = AssertInvariants(run, ["each/1", "each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceOutputCancelled,
            ForEachBodyLocalSequenceHardeningTests.OutputTerminalKind(events, "each/2", "first-agent"));
        Assert.Equal(ExecutionEventKinds.SequenceOutputFailed,
            ForEachBodyLocalSequenceHardeningTests.OutputTerminalKind(events, "each/2", "second-agent"));
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.OutcomeUnknown);
    }

    [Fact]
    public async Task A_pass_frame_cancel_reaches_the_running_route_through_the_scope_link_and_fails_the_item_within_the_grace()
    {
        // The pass-frame token link is the cancel path a For Each owner uses for a pass (a Break drain, or any pass cancel). Only the
        // link carries it to a Sequence route's executor: the host token is untouched here. Honored within the grace it is an
        // ordinary stop, not an abandon, and pass 3 never starts.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedModel(async (item, token) =>
        {
            if (item != "cd") return await Text(item);
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { observed.TrySetResult(); throw; }
            return await Text(item);
        });
        using var run = new Harness(Marked());
        var task = run.Start(Runner(RealAgents(model), TimeSpan.FromSeconds(20)));
        await started.Task.WaitAsync(Wait);

        run.FrameOwner!.CancelFrame("each/2");
        var (result, error) = await Settle(task);

        await observed.Task.WaitAsync(Wait);
        Assert.True(error is not null || result is { Failed: true }, run.Trace);
        Assert.False(result?.OutcomeUnknown ?? false);
        var events = run.Ordered;
        Assert.DoesNotContain(events, evt => evt.Kind is ExecutionEventKinds.Completed or ExecutionEventKinds.OutcomeUnknown);
        var terminals = AssertInvariants(run, ["each/1", "each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceCancelled, terminals["each/2"]);
        Assert.Equal(ExecutionEventKinds.SequenceOutputCancelled,
            ForEachBodyLocalSequenceHardeningTests.OutputTerminalKind(events, "each/2", "first-agent"));
    }

    // ---- abandon ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_token_ignoring_executor_is_abandoned_after_the_grace_the_run_ends_outcome_unknown_and_reconciliation_reports_unresolved_work(bool sqlite)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedModel(async (item, _) =>
        {
            if (item != "cd") return await Text(item);
            started.TrySetResult();
            await release.Task;
            return await Text(item);
        });
        using var run = new Harness(Marked(), sqlite);
        using var cancel = new CancellationTokenSource();
        try
        {
            var task = run.Start(Runner(new TokenIgnoringAgents(RealAgents(model))), cancel.Token);
            await started.Task.WaitAsync(Wait);

            cancel.Cancel();
            var result = await task.WaitAsync(Wait);
            var events = run.Ordered;

            Assert.True(result is { OutcomeUnknown: true, Failed: true }, run.Trace);
            Assert.Equal(ExecutionEventKinds.OutcomeUnknown, events[^1].Kind);
            Assert.DoesNotContain(events, evt => evt.Kind is ExecutionEventKinds.Completed or ExecutionEventKinds.Cancelled or ExecutionEventKinds.Failed && evt.NodeId is null);
            var terminals = AssertInvariants(run, ["each/1", "each/2"], quiescent: false);
            Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/2"]);
            Assert.Equal(ExecutionEventKinds.SequenceOutputAbandoned,
                ForEachBodyLocalSequenceHardeningTests.OutputTerminalKind(events, "each/2", "first-agent"));
            // The item failed and no further pass started.
            Assert.False(ForEachBodyLocalSequenceHardeningTests.HasIteration(events, ExecutionEventKinds.LoopIterationCompleted, "each/2"));
            Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.LoopStopped);
            // RevokeUnstarted is NOT called on abandon: the detached executor's started ticket stays outstanding in the pass.
            var outstanding = run.Admission!.OutstandingIn("each/2");
            Assert.Contains("agent-a:Started", outstanding);
            // A never-started leftover (the route step or the collector the stopped framework never delivered to) stays admitted:
            // a RevokeUnstarted sweep at abandon would remove it, and would race a live orphan between Admit and Send.
            Assert.Contains(outstanding, ticket => ticket.EndsWith(":Admitted", StringComparison.Ordinal));
            Assert.Empty(run.Admission.Outstanding().Except(outstanding));
            Assert.Throws<InvalidOperationException>(() => run.FrameOwner!.EnsureFrameSettled("each/2", null));

            // The detached executor finishes later: nothing lands after the terminal.
            release.SetResult();
            await Task.Delay(750);
            Assert.Equal(events.Length, run.Ordered.Length);

            run.AssertReopensIdentically();
            var reconciliation = WorkflowRunReconciliation.Assess(run.Reopen(), null);
            Assert.Equal(RunRecoveryDisposition.UnresolvedWork, reconciliation.Disposition);
            Assert.False(reconciliation.CanResume);
            Assert.False(reconciliation.HasIncompleteCorrelation, string.Join(",", reconciliation.UnresolvedWork));
            // Exactly: the abandoned Agent's own node and model call (never answered) and the abandoned Sequence output(s) of pass 2
            // (OutcomeUnknown, on the Sequence node, correlated by activation). The second route may or may not have settled before the grace.
            Assert.Contains(reconciliation.UnresolvedWork, work => work is { Kind: UnresolvedWorkKind.Node, State: UnresolvedWorkState.AwaitingOutcome, NodeId: "agent-a" });
            Assert.Contains(reconciliation.UnresolvedWork, work => work is { Kind: UnresolvedWorkKind.Model, State: UnresolvedWorkState.AwaitingOutcome, NodeId: "agent-a" });
            var abandoned = reconciliation.UnresolvedWork.Where(work => work.State == UnresolvedWorkState.OutcomeUnknown).ToArray();
            Assert.InRange(abandoned.Length, 1, 2);
            Assert.All(abandoned, work =>
            {
                Assert.Equal(UnresolvedWorkKind.Node, work.Kind);
                Assert.Equal("sequence", work.NodeId);
                Assert.NotNull(work.CallId);
            });
            Assert.Equal(2 + abandoned.Length, reconciliation.TotalUnresolvedWork);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    // ---- repeat gate ------------------------------------------------------------------------------------------------

    public static IEnumerable<object[]> Repeats() => Enumerable.Range(1, 20).Select(index => new object[] { index });

    [Theory]
    [MemberData(nameof(Repeats))]
    public async Task The_throw_cancel_abandon_timeout_and_pass_two_failure_scenarios_stay_green_when_repeated(int repeat)
    {
        // throw
        var thrown = new ScriptedModel((item, _) => item == "cd"
            ? Task.FromException<ChatResponse>(new InvalidOperationException("scripted")) : Text(item));
        using (var run = new Harness(Marked()))
        {
            var (result, error) = await Settle(run.Start(Runner(RealAgents(thrown))));
            Assert.True(error is not null || result is { Failed: true }, $"throw #{repeat}: {run.Trace}");
            var terminals = AssertInvariants(run, ["each/1", "each/2"]);
            Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/2"]);
            Assert.Equal(["ab", "cd"], thrown.Items.Order(StringComparer.Ordinal));
        }

        // cancel within the grace
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelModel = new ScriptedModel(async (item, token) =>
        {
            if (item != "cd") return await Text(item);
            held.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return await Text(item);
        });
        using (var run = new Harness(Marked()))
        using (var cancel = new CancellationTokenSource())
        {
            var task = run.Start(Runner(RealAgents(cancelModel), TimeSpan.FromSeconds(20)), cancel.Token);
            await held.Task.WaitAsync(Wait);
            cancel.Cancel();
            var (result, error) = await Settle(task);
            Assert.True(error is OperationCanceledException || result is { Cancelled: true }, $"cancel #{repeat}: {run.Trace}");
            var terminals = AssertInvariants(run, ["each/1", "each/2"]);
            Assert.Equal(ExecutionEventKinds.SequenceCancelled, terminals["each/2"]);
        }

        // abandon
        var abandonStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandonRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandonModel = new ScriptedModel(async (item, _) =>
        {
            if (item != "cd") return await Text(item);
            abandonStarted.TrySetResult();
            await abandonRelease.Task;
            return await Text(item);
        });
        try
        {
            using var run = new Harness(Marked());
            using var cancel = new CancellationTokenSource();
            var task = run.Start(Runner(new TokenIgnoringAgents(RealAgents(abandonModel)), TimeSpan.FromMilliseconds(100)), cancel.Token);
            await abandonStarted.Task.WaitAsync(Wait);
            cancel.Cancel();
            var result = await task.WaitAsync(Wait);
            Assert.True(result is { OutcomeUnknown: true, Failed: true }, $"abandon #{repeat}: {run.Trace}");
            var terminals = AssertInvariants(run, ["each/1", "each/2"], quiescent: false);
            Assert.Equal(ExecutionEventKinds.SequenceFailed, terminals["each/2"]);
        }
        finally
        {
            abandonRelease.TrySetResult();
        }

        // timeout (the executor's own deadline; one second is its minimum)
        if (repeat % 5 == 0)
        {
            var timeoutModel = new ScriptedModel(async (item, _) =>
            {
                if (item == "cd") await Task.Delay(Timeout.InfiniteTimeSpan);
                return await Text(item);
            });
            using var run = new Harness(Marked(agentTimeoutSeconds: 1));
            var (result, error) = await Settle(run.Start(Runner(RealAgents(timeoutModel))));
            Assert.True(error is not null || result is { Failed: true }, $"timeout #{repeat}: {run.Trace}");
            AssertInvariants(run, ["each/1", "each/2"]);
        }
    }

    // ---- entry rules ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_without_a_nonzero_abandon_grace_is_refused_by_name_before_any_event(bool zero)
    {
        var events = 0;
        ValueTask Count(ExecutionEvent _) { events++; return ValueTask.CompletedTask; }
        var runner = zero ? new WorkflowRunner(null, null) { SequenceAbandonGrace = TimeSpan.Zero } : new WorkflowRunner(null, null);
        var revision = WorkflowRevision.Create(Marked(), "author");

        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() => runner.ExecuteAsync(Guid.NewGuid(), revision, "in", Count));
        Assert.Contains(Code, error.Message);
        Assert.Contains("nonzero abandon grace is required", error.Message);
        Assert.Contains(Code, (await Assert.ThrowsAnyAsync<ArgumentException>(() => runner.ExecuteWithOutcomeAsync(Guid.NewGuid(), revision, "in", null, Count))).Message);
        Assert.Equal(0, events);
    }

    [Fact]
    public async Task A_controlled_run_is_refused_by_name_before_any_event()
    {
        var events = 0;
        ValueTask Count(ExecutionEvent _) { events++; return ValueTask.CompletedTask; }
        var revision = WorkflowRevision.Create(Marked(), "author");

        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            Runner(RealAgents(new ScriptedModel((item, _) => Text(item)))).ExecuteControlledAsync(Guid.NewGuid(), revision, "in", Count, new NoGate()));

        Assert.Contains(Code, error.Message);
        Assert.Contains("controlled runs", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, events);
    }

    private sealed class NoGate : IWorkflowExecutionGate
    {
        public ValueTask WaitForBoundaryAsync(string? nextNodeId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Checkpoint_admission_and_a_checkpointed_run_refuse_by_name_ahead_of_the_pure_node_allowlist()
    {
        var definition = Marked();
        var error = Assert.ThrowsAny<ArgumentException>(() => WorkflowRunner.ValidateCheckpointGraph(definition,
            allowLoopCheckpointRecovery: true, allowForEachCheckpointRecovery: true));
        Assert.Contains(Code, error.Message);
        Assert.Contains("checkpoint runs", error.Message, StringComparison.OrdinalIgnoreCase);
        // The pure-node allowlist (an Agent is not allowed) must not be what answered.
        Assert.DoesNotContain("deterministic", error.Message);

        var revision = WorkflowRevision.Create(definition, "author");
        var runnerError = await Assert.ThrowsAnyAsync<ArgumentException>(() => Runner(null!).ExecuteCheckpointedAsync(Guid.NewGuid(), revision, "in",
            _ => ValueTask.CompletedTask, new NoCheckpointSink()));
        Assert.Contains(Code, runnerError.Message);
    }

    private sealed class NoCheckpointSink : IWorkflowCheckpointSink
    {
        public bool AllowLoopCheckpointRecovery => true;
        public bool AllowForEachCheckpointRecovery => true;
        public NativeWorkflowCheckpoint? RestoredCheckpoint => null;
        public ValueTask<bool> CaptureAsync(NativeWorkflowCheckpoint checkpoint) => ValueTask.FromResult(true);
    }

    [Fact]
    public async Task A_parent_that_pins_a_child_with_a_marked_for_each_is_refused_before_any_event_and_child_runs_do_not_run_it()
    {
        var child = WorkflowRevision.Create(Marked(), "child");
        var parent = ForEachSequenceChildMirrorTests.ForEachParent("marked-parent", child);
        var events = 0;
        ValueTask Count(ExecutionEvent _) { events++; return ValueTask.CompletedTask; }
        var revision = WorkflowRevision.Create(parent, "parent");

        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            Runner(RealAgents(new ScriptedModel((item, _) => Text(item)))).ExecuteAsync(Guid.NewGuid(), revision, "in", Count));

        Assert.Contains(Code, error.Message);
        Assert.Contains("pinned child", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, events);
        // The funnel rule for a child run reached at run time (an interface call resolves its child late) names the child entry.
        Assert.Contains("child workflow run", Assert.IsType<ValidationIssue>(
            WorkflowValidator.ExecutionRefusal(Marked(), ForEachSequenceEntry.ChildCall, Grace)).Message);
    }

    [Fact]
    public async Task Every_internal_proof_entry_still_refuses_a_marked_revision_by_name()
    {
        var revision = WorkflowRevision.Create(Marked(), "author");
        var runner = Runner(RealAgents(new ScriptedModel((item, _) => Text(item))));

        Assert.Contains(Code, (await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            runner.ExecuteBodyLocalSequenceBarrierProofAsync(Guid.NewGuid(), revision, "in", _ => ValueTask.CompletedTask))).Message);
        Assert.Contains(Code, (await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            runner.ExecuteWithProductionDispatchAdmissionProofAsync(Guid.NewGuid(), revision, "in", _ => { },
                _ => ValueTask.CompletedTask, sequencePassScopeId: "each/1"))).Message);
    }

    // ---- pool -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Two_runs_of_the_same_definition_do_not_share_a_charge_pool()
    {
        // A pool of exactly 9 admits three passes at 1 + 2. If two runs shared it, the second would be refused.
        var model = new ScriptedModel((item, _) => Text(item));
        var runner = Runner(RealAgents(model));
        using var first = new Harness(Marked());
        using var second = new Harness(Marked());

        var results = await Task.WhenAll(
            runner.ExecuteWithLoopBudgetsProofAsync(Guid.NewGuid(), first.Revision, "input", 9, 100_000, _ => ValueTask.CompletedTask,
                frameOwnerProbe: owner => first.SetOwner(owner)).WaitAsync(Wait),
            runner.ExecuteWithLoopBudgetsProofAsync(Guid.NewGuid(), second.Revision, "input", 9, 100_000, _ => ValueTask.CompletedTask,
                frameOwnerProbe: owner => second.SetOwner(owner)).WaitAsync(Wait));

        Assert.All(results, result => Assert.True(result is { Failed: false, Output: "fe" }));
        Assert.NotSame(first.FrameOwner!.RunBudget, second.FrameOwner!.RunBudget);
        Assert.Equal(9, first.FrameOwner.RunBudget.Reservation.BodyPassesUsed);
        Assert.Equal(9, second.FrameOwner.RunBudget.Reservation.BodyPassesUsed);
    }

    [Fact]
    public async Task A_pool_that_cannot_hold_a_pass_and_its_outputs_fails_closed_and_charges_are_not_refunded()
    {
        var model = new ScriptedModel((item, _) => Text(item));
        using var run = new Harness(Marked());

        var (result, error) = await Settle(Runner(RealAgents(model)).ExecuteWithLoopBudgetsProofAsync(Guid.NewGuid(), run.Revision, "input",
            8, 100_000, _ => ValueTask.CompletedTask, frameOwnerProbe: owner => run.SetOwner(owner)));

        Assert.True(error is not null || result is { Failed: true });
        // Two passes fit (6 of 8); the third pass's 3 do not, and nothing is returned to the pool.
        Assert.Equal(6, run.FrameOwner!.RunBudget.Reservation.BodyPassesUsed);
        Assert.Equal(["ab", "cd"], model.Items.Order(StringComparer.Ordinal));
    }
}
