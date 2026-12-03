using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, "Slice (b) production path review", steps 1a and 1b, on the internal body-local Sequence barrier seam:
/// the For Each records the barrier's joined return as its own activation keyed by the Sequence and the pass (not a
/// synthetic activation of the region's first return connection), and route settlements are recorded only on the
/// Sequence node, in the pass scope, as <c>sequence.output.*</c> (not on the <c>sequence-collector</c> pseudo-node).
/// </summary>
public sealed class ForEachBodyLocalSequenceEvidenceShapeTests
{
    private static readonly string[] PassScopes = ["each/1", "each/2", "each/3"];

    /// <summary>The three-item barrier graph, optionally with a third route (Sequence → Uppercase → feedback).</summary>
    private static WorkflowDefinition BarrierWorkflow(int outputs)
    {
        var definition = ForEachBodyLocalSequenceRunnerTests.ThreeItemBarrierWorkflow();
        if (outputs == 2) return definition;
        Assert.Equal(3, outputs);
        return definition with
        {
            Nodes = definition.Nodes
                .SetItem("sequence", new(NodeTypes.Sequence, "1.0.0")
                {
                    Sequence = new([new("first", "First"), new("second", "Second"), new("third", "Third")])
                })
                .Add("step-c", new(NodeTypes.SequenceUppercase, "1.0.0")),
            Connections = definition.Connections.Add("item-c", new(new("each", "item"), new("step-c", "in"), "data")),
            ExecutionConnections = definition.ExecutionConnections!
                .Add("third-c", new(new("sequence", "then.third"), new("step-c", "execute"), "execution"))
                .Add("return-c", new(new("step-c", "then"), new("each", "feedback"), "execution"))
        };
    }

    private static async Task<ExecutionEvent[]> RunAsync(WorkflowDefinition definition)
    {
        var events = new ConcurrentQueue<ExecutionEvent>();
        var result = await new WorkflowRunner().ExecuteBodyLocalSequenceBarrierProofAsync(Guid.NewGuid(),
            WorkflowRevision.CreateProofOnly(definition, "for-each-sequence-barrier-evidence-shape"), "input",
            evt => { events.Enqueue(evt); return ValueTask.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(30));
        var ordered = events.OrderBy(evt => evt.Sequence).ToArray();
        Assert.False(result.Failed, string.Join(" | ", ordered.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.ScopeId}:{evt.Data}")));
        Assert.Equal("fe", result.Output);
        return ordered;
    }

    private sealed record JoinedReturn(string SequenceBarrier, Guid SequenceInvocationId, string[] ReturnConnectionIds);

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task The_joined_return_is_one_activation_per_pass_keyed_by_the_sequence_and_credits_no_return_connection(int outputs)
    {
        var definition = BarrierWorkflow(outputs);
        var returnConnections = definition.ExecutionConnections!
            .Where(edge => edge.Value.Target is { NodeId: "each", PortId: "feedback" })
            .Select(edge => edge.Key).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(outputs, returnConnections.Length);

        var events = await RunAsync(definition);

        // No return connection is credited with an activation: the routes' returns reach the collector, not the For Each.
        Assert.DoesNotContain(events, evt => evt.Kind == ExecutionEventKinds.ExecutionActivated &&
            returnConnections.Any(id => evt.ConnectionId == $"execution:{id}"));

        var sequenceInvocationByScope = events.Where(evt => evt.Kind == ExecutionEventKinds.SequenceStarted)
            .ToDictionary(evt => evt.ScopeId!, evt => evt.InvocationId!.Value);
        Assert.Equal(PassScopes, sequenceInvocationByScope.Keys.Order(StringComparer.Ordinal));
        foreach (var scope in PassScopes)
        {
            var joined = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.ExecutionActivated &&
                evt.NodeId == "each" && evt.ScopeId == scope && evt.ConnectionId is null);
            var evidence = JsonSerializer.Deserialize<JoinedReturn>(joined.Data!, JsonSerializerOptions.Web)!;
            Assert.Equal("sequence", evidence.SequenceBarrier);
            Assert.Equal(sequenceInvocationByScope[scope], evidence.SequenceInvocationId);
            Assert.Equal(returnConnections, evidence.ReturnConnectionIds.Order(StringComparer.Ordinal));
            // The joined return follows the pass invocation's terminal event and precedes the pass's completion.
            var completed = Array.FindIndex(events, evt => evt.Kind == ExecutionEventKinds.SequenceCompleted && evt.ScopeId == scope);
            var activated = Array.IndexOf(events, joined);
            var iteration = Array.FindIndex(events, evt => evt.Kind == ExecutionEventKinds.LoopIterationCompleted && evt.ScopeId == scope);
            Assert.True(completed >= 0 && completed < activated && activated < iteration,
                $"pass {scope}: sequence.completed {completed}, joined {activated}, iteration completed {iteration}");
        }
        // Every For Each activation in a pass is that pass's joined return.
        Assert.Equal(PassScopes.Length, events.Count(evt => evt.Kind == ExecutionEventKinds.ExecutionActivated &&
            evt.NodeId == "each" && evt.ScopeId is not null));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Route_settlements_are_recorded_on_the_sequence_node_in_the_pass_scope_and_never_on_the_collector(int outputs)
    {
        var definition = BarrierWorkflow(outputs);
        var dispatchConnections = definition.ExecutionConnections!
            .Where(edge => edge.Value.Source.NodeId == "sequence")
            .ToDictionary(edge => edge.Value.Source.PortId["then.".Length..], edge => edge.Key, StringComparer.Ordinal);

        var events = await RunAsync(definition);

        // Every recorded event names a definition node (or the root lifecycle) and an iterator-pass or root scope, so
        // Studio attribution reads it on a real node; nothing names the collector or a "<pass>/sequence/<output>" scope.
        Assert.DoesNotContain(events, evt => evt.NodeId == SequenceDispatchEdgeTable.CollectorId);
        Assert.All(events, evt => Assert.True(evt.NodeId is null || definition.Nodes.ContainsKey(evt.NodeId),
            $"{evt.Kind} names '{evt.NodeId}', which is not a definition node"));
        Assert.All(events, evt => Assert.True(WorkflowWaitScope.IsRootScope(evt.ScopeId),
            $"{evt.Kind} on {evt.NodeId} is recorded in '{evt.ScopeId}', which is not an iterator-pass scope"));

        foreach (var scope in PassScopes)
        {
            var invocation = Assert.Single(events, evt => evt.Kind == ExecutionEventKinds.SequenceStarted && evt.ScopeId == scope)
                .InvocationId;
            var settlements = events.Where(evt => evt.Kind == ExecutionEventKinds.SequenceOutputCompleted && evt.ScopeId == scope)
                .ToArray();
            Assert.Equal(outputs, settlements.Length);
            Assert.All(settlements, evt =>
            {
                Assert.Equal("sequence", evt.NodeId);
                Assert.Equal(invocation, evt.InvocationId);
                Assert.True(SequenceEvidence.TryRead(evt, out var evidence));
                Assert.Equal(dispatchConnections[evidence!.OutputId!], evt.ConnectionId);
            });
            Assert.Equal(dispatchConnections.Keys.Order(StringComparer.Ordinal), settlements
                .Select(evt => SequenceEvidence.TryRead(evt, out var evidence) ? evidence!.OutputId! : "")
                .Order(StringComparer.Ordinal));
        }

        // The planned reader and the scoped playback still read one completed invocation per pass.
        Assert.True(StructuredActivationGraphPlan.TryCreateForBodyLocalSequenceBarrier(definition, out var plan, out var issues),
            string.Join(" ", issues.Select(issue => issue.Message)));
        Assert.True(BodyLocalSequencePassEvidence.TryReconstructPlannedPlayback(definition, plan!, events,
            out var snapshots, out var refusal), refusal);
        Assert.Equal(PassScopes, snapshots.Select(snapshot => snapshot.ScopeId ?? "").ToArray());
        Assert.All(snapshots, snapshot => Assert.Equal("completed", snapshot.Status));
    }
}
