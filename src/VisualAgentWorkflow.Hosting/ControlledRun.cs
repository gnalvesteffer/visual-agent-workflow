using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Hosting;

/// <summary>One process-owned continuation and sequenced journal writer. The framework still executes the graph.</summary>
internal sealed class ControlledRun(IWorkflowRunStore journal, RunHeader header, SemaphoreSlim executionSlot,
    TimeProvider? timeProvider = null, WorkflowWaitOptions? waitOptions = null, bool protectApprovalPayloads = false)
    : IWorkflowFrameExecutionGate, IWorkflowApprovalGate, IWorkflowApprovalPayloadPolicy, IWorkflowWaitGate, IWorkflowLatentWaitGate, IDisposable
{
    /// <summary>Decision 0075 (experimental, default off): record approval requests with a commitment instead of the input.</summary>
    public bool ProtectApprovalPayloads { get; } = protectApprovalPayloads;
    /// <summary>The in-memory input and protection of the one pending protected request. Guarded by <see cref="gate"/>.</summary>
    private sealed record ApprovalCustody(Guid RequestId, string ActionHash, string Input, ApprovalPayloadProtection Protection);
    private ApprovalCustody? custody;
    /// <summary>True while the plaintext input of a protected request is held in memory. Cleared by every exit of the wait.</summary>
    internal bool HoldsApprovalPayload { get { lock (gate) return custody is not null; } }

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly WorkflowWaitOptions waits = waitOptions ?? WorkflowWaitOptions.Default;
    /// <summary>True while this run counts toward the host's waiting-run cap (its definition contains a Wait node).</summary>
    /// <summary>The definition this run executes.</summary>
    public WorkflowDefinition Definition => header.Definition;
    public bool HoldsWaitCapacity { get; } = WorkflowWaitOptions.ContainsWait(header.Definition);
    /// <summary>
    /// Pending waits keyed by waitId, each with its own settle action. Guarded by <see cref="gate"/>. A settle action removes
    /// its own entry and records exactly one settlement, so settlement is exactly-once per wait.
    /// </summary>
    private readonly Dictionary<Guid, Action<string, string>> pendingWaits = [];
    /// <summary>
    /// Limit on concurrently pending waits. A workflow with no latent Wait keeps today's limit of 1 (a second wait throws "A wait is already
    /// pending."). A workflow with latent Waits derives it from the definition (the number of its top-level latent Waits, each of which can be
    /// parked at most once), capped by <see cref="MaximumConcurrentWaits"/> (Decision 0081, 2026-12-05). A test may override it.
    /// </summary>
    internal int ConcurrentWaitLimit
    {
        get => concurrentWaitLimitOverride ?? DerivedConcurrentWaitLimit();
        init => concurrentWaitLimitOverride = value;
    }
    private readonly int? concurrentWaitLimitOverride;

    /// <inheritdoc />
    public int MaximumConcurrentWaits { get; init; } = WorkflowWaitLimits.MaximumConcurrentLatentWaits;

    private int DerivedConcurrentWaitLimit()
    {
        var latent = header.Definition.Nodes?.Values.Count(node => node?.Type == NodeTypes.Wait &&
            string.Equals(node.Wait?.Mode, WorkflowWaitModes.Latent, StringComparison.Ordinal)) ?? 0;
        return latent == 0 ? 1 : Math.Max(1, Math.Min(latent, MaximumConcurrentWaits));
    }
    private long cumulativeWaitMilliseconds;
    private readonly object gate = new();
    /// <summary>Latent waits, parked or claimed and not yet resumed. Guarded by <see cref="gate"/>.</summary>
    private readonly Dictionary<Guid, LatentWaitEntry> latentWaits = [];
    /// <summary>Waits whose timer fired and that no halt has claimed yet, in firing order. Guarded by <see cref="gate"/>.</summary>
    private readonly List<Guid> latentDue = [];
    private TaskCompletionSource latentSignal = NewSignal();

    private sealed class LatentWaitEntry(Guid id, WorkflowWaitRequest request, string? scopeAtRequest, CancellationTokenSource timerCancellation)
    {
        public Guid Id { get; } = id;
        public WorkflowWaitRequest Request { get; } = request;
        /// <summary>The scope recorded for THIS invocation when it parked; a shared field would be overwritten by a sibling.</summary>
        public string? ScopeAtRequest { get; } = scopeAtRequest;
        public CancellationTokenSource TimerCancellation { get; } = timerCancellation;
        /// <summary>True once the halt has claimed the wait (settled <c>wait.elapsed</c>); the continuation then resumes it.</summary>
        public bool Claimed { get; set; }
    }

    /// <summary>Test seam: the in-flight node count, read under the gate lock.</summary>
    internal int InFlightNodesForTest { get { lock (gate) return inFlightNodes; } }

    /// <summary>Test seam: whether this run currently holds the shared execution slot.</summary>
    internal bool HoldsExecutionSlotForTest { get { lock (gate) return holdsExecutionSlot; } }

    /// <summary>Test seam: the scope a latent wait recorded for its own invocation (never a shared field).</summary>
    internal string? LatentScopeForTest(Guid waitId) { lock (gate) return latentWaits.TryGetValue(waitId, out var entry) ? entry.ScopeAtRequest : null; }

    /// <summary>Test seam: waits whose timer fired and that no halt has claimed yet.</summary>
    internal int DueLatentWaitsForTest { get { lock (gate) return latentDue.Count; } }

    /// <summary>Test seam: parked (unsettled) latent waits.</summary>
    internal int PendingLatentWaitsForTest { get { lock (gate) return pendingWaits.Count; } }
    private TaskCompletionSource resumed = NewSignal();
    private bool pauseRequested;
    private bool paused;
    /// <summary>Nodes currently executing (not at a boundary, not waiting on an approval or a wait). Pause is acknowledged at zero.</summary>
    private int inFlightNodes;
    private bool holdsExecutionSlot;
    private bool terminal;
    private bool disposed;
    private bool cancellationRequested;
    private readonly HashSet<string> breakpoints = new(StringComparer.Ordinal);
    private (string NodeId, string? ScopeId)? skipBreakpointOnce;
    private string? waitingForScope;
    private bool stepNextNode;
    private bool pauseAfterSteppedNode;
    private long sequence;
    private WorkflowApprovalRequest? pendingApproval;
    private TaskCompletionSource<bool>? approvalSignal;
    private WorkflowApprovalDecision? approvalDecision;
    private string? waitingForNode = header.Definition.EntryNodeId;
    public CancellationTokenSource Cancellation { get; } = new();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask RecordAsync(ExecutionEvent evt)
    {
        lock (gate) Append(evt);
        return ValueTask.CompletedTask;
    }

    private void Append(ExecutionEvent evt)
    {
        journal.Append(evt with { Sequence = sequence + 1 });
        sequence++;
        if (evt.Kind is ExecutionEventKinds.Completed or ExecutionEventKinds.Terminated or ExecutionEventKinds.Failed or ExecutionEventKinds.Cancelled or ExecutionEventKinds.Interrupted)
            terminal = true;
    }

    private void RecordControl(string kind, string? nodeId = null) => Append(new(header.RunId, header.RevisionId, 0,
        clock.GetUtcNow(), kind, NodeId: nodeId,
        Data: JsonSerializer.Serialize(new { actor = "local-developer", boundary = nodeId ?? "run-boundary" })));

    public void RequestPause()
    {
        lock (gate)
        {
            RequireOwnedExecution();
            if (pauseRequested) return;
            RecordControl(ExecutionEventKinds.PauseRequested);
            pauseRequested = true;
            if (inFlightNodes == 0) AcknowledgePause(waitingForNode);
        }
    }

    public void Resume()
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            RequireOwnedExecution();
            if (!pauseRequested) return;
            RecordControl(ExecutionEventKinds.Resumed);
            skipBreakpointOnce = waitingForNode is null ? null : (waitingForNode, waitingForScope);
            pauseRequested = false; paused = false;
            signal = resumed;
            resumed = NewSignal();
            SignalLatent();
        }
        signal.TrySetResult();
    }

    public void SetBreakpoints(IReadOnlyCollection<string> nodeIds)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        if (nodeIds.Count > 256 || nodeIds.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 128 ||
                !WorkflowDebugging.SupportsBreakpoint(header.Definition, id)))
            throw new ArgumentException("Breakpoints must reference executable workflow node boundaries (maximum 256).", nameof(nodeIds));
        lock (gate)
        {
            RequireOwnedExecution();
            if (breakpoints.SetEquals(nodeIds)) return;
            breakpoints.Clear();
            breakpoints.UnionWith(nodeIds);
            Append(new(header.RunId, header.RevisionId, 0, clock.GetUtcNow(),
                ExecutionEventKinds.BreakpointsChanged, Data: JsonSerializer.Serialize(new { nodeIds = breakpoints.Order(StringComparer.Ordinal).ToArray() })));
        }
    }

    public void Step()
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            RequireOwnedExecution();
            if (!paused || string.IsNullOrWhiteSpace(waitingForNode))
                throw new InvalidOperationException("Step requires a paused run waiting before a workflow node.");
            if (!WorkflowDebugging.SupportsNodeStepping(header.Definition))
                throw new InvalidOperationException("Node stepping is currently supported for sequential workflows without branching, loops, parallel regions, or nested workflow calls.");
            RecordControl(ExecutionEventKinds.Resumed, waitingForNode);
            skipBreakpointOnce = waitingForNode is null ? null : (waitingForNode, waitingForScope);
            pauseRequested = false;
            paused = false;
            stepNextNode = true;
            signal = resumed;
            resumed = NewSignal();
        }
        signal.TrySetResult();
    }

    public void Cancel()
    {
        lock (gate)
        {
            if (disposed) return;
            cancellationRequested = true;
        }
        // The token is cancelled BEFORE the latent loop is woken (never the other way round, and never under the gate lock because token callbacks
        // run synchronously): a woken loop that reads the stop must already see a cancelled token. The loop also maps a Cancelled halt to a
        // Cancelled run on its own, so a halt read between the flag and this cancel cannot end the run Failed.
        try { Cancellation.Cancel(); }
        catch (ObjectDisposedException) { /* Terminal cleanup won the race. */ }
        lock (gate) SignalLatent();
    }

    public ValueTask WaitForBoundaryAsync(string? nextNodeId, CancellationToken cancellationToken) =>
        WaitForBoundaryCoreAsync(nextNodeId, null, evaluateBreakpoints: true, releasesInFlight: true, cancellationToken);

    public ValueTask WaitForBoundaryAsync(WorkflowBoundary boundary, CancellationToken cancellationToken) =>
        WaitForBoundaryCoreAsync(boundary.NextNodeId, boundary.ScopeId, evaluateBreakpoints: true, releasesInFlight: true, cancellationToken);

    /// <summary>
    /// Starts an additional concurrently executing node (a sibling branch) at a boundary without ending another node.
    /// An ordinary boundary ends the caller's previous node and starts the next, which keeps the in-flight count constant;
    /// a new sibling must add one. No current placement calls this: it is the seam a future Fork/Join slice uses, and
    /// the pause tests drive it directly.
    /// </summary>
    internal ValueTask WaitForBranchStartAsync(string? nextNodeId, string? scopeId, CancellationToken cancellationToken) =>
        WaitForBoundaryCoreAsync(nextNodeId, scopeId, evaluateBreakpoints: true, releasesInFlight: false, cancellationToken);

    /// <summary>
    /// Boundary wait. A caller that already passed this node's breakpoint boundary (a Wait reacquiring its slot after it
    /// settles) skips breakpoint evaluation so the node does not hit its own breakpoint twice. Such a caller already left
    /// the in-flight count when it registered its wait or approval, so it passes <paramref name="releasesInFlight"/> false;
    /// otherwise it would take another node's count.
    /// </summary>
    private async ValueTask WaitForBoundaryCoreAsync(string? nextNodeId, string? scopeId, bool evaluateBreakpoints, bool releasesInFlight, CancellationToken cancellationToken)
    {
        var boundaryEvaluated = !evaluateBreakpoints;
        var leftInFlight = !releasesInFlight;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task? resumeSignal = null;
            lock (gate)
            {
                RequireOwnedExecution();
                if (!leftInFlight)
                {
                    leftInFlight = true;
                    if (inFlightNodes > 0) inFlightNodes--;
                }
                waitingForNode = nextNodeId;
                waitingForScope = scopeId;
                if (pauseAfterSteppedNode)
                {
                    pauseAfterSteppedNode = false;
                    pauseRequested = true;
                }
                if (!boundaryEvaluated && nextNodeId is not null && breakpoints.Contains(nextNodeId) &&
                    skipBreakpointOnce != (nextNodeId, scopeId))
                {
                    Append(new(header.RunId, header.RevisionId, 0, clock.GetUtcNow(),
                        ExecutionEventKinds.BreakpointHit, nextNodeId,
                        Data: scopeId is null ? JsonSerializer.Serialize(new { nodeId = nextNodeId })
                            : JsonSerializer.Serialize(new { nodeId = nextNodeId, scopeId })));
                    RecordControl(ExecutionEventKinds.PauseRequested, nextNodeId);
                    pauseRequested = true;
                }
                if (!boundaryEvaluated && nextNodeId is not null && skipBreakpointOnce == (nextNodeId, scopeId)) skipBreakpointOnce = null;
                boundaryEvaluated = true;
                if (pauseRequested)
                {
                    // Every sibling must be quiescent before the pause is acknowledged: the last node to reach a
                    // boundary acknowledges. Earlier ones only hold.
                    if (inFlightNodes == 0) AcknowledgePause(nextNodeId);
                    resumeSignal = resumed.Task;
                }
                else if (holdsExecutionSlot)
                {
                    if (stepNextNode)
                    {
                        stepNextNode = false;
                        pauseAfterSteppedNode = true;
                    }
                    inFlightNodes++;
                    return;
                }
            }
            if (resumeSignal is not null)
            {
                await resumeSignal.WaitAsync(cancellationToken);
                continue;
            }
            // A pause may arrive while waiting for the shared slot. Recheck under the
            // same admission lock before starting work, releasing the slot if paused.
            await executionSlot.WaitAsync(cancellationToken);
            lock (gate) holdsExecutionSlot = true;
        }
    }

    public async ValueTask<WorkflowApprovalPermit> WaitForApprovalAsync(WorkflowApprovalAction action, string prompt, CancellationToken cancellationToken)
    {
        WorkflowApprovalRequest request;
        Task<bool> decision;
        lock (gate)
        {
            RequireOwnedExecution();
            cancellationToken.ThrowIfCancellationRequested();
            ValidateAction(action, prompt);
            if (pendingApproval is not null) throw new InvalidOperationException("An approval is already pending.");
            request = new(Guid.NewGuid(), action, action.ComputeBoundHash(), prompt, clock.GetUtcNow()) { Payload = action.Protection?.Descriptor };
            if (action.Protection is { } protection)
            {
                // The persisted copy carries the commitment and no input; the plaintext stays in memory until the wait ends.
                request = request with { Action = action.ForEvidence() };
                custody = new(request.RequestId, request.ActionHash, action.Input, protection);
            }
            RecordApproval(ExecutionEventKinds.ApprovalRequested, request, action.ApprovalNodeId, action.ApprovalInvocationId, action.ScopeId);
            pendingApproval = request;
            approvalSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            approvalDecision = null;
            decision = approvalSignal.Task;
            if (inFlightNodes > 0) inFlightNodes--;
            waitingForNode = action.ApprovalNodeId;
            if (inFlightNodes == 0)
            {
                ReleaseExecutionSlot();
                if (pauseRequested) AcknowledgePause(action.ApprovalNodeId);
            }
        }
        bool approved;
        try { approved = await decision.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (gate)
            {
                if (approvalDecision is null)
                    RecordApproval(ExecutionEventKinds.ApprovalCancelled, new { request.RequestId, request.ActionHash, reason = "Run cancelled or owner stopped." },
                        action.ApprovalNodeId, action.ApprovalInvocationId, action.ScopeId);
            }
            throw;
        }
        finally
        {
            lock (gate)
            {
                pendingApproval = null;
                approvalSignal = null;
                ClearApprovalCustody();
            }
        }
        if (!approved) throw new WorkflowApprovalRejectedException();
        // Approval and pause are independent. Reacquire execution ownership before completing the node.
        await WaitForBoundaryCoreAsync(action.TargetNodeId, null, evaluateBreakpoints: true, releasesInFlight: false, cancellationToken);
        return new(request.RequestId, request.ActionHash, action.TargetInvocationId);
    }


    /// <summary>
    /// Decision 0081 Wait: hold this run for a bounded duration on the monotonic clock. The execution slot is released
    /// while waiting and reacquired before the node completes. Exactly one of wait.elapsed, wait.cancelled or
    /// wait.interrupted is recorded under the gate lock. The timer task decides the winner: a timer that completed
    /// before cancellation was observed settles as elapsed (a later cancellation then ends the run at the next
    /// boundary); otherwise stop/cancel settles as cancelled and a host shutdown settles as interrupted. Pause is
    /// acknowledged immediately and never stops the clock. Process loss leaves wait.requested unsettled, which
    /// reconciliation reports as unresolved, non-resumable work.
    /// </summary>
    public async ValueTask WaitAsync(WorkflowWaitRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var waitId = Guid.NewGuid();
        Task timer;
        long startTimestamp;
        string? scopeAtRequest;
        var milliseconds = (long)request.Duration.TotalMilliseconds;
        using var timerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (gate)
        {
            RequireOwnedExecution();
            cancellationToken.ThrowIfCancellationRequested();
            // The host re-derives the duration from the captured definition; the runner's value is only a cross-check. A Wait in a
            // pinned child is found by its call path, verified against the revisions and hashes the run captured, never by node ID alone.
            if (!TryFindWait(request, out var configured) || configured.DurationMilliseconds != milliseconds ||
                request.Duration != TimeSpan.FromMilliseconds(configured.DurationMilliseconds))
                throw new InvalidOperationException("The wait request does not match the captured workflow.");
            if (pendingWaits.Count >= ConcurrentWaitLimit) throw new InvalidOperationException("A wait is already pending.");
            if (milliseconds < WorkflowWaitLimits.MinimumDurationMilliseconds || request.Duration > waits.MaximumWait)
                throw new InvalidOperationException("The wait exceeds the host per-wait maximum.");
            if (cumulativeWaitMilliseconds + milliseconds > waits.CumulativeBudget.TotalMilliseconds)
                throw new InvalidOperationException("The wait exceeds the host per-run wait budget.");
            // Create the timer before the request is recorded, so a recorded request always has a live timer.
            startTimestamp = clock.GetTimestamp();
            timer = Task.Delay(request.Duration, clock, timerCancellation.Token);
            try
            {
                // loopIteration is appended only inside a Loop or For Each body, and callInvocationId only inside a child, so a
                // top-level payload is unchanged.
                var bound = new
                {
                    perWaitMaximumMilliseconds = (long)waits.MaximumWait.TotalMilliseconds,
                    cumulativeBudgetMilliseconds = (long)waits.CumulativeBudget.TotalMilliseconds,
                    cumulativeRequestedMilliseconds = cumulativeWaitMilliseconds + milliseconds
                };
                // Display only. The wait is measured on the monotonic clock, never against this wall-clock value.
                var deadlineUtc = clock.GetUtcNow() + request.Duration;
                RecordWait(ExecutionEventKinds.WaitRequested, WaitPayload(request, waitId, milliseconds,
                    ("deadlineUtc", deadlineUtc), ("bound", bound)), request);
            }
            catch
            {
                timerCancellation.Cancel();
                throw;
            }
            // The reservation is made in the same critical section as the budget check and the registration. A wait that
            // elapses, is cancelled or is interrupted keeps its reservation spent (the run is stopping or the time was
            // used); only a request that could not be journaled never reserves, because the catch above runs first.
            cumulativeWaitMilliseconds += milliseconds;
            scopeAtRequest = waitingForScope;
            // Settles this wait once (kind, reason). Callers hold the gate lock. Never throws: a journal that cannot be
            // written leaves the request unsettled, which reconciliation then reports, and must not mask the caller.
            pendingWaits[waitId] = (kind, reason) =>
            {
                if (!pendingWaits.Remove(waitId)) return;
                if (terminal) return;
                try
                {
                    var elapsedMilliseconds = (long)clock.GetElapsedTime(startTimestamp).TotalMilliseconds;
                    RecordWait(kind, WaitPayload(request, waitId, milliseconds,
                        ("elapsedMilliseconds", elapsedMilliseconds), ("reason", reason)), request);
                }
                catch (Exception error) when (error is not OutOfMemoryException) { }
            };
            if (inFlightNodes > 0) inFlightNodes--;
            waitingForNode = request.NodeId;
            // The slot is shared by the whole run: release it (and acknowledge a pause) only when no sibling is executing.
            if (inFlightNodes == 0)
            {
                ReleaseExecutionSlot();
                if (pauseRequested) AcknowledgePause(request.NodeId);
            }
        }

        var elapsed = false;
        try
        {
            await timer;
            elapsed = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            lock (gate)
            {
                if (pendingWaits.TryGetValue(waitId, out var settle))
                {
                    if (elapsed) settle(ExecutionEventKinds.WaitElapsed, "The requested duration elapsed.");
                    else if (cancellationRequested) settle(ExecutionEventKinds.WaitCancelled, "The run was stopped or cancelled.");
                    else settle(ExecutionEventKinds.WaitInterrupted, "The host stopped while the wait was pending.");
                }
            }
        }
        // Reacquire execution ownership before the node completes. Pause and stop are honoured here.
        await WaitForBoundaryCoreAsync(request.NodeId, scopeAtRequest, evaluateBreakpoints: false, releasesInFlight: false, cancellationToken);
        lock (gate) { if (skipBreakpointOnce is { } skipped && skipped.NodeId == request.NodeId && skipped.ScopeId == scopeAtRequest) skipBreakpointOnce = null; }
    }

    // ---- Latent Wait (Decision 0081, 2026-12-05, c1 halt-then-send) ------------------------------------------------------------

    private const string LatentMode = "latent";

    /// <inheritdoc />
    public Guid RegisterLatentWait(WorkflowWaitRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var waitId = Guid.NewGuid();
        var milliseconds = (long)request.Duration.TotalMilliseconds;
        var timerCancellation = new CancellationTokenSource();
        try
        {
            lock (gate)
            {
                RequireOwnedExecution();
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryFindWait(request, out var configured) || configured.DurationMilliseconds != milliseconds ||
                    request.Duration != TimeSpan.FromMilliseconds(configured.DurationMilliseconds) ||
                    !string.Equals(configured.Mode, WorkflowWaitModes.Latent, StringComparison.Ordinal))
                    throw new InvalidOperationException("The latent wait request does not match the captured workflow.");
                if (pendingWaits.Count >= ConcurrentWaitLimit) throw new InvalidOperationException("A wait is already pending.");
                if (milliseconds < WorkflowWaitLimits.MinimumDurationMilliseconds || request.Duration > waits.MaximumWait)
                    throw new InvalidOperationException("The wait exceeds the host per-wait maximum.");
                if (cumulativeWaitMilliseconds + milliseconds > waits.CumulativeBudget.TotalMilliseconds)
                    throw new InvalidOperationException("The wait exceeds the host per-run wait budget.");
                // The timer only signals: it never touches the run. It exists before wait.requested is recorded.
                var startTimestamp = clock.GetTimestamp();
                var timer = Task.Delay(request.Duration, clock, timerCancellation.Token);
                var bound = new
                {
                    perWaitMaximumMilliseconds = (long)waits.MaximumWait.TotalMilliseconds,
                    cumulativeBudgetMilliseconds = (long)waits.CumulativeBudget.TotalMilliseconds,
                    cumulativeRequestedMilliseconds = cumulativeWaitMilliseconds + milliseconds
                };
                var deadlineUtc = clock.GetUtcNow() + request.Duration;
                RecordWait(ExecutionEventKinds.WaitRequested, WaitPayload(request, waitId, milliseconds,
                    ("deadlineUtc", deadlineUtc), ("bound", bound), ("mode", LatentMode)), request);
                cumulativeWaitMilliseconds += milliseconds;
                latentWaits[waitId] = new LatentWaitEntry(waitId, request, request.ScopeId, timerCancellation);
                pendingWaits[waitId] = (kind, reason) =>
                {
                    if (!pendingWaits.Remove(waitId)) return;
                    latentDue.Remove(waitId);
                    try { timerCancellation.Cancel(); } catch (ObjectDisposedException) { }
                    // A claimed wait stays until its continuation resumes; a cancelled or interrupted one is gone.
                    if (kind != ExecutionEventKinds.WaitElapsed) latentWaits.Remove(waitId);
                    if (terminal) return;
                    try
                    {
                        var elapsedMilliseconds = (long)clock.GetElapsedTime(startTimestamp).TotalMilliseconds;
                        RecordWait(kind, WaitPayload(request, waitId, milliseconds,
                            ("elapsedMilliseconds", elapsedMilliseconds), ("reason", reason), ("mode", LatentMode)), request);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException) { }
                };
                _ = timer.ContinueWith(_ => OnLatentTimer(waitId), CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                // The in-flight count is NOT touched here. Sequence outputs share one lane count (a fan-out boundary moves it down and up again), so
                // a Wait leaving it mid-superstep could release the slot and acknowledge a pause while a sibling is still executing. The single
                // rebalance point is the quiescent halt (ReadQuiescentHalt), where nothing is executing; a boundary in a later superstep also
                // acknowledges a pause once every handler of the previous superstep has ended.
                waitingForNode = request.NodeId;
            }
            return waitId;
        }
        catch
        {
            lock (gate)
            {
                // A request that could not be registered never leaves a live timer or a half-registered entry.
                if (!latentWaits.ContainsKey(waitId)) timerCancellation.Cancel();
            }
            throw;
        }
    }

    private void OnLatentTimer(Guid waitId)
    {
        lock (gate)
        {
            if (!latentWaits.TryGetValue(waitId, out var entry) || entry.Claimed || !pendingWaits.ContainsKey(waitId)) return;
            if (!latentDue.Contains(waitId)) latentDue.Add(waitId);
            SignalLatent();
        }
    }

    /// <summary>Wakes the run loop. Caller holds <see cref="gate"/>.</summary>
    private void SignalLatent()
    {
        var signal = latentSignal;
        latentSignal = NewSignal();
        signal.TrySetResult();
    }

    /// <inheritdoc />
    public WorkflowLatentHalt ReadQuiescentHalt()
    {
        lock (gate)
        {
            if (cancellationRequested || disposed || terminal)
            {
                // Stop, cancel and dispose claim first, and nothing is ever sent after them.
                SettleParkedLatentWaits(cancellationRequested ? ExecutionEventKinds.WaitCancelled : ExecutionEventKinds.WaitInterrupted,
                    cancellationRequested ? "The run was stopped or cancelled." : "The run's owner stopped while the wait was pending.");
                return new([], 0, true, cancellationRequested);
            }
            // The single in-flight rebalance point: a halt means nothing is executing, but nodes that finished never decremented the count.
            inFlightNodes = 0;
            var due = new List<Guid>();
            foreach (var id in latentDue.ToArray())
            {
                if (!pendingWaits.TryGetValue(id, out var settle) || !latentWaits.TryGetValue(id, out var entry) || entry.Claimed) continue;
                entry.Claimed = true;
                settle(ExecutionEventKinds.WaitElapsed, "The requested duration elapsed.");
                due.Add(id);
            }
            latentDue.Clear();
            var parked = latentWaits.Values.Count(entry => !entry.Claimed);
            if (pauseRequested) AcknowledgePause(waitingForNode);
            else if (due.Count == 0 && parked > 0) ReleaseExecutionSlot();
            return new(due, parked, false);
        }
    }

    /// <inheritdoc />
    public async Task WhenLatentSignalAsync(CancellationToken cancellationToken)
    {
        Task signal;
        lock (gate)
        {
            if (latentDue.Count > 0 || cancellationRequested || disposed || terminal) return;
            signal = latentSignal.Task;
        }
        await signal.WaitAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask ResumeLatentWaitAsync(Guid waitId, CancellationToken cancellationToken)
    {
        LatentWaitEntry entry;
        lock (gate)
        {
            if (!latentWaits.TryGetValue(waitId, out var found) || !found.Claimed)
                throw new InvalidOperationException("The latent wait was not claimed by a halt.");
            entry = found;
        }
        try
        {
            // The wait already left the in-flight count when it registered, so reacquiring does not release another node's count.
            await WaitForBoundaryCoreAsync(entry.Request.NodeId, entry.ScopeAtRequest, evaluateBreakpoints: false, releasesInFlight: false, cancellationToken);
        }
        finally
        {
            lock (gate)
            {
                latentWaits.Remove(waitId);
                if (skipBreakpointOnce is { } skipped && skipped.NodeId == entry.Request.NodeId && skipped.ScopeId == entry.ScopeAtRequest) skipBreakpointOnce = null;
            }
        }
    }

    /// <inheritdoc />
    public void SettleLatentWaits(WorkflowLatentSettlement reason)
    {
        lock (gate)
            SettleParkedLatentWaits(ExecutionEventKinds.WaitCancelled, reason switch
            {
                WorkflowLatentSettlement.Cancelled => "The run was stopped or cancelled.",
                WorkflowLatentSettlement.SiblingFailed => "A sibling output failed before the wait elapsed.",
                _ => "The run ended before the wait elapsed."
            });
    }

    /// <summary>Settles every parked (unclaimed) latent wait. Caller holds <see cref="gate"/>. Each wait settles exactly once.</summary>
    private void SettleParkedLatentWaits(string kind, string reason)
    {
        foreach (var id in latentWaits.Values.Where(entry => !entry.Claimed).Select(entry => entry.Id).ToArray())
            if (pendingWaits.TryGetValue(id, out var settle)) settle(kind, reason);
    }

    /// <summary>
    /// Resolves the Wait node a request names: a root node, or, when the request carries a call path, a node of the exact pinned child
    /// that path reaches. The path must resolve through call nodes the run captured, and the request's evidence scope must name those calls
    /// in order, so a Wait event can never be attributed to a call it does not belong to.
    /// </summary>
    private bool TryFindWait(WorkflowWaitRequest request, out WaitConfiguration configured)
    {
        configured = null!;
        var path = request.WorkflowPath.GetValueOrDefault();
        if (path.IsDefaultOrEmpty != (request.CallInvocationId is null)) return false;
        if (!WorkflowWaitClosure.TryResolveCallPath(header.Definition, path, out var owner) || !ScopeNamesCalls(request.ScopeId, path) ||
            !owner.Nodes.TryGetValue(request.NodeId, out var node) || node?.Type != NodeTypes.Wait || node.Wait is not { } wait) return false;
        configured = wait;
        return true;
    }

    private static bool ScopeNamesCalls(string? scopeId, ImmutableArray<WorkflowApprovalScope> path) =>
        path.IsDefaultOrEmpty || WorkflowWaitScope.NamesCalls(scopeId, path.Select(step => step.CallNodeId).ToArray());

    private static Dictionary<string, object?> WaitPayload(WorkflowWaitRequest request, Guid waitId, long milliseconds,
        params (string Name, object? Value)[] middle)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["waitId"] = waitId, ["nodeId"] = request.NodeId, ["durationMilliseconds"] = milliseconds
        };
        foreach (var (name, value) in middle) payload[name] = value;
        if (request.LoopIteration is { } iteration) payload["loopIteration"] = iteration;
        if (request.CallInvocationId is { } call) payload["callInvocationId"] = call;
        return payload;
    }

    private void RecordWait<T>(string kind, T data, WorkflowWaitRequest request) => Append(new(header.RunId, header.RevisionId, 0,
        clock.GetUtcNow(), kind, request.NodeId, request.InvocationId, Data: JsonSerializer.Serialize(data, JsonSerializerOptions.Web))
    { ScopeId = request.ScopeId });

    private void ClearApprovalCustody()
    {
        custody?.Protection.Clear();
        custody = null;
    }

    /// <summary>
    /// Returns the held input only for the live pending request: same id, no decision recorded yet, run not cancelling, and the
    /// input still verifying against its commitment. Anything else, including a settled request, returns false.
    /// </summary>
    public bool TryReadApprovalPayload(Guid requestId, out ApprovalPayloadReadResult? result)
    {
        lock (gate)
        {
            result = null;
            if (custody is not { } held || held.RequestId != requestId || approvalDecision is not null || cancellationRequested ||
                Cancellation.IsCancellationRequested || disposed || !held.Protection.Verify(held.Input)) return false;
            result = new(ApprovalPayloadState.Protected, held.RequestId, held.ActionHash, held.Protection.Descriptor.Commitment, held.Input);
            return true;
        }
    }

    public void DecideApproval(Guid requestId, string actionHash, bool approve, string actor)
    {
        TaskCompletionSource<bool> signal;
        lock (gate)
        {
            RequireOwnedExecution();
            if (cancellationRequested || Cancellation.IsCancellationRequested) throw new WorkflowApprovalConflictException();
            var request = pendingApproval;
            if (request is null || request.RequestId != requestId || request.ActionHash != actionHash)
                throw new WorkflowApprovalConflictException();
            if (approvalDecision is not null)
            {
                if (approvalDecision.Approved != approve) throw new WorkflowApprovalConflictException();
                return;
            }
            var decision = new WorkflowApprovalDecision(requestId, actionHash, approve, actor);
            RecordApproval(approve ? ExecutionEventKinds.ApprovalApproved : ExecutionEventKinds.ApprovalRejected, decision,
                request.Action.ApprovalNodeId, request.Action.ApprovalInvocationId, request.Action.ScopeId);
            approvalDecision = decision;
            signal = approvalSignal!;
        }
        signal.TrySetResult(approve);
    }

    private void ValidateAction(WorkflowApprovalAction action, string prompt)
    {
        if (!WorkflowApprovalEvidence.MatchesDefinition(header.Definition, header.RunId, header.RevisionId,
            header.ContentHash, action, prompt))
            throw new InvalidOperationException("Approval action does not match the captured workflow.");
        // A host that asked for protection never records plaintext, and a protection must commit to exactly the input dispatched.
        if (ProtectApprovalPayloads != (action.Protection is not null) ||
            action.Protection is not null && !WorkflowApprovalEvidence.MatchesProtection(action))
            throw new InvalidOperationException("Approval payload protection does not match the host policy or the captured input.");
    }

    private void RecordApproval<T>(string kind, T data, string nodeId, Guid invocationId, string? scopeId = null) => Append(new(header.RunId, header.RevisionId, 0,
        clock.GetUtcNow(), kind, nodeId, invocationId, Data: JsonSerializer.Serialize(data, JsonSerializerOptions.Web)) { ScopeId = scopeId });

    private void AcknowledgePause(string? nextNodeId)
    {
        if (!paused)
        {
            RecordControl(ExecutionEventKinds.Paused, nextNodeId);
            paused = true;
        }
        ReleaseExecutionSlot();
    }

    private void ReleaseExecutionSlot()
    {
        if (!holdsExecutionSlot) return;
        holdsExecutionSlot = false;
        executionSlot.Release();
    }

    private void RequireOwnedExecution()
    {
        if (terminal || disposed) throw new WorkflowRunControlException();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            ClearApprovalCustody();
            // A wait still pending when the owner goes away is settled now, so a live journal never keeps an unsettled request.
            foreach (var settle in pendingWaits.Values.ToArray())
                settle(ExecutionEventKinds.WaitInterrupted, "The run's owner stopped while the wait was pending.");
            SignalLatent();
            ReleaseExecutionSlot();
            Cancellation.Dispose();
        }
    }
}
