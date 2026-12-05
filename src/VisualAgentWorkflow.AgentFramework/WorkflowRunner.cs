using System.Collections.Immutable;
using System.Collections.Concurrent;
using Microsoft.Agents.AI.Workflows;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.AgentFramework;

public sealed record WorkflowExecutionResult(string? Output, bool Terminated, bool Failed = false,
    bool OutcomeUnknown = false, bool Cancelled = false, bool HasOutput = true);

internal enum WorkflowBodyProofDisposition
{
    Succeeded,
    Terminated,
    BreakRequested,
    Failed,
    Cancelled,
    TimedOut,
    BudgetRejected,
    OutcomeUnknown,
    EvidenceWriteFailed
}

internal sealed record WorkflowBodyProofOutcome(WorkflowBodyProofDisposition Disposition, string? Output = null,
    string? TerminalNodeId = null, WorkflowRunner.StructuredActivationBreakRequest? BreakRequest = null,
    Exception? EvidenceWriteError = null);

/// <summary>Host-resolved defaults for bounded collaborative workflow regions.</summary>
public sealed record ParallelCollaborationRuntimeOptions(TimeSpan? DefaultTimeout = null);

/// <summary>Translates the supported string workflow into actual Agent Framework executors and edges.</summary>
public sealed partial class WorkflowRunner(INodeToolBroker? tools = null, IAgentNodeExecutor? agents = null,
    ParallelCollaborationRuntimeOptions? collaborationOptions = null)
{
    private TimeProvider clock = TimeProvider.System;

    /// <summary>Clock for event timestamps and deadlines (Decision 0081). Internal so the public constructor stays exact.</summary>
    internal TimeProvider? Clock { init => clock = value ?? TimeProvider.System; }

    private string? waitScopePrefix;
    private Guid? waitCallInvocationId;

    /// <summary>
    /// Evidence scope of the call that created this child runner, as the parent's recorder will prefix the child's own events
    /// (Decision 0081, "Sub-workflow Wait"). Null for a root run. A Wait in the child records this scope so its events join the child's.
    /// </summary>
    internal string? WaitScopePrefix { init => waitScopePrefix = value; }

    /// <summary>Invocation of the call node that created this child runner; recorded with a child Wait. Null for a root run.</summary>
    internal Guid? WaitCallInvocationId { init => waitCallInvocationId = value; }

    /// <summary>
    /// Opt-in bound (null means unbounded, today's behavior) on how long a production Sequence waits for in-flight
    /// outputs after a failure or cancellation before recording them abandoned and ending the run outcome-unknown.
    /// Internal until a public host option is reviewed (Decision 0070).
    /// </summary>
    internal TimeSpan? SequenceAbandonGrace { get; init; }

    /// <summary>
    /// Set only by <c>LocalWorkflowRuntime</c>: its gated run is the service entry, which may run an inline For Each Sequence (it refuses
    /// pause, step and breakpoints for such a run itself). Every other gated run stays a refused controlled entry (Decision 0070, 2c).
    /// </summary>
    internal bool ServiceEntry { get; init; }

    public async Task<string> ExecuteAsync(Guid runId, WorkflowRevision revision, string input,
        Func<ExecutionEvent, ValueTask> record, CancellationToken cancellationToken = default) =>
        (await ExecuteCoreAsync(runId, revision, input, null, record, null, cancellationToken)).Output ?? string.Empty;

    public async Task<string> ExecuteWithParametersAsync(Guid runId, WorkflowRevision revision, string input,
        IReadOnlyDictionary<string, string>? parameters, Func<ExecutionEvent, ValueTask> record,
        CancellationToken cancellationToken = default) =>
        (await ExecuteCoreAsync(runId, revision, input, parameters, record, null, cancellationToken)).Output ?? string.Empty;

    public Task<WorkflowExecutionResult> ExecuteWithOutcomeAsync(Guid runId, WorkflowRevision revision, string input,
        IReadOnlyDictionary<string, string>? parameters, Func<ExecutionEvent, ValueTask> record,
        CancellationToken cancellationToken = default) =>
        ExecuteCoreAsync(runId, revision, input, parameters, record, null, cancellationToken);

    public Task<string> ExecuteControlledAsync(Guid runId, WorkflowRevision revision, string input,
        Func<ExecutionEvent, ValueTask> record, IWorkflowExecutionGate gate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gate);
        return MapOutput(ExecuteCoreAsync(runId, revision, input, null, record, gate, cancellationToken));
    }

    public Task<string> ExecuteControlledWithParametersAsync(Guid runId, WorkflowRevision revision, string input,
        IReadOnlyDictionary<string, string>? parameters, Func<ExecutionEvent, ValueTask> record,
        IWorkflowExecutionGate gate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gate);
        return MapOutput(ExecuteCoreAsync(runId, revision, input, parameters, record, gate, cancellationToken));
    }

    public Task<WorkflowExecutionResult> ExecuteControlledWithParametersAndOutcomeAsync(Guid runId, WorkflowRevision revision, string input,
        IReadOnlyDictionary<string, string>? parameters, Func<ExecutionEvent, ValueTask> record,
        IWorkflowExecutionGate gate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gate);
        return ExecuteCoreAsync(runId, revision, input, parameters, record, gate, cancellationToken);
    }

    internal Task<WorkflowExecutionResult> ExecuteAfterNodeStartGateProofAsync(Guid runId, WorkflowRevision revision,
        string input, IReadOnlyDictionary<string, string>? parameters, Func<ExecutionEvent, ValueTask> record,
        Func<string, CancellationToken, ValueTask> afterNodeStarted,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(afterNodeStarted);
        return ExecuteCoreAsync(runId, revision, input, parameters, record, null, cancellationToken,
            afterNodeStarted: afterNodeStarted);
    }

    /// <summary>
    /// Exercises the defensive Loop activation guard through the ordinary production dispatcher.
    /// The reduced allowance is test-only and never changes public runner behavior.
    /// </summary>
    internal Task<WorkflowExecutionResult> ExecuteWithActivationLimitProofAsync(Guid runId,
        WorkflowRevision revision, string input, long maximumLoopActivations,
        Func<ExecutionEvent, ValueTask> record, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumLoopActivations);
        ArgumentNullException.ThrowIfNull(record);
        return ExecuteCoreAsync(runId, revision, input, null, record, null, cancellationToken,
            proofMaximumLoopActivations: maximumLoopActivations);
    }

    internal Task<WorkflowExecutionResult> ExecuteWithProductionDispatchAdmissionProofAsync(Guid runId,
        WorkflowRevision revision, string input, Action<WorkflowDispatchAdmissionOwner.Ticket> onAdmitted,
        Func<ExecutionEvent, ValueTask> record, CancellationToken cancellationToken = default,
        Action<WorkflowDispatchAdmissionOwner>? ownerProbe = null,
        Action<StructuredActivationFrameOwner>? frameOwnerProbe = null,
        string? sequencePassScopeId = null)
    {
        ArgumentNullException.ThrowIfNull(onAdmitted);
        ArgumentNullException.ThrowIfNull(record);
        return ExecuteCoreAsync(runId, revision, input, null, record, null, cancellationToken,
            workflowDispatchAdmissionObserver: onAdmitted, workflowDispatchAdmissionProbe: ownerProbe,
            frameOwnerProbe: frameOwnerProbe, sequencePassScopeId: sequencePassScopeId);
    }

    /// <summary>
    /// Characterization-only: runs a definition through the ordinary production dispatcher while ignoring the
    /// <c>wait.placement</c>, <c>approval.placement</c> and <c>sequence.path.*</c> validation issues, so tests can observe a Wait or an approval
    /// that the validator still rejects, such as a Wait in a Fork branch or nested region, an approval beside Sequence outputs, or a Terminate path (Decision 0081, "Sequence output Wait facts", "Approval placement rule" and "Sequence output Wait: implementation"). A Wait on a linear Sequence output path now validates and runs through the production entry. Not reachable from persisted content or any host.
    /// </summary>
    internal Task<WorkflowExecutionResult> ExecuteIgnoringWaitPlacementProofAsync(Guid runId,
        WorkflowRevision revision, string input, Func<ExecutionEvent, ValueTask> record, IWorkflowExecutionGate gate,
        CancellationToken cancellationToken = default,
        Func<string, CancellationToken, ValueTask>? afterNodeStarted = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(gate);
        return ExecuteCoreAsync(runId, revision, input, null, record, gate, cancellationToken,
            afterNodeStarted: afterNodeStarted, ignoreWaitPlacementForProof: true);
    }

    internal Task<WorkflowExecutionResult> ExecuteWithLoopBudgetsProofAsync(Guid runId,
        WorkflowRevision revision, string input, int maximumLoopPasses, int maximumLoopEvidenceEvents,
        Func<ExecutionEvent, ValueTask> record, CancellationToken cancellationToken = default,
        Action<StructuredActivationFrameOwner>? frameOwnerProbe = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumLoopPasses);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumLoopEvidenceEvents);
        ArgumentNullException.ThrowIfNull(record);
        return ExecuteCoreAsync(runId, revision, input, null, record, null, cancellationToken,
            proofMaximumLoopPasses: maximumLoopPasses,
            proofMaximumLoopEvidenceEvents: maximumLoopEvidenceEvents,
            frameOwnerProbe: frameOwnerProbe);
    }

    /// <summary>
    /// Dispatches one production workflow body for the private activation proof.
    /// The caller owns the enclosing run lifecycle; this method returns a typed
    /// disposition and never emits root terminal events to the caller's ledger.
    /// </summary>
    internal async Task<WorkflowBodyProofOutcome> ExecuteBodyForActivationProofAsync(Guid runId,
        WorkflowRevision revision, string input, IReadOnlyDictionary<string, string>? parameters,
        Func<ExecutionEvent, ValueTask> record, CancellationToken cancellationToken = default,
        IWorkflowExecutionGate? gate = null, StructuredActivationFrame? activationFrame = null,
        IReadOnlySet<string>? proofBreakNodeIds = null,
        Action<StructuredActivationBreakRequest>? onBreakRequested = null,
        Func<string, CancellationToken, ValueTask>? afterNodeStarted = null,
        SequenceProductionPlan? sequencePlan = null,
        SequenceProductionDispatchSession? sequenceDispatchSession = null,
        bool allowNestedForksProof = false,
        WorkflowRunBudget? runBudget = null,
        string loopEvidenceScopePrefix = "")
    {
        ArgumentNullException.ThrowIfNull(record);
        string? terminalNodeId = null;
        StructuredActivationBreakRequest? breakRequest = null;
        proofBreakNodeIds ??= revision.Definition.Nodes
            .Where(entry => entry.Value.Type == StructuredProofBreakNodeType).Select(entry => entry.Key)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var nodeId in proofBreakNodeIds)
        {
            var executionEdges = revision.Definition.ExecutionConnections?.Values ?? [];
            var outgoing = executionEdges.Where(edge => edge.Source.NodeId == nodeId).ToArray();
            var dataEdges = revision.Definition.Connections.Values
                .Where(edge => edge.Source.NodeId == nodeId || edge.Target.NodeId == nodeId).ToArray();
            var allowedDataInputs = dataEdges.All(edge => edge.Target.NodeId == nodeId && edge.Target.PortId == "in" &&
                edge.Source.PortId == "out" && (edge.Source.NodeId == revision.Definition.EntryNodeId ||
                    revision.Definition.Nodes.TryGetValue(edge.Source.NodeId, out var source) &&
                    source.Type is NodeTypes.Agent or NodeTypes.McpTool));
            var allowedJoinExit = outgoing.Length == 1 && outgoing[0].Source.PortId == "out" &&
                revision.Definition.Nodes.TryGetValue(outgoing[0].Target.NodeId, out var target) &&
                target.Type == NodeTypes.ParallelJoin && outgoing[0].Target.PortId.StartsWith("branch.", StringComparison.Ordinal);
            var allowedSequenceOutputExit = sequencePlan is not null && sequenceDispatchSession is not null &&
                outgoing.Length == 1 && outgoing[0].Source.PortId == "out" &&
                revision.Definition.Nodes.TryGetValue(outgoing[0].Target.NodeId, out var sequenceTarget) &&
                sequenceTarget.Type == NodeTypes.Output && outgoing[0].Target.PortId == "execute";
            var allowedOrdinaryOutputExit = sequencePlan is null && outgoing.Length == 1 &&
                outgoing[0].Source.PortId == "out" &&
                revision.Definition.Nodes.TryGetValue(outgoing[0].Target.NodeId, out var ordinaryTarget) &&
                ordinaryTarget.Type == NodeTypes.Output && outgoing[0].Target.PortId == "execute";
            if (!revision.Definition.Nodes.TryGetValue(nodeId, out var node) ||
                node.Type != StructuredProofBreakNodeType || outgoing.Length > 0 && !allowedJoinExit &&
                !allowedSequenceOutputExit && !allowedOrdinaryOutputExit || !allowedDataInputs)
                throw new ArgumentException("Activation proof Break IDs must identify private Break nodes with only a direct Output, Sequence Output, or parallel-join exit and an optional entry-value input.",
                    nameof(proofBreakNodeIds));
        }
        if (proofBreakNodeIds.Count > 0 && revision.Definition.Nodes.Values.Any(node => node.Type == NodeTypes.Sequence) &&
            sequenceDispatchSession is null)
            throw new NotSupportedException("The production Break proof does not yet cover Sequence settlement.");
        if (!allowNestedForksProof && proofBreakNodeIds.Count > 0 && revision.Definition.Nodes.Values.Any(node => node.Type == NodeTypes.ParallelFork))
            ValidateStaticForkBreakProofTopology(revision.Definition, proofBreakNodeIds);
        if (!allowNestedForksProof && proofBreakNodeIds.Count > 0 && sequencePlan is null)
            WorkflowValidator.ThrowIfInvalid(ValidationProjection(revision.Definition));

        async ValueTask RecordBodyEvent(ExecutionEvent evt)
        {
            if (IsRootLifecycleEvent(evt)) return;
            if (evt.Kind == ExecutionEventKinds.NodeCompleted && evt.NodeId is { } nodeId &&
                revision.Definition.Nodes.TryGetValue(nodeId, out var node) && node.Type == NodeTypes.Terminate)
                terminalNodeId = nodeId;
            try
            {
                await record(evt);
            }
            catch (StructuredActivationBudgetExceededException)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (FindBudgetExceededException(exception) is { } budgetException)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(budgetException).Throw();
                }
                throw new WorkflowBodyEvidenceWriteException(exception);
            }
        }

        try
        {
            var result = await ExecuteCoreAsync(runId, revision, input, parameters, RecordBodyEvent, gate,
                cancellationToken, sequencePlan: sequencePlan, allowOutcomeUnknown: true,
                skipValidationForInternalProof: proofBreakNodeIds.Count > 0 || allowNestedForksProof, emitRunLifecycle: false,
                afterNodeStarted: afterNodeStarted,
                activationFrame: activationFrame, proofBreakNodeIds: proofBreakNodeIds,
                sequenceDispatchSession: sequenceDispatchSession,
                runBudget: runBudget,
                loopEvidenceScopePrefix: loopEvidenceScopePrefix,
                captureActivationBreak: request =>
                {
                    breakRequest = request;
                    onBreakRequested?.Invoke(request);
                });
            if (breakRequest is not null)
                return new(WorkflowBodyProofDisposition.BreakRequested, BreakRequest: breakRequest);
            if (result.OutcomeUnknown) return new(WorkflowBodyProofDisposition.OutcomeUnknown);
            if (result.Failed) return new(WorkflowBodyProofDisposition.Failed);
            if (result.Terminated) return new(WorkflowBodyProofDisposition.Terminated, TerminalNodeId: terminalNodeId);
            return result.HasOutput
                ? new(WorkflowBodyProofDisposition.Succeeded, result.Output)
                : new(WorkflowBodyProofDisposition.Failed);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested || exception is LatentRunStoppedException)
        {
            return new(WorkflowBodyProofDisposition.Cancelled);
        }
        catch (TimeoutException)
        {
            return new(WorkflowBodyProofDisposition.TimedOut);
        }
        catch (StructuredActivationBudgetExceededException)
        {
            return new(WorkflowBodyProofDisposition.BudgetRejected);
        }
        catch (Exception exception) when (ContainsEvidenceWriteFailure(exception))
        {
            return new(WorkflowBodyProofDisposition.EvidenceWriteFailed, EvidenceWriteError: exception);
        }
        catch (Exception)
        {
            return new(WorkflowBodyProofDisposition.Failed);
        }
    }

    private static bool IsRootLifecycleEvent(ExecutionEvent evt) => evt.NodeId is null &&
        evt.Kind is ExecutionEventKinds.Started or ExecutionEventKinds.Completed or ExecutionEventKinds.Failed or
            ExecutionEventKinds.Cancelled or ExecutionEventKinds.Terminated or ExecutionEventKinds.OutcomeUnknown;

    private static bool ContainsEvidenceWriteFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is WorkflowBodyEvidenceWriteException)
                return true;
        return false;
    }

    private static StructuredActivationBudgetExceededException? FindBudgetExceededException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is StructuredActivationBudgetExceededException budgetException)
                return budgetException;
        return null;
    }

    private static Exception? FindWorkflowLoopBudgetFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is LoopBodyPassBudgetExceededException or LoopEvidenceBudgetExceededException)
                return current;
        return null;
    }

    private sealed class LoopBodyPassBudgetExceededException() : InvalidOperationException(
        $"Workflow exceeded its aggregate Loop body-pass limit ({WorkflowLoopLimits.MaximumTotalBodyPassesPerRun}).");

    private sealed class LoopEvidenceBudgetExceededException(int maximumEvidenceEvents) : InvalidOperationException(
        $"Workflow exceeded its Loop-scoped evidence event limit ({maximumEvidenceEvents}).");

    /// <summary>A For each Break cancelled its pass siblings, but one did not settle within the grace.</summary>
    private sealed class BreakDrainTimeoutException(string breakNodeId, string scopeId, TimeSpan grace) : InvalidOperationException(
        $"For each Break '{breakNodeId}' could not end pass '{scopeId}': work in the pass did not stop within {grace.TotalSeconds:0.###}s after cancellation. A node ignored its cancellation token.")
    {
        public string ScopeId { get; } = scopeId;
    }

    private sealed class WorkflowBodyEvidenceWriteException(Exception innerException)
        : InvalidOperationException("The activation proof could not persist body evidence.", innerException);

    private const string WaitUnsupportedMessage =
        "This workflow contains a Wait node, but the host did not provide a wait coordinator (IWorkflowWaitGate). Waits fail closed: run it through a host that supports waiting, such as LocalWorkflowRuntime.";

    private static async Task<string> MapOutput(Task<WorkflowExecutionResult> execution)
    {
        var result = await execution;
        return result.Output ?? string.Empty;
    }

    private async Task<WorkflowExecutionResult> ExecuteCoreAsync(Guid runId, WorkflowRevision revision, string input,
        IReadOnlyDictionary<string, string>? parameters,
        Func<ExecutionEvent, ValueTask> record, IWorkflowExecutionGate? gate, CancellationToken cancellationToken,
        WorkflowRevision? rootRevision = null, ImmutableArray<WorkflowApprovalScope> workflowPath = default,
        SequenceProductionPlan? sequencePlan = null, bool sequenceWorkflowCallProof = false,
        bool allowOutcomeUnknown = false,
        Func<string, CancellationTokenSource?>? callScopeCancellation = null,
        bool skipValidationForInternalProof = false,
        Func<string, CancellationToken, ValueTask>? afterNodeStarted = null,
        bool emitRunLifecycle = true,
        StructuredActivationFrame? activationFrame = null,
        IReadOnlySet<string>? proofBreakNodeIds = null,
        Action<StructuredActivationBreakRequest>? captureActivationBreak = null,
        SequenceProductionDispatchSession? sequenceDispatchSession = null,
        long? proofMaximumLoopActivations = null,
        WorkflowRunBudget? runBudget = null,
        string loopEvidenceScopePrefix = "",
        int? proofMaximumLoopPasses = null,
        int? proofMaximumLoopEvidenceEvents = null,
        Func<StructuredActivationFrameOwner,
            Func<string, string?, Guid?, string?, string?, string?, ValueTask>, Action, CancellationToken,
            Task<WorkflowExecutionResult>>? rootCoordinatorProof = null,
        ArrayIterationFeedbackProof? arrayIterationFeedbackProof = null,
        Action<WorkflowDispatchAdmissionOwner.Ticket>? workflowDispatchAdmissionObserver = null,
        Action<WorkflowDispatchAdmissionOwner>? workflowDispatchAdmissionProbe = null,
        Action<StructuredActivationFrameOwner>? frameOwnerProbe = null,
        bool ignoreWaitPlacementForProof = false,
        string? sequencePassScopeId = null,
        bool bodyLocalSequenceBarrierProof = false)
    {
        var callerCancellationToken = cancellationToken;
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(record);
        if (runId == Guid.Empty) throw new ArgumentException("A run ID is required.", nameof(runId));
        if (input.Length > 16_384) throw new ArgumentException("Input exceeds 16,384 characters.", nameof(input));
        // Inline Sequence in For Each (Decision 0070, increment 2): every run entry (root, child call, controlled, checkpoint, proof seams)
        // funnels here, and applies the entry rules unconditionally, whatever validation or internal-proof flags are set. Only the ordinary
        // top-level entry with a nonzero abandon grace may run a marked definition; the others are refused by name before any event.
        var markedBodySequence = ForEachBodySequence.IsMarked(revision.Definition);
        var internalProofEntry = activationFrame is not null || skipValidationForInternalProof || sequenceWorkflowCallProof ||
            sequencePlan is not null || rootCoordinatorProof is not null || arrayIterationFeedbackProof is not null ||
            proofBreakNodeIds is not null || sequencePassScopeId is not null || bodyLocalSequenceBarrierProof ||
            ignoreWaitPlacementForProof || afterNodeStarted is not null || captureActivationBreak is not null;
        WorkflowValidator.ThrowIfExecutionRefused(revision.Definition,
            !workflowPath.IsDefaultOrEmpty ? ForEachSequenceEntry.ChildCall
            : internalProofEntry ? ForEachSequenceEntry.Nested
            : gate is not null ? ServiceEntry ? ForEachSequenceEntry.Service : ForEachSequenceEntry.Controlled
            : ForEachSequenceEntry.Ordinary, SequenceAbandonGrace);
        // A marked definition runs the body-local barrier on the ordinary dispatcher. Hung or token-ignoring work is a deliberate
        // production outcome here (the grace abandons it and the run ends outcome-unknown), so outcome-unknown is always allowed.
        if (markedBodySequence) allowOutcomeUnknown = true;
        var usesBodyLocalBarrier = bodyLocalSequenceBarrierProof || markedBodySequence;
        if (bodyLocalSequenceBarrierProof)
        {
            // Decision 0070 slice (b) increment 3 (internal test seam only): public validation routes any Sequence graph to
            // the root Sequence rules, which reject a body-local barrier, so only the internal barrier arm runs here. The
            // production Validate allowlist for this shape is increment 6.
            var remaining = WorkflowValidator.ValidateBodyLocalSequenceBarrierCandidate(revision.Definition).ToArray();
            if (remaining.Length > 0)
                throw new ArgumentException(string.Join("; ", remaining.Select(i => $"{i.Code} at {i.Path}: {i.Message}")), nameof(revision));
        }
        else if (!sequenceWorkflowCallProof && !skipValidationForInternalProof)
        {
            if (ignoreWaitPlacementForProof)
            {
                // Test-only characterization seam (Decision 0081): every other validation issue still throws. A Wait or an approval is also
                // outside the Sequence path allowlist, so the path cascade it causes (sequence.path.*) is ignored too. The
                // production dispatcher and admission owner stay on, unlike skipValidationForInternalProof.
                var remaining = WorkflowValidator.Validate(revision.Definition)
                    .Where(issue => issue.Code is not ("wait.placement" or "approval.placement") && !issue.Code.StartsWith("sequence.path.", StringComparison.Ordinal)).ToArray();
                if (remaining.Length > 0)
                    throw new ArgumentException(string.Join("; ", remaining.Select(i => $"{i.Code} at {i.Path}: {i.Message}")), nameof(revision));
            }
            else WorkflowValidator.ThrowIfInvalid(revision.Definition);
        }
        // Decision 0081: a Wait needs a host timer. Refuse before any event or side effect rather than failing mid-run.
        if (gate is not IWorkflowWaitGate && WorkflowWaitOptions.ContainsWait(revision.Definition))
            throw new InvalidOperationException(WaitUnsupportedMessage);
        // Decision 0081, increment 3: a latent Wait needs a host that implements the latent coordinator, or the run is refused with a named code
        // before any event or side effect. (A child definition is validated and run through this same entry with the same gate.) The refusal is
        // fail closed and exactly the host predicate: a definition holding a child the closure cannot inspect (it may hide a latent Wait) is refused by
        // a gate without the capability, the same way WorkflowWaitOptions.ContainsWait already refuses it for a gate without IWorkflowWaitGate.
        // Placement note: this guard and the validator's Fork/Loop/nested placement rules are the only placement checks. skipValidationForInternalProof
        // and sequenceWorkflowCallProof skip validation, so a latent Wait run through those internal seams is NOT placement-checked at runtime: the
        // gate refusal above still applies, but Fork/Loop placement relies on validation having run. No runtime placement check is built.
        if (!WorkflowLatentWaits.CanRun(revision.Definition, gate))
            throw new InvalidOperationException(LatentWaitUnsupportedMessage);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(proofMaximumLoopPasses ?? 1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(proofMaximumLoopEvidenceEvents ?? 1);
        // One run-level budget: the root creates it, child runs and the Sequence runtime inherit the same instance.
        var ownsLoopEvidenceBudget = runBudget is null;
        var sharedRunBudget = runBudget ?? new WorkflowRunBudget(proofMaximumLoopPasses, proofMaximumLoopEvidenceEvents);
        StructuredActivationGraphPlan? activationGraphPlan = null;
        LoopFeedbackSequenceBarrierProof? bodyLocalSequenceBarrier = null;
        if (usesBodyLocalBarrier)
        {
            if (skipValidationForInternalProof || sequenceWorkflowCallProof || activationFrame is not null ||
                sequencePlan is not null || rootCoordinatorProof is not null || sequencePassScopeId is not null)
                throw new InvalidOperationException("The body-local Sequence barrier seam runs only on the ordinary root dispatcher.");
            if (!StructuredActivationGraphPlan.TryCreateForBodyLocalSequenceBarrier(revision.Definition,
                    out activationGraphPlan, out var barrierIssues))
                throw new InvalidOperationException("The body-local Sequence barrier plan could not be compiled: " +
                    string.Join(" ", barrierIssues.Select(issue => issue.Message)));
            bodyLocalSequenceBarrier = activationGraphPlan!.SequenceBarriersByLoopNodeId.Values.Single();
        }
        else if (!skipValidationForInternalProof && !sequenceWorkflowCallProof && activationFrame is null &&
            revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
            sequencePlan is null && revision.Definition.Nodes.Values.Any(node => node?.Type is NodeTypes.Loop or NodeTypes.ForEach))
        {
            if (!StructuredActivationGraphPlan.TryCreate(revision.Definition, out activationGraphPlan,
                    out var topologyIssues))
                throw new InvalidOperationException("The loop activation topology could not be compiled: " +
                    string.Join(" ", topologyIssues.Select(issue => issue.Message)));
        }
        var collaborationRegion = revision.Definition.ParallelCollaborationRegions?.Values.SingleOrDefault();
        if (revision.Definition.ParallelCollaborationRegions is { Count: > 1 })
            throw new InvalidOperationException("A workflow can execute only one collaborative parallel region in this runtime version.");
        var resolvedCollaborationTimeout = ResolveCollaborationTimeout(collaborationRegion, collaborationOptions);
        var resolvedParameters = WorkflowParameters.Resolve(revision.Definition, parameters);
        rootRevision ??= revision;
        // The barrier seam keeps the Sequence inside the ordinary builder, so it never selects the Sequence route.
        if (bodyLocalSequenceBarrier is null) sequencePlan ??= CreateSequenceProductionPlan(revision);
        // Decision 0070 (slice (b) unblocker 2): the Sequence builder has no For Each or Loop runtime, so an iterator it
        // reached recorded node.started and then threw. Refuse the definition here, before the run's first event, even
        // when validation was skipped. The validator rejects the same shape as foreach/loop.sequence.unsupported.
        if (sequencePlan is not null && rootCoordinatorProof is null &&
            revision.Definition.Nodes.FirstOrDefault(entry => entry.Value?.Type == NodeTypes.ForEach ||
                entry.Value?.Type == NodeTypes.Loop && revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph) is
                { Value: not null } iterator)
            throw new InvalidOperationException(
                $"{(iterator.Value.Type == NodeTypes.ForEach ? "For Each" : "Loop")} '{iterator.Key}' cannot run in a Sequence graph: " +
                "the Sequence runtime has no iterator activation owner, so the run was refused before its first event.");
        workflowPath = workflowPath.IsDefault ? [] : workflowPath;
        var activationLedger = new ExecutionActivationLedger();
        var usesProductionRootDispatcher = !skipValidationForInternalProof && activationFrame is null &&
            rootCoordinatorProof is null && arrayIterationFeedbackProof is null && proofBreakNodeIds is null;
        // Decision 0070: the run-local admission owner is always on for the production root dispatcher,
        // Sequence graphs included; the observer is only an optional test seam.
        var dispatchAdmissionOwner = usesProductionRootDispatcher
            ? new WorkflowDispatchAdmissionOwner(workflowDispatchAdmissionObserver, workflowDispatchAdmissionProbe)
            : null;
        using var activationFrameOwner = new StructuredActivationFrameOwner(
            activationGraphPlan, activationFrame, revision.Definition,
            proofMaximumLoopActivations: proofMaximumLoopActivations,
            runBudget: sharedRunBudget,
            countLoopEvidenceEvents: ownsLoopEvidenceBudget,
            loopEvidenceScopePrefix: loopEvidenceScopePrefix);
        activationFrameOwner.BindRootEventRecorder(runId, revision.RevisionId, record, activationLedger, clock);
        activationFrameOwner.BindAdmissionOwner(dispatchAdmissionOwner);
        dispatchAdmissionOwner?.BindReservation(sharedRunBudget.Reservation);
        frameOwnerProbe?.Invoke(activationFrameOwner);
        var variableStore = activationFrameOwner.CreateVariableStore(revision.Definition);
        ValueTask Emit(string kind, string? node = null, Guid? invocation = null, string? connection = null,
            string? data = null, string? scopeId = null) =>
            activationFrameOwner.RecordEventAsync(kind, node, invocation, connection, data, scopeId);

        using var collaborationRuntime = collaborationRegion is null ? null :
            new ParallelCollaborationRuntime(runId, revision.RevisionId, collaborationRegion,
                resolvedCollaborationTimeout!.Value, Emit, clock);
        using var linkedCancellation = collaborationRuntime is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken, collaborationRuntime.TimeoutToken);
        if (linkedCancellation is not null) cancellationToken = linkedCancellation.Token;
        if (arrayIterationFeedbackProof is not null && sequencePlan is not null)
            throw new InvalidOperationException("The private feedback proof requires the ordinary graph builder.");
        Func<ValueTask>? abandonUnsettledSequenceOutputs = null;
        Func<ValueTask>? abandonSequenceOutputsAfterGrace = null;
        using var observationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var graceCts = new CancellationTokenSource();
        var abandonedByGrace = 0;
        DetachableRun? detachableRun = null;
        var graceStarted = 0;
        void StartAbandonGrace()
        {
            // Decision 0070: once a Sequence reports an abandonable stop, no successor pass or item may be admitted.
            activationFrameOwner.MarkAbandonRequested();
            if (SequenceAbandonGrace is not { } grace || grace <= TimeSpan.Zero) return;
            // The coordinator signal and a host cancel can both start the grace; one timer is enough.
            if (Interlocked.Exchange(ref graceStarted, 1) != 0) return;
            _ = AbandonAfterGraceAsync(grace);
        }

        async Task AbandonAfterGraceAsync(TimeSpan grace)
        {
            try { await Task.Delay(grace, clock, graceCts.Token); }
            catch (OperationCanceledException) { return; }
            try
            {
                if (abandonSequenceOutputsAfterGrace is not null) await abandonSequenceOutputsAfterGrace();
            }
            catch
            {
                // A recorder fault is already marked uncertain; observation must still end.
            }
            Volatile.Write(ref abandonedByGrace, 1);
            // Teardown blocks on a running executor, so detach it before observation ends.
            Volatile.Read(ref detachableRun)?.Detach();
            try { observationCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        // Decision 0081 increment 3: latent Waits exist only on the production Sequence route; anywhere else a latent Wait fails closed.
        LatentWaitRuntime? latentRuntime = null;
        if (LatentWaitNodeIds(revision.Definition) is { IsDefaultOrEmpty: false } latentNodeIds)
        {
            if (gate is not IWorkflowLatentWaitGate latentGate) throw new InvalidOperationException(LatentWaitUnsupportedMessage);
            if (sequencePlan is null || rootCoordinatorProof is not null || bodyLocalSequenceBarrier is not null)
                throw new InvalidOperationException($"{WorkflowLatentWaitCodes.NotInSequence}: a latent Wait runs only on a linear Sequence output path of the production Sequence runtime.");
            latentRuntime = new LatentWaitRuntime(latentGate, latentNodeIds);
        }
        var workflow = rootCoordinatorProof is not null ? null : sequencePlan is null
            ? BuildWorkflow(runId, revision, input, resolvedParameters, Emit, gate, rootRevision, workflowPath,
                collaborationRuntime, variableStore, afterNodeStarted: afterNodeStarted,
                proofBreakNodeIds: proofBreakNodeIds, activationFrameOwner: activationFrameOwner,
                arrayIterationFeedbackProof: arrayIterationFeedbackProof,
                dispatchAdmissionOwner: dispatchAdmissionOwner,
                bodyLocalSequenceBarrier: bodyLocalSequenceBarrier,
                registerAbandonUnsettledSequenceOutputs: abandon => abandonUnsettledSequenceOutputs = abandon,
                registerAbandonSequenceOutputsAfterGrace: abandonAfter => abandonSequenceOutputsAfterGrace = abandonAfter,
                sequenceAbandonableStop: StartAbandonGrace)
            : BuildSequenceProductionWorkflow(runId, revision, sequencePlan, input, resolvedParameters, Emit,
                activationFrameOwner.MarkRootEventRecorderUncertain, gate, rootRevision, workflowPath,
                callScopeCancellation, afterNodeStarted, sequenceDispatchSession, dispatchAdmissionOwner,
                abandon => abandonUnsettledSequenceOutputs = abandon, StartAbandonGrace,
                abandonAfter => abandonSequenceOutputsAfterGrace = abandonAfter, sharedRunBudget,
                activationFrameOwner, sequencePassScopeId, latentRuntime);

        if (emitRunLifecycle) await Emit(ExecutionEventKinds.Started);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rootCoordinatorProof is not null)
            {
                var result = await rootCoordinatorProof(activationFrameOwner, Emit,
                    activationFrameOwner.MarkRootEventRecorderUncertain, cancellationToken);
                if (result.Cancelled)
                {
                    if (emitRunLifecycle) await Emit(ExecutionEventKinds.Cancelled);
                    return result;
                }
                if (result.OutcomeUnknown)
                {
                    if (emitRunLifecycle)
                        await Emit(ExecutionEventKinds.OutcomeUnknown,
                            data: "Workflow execution ended with an unresolved external outcome.");
                    return result;
                }
                if (result.Failed)
                {
                    if (emitRunLifecycle)
                        await Emit(ExecutionEventKinds.Failed, data: "Workflow execution failed.");
                    return result;
                }
                if (result.Terminated)
                {
                    if (emitRunLifecycle) await Emit(ExecutionEventKinds.Terminated);
                    return result;
                }

                activationLedger.ThrowIfActive();
                if (emitRunLifecycle) await Emit(ExecutionEventKinds.Completed, data: result.Output);
                return result;
            }
            var inputType = WorkflowPorts.Outputs(revision.Definition.Nodes[revision.Definition.EntryNodeId]).Single().DataType;
            var execution = sequencePlan is not null || bodyLocalSequenceBarrier is not null ||
                revision.Definition.Nodes.Values.Any(node => node?.Type == NodeTypes.ParallelFork)
                ? InProcessExecution.Concurrent
                : InProcessExecution.Default;
            // Decision 0081 increment 2b: decided ONCE, before the run is registered and started. A definition the closure cannot fully inspect
            // fails closed to the segmented loop; a malformed one throws here, inside the run's try, with nothing started or registered.
#pragma warning disable CS0618 // the runner itself is the one production reader of its seam
            var useSegmentedRunLoop = ForceSegmentedRunLoop || latentRuntime is not null || latentWaitScan.MayContain(revision.Definition);
#pragma warning restore CS0618
            var run = await execution.RunStreamingAsync(workflow!,
                new GraphMessage(input, null, null, DataType: inputType,
                    ActivationFrame: activationFrame,
                    // Decision 0070 slice (b) unblocker 4: on the internal pass-scope seam the Sequence entry ticket is
                    // pass-scoped too; production passes no pass scope, so this stays the root (null) scope.
                    DispatchTicketId: dispatchAdmissionOwner?.Admit(sequencePlan?.SequenceNodeId ??
                        revision.Definition.EntryNodeId, sequencePlan is null ? null : sequencePassScopeId)),
                cancellationToken: cancellationToken);
            await using var runLifetime = new DetachableRun(run);
            Volatile.Write(ref detachableRun, runLifetime);
            activationFrameOwner.AbandonRun = runLifetime.Detach;
            using var cancellationRegistration = cancellationToken.Register(
                static state => _ = CancelStreamingRunAsync((StreamingRun)state!), run);
            // Decision 0070 (abandon limits): a host cancel is an abandonable stop even when no executor ever reports it,
            // because a token-ignoring executor settles nothing. Only the caller's token counts (a collaboration timeout
            // keeps its own failure), only a production Sequence (or the internal body-local barrier seam, Decision 0070
            // slice (b) increment 6) has outputs to abandon, and only a configured grace changes behavior.
            using var hostCancelGraceRegistration = (sequencePlan is not null || bodyLocalSequenceBarrier is not null) &&
                SequenceAbandonGrace is not null
                ? callerCancellationToken.Register(StartAbandonGrace)
                : default;
            GraphMessage? output = null;
            GraphMessage? activationBreakOutput = null;
            if (useSegmentedRunLoop)
                // Decision 0081 increment 2: a SEPARATE segment loop, selected only by a latent Wait (or the test seam). The
                // post-loop invariants below stay one shared copy that runs once after the final segment.
                (output, activationBreakOutput) = await ConsumeSegmentsAsync(run, observationCts.Token, cancellationToken, latentRuntime);
            else
            await foreach (var evt in run.WatchStreamAsync(observationCts.Token))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (evt is WorkflowErrorEvent error)
                    throw new InvalidOperationException("Agent Framework execution failed.", error.Exception);
                if (evt is ExecutorFailedEvent failed)
                    throw new InvalidOperationException($"Executor {failed.ExecutorId} failed.", failed.Data);
                if (evt is WorkflowOutputEvent result && result.Data is GraphMessage message)
                {
                    if (message.ActivationBreakRequest is not null)
                        activationBreakOutput = message;
                    else if (activationBreakOutput is null)
                        output = message;
                }
            }
            // A detached Break drain failure ends the stream without output: report it, not a missing output.
            if (activationFrameOwner.BreakDrainFailure is { } breakDrainFailure) throw breakDrainFailure;
            // The framework may finish its event stream normally when the execution token is cancelled.
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref abandonedByGrace) != 0) throw new OperationCanceledException(observationCts.Token);
            output = activationBreakOutput ?? output;
            if (output is null) throw new InvalidOperationException("The workflow produced no output.");
            dispatchAdmissionOwner?.EnsureQuiescent();
            if (gate is not null) await gate.WaitForBoundaryAsync(null, null, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (output.ActivationBreakRequest is { } activationBreak)
            {
                if (captureActivationBreak is null)
                    throw new InvalidOperationException("An activation Break reached an execution path without a VAW coordinator.");
                if (activationFrame is not null)
                    await activationFrameOwner.CancelPendingParallelJoinsAsync(
                        activationFrame.ScopeId, revision.Definition);
                captureActivationBreak(activationBreak);
                return new(null, false, HasOutput: false);
            }
            if (output.FailureSignal)
            {
                if (emitRunLifecycle)
                    await Emit(ExecutionEventKinds.Failed, output.SourceNode, data: "Workflow ended at a failure termination.");
                return new(null, true, true, HasOutput: false);
            }
            if (output.TerminationSignal)
            {
                activationLedger.ThrowIfActive();
                if (emitRunLifecycle) await Emit(ExecutionEventKinds.Terminated, output.SourceNode);
                return new(null, true, HasOutput: false);
            }
            activationLedger.ThrowIfActive();
            if (emitRunLifecycle) await Emit(ExecutionEventKinds.Completed, data: output.Text);
            return new(output.Text, false, HasOutput: true);
        }
        catch (Exception) when (Volatile.Read(ref abandonedByGrace) != 0)
        {
            if (activationFrameOwner.HasUncertainRootEventRecorder) throw;
            // The Sequence recorded its unreported outputs as abandoned; the executors may still be running, so
            // the run's real outcome is unknown, even when the host also cancelled: a cancelled root would claim
            // more than is known. Late events from them are dropped once the terminal is recorded.
            if (emitRunLifecycle)
                await Emit(ExecutionEventKinds.OutcomeUnknown,
                    data: "Workflow execution was abandoned after its cancel grace elapsed.");
            activationFrameOwner.CloseLateEvents();
            return new(null, true, Failed: true, OutcomeUnknown: true, HasOutput: false);
        }
        // A latent run stopped by its host is a cancel outcome even while the host token is not yet cancelled (see LatentRunStoppedException).
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested || exception is LatentRunStoppedException)
        {
            if (activationFrameOwner.HasUncertainRootEventRecorder) throw;
            if (rootCoordinatorProof is not null)
            {
                if (emitRunLifecycle) await Emit(ExecutionEventKinds.Cancelled);
                return new(null, false, Cancelled: true, HasOutput: false);
            }
            // The framework has stopped, so no live executor can still settle; close any output that never reported.
            if (abandonUnsettledSequenceOutputs is not null) await abandonUnsettledSequenceOutputs();
            dispatchAdmissionOwner?.RevokeUnstarted();
            if (collaborationRuntime?.IsTimedOut == true && !callerCancellationToken.IsCancellationRequested)
            {
                if (collaborationRuntime is not null) await collaborationRuntime.AbortAsync("The collaboration region timed out.");
                await Emit(ExecutionEventKinds.Failed, data: "Workflow execution failed.");
                throw new TimeoutException("The collaboration region timeout elapsed.");
            }
            if (collaborationRuntime is not null) await collaborationRuntime.AbortAsync("Workflow execution was cancelled.");
            if (emitRunLifecycle) await Emit(ExecutionEventKinds.Cancelled);
            throw;
        }
        catch (Exception exception)
        {
            if (activationFrameOwner.HasUncertainRootEventRecorder) throw;
            // The framework has stopped, so no live executor can still settle; close any output that never reported.
            if (abandonUnsettledSequenceOutputs is not null) await abandonUnsettledSequenceOutputs();
            dispatchAdmissionOwner?.RevokeUnstarted();
            if (allowOutcomeUnknown && IsOutcomeUnknownException(exception))
            {
                if (emitRunLifecycle)
                    await Emit(ExecutionEventKinds.OutcomeUnknown, data: "Workflow execution ended with an unresolved external outcome.");
                return new(null, true, Failed: true, OutcomeUnknown: true, HasOutput: false);
            }
            if (collaborationRuntime is not null) await collaborationRuntime.AbortAsync("A collaboration member or workflow node failed.");
            // Do not copy arbitrary exception messages or provider internals into captured payloads.
            if (emitRunLifecycle)
                await Emit(ExecutionEventKinds.Failed, data: FindWorkflowLoopBudgetFailure(exception)?.Message ??
                    "Workflow execution failed.");
            throw;
        }
        finally
        {
            // A run that ended before the grace elapsed must not leave its abandon timer running.
            graceCts.Cancel();
        }
    }

    /// <summary>
    /// Disposes a streaming run, or, once detached, lets disposal and cancellation finish in the background. Agent
    /// Framework 1.26.0 blocks both while an executor ignores its token, so abandoning a run must not await them.
    /// </summary>
    private sealed class DetachableRun(StreamingRun run) : IAsyncDisposable
    {
        private readonly TaskCompletionSource detachSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int detached;

        public void Detach()
        {
            if (Interlocked.Exchange(ref detached, 1) != 0) return;
            _ = CancelStreamingRunAsync(run);
            detachSignal.TrySetResult();
        }

        /// <summary>
        /// Disposes the run. Disposal can already be blocked on a running executor when the abandon timer fires, so it
        /// races the detach signal: once detached, disposal finishes in the background and its fault is ignored.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            var disposal = run.DisposeAsync().AsTask();
            if (Volatile.Read(ref detached) == 0 && await Task.WhenAny(disposal, detachSignal.Task) == disposal)
            {
                await disposal;
                return;
            }
            _ = disposal.ContinueWith(static task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private int segmentedRunLoopEntries;

    /// <summary>Test seam (Decision 0081 increment 2): forces the segmented run loop for a run with no latent Wait.</summary>
    /// <remarks>
    /// Marked obsolete on purpose: the project treats warnings as errors, so any production host (Hosting has InternalsVisibleTo) that
    /// reaches for this seam fails to compile unless it suppresses CS0618 deliberately. Only this runner and the parity tests do.
    /// </remarks>
    [Obsolete("Test-only seam (Decision 0081 increment 2b): never set by production host code.")]
    internal bool ForceSegmentedRunLoop { get; init; }

    /// <summary>How many times this runner entered the segmented run loop. Zero unless a latent Wait or the seam selected it.</summary>
    [Obsolete("Test-only seam (Decision 0081 increment 2b): never read by production host code.")]
    internal int SegmentedRunLoopEntries => Volatile.Read(ref segmentedRunLoopEntries);

    /// <summary>
    /// Whether the definition, or a pinned child it calls, holds a latent Wait (<c>WaitConfiguration.Mode == "latent"</c>, Decision 0081).
    /// Validation refuses a latent Wait until increment 3, so in production the segmented loop is still unreachable.
    /// </summary>
    internal static bool HasLatentWait(WorkflowDefinition definition) => WorkflowLatentWaits.MayContain(definition);

    private LatentWaitScan latentWaitScan = new();

    /// <summary>Scan shared with child runners so a root run evaluates the latent-Wait closure once (Decision 0081 increment 2b).</summary>
    internal LatentWaitScan SharedLatentWaitScan { get => latentWaitScan; init => latentWaitScan = value; }

    /// <summary>
    /// Per-root-run memo of <see cref="HasLatentWait"/>, keyed by definition identity (a revision's definition is one stable instance, and a
    /// For Each body re-runs the same one). A definition whose closure is clear proves every pinned child clear too, so a child run is seeded
    /// instead of analysed again. A throwing analysis is not memoised.
    /// </summary>
    internal sealed class LatentWaitScan
    {
        private readonly ConcurrentDictionary<WorkflowDefinition, bool> results = new(ReferenceEqualityComparer.Instance);

        private int evaluations;

        /// <summary>How many closure analyses this scan (and so one root run with its children and iterations) performed.</summary>
        public int Evaluations => Volatile.Read(ref evaluations);

        /// <summary>Test seam: runs synchronously just before each analysis, so a test can prove the analysis precedes the run's start.</summary>
        internal Action<WorkflowDefinition>? BeforeEvaluate { get; init; }

        public bool MayContain(WorkflowDefinition definition)
        {
            if (results.TryGetValue(definition, out var known)) return known;
            Interlocked.Increment(ref evaluations);
            BeforeEvaluate?.Invoke(definition);
            return results.GetOrAdd(definition, HasLatentWait(definition));
        }

        /// <summary>Records that a child pinned in a clear parent is clear (the parent's closure already covered it).</summary>
        public void SeedChild(WorkflowDefinition parent, WorkflowDefinition child)
        {
            if (results.TryGetValue(parent, out var parentMay) && !parentMay) results[child] = false;
        }
    }

    /// <summary>
    /// Consumes the run's event stream as segments. With nothing parked there is exactly one segment, so this is the same
    /// event handling as the default loop; increment 3 adds parked Waits that start further segments. It returns the
    /// selected outputs and leaves every post-stream invariant to the caller, which runs them once after the final segment.
    /// </summary>
    private async Task<(GraphMessage? Output, GraphMessage? ActivationBreakOutput)> ConsumeSegmentsAsync(
        StreamingRun run, CancellationToken observationToken, CancellationToken cancellationToken, LatentWaitRuntime? latent = null)
    {
        Interlocked.Increment(ref segmentedRunLoopEntries);
        if (latent is not null)
            // Decision 0081 increment 3 (c1 halt-then-send): one stream per halt; the loop claims due waits and sends only after a quiescent halt.
            return await ConsumeLatentSegmentsAsync(latent,
                () => run.WatchStreamAsync(blockOnPendingRequest: false, observationToken),
                async () => await run.GetStatusAsync(), response => run.SendResponseAsync(response), observationToken, cancellationToken);
        return await ConsumeSegmentEventsAsync(run.WatchStreamAsync(observationToken), cancellationToken);
    }

    /// <summary>The segment loop's event handling over any event source. Internal so tests can drive it with a scripted stream.</summary>
    internal static async Task<(GraphMessage? Output, GraphMessage? ActivationBreakOutput)> ConsumeSegmentEventsAsync(
        IAsyncEnumerable<WorkflowEvent> events, CancellationToken cancellationToken, Action<WorkflowEvent>? observe = null)
    {
        GraphMessage? output = null;
        GraphMessage? activationBreakOutput = null;
        await foreach (var evt in events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            observe?.Invoke(evt);
            if (evt is WorkflowErrorEvent error)
                throw new InvalidOperationException("Agent Framework execution failed.", error.Exception);
            if (evt is ExecutorFailedEvent failed)
                throw new InvalidOperationException($"Executor {failed.ExecutorId} failed.", failed.Data);
            if (evt is WorkflowOutputEvent result && result.Data is GraphMessage message)
            {
                if (message.ActivationBreakRequest is not null)
                    activationBreakOutput = message;
                else if (activationBreakOutput is null)
                    output = message;
            }
        }
        return (output, activationBreakOutput);
    }

    private static async Task CancelStreamingRunAsync(StreamingRun run)
    {
        try { await run.CancelRunAsync(); }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private static bool IsCapabilityDeniedException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is ToolAccessDeniedException)
                return true;
        return false;
    }

    private static bool IsOutcomeUnknownException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is ToolInvocationException { Disposition: ToolInvocationFailureDisposition.OutcomeUnknown })
                return true;
        return false;
    }

    private static TimeSpan? ResolveCollaborationTimeout(ParallelCollaborationRegion? region,
        ParallelCollaborationRuntimeOptions? options)
    {
        if (region is null) return null;
        var timeout = region.TimeoutSeconds is { } seconds
            ? TimeSpan.FromSeconds(seconds)
            : options?.DefaultTimeout;
        if (timeout is null || timeout.Value <= TimeSpan.Zero || timeout.Value == Timeout.InfiniteTimeSpan)
            throw new InvalidOperationException("A collaborative parallel region requires a positive workflow timeout or a finite host default timeout.");
        return timeout;
    }

    private static void ValidateStaticForkBreakProofTopology(WorkflowDefinition definition,
        IReadOnlySet<string> breakNodeIds)
    {
        var forks = definition.Nodes.Where(entry => entry.Value.Type == NodeTypes.ParallelFork).ToArray();
        if (forks.Length != 1 || forks[0].Value.ParallelFork is not { } fork)
            throw new NotSupportedException("This production Break proof supports one static fork.");

        var edges = definition.ExecutionConnections?.Values ?? [];
        var dataEdges = definition.Connections.Values;
        var joinId = (string?)null;
        var visitedNodes = new HashSet<string>(StringComparer.Ordinal);
        var visitedBreaks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var branch in fork.Branches)
        {
            var currentNodeId = edges.SingleOrDefault(edge => edge.Source.NodeId == branch.AnchorNodeId &&
                edge.Source.PortId == "then")?.Target.NodeId;
            if (currentNodeId is null)
                throw new NotSupportedException("Each static fork branch must have one connected path to its matching join.");

            var branchPath = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                if (!definition.Nodes.TryGetValue(currentNodeId, out var current) ||
                    !branchPath.Add(currentNodeId) || !visitedNodes.Add(currentNodeId))
                    throw new NotSupportedException("Static fork Break paths must be acyclic and disjoint.");

                if (!breakNodeIds.Contains(currentNodeId) && current.Type is not (NodeTypes.Agent or NodeTypes.McpTool))
                    throw new NotSupportedException("Static fork Break paths support only Agent and MCP steps.");

                var outgoing = edges.Where(edge => edge.Source.NodeId == currentNodeId).ToArray();
                if (outgoing.Length != 1)
                    throw new NotSupportedException("Each node on a static fork Break path must have exactly one execution output.");

                var exit = outgoing[0];
                if (!definition.Nodes.TryGetValue(exit.Target.NodeId, out var target))
                    throw new NotSupportedException("Static fork Break paths must remain inside the workflow graph.");
                if (target.Type == NodeTypes.ParallelJoin)
                {
                    if (exit.Target.PortId != $"branch.{branch.Id}" ||
                        target.ParallelJoin?.ForkNodeId != forks[0].Key ||
                        breakNodeIds.Contains(currentNodeId) && exit.Source.PortId != "out")
                        throw new NotSupportedException("Each static fork branch must end at its matching join input.");
                    if (joinId is not null && joinId != exit.Target.NodeId)
                        throw new NotSupportedException("All static fork branches must use the same join.");
                    joinId = exit.Target.NodeId;
                    if (breakNodeIds.Contains(currentNodeId)) visitedBreaks.Add(currentNodeId);
                    if (breakNodeIds.Contains(currentNodeId))
                    {
                        var breakInputs = dataEdges.Where(edge => edge.Target.NodeId == currentNodeId).ToArray();
                        if (breakInputs.Length > 1 || breakInputs.Any(edge => edge.Target.PortId != "in" ||
                            edge.Source.PortId != "out" ||
                            edge.Source.NodeId != definition.EntryNodeId && !branchPath.Contains(edge.Source.NodeId)))
                            throw new NotSupportedException("A static fork Break input must come from the workflow input or its own branch path.");
                    }
                    break;
                }

                if (breakNodeIds.Contains(currentNodeId))
                    throw new NotSupportedException("A proof Break must be the final node on its static fork branch.");
                currentNodeId = exit.Target.NodeId;
            }
        }

        if (!visitedBreaks.SetEquals(breakNodeIds))
            throw new NotSupportedException("Every proof Break must be on a static fork path and terminate at its matching join.");
    }

    private Workflow BuildWorkflow(Guid runId, WorkflowRevision revision, string input,
        IReadOnlyDictionary<string, string>? parameters,
        Func<string, string?, Guid?, string?, string?, ValueTask> emit, IWorkflowExecutionGate? gate,
        WorkflowRevision rootRevision, ImmutableArray<WorkflowApprovalScope> workflowPath, WorkflowVariableStore? variableStore = null) =>
        BuildWorkflow(runId, revision, input, parameters, (kind, node, invocation, connection, data, _) => emit(kind, node, invocation, connection, data), gate, rootRevision, workflowPath, null, variableStore, null);

    private Workflow BuildWorkflow(Guid runId, WorkflowRevision revision, string input,
        IReadOnlyDictionary<string, string>? parameters,
        Func<string, string?, Guid?, string?, string?, string?, ValueTask> emit, IWorkflowExecutionGate? gate,
        WorkflowRevision rootRevision, ImmutableArray<WorkflowApprovalScope> workflowPath,
        ParallelCollaborationRuntime? collaborationRuntime = null, WorkflowVariableStore? variableStore = null,
        CheckpointBoundaryTracker? boundaryTracker = null,
        Func<string, CancellationToken, ValueTask>? afterNodeStarted = null,
        StructuredActivationFrame? activationFrame = null,
        IReadOnlySet<string>? proofBreakNodeIds = null,
        StructuredActivationGraphPlan? activationGraphPlan = null,
        StructuredActivationFrameOwner? activationFrameOwner = null,
        ArrayIterationFeedbackProof? arrayIterationFeedbackProof = null,
        WorkflowDispatchAdmissionOwner? dispatchAdmissionOwner = null,
        ForEachCheckpointState? restoredForEach = null,
        Action<IReadOnlyDictionary<string, Executor<GraphMessage, GraphMessage>>>? observeExecutors = null,
        LoopFeedbackSequenceBarrierProof? bodyLocalSequenceBarrier = null,
        Action<Func<ValueTask>>? registerAbandonUnsettledSequenceOutputs = null,
        Action<Func<ValueTask>>? registerAbandonSequenceOutputsAfterGrace = null,
        Action? sequenceAbandonableStop = null)
    {
        var definition = revision.Definition;
        var executionEdges = WorkflowSchemaVersions.UsesExplicitGraph(definition)
            ? definition.ExecutionConnections!.Values
            : definition.Connections.Values;
        activationFrameOwner ??= new StructuredActivationFrameOwner(activationGraphPlan, activationFrame,
            definition, variableStore?.ArrayEvidenceBudget);
        var dataEvaluator = WorkflowSchemaVersions.UsesExplicitGraph(definition)
            ? new ExplicitGraphDataEvaluator(definition, input, parameters, activationFrameOwner.EvidenceBudget)
            : null;
        // Decision 0070 slice (b) increment 3 (internal test seam only): route nodes resolve their continuation from the
        // body-local edge table, so a route's return is admitted to the Sequence collector, not the feedback pin.
        var barrierEdgeTable = bodyLocalSequenceBarrier is null ? null
            : SequenceDispatchEdgeTable.CreateBodyLocal(definition, bodyLocalSequenceBarrier);
        var barrierRouteNodes = bodyLocalSequenceBarrier?.RouteNodeIds.ToHashSet(StringComparer.Ordinal);
        var barrierRun = bodyLocalSequenceBarrier is null ? null
            : new BodyLocalSequenceBarrierRun(definition, bodyLocalSequenceBarrier, emit, activationFrameOwner,
                dispatchAdmissionOwner, gate, BodyLocalSequenceBarrierDeliveryProbe, sequenceAbandonableStop);
        // Decision 0070 slice (b) increment 6: the run closes every live pass invocation when it stops, so no invocation
        // lacks a terminal lifecycle event after a failure, cancellation or abandon.
        if (barrierRun is not null)
        {
            registerAbandonUnsettledSequenceOutputs?.Invoke(barrierRun.AbandonUnsettledAsync);
            registerAbandonSequenceOutputsAfterGrace?.Invoke(barrierRun.AbandonOutputsAsync);
        }
        var executors = definition.Nodes.ToDictionary(
            n => n.Key,
            n => (Executor<GraphMessage, GraphMessage>)new StringExecutor(n.Key, n.Value,
                runId, revision, parameters, tools, agents, dataEvaluator, variableStore, emit, gate, null,
                rootRevision, workflowPath, collaborationOptions, collaborationRuntime,
                // A barrier route reports its own failure or cancellation to its pass's Sequence invocation.
                barrierRouteNodes?.Contains(n.Key) == true ? barrierRun!.RecordRouteTerminalAsync : null, boundaryTracker,
                timeProvider: clock,
                waitScopePrefix: waitScopePrefix,
                waitCallInvocationId: waitCallInvocationId,
                latentWaitScan: latentWaitScan,
                afterNodeStarted: afterNodeStarted,
                activationBreakNode: proofBreakNodeIds?.Contains(n.Key) == true,
                proofBreakNodeIds: proofBreakNodeIds,
                variableEvidenceUsesActivationScope: false,
                activationFrameOwner: activationFrameOwner,
                arrayIterationFeedbackProof: arrayIterationFeedbackProof,
                dispatchAdmissionOwner: dispatchAdmissionOwner,
                dispatchTargetResolver: barrierRouteNodes?.Contains(n.Key) == true ? barrierEdgeTable!.TargetsFor : null,
                bodyLocalSequenceBarrier: bodyLocalSequenceBarrier,
                parallelJoinContinuationTarget: definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
                    n.Value.Type == NodeTypes.ParallelJoin
                    ? executionEdges.Single(edge => edge.Source.NodeId == n.Key && edge.Source.PortId == "then").Target.NodeId
                    : null));
        if (bodyLocalSequenceBarrier is not null && barrierRun is not null)
        {
            executors[bodyLocalSequenceBarrier.SequenceNodeId] = barrierRun.CreateSource();
            executors[SequenceDispatchEdgeTable.CollectorId] = barrierRun.CreateCollector();
        }
        observeExecutors?.Invoke(executors);
        if (restoredForEach is not null)
        {
            // Rehydrate what a native For Each checkpoint cannot carry: the executor-instance items and the
            // pass frame's item/index runtime outputs, keyed by the frame id inside the native in-flight message.
            if (!executors.TryGetValue(restoredForEach.ForEachNodeId, out var restoredExecutor) ||
                restoredExecutor is not StringExecutor restoredForEachExecutor)
                throw new InvalidOperationException("The For Each checkpoint state names a node that is not a For each.");
            restoredForEachExecutor.RestoreForEach(restoredForEach);
        }
        if (collaborationRuntime is not null)
        {
            var region = collaborationRuntime.Region;
            AddRendezvous(region.RendezvousNodeId, ParallelCollaborationPhases.Phase1);
            if (region.SecondRendezvousNodeId is { } secondRendezvousId)
                AddRendezvous(secondRendezvousId, ParallelCollaborationPhases.Phase2);

            void AddRendezvous(string rendezvousId, string phase)
            {
                var arrivals = definition.ExecutionConnections!.Values
                    .Where(edge => edge.Target.NodeId == rendezvousId)
                    .ToDictionary(edge => edge.Target.PortId["branch.".Length..], edge => edge.Source.NodeId, StringComparer.Ordinal);
                var destinations = definition.ExecutionConnections!.Values
                    .Where(edge => edge.Source.NodeId == rendezvousId)
                    .ToDictionary(edge => edge.Source.PortId["branch.".Length..], edge => edge.Target.NodeId, StringComparer.Ordinal);
                executors[rendezvousId] = new ParallelCollaborationRendezvousExecutor(
                    rendezvousId, phase, region, arrivals, destinations, emit, collaborationRuntime,
                    dispatchAdmissionOwner);
            }
        }
        var builder = new WorkflowBuilder(executors[definition.EntryNodeId]);
        var routeJoinArrivalsDirectly = definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph;
        foreach (var edge in executionEdges)
        {
            if (!routeJoinArrivalsDirectly && definition.Nodes[edge.Target.NodeId].Type == NodeTypes.ParallelJoin) continue;
            // The body-local edge table owns every edge leaving a barrier route (inside the route and its return).
            if (barrierRouteNodes?.Contains(edge.Source.NodeId) == true) continue;
            builder.AddEdge<GraphMessage>((ExecutorBinding)executors[edge.Source.NodeId], (ExecutorBinding)executors[edge.Target.NodeId], message =>
                message?.SourceNode == edge.Source.NodeId && message.SourcePort == edge.Source.PortId &&
                (message.ActivationFrame?.BreakScope.IsRequested != true ||
                    definition.Nodes[edge.Target.NodeId].Type == NodeTypes.ParallelBranch ||
                    definition.Nodes[edge.Source.NodeId].Type == NodeTypes.ParallelBranch));
        }
        foreach (var edge in barrierEdgeTable?.Edges ?? [])
            builder.AddEdge<GraphMessage>((ExecutorBinding)executors[edge.SourceId], (ExecutorBinding)executors[edge.TargetId],
                edge.Matches);
        foreach (var join in definition.Nodes.Where(entry => entry.Value.Type == NodeTypes.ParallelJoin && !routeJoinArrivalsDirectly))
        {
            var branchSources = executionEdges
                .Where(edge => edge.Target.NodeId == join.Key)
                .Select(edge => (ExecutorBinding)executors[edge.Source.NodeId]);
            builder.AddFanInBarrierEdge(branchSources, (ExecutorBinding)executors[join.Key]);
        }
        var outputId = definition.Nodes.Single(n => n.Value.Type == NodeTypes.Output).Key;
        foreach (var terminator in definition.Nodes.Where(n =>
                     (n.Value.Type is NodeTypes.Terminate or NodeTypes.WorkflowCall or NodeTypes.WorkflowInterfaceCall) &&
                     proofBreakNodeIds?.Contains(n.Key) != true))
            builder.AddEdge<GraphMessage>(executors[terminator.Key], executors[outputId], message =>
                message?.SourceNode == terminator.Key && message.SourcePort == "terminated" && message.TerminationSignal);
        foreach (var breakNodeId in proofBreakNodeIds ?? ImmutableHashSet<string>.Empty)
            builder.AddEdge<GraphMessage>(executors[breakNodeId], executors[outputId], message =>
                message?.SourceNode == breakNodeId &&
                message.ActivationBreakRequest?.SourceNodeId == breakNodeId);
        // A Break continues on its enclosing For each's completed edges; the message carries the owner as its source.
        foreach (var breakNode in definition.Nodes.Where(entry => entry.Value.Type == NodeTypes.Break))
        {
            var breakPlan = activationGraphPlan ?? activationFrameOwner.Plan;
            if (breakPlan is null || !breakPlan.OwningLoopByBodyNodeId.TryGetValue(breakNode.Key, out var ownerId)) continue;
            foreach (var completedEdge in executionEdges.Where(edge => edge.Source.NodeId == ownerId && edge.Source.PortId == "completed"))
                builder.AddEdge<GraphMessage>(executors[breakNode.Key], executors[completedEdge.Target.NodeId], message =>
                    message?.SourceNode == ownerId && message.SourcePort == "completed");
        }
        builder.WithOutputFrom(executors[outputId]);
        return builder.Build();
    }

    internal sealed record GraphMessage(string Text, string? SourceNode, string? SourcePort,
        WorkflowApprovalPermit? Approval = null, string DataType = "string", int LoopIteration = 0,
        bool TerminationSignal = false, bool FailureSignal = false,
        Guid? ParallelActivationId = null, string? ParallelBranchId = null, string? ParallelForkNodeId = null,
        ImmutableDictionary<string, ParallelForkLineageEntry>? ParallelForkLineage = null,
        string? CollaborationTargetBranchId = null, bool CollaborationTransition = false,
        SequenceMessageLineage? SequenceLineage = null, bool HasValue = true,
        StructuredActivationFrame? ActivationFrame = null,
        ParallelCollaborationRuntime? CollaborationRuntime = null,
        StructuredActivationBreakRequest? ActivationBreakRequest = null,
        SequenceAggregateCompletionSignal? SequenceAggregateCompletion = null,
        Guid? DispatchTicketId = null);

    private sealed record ArrayIterationFeedbackProof(string LoopNodeId, int ItemCount,
        string IndexParameterId);

    internal sealed record ParallelForkLineageEntry(string ForkNodeId, Guid? ActivationId, string? BranchId,
        string? ParentForkNodeId, Guid? ParentActivationId, string? ParentBranchId);

    internal sealed class ActivationAbortScope
    {
        private readonly object gate = new();
        private StructuredActivationBreakRequest? request;

        public bool IsRequested { get { lock (gate) return request is not null; } }

        public StructuredActivationBreakRequest? Request { get { lock (gate) return request; } }

        public bool TryRequest(StructuredActivationBreakRequest value)
        {
            lock (gate)
            {
                if (request is not null) return false;
                request = value;
                return true;
            }
        }

        public bool Matches(StructuredActivationBreakRequest value) =>
            Request == value;

        public T? TryAdmit<T>(Func<T?> admission) where T : class
        {
            ArgumentNullException.ThrowIfNull(admission);
            lock (gate) return request is null ? admission() : null;
        }
    }

    internal sealed record StructuredActivationFrame(Guid Id, StructuredActivationFrame? Parent,
        string LoopNodeId, int Index, string Item, ImmutableSortedDictionary<string, string> Parameters)
    {
        public string ItemDataType { get; init; } = WorkflowDataTypes.String;

        public ActivationAbortScope BreakScope { get; init; } = new();

        public string ScopeId => Parent is null
            ? $"{LoopNodeId}/{Index}"
            : $"{Parent.ScopeId}/{LoopNodeId}/{Index}";

        public ImmutableSortedDictionary<string, string> BindIteratorValues(WorkflowDefinition definition,
            string? itemParameterId, string indexParameterId, int? zeroBasedIndex = null)
        {
            ArgumentNullException.ThrowIfNull(definition);
            ArgumentException.ThrowIfNullOrWhiteSpace(indexParameterId);
            var parameters = Parameters.ToBuilder();
            if (itemParameterId is not null)
            {
                if (definition.Parameters is not { } declaredParameters ||
                    !declaredParameters.TryGetValue(itemParameterId, out var itemParameter) ||
                    (itemParameter.Type ?? WorkflowDataTypes.String) != ItemDataType)
                    throw new InvalidOperationException("The iterator item parameter must match the frame's declared element type.");
                parameters[itemParameterId] = Item;
            }
            if (definition.Parameters is not { } declaredIndexParameters ||
                !declaredIndexParameters.TryGetValue(indexParameterId, out var indexParameter) ||
                (indexParameter.Type ?? WorkflowDataTypes.String) != WorkflowDataTypes.Integer)
                throw new InvalidOperationException("The iterator index parameter must be a declared integer parameter.");
            parameters[indexParameterId] = (zeroBasedIndex ?? Index).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return WorkflowParameters.Resolve(definition, parameters.ToImmutable()) ??
                ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);
        }

        public StructuredActivationFrame NearestLoop()
        {
            for (StructuredActivationFrame? current = this; current is not null; current = current.Parent)
                if (!string.IsNullOrWhiteSpace(current.LoopNodeId)) return current;
            throw new InvalidOperationException("The activation is not inside an iterator.");
        }

        public StructuredActivationFrame? FindLoop(string loopNodeId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(loopNodeId);
            for (StructuredActivationFrame? current = this; current is not null; current = current.Parent)
                if (current.LoopNodeId == loopNodeId) return current;
            return null;
        }

        public StructuredActivationBreakSignal ConsumeNearestBreak(StructuredActivationBreakRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.SourceFrameId != Id || request.ScopeId != ScopeId)
                throw new InvalidOperationException("The Break request source does not match the active iterator frame.");
            return new(request.SourceNodeId, request.SourceFrameId, NearestLoop().Id, request.ScopeId);
        }

        public StructuredActivationFrame Enter(string loopNodeId, int index, string item,
            ImmutableSortedDictionary<string, string> parameters, string itemDataType = WorkflowDataTypes.String) =>
            new(Guid.NewGuid(), this, loopNodeId, index, item, parameters) { ItemDataType = itemDataType };
    }

    internal sealed partial class StructuredActivationFrameOwner : IDisposable
    {
        private readonly StructuredActivationGraphPlan? plan;
        private readonly StructuredActivationFrame? graphEntryFrame;
        private readonly ImmutableDictionary<string, int> loopIterationLimits;
        private readonly long maximumLoopActivations;
        private readonly WorkflowRunBudget runBudget;
        private readonly WorkflowRunReservation.Account reservationAccount;
        private readonly bool countLoopEvidenceEvents;
        private readonly string loopEvidenceScopePrefix;
        private SequencedExecutionEventWriter? eventWriter;
        private Func<ExecutionEvent, ValueTask>? rootEventRecorder;
        private ExecutionActivationLedger? activationLedger;
        private bool rootStarted;
        private bool rootTerminalRecorded;
        private int rootEventRecorderUncertain;

        public StructuredActivationFrameOwner(StructuredActivationGraphPlan? plan,
            StructuredActivationFrame? graphEntryFrame, WorkflowDefinition definition,
            WorkflowArrayEvidenceBudget? evidenceBudget = null, long graphActivationMultiplicity = 1,
            long? proofMaximumLoopActivations = null,
            WorkflowRunBudget? runBudget = null,
            bool countLoopEvidenceEvents = true,
            string loopEvidenceScopePrefix = "")
        {
            ArgumentOutOfRangeException.ThrowIfNegative(graphActivationMultiplicity);
            if (proofMaximumLoopActivations is { } proofMaximum)
                ArgumentOutOfRangeException.ThrowIfNegative(proofMaximum);
            this.plan = plan;
            this.graphEntryFrame = graphEntryFrame;
            this.runBudget = runBudget ?? new WorkflowRunBudget();
            this.countLoopEvidenceEvents = countLoopEvidenceEvents;
            this.loopEvidenceScopePrefix = loopEvidenceScopePrefix;
            loopIterationLimits = definition.Nodes
                .Where(entry => entry.Value?.Type == NodeTypes.ForEach ||
                    entry.Value?.Type == NodeTypes.Loop && entry.Value.Loop is not null)
                .ToImmutableDictionary(entry => entry.Key,
                    entry => entry.Value.Type == NodeTypes.ForEach ? WorkflowJsonArrayLimits.MaximumItems : entry.Value.Loop!.MaximumIterations,
                    StringComparer.Ordinal);
            var graphLoopBound = ComputeMaximumLoopActivations(plan, loopIterationLimits);
            var derivedMaximum = plan is null ? graphLoopBound :
                MultiplyWithinLongLimit(graphLoopBound, graphActivationMultiplicity);
            if (proofMaximumLoopActivations is { } proofLimit && proofLimit > derivedMaximum)
                throw new ArgumentOutOfRangeException(nameof(proofMaximumLoopActivations),
                    "A proof allowance may reduce, but cannot exceed, the graph-derived Loop activation bound.");
            maximumLoopActivations = proofMaximumLoopActivations ?? derivedMaximum;
            // The activation cap and the array-evidence byte cap are this owner's account on the run reservation, so
            // they are counted under the same lock as the run-wide pass, evidence-event and ticket pools.
            reservationAccount = this.runBudget.Reservation.CreateAccount(maximumLoopActivations,
                WorkflowArrayEvidenceBudget.MaximumAggregateBytes);
            EvidenceBudget = evidenceBudget ?? new WorkflowArrayEvidenceBudget(this.runBudget.Reservation, reservationAccount);
        }

        public StructuredActivationGraphPlan? Plan => plan;
        public WorkflowArrayEvidenceBudget EvidenceBudget { get; }
        /// <summary>The run-level budget this owner draws from; child runs and the Sequence runtime inherit it.</summary>
        public WorkflowRunBudget RunBudget => runBudget;
        public string LoopEvidenceScopePrefix => loopEvidenceScopePrefix;
        public long MaximumLoopActivations => maximumLoopActivations;
        public long LoopActivations => runBudget.Reservation.ActivationsUsed(reservationAccount);
        public bool HasUncertainRootEventRecorder => Volatile.Read(ref rootEventRecorderUncertain) != 0;

        private int abandonRequested;

        /// <summary>True after an abandonable Sequence stop; a successor body pass is then refused.</summary>
        public bool AbandonRequested => Volatile.Read(ref abandonRequested) != 0;

        /// <summary>Records the abandonable-stop signal (Decision 0070 order item 3). Idempotent.</summary>
        public void MarkAbandonRequested() => Interlocked.Exchange(ref abandonRequested, 1);

        public void MarkRootEventRecorderUncertain() => Interlocked.Exchange(ref rootEventRecorderUncertain, 1);

        public void BindRootEventRecorder(Guid ownerRunId, Guid ownerRevisionId,
            Func<ExecutionEvent, ValueTask> recorder, ExecutionActivationLedger ledger, TimeProvider? timeProvider = null)
        {
            if (ownerRunId == Guid.Empty) throw new ArgumentException("A run ID is required.", nameof(ownerRunId));
            ArgumentNullException.ThrowIfNull(recorder);
            ArgumentNullException.ThrowIfNull(ledger);
            if (eventWriter is not null)
                throw new InvalidOperationException("The activation owner already has a root event recorder.");

            rootEventRecorder = recorder;
            activationLedger = ledger;
            eventWriter = new SequencedExecutionEventWriter(ownerRunId, ownerRevisionId, AcceptEventAsync, ledger, timeProvider);
        }

        private WorkflowDispatchAdmissionOwner? admissionOwner;

        /// <summary>Links this frame owner to the run's admission owner so frame completion can require settled work.</summary>
        public void BindAdmissionOwner(WorkflowDispatchAdmissionOwner? owner)
        {
            admissionOwner = owner;
            // Decision 0070 slice (b) increment 5: only a body-local barrier plan (internal seam) checks admission scopes.
            if (plan is { SequenceBarriersByLoopNodeId.Count: > 0 }) owner?.BindScopeAuthority(EnsureBarrierAdmissionScope);
        }

        /// <summary>
        /// Fails closed when work admitted in a frame's scope is still unsettled, ignoring the ticket the caller is
        /// processing. A frame completes, and its successor is admitted, only when its own admitted work has settled.
        /// </summary>
        public void EnsureFrameSettled(string? scopeId, Guid? exceptTicketId) =>
            admissionOwner?.EnsureScopeSettled(scopeId, exceptTicketId);

        /// <summary>
        /// How long a For each Break waits for its cancelled pass siblings to settle before failing the run
        /// (Decision 0070, waiting frame drain slice 3). Internal; tests shorten it.
        /// </summary>
        internal TimeSpan BreakDrainGrace { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Detaches the streaming run so a failure can end it. Agent Framework 1.26.0 blocks teardown while an executor
        /// ignores its token, so a Break whose sibling ignored cancellation past the grace must not wait for it.
        /// </summary>
        internal Action? AbandonRun { get; set; }

        /// <summary>The drain failure that detached the run; surfaced as the run's failure when the stream ends without output.</summary>
        internal Exception? BreakDrainFailure { get; set; }

        private int lateEventsClosed;

        /// <summary>Drops every later event; used once an abandoned run has recorded its terminal.</summary>
        public void CloseLateEvents() => Volatile.Write(ref lateEventsClosed, 1);

        private readonly object closedFrameSync = new();
        private ImmutableHashSet<string> closedFrames = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);

        /// <summary>
        /// Drops every later event recorded in <paramref name="scopeId"/> or any descendant scope (scope ids are
        /// path-like: "outer/2/inner/1" descends from "outer/2"). Events with no scope are never suppressed.
        /// </summary>
        public void CloseFrame(string scopeId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
            lock (closedFrameSync) closedFrames = closedFrames.Add(scopeId);
        }

        /// <summary>True when <paramref name="scopeId"/> is, or descends from, a closed frame scope.</summary>
        public bool IsFrameClosed(string? scopeId)
        {
            if (scopeId is null) return false;
            var closed = Volatile.Read(ref closedFrames);
            if (closed.IsEmpty) return false;
            if (closed.Contains(scopeId)) return true;
            for (var slash = scopeId.LastIndexOf('/'); slash > 0; slash = scopeId.LastIndexOf('/', slash - 1))
                if (closed.Contains(scopeId[..slash])) return true;
            return false;
        }

        public async ValueTask RecordEventAsync(string kind, string? nodeId = null, Guid? invocationId = null,
            string? connectionId = null, string? data = null, string? scopeId = null)
        {
            if (Volatile.Read(ref lateEventsClosed) != 0 || IsFrameClosed(scopeId)) return;
            var writer = eventWriter
                ?? throw new InvalidOperationException("The activation owner has no root event recorder.");
            await writer.RecordAsync(kind, nodeId, invocationId, scopeId, data, connectionId);
        }

        private async ValueTask AcceptEventAsync(ExecutionEvent executionEvent)
        {
            if (HasUncertainRootEventRecorder)
                throw new InvalidOperationException("The root event recorder is uncertain after a callback failure; reconcile persisted history before recording more events.");

            var isRootStart = executionEvent.NodeId is null && executionEvent.Kind == ExecutionEventKinds.Started;
            var isRootTerminal = executionEvent.NodeId is null && executionEvent.Kind is
                (ExecutionEventKinds.Completed or ExecutionEventKinds.Failed or ExecutionEventKinds.Cancelled or
                    ExecutionEventKinds.Terminated or ExecutionEventKinds.OutcomeUnknown);
            if (rootTerminalRecorded)
                throw new InvalidOperationException("The root workflow lifecycle has already recorded a terminal event.");
            if (isRootStart && rootStarted)
                throw new InvalidOperationException("The root workflow lifecycle has already recorded its start event.");
            if (countLoopEvidenceEvents && !runBudget.EvidenceBudget.TryReserveEvidenceEvent(executionEvent.ScopeId))
                throw new LoopEvidenceBudgetExceededException(runBudget.EvidenceBudget.MaximumEvidenceEvents);

            await rootEventRecorder!(executionEvent);
            if (isRootStart) rootStarted = true;
            if (isRootTerminal) rootTerminalRecorded = true;
        }

        public async ValueTask CancelPendingParallelJoinsAsync(string scopeId, WorkflowDefinition definition)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
            ArgumentNullException.ThrowIfNull(definition);
            var pendingJoins = activationLedger!.Snapshot()
                .Where(activation => activation.ScopeId == scopeId &&
                    definition.Nodes.TryGetValue(activation.NodeId, out var node) &&
                    node.Type == NodeTypes.ParallelJoin)
                .ToArray();
            foreach (var join in pendingJoins)
                await RecordEventAsync(ExecutionEventKinds.NodeCancelled, join.NodeId, join.InvocationId,
                    data: "Parallel join cancelled because its iterator frame ended.", scopeId: scopeId);
        }

        /// <summary>
        /// Drains a For each pass for its Break (Decision 0070, waiting frame drain slice 3). When work admitted in the
        /// pass is unsettled (Fork siblings), it cancels the pass frame and waits for that work to settle, bounded by
        /// <see cref="BreakDrainGrace"/>. Each cancelled node records its own NodeCancelled before it settles, so those
        /// events precede any frame close. <paramref name="requestOnly"/> is the Boolean Branch that selects the Break:
        /// it runs in the same superstep as the siblings, so it waits only for work that already started; work whose
        /// message is delivered in the next superstep would never begin while the branch waits. The Break itself, in
        /// that next superstep, waits for everything and cancels the pass's pending Joins.
        /// </summary>
        internal async ValueTask DrainPassForBreakAsync(string nodeId, string scopeId, Guid? ownTicketId,
            WorkflowDefinition definition, bool requestOnly, CancellationToken cancellationToken)
        {
            var owner = admissionOwner;
            if (owner is not null && owner.HasUnsettledWork(scopeId, ownTicketId))
            {
                CancelFrame(scopeId);
                var settled = requestOnly
                    ? owner.WhenScopeStartedWorkSettledAsync(scopeId, ownTicketId, cancellationToken)
                    : owner.WhenScopeSettledAsync(scopeId, ownTicketId, cancellationToken);
                try { await settled.WaitAsync(BreakDrainGrace, cancellationToken); }
                catch (TimeoutException)
                {
                    throw new BreakDrainTimeoutException(nodeId, scopeId, BreakDrainGrace);
                }
            }
            if (requestOnly) return;
            // A Join that already received one branch never completes once its sibling broke out.
            if (activationLedger is not null) await CancelPendingParallelJoinsAsync(scopeId, definition);
            owner?.EnsureScopeSettled(scopeId, ownTicketId);
        }

        /// <summary>
        /// Re-arms <paramref name="scopeId"/> after a Break drained it: its next token is not cancelled. A top-level For
        /// each continues in its last pass frame's scope, so nodes after the Break must not see the drain's cancellation.
        /// Descendant scopes stay cancelled; they ended with the pass.
        /// </summary>
        internal void ResetFrameCancellation(string scopeId)
        {
            CancellationTokenSource? previous;
            lock (frameCancellationSync)
            {
                if (frameCancellationsDisposed) return;
                cancelledFrames.Remove(scopeId);
                if (!frameCancellations.Remove(scopeId, out previous)) return;
            }
            // Every holder of the old token has settled; dispose it with the owner like the others.
            lock (frameCancellationSync) retiredFrameCancellations.Add(previous);
        }

        private readonly List<CancellationTokenSource> retiredFrameCancellations = [];

        /// <summary>True when the pass frame (or an ancestor) was cancelled, i.e. a Break cancelled work in it.</summary>
        internal bool IsFrameCancelled(string scopeId)
        {
            lock (frameCancellationSync) return IsScopeOrAncestorCancelled(scopeId);
        }

        private readonly object frameCancellationSync = new();
        private readonly Dictionary<string, CancellationTokenSource> frameCancellations = new(StringComparer.Ordinal);
        private readonly HashSet<string> cancelledFrames = new(StringComparer.Ordinal);
        private bool frameCancellationsDisposed;

        /// <summary>
        /// Cancels the frame scope <paramref name="scopeId"/> and every descendant scope (scope ids are path-like:
        /// "outer/2/inner/1" descends from "outer/2", but "outer/20" does not). Parents and siblings are untouched.
        /// An unknown scope is remembered so frames created later under it start cancelled; after disposal this is a no-op.
        /// </summary>
        public void CancelFrame(string scopeId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
            CancellationTokenSource[] toCancel;
            lock (frameCancellationSync)
            {
                if (frameCancellationsDisposed) return;
                cancelledFrames.Add(scopeId);
                var prefix = scopeId + "/";
                toCancel = frameCancellations
                    .Where(entry => entry.Key == scopeId || entry.Key.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(entry => entry.Value).ToArray();
            }
            // Cancel outside the lock: registered callbacks run synchronously.
            foreach (var source in toCancel)
            {
                try { source.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        /// <summary>
        /// Returns the cooperative cancellation token for <paramref name="scopeId"/>, created lazily. It is already
        /// cancelled when the scope or an ancestor was cancelled; after disposal it is <see cref="CancellationToken.None"/>.
        /// Sources live until the owner is disposed at run end (frame counts are bounded by the loop activation budget).
        /// </summary>
        public CancellationToken GetFrameToken(string scopeId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
            lock (frameCancellationSync)
            {
                if (frameCancellationsDisposed) return CancellationToken.None;
                if (!frameCancellations.TryGetValue(scopeId, out var source))
                {
                    source = new CancellationTokenSource();
                    frameCancellations.Add(scopeId, source);
                    if (IsScopeOrAncestorCancelled(scopeId)) source.Cancel();
                }
                return source.Token;
            }
        }

        private bool IsScopeOrAncestorCancelled(string scopeId)
        {
            if (cancelledFrames.Count == 0) return false;
            if (cancelledFrames.Contains(scopeId)) return true;
            for (var slash = scopeId.LastIndexOf('/'); slash > 0; slash = scopeId.LastIndexOf('/', slash - 1))
                if (cancelledFrames.Contains(scopeId[..slash])) return true;
            return false;
        }

        public void Dispose()
        {
            CancellationTokenSource[] sources;
            lock (frameCancellationSync)
            {
                frameCancellationsDisposed = true;
                sources = [.. frameCancellations.Values, .. retiredFrameCancellations];
                frameCancellations.Clear();
                retiredFrameCancellations.Clear();
            }
            foreach (var source in sources) source.Dispose();
            eventWriter?.Dispose();
        }

        public WorkflowVariableStore CreateVariableStore(WorkflowDefinition definition) =>
            new(definition, EvidenceBudget);

        public StructuredActivationFrame? ResolveLoopParent(string loopNodeId,
            StructuredActivationFrame? activeFrame)
        {
            if (plan is null)
                return activeFrame is { } currentFrame && currentFrame.LoopNodeId == loopNodeId
                    ? currentFrame.Parent
                    : activeFrame;

            var region = plan.RegionsByLoopNodeId.GetValueOrDefault(loopNodeId)
                ?? throw new InvalidOperationException($"Loop '{loopNodeId}' has no compiled activation region.");
            if (region.ParentLoopNodeId is { } parentLoopNodeId)
                return activeFrame?.FindLoop(parentLoopNodeId)
                    ?? throw new InvalidOperationException($"Loop '{loopNodeId}' was activated without its owning loop frame '{parentLoopNodeId}'.");

            return activeFrame?.FindLoop(loopNodeId) is { } currentLoopFrame
                ? currentLoopFrame.Parent
                : activeFrame ?? graphEntryFrame;
        }

        /// <summary>
        /// Body passes one iteration draws from the run's pass pool. Decision 0070 slice (b) enablement review,
        /// increment 1 (option 1): the plan's charge, which is 1 for every production plan and 1 plus the Sequence
        /// outputs for the internal body-local barrier plan. Only a barrier plan, never built in production, charges more.
        /// </summary>
        private int ChargedPasses(string loopNodeId) =>
            plan is not null && plan.RegionsByLoopNodeId.ContainsKey(loopNodeId)
                ? plan.ChargedPassesPerIteration(loopNodeId)
                : 1;

        public StructuredActivationFrame CreateBodyPass(string loopNodeId, int iteration, int maximumIterations,
            string item, ImmutableSortedDictionary<string, string> parameters,
            StructuredActivationFrame? parentFrame, string itemDataType = WorkflowDataTypes.String)
        {
            if (loopIterationLimits.TryGetValue(loopNodeId, out var configuredLimit) &&
                configuredLimit != maximumIterations)
                throw new InvalidOperationException($"Loop '{loopNodeId}' activation limit differs from its compiled workflow definition.");
            if (iteration < 1 || iteration > maximumIterations)
                throw new InvalidOperationException($"Loop '{loopNodeId}' exceeded its configured iteration limit.");
            if (plan is not null && !plan.RegionsByLoopNodeId.ContainsKey(loopNodeId))
                throw new InvalidOperationException($"Loop '{loopNodeId}' has no compiled activation region.");

            if (AbandonRequested)
                throw new OperationCanceledException(
                    $"Loop '{loopNodeId}' will not admit pass {iteration} because the run requested an abandonable stop.");
            // One atomic draw: the activation and the body pass are taken together or not at all.
            if (!runBudget.Reservation.TryReserve(reservationAccount,
                    new WorkflowReservationRequest(Activations: 1, BodyPasses: ChargedPasses(loopNodeId)), out var outcome))
                throw outcome == WorkflowReservationOutcome.ActivationsExhausted
                    ? new StructuredActivationBudgetExceededException()
                    : new LoopBodyPassBudgetExceededException();
            var frame = new StructuredActivationFrame(Guid.NewGuid(), parentFrame, loopNodeId, iteration, item, parameters)
            {
                ItemDataType = itemDataType
            };
            var evidenceScope = string.IsNullOrEmpty(loopEvidenceScopePrefix)
                ? frame.ScopeId
                : $"{loopEvidenceScopePrefix}/{frame.ScopeId}";
            runBudget.EvidenceBudget.RegisterLoopScope(evidenceScope);
            TrackBarrierPass(frame);
            return frame;
        }

        /// <summary>
        /// Accounts for a body pass restored from a checkpoint the way <see cref="CreateBodyPass"/> accounts for a new one,
        /// so scope evidence budgets and pass limits behave the same after a resume.
        /// </summary>
        public void RegisterRestoredPass(StructuredActivationFrame frame)
        {
            if (!runBudget.Reservation.TryReserve(reservationAccount,
                    new WorkflowReservationRequest(Activations: 1, BodyPasses: ChargedPasses(frame.LoopNodeId),
                        ActivationsExemptFromAccountCap: true)))
                throw new LoopBodyPassBudgetExceededException();
            runBudget.EvidenceBudget.RegisterLoopScope(string.IsNullOrEmpty(loopEvidenceScopePrefix)
                ? frame.ScopeId : $"{loopEvidenceScopePrefix}/{frame.ScopeId}");
        }

        public StructuredActivationBreakSignal ConsumeBreak(StructuredActivationFrame activeFrame,
            StructuredActivationBreakRequest request)
        {
            var signal = activeFrame.ConsumeNearestBreak(request);
            if (plan is null) return signal;
            if (!plan.TargetLoopByBreakNodeId.TryGetValue(request.SourceNodeId, out var targetLoopNodeId))
                throw new InvalidOperationException($"Break '{request.SourceNodeId}' has no compiled loop target.");
            var expectedTarget = activeFrame.FindLoop(targetLoopNodeId)
                ?? throw new InvalidOperationException($"Break '{request.SourceNodeId}' is missing its compiled target loop frame '{targetLoopNodeId}'.");
            if (signal.TargetFrameId != expectedTarget.Id)
                throw new InvalidOperationException($"Break '{request.SourceNodeId}' resolved a frame that differs from its compiled loop target '{targetLoopNodeId}'.");
            return signal;
        }

        private static long ComputeMaximumLoopActivations(StructuredActivationGraphPlan? plan,
            ImmutableDictionary<string, int> iterationLimits)
        {
            if (plan is null) return long.MaxValue;
            var cache = new Dictionary<string, long>(StringComparer.Ordinal);
            long ActivationsFor(string loopNodeId, HashSet<string> active)
            {
                if (cache.TryGetValue(loopNodeId, out var cached)) return cached;
                if (!active.Add(loopNodeId) || !iterationLimits.TryGetValue(loopNodeId, out var iterations))
                    throw new InvalidOperationException($"Loop '{loopNodeId}' has an invalid compiled activation bound.");
                var parent = plan.RegionsByLoopNodeId[loopNodeId].ParentLoopNodeId;
                var multiplier = parent is null ? 1L : ActivationsFor(parent, active);
                active.Remove(loopNodeId);
                var count = multiplier > long.MaxValue / iterations ? long.MaxValue : multiplier * iterations;
                cache.Add(loopNodeId, count);
                return count;
            }

            long total = 0;
            foreach (var region in plan.LoopRegions)
            {
                var count = ActivationsFor(region.LoopNodeId, new(StringComparer.Ordinal));
                total = count > long.MaxValue - total ? long.MaxValue : total + count;
            }
            return total;
        }

        private static long MultiplyWithinLongLimit(long value, long multiplier) => multiplier == 0 ? 0
            : value > long.MaxValue / multiplier ? long.MaxValue
            : value * multiplier;
    }

    /// <summary>Private transport identity for a future Sequence activation; never authored or persisted.</summary>
    internal sealed record SequenceMessageLineage(Guid SequenceInvocationId, string SequenceNodeId,
        string OutputId, int Ordinal, Guid OutputActivationId, string ConnectionId, string? DescendantScopeId = null);

    private sealed class AgentRouteSelectionState(ImmutableArray<AgentExecutionRoute> routes)
    {
        private readonly object sync = new();
        private int proposals;
        private string? selectedRouteId;
        private string? invalidReason;

        public bool HasProposed { get { lock (sync) return proposals > 0; } }

        public bool Propose(string routeId)
        {
            lock (sync)
            {
                proposals++;
                if (proposals != 1) invalidReason = "The agent proposed more than one execution route.";
                else if (!routes.Any(route => route.Id == routeId)) invalidReason = "The agent proposed an undeclared execution route.";
                else selectedRouteId = routeId;
                return invalidReason is null;
            }
        }

        public string Commit()
        {
            lock (sync)
            {
                if (proposals == 0) invalidReason = "The agent did not select an execution route.";
                if (invalidReason is not null || selectedRouteId is null)
                    throw new InvalidOperationException($"{invalidReason ?? "The agent did not select exactly one execution route."} The provider must support function calling for routed agents.");
                return selectedRouteId;
            }
        }

        public string RejectionReason
        {
            get { lock (sync) return invalidReason ?? (proposals == 0 ? "No execution route was proposed." : "The proposed route was discarded because the agent did not complete successfully."); }
        }
    }

    private sealed record ExplicitGraphValue(string DataType, object Value);
    /// <summary>Boundary check of a shaped json Input (Decision 0082, P5): missing, extra or mistyped fields reject the run input.</summary>
    private static string RequireShape(string nodeId, NodeDefinition node, string input)
    {
        if (node.InputShape is { } shape && JsonObjectShapes.ValidateValue(shape, input) is { } problem)
            throw new GraphDataEvaluationException(nodeId, $"JSON input does not match its declared object shape: {problem}",
                new InvalidOperationException(problem));
        return input;
    }

    /// <summary>Boundary check and canonical spelling of a shaped json Output (Decision 0082 boundary extension): a value that does not fit fails the run here.</summary>
    private static string CanonicalizeShapedOutput(string nodeId, JsonObjectShape shape, string value)
    {
        if (!JsonObjectShapes.TryCanonicalize(shape, value, out var canonical, out var problem))
            throw new GraphDataEvaluationException(nodeId, $"JSON output does not match its declared object shape: {problem}",
                new InvalidOperationException(problem));
        return canonical;
    }

    private sealed class GraphDataEvaluationException(string nodeId, string message, Exception innerException)
        : InvalidOperationException(message, innerException)
    {
        public string NodeId { get; } = nodeId;
    }
    private sealed record EvaluatedDataValue(string NodeId, string PortId, string DataType, object Value, string? ConnectionId,
        object? FunctionEvidence = null);
    private sealed record DataInputEvaluation(ExplicitGraphValue Result, ImmutableArray<EvaluatedDataValue> Evaluations);
    private sealed record GraphFunctionAudit(string FunctionId, int Version, string ContentHash, string OutputId,
        IReadOnlyDictionary<string, object> Inputs, ImmutableArray<GraphFunctionValueEvidence> EvaluatedValues);

    internal sealed class ParallelCollaborationRuntime : IDisposable
    {
        private const int EventPayloadVersion = 1;
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private readonly Guid runId;
        private readonly Guid revisionId;
        private readonly TimeSpan effectiveTimeout;
        private readonly TimeProvider clock;
        private readonly Func<string, string?, Guid?, string?, string?, string?, ValueTask> emit;
        private readonly SemaphoreSlim stateAndEventGate = new(1, 1);
        private readonly CancellationTokenSource timeoutSignal = new();
        private readonly CancellationTokenSource lifetime = new();
        private ParallelCollaborationExchange? phase1Exchange;
        private ParallelCollaborationExchange? phase2Exchange;
        private ParallelCollaborationSnapshot? phase1Snapshot;
        private ParallelCollaborationSnapshot? phase2Snapshot;
        private readonly ParallelCollaborationBudget budget = new();
        private DateTimeOffset? deadline;
        private Task? timeoutTask;
        private bool abortRecorded;
        private string activePhase = ParallelCollaborationPhases.Phase1;

        public ParallelCollaborationRuntime(Guid runId, Guid revisionId, ParallelCollaborationRegion region,
            TimeSpan effectiveTimeout, Func<string, string?, Guid?, string?, string?, string?, ValueTask> emit,
            TimeProvider? timeProvider = null)
        {
            clock = timeProvider ?? TimeProvider.System;
            this.runId = runId;
            this.revisionId = revisionId;
            Region = region;
            this.effectiveTimeout = effectiveTimeout;
            this.emit = emit;
        }

        public ParallelCollaborationRegion Region { get; }
        public bool IsPhased => Region.SecondRendezvousNodeId is not null;
        public CancellationToken TimeoutToken => timeoutSignal.Token;
        public bool IsTimedOut => timeoutSignal.IsCancellationRequested;
        public Guid RegionInvocationId { get; private set; }

        public async ValueTask ActivateAsync(Guid invocationId)
        {
            await stateAndEventGate.WaitAsync(CancellationToken.None);
            try
            {
                if (phase1Exchange is not null) throw new InvalidOperationException("A collaborative region cannot be activated twice in one run.");
                RegionInvocationId = invocationId;
                deadline = clock.GetUtcNow().Add(effectiveTimeout);
                var branchIds = Region.Branches.Select(branch => branch.BranchId);
                phase1Exchange = new ParallelCollaborationExchange(runId, invocationId, branchIds, Region.ChannelIds, budget);
                if (IsPhased) phase2Exchange = new ParallelCollaborationExchange(runId, invocationId, branchIds, Region.ChannelIds, budget);
                timeoutTask = MonitorTimeoutAsync(effectiveTimeout, lifetime.Token);
                var eventData = IsPhased
                    ? JsonSerializer.Serialize(new
                    {
                        version = 2, revisionId, regionNodeId = Region.RendezvousNodeId,
                        secondRendezvousNodeId = Region.SecondRendezvousNodeId,
                        forkNodeId = Region.ForkNodeId, joinNodeId = Region.JoinNodeId,
                        regionInvocationId = invocationId, timeoutSeconds = effectiveTimeout.TotalSeconds,
                        deadline = deadline.Value
                    }, JsonOptions)
                    : JsonSerializer.Serialize(new
                    {
                        version = EventPayloadVersion, revisionId, regionNodeId = Region.RendezvousNodeId,
                        forkNodeId = Region.ForkNodeId, joinNodeId = Region.JoinNodeId,
                        regionInvocationId = invocationId, timeoutSeconds = effectiveTimeout.TotalSeconds,
                        deadline = deadline.Value
                    }, JsonOptions);
                await emit(ExecutionEventKinds.ParallelCollaborationRegionStarted, Region.RendezvousNodeId,
                    invocationId, "collaboration:region", eventData, null);
            }
            finally { stateAndEventGate.Release(); }
        }

        public async ValueTask<string> PublishAsync(string nodeId, string branchId, string phase, string channel,
            string content, Guid invocationId, CancellationToken cancellationToken)
        {
            await stateAndEventGate.WaitAsync(cancellationToken);
            try
            {
                RequireGrant(nodeId, branchId, phase, ParallelCollaborationRoles.Publish, channel);
                cancellationToken.ThrowIfCancellationRequested();
                var sent = RequireExchange(phase).Send(branchId, channel, content);
                var data = IsPhased
                    ? JsonSerializer.Serialize(new { version = 2, phase, regionInvocationId = RegionInvocationId, sent.Sequence, sent.BranchId, sent.Channel, sent.Content }, JsonOptions)
                    : JsonSerializer.Serialize(new { version = EventPayloadVersion, regionInvocationId = RegionInvocationId, sent.Sequence, sent.BranchId, sent.Channel, sent.Content }, JsonOptions);
                await emit(ExecutionEventKinds.ParallelCollaborationMessageSent, nodeId, invocationId,
                    channel, data, null);
                return data;
            }
            finally { stateAndEventGate.Release(); }
        }

        public async ValueTask<string> ReadAsync(string nodeId, string branchId, string phase, string channel,
            Guid invocationId, CancellationToken cancellationToken)
        {
            await stateAndEventGate.WaitAsync(cancellationToken);
            try
            {
                RequireGrant(nodeId, branchId, phase, ParallelCollaborationRoles.Read, channel);
                cancellationToken.ThrowIfCancellationRequested();
                var messages = RequireExchange(phase).ReadSnapshot(branchId, channel);
                var view = JsonSerializer.Serialize(messages, JsonOptions);
                var hash = Snapshot(phase)?.Sha256;
                var data = IsPhased
                    ? JsonSerializer.Serialize(new { version = 2, phase, regionInvocationId = RegionInvocationId, branchId, channel, snapshotSha256 = hash, viewJson = view }, JsonOptions)
                    : JsonSerializer.Serialize(new { version = EventPayloadVersion, regionInvocationId = RegionInvocationId, branchId, channel, snapshotSha256 = hash, viewJson = view }, JsonOptions);
                await emit(ExecutionEventKinds.ParallelCollaborationMessagesRead, nodeId, invocationId,
                    channel, data, null);
                return view;
            }
            finally { stateAndEventGate.Release(); }
        }

        public async ValueTask<ParallelCollaborationArrival> ArriveAsync(string phase, string rendezvousNodeId, string branchId, Guid invocationId,
            CancellationToken cancellationToken)
        {
            await stateAndEventGate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var arrival = RequireExchange(phase).Arrive(branchId);
                var arrivalData = IsPhased
                    ? JsonSerializer.Serialize(new { version = 2, phase, regionInvocationId = RegionInvocationId, branchId, arrival.ArrivedCount, arrival.ParticipantCount, arrival.Released }, JsonOptions)
                    : JsonSerializer.Serialize(new { version = EventPayloadVersion, regionInvocationId = RegionInvocationId, branchId, arrival.ArrivedCount, arrival.ParticipantCount, arrival.Released }, JsonOptions);
                await emit(ExecutionEventKinds.ParallelCollaborationArrival, rendezvousNodeId,
                    invocationId, $"collaboration:arrival:{branchId}", arrivalData, null);
                if (arrival.Released)
                {
                    var releasedSnapshot = arrival.Snapshot ?? throw new InvalidOperationException("The collaboration rendezvous released without a snapshot.");
                    if (phase == ParallelCollaborationPhases.Phase2) phase2Snapshot = releasedSnapshot;
                    else
                    {
                        phase1Snapshot = releasedSnapshot;
                        activePhase = ParallelCollaborationPhases.Phase2;
                    }
                    var releaseData = IsPhased
                        ? JsonSerializer.Serialize(new { version = 2, phase, regionNodeId = rendezvousNodeId, forkNodeId = Region.ForkNodeId, joinNodeId = Region.JoinNodeId,
                            regionInvocationId = RegionInvocationId, sha256 = releasedSnapshot.Sha256, utf8Bytes = releasedSnapshot.SerializedBytes, canonicalJson = releasedSnapshot.CanonicalJson }, JsonOptions)
                        : JsonSerializer.Serialize(new { version = EventPayloadVersion, regionNodeId = rendezvousNodeId, forkNodeId = Region.ForkNodeId, joinNodeId = Region.JoinNodeId,
                            regionInvocationId = RegionInvocationId, sha256 = releasedSnapshot.Sha256, utf8Bytes = releasedSnapshot.SerializedBytes, canonicalJson = releasedSnapshot.CanonicalJson }, JsonOptions);
                    await emit(ExecutionEventKinds.ParallelCollaborationReleased, rendezvousNodeId,
                        invocationId, "collaboration:snapshot", releaseData, null);
                }
                return arrival;
            }
            finally { stateAndEventGate.Release(); }
        }

        public async ValueTask AbortAsync(string reason)
        {
            await stateAndEventGate.WaitAsync(CancellationToken.None);
            try
            {
                if (abortRecorded || phase1Exchange is null) return;
                phase1Exchange.Abort(reason);
                phase2Exchange?.Abort(reason);
                abortRecorded = true;
                var data = IsPhased
                    ? JsonSerializer.Serialize(new
                    {
                        version = 2, phase = activePhase,
                        regionNodeId = activePhase == ParallelCollaborationPhases.Phase2 ? Region.SecondRendezvousNodeId : Region.RendezvousNodeId,
                        forkNodeId = Region.ForkNodeId, joinNodeId = Region.JoinNodeId,
                        regionInvocationId = RegionInvocationId, reason = phase1Exchange.AbortReason ?? reason,
                        released = phase1Snapshot is not null || phase2Snapshot is not null,
                        snapshotSha256 = phase2Snapshot?.Sha256 ?? phase1Snapshot?.Sha256,
                        releasedPhases = new[] { phase1Snapshot is null ? null : ParallelCollaborationPhases.Phase1,
                            phase2Snapshot is null ? null : ParallelCollaborationPhases.Phase2 }
                    }, JsonOptions)
                    : JsonSerializer.Serialize(new
                    {
                        version = EventPayloadVersion, regionNodeId = Region.RendezvousNodeId,
                        forkNodeId = Region.ForkNodeId, joinNodeId = Region.JoinNodeId,
                        regionInvocationId = RegionInvocationId, reason = phase1Exchange.AbortReason ?? reason,
                        released = phase1Snapshot is not null, snapshotSha256 = phase1Snapshot?.Sha256
                    }, JsonOptions);
                await emit(ExecutionEventKinds.ParallelCollaborationAborted, !IsPhased || activePhase == ParallelCollaborationPhases.Phase1
                        ? Region.RendezvousNodeId : Region.SecondRendezvousNodeId,
                    RegionInvocationId, "collaboration:abort", data, null);
            }
            finally { stateAndEventGate.Release(); }
        }

        private async Task MonitorTimeoutAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            try
            {
                var remaining = timeout;
                var maxDelay = TimeSpan.FromDays(1);
                while (remaining > TimeSpan.Zero)
                {
                    var delay = remaining < maxDelay ? remaining : maxDelay;
                    await Task.Delay(delay, clock, cancellationToken);
                    remaining -= delay;
                }
                await AbortAsync("The collaboration region timed out.");
                timeoutSignal.Cancel();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }

        private void RequireGrant(string nodeId, string branchId, string phase, string role, string channel)
        {
            var branch = Region.Branches.SingleOrDefault(item => item.BranchId == branchId);
            var grant = branch?.Agents.SingleOrDefault(item => item.AgentNodeId == nodeId && item.Phase == phase &&
                (!IsPhased || item.Role == role));
            if (grant is null || !grant.Channels.Contains(channel, StringComparer.Ordinal))
                throw new InvalidOperationException("The agent invocation has no collaboration grant for this branch, phase, and channel.");
        }

        private ParallelCollaborationExchange RequireExchange(string phase) => (phase == ParallelCollaborationPhases.Phase2
            ? phase2Exchange : phase1Exchange) ?? throw new InvalidOperationException("The collaboration region has not been activated by its fork.");

        private ParallelCollaborationSnapshot? Snapshot(string phase) => phase == ParallelCollaborationPhases.Phase2 ? phase2Snapshot : phase1Snapshot;

        public void Dispose()
        {
            lifetime.Cancel();
            try { timeoutTask?.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            timeoutSignal.Dispose();
            lifetime.Dispose();
            stateAndEventGate.Dispose();
        }
    }

    private sealed class ParallelCollaborationRendezvousExecutor : Executor<GraphMessage, GraphMessage>
    {
        private const string ExecutorPinPrefix = "branch.";
        private readonly string executorId;
        private readonly string phase;
        private readonly ParallelCollaborationRegion region;
        private readonly IReadOnlyDictionary<string, string> arrivalSources;
        private readonly IReadOnlyDictionary<string, string> branchDestinations;
        private readonly Func<string, string?, Guid?, string?, string?, string?, ValueTask> emit;
        private readonly ParallelCollaborationRuntime runtime;
        private readonly WorkflowDispatchAdmissionOwner? dispatchAdmissionOwner;
        private readonly object sync = new();
        private readonly Dictionary<string, GraphMessage> arrivals = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Guid> arrivalInvocations = new(StringComparer.Ordinal);

        public ParallelCollaborationRendezvousExecutor(string id, string phase, ParallelCollaborationRegion region,
            IReadOnlyDictionary<string, string> arrivalSources, IReadOnlyDictionary<string, string> branchDestinations,
            Func<string, string?, Guid?, string?, string?, string?, ValueTask> emit,
            ParallelCollaborationRuntime runtime, WorkflowDispatchAdmissionOwner? dispatchAdmissionOwner) : base(id, declareCrossRunShareable: true)
        {
            executorId = id;
            this.phase = phase;
            this.region = region;
            this.arrivalSources = arrivalSources;
            this.branchDestinations = branchDestinations;
            this.emit = emit;
            this.runtime = runtime;
            this.dispatchAdmissionOwner = dispatchAdmissionOwner;
        }

        public override async ValueTask<GraphMessage> HandleAsync(GraphMessage message, IWorkflowContext context,
            CancellationToken cancellationToken = default)
        {
            dispatchAdmissionOwner?.Begin(message.DispatchTicketId, executorId);
            var branchId = message.ParallelBranchId ?? throw new InvalidOperationException("A collaboration arrival has no stable branch ID.");
            if (!arrivalSources.TryGetValue(branchId, out var expectedSource) || message.SourceNode != expectedSource ||
                message.ParallelForkNodeId != region.ForkNodeId || message.ParallelActivationId != runtime.RegionInvocationId)
                throw new InvalidOperationException("The collaboration rendezvous received an unexpected branch message.");

            var invocationId = Guid.NewGuid();
            try
            {
                await emit(ExecutionEventKinds.NodeStarted, executorId, invocationId, null, "Waiting for every collaboration branch.", null);
                lock (sync)
                {
                    if (!arrivals.TryAdd(branchId, message)) throw new InvalidOperationException("A collaboration branch arrived more than once.");
                    arrivalInvocations.Add(branchId, invocationId);
                }
                var arrival = await runtime.ArriveAsync(phase, executorId, branchId, invocationId, cancellationToken);
                if (!arrival.Released)
                    return message with { SourceNode = executorId, SourcePort = "pending" };

                GraphMessage[] allArrivals;
                Guid[] allInvocations;
                lock (sync)
                {
                    allArrivals = region.Branches.Select(branch => arrivals[branch.BranchId]).ToArray();
                    allInvocations = region.Branches.Select(branch => arrivalInvocations[branch.BranchId]).ToArray();
                }
                foreach (var branch in region.Branches)
                {
                    if (!branchDestinations.TryGetValue(branch.BranchId, out var target))
                        throw new InvalidOperationException($"The collaboration branch '{branch.BranchId}' has no post-rendezvous route.");
                    var branchIndex = region.Branches.IndexOf(branch);
                    var source = allArrivals[branchIndex];
                    var continuation = source with
                    {
                        SourceNode = executorId,
                        SourcePort = $"{ExecutorPinPrefix}{branch.BranchId}",
                        CollaborationTargetBranchId = branch.BranchId,
                        CollaborationTransition = true,
                        DispatchTicketId = dispatchAdmissionOwner?.Admit(target)
                    };
                    try
                    {
                        await context.SendMessageAsync(continuation, target, cancellationToken);
                    }
                    catch
                    {
                        if (continuation.DispatchTicketId is { } ticketId) dispatchAdmissionOwner!.Revoke(ticketId);
                        throw;
                    }
                    await emit(ExecutionEventKinds.NodeCompleted, executorId, allInvocations[branchIndex],
                        $"collaboration:{branch.BranchId}", runtime.IsPhased ? $"The {phase} snapshot was released." : "The shared snapshot was released.", null);
                }
                return message with { SourceNode = executorId, SourcePort = "released" };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await emit(ExecutionEventKinds.NodeCancelled, executorId, invocationId, null, "Collaboration rendezvous cancelled.", null);
                throw;
            }
            catch
            {
                await emit(ExecutionEventKinds.NodeFailed, executorId, invocationId, null, "Collaboration rendezvous failed.", null);
                throw;
            }
            finally
            {
                dispatchAdmissionOwner?.Settle(message.DispatchTicketId, executorId);
            }
        }
    }

    /// <summary>Evaluates only bounded, pure explicit-graph data nodes in one activation context.</summary>
    private sealed class ExplicitGraphDataEvaluator
    {
        private readonly WorkflowDefinition definition;
        private readonly string input;
        private readonly IReadOnlyDictionary<string, string>? parameters;
        private readonly WorkflowArrayEvidenceBudget evidenceBudget;
        private int functionNodeVisits;
        private readonly AsyncLocal<StructuredActivationFrame?> activeFrame = new();
        private readonly ConcurrentDictionary<(Guid? FrameId, string NodeId, string PortId), GraphFunctionAudit> functionAudits = new();
        private readonly ConcurrentDictionary<(Guid? FrameId, string NodeId, string PortId), ExplicitGraphValue> runtimeValues = new();
        private readonly ConcurrentDictionary<(Guid? FrameId, string NodeId), GraphFunctionEvaluationBudget> functionValueBudgets = new();

        public ExplicitGraphDataEvaluator(WorkflowDefinition definition, string input,
            IReadOnlyDictionary<string, string>? parameters, WorkflowArrayEvidenceBudget? arrayEvidenceBudget = null)
        {
            this.definition = definition;
            this.input = input;
            this.parameters = parameters;
            evidenceBudget = arrayEvidenceBudget ?? new WorkflowArrayEvidenceBudget();
        }

        public WorkflowArrayEvidenceBudget EvidenceBudget => evidenceBudget;

        private string CurrentInput => activeFrame.Value?.Item ?? input;
        private IReadOnlyDictionary<string, string>? CurrentParameters => activeFrame.Value?.Parameters ?? parameters;

        public void SetRuntimeOutput(string nodeId, string portId, string dataType, object value,
            StructuredActivationFrame? frame = null) =>
            runtimeValues[((frame ?? activeFrame.Value)?.Id, nodeId, portId)] = new(dataType, value);

        public void PromoteRuntimeOutputs(StructuredActivationFrame? sourceFrame,
            StructuredActivationFrame? destinationFrame)
        {
            if (sourceFrame is null || sourceFrame.Id == destinationFrame?.Id) return;
            foreach (var (key, value) in runtimeValues.Where(pair => pair.Key.FrameId == sourceFrame.Id))
                runtimeValues[(destinationFrame?.Id, key.NodeId, key.PortId)] = value;
        }

        public void RecordEvidenceBudget(EvaluatedDataValue value)
        {
            if (!WorkflowDataTypes.IsArrayType(value.DataType)) return;
            try { evidenceBudget.Consume(value.DataType, value.Value); }
            catch (WorkflowArrayEvidenceBudgetExceededException exception)
            {
                throw new GraphDataEvaluationException(value.NodeId, exception.Message, exception);
            }
        }

        public IDisposable EnterActivation(StructuredActivationFrame? frame)
        {
            var previousFrame = activeFrame.Value;
            activeFrame.Value = frame ?? previousFrame;
            return new ActivationScope(() => activeFrame.Value = previousFrame);
        }

        private sealed class ActivationScope(Action restore) : IDisposable
        {
            private Action? restore = restore;
            public void Dispose() => Interlocked.Exchange(ref restore, null)?.Invoke();
        }

        public DataInputEvaluation ResolveInput(string nodeId, string inputPort,
            StructuredActivationFrame? frame = null, string? activeSourceNode = null, string? activeSourcePort = null)
        {
            if (definition.Nodes.TryGetValue(nodeId, out var node) && node.Type == NodeTypes.Merge &&
                activeSourceNode is not null && activeSourcePort is not null)
                return ResolveInputConnection(FindSelectedMergeInput(nodeId, activeSourceNode, activeSourcePort), frame);
            var edge = definition.Connections.Single(connection => connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == inputPort);
            return ResolveInputConnection(edge.Key, frame);
        }

        private string FindSelectedMergeInput(string mergeNodeId, string sourceNodeId, string sourceExecutionPort)
        {
            if (!definition.Nodes.TryGetValue(sourceNodeId, out var sourceNode))
                throw new InvalidOperationException("The active merge path source is unavailable.");
            var dataPort = sourceNode.Type == NodeTypes.Condition ? sourceExecutionPort : "out";
            var matches = new List<string>();
            FindMergeInputs(sourceNodeId, dataPort, mergeNodeId, new HashSet<(string NodeId, string PortId)>(), matches);
            return matches.Count == 1
                ? matches[0]
                : throw new InvalidOperationException("The active execution path does not identify exactly one merge data input.");
        }

        private void FindMergeInputs(string sourceNodeId, string sourcePort, string mergeNodeId,
            HashSet<(string NodeId, string PortId)> visited, List<string> matches)
        {
            if (!visited.Add((sourceNodeId, sourcePort))) return;
            foreach (var (connectionId, edge) in definition.Connections.Where(pair =>
                         pair.Value.Source.NodeId == sourceNodeId && pair.Value.Source.PortId == sourcePort))
            {
                if (edge.Target.NodeId == mergeNodeId)
                {
                    matches.Add(connectionId);
                    continue;
                }
                if (definition.Nodes.TryGetValue(edge.Target.NodeId, out var target) &&
                    target.Type is NodeTypes.Uppercase or NodeTypes.Reverse)
                    FindMergeInputs(edge.Target.NodeId, "out", mergeNodeId, visited, matches);
            }
        }

        public DataInputEvaluation ResolveInputConnection(string connectionId,
            StructuredActivationFrame? frame = null)
        {
            if (!definition.Connections.TryGetValue(connectionId, out var edge) || edge is null)
                throw new InvalidOperationException("The requested data connection is unavailable.");
            var previousFrame = activeFrame.Value;
            activeFrame.Value = frame ?? previousFrame;
            try
            {
                var evaluated = ImmutableArray.CreateBuilder<EvaluatedDataValue>();
                var cache = new Dictionary<(string NodeId, string PortId), ExplicitGraphValue>();
                var active = new HashSet<(string NodeId, string PortId)>();
                var value = ResolveOutput(edge.Source.NodeId, edge.Source.PortId, connectionId, evaluated, cache, active);
                return new(value, evaluated.ToImmutable());
            }
            finally
            {
                activeFrame.Value = previousFrame;
            }
        }

        private ExplicitGraphValue ResolveOutput(string nodeId, string outputPort,
            string? connectionId,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var key = (nodeId, outputPort);
            if (cache.TryGetValue(key, out var cached))
            {
                AddEvaluation(evaluated, new(nodeId, outputPort, cached.DataType, cached.Value, connectionId));
                return cached;
            }
            if (!active.Add(key)) throw new InvalidOperationException("Pure data evaluation encountered a cycle.");
            try
            {
                if (!definition.Nodes.TryGetValue(nodeId, out var node) || node is null)
                    throw new InvalidOperationException("Pure data source is unavailable.");
                // A For Each's item and index belong to its own pass frame; nested frames read them from that ancestor.
                var ownerFrame = activeFrame.Value;
                if (node.Type == NodeTypes.ForEach)
                    while (ownerFrame is not null && ownerFrame.LoopNodeId != nodeId) ownerFrame = ownerFrame.Parent;
                var activationKey = ((node.Type == NodeTypes.ForEach ? ownerFrame : activeFrame.Value)?.Id, nodeId, outputPort);
                if (runtimeValues.TryGetValue(activationKey, out var runtimeValue))
                {
                    cache.Add(key, runtimeValue);
                    AddEvaluation(evaluated, new(nodeId, outputPort, runtimeValue.DataType, runtimeValue.Value, connectionId));
                    return runtimeValue;
                }
                ExplicitGraphValue result;
                try
                {
                    result = node.Type switch
                    {
                    NodeTypes.Input when outputPort == "out" && definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
                        WorkflowDataTypes.TryGetArrayElementType(node.InputDataType, out var inputElementType) && inputElementType != WorkflowDataTypes.Json =>
                        new ExplicitGraphValue(WorkflowDataTypes.ArrayOf(inputElementType), ParseTypedArrayInput(nodeId, inputElementType, CurrentInput)),
                    NodeTypes.Input when outputPort == "out" && definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && node.InputDataType == WorkflowDataTypes.Json =>
                        new ExplicitGraphValue(WorkflowDataTypes.Json, ParseJson(RequireShape(nodeId, node, CurrentInput))),
                    NodeTypes.Input when outputPort == "out" => new ExplicitGraphValue("string", CurrentInput),
                    NodeTypes.TextTemplate when outputPort == "out" && definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph =>
                        new ExplicitGraphValue("string", PromptRendering.Render(node.TextTemplate!,
                            ResolveStringInput(nodeId, "in", evaluated, cache, active), CurrentParameters)),
                    NodeTypes.WorkflowValue when outputPort == "out" => ResolveParameter(node),
                    NodeTypes.StringConstant when outputPort == "out" => new ExplicitGraphValue("string", node.StringConstant!.Value),
                    NodeTypes.TextConcat when outputPort == "out" => new ExplicitGraphValue("string", Concatenate(nodeId, "left", "right", evaluated, cache, active)),
                    NodeTypes.Uppercase when outputPort == "out" => new ExplicitGraphValue("string", ResolveStringInput(nodeId, "in", evaluated, cache, active).ToUpperInvariant()),
                    NodeTypes.Reverse when outputPort == "out" => new ExplicitGraphValue("string", string.Concat(ResolveStringInput(nodeId, "in", evaluated, cache, active).EnumerateRunes().Reverse())),
                    NodeTypes.StringEquals when outputPort == "out" => new ExplicitGraphValue("boolean",
                        WorkflowPrimitiveValueEquality.AreEqual(WorkflowDataTypes.String,
                            ResolveStringInput(nodeId, "left", evaluated, cache, active),
                            ResolveStringInput(nodeId, "right", evaluated, cache, active))),
                    NodeTypes.IntegerConstant when outputPort == "out" => new ExplicitGraphValue("integer", node.IntegerConstant!.Value),
                    NodeTypes.NumberConstant when outputPort == "out" && node.NumberConstant is { Value: var value } && double.IsFinite(value) => new ExplicitGraphValue("number", value),
                    NodeTypes.NumberAdd when outputPort == "out" => new ExplicitGraphValue("number", AddNumbers(nodeId, evaluated, cache, active)),
                    NodeTypes.StringToInteger when outputPort == "out" => ConvertStringToInteger(nodeId, evaluated, cache, active),
                    NodeTypes.IntegerToString when outputPort == "out" => new ExplicitGraphValue(WorkflowDataTypes.String,
                        IntegerStringConversion.Format(ResolveIntegerInput(nodeId, "in", evaluated, cache, active))),
                    NodeTypes.IntegerAdd when outputPort == "out" => new ExplicitGraphValue("integer", AddIntegers(nodeId, evaluated, cache, active)),
                    NodeTypes.IntegerEquals when outputPort == "out" => new ExplicitGraphValue("boolean", IntegersEqual(nodeId, evaluated, cache, active)),
                    NodeTypes.BooleanConstant when outputPort == "out" => new ExplicitGraphValue("boolean",
                        node.BooleanConstant?.Value ?? throw new InvalidOperationException("The Boolean constant is not configured.")),
                    NodeTypes.BooleanNot when outputPort == "out" => new ExplicitGraphValue("boolean",
                        !ResolveBooleanInput(nodeId, "value", evaluated, cache, active)),
                    NodeTypes.JsonSelectString when outputPort == "out" => new ExplicitGraphValue("string",
                        StringExecutor.SelectJsonText(ResolveJsonInput(nodeId, "in", evaluated, cache, active), node.JsonPropertySelection!.Pointer)),
                    NodeTypes.JsonProject when outputPort == "out" => new ExplicitGraphValue("json",
                        ProjectJsonValue(nodeId, ResolveJsonInput(nodeId, "in", evaluated, cache, active), node.JsonProjection!)),
                    NodeTypes.JsonMerge when outputPort == "out" => new ExplicitGraphValue("json",
                        MergeJsonValue(nodeId,
                            ResolveJsonInput(nodeId, "left", evaluated, cache, active),
                            ResolveJsonInput(nodeId, "right", evaluated, cache, active))),
                    NodeTypes.JsonToArray when outputPort == "out" => ConvertJsonToArray(nodeId, evaluated, cache, active),
                    NodeTypes.ObjectGet when outputPort == "out" => GetObjectField(nodeId, node, evaluated, cache, active),
                    NodeTypes.ObjectMake when outputPort == "out" => MakeObject(nodeId, evaluated, cache, active),
                    NodeTypes.ArrayLiteral when outputPort == "out" => CreateArrayLiteral(nodeId),
                    NodeTypes.ArrayLength when outputPort == "out" => new ExplicitGraphValue(WorkflowDataTypes.Integer,
                        (long)ResolveArrayInput(nodeId, "in", node.ArrayElementType ?? WorkflowDataTypes.Json, evaluated, cache, active).GetArrayLength()),
                    NodeTypes.ArrayGet when outputPort == "item" => GetArrayItem(nodeId, node.ArrayElementType ?? WorkflowDataTypes.Json, evaluated, cache, active),
                    NodeTypes.ArrayAppend when outputPort == "out" => TransformArrayAppend(nodeId, node.ArrayElementType!, evaluated, cache, active),
                    NodeTypes.ArrayInsert when outputPort == "out" => TransformArrayIndexed(nodeId, node.ArrayElementType!, true, true, evaluated, cache, active),
                    NodeTypes.ArrayReplace when outputPort == "out" => TransformArrayIndexed(nodeId, node.ArrayElementType!, false, true, evaluated, cache, active),
                    NodeTypes.ArrayRemove when outputPort == "out" => TransformArrayIndexed(nodeId, node.ArrayElementType!, false, false, evaluated, cache, active),
                    NodeTypes.ArrayConcatenate when outputPort == "out" => TransformArrayConcatenate(nodeId, node.ArrayElementType!, evaluated, cache, active),
                    NodeTypes.ArrayContains when outputPort == "out" => ArrayContains(nodeId, node.ArrayElementType!, evaluated, cache, active),
                    NodeTypes.FunctionCall when node.GraphFunction is { } function && function.Definition.Outputs.TryGetValue(outputPort, out var output) =>
                        EvaluateFunction(nodeId, outputPort, output.DataType, function, evaluated, cache, active),
                        _ => throw new InvalidOperationException("The data source is not a supported pure value node.")
                    };
                }
                catch (OverflowException exception) when (node.Type == NodeTypes.IntegerAdd)
                {
                    throw new GraphDataEvaluationException(nodeId,
                        "Integer addition exceeded the signed 64-bit range.", exception);
                }
                catch (GraphFunctionEvaluationException exception)
                {
                    var functionName = node.GraphFunction?.Definition.DisplayName ?? "unnamed function";
                    throw new GraphDataEvaluationException(nodeId,
                        $"Graph function '{functionName}' failed at internal node '{exception.NodeId}': {exception.Message}",
                        exception);
                }
                if (result.DataType == "string" && ((string)result.Value).Length > 16_384)
                    throw new InvalidOperationException("Pure data output exceeds 16,384 characters.");
                cache.Add(key, result);
                functionAudits.TryGetValue(activationKey, out var functionEvidence);
                AddEvaluation(evaluated, new(nodeId, outputPort, result.DataType, result.Value, connectionId, functionEvidence));
                return result;
            }
            finally
            {
                active.Remove(key);
            }
        }

        private void AddEvaluation(ImmutableArray<EvaluatedDataValue>.Builder evaluated, EvaluatedDataValue value)
        {
            evaluated.Add(value);
        }

        private ExplicitGraphValue EvaluateFunction(string nodeId, string outputPort, string outputType,
            GraphFunctionConfiguration configuration,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var function = configuration.Definition;
            var inputs = function.Inputs.ToDictionary(pair => pair.Key,
                pair => ResolveFunctionInput(function, nodeId, pair.Key, pair.Value.DataType, evaluated, cache, active), StringComparer.Ordinal);
            var budget = functionValueBudgets.GetOrAdd((activeFrame.Value?.Id, nodeId), static _ => new GraphFunctionEvaluationBudget());
            var result = GraphFunctionJson.Evaluate(function, inputs, outputPort,
                () => Interlocked.Increment(ref functionNodeVisits), budget);
            if (result.DataType != outputType)
                throw new InvalidOperationException("The graph function returned a value with an incompatible output type.");
            try
            {
                budget.RecordOutput(result.DataType, result.Value);
            }
            catch (InvalidOperationException exception)
            {
                throw new GraphDataEvaluationException(nodeId,
                    $"Graph function '{function.DisplayName}' could not retain output '{outputPort}': {exception.Message}",
                    exception);
            }
            functionAudits[(activeFrame.Value?.Id, nodeId, outputPort)] = new(function.FunctionId, function.Version, configuration.ContentHash,
                outputPort, inputs.ToDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.Ordinal), result.Values);
            // Json output values are canonical text inside the evaluator; the graph carries them as parsed json like any other source.
            if (result.DataType == WorkflowDataTypes.Json && result.Value is string canonicalText)
                return new(result.DataType, JsonDocument.Parse(canonicalText, new JsonDocumentOptions { MaxDepth = JsonObjectShapeLimits.MaximumDepth }).RootElement.Clone());
            return new(result.DataType, result.Value);
        }

        private GraphFunctionEvaluation ResolveFunctionInput(GraphFunctionDefinition function, string nodeId, string portId, string dataType,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var edge = definition.Connections.Single(connection => connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == portId);
            var value = ResolveOutput(edge.Value.Source.NodeId, edge.Value.Source.PortId, edge.Key, evaluated, cache, active);
            if (value.DataType != dataType)
                throw new InvalidOperationException($"Graph function input '{portId}' requires a {dataType} value.");
            // A shaped json port crosses the function boundary as canonical text; evidence therefore records the bounded canonical form.
            if (dataType == WorkflowDataTypes.Json)
            {
                if (value.Value is not JsonElement json)
                    throw new InvalidOperationException($"Graph function input '{portId}' requires a JSON value.");
                return new(value.DataType, GraphFunctionJson.CanonicalizeJsonInput(function, portId, json.GetRawText()), []);
            }
            return new(value.DataType, value.Value, []);
        }

        private string Concatenate(string nodeId, string leftPort, string rightPort,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var left = ResolveStringInput(nodeId, leftPort, evaluated, cache, active);
            var right = ResolveStringInput(nodeId, rightPort, evaluated, cache, active);
            if ((long)left.Length + right.Length > 16_384)
                throw new InvalidOperationException("Text concatenation exceeds 16,384 characters.");
            return string.Concat(left, right);
        }

        private ExplicitGraphValue ResolveParameter(NodeDefinition node)
        {
            if (node.ParameterId is not { } parameterId || CurrentParameters is not { } resolvedParameters || !resolvedParameters.TryGetValue(parameterId, out var value) ||
                definition.Parameters is not { } declared || !declared.TryGetValue(parameterId, out var parameter))
                throw new InvalidOperationException("The workflow parameter value is unavailable.");
            if (definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph && definition.SchemaVersion != WorkflowSchemaVersions.IntegerGraph && definition.SchemaVersion != WorkflowSchemaVersions.NumberPropagationGraph && definition.SchemaVersion != WorkflowSchemaVersions.NumberArithmeticGraph)
                return new("string", value);
            var allowNumber = definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph;
            var allowArray = definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph;
            var dataType = WorkflowParameterGraphTypes.DataType(parameter, allowNumber, allowArray, allowJsonArray: allowArray);
            if (dataType is null || node.OutputDataType is { } expectedType && expectedType != dataType)
                throw new InvalidOperationException("The workflow parameter has an unsupported graph data type.");
            object parsed = dataType switch
            {
                "integer" when long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer) => integer,
                "number" when WorkflowParameters.TryParseFiniteNumber(value, out var number) => number,
                "boolean" when bool.TryParse(value, out var boolean) => boolean,
                "string" => value,
                _ when allowArray && WorkflowDataTypes.TryGetArrayElementType(dataType, out var elementType) &&
                    WorkflowArrayLiteral.TryParseValue(elementType, value, out var arrayValue, out _) => arrayValue,
                _ => throw new InvalidOperationException("The workflow parameter value is invalid.")
            };
            return new(dataType, parsed);
        }

        private long AddIntegers(string nodeId,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var left = ResolveIntegerInput(nodeId, "left", evaluated, cache, active);
            var right = ResolveIntegerInput(nodeId, "right", evaluated, cache, active);
            return checked(left + right);
        }

        private ExplicitGraphValue ConvertStringToInteger(string nodeId,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var input = ResolveStringInput(nodeId, "in", evaluated, cache, active);
            var result = StringIntegerConversion.Parse(input);
            if (!result.Success)
                throw new GraphDataEvaluationException(nodeId,
                    JsonSerializer.Serialize(new
                    {
                        code = result.Failure?.Code,
                        parserVersion = result.Failure?.ParserVersion,
                        reason = result.Failure?.Reason,
                        inputLength = result.Failure?.InputLength
                    }),
                    new InvalidOperationException(result.Failure?.Reason ?? "invalid"));
            return new ExplicitGraphValue(WorkflowDataTypes.Integer, result.Value!.Value);
        }

        private double AddNumbers(string nodeId,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var left = ResolveNumberInput(nodeId, "left", evaluated, cache, active);
            var right = ResolveNumberInput(nodeId, "right", evaluated, cache, active);
            var result = left + right;
            if (!double.IsFinite(result))
                throw new GraphDataEvaluationException(nodeId, "number.add.nonfinite-result",
                    new InvalidOperationException("Number addition overflowed to a non-finite result."));
            return result;
        }

        private bool IntegersEqual(string nodeId,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active) =>
            WorkflowPrimitiveValueEquality.AreEqual(WorkflowDataTypes.Integer,
                ResolveIntegerInput(nodeId, "left", evaluated, cache, active),
                ResolveIntegerInput(nodeId, "right", evaluated, cache, active));

        private long ResolveIntegerInput(string nodeId, string inputPort,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var edge = definition.Connections.Single(connection => connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == inputPort);
            var value = ResolveOutput(edge.Value.Source.NodeId, edge.Value.Source.PortId, edge.Key, evaluated, cache, active);
            if (value.DataType != "integer" || value.Value is not long integer)
                throw new InvalidOperationException("The pure data input requires a signed 64-bit integer.");
            return integer;
        }

        private double ResolveNumberInput(string nodeId, string inputPort,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var edge = definition.Connections.Single(connection => connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == inputPort);
            var value = ResolveOutput(edge.Value.Source.NodeId, edge.Value.Source.PortId, edge.Key, evaluated, cache, active);
            if (value.DataType != WorkflowDataTypes.Number || value.Value is not double number || !double.IsFinite(number))
                throw new InvalidOperationException("The pure data input requires a finite IEEE-754 double.");
            return number;
        }

        private string ResolveStringInput(string nodeId, string inputPort,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var edge = definition.Connections.Single(connection => connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == inputPort);
            var value = ResolveOutput(edge.Value.Source.NodeId, edge.Value.Source.PortId, edge.Key, evaluated, cache, active);
            if (value.DataType != "string" || value.Value is not string text)
                throw new InvalidOperationException("The pure data input requires a string value.");
            return text;
        }

        private string ResolveJsonInput(string nodeId, string inputPort,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var edge = definition.Connections.Single(connection => connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == inputPort);
            var value = ResolveOutput(edge.Value.Source.NodeId, edge.Value.Source.PortId, edge.Key, evaluated, cache, active);
            if (value.DataType != WorkflowDataTypes.Json || value.Value is not JsonElement json)
                throw new InvalidOperationException("The pure data input requires a JSON value.");
            return json.GetRawText();
        }

        private ExplicitGraphValue GetObjectField(string nodeId, NodeDefinition node,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var configuration = node.ObjectGet ?? throw new InvalidOperationException("The object get node is not configured.");
            var edge = definition.Connections.Single(connection => connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == "in");
            var shape = JsonObjectShapes.SourceShape(definition, edge.Value.Source)
                ?? throw new GraphDataEvaluationException(nodeId, "Object get requires a shaped JSON source.",
                    new InvalidOperationException("The source declares no object shape."));
            var json = ResolveJsonInput(nodeId, "in", evaluated, cache, active);
            if (!JsonObjectShapes.TryReadField(shape, json, configuration.FieldId, configuration.Path, out var value, out var error))
                throw new GraphDataEvaluationException(nodeId, $"Object get could not read field '{JsonObjectShapes.GetLabel(configuration)}': {error}",
                    new InvalidOperationException(error));
            return new ExplicitGraphValue(configuration.DataType, value!);
        }

        /// <summary>
        /// Assembles the object of a make node from the typed value on each wired pin and canonicalizes it through the shared shape path, so the
        /// output is exactly the text <c>core.object.get</c> validates and reads back (ordinal keys, absent optional fields omitted, 16 KiB cap).
        /// </summary>
        private ExplicitGraphValue MakeObject(string nodeId,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var shape = JsonObjectShapes.SourceShape(definition, new PortReference(nodeId, "out"))
                ?? throw new GraphDataEvaluationException(nodeId, "Object make requires a well-formed shape.",
                    new InvalidOperationException("The make declares no well-formed shape."));
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var field in shape.Fields)
            {
                var wire = definition.Connections.FirstOrDefault(connection => connection.Value.Kind == "data" &&
                    connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == field.Id);
                if (wire.Value is null)
                {
                    if (field.Required)
                        throw new GraphDataEvaluationException(nodeId, $"Object make has no wire for required field '{field.Id}'.",
                            new InvalidOperationException("A required make pin is not connected."));
                    continue;
                }
                var value = ResolveOutput(wire.Value.Source.NodeId, wire.Value.Source.PortId, wire.Key, evaluated, cache, active);
                if (value.DataType != JsonObjectShapes.MakeWireType(field))
                    throw new GraphDataEvaluationException(nodeId, $"Object make field '{field.Id}' requires a {JsonObjectShapes.MakeWireType(field)} value.",
                        new InvalidOperationException("The pin value has an incompatible type."));
                values[field.Id] = value.Value;
            }
            if (!JsonObjectShapes.TryMake(shape, values, out var canonical, out var error))
                throw new GraphDataEvaluationException(nodeId, $"Object make could not assemble the object: {error}", new InvalidOperationException(error));
            return new ExplicitGraphValue(WorkflowDataTypes.Json,
                JsonDocument.Parse(canonical, new JsonDocumentOptions { MaxDepth = JsonObjectShapeLimits.MaximumDepth }).RootElement.Clone());
        }

        private ExplicitGraphValue ConvertJsonToArray(string nodeId,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var input = ResolveJsonInput(nodeId, "in", evaluated, cache, active);
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = WorkflowJsonArrayLimits.MaximumDepth });
            }
            catch (JsonException exception)
            {
                throw new GraphDataEvaluationException(nodeId,
                    $"JSON-to-array requires valid JSON with maximum depth {WorkflowJsonArrayLimits.MaximumDepth}.", exception);
            }
            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                    throw new GraphDataEvaluationException(nodeId, "JSON-to-array requires an array root value.",
                        new InvalidOperationException("The JSON root value is not an array."));
                if (document.RootElement.GetArrayLength() > WorkflowJsonArrayLimits.MaximumItems)
                    throw new GraphDataEvaluationException(nodeId,
                        $"JSON array exceeds {WorkflowJsonArrayLimits.MaximumItems} items.",
                        new InvalidOperationException("The JSON array item limit was exceeded."));
                return new ExplicitGraphValue(WorkflowDataTypes.JsonArray, document.RootElement.Clone());
            }
        }

        private ExplicitGraphValue CreateArrayLiteral(string nodeId)
        {
            var configuration = definition.Nodes[nodeId].ArrayLiteral;
            if (configuration is null)
                throw new GraphDataEvaluationException(nodeId, "Array literal configuration is missing.",
                    new InvalidOperationException("Array literal configuration is missing."));
            if (!WorkflowArrayLiteral.TryNormalizeValue(configuration.ElementType,
                    configuration.ValuesJson, out var normalized, out var error))
                throw new GraphDataEvaluationException(nodeId, error, new InvalidOperationException(error));
            using var document = JsonDocument.Parse(normalized, new JsonDocumentOptions { MaxDepth = WorkflowJsonArrayLimits.MaximumDepth });
            var values = document.RootElement.Clone();
            return new ExplicitGraphValue(WorkflowDataTypes.ArrayOf(configuration!.ElementType), values);
        }

        private JsonElement ResolveArrayInput(string nodeId, string inputPort, string elementType,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var edge = definition.Connections.Single(connection => connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == inputPort);
            var value = ResolveOutput(edge.Value.Source.NodeId, edge.Value.Source.PortId, edge.Key, evaluated, cache, active);
            if (value.DataType != WorkflowDataTypes.ArrayOf(elementType) || value.Value is not JsonElement json || json.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException($"The pure data input requires a bounded array of {elementType} values.");
            return json;
        }

        private ExplicitGraphValue GetArrayItem(string nodeId, string elementType,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var array = ResolveArrayInput(nodeId, "array", elementType, evaluated, cache, active);
            var index = ResolveIntegerInput(nodeId, "index", evaluated, cache, active);
            if (index < 0 || index >= array.GetArrayLength())
                throw new GraphDataEvaluationException(nodeId,
                    $"Array index {index} is outside an array containing {array.GetArrayLength()} items.",
                    new ArgumentOutOfRangeException("index", index, "Array indices are zero-based and must identify an existing item."));
            var item = array[(int)index];
            object value = elementType switch
            {
                WorkflowDataTypes.String => item.GetString()!,
                WorkflowDataTypes.Boolean => item.GetBoolean(),
                WorkflowDataTypes.Integer => item.GetInt64(),
                WorkflowDataTypes.Number => item.GetDouble(),
                _ => item.Clone()
            };
            return new ExplicitGraphValue(elementType, value);
        }

        private ExplicitGraphValue TransformArrayAppend(string nodeId, string elementType,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            try
            {
                return TransformArray(nodeId, elementType,
                    WorkflowTypedArrayOperations.Append(elementType,
                        ResolveArrayInput(nodeId, "array", elementType, evaluated, cache, active),
                        ResolveTypedArrayItem(nodeId, "item", elementType, evaluated, cache, active)));
            }
            catch (ArgumentException exception)
            {
                throw new GraphDataEvaluationException(nodeId, exception.Message, exception);
            }
        }

        private ExplicitGraphValue TransformArrayIndexed(string nodeId, string elementType, bool insert, bool hasItem,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var array = ResolveArrayInput(nodeId, "array", elementType, evaluated, cache, active);
            var index = ResolveIntegerInput(nodeId, "index", evaluated, cache, active);
            try
            {
                var result = hasItem
                    ? insert
                        ? WorkflowTypedArrayOperations.InsertAt(elementType, array, index,
                            ResolveTypedArrayItem(nodeId, "item", elementType, evaluated, cache, active))
                        : WorkflowTypedArrayOperations.ReplaceAt(elementType, array, index,
                            ResolveTypedArrayItem(nodeId, "item", elementType, evaluated, cache, active))
                    : WorkflowTypedArrayOperations.RemoveAt(elementType, array, index);
                return TransformArray(nodeId, elementType, result);
            }
            catch (ArgumentException exception)
            {
                throw new GraphDataEvaluationException(nodeId, exception.Message, exception);
            }
        }

        private ExplicitGraphValue TransformArrayConcatenate(string nodeId, string elementType,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            try
            {
                return TransformArray(nodeId, elementType, WorkflowTypedArrayOperations.Concatenate(elementType,
                    ResolveArrayInput(nodeId, "left", elementType, evaluated, cache, active),
                    ResolveArrayInput(nodeId, "right", elementType, evaluated, cache, active)));
            }
            catch (ArgumentException exception)
            {
                throw new GraphDataEvaluationException(nodeId, exception.Message, exception);
            }
        }

        private ExplicitGraphValue ArrayContains(string nodeId, string elementType,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            try
            {
                var result = WorkflowTypedArrayOperations.Contains(elementType,
                    ResolveArrayInput(nodeId, "array", elementType, evaluated, cache, active),
                    ResolveTypedArrayItem(nodeId, "item", elementType, evaluated, cache, active));
                return new ExplicitGraphValue(WorkflowDataTypes.Boolean, result);
            }
            catch (ArgumentException exception)
            {
                throw new GraphDataEvaluationException(nodeId, exception.Message, exception);
            }
        }

        private object ResolveTypedArrayItem(string nodeId, string inputPort, string elementType,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var edge = definition.Connections.Single(connection => connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == inputPort);
            var value = ResolveOutput(edge.Value.Source.NodeId, edge.Value.Source.PortId, edge.Key, evaluated, cache, active);
            if (!string.Equals(value.DataType, elementType, StringComparison.Ordinal))
                throw new InvalidOperationException($"The array item input requires a {elementType} value.");
            return value.Value;
        }

        private static ExplicitGraphValue TransformArray(string nodeId, string elementType, JsonElement result)
        {
            if (!WorkflowArrayLiteral.TryNormalizeValue(elementType, result.GetRawText(), out var normalized, out var error))
                throw new GraphDataEvaluationException(nodeId, error, new InvalidOperationException(error));
            using var document = JsonDocument.Parse(normalized);
            return new ExplicitGraphValue(WorkflowDataTypes.ArrayOf(elementType), document.RootElement.Clone());
        }

        private static JsonElement ParseJson(string value)
        {
            using var document = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 32 });
            return document.RootElement.Clone();
        }

        private static JsonElement ProjectJsonValue(string nodeId, string input, JsonProjectionConfiguration projection)
        {
            try
            {
                return ParseJson(StringExecutor.ProjectJson(input, projection));
            }
            catch (InvalidOperationException exception)
            {
                throw new GraphDataEvaluationException(nodeId, exception.Message, exception);
            }
        }

        private static JsonElement MergeJsonValue(string nodeId, string left, string right)
        {
            try
            {
                return ParseJson(StringExecutor.MergeJson(left, right));
            }
            catch (InvalidOperationException exception)
            {
                throw new GraphDataEvaluationException(nodeId, exception.Message, exception);
            }
        }

        private JsonElement ParseTypedArrayInput(string nodeId, string elementType, string sourceInput)
        {
            if (!WorkflowArrayLiteral.TryParseValue(elementType, sourceInput, out var value, out var error))
                throw new GraphDataEvaluationException(nodeId, error, new InvalidOperationException(error));
            return value;
        }

        private bool ResolveBooleanInput(string nodeId, string inputPort,
            ImmutableArray<EvaluatedDataValue>.Builder evaluated,
            Dictionary<(string NodeId, string PortId), ExplicitGraphValue> cache,
            HashSet<(string NodeId, string PortId)> active)
        {
            var edge = definition.Connections.Single(connection => connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == inputPort);
            var value = ResolveOutput(edge.Value.Source.NodeId, edge.Value.Source.PortId, edge.Key, evaluated, cache, active);
            if (value.DataType != "boolean" || value.Value is not bool result)
                throw new InvalidOperationException("The pure data input requires a Boolean value.");
            return result;
        }

        public DataInputEvaluation ResolveBranchCondition(string nodeId, StructuredActivationFrame? frame = null)
        {
            var edge = definition.Connections.Single(connection => connection.Value.Target.NodeId == nodeId && connection.Value.Target.PortId == "condition");
            var previousFrame = activeFrame.Value;
            activeFrame.Value = frame ?? previousFrame;
            try
            {
                var evaluated = ImmutableArray.CreateBuilder<EvaluatedDataValue>();
                var cache = new Dictionary<(string NodeId, string PortId), ExplicitGraphValue>();
                var active = new HashSet<(string NodeId, string PortId)>();
                var value = ResolveOutput(edge.Value.Source.NodeId, edge.Value.Source.PortId, edge.Key, evaluated, cache, active);
                if (value.DataType != "boolean" || value.Value is not bool)
                    throw new InvalidOperationException("A Boolean Branch requires an actual Boolean value.");
                return new(value, evaluated.ToImmutable());
            }
            finally
            {
                activeFrame.Value = previousFrame;
            }
        }
    }

    private sealed class StringExecutor(
        string id,
        NodeDefinition node,
        Guid runId,
        WorkflowRevision revision,
        IReadOnlyDictionary<string, string>? parameters,
        INodeToolBroker? tools,
        IAgentNodeExecutor? agents,
        ExplicitGraphDataEvaluator? dataEvaluator,
        WorkflowVariableStore? variableStore,
        Func<string, string?, Guid?, string?, string?, string?, ValueTask> record, IWorkflowExecutionGate? gate,
        string? scopeId, WorkflowRevision rootRevision, ImmutableArray<WorkflowApprovalScope> workflowPath,
        ParallelCollaborationRuntimeOptions? collaborationOptions,
        ParallelCollaborationRuntime? collaborationRuntime = null,
        Func<SequenceMessageLineage, SequenceTerminalState, ValueTask>? recordSequenceTerminal = null,
        CheckpointBoundaryTracker? boundaryTracker = null,
        SequenceWorkflowCallSettlement? callSettlement = null,
        bool allowOutcomeUnknown = false,
        Func<string, CancellationTokenSource?>? callScopeCancellation = null,
        Func<string, CancellationToken, ValueTask>? afterNodeStarted = null,
        Func<Guid?, WorkflowVariableStore?>? activationVariableStore = null,
        bool activationBreakNode = false,
        IReadOnlySet<string>? proofBreakNodeIds = null,
        Func<SequenceMessageLineage, StructuredActivationBreakRequest, ValueTask>? onSequenceBreakRequested = null,
        bool variableEvidenceUsesActivationScope = true,
        StructuredActivationFrameOwner? activationFrameOwner = null,
        string? parallelJoinContinuationTarget = null,
        ArrayIterationFeedbackProof? arrayIterationFeedbackProof = null,
        WorkflowDispatchAdmissionOwner? dispatchAdmissionOwner = null,
        Func<string, GraphMessage, IReadOnlyCollection<string>>? dispatchTargetResolver = null,
        TimeProvider? timeProvider = null,
        WorkflowRunBudget? inheritedRunBudget = null,
        string? admissionScopeFallback = null,
        StructuredActivationFrameOwner? passScopeFrameOwner = null,
        string? waitScopePrefix = null,
        Guid? waitCallInvocationId = null,
        LoopFeedbackSequenceBarrierProof? bodyLocalSequenceBarrier = null,
        LatentWaitScan? latentWaitScan = null,
        LatentWaitRuntime? latentWaits = null)
        // BuildWorkflow creates a fresh executor set for each run; these instances may process branch messages concurrently within that run.
        : Executor<GraphMessage, GraphMessage>(id, declareCrossRunShareable: true)
    {
        private readonly ConcurrentDictionary<(Guid? ParentFrameId, string NodeId), JsonElement> forEachItems = new();

        /// <summary>Live per-activation array entries (proof seam; empty once every activation is exhausted).</summary>
        internal int ActiveForEachItemCount => forEachItems.Count;

        private static object TypedForEachItem(string elementType, JsonElement element) => elementType switch
        {
            WorkflowDataTypes.String => element.GetString()!,
            WorkflowDataTypes.Boolean => element.GetBoolean(),
            WorkflowDataTypes.Integer => element.GetInt64(),
            WorkflowDataTypes.Number => element.GetDouble(),
            _ => element.Clone()
        };

        /// <summary>Restores a top-level For each pass from a checkpoint (decision 0070, first recovery slice).</summary>
        internal void RestoreForEach(ForEachCheckpointState state)
        {
            if (node.Type != NodeTypes.ForEach || state.ForEachNodeId != Id)
                throw new InvalidOperationException("The For Each checkpoint state does not belong to this node.");
            using var document = JsonDocument.Parse(state.ItemsJson, new JsonDocumentOptions { MaxDepth = WorkflowJsonArrayLimits.MaximumDepth });
            if (document.RootElement.ValueKind != JsonValueKind.Array ||
                state.PassIndex < 1 || state.PassIndex > document.RootElement.GetArrayLength() ||
                document.RootElement.GetArrayLength() > WorkflowJsonArrayLimits.MaximumItems)
                throw new InvalidDataException("The For Each checkpoint items or pass index are invalid.");
            var items = document.RootElement.Clone();
            forEachItems[(null, Id)] = items;
            var element = items[state.PassIndex - 1];
            var elementType = node.ArrayElementType ?? WorkflowDataTypes.Json;
            var frame = new StructuredActivationFrame(state.PassFrameId, null, Id, state.PassIndex,
                element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText(),
                parameters?.ToImmutableSortedDictionary(StringComparer.Ordinal)
                    ?? ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal));
            activationFrameOwner?.RegisterRestoredPass(frame);
            dataEvaluator?.SetRuntimeOutput(Id, "item", elementType, TypedForEachItem(elementType, element), frame);
            dataEvaluator?.SetRuntimeOutput(Id, "index", WorkflowDataTypes.Integer, (long)(state.PassIndex - 1), frame);
        }

        private async ValueTask Emit(string kind, string? node = null, Guid? invocation = null,
            string? connection = null, string? data = null, string? eventScope = null,
            bool useStorageScope = false)
        {
            try
            {
                await record(kind, node, invocation, connection, data,
                    useStorageScope ? scopeId : eventScope ?? activeActivationFrame.Value?.ScopeId ?? scopeId);
            }
            catch
            {
                if (arrayIterationFeedbackProof is not null)
                    activationFrameOwner?.MarkRootEventRecorderUncertain();
                throw;
            }
        }

        private IReadOnlyDictionary<string, string>? CurrentParameters =>
            activeActivationFrame.Value?.Parameters ?? parameters;

        private IDisposable EnterActivationFrame(StructuredActivationFrame? frame)
        {
            var previous = activeActivationFrame.Value;
            activeActivationFrame.Value = frame ?? previous;
            return new ActivationScope(() => activeActivationFrame.Value = previous);
        }

        private sealed class ActivationScope(Action restore) : IDisposable
        {
            private Action? restore = restore;
            public void Dispose() => Interlocked.Exchange(ref restore, null)?.Invoke();
        }

        private static string SerializeDataEvidence(string activatedByNodeId, EvaluatedDataValue value, bool redactValue = false)
        {
            var evidence = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["activatedByNodeId"] = activatedByNodeId,
                ["port"] = value.PortId,
                ["dataType"] = value.DataType
            };
            if (redactValue)
            {
                evidence["payloadState"] = "redacted";
                evidence["valueCharacters"] = value.Value switch
                {
                    string text => text.Length,
                    JsonElement json => json.GetRawText().Length,
                    _ => JsonSerializer.Serialize(value.Value).Length
                };
            }
            else
            {
                evidence["value"] = value.Value;
                if (value.FunctionEvidence is not null) evidence["function"] = value.FunctionEvidence;
            }
            return JsonSerializer.Serialize(evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }

        private bool ShouldRedactMcpDataEvidence(string consumerNodeId, EvaluatedDataValue value) =>
            IsDirectMcpNode(consumerNodeId) || IsDirectMcpNode(value.NodeId);

        private bool IsDirectMcpNode(string? nodeId) => nodeId is not null &&
            revision.Definition.Nodes.TryGetValue(nodeId, out var node) && node?.Type == NodeTypes.McpTool;

        private static string SerializeRedactedPayload(string? value)
        {
            var evidence = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["payloadState"] = "redacted",
                ["valueCharacters"] = value?.Length ?? 0
            };
            return JsonSerializer.Serialize(evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }

        private static string? AppendSequenceLineage(string? data, SequenceMessageLineage? sequenceLineage)
        {
            if (sequenceLineage is null) return data;
            if (string.IsNullOrWhiteSpace(data))
                return JsonSerializer.Serialize(new { eventData = data, sequenceLineage });
            try
            {
                if (JsonNode.Parse(data) is JsonObject payload)
                {
                    payload["sequenceLineage"] = JsonSerializer.SerializeToNode(sequenceLineage);
                    return payload.ToJsonString();
                }
            }
            catch (JsonException) { }
            return JsonSerializer.Serialize(new { eventData = data, sequenceLineage });
        }

        private sealed class JsonProjectionContractException(string message) : InvalidOperationException(message) { }

        private readonly ConcurrentDictionary<ParallelJoinActivationKey, ParallelJoinActivationState> parallelJoinActivations = new();
        private readonly ConcurrentDictionary<ParallelJoinActivationKey, PendingParallelJoinCompletion> pendingParallelJoinCompletions = new();
        private readonly AsyncLocal<StructuredActivationFrame?> activeActivationFrame = new();

        private sealed record PendingParallelJoinCompletion(Guid InvocationId, string Result,
            GraphMessage Message);

        private bool UsesConfigurableParallelGraph => revision.Definition.SchemaVersion is
            WorkflowSchemaVersions.UnifiedWorkflowGraph or
            WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or
            WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph;

        protected override ValueTask OnCheckpointingAsync(IWorkflowContext context, CancellationToken cancellationToken)
        {
            boundaryTracker?.OnCheckpointing(Id);
            return ValueTask.CompletedTask;
        }

        protected override ValueTask OnCheckpointRestoredAsync(IWorkflowContext context, CancellationToken cancellationToken)
        {
            boundaryTracker?.OnCheckpointRestored(Id);
            return ValueTask.CompletedTask;
        }

        protected override async ValueTask OnMessageDeliveryFinishedAsync(IWorkflowContext context,
            CancellationToken cancellationToken = default)
        {
            if (node.Type != NodeTypes.ParallelJoin ||
                revision.Definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph)
                return;

            foreach (var (key, completion) in pendingParallelJoinCompletions.ToArray())
            {
                if (!pendingParallelJoinCompletions.TryRemove(key, out _)) continue;
                cancellationToken.ThrowIfCancellationRequested();
                using var activation = dataEvaluator?.EnterActivation(completion.Message.ActivationFrame);
                using (var document = JsonDocument.Parse(completion.Result))
                    dataEvaluator!.SetRuntimeOutput(Id, "out", "json", document.RootElement.Clone());
                await Emit(ExecutionEventKinds.NodeCompleted, Id, completion.InvocationId,
                    data: completion.Result, eventScope: completion.Message.ActivationFrame?.ScopeId);
                var target = parallelJoinContinuationTarget ??
                    throw new InvalidOperationException("The parallel Join continuation is missing.");
                var continuation = completion.Message with
                {
                    DispatchTicketId = dispatchAdmissionOwner?.Admit(target, completion.Message.ActivationFrame?.ScopeId ?? admissionScopeFallback)
                };
                try
                {
                    await context.SendMessageAsync(continuation, target, cancellationToken);
                }
                catch
                {
                    if (continuation.DispatchTicketId is { } ticketId) dispatchAdmissionOwner!.Revoke(ticketId);
                    throw;
                }
            }
        }

        public override ValueTask<GraphMessage> HandleAsync(GraphMessage received, IWorkflowContext context,
            CancellationToken cancellationToken = default) => HandleWithAdmissionAsync(received, context, cancellationToken);

        private async ValueTask<GraphMessage> HandleWithAdmissionAsync(GraphMessage received,
            IWorkflowContext context, CancellationToken cancellationToken)
        {
            dispatchAdmissionOwner?.Begin(received.DispatchTicketId, Id);
            // Frame cancellation (Decision 0070 slice 2): link the frame's token only when the activation has a frame,
            // so unframed work and every run without a frame cancel see the framework token unchanged.
            CancellationTokenSource? frameLink = null;
            var passScopeCancellation = false;
            var runToken = cancellationToken;
            try
            {
                // The nodes that cancel a pass frame for a For each Break (the Break and a Boolean Branch routing to
                // it) must not run under the token they cancel, or they would cancel themselves while draining.
                if (activationFrameOwner is not null && !CancelsItsOwnPassFrame &&
                    received.ActivationFrame is { } handlingFrame)
                {
                    frameLink = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                        activationFrameOwner.GetFrameToken(handlingFrame.ScopeId));
                    cancellationToken = frameLink.Token;
                }
                else if (passScopeFrameOwner is not null && admissionScopeFallback is not null &&
                    received.ActivationFrame is null)
                {
                    // Decision 0070 slice (b) enablement review, increment 2 (internal pass-scope seam only): a Sequence
                    // route carries no activation frame, so its executors observe the pass scope's frame token. The
                    // parent scope's cancellation reaches it too (CancelFrame cancels descendants).
                    passScopeCancellation = true;
                    frameLink = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                        passScopeFrameOwner.GetFrameToken(admissionScopeFallback));
                    cancellationToken = frameLink.Token;
                }
                async ValueTask Dispatch(GraphMessage outgoing, string target, CancellationToken token)
                {
                    var message = outgoing;
                    Guid? ticket = null;
                    if (dispatchAdmissionOwner is not null)
                    {
                        ticket = dispatchAdmissionOwner.Admit(target, outgoing.ActivationFrame?.ScopeId ?? admissionScopeFallback);
                        message = outgoing with { DispatchTicketId = ticket };
                    }
                    try
                    {
                        await context.SendMessageAsync(message, target, token);
                    }
                    catch
                    {
                        if (ticket is { } ticketId) dispatchAdmissionOwner!.Revoke(ticketId);
                        throw;
                    }
                }

                var completed = await HandleCoreAsync(received, Dispatch, cancellationToken,
                    deferUnifiedJoinCommitToReceiverBatch: true, workflowContext: context);
                if (dispatchAdmissionOwner is not null && ResolveContinuationTargets(completed) is { Count: > 0 } targets)
                    completed = completed with { DispatchTicketId = dispatchAdmissionOwner.Admit(targets, completed.ActivationFrame?.ScopeId ?? admissionScopeFallback) };
                return completed;
            }
            catch (OperationCanceledException) when (passScopeCancellation && !runToken.IsCancellationRequested &&
                frameLink!.Token.IsCancellationRequested)
            {
                // A pass-scoped Sequence route cannot end quietly: its output never reaches the collector, so the pass
                // would not settle. Fail the seam run explicitly instead of continuing (HandleCoreAsync already recorded
                // NodeCancelled and the output's Cancelled terminal).
                throw new InvalidOperationException(
                    $"Sequence route work in pass scope '{admissionScopeFallback}' was cancelled with its frame; the pass cannot settle.");
            }
            catch (OperationCanceledException) when (frameLink is not null && !runToken.IsCancellationRequested &&
                frameLink.Token.IsCancellationRequested)
            {
                // Only the pass frame was cancelled (its For each Break is draining it). HandleCoreAsync already
                // recorded NodeCancelled. Return a message no execution edge matches so the cancelled sibling ends
                // quietly instead of failing the run; the finally below still settles its admission ticket.
                return new GraphMessage(string.Empty, Id, "frame-cancelled", HasValue: false,
                    ActivationFrame: received.ActivationFrame);
            }
            finally
            {
                dispatchAdmissionOwner?.Settle(received.DispatchTicketId, Id);
                frameLink?.Dispose();
            }
        }

        /// <summary>
        /// True for a For each Break and for a Boolean Branch with an outcome entering one. Agent Framework delivers a
        /// node's output only in the next superstep, which cannot start while an in-flight sibling is still running, so
        /// the branch that selects the Break has to request the pass cancellation itself.
        /// </summary>
        private bool CancelsItsOwnPassFrame => node.Type == NodeTypes.Break ||
            node.Type == NodeTypes.BooleanBranch && revision.Definition.ExecutionConnections is { } connections &&
            connections.Values.Any(edge => edge.Source.NodeId == Id &&
                revision.Definition.Nodes.TryGetValue(edge.Target.NodeId, out var target) && target.Type == NodeTypes.Break);

        private IReadOnlyCollection<string> ResolveContinuationTargets(GraphMessage message)
        {
            if (dispatchTargetResolver is not null) return dispatchTargetResolver(Id, message);
            if (ResolveOrdinaryContinuationTarget(message) is { } target) return [target];
            return [];
        }

        private string? ResolveOrdinaryContinuationTarget(GraphMessage message)
        {
            if (node.Type == NodeTypes.Output) return null;
            if (message.ActivationBreakRequest is not null || message.TerminationSignal)
                return revision.Definition.Nodes.Single(entry => entry.Value.Type == NodeTypes.Output).Key;
            if (message.SourceNode is null || message.SourcePort is null) return null;
            var edges = WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition)
                ? revision.Definition.ExecutionConnections!.Values
                : revision.Definition.Connections.Values;
            return edges.SingleOrDefault(edge => edge.Source.NodeId == message.SourceNode &&
                edge.Source.PortId == message.SourcePort)?.Target.NodeId;
        }

        /// <summary>Invokes node behavior while leaving all execution-edge scheduling to the caller.</summary>
        public ValueTask<GraphMessage> HandleForStructuredSchedulerAsync(GraphMessage received,
            Func<GraphMessage, string, CancellationToken, ValueTask> dispatch,
            CancellationToken cancellationToken = default,
            Func<WorkflowCallConfiguration, string, IReadOnlyDictionary<string, string>?, string?,
                CancellationToken, Task<WorkflowExecutionResult>>? structuredProofWorkflowCall = null) =>
            HandleCoreAsync(received, dispatch, cancellationToken, structuredProofWorkflowCall);

        private async ValueTask<GraphMessage> HandleCoreAsync(GraphMessage received,
            Func<GraphMessage, string, CancellationToken, ValueTask> dispatch,
            CancellationToken cancellationToken,
            Func<WorkflowCallConfiguration, string, IReadOnlyDictionary<string, string>?, string?,
                CancellationToken, Task<WorkflowExecutionResult>>? structuredProofWorkflowCall = null,
            bool deferUnifiedJoinCommitToReceiverBatch = false, IWorkflowContext? workflowContext = null)
        {
            var activeCollaborationRuntime = received.CollaborationRuntime ?? collaborationRuntime;
            using var activationScope = dataEvaluator?.EnterActivation(received.ActivationFrame);
            using var eventActivationScope = EnterActivationFrame(received.ActivationFrame);
            if (node.Type == NodeTypes.Output && received.ActivationBreakRequest is { } breakRequest)
            {
                var frame = received.ActivationFrame;
                if (proofBreakNodeIds?.Contains(breakRequest.SourceNodeId) != true ||
                    received.SourceNode != breakRequest.SourceNodeId || frame is null ||
                    breakRequest.SourceFrameId != frame.Id || breakRequest.ScopeId != frame.ScopeId ||
                    !frame.BreakScope.Matches(breakRequest))
                    throw new InvalidOperationException("Invalid activation Break output handoff.");
                return received with { SourcePort = "break" };
            }
            var internalTerminationHandoff = node.Type == NodeTypes.Output && received.TerminationSignal;
            if (gate is not null && !internalTerminationHandoff) await gate.WaitForBoundaryAsync(Id, received.ActivationFrame?.ScopeId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var message = received.Text;
            var joinActivation = node.Type == NodeTypes.ParallelJoin
                ? GetParallelJoinActivation(received, node.ParallelJoin?.ForkNodeId)
                : null;
            var invocation = node.Type == NodeTypes.ParallelJoin &&
                UsesConfigurableParallelGraph && received.ParallelActivationId is { } activation
                ? activation
                : node.Type == NodeTypes.ParallelJoin ? ParallelJoinInvocation(joinActivation!) : received.Approval?.TargetInvocationId ?? Guid.NewGuid();
            if (received.ActivationFrame?.BreakScope.IsRequested == true &&
                received.SequenceLineage is null && !IsAdmittedParallelBranchEntry(received))
            {
                return new(string.Empty, Id, "activation.aborted", DataType: "string", HasValue: false,
                    ActivationFrame: received.ActivationFrame,
                    ParallelActivationId: received.ParallelActivationId,
                    ParallelBranchId: received.ParallelBranchId,
                    ParallelForkNodeId: received.ParallelForkNodeId,
                    ParallelForkLineage: received.ParallelForkLineage,
                    CollaborationRuntime: received.CollaborationRuntime);
            }
            // Receiving the downstream message is direct evidence of delivery, not inferred completion.
            string? incomingPort = null;
            DataInputEvaluation? outputEvaluation = null;
            DataInputEvaluation? branchEvaluation = null;
            DataInputEvaluation? variableSetEvaluation = null;
            var toolArgumentEvaluations = new List<DataInputEvaluation>();
            var configuredAgentRoutes = node.Type == NodeTypes.Agent ? node.Agent?.Routes : null;
            var routeSelection = configuredAgentRoutes is { IsDefaultOrEmpty: false } routes
                ? new AgentRouteSelectionState(routes)
                : null;
            string? agentRouteId = null;
            string? AddSequenceLineage(string? data) => AppendSequenceLineage(data, received.SequenceLineage);
            string SerializeDataEventEvidence(EvaluatedDataValue value)
            {
                var redactsValue = ShouldRedactMcpDataEvidence(Id, value);
                var evidence = SerializeDataEvidence(Id, value, redactsValue);
                return redactsValue ? AddSequenceLineage(evidence)! : evidence;
            }
            if (received.SourceNode is not null && received.TerminationSignal)
            {
                if (node.Type != NodeTypes.Output || !revision.Definition.Nodes.TryGetValue(received.SourceNode, out var sourceNode) ||
                    sourceNode.Type is not (NodeTypes.Terminate or NodeTypes.WorkflowCall or NodeTypes.WorkflowInterfaceCall))
                    throw new InvalidOperationException("Invalid internal workflow termination signal.");
            }
            else if (bodyLocalSequenceBarrier is { } barrier && barrier.LoopNodeId == Id &&
                received.SourceNode == SequenceDispatchEdgeTable.CollectorId && received.SourcePort == "completed")
            {
                // Decision 0070 slice (b) (internal test seam only): the joined barrier is this pass's one return. It is
                // its own activation, keyed by the Sequence invocation and the pass scope, with no connection: no return
                // connection delivered it, so none is credited (production path review, step 1a).
                if (received.SequenceAggregateCompletion is not { } joined || joined.SequenceNodeId != barrier.SequenceNodeId ||
                    joined.TerminalEventKind != ExecutionEventKinds.SequenceCompleted || received.ActivationFrame is null ||
                    joined.FrameId != received.ActivationFrame.Id)
                    throw new InvalidOperationException(
                        $"For Each '{Id}' received a Sequence barrier return without its completed pass invocation.");
                await Emit(ExecutionEventKinds.ExecutionActivated, Id, invocation, null, JsonSerializer.Serialize(new
                {
                    sequenceBarrier = barrier.SequenceNodeId,
                    sequenceInvocationId = joined.SequenceInvocationId,
                    returnConnectionIds = barrier.ReturnConnectionIds
                }));
                incomingPort = barrier.ReturnConnectionIds
                    .Select(id => revision.Definition.ExecutionConnections![id].Target.PortId).Distinct(StringComparer.Ordinal).Single();
            }
            else if (received.SourceNode is not null)
            {
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition))
                {
                    var incoming = revision.Definition.ExecutionConnections!.Single(edge => edge.Value.Source.NodeId == received.SourceNode &&
                        edge.Value.Source.PortId == received.SourcePort && edge.Value.Target.NodeId == Id);
                    var transferEvidence = received.SequenceLineage is { } sequenceLineage
                        ? JsonSerializer.Serialize(new { sequenceLineage, branchId = received.ParallelBranchId,
                            parallelActivationId = received.ParallelActivationId, forkNodeId = received.ParallelForkNodeId })
                        : revision.Definition.SchemaVersion is (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.BranchLocalParallelGraph) && received.ParallelBranchId is { } transferredBranch
                        ? JsonSerializer.Serialize(new
                        {
                            parallelActivationId = received.ParallelActivationId,
                            branchId = transferredBranch,
                            forkNodeId = received.ParallelForkNodeId
                        })
                        : null;
                    await Emit(ExecutionEventKinds.ExecutionActivated, Id, invocation, $"execution:{incoming.Key}", transferEvidence);
                    incomingPort = incoming.Value.Target.PortId;
                }
                else
                {
                    var incoming = revision.Definition.Connections.Single(edge => edge.Value.Source.NodeId == received.SourceNode &&
                        edge.Value.Source.PortId == received.SourcePort && edge.Value.Target.NodeId == Id);
                    var inputType = WorkflowPorts.Inputs(node).Single(port => port.Id == incoming.Value.Target.PortId).DataType;
                    if (received.DataType != inputType) throw new InvalidOperationException("Connected workflow data type does not match the receiving node.");
                    var transferData = received.SequenceLineage is { } sequenceLineage
                        ? JsonSerializer.Serialize(new { value = message, sequenceLineage })
                        : message;
                    await Emit(ExecutionEventKinds.Transfer, Id, invocation, incoming.Key, transferData);
                    incomingPort = incoming.Value.Target.PortId;
                }
            }
            if (node.Type == NodeTypes.ParallelJoin)
            {
                await joinActivation!.Execution.WaitAsync(cancellationToken);
                try
                {
                    joinActivation.ThrowIfFailed();
                    var configurable = UsesConfigurableParallelGraph;
                    var joinResult = configurable
                        ? CollectConfigurableParallelJoinInput(joinActivation, incomingPort!, received)
                        : CollectParallelJoinInput(joinActivation, incomingPort!, message) is var legacy
                            ? (legacy.Started, legacy.Complete, legacy.Result, legacy.ReceivedCount, ParallelGraphLimits.MaximumBranches)
                            : throw new InvalidOperationException("Parallel join could not read its branch result.");
                    var (started, complete, result, receivedCount, expectedCount) = joinResult;
                    var progress = configurable
                        ? complete ? $"All {expectedCount} branch results received." : $"Received {receivedCount} of {expectedCount} branch results; waiting for the others."
                        : complete ? "Both branch results received." : $"Received {receivedCount} of 2 branch results; waiting for the other branch.";
                    if (started) await Emit(ExecutionEventKinds.NodeStarted, Id, invocation,
                        data: configurable ? $"Waiting for {expectedCount} parallel branch results." : "Waiting for both parallel branch results.");
                    if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && configurable)
                    {
                        var arrival = CreateParallelJoinArrivalEvidence(Id, node.ParallelJoin!, incomingPort!, received);
                        await Emit(ExecutionEventKinds.ParallelJoinArrival, Id, arrival.ForkActivationId,
                            data: arrival.Serialize());
                    }
                    await Emit(ExecutionEventKinds.ParallelJoinProgress, Id, invocation, data: progress);
                    if (!complete) return new("", Id, "parallel.pending", DataType: "json",
                        ActivationFrame: received.ActivationFrame,
                        ParallelActivationId: received.ParallelActivationId,
                        ParallelBranchId: received.ParallelBranchId,
                        ParallelForkNodeId: received.ParallelForkNodeId,
                        ParallelForkLineage: received.ParallelForkLineage);
                    if (deferUnifiedJoinCommitToReceiverBatch &&
                        revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && configurable)
                    {
                        var deferredJoinedContext = RestoreParentForkContext(received, node.ParallelJoin?.ForkNodeId);
                        var joinedMessage = new GraphMessage(result!, Id, "then", DataType: "json",
                            LoopIteration: received.LoopIteration,
                            ParallelActivationId: deferredJoinedContext.ActivationId,
                            ParallelBranchId: deferredJoinedContext.BranchId,
                            ParallelForkNodeId: deferredJoinedContext.ForkNodeId,
                            ParallelForkLineage: deferredJoinedContext.Lineage,
                            SequenceLineage: received.SequenceLineage,
                            ActivationFrame: received.ActivationFrame);
                        if (!pendingParallelJoinCompletions.TryAdd(joinActivation!.Key,
                                new(invocation, result!, joinedMessage)))
                            throw new InvalidOperationException("A parallel Join activation attempted to commit more than once in one delivery batch.");
                        // The Join output is dispatched only after Agent Framework has
                        // delivered every message in this receiver's current superstep.
                        return new("", Id, "parallel.pending", DataType: "json",
                            ActivationFrame: received.ActivationFrame,
                            ParallelActivationId: received.ParallelActivationId,
                            ParallelBranchId: received.ParallelBranchId,
                            ParallelForkNodeId: received.ParallelForkNodeId,
                            ParallelForkLineage: received.ParallelForkLineage);
                    }
                    if (configurable)
                    {
                        using var document = JsonDocument.Parse(result!);
                        dataEvaluator!.SetRuntimeOutput(Id, "out", "json", document.RootElement.Clone());
                    }
                    await Emit(ExecutionEventKinds.NodeCompleted, Id, invocation, null, result);
                    var joinedContext = RestoreParentForkContext(received, node.ParallelJoin?.ForkNodeId);
                    return new(result!, Id, configurable ? "then" : "out", DataType: "json",
                        LoopIteration: received.LoopIteration,
                        ParallelActivationId: joinedContext.ActivationId,
                        ParallelBranchId: joinedContext.BranchId,
                        ParallelForkNodeId: joinedContext.ForkNodeId,
                        ParallelForkLineage: joinedContext.Lineage,
                        SequenceLineage: received.SequenceLineage,
                        ActivationFrame: received.ActivationFrame);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    joinActivation!.MarkFailed();
                    pendingParallelJoinCompletions.TryRemove(joinActivation.Key, out _);
                    await Emit(ExecutionEventKinds.NodeCancelled, Id, invocation, null, "Parallel join cancelled.");
                    throw;
                }
                catch
                {
                    joinActivation!.MarkFailed();
                    pendingParallelJoinCompletions.TryRemove(joinActivation.Key, out _);
                    await Emit(ExecutionEventKinds.NodeFailed, Id, invocation, null, "Parallel join failed.");
                    throw;
                }
                finally { joinActivation!.Execution.Release(); }
            }
            if (!internalTerminationHandoff)
            {
                var nodeStartData = IsDirectMcpNode(Id) || IsDirectMcpNode(received.SourceNode)
                    ? AddSequenceLineage(SerializeRedactedPayload(message))
                    : message;
                await Emit(ExecutionEventKinds.NodeStarted, Id, invocation, null, nodeStartData);
            }
            boundaryTracker?.BeginHandler(Id, received.SourceNode, received.SourcePort, received.LoopIteration);
            try
            {
                if (afterNodeStarted is not null)
                    await afterNodeStarted(Id, cancellationToken);
                if (activationBreakNode)
                {
                    var frame = received.ActivationFrame
                        ?? throw new InvalidOperationException("The activation proof Break has no active frame.");
                    var request = new StructuredActivationBreakRequest(Id, frame.Id, frame.ScopeId);
                    if (!frame.BreakScope.TryRequest(request))
                        throw new InvalidOperationException("This activation already requested Break.");
                    await Emit(ExecutionEventKinds.NodeCompleted, Id, invocation,
                        data: JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                    if (received.SequenceLineage is { } sequenceLineage && onSequenceBreakRequested is not null)
                        await onSequenceBreakRequested(sequenceLineage, request);
                    return new(string.Empty, Id, "out", DataType: "string", HasValue: false,
                        SequenceLineage: received.SequenceLineage, ActivationFrame: frame,
                        ActivationBreakRequest: request);
                }
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) && node.Type == NodeTypes.Output &&
                    !internalTerminationHandoff && (received.SequenceLineage is null ||
                        revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
                        revision.Definition.Connections.Values.Any(edge => edge.Target.NodeId == Id && edge.Target.PortId == "in") ||
                        revision.Definition.SchemaVersion is WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonChainGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph &&
                        (revision.Definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph
                            ? SequenceWorkflowCallJsonTopology.IsJsonCompositionGraph(revision.Definition)
                            : revision.Definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonChainGraph
                                ? SequenceWorkflowCallJsonChainTopology.IsJsonCompositionGraph(revision.Definition)
                                : revision.Definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph
                                    ? SequenceWorkflowCallJsonArrayTopology.Analyze(revision.Definition).IsValid
                                    : revision.Definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph
                                        ? SequenceWorkflowCallJsonControlTopology.Analyze(revision.Definition).IsValid
                                        : SequenceWorkflowCallJsonMergeTopology.Analyze(revision.Definition).IsValid)))
                {
                    outputEvaluation = dataEvaluator!.ResolveInput(Id, "in");
                    message = outputEvaluation.Result.DataType switch
                    {
                        "string" when outputEvaluation.Result.Value is string outputValue => outputValue,
                        "number" when outputEvaluation.Result.Value is double numberValue && double.IsFinite(numberValue) => numberValue.ToString("R", CultureInfo.InvariantCulture),
                        "integer" when outputEvaluation.Result.Value is long integerValue => integerValue.ToString(CultureInfo.InvariantCulture),
                        "boolean" when outputEvaluation.Result.Value is bool booleanValue => booleanValue ? "true" : "false",
                        "json" when outputEvaluation.Result.Value is JsonElement jsonValue => jsonValue.GetRawText(),
                        _ when WorkflowDataTypes.TryGetArrayElementType(outputEvaluation.Result.DataType, out _) &&
                            outputEvaluation.Result.Value is JsonElement { ValueKind: JsonValueKind.Array } arrayValue => arrayValue.GetRawText(),
                        _ => throw new InvalidOperationException("An Output node requires a supported scalar, JSON, or bounded array value.")
                    };
                }
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) && node.Type == NodeTypes.BooleanBranch)
                    branchEvaluation = dataEvaluator!.ResolveBranchCondition(Id);
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) && node.Type == NodeTypes.VariableSet)
                    variableSetEvaluation = dataEvaluator!.ResolveInput(Id, "value");
                if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && node.Type == NodeTypes.Loop &&
                    LoopDataTopologyAnalyzer.Analyze(revision.Definition) is { } dataLoop)
                {
                    var connectionId = received.LoopIteration == 0
                        ? dataLoop.InitialInputConnectionId
                        : dataLoop.BodyReturnConnectionId;
                    outputEvaluation = dataEvaluator!.ResolveInputConnection(connectionId);
                    message = outputEvaluation.Result.Value as string ??
                        throw new InvalidOperationException("A data-carried loop requires a string value.");
                }
                DataInputEvaluation? forEachArrayEvaluation = null;
                if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
                    node.Type == NodeTypes.ForEach && received.ActivationFrame?.FindLoop(Id) is null)
                    forEachArrayEvaluation = dataEvaluator!.ResolveInput(Id, "array");
                foreach (var value in (outputEvaluation?.Evaluations ?? []).Concat(forEachArrayEvaluation?.Evaluations ?? []).Concat(branchEvaluation?.Evaluations ?? []).Concat(variableSetEvaluation?.Evaluations ?? []))
                {
                    dataEvaluator!.RecordEvidenceBudget(value);
                    await Emit(ExecutionEventKinds.DataEvaluated, value.NodeId, invocation,
                        value.ConnectionId is null ? null : $"data:{value.ConnectionId}", SerializeDataEventEvidence(value));
                }
                if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
                    node.Type is NodeTypes.Condition or NodeTypes.Merge or NodeTypes.Approval or NodeTypes.Agent or NodeTypes.WorkflowCall or
                        NodeTypes.SequenceUppercase or NodeTypes.SequenceReverse or NodeTypes.TextTemplate or NodeTypes.McpTool &&
                    !(node.Type == NodeTypes.McpTool && received.Approval is not null) &&
                    revision.Definition.Connections.Values.Any(edge => edge.Target.NodeId == Id && edge.Target.PortId == "in"))
                {
                    var evaluation = dataEvaluator!.ResolveInput(Id, "in", received.ActivationFrame,
                        node.Type == NodeTypes.Merge ? received.SourceNode : null,
                        node.Type == NodeTypes.Merge ? received.SourcePort : null);
                    message = evaluation.Result.Value switch
                    {
                        string text => text,
                        JsonElement json => json.GetRawText(),
                        _ => throw new InvalidOperationException("The execution input requires string or JSON data.")
                    };
                    foreach (var value in evaluation.Evaluations)
                    {
                        dataEvaluator!.RecordEvidenceBudget(value);
                        await Emit(ExecutionEventKinds.DataEvaluated, value.NodeId, invocation,
                            value.ConnectionId is null ? null : $"data:{value.ConnectionId}", SerializeDataEventEvidence(value));
                    }
                }
                var isInterfaceCall = node.Type == NodeTypes.WorkflowInterfaceCall;
                WorkflowInterfaceResolvedOperation? interfaceOperation = null;
                var interfaceInputValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                if (isInterfaceCall)
                {
                    interfaceOperation = WorkflowInterfaceResolver.ResolveOperation(
                        node.WorkflowInterfaceCall!.Implementation, node.WorkflowInterfaceCall.OperationId);
                    foreach (var field in interfaceOperation.Signature.Inputs ?? [])
                    {
                        var evaluation = dataEvaluator!.ResolveInput(Id, field.FieldId);
                        interfaceInputValues.Add(field.FieldId,
                            WorkflowInterfaceFields.ToJsonElement(field.DataType, evaluation.Result.Value));
                        foreach (var value in evaluation.Evaluations)
                        {
                            dataEvaluator!.RecordEvidenceBudget(value);
                            await Emit(ExecutionEventKinds.DataEvaluated, value.NodeId, invocation,
                                value.ConnectionId is null ? null : $"data:{value.ConnectionId}", SerializeDataEventEvidence(value));
                        }
                    }
                    message = WorkflowInterfaceFields.PackInputs(interfaceOperation.Signature, interfaceInputValues);
                }
                WorkflowExecutionResult? childOutcome = null;
                if (node.Type is NodeTypes.WorkflowCall or NodeTypes.WorkflowInterfaceCall)
                {
                    callSettlement?.TryStart();
                    try
                    {
                        WorkflowCallConfiguration? childCall = node.WorkflowCall;
                        if (interfaceOperation is { } resolvedOperation)
                        {
                            var child = resolvedOperation.Workflow;
                            childCall = new WorkflowCallConfiguration(child.WorkflowId, child.RevisionId,
                                child.Version, child.ContentHash, child.Definition);
                        }
                        childOutcome = structuredProofWorkflowCall is null
                            ? await ExecuteWorkflowCall(childCall!, message, cancellationToken,
                                CurrentParameters, activeActivationFrame.Value?.ScopeId ?? scopeId,
                                callScopeCancellation, invocation)
                            : await structuredProofWorkflowCall(childCall!, message, CurrentParameters,
                                activeActivationFrame.Value?.ScopeId ?? scopeId, cancellationToken);
                        callSettlement?.TrySettleChild(childOutcome.OutcomeUnknown
                            ? SequenceWorkflowCallSettlementState.Unknown
                            : childOutcome.Failed
                                ? SequenceWorkflowCallSettlementState.Failed
                                : SequenceWorkflowCallSettlementState.Completed);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        callSettlement?.TrySettleChild(SequenceWorkflowCallSettlementState.Cancelled);
                        throw;
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // A child-local scope cancelled the nested run while this run continues. The call
                        // settles as Cancelled rather than Failed, and execution keeps flowing through the
                        // deterministic sequence termination path instead of escaping the OCE.
                        callSettlement?.TrySettleChild(SequenceWorkflowCallSettlementState.Cancelled);
                        childOutcome = new WorkflowExecutionResult(null, Terminated: true, Cancelled: true, HasOutput: false);
                    }
                    catch
                    {
                        callSettlement?.TrySettleChild(SequenceWorkflowCallSettlementState.Failed);
                        throw;
                    }
                }
                if (recordSequenceTerminal is not null && received.SequenceLineage is { } childLineage &&
                    childOutcome is { Failed: true })
                    await recordSequenceTerminal(childLineage, SequenceTerminalState.Failed);
                else if (recordSequenceTerminal is not null && received.SequenceLineage is { } cancelledLineage &&
                         childOutcome is { Cancelled: true })
                    await recordSequenceTerminal(cancelledLineage, SequenceTerminalState.Cancelled);
                else if (recordSequenceTerminal is not null && received.SequenceLineage is { } terminatedLineage &&
                         childOutcome is { Terminated: true })
                    await recordSequenceTerminal(terminatedLineage, SequenceTerminalState.Completed);
                if (node.Type == NodeTypes.VariableSet)
                {
                    var currentVariableStore = activationVariableStore?.Invoke(received.ActivationFrame?.Id) ?? variableStore;
                    if (currentVariableStore is null || variableSetEvaluation is null || node.VariableId is not { } variableId)
                        throw new InvalidOperationException("The variable store or Set value is unavailable.");
                    if (!currentVariableStore.TryRead(variableId, out var previous))
                        throw new InvalidOperationException($"Variable '{variableId}' is not declared.");
                    WorkflowVariableValue written;
                    try
                    {
                        written = currentVariableStore.Write(variableId, variableSetEvaluation.Result.DataType,
                            variableSetEvaluation.Result.Value, cancellationToken);
                    }
                    catch (WorkflowArrayEvidenceBudgetExceededException exception)
                    {
                        throw new GraphDataEvaluationException(Id, exception.Message, exception);
                    }
                    // Production variable state belongs to the workflow store across loop passes;
                    // its iteration is explicit in the payload, while ScopeId remains the store scope.
                    await Emit(ExecutionEventKinds.VariableWritten, Id, invocation, null, JsonSerializer.Serialize(new
                    {
                        variableId,
                        dataType = written.DataType,
                        previousValue = previous.Value,
                        value = written.Value,
                        version = written.Version,
                        loopIteration = received.LoopIteration
                    }), useStorageScope: !variableEvidenceUsesActivationScope);
                }
                if (node.Type == NodeTypes.VariableGet)
                {
                    var currentVariableStore = activationVariableStore?.Invoke(received.ActivationFrame?.Id) ?? variableStore;
                    if (currentVariableStore is null || dataEvaluator is null || node.VariableId is not { } variableId || !currentVariableStore.TryRead(variableId, out var current))
                        throw new InvalidOperationException("The variable store or Get variable is unavailable.");
                    try { currentVariableStore.RecordReadEvidence(current); }
                    catch (WorkflowArrayEvidenceBudgetExceededException exception)
                    {
                        throw new GraphDataEvaluationException(Id, exception.Message, exception);
                    }
                    dataEvaluator.SetRuntimeOutput(Id, "out", current.DataType, current.Value);
                    await Emit(ExecutionEventKinds.VariableRead, Id, invocation, null, JsonSerializer.Serialize(new
                    {
                        variableId,
                        dataType = current.DataType,
                        value = current.Value,
                        version = current.Version,
                        loopIteration = received.LoopIteration
                    }), useStorageScope: !variableEvidenceUsesActivationScope);
                }
                if (node.Type == NodeTypes.Wait)
                {
                    var latentWait = latentWaits is not null && string.Equals(node.Wait?.Mode, WorkflowWaitModes.Latent, StringComparison.Ordinal);
                    if (!latentWait && gate is not IWorkflowWaitGate) throw new InvalidOperationException(WaitUnsupportedMessage);
                    // Inside a Loop or For Each body only: the iteration and the same evidence scope the node's own events use. A child
                    // runner prefixes that with the scope of its call (Decision 0081, "Sub-workflow Wait"), exactly as the parent's recorder
                    // prefixes the child's own events, and names its call path so the host can find the owning definition.
                    var frameScope = received.ActivationFrame is null ? null : activeActivationFrame.Value?.ScopeId ?? scopeId;
                    var waitRequest = new WorkflowWaitRequest(Id, invocation,
                        TimeSpan.FromMilliseconds(node.Wait?.DurationMilliseconds ?? throw new InvalidOperationException("A Wait node requires a configured duration.")),
                        LoopIteration: received.ActivationFrame is null ? null : received.LoopIteration,
                        ScopeId: JoinScope(waitScopePrefix, frameScope),
                        WorkflowPath: workflowPath.IsEmpty ? null : workflowPath,
                        CallInvocationId: workflowPath.IsEmpty ? null : waitCallInvocationId);
                    // Decision 0081 increment 3: a latent Wait parks and ends this handler; its continuation completes the node later.
                    if (latentWait)
                        return await ParkLatentWaitAsync(received, invocation, waitRequest, workflowContext, cancellationToken);
                    await ((IWorkflowWaitGate)gate!).WaitAsync(waitRequest, cancellationToken);
                }
                var resultAvailable = received.HasValue;
                if (node.Type is NodeTypes.WorkflowCall or NodeTypes.WorkflowInterfaceCall)
                    resultAvailable = childOutcome?.HasOutput == true;
                var result = node.Type switch
                {
                    NodeTypes.Input when node.InputDataType == "json" => NormalizeJson(Id, RequireShape(Id, node, message)),
                    NodeTypes.BooleanBranch => string.Empty,
                    NodeTypes.Output when node.OutputShape is { } outputShape && node.OutputDataType == WorkflowDataTypes.Json => CanonicalizeShapedOutput(Id, outputShape, message),
                    NodeTypes.Input or NodeTypes.Output or NodeTypes.Condition or NodeTypes.Merge or NodeTypes.Approval or NodeTypes.Loop or NodeTypes.ForEach or NodeTypes.Break or NodeTypes.LoopBody or NodeTypes.VariableGet or NodeTypes.VariableSet or NodeTypes.Wait => message,
                    NodeTypes.Terminate => string.Empty,
                    NodeTypes.JsonSelectString => SelectJsonText(message, node.JsonPropertySelection!.Pointer),
                    NodeTypes.JsonProject => ProjectJson(message, node.JsonProjection!),
                    NodeTypes.ParallelBranch => message,
                    NodeTypes.ParallelFork => message,
                    NodeTypes.TextTemplate => PromptRendering.Render(node.TextTemplate!, message, CurrentParameters),
                    NodeTypes.WorkflowValue => CurrentParameters is null || !CurrentParameters.TryGetValue(node.ParameterId!, out var value)
                        ? throw new InvalidOperationException("The workflow parameter was not resolved for this run.") : value,
                    NodeTypes.Uppercase => message.ToUpperInvariant(),
                    NodeTypes.SequenceUppercase => message.ToUpperInvariant(),
                    NodeTypes.SequenceReverse => string.Concat(message.EnumerateRunes().Reverse()),
                    NodeTypes.Reverse => string.Concat(message.EnumerateRunes().Reverse()),
                    NodeTypes.McpTool => revision.Definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.DirectMcpGraph or WorkflowSchemaVersions.DirectMcpPinsGraph or WorkflowSchemaVersions.SequencePathGraph or WorkflowSchemaVersions.SequenceAgentPathGraph or WorkflowSchemaVersions.SequenceTransformPathGraph or WorkflowSchemaVersions.SequenceReversePathGraph or WorkflowSchemaVersions.SequenceTransformChainGraph or WorkflowSchemaVersions.SequenceWorkflowCallGraph or WorkflowSchemaVersions.SequenceWorkflowCallTransformGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonChainGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph or WorkflowSchemaVersions.NumberGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph
                        ? await InvokeDirectMcpTool(message, invocation, toolArgumentEvaluations, received.Approval is not null,
                            received.SequenceLineage, cancellationToken)
                        : await InvokeTool(message, invocation, cancellationToken),
                    NodeTypes.WorkflowCall => childOutcome?.Output ?? string.Empty,
                    NodeTypes.WorkflowInterfaceCall => childOutcome?.Output ?? string.Empty,
                    NodeTypes.Agent => agents is null ? throw new InvalidOperationException("No agent executor is configured.") :
                        await agents.ExecuteAsync(new NodeInvocationContext(runId, revision, Id, invocation,
                            (kind, data) => Emit(kind, Id, invocation, null, AddSequenceLineage(data)))
                        {
                            Parameters = CurrentParameters,
                            RecordWithInvocation = (eventInvocationId, kind, data) => Emit(kind, Id, eventInvocationId, null, AddSequenceLineage(data)),
                        CollaborationPhase = CollaborationGrant(Id, received.ParallelBranchId, activeCollaborationRuntime)?.Phase,
                        CollaborationRole = CollaborationGrant(Id, received.ParallelBranchId, activeCollaborationRuntime) is { } collaborationGrant
                            ? activeCollaborationRuntime!.IsPhased ? collaborationGrant.Role : collaborationGrant.Phase
                            : null,
                            ProposeAgentRoute = routeSelection is null ? null : async routeId =>
                            {
                                await Emit(ExecutionEventKinds.AgentRouteProposed, Id, invocation, null, JsonSerializer.Serialize(new { routeId }));
                                if (!routeSelection.Propose(routeId))
                                    await Emit(ExecutionEventKinds.AgentRouteRejected, Id, invocation, null,
                                        JsonSerializer.Serialize(new { routeId, reason = routeSelection.RejectionReason }));
                            },
                            CollaborationSendChannels = CollaborationChannels(Id, received.ParallelBranchId, ParallelCollaborationRoles.Publish, activeCollaborationRuntime),
                            CollaborationReadChannels = CollaborationChannels(Id, received.ParallelBranchId, ParallelCollaborationRoles.Read, activeCollaborationRuntime),
                            CollaborationSend = activeCollaborationRuntime is null || received.ParallelBranchId is not { } publishBranch ||
                                CollaborationGrant(Id, publishBranch, activeCollaborationRuntime) is not { } publishGrant ||
                                (activeCollaborationRuntime.IsPhased ? publishGrant.Role != ParallelCollaborationRoles.Publish : publishGrant.Phase != ParallelCollaborationPhases.Publish) ? null :
                                (channel, content, token) => activeCollaborationRuntime.PublishAsync(Id, publishBranch, publishGrant.Phase, channel, content, invocation, token),
                            CollaborationRead = activeCollaborationRuntime is null || received.ParallelBranchId is not { } readBranch ||
                                CollaborationGrant(Id, readBranch, activeCollaborationRuntime) is not { } readGrant ||
                                (activeCollaborationRuntime.IsPhased ? readGrant.Role != ParallelCollaborationRoles.Read : readGrant.Phase != ParallelCollaborationRoles.Read) ? null :
                                (channel, token) => activeCollaborationRuntime.ReadAsync(Id, readBranch, readGrant.Phase, channel, invocation, token)
                        }, message, cancellationToken),
                    _ => throw new InvalidOperationException("Unsupported executor type.")
                };
                foreach (var evaluation in toolArgumentEvaluations.SelectMany(item => item.Evaluations))
                {
                    dataEvaluator!.RecordEvidenceBudget(evaluation);
                    await Emit(ExecutionEventKinds.DataEvaluated, evaluation.NodeId, invocation,
                        evaluation.ConnectionId is null ? null : $"data:{evaluation.ConnectionId}", SerializeDataEventEvidence(evaluation));
                }
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) && node.Type == NodeTypes.Agent)
                {
                    var structuredResult = node.Agent?.RequireStructuredResult == true;
                    object runtimeValue = structuredResult
                        ? JsonDocument.Parse(result).RootElement.Clone()
                        : result;
                    dataEvaluator?.SetRuntimeOutput(Id, "out", structuredResult ? "json" : "string", runtimeValue);
                }
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) && node.Type == NodeTypes.McpTool)
                    dataEvaluator?.SetRuntimeOutput(Id, "out", "string", result);
                if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && node.Type == NodeTypes.LoopBody)
                    dataEvaluator?.SetRuntimeOutput(Id, "out", "string", result);
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) && node.Type == NodeTypes.WorkflowCall &&
                    childOutcome?.HasOutput == true && WorkflowPorts.Outputs(node).SingleOrDefault()?.DataType == WorkflowDataTypes.Json)
                {
                    using var childJson = JsonDocument.Parse(result, new JsonDocumentOptions { MaxDepth = 32 });
                    dataEvaluator?.SetRuntimeOutput(Id, "out", WorkflowDataTypes.Json, childJson.RootElement.Clone());
                }
                if (isInterfaceCall && childOutcome?.HasOutput == true)
                {
                    var projected = WorkflowInterfaceFields.ProjectOutputs(interfaceOperation!.Signature, result);
                    foreach (var field in interfaceOperation.Signature.Outputs ?? [])
                        dataEvaluator!.SetRuntimeOutput(Id, field.FieldId, field.DataType,
                            WorkflowInterfaceFields.ToWorkflowValue(field.DataType, projected[field.FieldId]));
                }
                if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
                    node.Type is NodeTypes.Condition or NodeTypes.Merge or NodeTypes.Approval or NodeTypes.WorkflowCall or
                        NodeTypes.SequenceUppercase or NodeTypes.SequenceReverse or NodeTypes.TextTemplate &&
                    childOutcome?.HasOutput != false &&
                    !(node.Type == NodeTypes.WorkflowCall && WorkflowPorts.Outputs(node).SingleOrDefault()?.DataType == WorkflowDataTypes.Json))
                    dataEvaluator?.SetRuntimeOutput(Id, "out", "string", result);
                if (routeSelection is not null) agentRouteId = routeSelection.Commit();
                WorkflowApprovalPermit? permit = null;
                if (node.Type == NodeTypes.Approval)
                {
                    if (gate is not IWorkflowApprovalGate approvals) throw new InvalidOperationException("No approval coordinator is configured.");
                    var approvalEdges = WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition)
                        ? revision.Definition.ExecutionConnections!.Values
                        : revision.Definition.Connections.Values;
                    var targetId = approvalEdges.Single(e => e.Source.NodeId == Id).Target.NodeId;
                    var target = revision.Definition.Nodes[targetId];
                    if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph)
                    {
                        message = ResolveDirectMcpArguments(target, targetId, message, toolArgumentEvaluations).GetRawText();
                        foreach (var evaluation in toolArgumentEvaluations.SelectMany(item => item.Evaluations))
                        {
                            dataEvaluator!.RecordEvidenceBudget(evaluation);
                            await Emit(ExecutionEventKinds.DataEvaluated, evaluation.NodeId, invocation,
                            evaluation.ConnectionId is null ? null : $"data:{evaluation.ConnectionId}", SerializeDataEventEvidence(evaluation));
                        }
                    }
                    var action = new WorkflowApprovalAction(runId, rootRevision.RevisionId, rootRevision.ContentHash, Id, invocation,
                        targetId, Guid.NewGuid(), target.Tool!, message, WorkflowApprovalAction.HashInput(message))
                    {
                        ExecutingRevisionId = revision.RevisionId == rootRevision.RevisionId ? null : revision.RevisionId,
                        ExecutingWorkflowHash = revision.ContentHash == rootRevision.ContentHash ? null : revision.ContentHash,
                        WorkflowPath = workflowPath.IsEmpty ? null : workflowPath,
                        // Decision 0075 (experimental): the runner, not the gate, generates the per-request salt and commitment.
                        Protection = gate is IWorkflowApprovalPayloadPolicy { ProtectApprovalPayloads: true } ? ApprovalPayloadProtection.Create(message) : null
                    };
                    permit = await approvals.WaitForApprovalAsync(action, node.Approval!.Prompt, cancellationToken);
                    if (permit.TargetInvocationId != action.TargetInvocationId || permit.ActionHash != action.ComputeBoundHash() || permit.RequestId == Guid.Empty)
                        throw new InvalidOperationException("The approval permit does not match the recorded action.");
                    if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph)
                    {
                        result = message;
                        dataEvaluator?.SetRuntimeOutput(Id, "out", "string", result);
                    }
                }
                var port = agentRouteId is null ? "out" : AgentExecutionRouteLimits.PinId(agentRouteId);
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) && node.Type == NodeTypes.Input) port = "then";
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) && node.Type == NodeTypes.McpTool) port = "then";
                if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && node.Type == NodeTypes.WorkflowInterfaceCall) port = "then";
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) && node.Type is NodeTypes.SequenceUppercase or NodeTypes.SequenceReverse) port = "then";
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) && node.Type is NodeTypes.VariableGet or NodeTypes.VariableSet or NodeTypes.LoopBody or NodeTypes.Wait) port = "then";
                if (UsesConfigurableParallelGraph && node.Type == NodeTypes.ParallelBranch) port = "then";
                if (WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) &&
                    node.Type is (NodeTypes.Merge or NodeTypes.Approval)) port = "then";
                if (node.Type == NodeTypes.BooleanBranch)
                {
                    var condition = branchEvaluation!.Result;
                    port = (bool)condition.Value ? "true" : "false";
                    var decisionEvidence = revision.Definition.SchemaVersion is (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.BranchLocalParallelGraph) && received.ParallelBranchId is { } decisionBranch
                        ? JsonSerializer.Serialize(new
                        {
                            port,
                            parallelActivationId = received.ParallelActivationId,
                            branchId = decisionBranch,
                            forkNodeId = received.ParallelForkNodeId
                        })
                        : JsonSerializer.Serialize(new { port });
                    await Emit(ExecutionEventKinds.BranchSelected, Id, invocation, null,
                        AddSequenceLineage(decisionEvidence));
                    if (activationFrameOwner is not null && received.ActivationFrame is { } deciderFrame &&
                        revision.Definition.ExecutionConnections!.Values.Any(edge => edge.Source.NodeId == Id &&
                            edge.Source.PortId == port && revision.Definition.Nodes[edge.Target.NodeId].Type == NodeTypes.Break))
                        await activationFrameOwner.DrainPassForBreakAsync(Id, deciderFrame.ScopeId, received.DispatchTicketId,
                            revision.Definition, requestOnly: true, cancellationToken);
                }
                if (node.Type == NodeTypes.Condition)
                {
                    port = node.Condition!.Evaluate(message) ? "true" : "false";
                    if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph)
                        dataEvaluator?.SetRuntimeOutput(Id, port, "string", result);
                    await Emit(ExecutionEventKinds.BranchSelected, Id, invocation, null,
                        AddSequenceLineage(JsonSerializer.Serialize(new { port })));
                }
                var nextLoopIteration = received.LoopIteration;
                var loopIterationForEvidence = received.LoopIteration;
                var nextActivationFrame = received.ActivationFrame;
                string? continuationSource = null;
                var breakDrained = false;
                if (node.Type == NodeTypes.Break)
                {
                    // A Break ends its enclosing For each. The validator guarantees a linear body path, so the
                    // pass frame is the For each's own frame and nothing else can be in flight inside it.
                    var passFrame = received.ActivationFrame
                        ?? throw new InvalidOperationException($"Break '{Id}' ran outside a For each pass.");
                    continuationSource = passFrame.LoopNodeId;
                    if (!revision.Definition.Nodes.TryGetValue(continuationSource, out var breakOwner) || breakOwner?.Type != NodeTypes.ForEach)
                        throw new InvalidOperationException($"Break '{Id}' is not inside a For each pass.");
                    // Finish draining this pass: its Fork siblings were cancelled when the branch selected this Break, and any
                    // that started late (their message arrived in this superstep) are cancelled and awaited here.
                    if (activationFrameOwner is not null)
                    {
                        await activationFrameOwner.DrainPassForBreakAsync(Id, passFrame.ScopeId, received.DispatchTicketId,
                            revision.Definition, requestOnly: false, cancellationToken);
                        // Everything in the pass has settled. A top-level For each continues in its last pass frame's scope,
                        // so downstream nodes must not inherit the cancelled token (nor can the scope be closed).
                        breakDrained = activationFrameOwner.IsFrameCancelled(passFrame.ScopeId);
                        activationFrameOwner.ResetFrameCancellation(passFrame.ScopeId);
                    }
                    loopIterationForEvidence = passFrame.Index;
                    await Emit(ExecutionEventKinds.LoopIterationCompleted, continuationSource, invocation, null,
                        JsonSerializer.Serialize(new { iteration = passFrame.Index, outcome = "break" }), passFrame.ScopeId);
                    port = "completed";
                    dataEvaluator?.PromoteRuntimeOutputs(passFrame, passFrame.Parent);
                    nextActivationFrame = passFrame.Parent;
                    nextLoopIteration = passFrame.Parent?.Index ?? 0;
                    await Emit(ExecutionEventKinds.LoopStopped, continuationSource, invocation, null,
                        breakDrained
                            ? JsonSerializer.Serialize(new { reason = "break", iterations = passFrame.Index, drained = true })
                            : JsonSerializer.Serialize(new { reason = "break", iterations = passFrame.Index }));
                }
                if (node.Type == NodeTypes.ForEach)
                {
                    var elementType = node.ArrayElementType ?? WorkflowDataTypes.Json;
                    var frameOwner = activationFrameOwner
                        ?? throw new InvalidOperationException($"For each '{Id}' has no activation frame owner.");
                    var forEachParent = frameOwner.ResolveLoopParent(Id, received.ActivationFrame);
                    var itemsKey = (forEachParent?.Id, Id);
                    var completedFrame = received.ActivationFrame?.FindLoop(Id);
                    if (completedFrame is null)
                    {
                        var array = forEachArrayEvaluation!.Result.Value is JsonElement { ValueKind: JsonValueKind.Array } element
                            ? element.Clone()
                            : throw new InvalidOperationException($"For each '{Id}' requires a bounded array.");
                        if (array.GetArrayLength() > WorkflowJsonArrayLimits.MaximumItems)
                            throw new InvalidOperationException($"For each '{Id}' array exceeds {WorkflowJsonArrayLimits.MaximumItems} items.");
                        forEachItems[itemsKey] = array;
                    }
                    var items = forEachItems.TryGetValue(itemsKey, out var activationItems)
                        ? activationItems
                        : throw new InvalidOperationException($"For each '{Id}' has no active array.");
                    var completedIteration = completedFrame?.Index ?? 0;
                    loopIterationForEvidence = completedIteration;
                    if (completedFrame is not null)
                    {
                        activationFrameOwner?.EnsureFrameSettled(completedFrame.ScopeId, received.DispatchTicketId);
                        activationFrameOwner?.SettleBarrierPass(completedFrame);
                        await Emit(ExecutionEventKinds.LoopIterationCompleted, Id, invocation, null,
                            JsonSerializer.Serialize(new { iteration = completedIteration }), completedFrame.ScopeId);
                    }
                    if (completedIteration < items.GetArrayLength())
                    {
                        var element = items[completedIteration];
                        port = "body";
                        nextLoopIteration = completedIteration + 1;
                        var frameParameters = CurrentParameters?.ToImmutableSortedDictionary(StringComparer.Ordinal)
                            ?? ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);
                        var bodyFrame = frameOwner.CreateBodyPass(Id, nextLoopIteration, WorkflowJsonArrayLimits.MaximumItems,
                            element.ValueKind == JsonValueKind.String ? element.GetString()! : element.GetRawText(),
                            frameParameters, forEachParent);
                        var typedItem = TypedForEachItem(elementType, element);
                        dataEvaluator?.SetRuntimeOutput(Id, "item", elementType, typedItem, bodyFrame);
                        dataEvaluator?.SetRuntimeOutput(Id, "index", WorkflowDataTypes.Integer, (long)completedIteration, bodyFrame);
                        nextActivationFrame = bodyFrame;
                        await Emit(ExecutionEventKinds.LoopIterationStarted, Id, invocation, null,
                            JsonSerializer.Serialize(new { iteration = nextLoopIteration, maximumIterations = items.GetArrayLength() }),
                            bodyFrame.ScopeId);
                        boundaryTracker?.SetForEach(new ForEachCheckpointState(Id, JsonSerializer.Serialize(items),
                            bodyFrame.Id, nextLoopIteration));
                    }
                    else
                    {
                        port = "completed";
                        forEachItems.TryRemove(itemsKey, out _);
                        boundaryTracker?.SetForEach(null);
                        dataEvaluator?.PromoteRuntimeOutputs(received.ActivationFrame, forEachParent);
                        nextActivationFrame = forEachParent;
                        nextLoopIteration = forEachParent?.Index ?? 0;
                        await Emit(ExecutionEventKinds.LoopStopped, Id, invocation, null,
                            JsonSerializer.Serialize(new { reason = "array-exhausted", iterations = items.GetArrayLength(),
                                maximumIterations = items.GetArrayLength() }));
                    }
                }
                if (node.Type == NodeTypes.Loop)
                {
                    var loop = node.Loop!;
                    StructuredActivationFrame? loopParentFrame = null;
                    if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph)
                    {
                        loopParentFrame = (activationFrameOwner
                            ?? throw new InvalidOperationException($"Loop '{Id}' has no activation frame owner."))
                            .ResolveLoopParent(Id, received.ActivationFrame);
                    }
                    if (arrayIterationFeedbackProof is { } arrayProof && arrayProof.LoopNodeId == Id)
                    {
                        var completedFrame = received.ActivationFrame?.FindLoop(Id);
                        var completedIteration = completedFrame?.Index ?? 0;
                        loopIterationForEvidence = completedIteration;
                        if (completedFrame is not null)
                            await Emit(ExecutionEventKinds.LoopIterationCompleted, Id, invocation, null,
                                JsonSerializer.Serialize(new { iteration = completedIteration }),
                                completedFrame.ScopeId);

                        var nextItemIndex = completedIteration;
                        if (nextItemIndex < arrayProof.ItemCount)
                        {
                            port = "body";
                            nextLoopIteration = nextItemIndex + 1;
                            var frameParameters = CurrentParameters?.ToImmutableSortedDictionary(StringComparer.Ordinal)
                                ?? ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);
                            var bodyFrame = (activationFrameOwner
                                ?? throw new InvalidOperationException($"Loop '{Id}' has no activation frame owner."))
                                .CreateBodyPass(Id, nextLoopIteration, loop.MaximumIterations,
                                    result, frameParameters, loopParentFrame);
                            nextActivationFrame = bodyFrame with
                            {
                                Parameters = bodyFrame.BindIteratorValues(revision.Definition,
                                    itemParameterId: null, indexParameterId: arrayProof.IndexParameterId,
                                    zeroBasedIndex: nextItemIndex)
                            };
                            result = bodyFrame.Item;
                            await Emit(ExecutionEventKinds.LoopIterationStarted, Id, invocation, null,
                                JsonSerializer.Serialize(new { iteration = nextLoopIteration,
                                    maximumIterations = arrayProof.ItemCount }), nextActivationFrame.ScopeId);
                        }
                        else
                        {
                            port = "done";
                            dataEvaluator?.PromoteRuntimeOutputs(received.ActivationFrame, loopParentFrame);
                            nextActivationFrame = loopParentFrame ?? received.ActivationFrame;
                            nextLoopIteration = loopParentFrame?.Index ?? 0;
                            await Emit(ExecutionEventKinds.LoopStopped, Id, invocation, null,
                                JsonSerializer.Serialize(new { reason = "array-exhausted",
                                    iterations = arrayProof.ItemCount,
                                    maximumIterations = arrayProof.ItemCount }));
                        }
                    }
                    else
                    {
                        var shouldContinue = loop.ContinueWhile.Evaluate(result);
                        // A unified-schema Loop with no frame of its own is on first entry; received.LoopIteration then
                        // carries the enclosing loop's pass, which must not be reported as this loop's iteration.
                        var loopIteration = received.ActivationFrame?.FindLoop(Id)?.Index ??
                            (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph
                                ? 0 : received.LoopIteration);
                        loopIterationForEvidence = loopIteration;
                        nextLoopIteration = loopIteration;
                        if (loopIteration > 0)
                        {
                            var completedPassScope = received.ActivationFrame?.FindLoop(Id)?.ScopeId ?? received.ActivationFrame?.ScopeId;
                            // A pass frame must not complete, and its successor must not be admitted, while work admitted
                            // in that frame is unsettled (the ticket this Loop is processing is excepted).
                            activationFrameOwner?.EnsureFrameSettled(completedPassScope, received.DispatchTicketId);
                            await Emit(ExecutionEventKinds.LoopIterationCompleted, Id, invocation, null,
                                JsonSerializer.Serialize(new { iteration = loopIteration }), completedPassScope);
                        }
                        if (shouldContinue && loopIteration < loop.MaximumIterations)
                        {
                            port = "body";
                            nextLoopIteration = loopIteration + 1;
                            if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph)
                            {
                                var frameParameters = CurrentParameters?.ToImmutableSortedDictionary(StringComparer.Ordinal)
                                    ?? ImmutableSortedDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal);
                                nextActivationFrame = (activationFrameOwner
                                    ?? throw new InvalidOperationException($"Loop '{Id}' has no activation frame owner."))
                                    .CreateBodyPass(Id, nextLoopIteration, loop.MaximumIterations, result,
                                        frameParameters, loopParentFrame);
                            }
                            await Emit(ExecutionEventKinds.LoopIterationStarted, Id, invocation, null,
                                JsonSerializer.Serialize(new { iteration = nextLoopIteration, maximumIterations = loop.MaximumIterations }),
                                nextActivationFrame?.ScopeId);
                        }
                        else
                        {
                            port = "done";
                            var reason = shouldContinue ? "maximum-iterations" : "predicate-false";
                            dataEvaluator?.PromoteRuntimeOutputs(received.ActivationFrame, loopParentFrame);
                            nextActivationFrame = loopParentFrame ?? received.ActivationFrame;
                            nextLoopIteration = loopParentFrame?.Index ?? loopIteration;
                            await Emit(ExecutionEventKinds.LoopStopped, Id, invocation, null,
                                JsonSerializer.Serialize(new { reason, iterations = loopIteration, maximumIterations = loop.MaximumIterations }));
                        }
                    }
                    if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
                        LoopDataTopologyAnalyzer.Analyze(revision.Definition) is not null)
                        dataEvaluator?.SetRuntimeOutput(Id, port, "string", result);
                }
                if (revision.Definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
                    node.Type == NodeTypes.ParallelFork && node.ParallelFork is { } forkConfiguration)
                {
                    var matchingJoins = revision.Definition.Nodes.Where(pair => pair.Value.Type == NodeTypes.ParallelJoin &&
                        pair.Value.ParallelJoin?.ForkNodeId == Id).Select(pair => pair.Key).ToArray();
                    if (matchingJoins.Length == 1)
                    {
                        var activationEvidence = CreateParallelJoinActivationEvidence(Id, matchingJoins[0], invocation,
                            forkConfiguration.Branches, received);
                        await Emit(ExecutionEventKinds.ParallelJoinActivated, Id, invocation, data: activationEvidence.Serialize());
                    }
                }
                if (!internalTerminationHandoff)
                {
                    var outputContainsMcpValue = outputEvaluation?.Evaluations.Any(value =>
                        revision.Definition.Nodes.TryGetValue(value.NodeId, out var producer) && producer?.Type == NodeTypes.McpTool) == true;
                    var completedWithMcpPayload = node.Type == NodeTypes.McpTool ||
                        node.Type == NodeTypes.Output && outputContainsMcpValue;
                    await Emit(ExecutionEventKinds.NodeCompleted, Id, invocation, null,
                        routeSelection is not null ? JsonSerializer.Serialize(new { routeId = agentRouteId, port }) :
                        node.Type == NodeTypes.Loop ? JsonSerializer.Serialize(new { port, iteration = loopIterationForEvidence, maximumIterations = node.Loop!.MaximumIterations }) :
                        node.Type == NodeTypes.ForEach ? JsonSerializer.Serialize(new { port, iteration = loopIterationForEvidence }) :
                        node.Type is NodeTypes.WorkflowCall or NodeTypes.WorkflowInterfaceCall && childOutcome!.Cancelled ? "Nested workflow was cancelled by its own scope." :
                        node.Type is NodeTypes.WorkflowCall or NodeTypes.WorkflowInterfaceCall && childOutcome!.Failed ? "Nested workflow ended at a failure termination." :
                        node.Type is NodeTypes.WorkflowCall or NodeTypes.WorkflowInterfaceCall && childOutcome!.Terminated ? "Nested workflow terminated successfully." :
                        node.Type == NodeTypes.Terminate && node.Termination?.Outcome == WorkflowTerminationOutcomes.Failure ? "Workflow ended at a failure termination." :
                        node.Type == NodeTypes.Terminate || received.TerminationSignal ? "Workflow terminated without returning a value." :
                        completedWithMcpPayload
                            ? AddSequenceLineage(JsonSerializer.Serialize(new { payloadState = "redacted", outputCharacters = result.Length }))
                            : result);
                }
                if (node.Type == NodeTypes.ParallelFork)
                {
                    var configurable = UsesConfigurableParallelGraph;
                    var activationId = configurable ? invocation : (Guid?)null;
                    if (activeCollaborationRuntime is not null && activeCollaborationRuntime.Region.ForkNodeId == Id)
                        await activeCollaborationRuntime.ActivateAsync(invocation);
                    var outgoingEdges = configurable
                        ? revision.Definition.ExecutionConnections!.Values.Where(edge => edge.Source.NodeId == Id)
                        : revision.Definition.Connections.Values.Where(edge => edge.Source.NodeId == Id);
                    foreach (var edge in outgoingEdges)
                    {
                        var branchId = configurable && edge.Source.PortId.StartsWith("branch.", StringComparison.Ordinal)
                            ? edge.Source.PortId["branch.".Length..] : null;
                        var forkLineage = configurable
                            ? AddForkContext(received, Id, activationId, branchId)
                            : received.ParallelForkLineage;
                        await dispatch(new GraphMessage(result, Id, edge.Source.PortId, DataType: "string",
                            LoopIteration: nextLoopIteration,
                            ParallelActivationId: activationId, ParallelBranchId: branchId,
                            ParallelForkNodeId: configurable ? Id : null,
                            ParallelForkLineage: forkLineage,
                            SequenceLineage: received.SequenceLineage,
                            ActivationFrame: received.ActivationFrame,
                            CollaborationRuntime: received.CollaborationRuntime), edge.Target.NodeId, cancellationToken);
                    }
                    return new(result, Id, "parallel.dispatched", DataType: "string");
                }
                var outputType = node.Type == NodeTypes.Terminate ? "string" : node.Type == NodeTypes.Output ? received.DataType :
                    node.Type == NodeTypes.WorkflowCall ? WorkflowPorts.Outputs(node).Single().DataType :
                    node.Type == NodeTypes.WorkflowInterfaceCall ? WorkflowDataTypes.Json :
                    node.Type == NodeTypes.Agent && node.Agent?.RequireStructuredResult == true ? "json" :
                    WorkflowSchemaVersions.UsesExplicitGraph(revision.Definition) ? "string" : WorkflowPorts.Outputs(node).Single(output => output.Id == port).DataType;
                var failureSignal = node.Termination?.Outcome == WorkflowTerminationOutcomes.Failure ||
                    received.FailureSignal || childOutcome?.Failed == true || childOutcome?.Cancelled == true;
                var terminated = node.Type == NodeTypes.Terminate || received.TerminationSignal || childOutcome?.Terminated == true;
                if (routeSelection is not null)
                    await Emit(ExecutionEventKinds.AgentRouteCommitted, Id, invocation, null, JsonSerializer.Serialize(new { routeId = agentRouteId, port }));
                var next = revision.Definition.ExecutionConnections?.Values.FirstOrDefault(edge =>
                    edge.Source.NodeId == Id && edge.Source.PortId == port);
                boundaryTracker?.PublishTransition(Id, port, next?.Target.NodeId, next?.Target.PortId, nextLoopIteration);
                return new(result, continuationSource ?? (internalTerminationHandoff ? received.SourceNode : Id), terminated ? "terminated" : port, permit, outputType, nextLoopIteration,
                    terminated, failureSignal, received.ParallelActivationId, received.ParallelBranchId, received.ParallelForkNodeId,
                    ParallelForkLineage: received.ParallelForkLineage,
                    SequenceLineage: received.SequenceLineage, HasValue: resultAvailable,
                    ActivationFrame: nextActivationFrame,
                    CollaborationRuntime: received.CollaborationRuntime);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                boundaryTracker?.AbortHandler();
                if (recordSequenceTerminal is not null && received.SequenceLineage is { } sequenceLineage)
                    await recordSequenceTerminal(sequenceLineage, SequenceTerminalState.Cancelled);
                await Emit(ExecutionEventKinds.NodeCancelled, Id, invocation, null, "Node execution cancelled.");
                throw;
            }
            catch (BreakDrainTimeoutException exception)
            {
                boundaryTracker?.AbortHandler();
                if (recordSequenceTerminal is not null && received.SequenceLineage is { } sequenceLineage)
                    await recordSequenceTerminal(sequenceLineage, SequenceTerminalState.Failed);
                await Emit(ExecutionEventKinds.NodeFailed, Id, invocation, null, exception.Message);
                // The run fails: late events from the sibling that ignored cancellation must not reach the record.
                activationFrameOwner?.CloseFrame(exception.ScopeId);
                if (activationFrameOwner is not null)
                {
                    activationFrameOwner.BreakDrainFailure = exception;
                    activationFrameOwner.AbandonRun?.Invoke();
                }
                throw;
            }
            catch (JsonProjectionContractException exception)
            {
                boundaryTracker?.AbortHandler();
                if (recordSequenceTerminal is not null && received.SequenceLineage is { } sequenceLineage)
                    await recordSequenceTerminal(sequenceLineage, SequenceTerminalState.Failed);
                await Emit(ExecutionEventKinds.NodeFailed, Id, invocation, null, exception.Message);
                throw;
            }
            catch (GraphDataEvaluationException exception)
            {
                boundaryTracker?.AbortHandler();
                if (recordSequenceTerminal is not null && received.SequenceLineage is { } sequenceLineage)
                    await recordSequenceTerminal(sequenceLineage, SequenceTerminalState.Failed);
                await Emit(ExecutionEventKinds.NodeFailed, exception.NodeId, invocation, null, exception.Message);
                if (!string.Equals(exception.NodeId, Id, StringComparison.Ordinal))
                    await Emit(ExecutionEventKinds.NodeFailed, Id, invocation, null, "Node execution failed while evaluating a connected data value.");
                throw;
            }
            catch (WorkflowBodyEvidenceWriteException)
            {
                boundaryTracker?.AbortHandler();
                throw;
            }
            catch
            {
                boundaryTracker?.AbortHandler();
                if (recordSequenceTerminal is not null && received.SequenceLineage is { } sequenceLineage)
                    await recordSequenceTerminal(sequenceLineage, SequenceTerminalState.Failed);
                if (routeSelection is not null)
                {
                    await Emit(ExecutionEventKinds.AgentRouteRejected, Id, invocation, null,
                        JsonSerializer.Serialize(new { reason = routeSelection.RejectionReason }));
                    if (routeSelection.HasProposed)
                        await Emit(ExecutionEventKinds.AgentRouteDiscarded, Id, invocation, null,
                            JsonSerializer.Serialize(new { reason = "The agent did not complete successfully." }));
                }
                await Emit(ExecutionEventKinds.NodeFailed, Id, invocation, null, "Node execution failed.");
                throw;
            }
        }

        private sealed record ParkedLatentWait(Guid WaitId, GraphMessage Received, Guid Invocation);

        private readonly ConcurrentDictionary<string, ParkedLatentWait> parkedLatentWaits = new(StringComparer.Ordinal);

        /// <summary>
        /// Decision 0081 increment 3 (c1): registers the wait with the host (which records <c>wait.requested</c> and starts a signal-only timer),
        /// posts a wrapped request to this node's port and ends the handler. The node's completion is not recorded here. The returned message matches
        /// no execution edge, so nothing is dispatched and no admission ticket is taken for a continuation.
        /// </summary>
        private async ValueTask<GraphMessage> ParkLatentWaitAsync(GraphMessage received, Guid invocation, WorkflowWaitRequest request,
            IWorkflowContext? workflowContext, CancellationToken cancellationToken)
        {
            var runtime = latentWaits ?? throw new InvalidOperationException(LatentWaitUnsupportedMessage);
            if (workflowContext is null) throw new InvalidOperationException("A latent Wait needs the workflow context of its handler.");
            var waitId = runtime.Gate.RegisterLatentWait(request, cancellationToken);
            var key = waitId.ToString("N");
            runtime.RegisterParked(key, Id);
            parkedLatentWaits[key] = new(waitId, received, invocation);
            await workflowContext.SendMessageAsync(ExternalRequest.Create(runtime.PortFor(Id), new LatentWaitPortRequest(key), key), cancellationToken);
            return new GraphMessage(string.Empty, Id, "latent.parked", HasValue: false, ActivationFrame: received.ActivationFrame,
                SequenceLineage: received.SequenceLineage);
        }

        /// <summary>
        /// The continuation behind a latent Wait's response edge: reacquires execution ownership (honouring pause and stop), records the node's
        /// completion exactly as a serial Wait does, and returns the message that continues along the Wait's outgoing edges.
        /// </summary>
        internal async ValueTask<GraphMessage> ContinueLatentWaitAsync(ExternalResponse response, CancellationToken cancellationToken)
        {
            var runtime = latentWaits ?? throw new InvalidOperationException(LatentWaitUnsupportedMessage);
            if (!parkedLatentWaits.TryRemove(response.RequestId, out var parked))
                throw new InvalidOperationException("A latent wait response arrived that this Wait did not park.");
            runtime.Consume(response.RequestId);
            var received = parked.Received;
            try
            {
                await runtime.Gate.ResumeLatentWaitAsync(parked.WaitId, cancellationToken);
                using var activationScope = dataEvaluator?.EnterActivation(received.ActivationFrame);
                using var eventActivationScope = EnterActivationFrame(received.ActivationFrame);
                await Emit(ExecutionEventKinds.NodeCompleted, Id, parked.Invocation, null, received.Text);
                var completed = new GraphMessage(received.Text, Id, "then", null, "string", received.LoopIteration,
                    received.TerminationSignal, received.FailureSignal, received.ParallelActivationId, received.ParallelBranchId,
                    received.ParallelForkNodeId, ParallelForkLineage: received.ParallelForkLineage, SequenceLineage: received.SequenceLineage,
                    HasValue: received.HasValue, ActivationFrame: received.ActivationFrame, CollaborationRuntime: received.CollaborationRuntime);
                if (dispatchAdmissionOwner is not null && ResolveContinuationTargets(completed) is { Count: > 0 } targets)
                    completed = completed with { DispatchTicketId = dispatchAdmissionOwner.Admit(targets, completed.ActivationFrame?.ScopeId ?? admissionScopeFallback) };
                return completed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (recordSequenceTerminal is not null && received.SequenceLineage is { } lineage)
                    await recordSequenceTerminal(lineage, SequenceTerminalState.Cancelled);
                await Emit(ExecutionEventKinds.NodeCancelled, Id, parked.Invocation, null, "Node execution cancelled.");
                throw;
            }
            catch
            {
                if (recordSequenceTerminal is not null && received.SequenceLineage is { } lineage)
                    await recordSequenceTerminal(lineage, SequenceTerminalState.Failed);
                await Emit(ExecutionEventKinds.NodeFailed, Id, parked.Invocation, null, "Node execution failed.");
                throw;
            }
        }

        private bool IsAdmittedParallelBranchEntry(GraphMessage received)
        {
            if (received.SourceNode is not { } sourceNodeId || received.ParallelForkNodeId is null ||
                !revision.Definition.Nodes.TryGetValue(sourceNodeId, out var sourceNode))
                return false;

            return node.Type == NodeTypes.ParallelBranch && sourceNode.Type == NodeTypes.ParallelFork ||
                (node.Type is NodeTypes.Agent or NodeTypes.McpTool || activationBreakNode) &&
                sourceNode.Type == NodeTypes.ParallelBranch;
        }

        private ParallelJoinActivationState GetParallelJoinActivation(GraphMessage message, string? forkNodeId)
        {
            var activationId = forkNodeId is not null && message.ParallelForkLineage is { } lineage &&
                lineage.TryGetValue(forkNodeId, out var context)
                    ? context.ActivationId
                    : message.ParallelActivationId;
            return parallelJoinActivations.GetOrAdd(
                new ParallelJoinActivationKey(message.ActivationFrame?.Id, activationId),
                static key => new ParallelJoinActivationState(key.FrameId, key.ForkActivationId));
        }

        private static ImmutableDictionary<string, ParallelForkLineageEntry> AddForkContext(
            GraphMessage message, string forkNodeId, Guid? activationId, string? branchId)
        {
            var lineage = message.ParallelForkLineage ?? ImmutableDictionary<string, ParallelForkLineageEntry>.Empty
                .WithComparers(StringComparer.Ordinal);
            if (lineage.ContainsKey(forkNodeId))
                throw new InvalidOperationException($"Fork {forkNodeId} is already active in this message lineage.");

            ParallelForkLineageEntry? parent = null;
            if (message.ParallelForkNodeId is { } parentForkId && lineage.TryGetValue(parentForkId, out var foundParent))
            {
                if (foundParent.ActivationId != message.ParallelActivationId || foundParent.BranchId != message.ParallelBranchId)
                    throw new InvalidOperationException("The active parallel fork context does not match its lineage entry.");
                parent = foundParent;
            }
            else if (message.ParallelForkNodeId is not null)
                throw new InvalidOperationException("A nested fork is missing its parent activation lineage.");

            return lineage.Add(forkNodeId, new(forkNodeId, activationId, branchId,
                parent?.ForkNodeId, parent?.ActivationId, parent?.BranchId));
        }

        private static (Guid? ActivationId, string? BranchId, string? ForkNodeId,
            ImmutableDictionary<string, ParallelForkLineageEntry>? Lineage) RestoreParentForkContext(
            GraphMessage message, string? forkNodeId)
        {
            if (forkNodeId is null || message.ParallelForkLineage is not { } lineage ||
                !lineage.TryGetValue(forkNodeId, out var joined))
                return (message.ParallelActivationId, message.ParallelBranchId, message.ParallelForkNodeId,
                    message.ParallelForkLineage);

            var remaining = lineage.Remove(forkNodeId);
            if (joined.ParentForkNodeId is not { } parentForkId)
                return (null, null, null, remaining);
            if (!remaining.TryGetValue(parentForkId, out var parent) ||
                parent.ActivationId != joined.ParentActivationId || parent.BranchId != joined.ParentBranchId)
                throw new InvalidOperationException("A parallel join cannot restore a missing or mismatched parent fork context.");
            return (parent.ActivationId, parent.BranchId, parent.ForkNodeId, remaining);
        }

        private static Guid ParallelJoinInvocation(ParallelJoinActivationState activation)
        {
            return activation.GetOrCreateInvocationId();
        }

        private ParallelCollaborationAgentGrant? CollaborationGrant(string nodeId, string? branchId,
            ParallelCollaborationRuntime? activeRuntime)
        {
            if (activeRuntime is null || branchId is null) return null;
            return activeRuntime.Region.Branches.SingleOrDefault(branch => branch.BranchId == branchId)?
                .Agents.SingleOrDefault(grant => grant.AgentNodeId == nodeId);
        }

        private IReadOnlyList<string>? CollaborationChannels(string nodeId, string? branchId, string role,
            ParallelCollaborationRuntime? activeRuntime) =>
            CollaborationGrant(nodeId, branchId, activeRuntime) is { } grant &&
            (activeRuntime!.IsPhased ? grant.Role == role : grant.Phase == role)
                ? grant.Channels : null;

        private static string? JoinScope(string? prefix, string? scope) =>
            prefix is null ? scope : scope is null ? prefix : $"{prefix}/{scope}";

        private async Task<WorkflowExecutionResult> ExecuteWorkflowCall(WorkflowCallConfiguration call, string input,
            CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? currentParameters,
            string? currentScopeId,
            Func<string, CancellationTokenSource?>? callScopeCancellation = null,
            Guid? callInvocationId = null)
        {
            var child = WorkflowRevision.Rehydrate(call.RevisionId, call.Definition, "embedded-workflow-prefab", null,
                DateTimeOffset.UnixEpoch, call.ContentHash);
            var childScope = currentScopeId is null ? Id : $"{currentScopeId}/{Id}";
            async ValueTask RecordChild(ExecutionEvent childEvent)
            {
                var kind = childEvent.Kind switch
                {
                    ExecutionEventKinds.Started => ExecutionEventKinds.SubworkflowStarted,
                    ExecutionEventKinds.Completed => ExecutionEventKinds.SubworkflowCompleted,
                    ExecutionEventKinds.Terminated => ExecutionEventKinds.SubworkflowTerminated,
                    ExecutionEventKinds.Failed => ExecutionEventKinds.SubworkflowFailed,
                    ExecutionEventKinds.Cancelled => ExecutionEventKinds.SubworkflowCancelled,
                    ExecutionEventKinds.OutcomeUnknown => ExecutionEventKinds.SubworkflowOutcomeUnknown,
                    _ => childEvent.Kind
                };
                if (kind is ExecutionEventKinds.SubworkflowCompleted or ExecutionEventKinds.SubworkflowTerminated or
                    ExecutionEventKinds.SubworkflowFailed or ExecutionEventKinds.SubworkflowCancelled or
                    ExecutionEventKinds.SubworkflowOutcomeUnknown)
                {
                    // A call records exactly one terminal lifecycle fact. The settlement state machine is the
                    // authority: a late or duplicate terminal projection is rejected before it reaches the
                    // journal so passive playback stays reconstructable.
                    var childState = kind switch
                    {
                        ExecutionEventKinds.SubworkflowCompleted or ExecutionEventKinds.SubworkflowTerminated =>
                            SequenceWorkflowCallSettlementState.Completed,
                        ExecutionEventKinds.SubworkflowFailed => SequenceWorkflowCallSettlementState.Failed,
                        ExecutionEventKinds.SubworkflowCancelled => SequenceWorkflowCallSettlementState.Cancelled,
                        _ => SequenceWorkflowCallSettlementState.Unknown
                    };
                    if (callSettlement is not null && !callSettlement.TrySettleChild(childState))
                        return;
                }
                var nestedScope = childEvent.ScopeId is null ? childScope : $"{childScope}/{childEvent.ScopeId}";
                await Emit(kind, childEvent.NodeId, childEvent.InvocationId, childEvent.ConnectionId, childEvent.Data, nestedScope);
                if (kind is ExecutionEventKinds.SubworkflowStarted or ExecutionEventKinds.SubworkflowCompleted or
                    ExecutionEventKinds.SubworkflowTerminated or ExecutionEventKinds.SubworkflowFailed or
                    ExecutionEventKinds.SubworkflowCancelled or ExecutionEventKinds.SubworkflowOutcomeUnknown)
                    await Emit(ExecutionEventKinds.SubworkflowEvidence, Id, childEvent.InvocationId,
                        childEvent.ConnectionId,
                        new WorkflowCallLifecycleEvidence(kind, Id, child.Definition.WorkflowId, child.RevisionId,
                            child.ContentHash, nestedScope, childEvent.Data).Serialize(), nestedScope);
            }

            var runner = new WorkflowRunner(tools, agents, collaborationOptions)
            {
                Clock = timeProvider,
                WaitScopePrefix = JoinScope(waitScopePrefix, childScope),
                WaitCallInvocationId = callInvocationId,
                SharedLatentWaitScan = latentWaitScan ?? new()
            };
            latentWaitScan?.SeedChild(revision.Definition, child.Definition);
            var childWorkflowPath = workflowPath.Add(new WorkflowApprovalScope(Id, child.RevisionId, child.ContentHash));
            var childBudgetScopePrefix = string.IsNullOrEmpty(activationFrameOwner?.LoopEvidenceScopePrefix)
                ? childScope
                : $"{activationFrameOwner.LoopEvidenceScopePrefix}/{childScope}";
            IReadOnlyDictionary<string, string>? childParameters = call.ParameterMappings is { Length: > 0 } mappings
                ? mappings.ToDictionary(mapping => mapping.ChildParameterId, mapping => currentParameters![mapping.ParentParameterId], StringComparer.Ordinal)
                : null;
            var scopeCancellation = callScopeCancellation?.Invoke(Id);
            using var scopeSource = scopeCancellation is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, scopeCancellation.Token);
            var childCancellationToken = scopeSource?.Token ?? cancellationToken;
            try
            {
                return gate is null
                    ? await runner.ExecuteCoreAsync(runId, child, input, childParameters, RecordChild, null, childCancellationToken,
                        rootRevision, childWorkflowPath, allowOutcomeUnknown: allowOutcomeUnknown,
                        runBudget: activationFrameOwner?.RunBudget ?? inheritedRunBudget,
                        loopEvidenceScopePrefix: childBudgetScopePrefix,
                        workflowDispatchAdmissionObserver: dispatchAdmissionOwner?.Observer,
                        workflowDispatchAdmissionProbe: dispatchAdmissionOwner?.Probe)
                    : await runner.ExecuteCoreAsync(runId, child, input, childParameters, RecordChild, gate, childCancellationToken,
                        rootRevision, childWorkflowPath, allowOutcomeUnknown: allowOutcomeUnknown,
                        runBudget: activationFrameOwner?.RunBudget ?? inheritedRunBudget,
                        loopEvidenceScopePrefix: childBudgetScopePrefix,
                        workflowDispatchAdmissionObserver: dispatchAdmissionOwner?.Observer,
                        workflowDispatchAdmissionProbe: dispatchAdmissionOwner?.Probe);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (IsCapabilityDeniedException(exception))
            {
                // The child runner has already recorded its terminal failure. Keep the
                // failure inside the call boundary so the parent can settle the call
                // and continue its own deterministic failure path.
                return new WorkflowExecutionResult(null, Terminated: true, Failed: true, HasOutput: false);
            }
        }

        private (bool Started, bool Complete, string? Result, int ReceivedCount) CollectParallelJoinInput(
            ParallelJoinActivationState activation, string inputPort, string input)
        {
            if (inputPort is not ("branch_1" or "branch_2"))
                throw new InvalidOperationException("The parallel join received an unexpected or duplicate branch result.");
            var started = activation.InputCount == 0;
            activation.AddInput(inputPort, input);
            var receivedCount = activation.InputCount;
            if (receivedCount < ParallelGraphLimits.MaximumBranches)
                return (started, false, null, receivedCount);

            var result = JsonSerializer.Serialize(activation.InputSnapshot());
            if (result.Length > ParallelGraphLimits.MaximumAggregateCharacters)
                throw new InvalidOperationException($"Parallel branch results exceed {ParallelGraphLimits.MaximumAggregateCharacters} characters.");
            return (started, true, result, receivedCount);
        }

        private (bool Started, bool Complete, string? Result, int ReceivedCount, int ExpectedCount)
            CollectConfigurableParallelJoinInput(ParallelJoinActivationState activation, string inputPort, GraphMessage message)
        {
            var configuration = node.ParallelJoin ?? throw new InvalidOperationException("The parallel join has no branch configuration.");
            var fork = revision.Definition.Nodes[configuration.ForkNodeId];
            var expectedBranches = configuration.BranchIds.ToHashSet(StringComparer.Ordinal);
            var branchId = inputPort.StartsWith("branch.", StringComparison.Ordinal) ? inputPort["branch.".Length..] : "";
            var forkContext = message.ParallelForkLineage is { } lineage &&
                lineage.TryGetValue(configuration.ForkNodeId, out var foundContext)
                    ? foundContext
                    : null;
            var activationId = forkContext?.ActivationId ?? message.ParallelActivationId;
            var observedForkNodeId = forkContext?.ForkNodeId ?? message.ParallelForkNodeId;
            var observedBranchId = forkContext?.BranchId ?? message.ParallelBranchId;
            if (activationId is null || observedForkNodeId != configuration.ForkNodeId ||
                observedBranchId != branchId || !expectedBranches.Contains(branchId) || fork.Type != NodeTypes.ParallelFork)
                throw new InvalidOperationException("The parallel join received a result from an unexpected fork or branch.");
            if (forkContext is { ParentForkNodeId: { } parentForkId } &&
                (message.ParallelForkLineage is not { } parentLineage ||
                 !parentLineage.TryGetValue(parentForkId, out var parentContext) ||
                 parentContext.ActivationId != forkContext.ParentActivationId ||
                 parentContext.BranchId != forkContext.ParentBranchId))
                throw new InvalidOperationException("The parallel join received a result outside its expected parent fork activation.");

            if (activation.Key.ForkActivationId is { } expectedActivation && expectedActivation != activationId.Value)
                throw new InvalidOperationException("A parallel join cannot combine results from different fork activations.");
            var started = activation.InputCount == 0;
            activation.AddInput(branchId, message.Text);
            var receivedCount = activation.InputCount;
            if (receivedCount < expectedBranches.Count)
                return (started, false, null, receivedCount, expectedBranches.Count);

            var result = JsonSerializer.Serialize(activation.InputSnapshot());
            if (result.Length > ParallelGraphLimits.MaximumAggregateCharacters)
                throw new InvalidOperationException($"Parallel branch results exceed {ParallelGraphLimits.MaximumAggregateCharacters} characters.");
            return (started, true, result, receivedCount, expectedBranches.Count);
        }

        private static ParallelJoinArrivalEvidence CreateParallelJoinArrivalEvidence(string joinNodeId,
            ParallelJoinConfiguration configuration, string inputPort, GraphMessage message)
        {
            var branchId = inputPort.StartsWith("branch.", StringComparison.Ordinal)
                ? inputPort["branch.".Length..]
                : throw new InvalidOperationException("A parallel join arrival must identify its branch input.");
            var lineage = message.ParallelForkLineage ?? throw new InvalidOperationException(
                "A unified parallel join arrival is missing fork activation lineage.");
            if (!lineage.TryGetValue(configuration.ForkNodeId, out var leaf) || leaf.ActivationId is not { } activationId ||
                leaf.BranchId != branchId)
                throw new InvalidOperationException("A unified parallel join arrival has inconsistent fork activation lineage.");

            var path = new List<ParallelForkLineageEntry> { leaf };
            var current = leaf;
            while (current.ParentForkNodeId is { } parentForkId)
            {
                if (!lineage.TryGetValue(parentForkId, out var parent) || parent.ActivationId != current.ParentActivationId ||
                    parent.BranchId != current.ParentBranchId)
                    throw new InvalidOperationException("A nested parallel join arrival has incomplete parent lineage.");
                path.Add(parent);
                current = parent;
                if (path.Count > 64)
                    throw new InvalidOperationException("Parallel fork activation lineage exceeds the supported evidence bound.");
            }
            path.Reverse();
            return new(ParallelJoinArrivalEvidence.CurrentVersion, joinNodeId, configuration.ForkNodeId,
                activationId, branchId, path.Select(item => new ParallelForkActivationIdentity(item.ForkNodeId,
                    item.ActivationId ?? Guid.Empty, item.BranchId ?? string.Empty, item.ParentForkNodeId,
                    item.ParentActivationId, item.ParentBranchId)).ToImmutableArray());
        }

        private static ParallelJoinActivationEvidence CreateParallelJoinActivationEvidence(string forkNodeId,
            string joinNodeId, Guid activationId, ImmutableArray<ParallelBranchDescriptor> branches, GraphMessage message)
        {
            var path = new List<ParallelForkLineageEntry>();
            if (message.ParallelForkNodeId is { } parentForkId)
            {
                var lineage = message.ParallelForkLineage ?? throw new InvalidOperationException(
                    "A nested Fork activation is missing its parent lineage.");
                if (!lineage.TryGetValue(parentForkId, out var current) ||
                    current.ActivationId != message.ParallelActivationId || current.BranchId != message.ParallelBranchId)
                    throw new InvalidOperationException("A nested Fork activation has inconsistent parent lineage.");
                path.Add(current);
                while (current.ParentForkNodeId is { } ancestorId)
                {
                    if (!lineage.TryGetValue(ancestorId, out current) || current.ActivationId != path[^1].ParentActivationId ||
                        current.BranchId != path[^1].ParentBranchId)
                        throw new InvalidOperationException("A nested Fork activation has incomplete ancestor lineage.");
                    path.Add(current);
                    if (path.Count > 64)
                        throw new InvalidOperationException("Parallel fork activation lineage exceeds the supported evidence bound.");
                }
                path.Reverse();
            }

            var parentLineage = path.Select(item => new ParallelForkActivationIdentity(item.ForkNodeId,
                item.ActivationId ?? Guid.Empty, item.BranchId ?? string.Empty, item.ParentForkNodeId,
                item.ParentActivationId, item.ParentBranchId)).ToImmutableArray();
            return new(ParallelJoinActivationEvidence.CurrentVersion, joinNodeId, forkNodeId, activationId,
                branches.Select(branch => branch.Id).ToImmutableArray(), parentLineage);
        }

        private async Task<string> InvokeTool(string input, Guid invocation, CancellationToken cancellationToken)
        {
            if (tools is null) throw new InvalidOperationException("No tool broker is configured.");
            await using var scope = tools.OpenScope(new(runId, revision, Id, invocation,
                (kind, data) => Emit(kind, Id, invocation, null, data)));
            if (node.McpArgumentsJson is { } configuredArguments)
            {
                using var document = JsonDocument.Parse(configuredArguments, new JsonDocumentOptions { MaxDepth = 32 });
                return await scope.InvokeJsonAsync(node.Tool!.BindingId, document.RootElement.Clone(), cancellationToken);
            }
            return await scope.InvokeAsync(node.Tool!.BindingId, input, cancellationToken);
        }

        private async Task<string> InvokeDirectMcpTool(string input, Guid invocation, List<DataInputEvaluation> evaluations,
            bool approved, SequenceMessageLineage? sequenceLineage, CancellationToken cancellationToken)
        {
            if (tools is null) throw new InvalidOperationException("No tool broker is configured.");
            using var approvedDocument = approved ? JsonDocument.Parse(input) : null;
            var json = approvedDocument?.RootElement.Clone() ?? ResolveDirectMcpArguments(node, Id, input, evaluations);
            await using var scope = tools.OpenScope(new(runId, revision, Id, invocation,
                (kind, data) => Emit(kind, Id, invocation, null, AppendSequenceLineage(data, sequenceLineage))));
            return await scope.InvokeJsonAsync(node.Tool!.BindingId, json, cancellationToken);
        }

        private JsonElement ResolveDirectMcpArguments(NodeDefinition target, string targetId, string input,
            List<DataInputEvaluation> evaluations)
        {
            var usesPins = WorkflowSchemaVersions.UsesDirectMcpPins(revision.Definition.SchemaVersion);
            var mcpArguments = System.Collections.Immutable.ImmutableArray<WorkflowMcpArgumentDescriptor>.Empty;
            if (usesPins && target.McpInputPorts is not null &&
                !WorkflowNodeDescriptorResolver.TryResolveMcpArguments(target, out mcpArguments))
                throw new InvalidOperationException("The direct MCP node's persisted argument pins do not match its resolved descriptor.");
            JsonObject arguments;
            if (usesPins && target.McpInputPorts is not null && target.McpArgumentsJson is null)
            {
                arguments = new();
            }
            else if (target.McpArgumentsJson is { } configuredArguments)
            {
                try { arguments = JsonNode.Parse(configuredArguments)?.AsObject() ?? throw new InvalidOperationException("Configured MCP arguments must be a JSON object."); }
                catch (JsonException exception) { throw new InvalidOperationException("Configured MCP arguments must be a JSON object.", exception); }
            }
            else
            {
                try { arguments = JsonNode.Parse(input)?.AsObject() ?? throw new InvalidOperationException("A direct MCP node requires a JSON object of tool arguments. For text tools, use {\"text\":\"...\"}."); }
                catch (JsonException exception) { throw new InvalidOperationException("A direct MCP node requires a JSON object of tool arguments. For text tools, use {\"text\":\"...\"}.", exception); }
            }
            if (usesPins && target.McpInputPorts is not null)
            {
                foreach (var argument in mcpArguments)
                {
                    var connection = revision.Definition.Connections.FirstOrDefault(edge => edge.Value.Target.NodeId == targetId && edge.Value.Target.PortId == argument.Port.Id);
                    if (connection.Value is null) continue;
                    var evaluation = dataEvaluator!.ResolveInput(targetId, argument.Port.Id);
                    evaluations.Add(evaluation);
                    if (!WorkflowMcpInputPath.TryGetSegments(argument.Argument, out var path) ||
                        !WorkflowMcpInputPath.TrySetValue(arguments, path, ToJsonNode(evaluation.Result)))
                        throw new InvalidOperationException("A connected MCP argument conflicts with the configured JSON object path.");
                }
            }
            return JsonSerializer.SerializeToElement(arguments, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }

        private static JsonNode ToJsonNode(ExplicitGraphValue value) => value.DataType switch
        {
            "string" when value.Value is string text => JsonValue.Create(text)!,
            "integer" when value.Value is long integer => JsonValue.Create(integer)!,
            "number" when value.Value is double number && double.IsFinite(number) => JsonValue.Create(number)!,
            "boolean" when value.Value is bool boolean => JsonValue.Create(boolean)!,
            "json" when value.Value is JsonElement json => JsonNode.Parse(json.GetRawText())!,
            _ when WorkflowDataTypes.TryGetArrayElementType(value.DataType, out _) &&
                value.Value is JsonElement array && array.ValueKind == JsonValueKind.Array => JsonNode.Parse(array.GetRawText())!,
            _ => throw new InvalidOperationException($"MCP argument data type '{value.DataType}' is not supported.")
        };

        private static string NormalizeJson(string nodeId, string input)
        {
            try
            {
                using var document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 32 });
                using var output = new MemoryStream();
                using (var writer = new Utf8JsonWriter(output)) document.RootElement.WriteTo(writer);
                return System.Text.Encoding.UTF8.GetString(output.ToArray());
            }
            catch (JsonException exception)
            {
                throw new GraphDataEvaluationException(nodeId,
                    "JSON input must be valid JSON with a maximum depth of 32.", exception);
            }
        }

        internal static string SelectJsonText(string input, string pointer)
        {
            if (input.Length > 16_384) throw new InvalidOperationException("JSON workflow data exceeds 16,384 characters.");
            using var document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 32 });
            var selected = ResolvePointer(document.RootElement, WorkflowJsonPointer.Parse(pointer));

            if (selected.ValueKind == JsonValueKind.String) return selected.GetString()!;
            using var serialized = new MemoryStream();
            using (var writer = new Utf8JsonWriter(serialized)) selected.WriteTo(writer);
            return System.Text.Encoding.UTF8.GetString(serialized.ToArray());
        }

        internal static string ProjectJson(string input, JsonProjectionConfiguration projection)
        {
            if (input.Length > JsonProjectionLimits.MaximumPayloadCharacters)
                throw new InvalidOperationException($"JSON workflow data exceeds {JsonProjectionLimits.MaximumPayloadCharacters} characters.");
            using var document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 32 });
            using var serialized = new MemoryStream();
            using (var writer = new Utf8JsonWriter(serialized))
            {
                writer.WriteStartObject();
                foreach (var field in projection.Fields)
                {
                    writer.WritePropertyName(field.Name);
                    if (!TryResolvePointer(document.RootElement, WorkflowJsonPointer.Parse(field.Pointer), out var value))
                        throw new JsonProjectionContractException($"JSON pointer for projection field '{field.Name}' did not resolve.");
                    if (field.ValueSchema is { } schema)
                        WriteMappedValue(writer, value, schema, field.Name);
                    else
                    {
                        if (field.ValueType is { } expectedType && !MatchesJsonType(value, expectedType))
                            throw new JsonProjectionContractException($"JSON projection field '{field.Name}' expected {expectedType} but received {JsonTypeName(value)}.");
                        value.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
            var projected = System.Text.Encoding.UTF8.GetString(serialized.ToArray());
            if (projected.Length > JsonProjectionLimits.MaximumPayloadCharacters)
                throw new InvalidOperationException($"Projected JSON exceeds {JsonProjectionLimits.MaximumPayloadCharacters} characters.");
            return projected;
        }

        internal static string MergeJson(string leftInput, string rightInput)
        {
            if (leftInput.Length > JsonProjectionLimits.MaximumPayloadCharacters ||
                rightInput.Length > JsonProjectionLimits.MaximumPayloadCharacters)
                throw new InvalidOperationException($"JSON workflow data exceeds {JsonProjectionLimits.MaximumPayloadCharacters} characters.");

            using var leftDocument = JsonDocument.Parse(leftInput, new JsonDocumentOptions { MaxDepth = 32 });
            using var rightDocument = JsonDocument.Parse(rightInput, new JsonDocumentOptions { MaxDepth = 32 });
            if (leftDocument.RootElement.ValueKind != JsonValueKind.Object || rightDocument.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonProjectionContractException("JSON merge requires object inputs.");

            var values = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
            AddMergeProperties(values, leftDocument.RootElement);
            AddMergeProperties(values, rightDocument.RootElement);
            if (values.Count > JsonProjectionLimits.MaximumMergeProperties)
                throw new JsonProjectionContractException($"JSON merge output exceeds {JsonProjectionLimits.MaximumMergeProperties} properties.");

            var merged = JsonSerializer.Serialize(values, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (merged.Length > JsonProjectionLimits.MaximumPayloadCharacters)
                throw new InvalidOperationException($"Merged JSON exceeds {JsonProjectionLimits.MaximumPayloadCharacters} characters.");
            return merged;
        }

        private static void AddMergeProperties(SortedDictionary<string, JsonElement> target, JsonElement source)
        {
            foreach (var property in source.EnumerateObject())
                if (!target.TryAdd(property.Name, property.Value.Clone()))
                    throw new JsonProjectionContractException($"JSON merge contains duplicate property '{property.Name}'.");
        }

        private static bool MatchesJsonType(JsonElement value, string expectedType) => expectedType switch
        {
            "any" => true,
            "string" => value.ValueKind == JsonValueKind.String,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && decimal.TryParse(value.GetRawText(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var number) && decimal.Truncate(number) == number,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => false
        };

        private static string JsonTypeName(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Object => "object",
            JsonValueKind.Array => "array",
            JsonValueKind.Null => "null",
            _ => "undefined"
        };

        private static void WriteMappedValue(Utf8JsonWriter writer, JsonElement value, JsonValueSchema schema, string path)
        {
            if (!MatchesJsonType(value, schema.Type))
                throw new JsonProjectionContractException($"Mapped JSON value '{path}' expected {schema.Type} but received {JsonTypeName(value)}.");

            switch (schema.Type)
            {
                case "object":
                    writer.WriteStartObject();
                    foreach (var property in schema.Properties!)
                    {
                        if (!TryResolvePointer(value, WorkflowJsonPointer.Parse(property.Pointer), out var nestedValue))
                        {
                            if (property.Optional) continue;
                            throw new JsonProjectionContractException($"Required mapped property '{path}.{property.Name}' was not found.");
                        }
                        writer.WritePropertyName(property.Name);
                        WriteMappedValue(writer, nestedValue, property.Schema, $"{path}.{property.Name}");
                    }
                    writer.WriteEndObject();
                    return;
                case "array":
                    var items = schema.Items!;
                    if (value.GetArrayLength() > JsonProjectionLimits.MaximumArrayItems)
                        throw new JsonProjectionContractException($"Mapped array '{path}' exceeds {JsonProjectionLimits.MaximumArrayItems} items.");
                    writer.WriteStartArray();
                    var index = 0;
                    foreach (var item in value.EnumerateArray())
                        WriteMappedValue(writer, item, items, $"{path}[{index++}]");
                    writer.WriteEndArray();
                    return;
                default:
                    value.WriteTo(writer);
                    return;
            }
        }

        private static JsonElement ResolvePointer(JsonElement root, IReadOnlyList<string> segments)
        {
            return TryResolvePointer(root, segments, out var selected)
                ? selected
                : throw new InvalidOperationException("The configured JSON pointer does not resolve to a value.");
        }

        private static bool TryResolvePointer(JsonElement root, IReadOnlyList<string> segments, out JsonElement value)
        {
            value = root;
            foreach (var segment in segments)
            {
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(segment, out var property))
                { value = property; continue; }
                if (value.ValueKind == JsonValueKind.Array && TryArrayIndex(segment, value.GetArrayLength(), out var index))
                { value = value[index]; continue; }
                value = default;
                return false;
            }
            return true;
        }

        private static bool TryArrayIndex(string segment, int length, out int index) =>
            int.TryParse(segment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out index) &&
            index < length && segment == index.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
