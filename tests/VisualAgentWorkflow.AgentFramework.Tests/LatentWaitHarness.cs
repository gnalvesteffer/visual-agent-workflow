using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Shared fixtures for the latent Wait runtime tests (Decision 0081, increment 3): a two-output Sequence with an authored latent Wait,
/// a gate-controlled tool broker, a signalling journal and a host that drives the production runner through <see cref="ControlledRun"/>.
/// Waits are driven by <see cref="ManualTimeProvider"/>; tests await journal conditions or explicit gates and never sleep to order events.
/// </summary>
internal sealed class LatentWaitHarness : IDisposable
{
    public static readonly DateTimeOffset Start = new(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);
    public readonly string Directory = Path.Combine(Path.GetTempPath(), "vaw-latent-" + Guid.NewGuid());
    public readonly ManualTimeProvider Clock = new(Start);
    public readonly SemaphoreSlim Slot = new(1, 1);
    private readonly List<IDisposable> disposables = [];

    public void Dispose()
    {
        foreach (var disposable in disposables) disposable.Dispose();
        Slot.Dispose();
        if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true);
    }

    private static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) => new(new(from, fromPin), new(to, toPin), "execution");

    private static NodeDefinition Tool(string binding) => new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest(binding, new string('a', 64))) { McpArgumentsJson = "{}" };

    /// <summary>
    /// input -> Sequence[first, second]. first: [wait] -> tool "demo.first" -> output. second: [wait-second] -> tool "demo.second" -> output.
    /// <paramref name="firstMode"/> and <paramref name="secondMode"/> set the Wait's authored mode (null = serial).
    /// </summary>
    public static WorkflowDefinition Graph(string? firstMode = WorkflowWaitModes.Latent, bool waitInFirst = true, bool waitInSecond = false,
        string? secondMode = WorkflowWaitModes.Latent, long milliseconds = 60_000, long secondMilliseconds = 60_000)
    {
        var nodes = new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) },
            ["first-tool"] = Tool("demo.first"),
            ["second-tool"] = Tool("demo.second"),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        };
        var execution = new Dictionary<string, ConnectionDefinition>
        {
            ["input-sequence"] = Exec("input", "then", "sequence", "execute"),
            ["first-output"] = Exec("first-tool", "then", "output", "execute"),
            ["second-output"] = Exec("second-tool", "then", "output", "execute")
        };
        var firstHead = "first-tool";
        if (waitInFirst)
        {
            nodes["wait"] = new(NodeTypes.Wait, "1.0.0") { Wait = new(milliseconds) { Mode = firstMode } };
            execution["wait-tool"] = Exec("wait", "then", "first-tool", "execute");
            firstHead = "wait";
        }
        var secondHead = "second-tool";
        if (waitInSecond)
        {
            nodes["wait-second"] = new(NodeTypes.Wait, "1.0.0") { Wait = new(secondMilliseconds) { Mode = secondMode } };
            execution["wait-second-tool"] = Exec("wait-second", "then", "second-tool", "execute");
            secondHead = "wait-second";
        }
        execution["sequence-first"] = Exec("sequence", "then.first", firstHead, "execute");
        execution["sequence-second"] = Exec("sequence", "then.second", secondHead, "execute");
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "latent-wait", "input", nodes.ToImmutableSortedDictionary(),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
        { ExecutionConnections = execution.ToImmutableSortedDictionary() };
    }

    public sealed class GateBroker(Func<string, CancellationToken, Task<string>> invoke) : INodeToolBroker
    {
        public List<string> Started { get; } = [];
        public Task<IReadOnlyList<ToolBindingDescriptor>> ListBindingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
        public INodeToolScope OpenScope(NodeInvocationContext invocation) => new Scope(this);

        private sealed class Scope(GateBroker owner) : INodeToolScope
        {
            public Task<IReadOnlyList<ToolBindingDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
            public Task<string> InvokeAsync(string bindingId, string input, CancellationToken cancellationToken = default) => Invoke(bindingId, cancellationToken);
            public Task<string> InvokeJsonAsync(string bindingId, JsonElement arguments, CancellationToken cancellationToken = default) => Invoke(bindingId, cancellationToken);
            private Task<string> Invoke(string bindingId, CancellationToken cancellationToken)
            {
                lock (owner.Started) owner.Started.Add(bindingId);
                return invoke(bindingId, cancellationToken);
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            private Func<string, CancellationToken, Task<string>> invoke => owner.Handler;
        }

        public Func<string, CancellationToken, Task<string>> Handler { get; } = invoke;
    }

    public static GateBroker Instant() => new((_, _) => Task.FromResult("tool-result"));

    public sealed class SignalingStore(IWorkflowRunStore inner) : IWorkflowRunStore
    {
        private readonly object gate = new();
        private readonly List<(Func<RunSnapshot, bool> Condition, TaskCompletionSource<RunSnapshot> Signal)> waiters = [];
        public RunSnapshot Create(WorkflowRevision revision, string input) => inner.Create(revision, input);
        public RunSnapshot? Get(Guid runId) => inner.Get(runId);
        public IReadOnlyList<RunSnapshot> List() => inner.List();
        public RunSnapshot Append(Guid runId, long expectedSequence, IReadOnlyList<ExecutionEvent> events)
        {
            var snapshot = inner.Append(runId, expectedSequence, events);
            lock (gate)
                foreach (var waiter in waiters.Where(waiter => waiter.Condition(snapshot)).ToArray())
                {
                    waiters.Remove(waiter);
                    waiter.Signal.TrySetResult(snapshot);
                }
            return snapshot;
        }
        public Task<RunSnapshot> WhenAsync(Guid runId, Func<RunSnapshot, bool> condition)
        {
            var signal = new TaskCompletionSource<RunSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (inner.Get(runId) is { } current && condition(current)) return Task.FromResult(current);
                waiters.Add((condition, signal));
            }
            return WaitOrDumpAsync(runId, signal.Task);
        }

        private async Task<RunSnapshot> WaitOrDumpAsync(Guid runId, Task<RunSnapshot> signal)
        {
            try { return await signal.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (TimeoutException)
            {
                throw new TimeoutException("The awaited journal condition was not reached. Journal:" + Environment.NewLine + (inner.Get(runId) is { } run ? Dump(run) : "<none>"));
            }
        }
    }

    public sealed class Host : IDisposable
    {
        public required SignalingStore Store { get; init; }
        public required RunHeader Header { get; init; }
        public required ControlledRun Control { get; init; }
        public required Task<string?> Completion { get; set; }
        public Guid RunId => Header.RunId;
        public void Dispose() => Control.Dispose();
    }

    public Host StartHost(WorkflowDefinition definition, INodeToolBroker? broker = null, TimeSpan? grace = null,
        WorkflowWaitOptions? waits = null, int? maximumConcurrentWaits = null, int? waitLimit = null)
    {
        var store = new SignalingStore(new FileRunJournal(Directory));
        var revision = WorkflowRevision.Create(definition, "test");
        var header = store.Create(revision, "hello").Header;
        var options = waits ?? new(TimeSpan.FromHours(1), TimeSpan.FromHours(2), 4);
        var control = waitLimit is { } limit
            ? new ControlledRun(store, header, Slot, Clock, options) { MaximumConcurrentWaits = maximumConcurrentWaits ?? WorkflowWaitLimits.MaximumConcurrentLatentWaits, ConcurrentWaitLimit = limit }
            : new ControlledRun(store, header, Slot, Clock, options) { MaximumConcurrentWaits = maximumConcurrentWaits ?? WorkflowWaitLimits.MaximumConcurrentLatentWaits };
        var host = new Host { Store = store, Header = header, Control = control, Completion = Task.FromResult<string?>(null) };
        disposables.Add(host);
        var runner = new WorkflowRunner(broker) { Clock = Clock, SequenceAbandonGrace = grace };
        host.Completion = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(control.Cancellation.Token);
            try
            {
                var result = await runner.ExecuteControlledWithParametersAndOutcomeAsync(header.RunId, revision, "hello", null, control.RecordAsync, control, linked.Token);
                return result.Output;
            }
            catch (OperationCanceledException) { return "cancelled"; }
            catch (Exception error) { return "faulted:" + error.GetType().Name + ":" + error.Message + (error.InnerException is { } inner ? " <- " + inner.GetType().Name + ":" + inner.Message : ""); }
        });
        return host;
    }

    public sealed record ControlPair(SignalingStore Store, RunHeader Header, ControlledRun Control, WorkflowRevision Revision);

    /// <summary>A control for a definition with no runner attached (the gate is driven directly).</summary>
    public ControlPair NewControl(WorkflowDefinition definition, int? maximumConcurrentWaits = null, int? waitLimit = null, WorkflowWaitOptions? waits = null)
    {
        var store = new SignalingStore(new FileRunJournal(Directory));
        var revision = WorkflowRevision.Create(definition, "test");
        var header = store.Create(revision, "hello").Header;
        var options = waits ?? new(TimeSpan.FromHours(1), TimeSpan.FromHours(2), 4);
        var control = waitLimit is { } limit
            ? new ControlledRun(store, header, Slot, Clock, options) { MaximumConcurrentWaits = maximumConcurrentWaits ?? WorkflowWaitLimits.MaximumConcurrentLatentWaits, ConcurrentWaitLimit = limit }
            : new ControlledRun(store, header, Slot, Clock, options) { MaximumConcurrentWaits = maximumConcurrentWaits ?? WorkflowWaitLimits.MaximumConcurrentLatentWaits };
        disposables.Add(control);
        return new(store, header, control, revision);
    }

    public static int Count(RunSnapshot run, string kind) => run.Events.Count(evt => evt.Kind == kind);
    public static JsonElement Payload(ExecutionEvent evt) => JsonDocument.Parse(evt.Data!).RootElement;
    public static string Dump(RunSnapshot run) => string.Join(Environment.NewLine, run.Events.Select(evt =>
        $"{evt.Sequence,3} {evt.Kind,-28} node={evt.NodeId} scope={evt.ScopeId} data={(evt.Data is { Length: > 140 } d ? d[..140] : evt.Data)}"));
    public static int Index(RunSnapshot run, string kind, string? nodeId = null) =>
        run.Events.ToList().FindIndex(evt => evt.Kind == kind && (nodeId is null || evt.NodeId == nodeId));

    public static void AssertSettledExactlyOnce(RunSnapshot run)
    {
        var requested = run.Events.Where(evt => evt.Kind == ExecutionEventKinds.WaitRequested).Select(evt => Payload(evt).GetProperty("waitId").GetGuid()).ToArray();
        var settled = run.Events.Where(evt => evt.Kind is ExecutionEventKinds.WaitElapsed or ExecutionEventKinds.WaitCancelled or ExecutionEventKinds.WaitInterrupted)
            .Select(evt => Payload(evt).GetProperty("waitId").GetGuid()).ToArray();
        Assert.Equal(requested.Order(), settled.Order());
    }

    public static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The awaited condition was not reached.");
            await Task.Yield();
            await Task.Delay(5);
        }
    }

    public Task WaitRequested(Host host, int count = 1) => host.Store.WhenAsync(host.RunId, run => Count(run, ExecutionEventKinds.WaitRequested) >= count);
    public Task Terminal(Host host) => host.Store.WhenAsync(host.RunId, run => run.IsTerminal);
}
