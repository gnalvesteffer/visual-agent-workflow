#pragma warning disable CS0618 // Test-only runner seams (Decision 0081 increment 2b): this file is their only legitimate user.
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0081, latent Wait increment 2 (pure refactor). The segmented run loop is a separate method that no run
/// selects without a latent Wait; these tests pin that, and pin that when the test seam forces it the observable
/// outcome (events, output, exception, terminal status) equals the default loop for a corpus of existing scenarios.
/// </summary>
public sealed class SegmentedRunLoopParityTests
{
    private static readonly DateTimeOffset Start = new(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);

    /// <summary>What a run showed the outside world. <see cref="Entries"/> is the seam counter and is not part of parity.</summary>
    private sealed record Observed(string Terminal, string[] Events, int Entries);

    private sealed record Scenario(string Name, bool Ordered, Func<bool, Task<Observed>> Run, bool ReachesRunLoop = true)
    {
        public override string ToString() => Name;
    }

    private static WorkflowRunner Make(bool segmented, INodeToolBroker? tools = null, IAgentNodeExecutor? agents = null,
        TimeSpan? grace = null, TimeProvider? clock = null) =>
        new(tools, agents) { ForceSegmentedRunLoop = segmented, SequenceAbandonGrace = grace, Clock = clock };

    private static readonly Regex Guid = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled);

    /// <summary>Replaces run-specific ids: by first appearance for ordered runs, by a constant where order is itself concurrent.</summary>
    private static string Normalize(string? text, Dictionary<string, int> ids, bool ordered) =>
        text is null ? "~" : Guid.Replace(text, match =>
            ordered ? "G" + (ids.TryGetValue(match.Value, out var id) ? id : ids[match.Value] = ids.Count) : "G");

    private static string Describe(ExecutionEvent evt, Dictionary<string, int> ids, bool ordered) =>
        string.Join("|", evt.Sequence, evt.Kind, evt.NodeId ?? "~", evt.ConnectionId ?? "~", evt.ScopeId ?? "~",
            evt.InvocationId is { } invocation ? Normalize(invocation.ToString(), ids, ordered) : "~",
            Normalize(evt.Data, ids, ordered));

    private static Observed Observe(IEnumerable<ExecutionEvent> events, string terminal, bool ordered, WorkflowRunner runner)
    {
        var ids = new Dictionary<string, int>();
        var described = events.Select(evt => Describe(evt, ids, ordered)).ToList();
        if (!ordered) described = [.. described.Select(line => line[(line.IndexOf('|') + 1)..]).Order(StringComparer.Ordinal)];
        return new(Normalize(terminal, ids, ordered), [.. described], runner.SegmentedRunLoopEntries);
    }

    private static async Task<Observed> CaptureAsync(WorkflowRunner runner, bool ordered,
        Func<Func<ExecutionEvent, ValueTask>, Task<WorkflowExecutionResult>> run)
    {
        var events = new ConcurrentQueue<ExecutionEvent>();
        string terminal;
        try
        {
            terminal = "result:" + await run(evt => { events.Enqueue(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (Exception error)
        {
            terminal = $"throw:{error.GetType().Name}:{error.Message}";
        }
        return Observe(events, terminal, ordered, runner);
    }

    private static WorkflowDefinition Approval()
    {
        var baseline = DirectMcpExecutionTests.PinDefinition();
        return baseline with
        {
            SchemaVersion = WorkflowSchemaVersions.UnifiedWorkflowGraph,
            Nodes = baseline.Nodes.Add("approval", new(NodeTypes.Approval, "1.0.0") { Approval = new("Approve read") }),
            Connections = baseline.Connections.Add("approval-input", new(new("input", "out"), new("approval", "in"), "data")),
            ExecutionConnections = baseline.ExecutionConnections!
                .SetItem("activate-tool", new(new("input", "then"), new("approval", "execute"), "execution"))
                .Add("approved-tool", new(new("approval", "then"), new("tool", "execute"), "execution"))
        };
    }

    private sealed class RecordingGate : IWorkflowExecutionGate
    {
        public ConcurrentQueue<string?> Boundaries { get; } = new();
        public ValueTask WaitForBoundaryAsync(string? nextNodeId, CancellationToken cancellationToken)
        {
            Boundaries.Enqueue(nextNodeId);
            return ValueTask.CompletedTask;
        }
    }

    private static readonly Scenario[] Corpus =
    [
        new("linear", true, async segmented =>
        {
            var runner = Make(segmented);
            return await CaptureAsync(runner, true, record => runner.ExecuteWithOutcomeAsync(Guid_(), WorkflowRunnerTests.Revision(), "Hello", null, record));
        }),
        new("linear-pre-cancelled", true, async segmented =>
        {
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            var runner = Make(segmented);
            return await CaptureAsync(runner, true, record => runner.ExecuteWithOutcomeAsync(Guid_(), WorkflowRunnerTests.Revision(), "Hello", null, record, cancel.Token));
        }, ReachesRunLoop: false),
        new("linear-with-gate-boundaries", true, async segmented =>
        {
            var runner = Make(segmented);
            var gate = new RecordingGate();
            var observed = await CaptureAsync(runner, true, record => runner.ExecuteControlledWithParametersAndOutcomeAsync(
                Guid_(), WorkflowRunnerTests.Revision(), "abc", null, record, gate));
            return observed with { Events = [.. observed.Events, .. gate.Boundaries.Select(node => "boundary:" + (node ?? "<end>"))] };
        }),
        new("for-each", true, async segmented =>
        {
            var runner = Make(segmented, agents: new ForEachExecutionTests.RecordingAgent());
            return await CaptureAsync(runner, true, record => runner.ExecuteWithOutcomeAsync(Guid_(), WorkflowRevision.Create(
                ForEachExecutionTests.Workflow(WorkflowDataTypes.String, "[\"a\",\"b\",\"c\"]"), "for-each"), "start", null, record));
        }),
        new("for-each-break", true, async segmented =>
        {
            var runner = Make(segmented, agents: new ForEachExecutionTests.RecordingAgent());
            return await CaptureAsync(runner, true, record => runner.ExecuteWithOutcomeAsync(Guid_(), WorkflowRevision.Create(
                ForEachExecutionTests.BreakWorkflow(), "for-each-break"), "start", null, record));
        }),
        new("for-each-agent-failure", true, async segmented =>
        {
            var runner = Make(segmented, agents: new ForEachExecutionTests.RecordingAgent(input => input.StartsWith('b') ? "boom" : null));
            return await CaptureAsync(runner, true, record => runner.ExecuteWithOutcomeAsync(Guid_(), WorkflowRevision.Create(
                ForEachExecutionTests.Workflow(WorkflowDataTypes.String, "[\"a\",\"b\",\"c\"]"), "for-each-failure"), "start", null, record));
        }),
        new("fork-join-nested", false, async segmented =>
        {
            var runner = Make(segmented, agents: new WorkflowRunnerTests.EchoNestedAgentExecutor());
            return await CaptureAsync(runner, false, record => runner.ExecuteWithOutcomeAsync(Guid_(), WorkflowRevision.Create(
                WorkflowRunnerTests.NestedForkDefinition(), "fork"), "research input", null, record));
        }),
        new("fork-join-branch-failure", false, async segmented =>
        {
            var runner = Make(segmented, agents: new WorkflowRunnerTests.NestedForkFailureAgentExecutor());
            return await CaptureAsync(runner, false, record => runner.ExecuteWithOutcomeAsync(Guid_(), WorkflowRevision.Create(
                WorkflowRunnerTests.NestedForkDefinition(), "fork-failure"), "research input", null, record));
        }),
        new("fork-join-cancelled-mid-run", false, async segmented =>
        {
            var agents = new WorkflowRunnerTests.NestedForkCancellationAgentExecutor();
            var runner = Make(segmented, agents: agents);
            using var cancel = new CancellationTokenSource();
            return await CaptureAsync(runner, false, async record =>
            {
                var run = runner.ExecuteWithOutcomeAsync(Guid_(), WorkflowRevision.Create(
                    WorkflowRunnerTests.NestedForkDefinition(), "fork-cancel"), "research input", null, record, cancel.Token);
                await agents.DeepBranchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                cancel.Cancel();
                return await run;
            });
        }),
        new("direct-mcp", true, async segmented =>
        {
            var runner = Make(segmented, new DirectMcpExecutionTests.RecordingBroker());
            return await CaptureAsync(runner, true, record => runner.ExecuteWithOutcomeAsync(Guid_(),
                WorkflowRevision.Create(DirectMcpExecutionTests.Definition(), "mcp"), "{\"text\":\"hello\"}", null, record));
        }),
        new("direct-mcp-invalid-input", true, async segmented =>
        {
            var runner = Make(segmented, new DirectMcpExecutionTests.RecordingBroker());
            return await CaptureAsync(runner, true, record => runner.ExecuteWithOutcomeAsync(Guid_(),
                WorkflowRevision.Create(DirectMcpExecutionTests.Definition(), "mcp"), "hello", null, record));
        }),
        new("approval", true, async segmented =>
        {
            var runner = Make(segmented, new DirectMcpExecutionTests.RecordingBroker());
            return await CaptureAsync(runner, true, record => runner.ExecuteControlledWithParametersAndOutcomeAsync(Guid_(),
                WorkflowRevision.Create(Approval(), "approval"), "caller data", null, record, new DirectMcpExecutionTests.CapturingApprovalGate()));
        }),
        new("sequence-outputs", true, async segmented =>
        {
            var runner = Make(segmented);
            return await CaptureAsync(runner, true, record => runner.ExecuteWithOutcomeAsync(Guid_(),
                WorkflowRevision.Create(SequenceProductionRunnerTests.PersistedSequenceDefinition(), "sequence"), "hello", null, record));
        }),
        new("sequence-host-cancel-without-grace", false, async segmented => await SequenceCancelAsync(segmented, grace: null, honor: true)),
        new("sequence-host-cancel-abandoned-after-grace", false, async segmented =>
            await SequenceCancelAsync(segmented, grace: TimeSpan.FromMilliseconds(200), honor: false)),
        new("linear-wait", true, LinearWaitAsync)
    ];

    private static Guid Guid_() => System.Guid.NewGuid();

    private static async Task<Observed> SequenceCancelAsync(bool segmented, TimeSpan? grace, bool honor)
    {
        var broker = new SequencePassAbandonAndPauseTests.HeldBroker(honor);
        var runner = Make(segmented, broker, grace: grace);
        using var cancel = new CancellationTokenSource();
        WorkflowDispatchAdmissionOwner? admission = null;
        var observed = await CaptureAsync(runner, false, async record =>
        {
            var run = runner.ExecuteWithProductionDispatchAdmissionProofAsync(Guid_(),
                WorkflowRevision.Create(SequencePassAbandonAndPauseTests.TwoOutputGraph(), "sequence-cancel"), "hello", _ => { },
                record, cancel.Token, ownerProbe: owner => admission = owner,
                sequencePassScopeId: SequencePassAbandonAndPauseTests.PassScope);
            await broker.StartedFor("demo.first").Task.WaitAsync(TimeSpan.FromSeconds(10));
            await broker.StartedFor("demo.second").Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancel.Cancel();
            return await run;
        });
        // The tickets left outstanding are part of the abandon contract, so they are part of the parity.
        broker.ReleaseFor("demo.first").TrySetResult("late");
        broker.ReleaseFor("demo.second").TrySetResult("late");
        return observed with { Events = [.. observed.Events, $"outstanding:{admission!.Outstanding().Count}"] };
    }

    private static async Task<Observed> LinearWaitAsync(bool segmented)
    {
        var directory = Path.Combine(Path.GetTempPath(), "vaw-segparity-" + System.Guid.NewGuid());
        try
        {
            var clock = new ManualTimeProvider(Start);
            var store = new FileRunJournal(directory);
            var revision = WorkflowRevision.Create(WaitExecutionTests.WaitWorkflow(60_000), "wait");
            var header = store.Create(revision, "abc").Header;
            using var slot = new SemaphoreSlim(1, 1);
            using var control = new ControlledRun(store, header, slot, clock, new(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 4));
            var runner = Make(segmented, clock: clock);
            var run = runner.ExecuteControlledWithParametersAndOutcomeAsync(header.RunId, revision, "abc", null,
                control.RecordAsync, control, control.Cancellation.Token);
            while (clock.ActiveTimerCount == 0) await Task.Delay(1).WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromMinutes(1));
            var result = await run.WaitAsync(TimeSpan.FromSeconds(20));
            return Observe(store.Get(header.RunId)!.Events, "result:" + result, true, runner);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    public static TheoryData<string> Names() => [.. Corpus.Select(scenario => scenario.Name)];

    private static Scenario Find(string name) => Corpus.Single(scenario => scenario.Name == name);

    [Fact]
    public void The_corpus_covers_the_required_scenario_families()
    {
        foreach (var family in new[] { "linear", "break", "failure", "cancel", "abandon", "sequence", "approval", "wait", "for-each", "fork", "mcp" })
            Assert.Contains(Corpus, scenario => scenario.Name.Contains(family, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task The_segmented_loop_is_observably_identical_to_the_default_loop(string name)
    {
        var scenario = Find(name);

        var baseline = await scenario.Run(false);
        var segmented = await scenario.Run(true);

        Assert.Equal(baseline.Terminal, segmented.Terminal);
        Assert.Equal(baseline.Events, segmented.Events);
        Assert.NotEmpty(baseline.Events);
        // The forced run really used the segmented loop; the default run never did.
        Assert.Equal(0, baseline.Entries);
        // (A run cancelled before the stream starts never reaches the loop on either path.)
        if (scenario.ReachesRunLoop) Assert.True(segmented.Entries >= 1, $"{name} never entered the segmented loop.");
        else Assert.Equal(0, segmented.Entries);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task The_segmented_loop_is_never_entered_without_a_latent_wait(string name)
    {
        var observed = await Find(name).Run(false);

        Assert.Equal(0, observed.Entries);
    }

    [Fact]
    public void No_definition_can_author_a_latent_wait_yet_so_the_predicate_is_false()
    {
        Assert.False(WorkflowRunner.HasLatentWait(WaitExecutionTests.WaitWorkflow(1_000)));
        Assert.False(WorkflowRunner.HasLatentWait(WorkflowRunnerTests.Revision().Definition));
        Assert.False(WorkflowRunner.HasLatentWait(SequenceProductionRunnerTests.PersistedSequenceDefinition()));
    }

    private static string RunnerSource()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && root.GetFiles("*.slnx").Length == 0) root = root.Parent;
        return Normalize(File.ReadAllText(Path.Combine(root?.FullName ?? throw new InvalidOperationException("Repository root not found."),
            "src", "VisualAgentWorkflow.AgentFramework", "WorkflowRunner.cs")));
    }

    /// <summary>Line-ending, comment and whitespace insensitive, so a reformat or a comment edit cannot break a structural check.</summary>
    private static string Normalize(string source) =>
        Regex.Replace(Regex.Replace(source.Replace("\r\n", "\n"), @"//[^\n]*", ""), @"\s+", " ");

    /// <summary>
    /// The post-loop invariants (Break drain failure, cancellation, abandon-by-grace, output selection, quiescence, boundary,
    /// ledger) guard states no healthy scenario reaches, so no parity scenario can observe one skipped on only one path. This
    /// pins the structure instead: they exist once, after the loop, and the path choice is made in exactly one place. This is only
    /// a SECONDARY guard; the behavioural tests (<see cref="SegmentLoopBehaviourTests"/>, and the Break drain theory in
    /// <see cref="ForEachBreakDrainTests"/>) carry the invariants.
    /// </summary>
    [Fact]
    public void The_post_loop_invariants_stay_one_shared_copy_that_the_segment_loop_neither_repeats_nor_forks_on()
    {
        var source = RunnerSource();
        var start = source.IndexOf("private async Task<(GraphMessage? Output, GraphMessage? ActivationBreakOutput)> ConsumeSegmentsAsync", StringComparison.Ordinal);
        Assert.True(start > 0, "The segment loop moved; update this secondary guard.");
        var end = source.IndexOf("private static async Task CancelStreamingRunAsync", StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var segmentLoop = source[start..end];

        foreach (var invariant in new[] { "EnsureQuiescent", "ThrowIfActive", "BreakDrainFailure", "abandonedByGrace", "WaitForBoundaryAsync",
            "produced no output", "activationBreakOutput ??", "Emit(" })
        {
            Assert.DoesNotContain(invariant, segmentLoop, StringComparison.Ordinal);
        }
        foreach (var once in new[] { "dispatchAdmissionOwner?.EnsureQuiescent();", "activationFrameOwner.BreakDrainFailure is { } breakDrainFailure) throw breakDrainFailure;",
            "if (Volatile.Read(ref abandonedByGrace) != 0) throw new OperationCanceledException(observationCts.Token); output = activationBreakOutput ?? output;",
            "throw new InvalidOperationException(\"The workflow produced no output.\");" })
            Assert.Equal(1, Occurrences(source, once));
        // The path is chosen in one place, from the predicate or the seam, and nothing else branches on the seam.
        Assert.Equal(2, Occurrences(source, "ForceSegmentedRunLoop"));
        Assert.Equal(1, Occurrences(source, "ConsumeSegmentsAsync(run,"));
    }

    private static int Occurrences(string text, string needle)
    {
        var count = 0;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal)) count++;
        return count;
    }
}
