namespace VisualAgentWorkflow.Core;

public sealed record WorkflowDraft(WorkflowDefinition Definition, long Generation, Guid? HeadRevisionId, Guid? ActiveRevisionId)
{
    /// <summary>Immutable provenance for the initial normalization that produced this draft, if any.</summary>
    public WorkflowNormalizationProvenance? NormalizationProvenance { get; init; }
}
public sealed record PublishedWorkflowRevision(int Version, WorkflowRevision Revision);
public sealed record WorkflowAuditEntry(long Sequence, string WorkflowId, string Actor, DateTimeOffset Timestamp,
    string Kind, long Generation, Guid? RevisionId, string ContentHash);

/// <summary>Definition lifecycle. Hosts own actor identity, authorization, and persistence.</summary>
public interface IWorkflowCatalog
{
    Task<WorkflowDraft?> GetDraftAsync(string workflowId);
    Task<IReadOnlyList<WorkflowDraft>> ListDraftsAsync();
    Task<WorkflowDraft> SaveDraftAsync(WorkflowDefinition definition, long expectedGeneration);
    Task<PublishedWorkflowRevision> PublishAsync(string workflowId, long expectedGeneration);
    Task<PublishedWorkflowRevision?> GetRevisionAsync(Guid revisionId);
    Task<IReadOnlyList<PublishedWorkflowRevision>> ListRevisionsAsync(string workflowId);
    Task<WorkflowDraft> RestoreDraftAsync(string workflowId, Guid revisionId, long expectedGeneration);
    Task<WorkflowDraft> ActivateAsync(string workflowId, Guid revisionId, long expectedGeneration);
    Task<IReadOnlyList<WorkflowAuditEntry>> ReadAuditAsync(string workflowId);
}

/// <summary>
/// Optional reversible removal of a workflow from the active list ("Deleted workflows" in Studio). Revisions, audit and run history are kept
/// and the workflow can be restored, so this is the least destructive way to remove a workflow a user no longer wants.
/// </summary>
public interface IWorkflowArchiveCatalog
{
    Task ArchiveWorkflowAsync(string workflowId, long expectedGeneration);
}

/// <summary>Optional catalog boundary for explicitly publishing a migration candidate.</summary>
public interface IWorkflowMigrationCatalog
{
    Task<PublishedWorkflowRevision> PublishMigratedAsync(WorkflowRevision revision, long expectedGeneration);
}

/// <summary>Catalog boundary for explicitly promoting a saveable invalid draft into a valid revision.</summary>
public interface IWorkflowDraftPromotionCatalog
{
    Task<PublishedWorkflowRevision> PublishPromotedDraftAsync(WorkflowDraftPromotionResult promotion,
        long expectedGeneration);
}

/// <summary>Optional atomic draft persistence for legacy schema normalization.</summary>
public interface IWorkflowNormalizationCatalog
{
    Task<WorkflowDesign> SaveNormalizedDesignAsync(WorkflowDefinition definition, WorkflowLayout layout,
        WorkflowNormalizationProvenance provenance, long expectedGeneration);
}

public interface IPublishedWorkflowClient : IWorkflowClient
{
    Task<RunSnapshot> StartPublishedRunAsync(Guid revisionId, string input);
}

public interface IParameterizedPublishedWorkflowClient
{
    Task<RunSnapshot> StartPublishedRunWithParametersAsync(Guid revisionId, string input,
        IReadOnlyDictionary<string, string>? parameters);
    Task<RunSnapshot> StartPublishedPausedWithParametersAsync(Guid revisionId, string input,
        IReadOnlyDictionary<string, string>? parameters);
}

public sealed class WorkflowConflictException(string workflowId, long expected, long actual)
    : InvalidOperationException($"Workflow '{workflowId}' changed: expected generation {expected}, actual {actual}.")
{
    public long ExpectedGeneration { get; } = expected;
    public long ActualGeneration { get; } = actual;
}
