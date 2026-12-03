using System.Collections.Concurrent;
using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, "Slice (b) enablement review", increment 5: on the internal barrier seam, a pass-scoped admission
/// ticket, message or restored evidence whose scope is not a live pass of the For Each that the run's plan says owns
/// the Sequence is refused fail-closed with <see cref="BodyLocalSequencePassEvidence.ForgedScopeCode"/>.
/// Forged messages are delivered inside a real run through the barrier delivery probe.
/// </summary>
public sealed class ForEachBodyLocalSequenceForgedScopeTests
{
    private const string Code = BodyLocalSequencePassEvidence.ForgedScopeCode;
    private static readonly ImmutableSortedDictionary<string, string> NoParameters =
        ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);

    private sealed record SeamRun(WorkflowExecutionResult? Result, Exception? Failure, ExecutionEvent[] Events);

    private static async Task<SeamRun> RunAsync(Func<string, WorkflowRunner.GraphMessage, WorkflowRunner.GraphMessage> probe,
        Action<WorkflowDispatchAdmissionOwner>? ownerProbe = null)
    {
        var events = new ConcurrentQueue<ExecutionEvent>();
        var runner = new WorkflowRunner { BodyLocalSequenceBarrierDeliveryProbe = probe };
        WorkflowExecutionResult? result = null;
        Exception? failure = null;
        try
        {
            result = await runner.ExecuteBodyLocalSequenceBarrierProofAsync(Guid.NewGuid(),
                WorkflowRevision.CreateProofOnly(ForEachBodyLocalSequenceRunnerTests.ThreeItemBarrierWorkflow(), "forged-scope"),
                "input", evt => { events.Enqueue(evt); return ValueTask.CompletedTask; }, ownerProbe: ownerProbe)
                .WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Exception exception) when (exception is not TimeoutException)
        {
            failure = exception;
        }
        return new(result, failure, events.OrderBy(evt => evt.Sequence).ToArray());
    }

    private static bool Names(Exception? exception, string code)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains(code, StringComparison.Ordinal)) return true;
            if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(inner => Names(inner, code))) return true;
        }
        return false;
    }

    private static string[] SequenceStartScopes(SeamRun run) => run.Events
        .Where(evt => evt.Kind == ExecutionEventKinds.SequenceStarted).Select(evt => evt.ScopeId ?? "<root>").ToArray();

    /// <summary>Replaces the frame of the first delivery to <paramref name="receiver"/> in <paramref name="scope"/>.</summary>
    private static Func<string, WorkflowRunner.GraphMessage, WorkflowRunner.GraphMessage> ForgeOnce(string receiver, string scope,
        Func<WorkflowRunner.StructuredActivationFrame, WorkflowRunner.StructuredActivationFrame?, WorkflowRunner.StructuredActivationFrame?> forge)
    {
        WorkflowRunner.StructuredActivationFrame? firstPass = null;
        var forged = 0;
        return (id, message) =>
        {
            if (id != receiver || message.ActivationFrame is not { } frame) return message;
            if (frame.ScopeId == "each/1") firstPass ??= frame;
            if (frame.ScopeId != scope || Interlocked.Exchange(ref forged, 1) != 0) return message;
            return message with { ActivationFrame = forge(frame, firstPass) };
        };
    }

    private static void AssertRefusedWithoutDispatch(SeamRun run, string forgedScope)
    {
        Assert.Null(run.Result);
        Assert.True(Names(run.Failure, Code), run.Failure?.ToString());
        Assert.Equal(ExecutionEventKinds.Failed, run.Events[^1].Kind);
        // Pass 1 ran; the forged delivery never started a Sequence, so pass 2 and the forged scope have none.
        Assert.Equal(["each/1"], SequenceStartScopes(run));
        Assert.DoesNotContain(run.Events, evt => evt.ScopeId == forgedScope);
        Assert.DoesNotContain(run.Events, evt => evt.Kind == ExecutionEventKinds.LoopIterationCompleted && evt.ScopeId == "each/2");
    }

    [Fact]
    public async Task A_pass_index_the_for_each_never_created_is_refused_before_its_sequence_dispatches()
    {
        var run = await RunAsync(ForgeOnce("sequence", "each/2", (frame, _) => frame with { Index = 7 }));

        AssertRefusedWithoutDispatch(run, "each/7");
    }

    [Fact]
    public async Task An_already_settled_pass_frame_is_refused_when_it_reaches_the_sequence_again()
    {
        var run = await RunAsync(ForgeOnce("sequence", "each/2", (_, settled) => settled));

        Assert.Null(run.Result);
        Assert.True(Names(run.Failure, Code), run.Failure?.ToString());
        // The settled pass ran its one Sequence; the replayed frame did not start a second one.
        Assert.Equal(["each/1"], SequenceStartScopes(run));
        Assert.Single(run.Events, evt => evt.Kind == ExecutionEventKinds.LoopIterationCompleted && evt.ScopeId == "each/1");
    }

    [Fact]
    public async Task A_pass_scope_with_forged_ancestor_segments_is_refused()
    {
        var run = await RunAsync(ForgeOnce("sequence", "each/2", (frame, _) => frame with
        {
            Parent = new WorkflowRunner.StructuredActivationFrame(Guid.NewGuid(), null, "outer", 1, "x", NoParameters)
        }));

        AssertRefusedWithoutDispatch(run, "outer/1/each/2");
    }

    /// <summary>
    /// Characterization of the refusal: before increment 5 the source already refused a frameless message and another
    /// iterator's frame (no dispatch, run failed). The named diagnostic is the only new part asserted here.
    /// </summary>
    [Theory]
    [InlineData("root")]
    [InlineData("other-iterator")]
    public async Task A_root_message_or_another_iterators_frame_reaching_the_sequence_is_refused_with_the_named_code(string forgery)
    {
        var run = await RunAsync(ForgeOnce("sequence", "each/2", (frame, _) => forgery == "root"
            ? null
            : new WorkflowRunner.StructuredActivationFrame(Guid.NewGuid(), null, "other", 2, frame.Item, frame.Parameters)));

        AssertRefusedWithoutDispatch(run, "other/2");
    }

    [Theory]
    [InlineData("new-identity")]
    [InlineData("settled-pass")]
    public async Task A_route_return_carrying_a_frame_that_is_not_its_live_pass_is_refused_by_the_collector(string forgery)
    {
        var run = await RunAsync(ForgeOnce(SequenceDispatchEdgeTable.CollectorId, "each/2", (frame, settled) =>
            forgery == "new-identity" ? frame with { Id = Guid.NewGuid() } : settled));

        Assert.Null(run.Result);
        Assert.True(Names(run.Failure, Code), run.Failure?.ToString());
        // The forged return completed no output and sent no joined return: pass 2 never completes.
        Assert.DoesNotContain(run.Events, evt => evt.Kind == ExecutionEventKinds.LoopIterationCompleted && evt.ScopeId == "each/2");
        Assert.DoesNotContain(run.Events, evt => evt.Kind == ExecutionEventKinds.SequenceCompleted && evt.ScopeId == "each/2");
        Assert.DoesNotContain(run.Events, evt => evt.Kind == ExecutionEventKinds.LoopIterationStarted && evt.ScopeId == "each/3");
        // Production path review, step 1b: the refusal is recorded on the Sequence node in the root scope, as the source
        // records its refusals, never under the collector's pseudo-node id or in the unproven pass's scope.
        Assert.DoesNotContain(run.Events, evt => evt.NodeId == SequenceDispatchEdgeTable.CollectorId);
        Assert.Single(run.Events, evt => evt.Kind == ExecutionEventKinds.NodeFailed && evt.NodeId == "sequence" &&
            evt.ScopeId is null && evt.Data == "Sequence route return refused.");
    }

    [Fact]
    public async Task Admission_tickets_for_barrier_nodes_are_refused_unless_their_scope_is_the_live_pass_of_the_owning_for_each()
    {
        WorkflowDispatchAdmissionOwner? owner = null;
        var outcomes = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        (string Target, string? Scope)[] forged =
        [
            ("sequence", null),                                   // root scope reaching a body-local Sequence
            ("sequence", "each/1"),                               // a pass that already settled
            ("sequence", "each/3"),                               // a pass not yet created
            ("step-a", "each/9"),                                 // a pass the For Each never creates
            ("step-a", "other/2"),                                // another iterator's scope
            ("sequence", "each/2/x"),                             // extra segment
            ("step-b", "each/02"),                                // non-canonical index
            (SequenceDispatchEdgeTable.CollectorId, "outer/1/each/2"), // forged ancestor
            ("body", "each/2/")                                   // trailing separator
        ];
        var probed = 0;
        var run = await RunAsync((id, message) =>
        {
            if (id != "sequence" || message.ActivationFrame?.ScopeId != "each/2" || Interlocked.Exchange(ref probed, 1) != 0)
                return message;
            foreach (var (target, scope) in forged)
            {
                try
                {
                    owner!.Revoke(owner.Admit(target, scope));
                    outcomes[$"{target}@{scope ?? "<root>"}"] = "admitted";
                }
                catch (Exception exception)
                {
                    outcomes[$"{target}@{scope ?? "<root>"}"] = exception.Message.Contains(Code, StringComparison.Ordinal)
                        ? "refused" : exception.Message;
                }
            }
            // Controls: the live pass and a node outside the barrier region are admitted as before.
            owner!.Revoke(owner.Admit("step-a", "each/2"));
            owner.Revoke(owner.Admit("output"));
            return message;
        }, ownerProbe: admission => owner = admission);

        Assert.Null(run.Failure);
        Assert.False(run.Result!.Failed);
        Assert.Equal(forged.Length, outcomes.Count);
        Assert.All(outcomes, outcome => Assert.True(outcome.Value == "refused", $"{outcome.Key}: {outcome.Value}"));
        Assert.Empty(owner!.Outstanding());
    }

    private static async Task<ExecutionEvent[]> RecordedEvidenceAsync()
    {
        var run = await RunAsync((_, message) => message);
        Assert.False(run.Result!.Failed);
        return run.Events;
    }

    private static StructuredActivationGraphPlan Plan(WorkflowDefinition definition)
    {
        Assert.True(StructuredActivationGraphPlan.TryCreateForBodyLocalSequenceBarrier(definition, out var plan, out var issues),
            string.Join(" ", issues.Select(issue => issue.Message)));
        return plan!;
    }

    [Fact]
    public async Task Recorded_pass_scoped_evidence_reads_against_the_plan_that_produced_it()
    {
        var definition = ForEachBodyLocalSequenceRunnerTests.ThreeItemBarrierWorkflow();

        Assert.True(BodyLocalSequencePassEvidence.TryReconstructPlannedPlayback(definition, Plan(definition),
            await RecordedEvidenceAsync(), out var snapshots, out var refusal), refusal);
        Assert.Equal(["each/1", "each/2", "each/3"], snapshots.Select(snapshot => snapshot.ScopeId ?? "").ToArray());
        Assert.Null(refusal);
    }

    [Theory]
    [InlineData("other/2")]          // another iterator
    [InlineData("items/2")]          // a node that is not an iterator
    [InlineData("each/0")]           // a pass index the For Each never creates
    [InlineData("each/65")]          // beyond the bounded array
    [InlineData("each/02")]          // non-canonical index
    [InlineData("each/+2")]
    [InlineData("each/2/x")]         // extra segment
    [InlineData("each/2/each/2")]
    [InlineData("outer/1/each/2")]   // forged ancestor
    [InlineData("each//2")]
    public async Task Restored_evidence_naming_a_scope_the_plan_cannot_produce_is_refused(string forgedScope)
    {
        var definition = ForEachBodyLocalSequenceRunnerTests.ThreeItemBarrierWorkflow();
        var forged = (await RecordedEvidenceAsync()).Select(evt =>
            evt.ScopeId == "each/2" && SequenceEvidence.IsLifecycleEvent(evt.Kind) ? evt with { ScopeId = forgedScope } : evt).ToArray();

        // Characterization: the generic scoped reader treats the scope as opaque text and accepts the forgery.
        Assert.True(SequenceEvidence.TryReconstructScopedPlayback(forged, out _));
        Assert.False(BodyLocalSequencePassEvidence.TryReconstructPlannedPlayback(definition, Plan(definition), forged,
            out var snapshots, out var refusal));
        Assert.Empty(snapshots);
        Assert.StartsWith(Code, refusal);
    }

    [Fact]
    public async Task Restored_root_scoped_evidence_is_refused_by_the_planned_reader()
    {
        var definition = ForEachBodyLocalSequenceRunnerTests.ThreeItemBarrierWorkflow();
        var forged = (await RecordedEvidenceAsync()).Select(evt =>
            evt.ScopeId == "each/2" && SequenceEvidence.IsLifecycleEvent(evt.Kind) ? evt with { ScopeId = null } : evt).ToArray();

        // Characterization: the generic scoped reader already refuses an unscoped lifecycle event.
        Assert.False(SequenceEvidence.TryReconstructScopedPlayback(forged, out _));
        Assert.False(BodyLocalSequencePassEvidence.TryReconstructPlannedPlayback(definition, Plan(definition), forged,
            out _, out var refusal));
        Assert.NotNull(refusal);
    }
}
