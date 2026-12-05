using Microsoft.Extensions.Configuration;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;

namespace VisualAgentWorkflow.Studio;

/// <summary>
/// EXPERIMENTAL host setting (Decision 0075), default off: <c>WorkflowStudio:ExperimentalProtectApprovalPayloads</c> (environment
/// <c>WorkflowStudio__ExperimentalProtectApprovalPayloads</c>). The default Studio run does not enable it. When on, new approval
/// requests record a commitment instead of the exact input; the run input and upstream node evidence stay plaintext.
/// </summary>
public static class StudioApprovalPayloadSetting
{
    public const string Key = "WorkflowStudio:ExperimentalProtectApprovalPayloads";

    /// <summary>An unparseable value throws rather than silently choosing a side.</summary>
    public static ApprovalPayloadProtectionOptions FromConfiguration(IConfiguration configuration) =>
        new() { ProtectApprovalPayloads = configuration.GetValue(Key, false) };
}

/// <summary>
/// Host setting for the Sequence abandon grace (Decision 0070): <c>WorkflowStudio:SequenceAbandonGrace</c> in seconds (environment
/// <c>WorkflowStudio__SequenceAbandonGrace</c>). Unset by default, which keeps every run that does not need it unchanged and refuses a
/// marked inline For Each Sequence workflow at start with <c>foreach.sequence.entry</c>. A set value must be positive, finite and at most
/// 24 hours (an invalid value stops Studio at startup). It applies host-wide: workflow authors and run input cannot change it, and a
/// root Sequence also uses it to bound how long it waits for in-flight outputs after a failure or cancellation.
/// </summary>
public static class StudioSequenceDrainSetting
{
    public const string Key = "WorkflowStudio:SequenceAbandonGrace";

    public static SequenceDrainOptions FromConfiguration(IConfiguration configuration) =>
        new(configuration.GetValue<double?>(Key) is { } seconds
            ? double.IsFinite(seconds) && seconds <= SequenceDrainOptions.MaximumAbandonGrace.TotalSeconds
                ? TimeSpan.FromSeconds(seconds)
                : throw new InvalidOperationException($"{Key} must be a finite number of seconds no larger than {SequenceDrainOptions.MaximumAbandonGrace.TotalSeconds:0}.")
            : null);
}

/// <summary>
/// <c>GET /api/runs/{id}/approvals/{requestId}/payload</c>: the exact input of the one live pending protected request, read from
/// the process that holds it. It sits behind Studio's development loopback containment, the same as the decision route; that is
/// development containment, not production authentication, and nothing here is a production control. Every response, including
/// errors, is <c>Cache-Control: no-store</c>.
/// </summary>
public static class ApprovalPayloadEndpoint
{
    public const string Template = "/api/runs/{id:guid}/approvals/{requestId:guid}/payload";

    public static IEndpointRouteBuilder MapApprovalPayloadRoute(this IEndpointRouteBuilder app)
    {
        app.MapGet(Template, Handle);
        return app;
    }

    private static async Task<IResult> Handle(Guid id, Guid requestId, IWorkflowApprovalPayloadReader reader, HttpContext http, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        var result = await reader.ReadApprovalPayloadAsync(id, requestId, cancellationToken);
        if (result is null) return Results.NotFound();
        if (result is not { State: ApprovalPayloadState.Protected, Input: { } input })
            return Results.Conflict(new { state = StateName(result.State), error = "No payload is available for this request from this process." });
        return Results.Ok(new { requestId = result.RequestId, actionHash = result.ActionHash, commitment = result.Commitment, input });
    }

    private static string StateName(ApprovalPayloadState state) => state switch
    {
        ApprovalPayloadState.Protected => "protected",
        ApprovalPayloadState.LegacyPlaintext => "legacy-plaintext",
        ApprovalPayloadState.ProtectedUnavailable => "protected-unavailable",
        _ => "absent"
    };
}
