using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Hosting;

/// <summary>Local synchronous persistence boundary. Hosts own lifecycle, access policy and exclusive runtime ownership.
/// A batch atomically publishes events and their derived run state; expectedSequence is the last committed sequence.
/// Reads return a consistent snapshot. A failed validation/conflict publishes nothing. No retry or execution is implied.</summary>
public interface IWorkflowRunStore
{
    RunSnapshot Create(WorkflowRevision revision, string input);
    RunSnapshot? Get(Guid runId);
    IReadOnlyList<RunSnapshot> List();
    RunSnapshot Append(Guid runId, long expectedSequence, IReadOnlyList<ExecutionEvent> events);
}

/// <summary>Optional persistence capability for immutable per-run workflow parameter evidence.</summary>
public interface IParameterizedWorkflowRunStore : IWorkflowRunStore
{
    RunSnapshot Create(WorkflowRevision revision, string input, System.Collections.Immutable.ImmutableSortedDictionary<string, string>? parameters);
}

/// <summary>Optional persistence capability for header-level, host-asserted operation-start provenance (Decision 0080).
/// Stores lacking it cannot start a run with a context; the runtime throws <see cref="NotSupportedException"/> first.</summary>
public interface IStartContextWorkflowRunStore : IParameterizedWorkflowRunStore
{
    RunSnapshot Create(WorkflowRevision revision, string input, System.Collections.Immutable.ImmutableSortedDictionary<string, string>? parameters,
        WorkflowStartContext? startContext);
}

/// <summary>Optional capability: list readable runs and report unreadable ones. Strict <see cref="IWorkflowRunStore.List"/> is unchanged.</summary>
public interface IReadableWorkflowRunStore : IWorkflowRunStore
{
    ReadableRunList ListReadable();
}

/// <summary>The store changed after the caller's snapshot. Never blindly retry external operations.</summary>
public sealed class WorkflowRunStoreConflictException() : InvalidOperationException("The run store sequence has changed.");

public static class WorkflowRunStoreExtensions
{
    /// <summary>Resilient listing. Stores without the capability keep all-or-nothing semantics via <c>List()</c>.</summary>
    public static ReadableRunList ListReadable(this IWorkflowRunStore store) =>
        store is IReadableWorkflowRunStore readable ? readable.ListReadable() : new(store.List(), []);

    public static void Append(this IWorkflowRunStore store, ExecutionEvent evt) =>
        store.Append(evt.RunId, evt.Sequence - 1, [evt]);

    /// <summary>Only an exclusive local runtime owner may interrupt abandoned runs. This is not recovery or a lease.
    /// Runs this build cannot read (for example written by a newer version) are left untouched; the count is returned.</summary>
    public static int MarkUnfinishedAsInterrupted(this IWorkflowRunStore store) =>
        MarkUnfinishedAsInterrupted(store, TimeProvider.System);

    /// <summary>As the parameterless overload, stamping the interruption from the supplied clock. Returns the number of
    /// unreadable runs skipped. Only per-run read failures are skipped; other errors, including append failures, propagate.</summary>
    public static int MarkUnfinishedAsInterrupted(this IWorkflowRunStore store, TimeProvider clock)
    {
        var listing = store.ListReadable();
        foreach (var snapshot in listing.Runs.Where(r => !r.IsTerminal))
            store.Append(new(snapshot.Header.RunId, snapshot.Header.RevisionId, snapshot.Events.Length + 1,
                clock.GetUtcNow(), ExecutionEventKinds.Interrupted,
                Data: "The runtime stopped before recording a terminal outcome. This run was not resumed."));
        return listing.Skipped.Count;
    }
}
