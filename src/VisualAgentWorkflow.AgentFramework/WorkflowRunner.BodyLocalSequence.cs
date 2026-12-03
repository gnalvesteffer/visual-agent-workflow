using System.Collections.Concurrent;
using Microsoft.Agents.AI.Workflows;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.AgentFramework;

public sealed partial class WorkflowRunner
{
    /// <summary>
    /// Decision 0070 slice (b) enablement review, increment 3 (internal test seam only). Runs a For Each whose body holds
    /// one body-local Sequence barrier on the ordinary root dispatcher: the loop plan comes from
    /// <see cref="StructuredActivationGraphPlan.TryCreateForBodyLocalSequenceBarrier"/>, the route wiring from
    /// <see cref="SequenceDispatchEdgeTable.CreateBodyLocal"/>, and each pass runs its own pass-scoped Sequence invocation.
    /// Public validation and the public runner still refuse the shape; no host, option or persisted content reaches this.
    /// </summary>
    internal Task<WorkflowExecutionResult> ExecuteBodyLocalSequenceBarrierProofAsync(Guid runId,
        WorkflowRevision revision, string input, Func<ExecutionEvent, ValueTask> record,
        CancellationToken cancellationToken = default,
        Action<WorkflowDispatchAdmissionOwner.Ticket>? onAdmitted = null,
        Action<WorkflowDispatchAdmissionOwner>? ownerProbe = null,
        Action<StructuredActivationFrameOwner>? frameOwnerProbe = null,
        int? proofMaximumLoopPasses = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        return ExecuteCoreAsync(runId, revision, input, null, record, null, cancellationToken,
            workflowDispatchAdmissionObserver: onAdmitted, workflowDispatchAdmissionProbe: ownerProbe,
            frameOwnerProbe: frameOwnerProbe, proofMaximumLoopPasses: proofMaximumLoopPasses,
            bodyLocalSequenceBarrierProof: true);
    }

    /// <summary>
    /// Test seam (Decision 0070 slice (b) increment 5): sees, and may replace, each message delivered to the barrier source
    /// or collector, keyed by the receiving executor id, so a test can deliver a forged pass scope inside a real run.
    /// </summary>
    internal Func<string, GraphMessage, GraphMessage>? BodyLocalSequenceBarrierDeliveryProbe { get; init; }

    /// <summary>
    /// Decision 0070 slice (b) increment 5: the live passes of the run plan's body-local barrier For Each. A pass scope is
    /// accepted for barrier work only while the frame the For Each created for it is live; it is retired when the For
    /// Each completes that pass. Only a barrier plan (internal seam) tracks anything, so production frames are unaffected.
    /// </summary>
    internal sealed partial class StructuredActivationFrameOwner
    {
        private readonly ConcurrentDictionary<string, (string LoopNodeId, Guid FrameId)> liveBarrierPasses =
            new(StringComparer.Ordinal);

        private void TrackBarrierPass(StructuredActivationFrame frame)
        {
            if (plan is null || !plan.SequenceBarriersByLoopNodeId.ContainsKey(frame.LoopNodeId)) return;
            if (!liveBarrierPasses.TryAdd(frame.ScopeId, (frame.LoopNodeId, frame.Id)))
                throw Forged(frame.LoopNodeId, frame.ScopeId, "a live pass already holds that scope");
        }

        /// <summary>Retires a completed barrier pass; a no-op for any other frame.</summary>
        public void SettleBarrierPass(StructuredActivationFrame frame) =>
            liveBarrierPasses.TryRemove(new KeyValuePair<string, (string, Guid)>(frame.ScopeId, (frame.LoopNodeId, frame.Id)));

        /// <summary>
        /// Refuses a message to a barrier node unless its frame is the live pass, created by the For Each that the plan
        /// says owns <paramref name="barrier"/>, with exactly the ancestor iterators the plan gives that For Each.
        /// </summary>
        public void EnsureLiveBarrierPass(LoopFeedbackSequenceBarrierProof barrier, StructuredActivationFrame? frame,
            string receiverNodeId)
        {
            if (frame is null)
                throw Forged(receiverNodeId, null, $"it carries no pass frame of For Each '{barrier.LoopNodeId}'");
            if (!IsPlannedFrameChain(barrier.LoopNodeId, frame))
                throw Forged(receiverNodeId, frame.ScopeId, $"the plan does not give For Each '{barrier.LoopNodeId}' that scope");
            if (!liveBarrierPasses.TryGetValue(frame.ScopeId, out var live) || live.LoopNodeId != barrier.LoopNodeId ||
                live.FrameId != frame.Id)
                throw Forged(receiverNodeId, frame.ScopeId, $"it is not a live pass of For Each '{barrier.LoopNodeId}'");
        }

        /// <summary>Admission check bound to the run's admission owner when the plan holds a barrier.</summary>
        private void EnsureBarrierAdmissionScope(IReadOnlyCollection<string> targetNodeIds, string? scopeId)
        {
            foreach (var loopNodeId in plan!.SequenceBarriersByLoopNodeId.Keys)
            {
                var body = plan.RegionsByLoopNodeId[loopNodeId].BodyNodeIds;
                var receiver = targetNodeIds.FirstOrDefault(target =>
                    target == SequenceDispatchEdgeTable.CollectorId || body.Contains(target));
                if (receiver is null) continue;
                if (scopeId is null || !liveBarrierPasses.TryGetValue(scopeId, out var live) || live.LoopNodeId != loopNodeId)
                    throw Forged(receiver, scopeId, $"it is not a live pass of For Each '{loopNodeId}'");
            }
        }

        private bool IsPlannedFrameChain(string loopNodeId, StructuredActivationFrame frame)
        {
            StructuredActivationFrame? current = frame;
            string? expected = loopNodeId;
            while (current is not null && expected is not null)
            {
                if (current.LoopNodeId != expected || current.Index < 1 ||
                    !plan!.RegionsByLoopNodeId.TryGetValue(expected, out var region))
                    return false;
                current = current.Parent;
                expected = region.ParentLoopNodeId;
            }
            return current is null && expected is null;
        }

        private static InvalidOperationException Forged(string receiverNodeId, string? scopeId, string reason) =>
            new($"{BodyLocalSequencePassEvidence.ForgedScopeCode}: '{receiverNodeId}' refused pass scope " +
                $"'{scopeId ?? "<root>"}' because {reason}.");
    }

    /// <summary>
    /// The run-local state of one body-local Sequence barrier: a fresh coordinator per pass, keyed by its invocation id.
    /// The source dispatches every output in the pass frame's scope; the collector settles them and, once the invocation
    /// is terminal, sends the single joined return to the For Each feedback pin.
    /// </summary>
    private sealed class BodyLocalSequenceBarrierRun
    {
        private readonly LoopFeedbackSequenceBarrierProof barrier;
        private readonly Func<string, string?, Guid?, string?, string?, string?, ValueTask> emit;
        private readonly StructuredActivationFrameOwner frames;
        private readonly Func<string, GraphMessage, GraphMessage>? deliveryProbe;
        private readonly WorkflowDispatchAdmissionOwner? admission;
        private readonly IWorkflowExecutionGate? gate;
        private readonly Action? abandonableStop;
        private readonly IReadOnlyList<(string OutputId, string PinId, string TargetNodeId, string ConnectionId)> outputs;
        private readonly ConcurrentDictionary<Guid, (SequenceRuntimeCoordinator Coordinator, SemaphoreSlim Delivery, string Scope)> live = new();

        public BodyLocalSequenceBarrierRun(WorkflowDefinition definition, LoopFeedbackSequenceBarrierProof barrier,
            Func<string, string?, Guid?, string?, string?, string?, ValueTask> emit, StructuredActivationFrameOwner frames,
            WorkflowDispatchAdmissionOwner? admission, IWorkflowExecutionGate? gate,
            Func<string, GraphMessage, GraphMessage>? deliveryProbe, Action? abandonableStop = null)
        {
            this.barrier = barrier;
            this.abandonableStop = abandonableStop;
            this.emit = emit;
            this.frames = frames;
            this.deliveryProbe = deliveryProbe;
            this.admission = admission;
            this.gate = gate;
            var sequence = definition.Nodes[barrier.SequenceNodeId].Sequence ??
                throw new InvalidOperationException("The barrier Sequence has no ordered outputs.");
            var execution = definition.ExecutionConnections!;
            outputs = sequence.Outputs.Select(output =>
            {
                var pin = SequenceOutputLimits.PinId(output.Id);
                var edge = execution.Single(entry => entry.Value.Source.NodeId == barrier.SequenceNodeId &&
                    entry.Value.Source.PortId == pin);
                return (output.Id, pin, edge.Value.Target.NodeId, edge.Key);
            }).ToArray();
        }

        /// <summary>The pass-qualified descendant scope of one output route: "&lt;pass scope&gt;/sequence/&lt;output&gt;".</summary>
        private static string DescendantScope(string passScopeId, string outputId) => $"{passScopeId}/sequence/{outputId}";

        public Executor<GraphMessage, GraphMessage> CreateSource() => new Source(this);

        /// <summary>
        /// Increment 6: a route executor that fails or is cancelled reports it here, as a production Sequence branch does,
        /// so its pass's invocation records the output's terminal state in its pass scope. A lineage that names no live
        /// invocation, or an output that already settled, is ignored: the caller is already failing.
        /// </summary>
        public async ValueTask RecordRouteTerminalAsync(SequenceMessageLineage lineage, SequenceTerminalState terminalState)
        {
            if (!live.TryGetValue(lineage.SequenceInvocationId, out var entry) ||
                entry.Coordinator.IsActivationTerminal(lineage.OutputActivationId) ||
                !entry.Coordinator.OutputActivations.Any(output => output.ActivationId == lineage.OutputActivationId))
                return;
            entry.Coordinator.Complete(lineage.OutputActivationId, terminalState);
            await FlushAsync(entry.Coordinator, entry.Delivery);
        }

        /// <summary>
        /// Increment 6: called once the run has stopped after a failure or cancellation. Every live pass invocation settles
        /// its unreported outputs as cancelled and records its terminal event (failed when an output failed, otherwise
        /// cancelled), so no started invocation is left without a terminal lifecycle event.
        /// </summary>
        public ValueTask AbandonUnsettledAsync() => CloseLiveAsync(coordinator => coordinator.AbandonUnsettled());

        /// <summary>
        /// Increment 6: called when the abandon grace elapses with executors still running. Every live pass invocation
        /// records its unreported outputs as abandoned (outcome unknown) and ends failed; a late return is then ignored.
        /// </summary>
        public ValueTask AbandonOutputsAsync() => CloseLiveAsync(coordinator => coordinator.AbandonOutputs());

        private async ValueTask CloseLiveAsync(Action<SequenceRuntimeCoordinator> close)
        {
            foreach (var invocationId in live.Keys.ToArray())
            {
                if (!live.TryRemove(invocationId, out var entry)) continue;
                close(entry.Coordinator);
                await FlushAsync(entry.Coordinator, entry.Delivery);
            }
        }

        public Executor<GraphMessage, GraphMessage> CreateCollector() => new Collector(this);

        private async ValueTask FlushAsync(SequenceRuntimeCoordinator coordinator, SemaphoreSlim delivery)
        {
            await delivery.WaitAsync();
            try
            {
                var batch = coordinator.BeginEventDelivery();
                foreach (var runtimeEvent in batch.Events)
                {
                    var data = SequenceEvidence.Serialize(new SequenceLifecycleEvidence(runtimeEvent.SequenceInvocationId,
                        runtimeEvent.SequenceNodeId, runtimeEvent.OutputId, runtimeEvent.Ordinal, runtimeEvent.ActivationId,
                        runtimeEvent.ConnectionId, Reason: runtimeEvent.Reason));
                    try
                    {
                        await emit(runtimeEvent.Kind, runtimeEvent.SequenceNodeId, runtimeEvent.SequenceInvocationId,
                            runtimeEvent.ConnectionId, data, runtimeEvent.ScopeId);
                        coordinator.AcceptDeliveredEvent(batch.DeliveryId, runtimeEvent);
                    }
                    catch
                    {
                        coordinator.MarkEventDeliveryUncertain(batch.DeliveryId);
                        frames.MarkRootEventRecorderUncertain();
                        throw;
                    }
                }
            }
            finally
            {
                delivery.Release();
            }
        }

        private sealed class Source(BodyLocalSequenceBarrierRun run)
            : Executor<GraphMessage, GraphMessage>(run.barrier.SequenceNodeId, declareCrossRunShareable: true)
        {
            public override async ValueTask<GraphMessage> HandleAsync(GraphMessage message, IWorkflowContext context,
                CancellationToken cancellationToken = default)
            {
                message = run.deliveryProbe?.Invoke(Id, message) ?? message;
                run.admission?.Begin(message.DispatchTicketId, Id);
                var invocation = Guid.NewGuid();
                // Set only once the pass is proven live, so a refusal never records an event in a forged scope.
                string? scope = null;
                try
                {
                    run.frames.EnsureLiveBarrierPass(run.barrier, message.ActivationFrame, Id);
                    var frame = message.ActivationFrame!;
                    scope = frame.ScopeId;
                    await run.emit(ExecutionEventKinds.NodeStarted, Id, invocation, null, message.Text, scope);
                    var coordinator = new SequenceRuntimeCoordinator(Guid.NewGuid(), Id,
                        run.outputs.Select(output => output.OutputId).ToArray(),
                        run.outputs.ToDictionary(output => output.OutputId, output => output.ConnectionId, StringComparer.Ordinal),
                        scopeId: scope)
                    {
                        DrainInFlightOutputs = true,
                        // Increment 6: a failed or cancelled output stops later passes and starts the abandon grace.
                        AbandonableStop = run.abandonableStop
                    };
                    var delivery = new SemaphoreSlim(1, 1);
                    if (!run.live.TryAdd(coordinator.SequenceInvocationId, (coordinator, delivery, scope)))
                        throw new InvalidOperationException("A Sequence invocation id was reused.");
                    await run.FlushAsync(coordinator, delivery);
                    var pending = new List<Task>();
                    foreach (var output in run.outputs)
                    {
                        if (run.gate is not null) await run.gate.WaitForBoundaryAsync($"sequence:{output.OutputId}", cancellationToken);
                        var activation = coordinator.DispatchNext(Guid.NewGuid());
                        // Increment 4: the root Sequence names a route's descendant scope "sequence/<output>"; inside a
                        // pass it is qualified by the pass scope, so settlements of different passes never share a scope.
                        var lineage = new SequenceMessageLineage(coordinator.SequenceInvocationId, Id, activation.OutputId,
                            activation.Ordinal, activation.ActivationId!.Value, output.ConnectionId,
                            DescendantScope(scope, activation.OutputId));
                        await run.FlushAsync(coordinator, delivery);
                        var ticket = run.admission?.Admit(output.TargetNodeId, scope);
                        var outgoing = new GraphMessage(message.Text, Id, output.PinId, DataType: "string", LoopIteration: message.LoopIteration,
                            SequenceLineage: lineage, ActivationFrame: frame, DispatchTicketId: ticket);
                        pending.Add(SendAsync(context, outgoing, output.TargetNodeId, ticket, cancellationToken));
                    }
                    await Task.WhenAll(pending);
                    await run.emit(ExecutionEventKinds.NodeCompleted, Id, invocation, null, "All Sequence outputs dispatched.", scope);
                    // No edge matches this port: the pass continues only through the collector's joined return.
                    return new GraphMessage(message.Text, Id, "dispatched", HasValue: false, ActivationFrame: frame);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await run.emit(ExecutionEventKinds.NodeCancelled, Id, invocation, null, "Sequence dispatch cancelled.", scope);
                    throw;
                }
                catch
                {
                    await run.emit(ExecutionEventKinds.NodeFailed, Id, invocation, null, "Sequence dispatch failed.", scope);
                    throw;
                }
                finally
                {
                    run.admission?.Settle(message.DispatchTicketId, Id);
                }
            }

            private async Task SendAsync(IWorkflowContext context, GraphMessage message, string target, Guid? ticket,
                CancellationToken cancellationToken)
            {
                try
                {
                    await context.SendMessageAsync(message, target, cancellationToken);
                }
                catch
                {
                    if (ticket is { } id) run.admission!.Revoke(id);
                    throw;
                }
            }
        }

        private sealed class Collector(BodyLocalSequenceBarrierRun run)
            : Executor<GraphMessage, GraphMessage>(SequenceDispatchEdgeTable.CollectorId, declareCrossRunShareable: true)
        {
            public override async ValueTask<GraphMessage> HandleAsync(GraphMessage message, IWorkflowContext context,
                CancellationToken cancellationToken = default)
            {
                message = run.deliveryProbe?.Invoke(Id, message) ?? message;
                run.admission?.Begin(message.DispatchTicketId, Id);
                var invocation = Guid.NewGuid();
                // Set only once the return is proven to belong to its live pass, as in the source. As the root
                // collector does, a route's settlement is recorded in the route's descendant scope, derived from the
                // verified pass scope; tickets and the pass's joined return stay in the pass scope.
                string? scope = null;
                string? settlementScope = null;
                try
                {
                    if (message.SequenceLineage is not { } lineage || message.ActivationFrame is not { } frame ||
                        !run.live.TryGetValue(lineage.SequenceInvocationId, out var entry))
                        throw new InvalidOperationException("A barrier route returned without its Sequence lineage or pass frame.");
                    run.frames.EnsureLiveBarrierPass(run.barrier, frame, Id);
                    if (!string.Equals(entry.Scope, frame.ScopeId, StringComparison.Ordinal))
                        throw new InvalidOperationException($"{BodyLocalSequencePassEvidence.ForgedScopeCode}: '{Id}' refused pass scope " +
                            $"'{frame.ScopeId}' because Sequence invocation {lineage.SequenceInvocationId} runs in pass scope '{entry.Scope}'.");
                    scope = frame.ScopeId;
                    settlementScope = DescendantScope(scope!, lineage.OutputId);
                    await run.emit(ExecutionEventKinds.NodeStarted, Id, invocation, lineage.ConnectionId, message.Text, settlementScope);
                    var terminalState = message.FailureSignal ? SequenceTerminalState.Failed : SequenceTerminalState.Completed;
                    entry.Coordinator.Complete(lineage.OutputActivationId, terminalState,
                        terminalState == SequenceTerminalState.Completed && message.HasValue ? message.Text : null);
                    await run.FlushAsync(entry.Coordinator, entry.Delivery);
                    await run.emit(ExecutionEventKinds.NodeCompleted, Id, invocation, lineage.ConnectionId,
                        terminalState == SequenceTerminalState.Completed ? "Sequence output completed." :
                        $"Sequence output ended with {terminalState}.", settlementScope);
                    // Only the call that observes the terminal invocation and removes it sends the pass's one return.
                    if (!entry.Coordinator.IsTerminal || !run.live.TryRemove(lineage.SequenceInvocationId, out _))
                        return new GraphMessage(string.Empty, Id, "pending", HasValue: false, ActivationFrame: frame);
                    if (entry.Coordinator.AggregateTerminalEventKind != ExecutionEventKinds.SequenceCompleted)
                        throw new InvalidOperationException(
                            $"Sequence '{lineage.SequenceNodeId}' in pass scope '{scope}' did not complete; the pass cannot continue.");
                    return new GraphMessage(entry.Coordinator.DeterministicResult ?? message.Text, Id, "completed",
                        DataType: "string", LoopIteration: message.LoopIteration, ActivationFrame: frame,
                        DispatchTicketId: run.admission?.Admit(run.barrier.LoopNodeId, scope));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await run.emit(ExecutionEventKinds.NodeCancelled, Id, invocation, message.SequenceLineage?.ConnectionId,
                        "Sequence output cancelled.", settlementScope);
                    throw;
                }
                catch
                {
                    await run.emit(ExecutionEventKinds.NodeFailed, Id, invocation, message.SequenceLineage?.ConnectionId,
                        "Sequence output failed.", settlementScope);
                    throw;
                }
                finally
                {
                    run.admission?.Settle(message.DispatchTicketId, Id);
                }
            }
        }
    }
}
