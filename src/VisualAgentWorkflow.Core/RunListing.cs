namespace VisualAgentWorkflow.Core;

/// <summary>A stored run that a listing could not read. Payload-free: the reason is a short fixed phrase, never raw content.</summary>
public sealed record SkippedRun(string RunRef, string Reason);

/// <summary>Readable runs plus a report of runs this build could not read (for example, written by a newer version).</summary>
public sealed record ReadableRunList(IReadOnlyList<RunSnapshot> Runs, IReadOnlyList<SkippedRun> Skipped);

/// <summary>Observer-facing counterpart of <see cref="ReadableRunList"/>: payload-free summaries plus the skipped report.</summary>
public sealed record ObservedRunList(IReadOnlyList<RunSummary> Runs, IReadOnlyList<SkippedRun> Skipped);

/// <summary>Optional client capability: list readable runs and report unreadable ones instead of failing the whole list.
/// Separate from <see cref="IWorkflowClient"/> to preserve existing host implementations. Per-run reads stay fail-closed.</summary>
public interface IWorkflowRunListingClient
{
    Task<ReadableRunList> ListReadableRunsAsync();
}

/// <summary>Optional observer capability with the same resilient-listing contract as <see cref="IWorkflowRunListingClient"/>.</summary>
public interface IWorkflowRunListingObserver
{
    Task<ObservedRunList> ListReadableRunsAsync(CancellationToken cancellationToken = default);
}

public static class RunListingText
{
    public const string NewerFormatReason = "content hash mismatch: the run was written in a newer format";
    public const string UnreadableReason = "unreadable";

    /// <summary>Plain-language notice for users; carries no run identifiers.</summary>
    public static string? Notice(int skipped) => skipped switch
    {
        <= 0 => null,
        1 => "1 run could not be read by this build (it may have been written by a newer version).",
        _ => $"{skipped} runs could not be read by this build (they may have been written by a newer version)."
    };
}
