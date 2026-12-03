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
        Action<StructuredActivationFrameOwner>? frameOwnerProbe = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        return ExecuteCoreAsync(runId, revision, input, null, record, null, cancellationToken,
            workflowDispatchAdmissionObserver: onAdmitted, workflowDispatchAdmissionProbe: ownerProbe,
            frameOwnerProbe: frameOwnerProbe, bodyLocalSequenceBarrierProof: true);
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
        private readonly Action markRecorderUncertain;
        private readonly WorkflowDispatchAdmissionOwner? admission;
        private readonly IWorkflowExecutionGate? gate;
        private readonly IReadOnlyList<(string OutputId, string PinId, string TargetNodeId, string ConnectionId)> outputs;
        private readonly ConcurrentDictionary<Guid, (SequenceRuntimeCoordinator Coordinator, SemaphoreSlim Delivery)> live = new();

        public BodyLocalSequenceBarrierRun(WorkflowDefinition definition, LoopFeedbackSequenceBarrierProof barrier,
            Func<string, string?, Guid?, string?, string?, string?, ValueTask> emit, Action markRecorderUncertain,
            WorkflowDispatchAdmissionOwner? admission, IWorkflowExecutionGate? gate)
        {
            this.barrier = barrier;
            this.emit = emit;
            this.markRecorderUncertain = markRecorderUncertain;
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

        public Executor<GraphMessage, GraphMessage> CreateSource() => new Source(this);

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
                        markRecorderUncertain();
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
                run.admission?.Begin(message.DispatchTicketId, Id);
                var invocation = Guid.NewGuid();
                try
                {
                    var frame = message.ActivationFrame is { } passFrame && passFrame.LoopNodeId == run.barrier.LoopNodeId
                        ? passFrame
                        : throw new InvalidOperationException(
                            $"Sequence '{Id}' runs only inside a pass of For Each '{run.barrier.LoopNodeId}'.");
                    var scope = frame.ScopeId;
                    await run.emit(ExecutionEventKinds.NodeStarted, Id, invocation, null, message.Text, scope);
                    var coordinator = new SequenceRuntimeCoordinator(Guid.NewGuid(), Id,
                        run.outputs.Select(output => output.OutputId).ToArray(),
                        run.outputs.ToDictionary(output => output.OutputId, output => output.ConnectionId, StringComparer.Ordinal),
                        scopeId: scope)
                    {
                        DrainInFlightOutputs = true
                    };
                    var delivery = new SemaphoreSlim(1, 1);
                    if (!run.live.TryAdd(coordinator.SequenceInvocationId, (coordinator, delivery)))
                        throw new InvalidOperationException("A Sequence invocation id was reused.");
                    await run.FlushAsync(coordinator, delivery);
                    var pending = new List<Task>();
                    foreach (var output in run.outputs)
                    {
                        if (run.gate is not null) await run.gate.WaitForBoundaryAsync($"sequence:{output.OutputId}", cancellationToken);
                        var activation = coordinator.DispatchNext(Guid.NewGuid());
                        var lineage = new SequenceMessageLineage(coordinator.SequenceInvocationId, Id, activation.OutputId,
                            activation.Ordinal, activation.ActivationId!.Value, output.ConnectionId, $"sequence/{activation.OutputId}");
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
                    await run.emit(ExecutionEventKinds.NodeCancelled, Id, invocation, null, "Sequence dispatch cancelled.",
                        message.ActivationFrame?.ScopeId);
                    throw;
                }
                catch
                {
                    await run.emit(ExecutionEventKinds.NodeFailed, Id, invocation, null, "Sequence dispatch failed.",
                        message.ActivationFrame?.ScopeId);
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
                run.admission?.Begin(message.DispatchTicketId, Id);
                var invocation = Guid.NewGuid();
                var scope = message.ActivationFrame?.ScopeId;
                try
                {
                    if (message.SequenceLineage is not { } lineage || message.ActivationFrame is not { } frame ||
                        !run.live.TryGetValue(lineage.SequenceInvocationId, out var entry))
                        throw new InvalidOperationException("A barrier route returned without its Sequence lineage or pass frame.");
                    await run.emit(ExecutionEventKinds.NodeStarted, Id, invocation, lineage.ConnectionId, message.Text, scope);
                    var terminalState = message.FailureSignal ? SequenceTerminalState.Failed : SequenceTerminalState.Completed;
                    entry.Coordinator.Complete(lineage.OutputActivationId, terminalState,
                        terminalState == SequenceTerminalState.Completed && message.HasValue ? message.Text : null);
                    await run.FlushAsync(entry.Coordinator, entry.Delivery);
                    await run.emit(ExecutionEventKinds.NodeCompleted, Id, invocation, lineage.ConnectionId,
                        terminalState == SequenceTerminalState.Completed ? "Sequence output completed." :
                        $"Sequence output ended with {terminalState}.", scope);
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
                        "Sequence output cancelled.", scope);
                    throw;
                }
                catch
                {
                    await run.emit(ExecutionEventKinds.NodeFailed, Id, invocation, message.SequenceLineage?.ConnectionId,
                        "Sequence output failed.", scope);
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
