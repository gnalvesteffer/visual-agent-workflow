using System.Collections.Immutable;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Hosting;

/// <summary>Single-process local evidence reader; never invokes a workflow or loads providers.</summary>
public sealed class JournalRunObserver : IWorkflowRunObserver, IWorkflowRunListingObserver, IWorkflowRunReconciliationObserver
{
    private readonly IWorkflowRunStore journal;
    public JournalRunObserver(FileRunJournal journal) : this((IWorkflowRunStore)journal) { }
    private JournalRunObserver(IWorkflowRunStore store) => journal = store;
    public static JournalRunObserver FromStore(IWorkflowRunStore store) => new(store);

    public Task<RunReconciliation?> GetReconciliationAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(journal is IWorkflowRunReconciliationStore assessments ? assessments.GetReconciliation(runId) :
            journal.Get(runId) is { } snapshot ? WorkflowRunReconciliation.Assess(snapshot, null) : null);
    }

    public Task<IReadOnlyList<RunSummary>> ListRunsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<RunSummary> summaries = journal.List().Select(RunSummary.From)
            .OrderByDescending(r => r.LastEventAt).ThenBy(r => r.RunId).Take(50).ToArray();
        return Task.FromResult(summaries);
    }

    public Task<ObservedRunList> ListReadableRunsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var listing = journal.ListReadable();
        IReadOnlyList<RunSummary> summaries = listing.Runs.Select(RunSummary.From)
            .OrderByDescending(r => r.LastEventAt).ThenBy(r => r.RunId).Take(50).ToArray();
        return Task.FromResult(new ObservedRunList(summaries, listing.Skipped));
    }

    public Task<RunSnapshot?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(journal.Get(runId));
    }

    public Task<RunEventPage?> GetEventsAsync(Guid runId, long afterSequence, int limit = 256, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (afterSequence < 0 || limit is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(afterSequence));
        var snapshot = journal.Get(runId);
        if (snapshot is null) return Task.FromResult<RunEventPage?>(null);
        if (afterSequence > snapshot.Events.Length) throw new ArgumentOutOfRangeException(nameof(afterSequence));
        var events = snapshot.Events.Skip((int)afterSequence).Take(limit).ToImmutableArray();
        return Task.FromResult<RunEventPage?>(new(runId, snapshot.Header.RevisionId, afterSequence, snapshot.Events.Length,
            events, afterSequence + events.Length < snapshot.Events.Length));
    }
}
