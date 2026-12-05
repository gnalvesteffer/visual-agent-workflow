using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VisualAgentWorkflow.AgentFramework;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Hosting;

/// <summary>Bounded, process-owned execution. Paused continuations release the shared execution slot.</summary>
public sealed class LocalWorkflowRuntime(IWorkflowRunStore journal, ILogger<LocalWorkflowRuntime> logger,
    INodeToolBroker? tools = null, IAgentNodeExecutor? agents = null,
    ParallelCollaborationRuntimeOptions? collaborationOptions = null,
    IWorkflowAdmissionSnapshotProvider? admissionProvider = null)
    : BackgroundService, IWorkflowClient, IParameterizedWorkflowClient, IWorkflowRunControl, IWorkflowDebugControl, IWorkflowApprovalClient, IWorkflowApprovalPayloadReader, IWorkflowRunListingClient
{
    // Preserve the original constructor for existing source and binary consumers.
    public LocalWorkflowRuntime(FileRunJournal journal, ILogger<LocalWorkflowRuntime> logger, INodeToolBroker? tools = null,
        IAgentNodeExecutor? agents = null, ParallelCollaborationRuntimeOptions? collaborationOptions = null,
        IWorkflowAdmissionSnapshotProvider? admissionProvider = null)
        : this((IWorkflowRunStore)journal, logger, tools, agents, collaborationOptions, admissionProvider) { }

    /// <summary>
    /// EXPERIMENTAL, default off (Decision 0075). When on, new approval requests record a commitment instead of the exact
    /// input, which is held in this process only while the request is pending and read through
    /// <see cref="IWorkflowApprovalPayloadReader"/>. Only the approval-specific <c>approval.requested</c> copy changes; the run
    /// input and upstream node evidence stay plaintext. Single-process, development containment; not a production control.
    /// </summary>
    public bool ProtectApprovalPayloads { get; init; }

    private readonly SequenceDrainOptions? sequenceDrainOptions;
    private TimeProvider clock = TimeProvider.System;
    private WorkflowWaitOptions waitOptions = WorkflowWaitOptions.Default;

    /// <summary>
    /// Adds host-owned Wait bounds (Decision 0081): the per-wait maximum, the per-run cumulative budget, and the number of
    /// concurrently admitted Wait-capable runs. The options type is required so existing calls never bind here.
    /// </summary>
    public LocalWorkflowRuntime(IWorkflowRunStore journal, ILogger<LocalWorkflowRuntime> logger, INodeToolBroker? tools,
        IAgentNodeExecutor? agents, ParallelCollaborationRuntimeOptions? collaborationOptions,
        IWorkflowAdmissionSnapshotProvider? admissionProvider, WorkflowWaitOptions waitOptions, TimeProvider? timeProvider = null)
        : this(journal, logger, tools, agents, collaborationOptions, admissionProvider)
    {
        ArgumentNullException.ThrowIfNull(waitOptions);
        this.waitOptions = waitOptions;
        clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Adds a host clock for event timestamps and deadlines; the parameter is required so existing calls never bind here.</summary>
    public LocalWorkflowRuntime(IWorkflowRunStore journal, ILogger<LocalWorkflowRuntime> logger, INodeToolBroker? tools,
        IAgentNodeExecutor? agents, ParallelCollaborationRuntimeOptions? collaborationOptions,
        IWorkflowAdmissionSnapshotProvider? admissionProvider, TimeProvider timeProvider)
        : this(journal, logger, tools, agents, collaborationOptions, admissionProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        clock = timeProvider;
    }

    /// <summary>Adds host-owned Sequence drain settings; the new parameter is required so existing calls never bind here.</summary>
    public LocalWorkflowRuntime(IWorkflowRunStore journal, ILogger<LocalWorkflowRuntime> logger, INodeToolBroker? tools,
        IAgentNodeExecutor? agents, ParallelCollaborationRuntimeOptions? collaborationOptions,
        IWorkflowAdmissionSnapshotProvider? admissionProvider, SequenceDrainOptions sequenceDrainOptions)
        : this(journal, logger, tools, agents, collaborationOptions, admissionProvider)
    {
        ArgumentNullException.ThrowIfNull(sequenceDrainOptions);
        this.sequenceDrainOptions = sequenceDrainOptions;
    }

    private const int MaximumOwnedRuns = 32;
    private sealed record Request(Guid RunId, WorkflowRevision Revision, string Input,
        System.Collections.Immutable.ImmutableSortedDictionary<string, string>? Parameters, ControlledRun Control);
    private readonly Channel<Request> queue = Channel.CreateBounded<Request>(MaximumOwnedRuns);
    private readonly ConcurrentDictionary<Guid, ControlledRun> ownedRuns = new();
    private readonly SemaphoreSlim executionSlot = new(1, 1);
    private readonly object admission = new();
    private bool accepting;
    private IDisposable? ownership;
    private bool cleanupRequired;

    private void WarnIfRunsSkipped(int skipped)
    {
        if (skipped > 0)
            logger.LogWarning("{SkippedRuns} stored run(s) could not be read by this build (they may have been written by a newer version) and were left untouched; they were not marked interrupted.", skipped);
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        lock (admission)
        {
            if (ownership is not null || accepting) throw new InvalidOperationException("The runtime already owns this store.");
            ownership = (journal as ILocalRuntimeOwnershipStore)?.AcquireRuntimeOwnership();
            cleanupRequired = true;
        }
        try
        {
            lock (admission) WarnIfRunsSkipped(journal.MarkUnfinishedAsInterrupted(clock));
            await base.StartAsync(cancellationToken);
            lock (admission) accepting = true;
        }
        catch
        {
            lock (admission) { cleanupRequired = false; ownership?.Dispose(); ownership = null; }
            throw;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        lock (admission) accepting = false;
        try { await base.StopAsync(cancellationToken); }
        finally
        {
            // .NET 10 may cancel BackgroundService before ExecuteAsync ever starts.
            // Its finally then cannot drain admitted runs. Never finalize while a timed-out
            // worker is still active: its event writer still owns those continuations.
            if (ExecuteTask is null || ExecuteTask.IsCompleted) FinishStoppedRuns();
        }
    }

    public Task<RunSnapshot> StartRunAsync(WorkflowDefinition definition, string input) =>
        StartRevisionWithParametersAsync(WorkflowRevision.Create(definition, "local-developer"), input, null);

    public Task<RunSnapshot> StartRunWithParametersAsync(WorkflowDefinition definition, string input,
        IReadOnlyDictionary<string, string>? parameters) =>
        StartRevisionWithParametersAsync(WorkflowRevision.Create(definition, "local-developer"), input, parameters);

    public Task<RunSnapshot> StartPausedRunAsync(WorkflowDefinition definition, string input) =>
        StartRevisionWithParametersAsync(WorkflowRevision.Create(definition, "local-developer"), input, null, startPaused: true);

    public Task<RunSnapshot> StartPausedRunWithParametersAsync(WorkflowDefinition definition, string input,
        IReadOnlyDictionary<string, string>? parameters) =>
        StartRevisionWithParametersAsync(WorkflowRevision.Create(definition, "local-developer"), input, parameters, startPaused: true);

    public Task<RunSnapshot> StartRevisionAsync(WorkflowRevision revision, string input) =>
        StartRevisionWithParametersAsync(revision, input, null);
    public Task<RunSnapshot> StartRevisionPausedAsync(WorkflowRevision revision, string input) =>
        StartRevisionWithParametersAsync(revision, input, null, startPaused: true);

    public Task<RunSnapshot> StartRevisionWithParametersAsync(WorkflowRevision revision, string input,
        IReadOnlyDictionary<string, string>? parameters, bool startPaused = false) =>
        StartRevisionWithStartContextAsync(revision, input, parameters, null, startPaused);

    /// <summary>
    /// Starts a revision recording host-asserted operation-start provenance in the run header (Decision 0080).
    /// A non-null <paramref name="startContext"/> requires a store implementing <see cref="IStartContextWorkflowRunStore"/>;
    /// otherwise <see cref="NotSupportedException"/> is thrown before anything is admitted or written.
    /// </summary>
    public async Task<RunSnapshot> StartRevisionWithStartContextAsync(WorkflowRevision revision, string input,
        IReadOnlyDictionary<string, string>? parameters, WorkflowStartContext? startContext, bool startPaused = false)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Length > 16_384) throw new ArgumentException("Input exceeds 16,384 characters.", nameof(input));
        // Decision 0070 (inline Sequence in For Each, increment 2c): the service entry runs a marked definition only with a nonzero host abandon
        // grace, and never paused (pause, step and breakpoints are unproven for the barrier). Refuse by name before anything is admitted or written.
        WorkflowValidator.ThrowIfExecutionRefused(revision.Definition, ForEachSequenceEntry.Service, sequenceDrainOptions?.AbandonGrace);
        if (startPaused) WorkflowValidator.ThrowIfControlRefused(revision.Definition);
        var resolved = WorkflowParameters.Resolve(revision.Definition, parameters);
        // An over-bound wait is rejected at admission, never clamped (Decision 0081).
        if (waitOptions.Check(revision.Definition) is { IsEmpty: false } waitIssues)
            throw new WorkflowWaitAdmissionException(waitIssues);
        if (resolved is not null && journal is not IParameterizedWorkflowRunStore)
            throw new NotSupportedException("The configured run store cannot persist workflow parameter evidence.");
        if (startContext is not null)
        {
            if (journal is not IStartContextWorkflowRunStore)
                throw new NotSupportedException("The configured run store cannot persist operation start context.");
            if (startContext.Check() is { } startContextError) throw new ArgumentException(startContextError, nameof(startContext));
        }
        await AdmitAsync(revision);
        return StartRevision(revision, input, resolved, startPaused, startContext);
    }

    private async Task AdmitAsync(WorkflowRevision revision)
    {
        if (admissionProvider is null) return;
        WorkflowAdmissionHostSnapshot host;
        try
        {
            host = await admissionProvider.CaptureAsync();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError("Workflow admission snapshot could not be captured: {ExceptionType}.", error.GetType().Name);
            throw new WorkflowAdmissionUnavailableException();
        }

        var package = WorkflowPackageJson.Create(revision.Definition,
            revision.Layout ?? WorkflowLayout.Create(revision.Definition));
        var report = WorkflowAdmission.Assess(package, host);
        if (!report.HostDependenciesSatisfied) throw new WorkflowAdmissionException(report);
    }

    private RunSnapshot StartRevision(WorkflowRevision revision, string input,
        System.Collections.Immutable.ImmutableSortedDictionary<string, string>? parameters, bool startPaused,
        WorkflowStartContext? startContext = null)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(input);
        lock (admission)
        {
            var snapshot = startContext is not null
                ? ((IStartContextWorkflowRunStore)journal).Create(revision, input, parameters, startContext)
                : parameters is null
                    ? journal.Create(revision, input)
                    : ((IParameterizedWorkflowRunStore)journal).Create(revision, input, parameters);
            var holdsWait = WorkflowWaitOptions.ContainsWait(revision.Definition);
            // Wait-capable runs are capped well below the admission limit so waiting cannot starve other work.
            var waitCapacityFull = holdsWait && ownedRuns.Values.Count(run => run.HoldsWaitCapacity) >= waitOptions.MaximumWaitingRuns;
            if (accepting && ownedRuns.Count < MaximumOwnedRuns && !waitCapacityFull)
            {
                var control = new ControlledRun(journal, snapshot.Header, executionSlot, clock, waitOptions, ProtectApprovalPayloads);
                if (startPaused) control.RequestPause();
                ownedRuns[snapshot.Header.RunId] = control;
                if (queue.Writer.TryWrite(new(snapshot.Header.RunId, revision, input, parameters, control)))
                    return journal.Get(snapshot.Header.RunId)!;
                ownedRuns.TryRemove(snapshot.Header.RunId, out _);
                control.Dispose();
            }
            var latest = journal.Get(snapshot.Header.RunId)!;
            journal.Append(new(snapshot.Header.RunId, revision.RevisionId, latest.Events.Length + 1, clock.GetUtcNow(),
                ExecutionEventKinds.Failed, Data: waitCapacityFull && accepting
                    ? $"The host admits at most {waitOptions.MaximumWaitingRuns} concurrent runs that contain a Wait node."
                    : "The local execution queue is full or stopping."));
            return journal.Get(snapshot.Header.RunId)!;
        }
    }

    public Task<RunSnapshot?> GetRunAsync(Guid runId) => Task.FromResult(journal.Get(runId));
    public Task<IReadOnlyList<RunSnapshot>> ListRunsAsync() => Task.FromResult(journal.List());
    public Task<ReadableRunList> ListReadableRunsAsync() => Task.FromResult(journal.ListReadable());

    public Task PauseRunAsync(Guid runId) { RequireControllableRun(runId).RequestPause(); return Task.CompletedTask; }
    public Task ResumeRunAsync(Guid runId) { RequireOwnedRun(runId).Resume(); return Task.CompletedTask; }
    public Task SetBreakpointsAsync(Guid runId, IReadOnlyCollection<string> nodeIds) { RequireControllableRun(runId).SetBreakpoints(nodeIds); return Task.CompletedTask; }
    public Task StepRunAsync(Guid runId) { RequireControllableRun(runId).Step(); return Task.CompletedTask; }
    public Task CancelRunAsync(Guid runId)
    {
        if (ownedRuns.TryGetValue(runId, out var run)) run.Cancel();
        return Task.CompletedTask;
    }

    public Task DecideApprovalAsync(Guid runId, Guid requestId, string actionHash, bool approve) =>
        DecideApprovalAsync(runId, requestId, actionHash, approve, "local-developer");

    /// <summary>Trusted host entry point. Derive actor from authenticated server context, never request JSON.</summary>
    public Task DecideApprovalAsync(Guid runId, Guid requestId, string actionHash, bool approve, string actor)
    {
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 256 || actor.Any(char.IsControl)) throw new ArgumentException("A bounded host actor is required.", nameof(actor));
        if (actionHash is not { Length: 64 } || !actionHash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new ArgumentException("An action SHA-256 fingerprint is required.", nameof(actionHash));
        var snapshot = journal.Get(runId) ?? throw new KeyNotFoundException("Unknown run.");
        if (AcknowledgesRecordedDecision(snapshot, requestId, actionHash, approve)) return Task.CompletedTask;
        try
        {
            lock (admission)
            {
                if (!accepting || !ownedRuns.TryGetValue(runId, out var control)) throw new WorkflowApprovalConflictException();
                control.DecideApproval(requestId, actionHash, approve, actor);
            }
        }
        catch (Exception error) when (error is WorkflowApprovalConflictException or WorkflowRunControlException)
        {
            // Another caller may have decided and completed the run after our first snapshot.
            if (!AcknowledgesRecordedDecision(journal.Get(runId)!, requestId, actionHash, approve))
                throw new WorkflowApprovalConflictException();
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<ApprovalPayloadReadResult?> ReadApprovalPayloadAsync(Guid runId, Guid requestId, CancellationToken cancellationToken = default)
    {
        var snapshot = journal.Get(runId);
        var recorded = snapshot?.Events.Where(e => e.Kind == ExecutionEventKinds.ApprovalRequested)
            .Select(WorkflowApprovalEvidence.ReadRequest).FirstOrDefault(r => r?.RequestId == requestId);
        if (recorded is null) return Task.FromResult<ApprovalPayloadReadResult?>(null);
        var state = WorkflowApprovalEvidence.Classify(recorded);
        if (state != ApprovalPayloadState.Protected) return Task.FromResult<ApprovalPayloadReadResult?>(new(state, requestId, null, null, null));
        ApprovalPayloadReadResult? live = null;
        lock (admission)
        {
            if (accepting && ownedRuns.TryGetValue(runId, out var control) && control.TryReadApprovalPayload(requestId, out live) &&
                (live?.ActionHash != recorded.ActionHash || live.Commitment != recorded.Payload?.Commitment)) live = null;
        }
        return Task.FromResult<ApprovalPayloadReadResult?>(live ?? new(ApprovalPayloadState.ProtectedUnavailable, requestId, recorded.ActionHash, recorded.Payload?.Commitment, null));
    }

    internal ControlledRun? OwnedRunForTest(Guid runId) => ownedRuns.TryGetValue(runId, out var control) ? control : null;

    private static bool AcknowledgesRecordedDecision(RunSnapshot snapshot, Guid requestId, string actionHash, bool approve)
    {
        var previous = snapshot.Events.Where(e => e.Kind is ExecutionEventKinds.ApprovalApproved or ExecutionEventKinds.ApprovalRejected)
            .Select(WorkflowApprovalEvidence.ReadDecision).FirstOrDefault(d => d?.RequestId == requestId);
        if (previous is null) return false;
        if (previous.ActionHash != actionHash || previous.Approved != approve) throw new WorkflowApprovalConflictException();
        return true; // A retry acknowledges the original record and actor, including after terminal cleanup.
    }

    /// <summary>The owned run for pause, step or breakpoints; a marked inline For Each Sequence run refuses these by name (Decision 0070, 2c).</summary>
    private ControlledRun RequireControllableRun(Guid id)
    {
        var control = RequireOwnedRun(id);
        WorkflowValidator.ThrowIfControlRefused(control.Definition);
        return control;
    }

    private ControlledRun RequireOwnedRun(Guid id)
    {
        if (ownedRuns.TryGetValue(id, out var control)) return control;
        if (journal.Get(id) is null) throw new KeyNotFoundException("Unknown run.");
        throw new WorkflowRunControlException();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var continuations = new List<Task>();
        try
        {
            await foreach (var request in queue.Reader.ReadAllAsync(stoppingToken))
            {
                continuations.RemoveAll(task => task.IsCompleted);
                // Each context can wait independently, but the gate admits only one executing
                // workflow at a time. A pause releases that slot without rebuilding the graph.
                continuations.Add(Task.Run(() => ExecuteRequest(request, stoppingToken), CancellationToken.None));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            lock (admission) accepting = false;
            await Task.WhenAll(continuations);
            FinishStoppedRuns();
        }
    }

    private void FinishStoppedRuns()
    {
        lock (admission)
        {
            if (!cleanupRequired) return;
            cleanupRequired = false;
            accepting = false;
            queue.Writer.TryComplete();
            while (queue.Reader.TryRead(out var pending))
            {
                ownedRuns.TryRemove(pending.RunId, out _);
                pending.Control.Dispose();
            }
            try { WarnIfRunsSkipped(journal.MarkUnfinishedAsInterrupted(clock)); }
            finally { ownership?.Dispose(); ownership = null; }
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        if (ExecuteTask is null || ExecuteTask.IsCompleted) FinishStoppedRuns();
    }

    private async Task ExecuteRequest(Request request, CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, request.Control.Cancellation.Token);
        try
        {
            await new WorkflowRunner(tools, agents, collaborationOptions) { Clock = clock, SequenceAbandonGrace = sequenceDrainOptions?.AbandonGrace, ServiceEntry = true }
                .ExecuteControlledWithParametersAsync(request.RunId, request.Revision, request.Input,
                request.Parameters, request.Control.RecordAsync, request.Control, linked.Token);
        }
        catch (OperationCanceledException cancelled) when (linked.IsCancellationRequested || cancelled is LatentRunStoppedException) { }
        catch (Exception error)
        {
            logger.LogError("Run {RunId} failed with {ExceptionType}.", request.RunId, error.GetType().Name);
        }
        finally
        {
            ownedRuns.TryRemove(request.RunId, out _);
            request.Control.Dispose();
        }
    }
}
