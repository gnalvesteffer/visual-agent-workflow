using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisualAgentWorkflow.Core;

public sealed record ApprovalConfiguration(string Prompt);

/// <summary>One immutable workflow-call edge in a nested approval's route from the root graph.</summary>
public sealed record WorkflowApprovalScope(string CallNodeId, Guid RevisionId, string ContentHash);

/// <summary>
/// Classification of the exact-input copy a recorded approval request carries (Decision 0075, experimental).
/// <see cref="ProtectedUnavailable"/> is a reader fact (this process no longer holds the input), never a stored shape.
/// </summary>
public enum ApprovalPayloadState { Protected, LegacyPlaintext, Absent, ProtectedUnavailable }

/// <summary>
/// The serialized <c>payload</c> member of a protected <c>approval.requested</c> request. It carries a commitment, not the input.
/// The commitment is binding (it ties the decision to the action through the v2 hash); it is not audit evidence of content.
/// </summary>
public sealed record ApprovalPayloadDescriptor(string State, string Commitment, int InputCharacters, int HashVersion)
{
    public const string ProtectedState = "protected";
    public const int ProtectedHashVersion = 2;
    public const int MaximumInputCharacters = 16_384;

    /// <summary>True when this build can classify the shape as protected and the fields are structurally sound.</summary>
    [JsonIgnore] public bool IsWellFormedProtected => State == ProtectedState && HashVersion == ProtectedHashVersion &&
        Commitment is { Length: 64 } && Commitment.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
        InputCharacters is >= 0 and <= MaximumInputCharacters;
}

/// <summary>
/// Per-request custody for a protected approval: a random salt and the commitment <c>HMAC-SHA256(salt, UTF-8(input))</c>.
/// The salt is never serialized and never an input to any hash; its one use is the reader's in-memory check before it
/// returns the input. <see cref="Clear"/> zeroes it.
/// </summary>
public sealed class ApprovalPayloadProtection
{
    private readonly byte[] salt;
    private ApprovalPayloadProtection(byte[] salt, ApprovalPayloadDescriptor descriptor) { this.salt = salt; Descriptor = descriptor; }
    public ApprovalPayloadDescriptor Descriptor { get; }

    public static ApprovalPayloadProtection Create(string input) => CreateWithSalt(input, RandomNumberGenerator.GetBytes(32));
    internal static ApprovalPayloadProtection CreateWithSalt(string input, byte[] salt)
    {
        ArgumentNullException.ThrowIfNull(input);
        var owned = (byte[])salt.Clone();
        return new(owned, new(ApprovalPayloadDescriptor.ProtectedState, Commit(owned, input), input.Length, ApprovalPayloadDescriptor.ProtectedHashVersion));
    }

    /// <summary>Constant-time check that <paramref name="input"/> is the value this protection committed to.</summary>
    public bool Verify(string input) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Commit(salt, input)), Encoding.ASCII.GetBytes(Descriptor.Commitment));
    public void Clear() => CryptographicOperations.ZeroMemory(salt);
    public override string ToString() => "ApprovalPayloadProtection { salt = <withheld> }";
    private static string Commit(byte[] key, string input) => Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(input)));
}

/// <summary>Exact next MCP invocation captured by the trusted executor; approval is not a tool grant.</summary>
public sealed record WorkflowApprovalAction(Guid RunId, Guid RevisionId, string WorkflowHash,
    string ApprovalNodeId, Guid ApprovalInvocationId, string TargetNodeId, Guid TargetInvocationId,
    ToolBindingRequest Tool,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Input,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string InputHash)
{
    /// <summary>In-memory only: the runner-generated protection for this request. Never serialized and never a hash input.</summary>
    [JsonIgnore] public ApprovalPayloadProtection? Protection { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? ExecutingRevisionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ExecutingWorkflowHash { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ImmutableArray<WorkflowApprovalScope>? WorkflowPath { get; init; }
    [JsonIgnore] public string? ScopeId => WorkflowPath is { Length: > 0 } path
        ? string.Join("/", path.Select(scope => scope.CallNodeId)) : null;

    public static string HashInput(string input) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    /// <summary>Legacy (version 1) action hash over the Web serialization, including the plaintext input. Unchanged.</summary>
    public string ComputeHash() => HashInput(JsonSerializer.Serialize(this, JsonSerializerOptions.Web));

    /// <summary>The hash the gate and runner agree on: version 2 when a protection is attached, otherwise the legacy hash.</summary>
    public string ComputeBoundHash() => Protection is { } protection ? ComputeProtectedHash(protection.Descriptor) : ComputeHash();

    /// <summary>The serialized view that is persisted for a protected request: no input and no input hash, and no salt.</summary>
    public WorkflowApprovalAction ForEvidence() => this with { Input = null!, InputHash = null!, Protection = null };

    /// <summary>
    /// Version 2 hash: domain-separated SHA-256 over the binding fields (every action member except the input and its
    /// hash), the commitment, the input length and <c>hashVersion</c>. The salt is not an input, so a deserialized copy verifies it.
    /// </summary>
    public string ComputeProtectedHash(ApprovalPayloadDescriptor payload) => HashInput(JsonSerializer.Serialize(new
    {
        domain = "vaw.approval-action.v2", action = ForEvidence(), commitment = payload.Commitment,
        inputCharacters = payload.InputCharacters, hashVersion = payload.HashVersion
    }, JsonSerializerOptions.Web));
}

public sealed record WorkflowApprovalRequest(Guid RequestId, WorkflowApprovalAction Action, string ActionHash, string Prompt, DateTimeOffset RequestedAt)
{
    /// <summary>Present only on a protected request (Decision 0075, experimental, default off). Omitted from legacy bytes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ApprovalPayloadDescriptor? Payload { get; init; }
}
public sealed record WorkflowApprovalDecision(Guid RequestId, string ActionHash, bool Approved, string Actor);
public sealed record WorkflowApprovalPermit(Guid RequestId, string ActionHash, Guid TargetInvocationId);

/// <summary>Optional trusted execution gate. Cancellation must unblock the wait; no implicit approval.</summary>
public interface IWorkflowApprovalGate
{
    ValueTask<WorkflowApprovalPermit> WaitForApprovalAsync(WorkflowApprovalAction action, string prompt, CancellationToken cancellationToken);
}

/// <summary>
/// Optional host policy a gate can implement so the runner generates a per-request protection (Decision 0075,
/// experimental, default off). A gate that does not implement it receives the legacy plaintext action.
/// </summary>
public interface IWorkflowApprovalPayloadPolicy
{
    bool ProtectApprovalPayloads { get; }
}

/// <summary>Result of reading a protected approval payload. <see cref="Input"/> is set only for a live, verified <see cref="ApprovalPayloadState.Protected"/> request.</summary>
public sealed record ApprovalPayloadReadResult(ApprovalPayloadState State, Guid RequestId, string? ActionHash, string? Commitment, string? Input);

/// <summary>
/// Optional read capability, separate from <see cref="IWorkflowApprovalClient"/> and from observation. It returns the exact
/// input only to the process that holds it for the one pending request, and <see langword="null"/> for an unknown run or request.
/// A host must authorize callers; the development Studio relies on loopback containment, which is not production authentication.
/// </summary>
public interface IWorkflowApprovalPayloadReader
{
    Task<ApprovalPayloadReadResult?> ReadApprovalPayloadAsync(Guid runId, Guid requestId, CancellationToken cancellationToken = default);
}

/// <summary>Optional control capability. Hosts authorize callers and attribute decisions server-side.</summary>
public interface IWorkflowApprovalClient
{
    Task DecideApprovalAsync(Guid runId, Guid requestId, string actionHash, bool approve);
}

public sealed class WorkflowApprovalConflictException() : InvalidOperationException("The approval is stale, already decided differently, or no longer owned by this runtime.");
public sealed class WorkflowApprovalRejectedException() : InvalidOperationException("The recorded action was rejected.");

public static class WorkflowApprovalEvidence
{
    public static WorkflowApprovalRequest? Pending(RunSnapshot snapshot)
    {
        if (snapshot.IsTerminal) return null;
        var last = snapshot.Events.LastOrDefault(e => IsTransition(e.Kind));
        if (last?.Kind != ExecutionEventKinds.ApprovalRequested) return null;
        var request = ReadRequest(last);
        var state = Classify(request);
        if (state is not (ApprovalPayloadState.Protected or ApprovalPayloadState.LegacyPlaintext) ||
            request?.Action is not { Tool: not null } action || request.RequestId == Guid.Empty ||
            action.ApprovalNodeId != last.NodeId || action.ApprovalInvocationId != last.InvocationId ||
            action.ScopeId != last.ScopeId ||
            request.ActionHash != (state == ApprovalPayloadState.Protected ? action.ComputeProtectedHash(request.Payload!) : action.ComputeHash()) ||
            !MatchesDefinition(snapshot.Header.Definition, snapshot.Header.RunId, snapshot.Header.RevisionId,
                snapshot.Header.ContentHash, action, request.Prompt, request.Payload)) return null;
        return request;
    }

    /// <summary>
    /// Classifies the exact-input copy of a recorded request: a well-formed protected payload with no input fields is
    /// <see cref="ApprovalPayloadState.Protected"/>; no payload and an input is <see cref="ApprovalPayloadState.LegacyPlaintext"/>;
    /// anything else (stripped, truncated, projected, unknown state or version, or a payload next to an input) is
    /// <see cref="ApprovalPayloadState.Absent"/> and non-actionable. Never presents an unrecognized shape as protected.
    /// </summary>
    public static ApprovalPayloadState Classify(WorkflowApprovalRequest? request)
    {
        if (request?.Action is not { } action) return ApprovalPayloadState.Absent;
        if (request.Payload is { } payload)
            return payload.IsWellFormedProtected && action.Input is null && action.InputHash is null
                ? ApprovalPayloadState.Protected : ApprovalPayloadState.Absent;
        return action.Input is not null ? ApprovalPayloadState.LegacyPlaintext : ApprovalPayloadState.Absent;
    }

    /// <summary>As <see cref="Classify(WorkflowApprovalRequest?)"/>, reporting a protected request this process no longer holds as <see cref="ApprovalPayloadState.ProtectedUnavailable"/>.</summary>
    public static ApprovalPayloadState Classify(WorkflowApprovalRequest? request, bool payloadAvailable) =>
        Classify(request) is var state && state == ApprovalPayloadState.Protected && !payloadAvailable ? ApprovalPayloadState.ProtectedUnavailable : state;

    /// <summary>Checks root identity, every pinned call edge, and the exact approval-to-tool edge.</summary>
    public static bool MatchesDefinition(WorkflowDefinition rootDefinition, Guid runId, Guid rootRevisionId,
        string rootContentHash, WorkflowApprovalAction action, string prompt, ApprovalPayloadDescriptor? payload = null)
    {
        if (action.RunId != runId || action.RevisionId != rootRevisionId || action.WorkflowHash != rootContentHash ||
            action.ApprovalInvocationId == Guid.Empty || action.TargetInvocationId == Guid.Empty) return false;
        // Legacy: the plaintext input and its unsalted hash are part of the recorded action. Protected: they must be absent
        // and the descriptor must be well formed; the commitment is bound through the v2 action hash instead.
        if (payload is null
            ? action.Input is null || action.Input.Length > ApprovalPayloadDescriptor.MaximumInputCharacters ||
              action.InputHash != WorkflowApprovalAction.HashInput(action.Input)
            : !payload.IsWellFormedProtected || action.Input is not null || action.InputHash is not null) return false;

        var path = action.WorkflowPath ?? ImmutableArray<WorkflowApprovalScope>.Empty;
        if (path.IsDefault || path.Length >= WorkflowCallLimits.MaximumDepth) return false;
        var definition = rootDefinition;
        var expectedRevisionId = rootRevisionId;
        var expectedContentHash = rootContentHash;
        foreach (var scope in path)
        {
            if (scope is null || string.IsNullOrWhiteSpace(scope.CallNodeId) || scope.CallNodeId.Contains('/') ||
                !definition.Nodes.TryGetValue(scope.CallNodeId, out var callNode) || callNode.Type != NodeTypes.WorkflowCall ||
                callNode.WorkflowCall is not { } call || call.RevisionId != scope.RevisionId ||
                call.ContentHash != scope.ContentHash || call.Definition is not { } childDefinition) return false;
            try
            {
                if (!WorkflowJson.MatchesHash(childDefinition, scope.ContentHash)) return false;
            }
            catch (ArgumentException) { return false; }
            definition = childDefinition;
            expectedRevisionId = call.RevisionId;
            expectedContentHash = call.ContentHash;
        }

        if ((action.ExecutingRevisionId ?? action.RevisionId) != expectedRevisionId ||
            (action.ExecutingWorkflowHash ?? action.WorkflowHash) != expectedContentHash ||
            !definition.Nodes.TryGetValue(action.ApprovalNodeId, out var approvalNode) ||
            approvalNode.Type != NodeTypes.Approval || approvalNode.Approval?.Prompt != prompt ||
            !definition.Nodes.TryGetValue(action.TargetNodeId, out var target) || target.Type != NodeTypes.McpTool ||
            target.Tool != action.Tool ||
            !definition.Connections.Values.Any(edge => edge.Source.NodeId == action.ApprovalNodeId && edge.Target.NodeId == action.TargetNodeId)) return false;

        return true;
    }

    /// <summary>Checks the in-memory action of a protected request: a well-formed descriptor that commits to exactly this input.</summary>
    public static bool MatchesProtection(WorkflowApprovalAction action) =>
        action.Protection is { } protection && action.Input is { } input && protection.Descriptor.IsWellFormedProtected &&
        protection.Descriptor.InputCharacters == input.Length && protection.Verify(input);

    public static bool IsTransition(string kind) => kind is ExecutionEventKinds.ApprovalRequested or ExecutionEventKinds.ApprovalApproved
        or ExecutionEventKinds.ApprovalRejected or ExecutionEventKinds.ApprovalCancelled;

    public static WorkflowApprovalRequest? ReadRequest(ExecutionEvent evt) => Read<WorkflowApprovalRequest>(evt.Data);
    public static WorkflowApprovalDecision? ReadDecision(ExecutionEvent evt) => Read<WorkflowApprovalDecision>(evt.Data);
    private static T? Read<T>(string? data) where T : class
    {
        if (data is null) return null;
        try { return JsonSerializer.Deserialize<T>(data, JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }
}
