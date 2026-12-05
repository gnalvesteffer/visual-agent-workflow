using System.Text.Json.Serialization;

namespace VisualAgentWorkflow.Core;

/// <summary>
/// Header-level provenance for a run started through a named interface operation (Decision 0080). It is stored once with
/// the run header, never as an event, and never enters any hash. <see cref="RequestId"/> and <see cref="Actor"/> are
/// host-asserted, unauthenticated labels: they are not credentials, are never used for authorization, and
/// <see cref="RequestId"/> is an opaque correlation label only (no idempotency or dedupe). The input is deliberately not
/// hashed or summarized here.
/// </summary>
public sealed record WorkflowStartContext(string Schema, string InterfaceId, Guid InterfaceRevision,
    Guid ImplementationRevision, string OperationId)
{
    public const string CurrentSchema = "1.0";
    public const int MaximumLabelLength = 128;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RequestId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Actor { get; init; }

    /// <summary>True when <paramref name="label"/> is 1–<see cref="MaximumLabelLength"/> characters without control characters.</summary>
    public static bool IsValidLabel(string label) =>
        label.Length is >= 1 and <= MaximumLabelLength && !label.Any(char.IsControl);

    /// <summary>Returns a description of the first violated bound, or null when the context is acceptable.</summary>
    public string? Check()
    {
        if (Schema != CurrentSchema) return $"The start context schema must be {CurrentSchema}.";
        if (InterfaceId is null || !IsValidLabel(InterfaceId)) return "The start context interface id is missing or out of bounds.";
        if (OperationId is null || !IsValidLabel(OperationId)) return "The start context operation id is missing or out of bounds.";
        if (InterfaceRevision == Guid.Empty || ImplementationRevision == Guid.Empty) return "The start context revisions must not be empty.";
        if (RequestId is not null && !IsValidLabel(RequestId))
            return $"The request id must be 1–{MaximumLabelLength} characters without control characters.";
        if (Actor is not null && !IsValidLabel(Actor))
            return $"The actor must be 1–{MaximumLabelLength} characters without control characters.";
        return null;
    }
}
