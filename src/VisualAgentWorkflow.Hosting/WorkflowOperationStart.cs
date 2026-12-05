using System.Collections.Immutable;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Hosting;

/// <summary>
/// Outcome of <see cref="WorkflowOperationStartExtensions.StartOperationAsync"/>. <see cref="Run"/> is null exactly
/// when validation rejected the request, in which case nothing was started or persisted. The operation id and actor
/// are returned to the host here and are also recorded as host-asserted, unauthenticated labels in the run header's
/// <see cref="RunHeader.StartContext"/> (Decision 0080). They are never used for authorization.
/// </summary>
public sealed record WorkflowOperationStartResult(WorkflowStartRequestResult Validation, RunSnapshot? Run,
    string? OperationId, string? Actor)
{
    public bool Started => Run is not null;
    public ImmutableArray<WorkflowStartRequestError> Errors => Validation.Errors;
}

/// <summary>Host-side shim for Decision 0080's first slice: validate an operation request, then start unchanged.</summary>
public static class WorkflowOperationStartExtensions
{
    public const int MaximumActorLength = WorkflowStartContext.MaximumLabelLength;
    public const int MaximumRequestIdLength = WorkflowStartContext.MaximumLabelLength;

    /// <summary>
    /// Validates <paramref name="request"/> against <paramref name="implementation"/> and, only when valid, calls the
    /// existing <see cref="LocalWorkflowRuntime.StartRevisionAsync"/> with the mapped entry input and the pinned
    /// workflow revision. The host owns authorization. <paramref name="actor"/> and <paramref name="requestId"/> are
    /// optional host-asserted, unauthenticated labels (1–128 characters, no control characters): they are returned in the
    /// result and stored in the run header's start context, never in events or any hash. <paramref name="requestId"/> is a
    /// correlation label only; it gives no idempotency or dedupe. The run store must implement
    /// <see cref="IStartContextWorkflowRunStore"/>, otherwise <see cref="NotSupportedException"/> is thrown before anything is written.
    /// </summary>
    public static async Task<WorkflowOperationStartResult> StartOperationAsync(this LocalWorkflowRuntime runtime,
        WorkflowStartRequest request, WorkflowInterfaceImplementationRevision implementation, string? actor = null,
        string? requestId = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var validation = WorkflowStartRequestValidator.Validate(request, implementation);
        if (actor is not null && (actor.Length is 0 or > MaximumActorLength || actor.Any(char.IsControl)))
            validation = new([.. validation.Errors,
                new("invalid_actor", "actor", $"The actor must be 1–{MaximumActorLength} characters without control characters.")],
                null, validation.Operation);
        if (requestId is not null && !WorkflowStartContext.IsValidLabel(requestId))
            validation = new([.. validation.Errors,
                new("invalid_request_id", "requestId", $"The request id must be 1–{MaximumRequestIdLength} characters without control characters.")],
                null, validation.Operation);
        if (!validation.Succeeded) return new(validation, null, null, null);

        var pin = validation.Operation!.Workflow;
        var revision = WorkflowRevision.Rehydrate(pin.RevisionId, pin.Definition, "operation-start", null,
            DateTimeOffset.UtcNow, pin.ContentHash);
        var operation = validation.Operation;
        var context = new WorkflowStartContext(WorkflowStartContext.CurrentSchema, operation.Interface.Definition.InterfaceId,
            operation.Interface.RevisionId, operation.ImplementationRevisionId, operation.OperationId)
        { RequestId = requestId, Actor = actor };
        var run = await runtime.StartRevisionWithStartContextAsync(revision, validation.EntryInput!, null, context);
        return new(validation, run, validation.Operation.OperationId, actor);
    }
}
