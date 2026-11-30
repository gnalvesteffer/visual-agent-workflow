using System.Globalization;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Hosting;

/// <summary>
/// Shape gate for run evidence that a Sequence inside an iterator pass would produce (decision 0070, slice (b)
/// unblocker 8): <c>sequence.*</c> events scoped to an iterator pass (<c>{iteratorNodeId}/{pass}</c>). No production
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
    /// True when any <c>sequence.*</c> event carries exactly an iterator pass scope of this run's definition.
    /// A child-run scope such as <c>each/1/call</c> and the root scope (null) are existing shapes and do not match.
    /// </summary>
    public static bool ContainsPassScopedSequenceEvidence(RunSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var iterators = snapshot.Header.Definition.Nodes
            .Where(pair => pair.Value.Type is NodeTypes.ForEach or NodeTypes.Loop)
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        return snapshot.Events.Any(evt => evt.Kind.StartsWith("sequence.", StringComparison.Ordinal) &&
            IsIteratorPassScope(evt.ScopeId, iterators));
    }

    private static bool IsIteratorPassScope(string? scopeId, HashSet<string> iterators)
    {
        if (scopeId is null) return false;
        var split = scopeId.LastIndexOf('/');
        return split > 0 && iterators.Contains(scopeId[..split]) &&
            int.TryParse(scopeId[(split + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var pass) && pass > 0;
    }
}
