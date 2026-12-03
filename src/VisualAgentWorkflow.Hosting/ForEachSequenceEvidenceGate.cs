using System.Globalization;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Hosting;

/// <summary>
/// Shape gate for run evidence that a Sequence inside an iterator pass would produce (decision 0070, slice (b)
/// unblocker 8): <c>sequence.*</c> events scoped to an iterator pass (<c>{iteratorNodeId}/{pass}</c>, nested or inside a pinned child). No production
/// run records them yet. A reader reads them only when its host opted in; every other reader fails closed with
/// <see cref="ReasonCode"/> instead of misreading them.
/// </summary>
public static class ForEachSequenceEvidenceGate
{
    /// <summary>Stable name for the refusal; it leads the assessment reason.</summary>
    public const string ReasonCode = "foreach.sequence.pass-scoped-evidence";

    /// <summary>The refusal text a reader without the opt-in reports.</summary>
    public const string RefusalReason = ReasonCode +
        ": run evidence holds Sequence events scoped to an iterator pass; this reader has not opted in " +
        "(AllowForEachSequencePassEvidence), so it does not interpret that shape.";

    /// <summary>
    /// True when any <c>sequence.*</c> event was recorded inside an iterator pass of the definition that owns its Sequence.
    /// A scope is read segment by segment: a call node ID descends into that call's pinned child, and a <c>name/number</c>
    /// frame pair is a pass when the name is a For Each or Loop of the definition at that level and the number is a canonical
    /// positive integer. Only passes at the Sequence's own level count, so nested passes (<c>outer/1/inner/2</c>) and passes
    /// inside a child (<c>each/1/call/inner/2</c>) match, while a child's root Sequence invoked from a pass (<c>each/1/call</c>)
    /// and the root scope (null) are existing shapes and do not.
    /// </summary>
    public static bool ContainsPassScopedSequenceEvidence(RunSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Events.Any(evt => evt.Kind.StartsWith("sequence.", StringComparison.Ordinal) &&
            IsInsideIteratorPass(evt.ScopeId, snapshot.Header.Definition));
    }

    private static bool IsInsideIteratorPass(string? scopeId, WorkflowDefinition root)
    {
        if (string.IsNullOrEmpty(scopeId)) return false;
        var segments = scopeId.Split('/');
        WorkflowDefinition? level = root;
        var inPass = false;
        for (var index = 0; index < segments.Length;)
        {
            var node = level?.Nodes?.GetValueOrDefault(segments[index]);
            if (node is not null && IsCall(node) || index + 1 == segments.Length || !IsFrameNumber(segments[index + 1]))
            {
                // A call segment (WorkflowWaitScope grammar): the Sequence lives in that child, so passes of the caller enclose
                // the call, not the Sequence. A child this definition cannot resolve leaves the level unknown.
                level = node is not null && IsCall(node) ? ChildDefinition(node) : null;
                inPass = false;
                index++;
            }
            else
            {
                // An unknown level fails closed: any canonical frame pair there may be a pass.
                inPass |= IsCanonicalPass(segments[index + 1]) &&
                    (level is null || node?.Type is NodeTypes.ForEach or NodeTypes.Loop);
                index += 2;
            }
        }
        return inPass;
    }

    private static bool IsCall(NodeDefinition node) => node.WorkflowCall is not null || node.WorkflowInterfaceCall is not null;

    private static WorkflowDefinition? ChildDefinition(NodeDefinition call)
    {
        if (call.WorkflowCall is { } pinned) return pinned.Definition;
        try
        {
            return WorkflowInterfaceResolver.ResolveOperation(call.WorkflowInterfaceCall!.Implementation,
                call.WorkflowInterfaceCall.OperationId).Workflow.Definition;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static bool IsFrameNumber(string segment) => segment.Length > 0 && segment.All(char.IsAsciiDigit);

    private static bool IsCanonicalPass(string segment) => segment[0] != '0' &&
        int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var pass) && pass > 0;
}
