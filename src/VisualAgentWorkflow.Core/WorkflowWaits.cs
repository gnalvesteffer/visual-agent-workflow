using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace VisualAgentWorkflow.Core;

/// <summary>
/// Author-chosen configuration of a <see cref="NodeTypes.Wait"/> node (Decision 0081). Duration only: there is no
/// absolute deadline, and the value is a bounded count of milliseconds measured on a monotonic clock by the host.
/// </summary>
public sealed record WaitConfiguration(
    [property: JsonPropertyName("durationMilliseconds")] long DurationMilliseconds)
{
    /// <summary>
    /// Opt-in execution mode (Decision 0081, 2026-12-05). Omitted from the serialized form when null, which is a serial Wait, so every
    /// existing definition and hash is unchanged. <see cref="WorkflowWaitModes.Latent"/> is the only well-formed value; it runs only on a
    /// host that implements <see cref="IWorkflowLatentWaitGate"/> and only on a linear top-level Sequence output path. Declared last so no
    /// earlier member moves.
    /// </summary>
    [JsonPropertyName("mode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; init; }
}

/// <summary>The author-chosen Wait execution modes. Absent means serial.</summary>
public static class WorkflowWaitModes
{
    /// <summary>Sibling Sequence outputs may run during the wait. The resume waits for sibling work to halt; this is not Delay parity.</summary>
    public const string Latent = "latent";
}

/// <summary>Fixed, workflow-independent bounds for the Wait node. The host may only tighten them.</summary>
public static class WorkflowWaitLimits
{
    public const long MinimumDurationMilliseconds = 1;

    /// <summary>Absolute ceiling for one wait: 24 hours. Validation rejects, and never clamps, a larger value.</summary>
    public const long MaximumDurationMilliseconds = 24L * 60 * 60 * 1000;

    /// <summary>Absolute ceiling for the cumulative waits of one run: 24 hours.</summary>
    public const long MaximumCumulativeMilliseconds = 24L * 60 * 60 * 1000;

    /// <summary>Hard ceiling for runs allowed to hold waits at once. The runtime admits 32 owned runs in all.</summary>
    public const int MaximumWaitingRunsCeiling = 16;

    /// <summary>Hard ceiling for latent waits parked at once in one run (the host gate may only tighten it).</summary>
    public const int MaximumConcurrentLatentWaits = 8;
}

/// <summary>
/// Host-owned Wait policy: the per-wait maximum, the cumulative per-run wait budget, and the number of concurrently
/// admitted Wait-capable runs. Workflows, run input, and tool output cannot raise any of these values.
/// </summary>
public sealed record WorkflowWaitOptions
{
    public static WorkflowWaitOptions Default { get; } = new();

    /// <summary>Defaults are deliberately small: one hour per wait, two hours per run, four waiting runs.</summary>
    public WorkflowWaitOptions()
        : this(TimeSpan.FromHours(1), TimeSpan.FromHours(2), 4) { }

    public WorkflowWaitOptions(TimeSpan maximumWait, TimeSpan cumulativeBudget, int maximumWaitingRuns)
    {
        if (maximumWait <= TimeSpan.Zero || maximumWait.TotalMilliseconds > WorkflowWaitLimits.MaximumDurationMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(maximumWait), "The per-wait maximum must be positive and at most 24 hours.");
        if (cumulativeBudget < maximumWait || cumulativeBudget.TotalMilliseconds > WorkflowWaitLimits.MaximumCumulativeMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(cumulativeBudget), "The cumulative budget must be at least the per-wait maximum and at most 24 hours.");
        if (maximumWaitingRuns is < 1 or > WorkflowWaitLimits.MaximumWaitingRunsCeiling)
            throw new ArgumentOutOfRangeException(nameof(maximumWaitingRuns), $"The waiting-run cap must be between 1 and {WorkflowWaitLimits.MaximumWaitingRunsCeiling}.");
        MaximumWait = maximumWait;
        CumulativeBudget = cumulativeBudget;
        MaximumWaitingRuns = maximumWaitingRuns;
    }

    /// <summary>Largest duration one Wait node may request.</summary>
    public TimeSpan MaximumWait { get; }

    /// <summary>Largest sum of Wait durations one run may request.</summary>
    public TimeSpan CumulativeBudget { get; }

    /// <summary>Largest number of concurrently admitted runs whose definition contains a Wait node.</summary>
    public int MaximumWaitingRuns { get; }

    /// <summary>
    /// Host admission check. An author duration above a bound is rejected here and is never clamped. A Wait is charged
    /// its duration times a provable upper bound of its executions: 1 at top level, otherwise the product of the
    /// enclosing Loop maximum iterations (at most 16 each) and For Each item ceilings (64), capped by the per-run
    /// body-pass ceiling. A Wait whose bound cannot be proven is rejected with <c>wait.budget</c>.
    /// </summary>
    public ImmutableArray<ValidationIssue> Check(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var issues = ImmutableArray.CreateBuilder<ValidationIssue>();
        long total = 0;
        var closure = WorkflowWaitClosure.Analyze(definition);
        // An uninspectable child may hide further waits, so it is reported whenever the workflow has any wait, top-level or in a
        // verified child. A workflow with no wait anywhere is admitted exactly as before.
        if (closure.Waits.Count > 0 || definition.Nodes?.Values.Any(node => node?.Type == NodeTypes.Wait) == true)
            foreach (var child in closure.Unverified)
                issues.Add(new("wait.unverifiable", child.Path, child.Reason));
        foreach (var wait in closure.Waits)
        {
            if (wait.DurationMilliseconds is not { } milliseconds) continue;
            if (milliseconds > MaximumWait.TotalMilliseconds)
                issues.Add(new("wait.bound", $"{wait.Path}.wait.durationMilliseconds",
                    $"A wait of {milliseconds} ms exceeds the host per-wait maximum of {(long)MaximumWait.TotalMilliseconds} ms."));
            if (wait.Executions is not { } executions)
            {
                issues.Add(new("wait.budget", wait.Path,
                    "The number of times this wait can run cannot be proven from its enclosing loops, so it is rejected."));
                continue;
            }
            total = SaturatingAdd(total, SaturatingMultiply(Math.Max(milliseconds, 0), Math.Max(executions, 0)));
        }
        if (total > CumulativeBudget.TotalMilliseconds)
            issues.Add(new("wait.budget", "nodes",
                $"The workflow's waits total {total} ms, above the host per-run budget of {(long)CumulativeBudget.TotalMilliseconds} ms."));
        // Latent waits can all be parked at once, so their count is bounded by the host ceiling (Decision 0081, 2026-12-05). The cumulative
        // budget above stays the conservative serial sum of every wait.
        var latentWaits = closure.Waits.Count(wait => string.Equals(wait.Mode, WorkflowWaitModes.Latent, StringComparison.Ordinal));
        if (latentWaits > WorkflowWaitLimits.MaximumConcurrentLatentWaits)
            issues.Add(new("wait.latent.concurrent", "nodes",
                $"The workflow has {latentWaits} latent waits, above the host limit of {WorkflowWaitLimits.MaximumConcurrentLatentWaits} that may be parked at once."));
        return issues.ToImmutable();
    }

    private static long SaturatingMultiply(long left, long right) =>
        left != 0 && right > long.MaxValue / left ? long.MaxValue : left * right;

    private static long SaturatingAdd(long left, long right) => right > long.MaxValue - left ? long.MaxValue : left + right;

    /// <summary>
    /// True when the definition, or any pinned child definition it calls (workflow calls and interface implementations,
    /// recursively), would hold a wait slot at the host's waiting-run cap. A child Wait is legal since Decision 0081
    /// (2026-11-30), so this must recurse: a top-level scan would let a workflow whose only Wait is in a child bypass the cap.
    /// </summary>
    public static bool ContainsWait(WorkflowDefinition definition) =>
        WorkflowWaitClosure.Analyze(definition) is { } closure && (closure.Waits.Count > 0 || closure.Unverified.Count > 0);
}

/// <summary>One Wait node found by <see cref="WorkflowWaitClosure"/>.</summary>
/// <param name="Path">Validation-style path from the root definition, for example <c>nodes.call.workflowCall.definition.nodes.pause</c>.</param>
/// <param name="DurationMilliseconds">The configured duration.</param>
/// <param name="Executions">Provable upper bound of executions in one run (call bound times the child's own bound), or null when unprovable.</param>
/// <param name="Mode">The Wait's configured mode member, or null for a serial Wait.</param>
public sealed record WorkflowWaitOccurrence(string Path, string NodeId, long? DurationMilliseconds, long? Executions, int Depth, string? Mode = null);

/// <summary>A call node whose child definition could not be inspected, so it must be treated as possibly containing a Wait.</summary>
public sealed record WorkflowWaitUnverifiedChild(string Path, string Reason);

/// <summary>Result of <see cref="WorkflowWaitClosure.Analyze"/>.</summary>
public sealed record WorkflowWaitClosureResult(IReadOnlyList<WorkflowWaitOccurrence> Waits, IReadOnlyList<WorkflowWaitUnverifiedChild> Unverified);

/// <summary>
/// Recursive view of the Wait nodes of a definition and of its pinned child definitions (core.workflow-call and
/// core.workflow-interface-call). Child definitions are pinned inside the calling node, so no external lookup is needed.
/// Nesting is bounded by <see cref="WorkflowCallLimits.MaximumDepth"/>. The walk fails closed: a child that cannot be
/// inspected (a cycle by workflow id, an unresolvable interface call, a missing child id or definition, or nesting past
/// the limit) is reported in <see cref="WorkflowWaitClosureResult.Unverified"/> and counts as possibly containing a Wait.
/// A definition without call nodes does no child walk.
/// </summary>
public static class WorkflowWaitClosure
{
    private static long callWalks;
    // Thread-local so a test that calls the (synchronous) analysis sees exactly its own calls while other test classes run in parallel.
    [ThreadStatic] private static long analyses;
    [ThreadStatic] private static long boundsComputations;

    /// <summary>Number of <see cref="Analyze"/> calls made on the current thread. A test seam for synchronous callers.</summary>
    internal static long Analyses => analyses;

    /// <summary>Number of Wait bound computations (<c>WorkflowWaitPlacement.ExecutionBounds</c> for Wait nodes) on the current thread. A test seam proving a no-Wait definition skips it.</summary>
    internal static long BoundsComputations => boundsComputations;

    /// <summary>Number of times a call-node bound computation ran. A test seam proving a no-call definition skips the child walk.</summary>
    internal static long CallWalks => Interlocked.Read(ref callWalks);

    public static IReadOnlyList<WorkflowWaitOccurrence> Enumerate(WorkflowDefinition definition) => Analyze(definition).Waits;

    public static WorkflowWaitClosureResult Analyze(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        analyses++;
        var found = new List<WorkflowWaitOccurrence>();
        var unverified = new List<WorkflowWaitUnverifiedChild>();
        Walk(definition, "", 1, 1, [definition.WorkflowId], found, unverified);
        return new(found, unverified);
    }

    private static bool IsCall(NodeDefinition? node) => node is { } && (node.WorkflowCall is not null || node.WorkflowInterfaceCall is not null);

    /// <summary>Resolves the pinned child of a call node. A failure carries the reason the child cannot be inspected.</summary>
    private static bool TryResolveChild(NodeDefinition node, out string callSegment, out WorkflowDefinition? child, out string? childWorkflowId,
        out Guid childRevisionId, out string? childContentHash, out string? failure)
    {
        callSegment = "workflowCall";
        child = null;
        childWorkflowId = null;
        childRevisionId = Guid.Empty;
        childContentHash = null;
        failure = null;
        if (node.WorkflowInterfaceCall is { } interfaceCall)
        {
            callSegment = "workflowInterfaceCall";
            try
            {
                var resolved = WorkflowInterfaceResolver.ResolveOperation(interfaceCall.Implementation, interfaceCall.OperationId);
                child = resolved.Workflow.Definition;
                childWorkflowId = resolved.Workflow.WorkflowId;
                childRevisionId = resolved.Workflow.RevisionId;
                childContentHash = resolved.Workflow.ContentHash;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failure = "The interface call cannot be resolved, so its implementation may contain a wait.";
                return false;
            }
        }
        else if (node.WorkflowCall is { } call)
        {
            child = call.Definition;
            childWorkflowId = call.WorkflowId;
            childRevisionId = call.RevisionId;
            childContentHash = call.ContentHash;
        }
        if (child?.Nodes is null || childWorkflowId is null)
        {
            failure = "The call has no pinned child workflow id or definition, so it may contain a wait.";
            return false;
        }
        return true;
    }

    private static void Walk(WorkflowDefinition definition, string path, int depth, long? multiplier,
        HashSet<string> ancestry, List<WorkflowWaitOccurrence> found, List<WorkflowWaitUnverifiedChild> unverified)
    {
        if (definition.Nodes is null) return;
        // No Wait node means no bound to compute: skip the execution-edge walk entirely (it can also be the costly part).
        if (definition.Nodes.Values.Any(node => node?.Type == NodeTypes.Wait))
        {
            boundsComputations++;
            var bounds = WorkflowWaitPlacement.ExecutionBounds(definition, node => node.Type == NodeTypes.Wait);
            foreach (var (id, node) in definition.Nodes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                if (node?.Type == NodeTypes.Wait)
                    found.Add(new($"{path}nodes.{id}", id, node.Wait?.DurationMilliseconds,
                        Multiply(multiplier, bounds.GetValueOrDefault(id)), depth, node.Wait?.Mode));
        }
        // Cheap early exit: no call nodes means nothing to recurse into.
        if (!definition.Nodes.Values.Any(IsCall)) return;
        Interlocked.Increment(ref callWalks);
        var callBounds = WorkflowWaitPlacement.ExecutionBounds(definition, node => node.WorkflowCall is not null || node.WorkflowInterfaceCall is not null);
        foreach (var (id, node) in definition.Nodes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!IsCall(node)) continue;
            var callPath = $"{path}nodes.{id}.workflowCall";
            if (!TryResolveChild(node!, out var segment, out var child, out var childWorkflowId, out _, out _, out var failure))
            {
                unverified.Add(new($"{path}nodes.{id}.{segment}", failure!));
                continue;
            }
            callPath = $"{path}nodes.{id}.{segment}";
            if (depth >= WorkflowCallLimits.MaximumDepth)
            {
                unverified.Add(new(callPath, $"Nested workflow calls deeper than {WorkflowCallLimits.MaximumDepth - 1} levels are not inspected and may contain a wait."));
                continue;
            }
            if (!ancestry.Add(childWorkflowId!))
            {
                unverified.Add(new(callPath, "The call repeats a workflow already on the call path, so it is not inspected and may contain a wait."));
                continue;
            }
            Walk(child!, callPath + ".definition.", depth + 1, Multiply(multiplier, callBounds.GetValueOrDefault(id)), ancestry, found, unverified);
            ancestry.Remove(childWorkflowId!);
        }
    }

    /// <summary>
    /// True when the call node's pinned child, at any depth, contains a Wait node. A child that cannot be inspected is not
    /// counted here: the validator already rejects a cycle, excess depth, and an unresolvable interface call as errors.
    /// </summary>
    internal static bool CallContainsWait(NodeDefinition callNode, string callerWorkflowId)
    {
        if (!IsCall(callNode) || !TryResolveChild(callNode, out _, out var child, out var childWorkflowId, out _, out _, out _) ||
            string.Equals(childWorkflowId, callerWorkflowId, StringComparison.Ordinal)) return false;
        var found = new List<WorkflowWaitOccurrence>();
        Walk(child!, "", 2, 1, [callerWorkflowId, childWorkflowId!], found, []);
        return found.Count > 0;
    }

    /// <summary>
    /// Host-side resolution of the call path a Wait request names. Every step must be a call node of the definition reached so
    /// far, pinned to exactly the named revision and content hash (and the embedded definition must match that hash), and the
    /// path must stay within <see cref="WorkflowCallLimits.MaximumDepth"/>. The empty path is the root definition. A failure means
    /// the request does not name a definition the run actually pinned.
    /// </summary>
    public static bool TryResolveCallPath(WorkflowDefinition root, ImmutableArray<WorkflowApprovalScope> path, out WorkflowDefinition owner)
    {
        ArgumentNullException.ThrowIfNull(root);
        owner = root;
        if (path.IsDefaultOrEmpty) return true;
        if (path.Length >= WorkflowCallLimits.MaximumDepth) return false;
        var current = root;
        foreach (var scope in path)
        {
            if (scope is null || string.IsNullOrWhiteSpace(scope.CallNodeId) || scope.CallNodeId.Contains('/') ||
                current.Nodes?.TryGetValue(scope.CallNodeId, out var callNode) != true || callNode is null || !IsCall(callNode) ||
                !TryResolveChild(callNode, out _, out var child, out _, out var revisionId, out var contentHash, out _) ||
                revisionId != scope.RevisionId || !string.Equals(contentHash, scope.ContentHash, StringComparison.Ordinal)) return false;
            try
            {
                if (!WorkflowJson.MatchesHash(child!, scope.ContentHash)) return false;
            }
            catch (ArgumentException) { return false; }
            current = child!;
        }
        owner = current;
        return true;
    }

    private static long? Multiply(long? left, long? right) =>
        left is null || right is null ? null
        : left.Value != 0 && right.Value > long.MaxValue / 2 / left.Value ? long.MaxValue / 2 : Math.Min(left.Value * right.Value, long.MaxValue / 2);
}

/// <summary>
/// Evidence-scope grammar shared by the host and the viewer. A scope is slash-separated: a loop or For Each frame contributes a
/// <c>name/number</c> pair, and a call node contributes its node ID. A child's scope is the caller's scope of the call, then the child's own.
/// </summary>
public static class WorkflowWaitScope
{
    /// <summary>True when the scope is absent or made only of frame pairs, so it names no call: the event belongs to the root definition.</summary>
    public static bool IsRootScope(string? scopeId) => string.IsNullOrEmpty(scopeId) || Matches(scopeId.Split('/'), 0, [], 0);

    /// <summary>
    /// True when the scope is the call node IDs of <paramref name="callNodeIds"/>, contiguous in order, with only frame pairs
    /// (<c>name/number</c>) before, between and after them. Frame pair names are unconstrained because the runner composes them from loop IDs.
    /// </summary>
    public static bool NamesCalls(string? scopeId, IReadOnlyList<string> callNodeIds) =>
        scopeId is not null && Matches(scopeId.Split('/'), 0, callNodeIds, 0);

    private static bool Matches(string[] segments, int index, IReadOnlyList<string> calls, int next)
    {
        if (index == segments.Length) return next == calls.Count;
        if (next < calls.Count && segments[index] == calls[next] && Matches(segments, index + 1, calls, next + 1)) return true;
        return index + 1 < segments.Length && segments[index + 1].Length > 0 && segments[index + 1].All(char.IsAsciiDigit) &&
            Matches(segments, index + 2, calls, next);
    }
}

/// <summary>Placement analysis for Wait nodes. Legal on top-level execution paths, in sequential Loop or For Each bodies, and on linear Sequence output paths.</summary>
public static class WorkflowWaitPlacement
{
    /// <summary>
    /// Returns the Wait nodes that sit inside a Fork/Join branch, or inside a Sequence output that is not a linear sequential path
    /// (see <see cref="WaitsOnLinearSequenceOutputs"/>; such a Sequence runs its outputs one at a time). A Loop or For Each body is not a rejected region.
    /// A region is everything execution-reachable from its opening pins. Reaching a Loop or For Each through its
    /// feedback pin ends the region walk, and a Join continues the walk only when its Fork is itself inside a region.
    /// Sub-workflow bodies are rejected separately because they are validated as child definitions.
    /// </summary>
    public static ImmutableArray<string> NodesInsideRegions(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Nodes is null) return [];
        if (definition.ExecutionConnections is not { } edges)
        {
            // Fail closed: with no edge table the walk cannot prove a Wait is top-level, so any region-capable node
            // alongside a Wait places every Wait inside a region.
            // Loop, For Each, Loop body and Break are not rejected regions; without edges the static budget cannot prove
            // their bound and rejects the Wait (wait.budget) instead.
            var hasRegionNode = definition.Nodes.Values.Any(node => node?.Type is NodeTypes.Sequence or
                NodeTypes.ParallelFork or NodeTypes.ParallelBranch or NodeTypes.ParallelJoin);
            return hasRegionNode
                ? [.. definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.Wait).Select(entry => entry.Key).Order(StringComparer.Ordinal)]
                : [];
        }
        // Decision 0081 (2026-12-03): a Wait on a linear Sequence output path is legal, because that Sequence runs its outputs one at a time.
        var lifted = WaitsOnLinearSequenceOutputs(definition, edges);
        return [.. NodesReachableFromOpeners(definition, edges, IsRegionOpener, node => node?.Type == NodeTypes.Wait).Where(id => !lifted.Contains(id))];
    }

    /// <summary>
    /// Returns the call nodes (<see cref="NodeTypes.WorkflowCall"/> and <see cref="NodeTypes.WorkflowInterfaceCall"/>) whose pinned child,
    /// at any depth, contains a Wait and that sit inside a Sequence output or Fork/Join branch. A call holds its Wait's slot for as long as
    /// the call runs, so it follows the same region rule as a Wait (Decision 0081, 2026-11-30). A Loop or For Each body is not a region.
    /// </summary>
    public static ImmutableArray<string> WaitingCallsInsideRegions(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Nodes is null || !definition.Nodes.Values.Any(node => node is { } && (node.WorkflowCall is not null || node.WorkflowInterfaceCall is not null)))
            return [];
        bool Waits(NodeDefinition? node) => node is { } && WorkflowWaitClosure.CallContainsWait(node, definition.WorkflowId);
        if (definition.ExecutionConnections is not { } edges)
        {
            // Fail closed, as NodesInsideRegions does: without an edge table no call can be proven to be on a top-level path.
            var hasRegionNode = definition.Nodes.Values.Any(node => node?.Type is NodeTypes.Sequence or
                NodeTypes.ParallelFork or NodeTypes.ParallelBranch or NodeTypes.ParallelJoin);
            return hasRegionNode
                ? [.. definition.Nodes.Where(entry => Waits(entry.Value)).Select(entry => entry.Key).Order(StringComparer.Ordinal)]
                : [];
        }
        return NodesReachableFromOpeners(definition, edges, IsRegionOpener, Waits);
    }

    /// <summary>
    /// Returns the Approval nodes that sit inside a Sequence output of a Sequence with more than one output (<c>approval.placement</c>).
    /// Outputs of such a Sequence run concurrently, and an approval suspends its own output while the siblings keep executing.
    /// This is the same walk as <see cref="NodesInsideRegions"/>, opened only by those Sequence outputs and reporting Approval nodes.
    /// Approvals after a Fork/Join region or on the root path are not reported.
    /// </summary>
    public static ImmutableArray<string> NodesInsideConcurrentSequenceOutputs(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Nodes is null) return [];
        if (definition.ExecutionConnections is not { } edges)
        {
            // Fail closed, as NodesInsideRegions does: without an edge table no approval can be proven outside the region.
            return definition.Nodes.Values.Any(IsConcurrentSequence)
                ? [.. definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.Approval).Select(entry => entry.Key).Order(StringComparer.Ordinal)]
                : [];
        }
        return NodesReachableFromOpeners(definition, edges, IsConcurrentSequence, node => node?.Type == NodeTypes.Approval);
    }

    /// <summary>
    /// Returns the Sequence nodes whose outputs can reach a serial Wait: a Wait node without the latent mode, or a call whose pinned child
    /// contains a Wait at any depth, execution-reachable from any of the Sequence's output pins (through nested regions too). The runner
    /// dispatches such a Sequence's outputs one at a time, and the validator and Studio use the same predicate (Decision 0081, 2026-12-03).
    /// A Sequence that reaches only latent Waits is not named: its outputs start together and a Wait yields (see <see cref="SequencesWithLatentWaitingOutputs"/>).
    /// Without an edge table every Sequence is named when any serial Wait or waiting call exists (fail closed toward one-at-a-time).
    /// </summary>
    public static ImmutableArray<string> SequencesWithWaitingOutputs(WorkflowDefinition definition) =>
        SequencesReaching(definition, serialOnly: true);

    /// <summary>
    /// Returns the Sequence nodes whose outputs reach a latent Wait and no serial Wait or waiting call. Such a Sequence starts its outputs
    /// together, and a latent Wait yields while siblings run (Decision 0081, 2026-12-05). Disjoint from <see cref="SequencesWithWaitingOutputs"/>.
    /// </summary>
    public static ImmutableArray<string> SequencesWithLatentWaitingOutputs(WorkflowDefinition definition)
    {
        var serial = SequencesWithWaitingOutputs(definition);
        return [.. SequencesReaching(definition, serialOnly: false).Where(id => !serial.Contains(id, StringComparer.Ordinal))];
    }

    /// <summary>Every Sequence whose outputs reach any Wait (serial or latent) or a waiting call: the set that can lift a Wait onto a linear output path.</summary>
    private static ImmutableArray<string> SequencesReaching(WorkflowDefinition definition, bool serialOnly)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Nodes is null) return [];
        var sequences = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.Sequence).Select(entry => entry.Key).ToArray();
        if (sequences.Length == 0) return [];
        bool Waits(NodeDefinition? node) => node?.Type == NodeTypes.Wait &&
                (!serialOnly || !string.Equals(node.Wait?.Mode, WorkflowWaitModes.Latent, StringComparison.Ordinal)) ||
            node is { } && (node.WorkflowCall is not null || node.WorkflowInterfaceCall is not null) && WorkflowWaitClosure.CallContainsWait(node, definition.WorkflowId);
        if (definition.ExecutionConnections is not { } edges)
            return definition.Nodes.Values.Any(Waits) ? [.. sequences.Order(StringComparer.Ordinal)] : [];
        var outgoing = Outgoing(edges);
        return [.. sequences.Where(id => OutputReach(definition, outgoing, id).Any(reached => Waits(definition.Nodes.GetValueOrDefault(reached))))
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// One verdict per Wait node of the definition: whether it sits where a latent Wait could run (Decision 0081, 2026-12-05). A latent Wait is
    /// eligible only on a linear, top-level Sequence output path, the same set <see cref="WaitsOnLinearSequenceOutputs"/> lifts for serial Waits;
    /// every other placement carries a named code from <see cref="WorkflowLatentWaitCodes"/>. A missing edge table proves nothing, so every Wait
    /// is ineligible with <see cref="WorkflowLatentWaitCodes.Unproven"/>. This is a placement predicate only: it does not say a latent Wait can run.
    /// </summary>
    public static ImmutableArray<WorkflowLatentWaitVerdict> LatentWaitVerdicts(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Nodes is null) return [];
        var waits = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.Wait).Select(entry => entry.Key).Order(StringComparer.Ordinal).ToArray();
        if (waits.Length == 0) return [];
        if (definition.ExecutionConnections is not { } edges)
            return [.. waits.Select(id => new WorkflowLatentWaitVerdict(id, WorkflowLatentWaitCodes.Unproven))];
        var outgoing = Outgoing(edges);
        var lifted = WaitsOnLinearSequenceOutputs(definition, edges);
        var forkRegion = ReachableFromOpeners(definition, edges, node => node?.Type == NodeTypes.ParallelFork);
        var loopReach = new HashSet<string>(StringComparer.Ordinal);
        foreach (var loopId in definition.Nodes.Where(entry => entry.Value?.Type is NodeTypes.Loop or NodeTypes.ForEach).Select(entry => entry.Key))
            loopReach.UnionWith(LoopBodyNodes(definition, outgoing, loopId));
        var sequenceReach = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sequenceId in SequencesReaching(definition, serialOnly: false))
            sequenceReach.UnionWith(OutputReach(definition, outgoing, sequenceId));
        string? CodeOf(string id) =>
            forkRegion.Contains(id) ? WorkflowLatentWaitCodes.Fork
            : loopReach.Contains(id) ? WorkflowLatentWaitCodes.Loop
            : lifted.Contains(id) ? null
            : sequenceReach.Contains(id) ? WorkflowLatentWaitCodes.Nested
            : WorkflowLatentWaitCodes.NotInSequence;
        return [.. waits.Select(id => new WorkflowLatentWaitVerdict(id, CodeOf(id)))];
    }

    /// <summary>True when <paramref name="sequenceNodeId"/> is one of <see cref="SequencesWithWaitingOutputs"/>.</summary>
    public static bool RunsOutputsOneAtATime(WorkflowDefinition definition, string sequenceNodeId) =>
        SequencesWithWaitingOutputs(definition).Contains(sequenceNodeId, StringComparer.Ordinal);

    /// <summary>True when <paramref name="sequenceNodeId"/> is one of <see cref="SequencesWithLatentWaitingOutputs"/>: its outputs start together and a Wait yields.</summary>
    public static bool StartsOutputsTogetherWithYieldingWait(WorkflowDefinition definition, string sequenceNodeId) =>
        SequencesWithLatentWaitingOutputs(definition).Contains(sequenceNodeId, StringComparer.Ordinal);

    /// <summary>
    /// The Wait nodes that sit only on linear Sequence output paths and are therefore legal (Decision 0081, 2026-12-03). A Wait qualifies
    /// when no Fork branch reaches it, it is not in a Loop or For Each body, and every Sequence whose outputs reach it is itself on a
    /// sequential path (not reachable from another region opener or a loop body) and holds no nested region, iterator or Sequence on
    /// its output paths. A call that reaches a Wait is never lifted, and a child workflow's Sequence is rejected by the validator.
    /// </summary>
    internal static ImmutableHashSet<string> WaitsOnLinearSequenceOutputs(WorkflowDefinition definition, ImmutableSortedDictionary<string, ConnectionDefinition> edges)
    {
        var outgoing = Outgoing(edges);
        var forkRegion = ReachableFromOpeners(definition, edges, node => node?.Type == NodeTypes.ParallelFork);
        var anyRegion = ReachableFromOpeners(definition, edges, IsRegionOpener);
        var loopReach = new HashSet<string>(StringComparer.Ordinal);
        foreach (var loopId in definition.Nodes.Where(entry => entry.Value?.Type is NodeTypes.Loop or NodeTypes.ForEach).Select(entry => entry.Key))
            loopReach.UnionWith(LoopBodyNodes(definition, outgoing, loopId));
        var reachingSequences = new Dictionary<string, List<bool>>(StringComparer.Ordinal);
        // Only a Sequence that reaches a Wait (serial or latent) can lift it; the run-one-at-a-time predicate is the serial subset of these.
        foreach (var sequenceId in SequencesReaching(definition, serialOnly: false))
        {
            var reach = OutputReach(definition, outgoing, sequenceId);
            var linear = !anyRegion.Contains(sequenceId) && !loopReach.Contains(sequenceId) && !reach.Contains(sequenceId) &&
                !reach.Any(id => definition.Nodes.GetValueOrDefault(id)?.Type is NodeTypes.Sequence or NodeTypes.ParallelFork or
                    NodeTypes.ParallelBranch or NodeTypes.ParallelJoin or NodeTypes.ParallelRendezvous or NodeTypes.Loop or
                    NodeTypes.ForEach or NodeTypes.LoopBody or NodeTypes.Break);
            foreach (var id in reach)
            {
                if (!reachingSequences.TryGetValue(id, out var verdicts)) reachingSequences[id] = verdicts = [];
                verdicts.Add(linear);
            }
        }
        return definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.Wait && !forkRegion.Contains(entry.Key) && !loopReach.Contains(entry.Key) &&
                reachingSequences.TryGetValue(entry.Key, out var verdicts) && verdicts.All(linear => linear))
            .Select(entry => entry.Key).ToImmutableHashSet(StringComparer.Ordinal);
    }

    private static ILookup<string, ConnectionDefinition> Outgoing(ImmutableSortedDictionary<string, ConnectionDefinition> edges) =>
        edges.Values.Where(edge => edge?.Source is not null && edge.Target is not null).ToLookup(edge => edge.Source.NodeId, StringComparer.Ordinal);

    /// <summary>Nodes execution-reachable from a Sequence's output pins; a Loop or For Each feedback pin ends the walk.</summary>
    private static HashSet<string> OutputReach(WorkflowDefinition definition, ILookup<string, ConnectionDefinition> outgoing, string sequenceId)
    {
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        foreach (var edge in outgoing[sequenceId])
            if (reached.Add(edge.Target.NodeId)) pending.Enqueue(edge.Target.NodeId);
        while (pending.TryDequeue(out var current))
            foreach (var edge in outgoing[current])
            {
                if (definition.Nodes.GetValueOrDefault(edge.Target.NodeId)?.Type is NodeTypes.Loop or NodeTypes.ForEach && edge.Target.PortId == "feedback") continue;
                if (reached.Add(edge.Target.NodeId)) pending.Enqueue(edge.Target.NodeId);
            }
        return reached;
    }

    private static bool IsRegionOpener(NodeDefinition? node) => node?.Type is NodeTypes.Sequence or NodeTypes.ParallelFork;

    private static bool IsConcurrentSequence(NodeDefinition? node) =>
        node?.Type == NodeTypes.Sequence && node.Sequence is { Outputs.IsDefault: false } configuration && configuration.Outputs.Length > 1;

    /// <summary>
    /// The shared region walk. Every execution target of an opener node (one whose outputs start a region) is entered, and
    /// everything reachable from it is inside. Reaching a Loop or For Each through its feedback pin ends the walk, and a Join
    /// continues the walk only when its Fork is itself inside a region.
    /// </summary>
    private static ImmutableArray<string> NodesReachableFromOpeners(WorkflowDefinition definition, ImmutableSortedDictionary<string, ConnectionDefinition> edges,
        Func<NodeDefinition?, bool> isOpener, Func<NodeDefinition?, bool> isTarget)
    {
        var inside = ReachableFromOpeners(definition, edges, isOpener);
        return [.. definition.Nodes.Where(entry => inside.Contains(entry.Key) && isTarget(entry.Value))
            .Select(entry => entry.Key).Order(StringComparer.Ordinal)];
    }

    private static HashSet<string> ReachableFromOpeners(WorkflowDefinition definition, ImmutableSortedDictionary<string, ConnectionDefinition> edges,
        Func<NodeDefinition?, bool> isOpener)
    {
        var outgoing = edges.Values.Where(edge => edge?.Source is not null && edge.Target is not null)
            .ToLookup(edge => edge.Source.NodeId, StringComparer.Ordinal);
        var inside = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();

        void Enter(string nodeId)
        {
            if (inside.Add(nodeId)) pending.Enqueue(nodeId);
        }

        // Loop and For Each bodies are sequential, so they do not open a rejected region. Their reachable set is only
        // used so a Join of a Fork nested in a body still continues the rejected Fork region.
        var loopReach = new HashSet<string>(StringComparer.Ordinal);
        foreach (var loopId in definition.Nodes.Where(entry => entry.Value?.Type is NodeTypes.Loop or NodeTypes.ForEach).Select(entry => entry.Key))
            loopReach.UnionWith(LoopBodyNodes(definition, outgoing, loopId));

        foreach (var (id, node) in definition.Nodes)
            if (isOpener(node))
                foreach (var edge in outgoing[id]) Enter(edge.Target.NodeId);

        // A Join belongs to the region of its Fork. Branch pins can be walked before the Fork itself is reached
        // through an enclosing region, so a skipped Join is retried once its Fork is known to be inside.
        var deferredJoins = new List<(string JoinId, string ForkId)>();
        while (true)
        {
            while (pending.TryDequeue(out var current))
                foreach (var edge in outgoing[current])
                {
                    var targetId = edge.Target.NodeId;
                    if (!definition.Nodes.TryGetValue(targetId, out var target) || target is null) continue;
                    if (target.Type is NodeTypes.Loop or NodeTypes.ForEach && edge.Target.PortId == "feedback") continue;
                    if (target.Type == NodeTypes.ParallelJoin)
                    {
                        if (target.ParallelJoin?.ForkNodeId is not { } forkId) continue;
                        if (!inside.Contains(forkId) && !loopReach.Contains(forkId)) { deferredJoins.Add((targetId, forkId)); continue; }
                    }
                    Enter(targetId);
                }
            var released = deferredJoins.Where(join => inside.Contains(join.ForkId)).ToArray();
            if (released.Length == 0) break;
            foreach (var join in released) Enter(join.JoinId);
            deferredJoins.RemoveAll(join => inside.Contains(join.ForkId));
        }

        return inside;
    }

    /// <summary>Nodes execution-reachable from a Loop or For Each <c>body</c> pin; a feedback pin ends the walk.</summary>
    private static HashSet<string> LoopBodyNodes(WorkflowDefinition definition, ILookup<string, ConnectionDefinition> outgoing, string loopId)
    {
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        foreach (var edge in outgoing[loopId].Where(edge => edge.Source.PortId == "body"))
            if (reached.Add(edge.Target.NodeId)) pending.Enqueue(edge.Target.NodeId);
        while (pending.TryDequeue(out var current))
            foreach (var edge in outgoing[current])
            {
                var targetId = edge.Target.NodeId;
                if (!definition.Nodes.TryGetValue(targetId, out var target) || target is null) continue;
                if (target.Type is NodeTypes.Loop or NodeTypes.ForEach && edge.Target.PortId == "feedback") continue;
                if (reached.Add(targetId)) pending.Enqueue(targetId);
            }
        return reached;
    }

    /// <summary>
    /// A provable upper bound of how many times each Wait node can execute in one run: the product of the limits of
    /// every Loop (<see cref="LoopConfiguration.MaximumIterations"/>, 1 to 16) and For Each
    /// (<see cref="WorkflowJsonArrayLimits.MaximumItems"/>) whose body reaches it, capped by
    /// <see cref="WorkflowLoopLimits.MaximumTotalBodyPassesPerRun"/>. A value of null means no bound can be proven
    /// (missing or out-of-range loop limit, or loops present without an execution edge table).
    /// </summary>
    public static IReadOnlyDictionary<string, long?> ExecutionBounds(WorkflowDefinition definition) =>
        ExecutionBounds(definition, node => node.Type == NodeTypes.Wait);

    /// <summary>The same bound for any node selected by <paramref name="select"/> (used for Wait nodes and for call nodes).</summary>
    internal static IReadOnlyDictionary<string, long?> ExecutionBounds(WorkflowDefinition definition, Func<NodeDefinition, bool> select)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var result = new Dictionary<string, long?>(StringComparer.Ordinal);
        if (definition.Nodes is null) return result;
        var waits = definition.Nodes.Where(entry => entry.Value is { } node && select(node)).Select(entry => entry.Key).ToArray();
        var loops = definition.Nodes.Where(entry => entry.Value?.Type is NodeTypes.Loop or NodeTypes.ForEach).ToArray();
        if (definition.ExecutionConnections is not { } edges)
        {
            foreach (var id in waits) result[id] = loops.Length == 0 ? 1 : null;
            return result;
        }
        var outgoing = edges.Values.Where(edge => edge?.Source is not null && edge.Target is not null)
            .ToLookup(edge => edge.Source.NodeId, StringComparer.Ordinal);
        foreach (var id in waits) result[id] = 1;
        foreach (var (loopId, loop) in loops)
        {
            long? limit = loop!.Type == NodeTypes.ForEach ? WorkflowJsonArrayLimits.MaximumItems
                : loop.Loop is { MaximumIterations: >= 1 and <= WorkflowLoopLimits.MaximumIterations } config ? config.MaximumIterations : null;
            foreach (var id in LoopBodyNodes(definition, outgoing, loopId).Where(result.ContainsKey).ToArray())
                result[id] = limit is null || result[id] is null ? null
                    : Math.Min(result[id]!.Value * limit.Value, WorkflowLoopLimits.MaximumTotalBodyPassesPerRun);
        }
        return result;
    }
}

/// <summary>
/// One host-run wait requested by a Wait node. The host re-derives the duration from the captured definition.
/// <paramref name="LoopIteration"/> and <paramref name="ScopeId"/> are set only inside a Loop or For Each body and are
/// recorded as evidence; both stay null for a top-level wait, so its payload is unchanged.
/// </summary>
public sealed record WorkflowWaitRequest(string NodeId, Guid InvocationId, TimeSpan Duration,
    int? LoopIteration = null, string? ScopeId = null,
    ImmutableArray<WorkflowApprovalScope>? WorkflowPath = null, Guid? CallInvocationId = null);

/// <summary>
/// Optional trusted capability of an <see cref="IWorkflowExecutionGate"/>: hold the run for a bounded duration measured
/// on the host's monotonic clock. A gate that does not implement it cannot run a workflow containing a Wait node, and
/// the runner fails closed before starting. Cancellation must unblock the wait. The implementation records
/// <c>wait.requested</c> and exactly one settlement, releases the execution slot while waiting, and reacquires it
/// before returning. An elapsed wait returns normally; any other settlement throws <see cref="OperationCanceledException"/>.
/// </summary>
public interface IWorkflowWaitGate
{
    ValueTask WaitAsync(WorkflowWaitRequest request, CancellationToken cancellationToken);
}

/// <summary>Whether one Wait may be latent by placement. <see cref="Code"/> is null when eligible, otherwise one of <see cref="WorkflowLatentWaitCodes"/>.</summary>
public sealed record WorkflowLatentWaitVerdict(string NodeId, string? Code)
{
    public bool Eligible => Code is null;
}

/// <summary>Stable validation codes for a latent Wait (Decision 0081, 2026-12-05). Placement codes are blocking, never draftable.</summary>
public static class WorkflowLatentWaitCodes
{
    /// <summary>The mode member is not a known mode.</summary>
    public const string Invalid = "wait.mode.invalid";

    /// <summary>The run was refused because the host gate does not implement <see cref="IWorkflowLatentWaitGate"/> (a runner code, never a validation issue).</summary>
    public const string Unsupported = "wait.mode.unsupported";

    /// <summary>The Wait is on a path that no Sequence output reaches, so there is no sibling work to overlap.</summary>
    public const string NotInSequence = "wait.mode.placement.not-in-sequence";

    /// <summary>The Wait is inside a Fork/Join branch.</summary>
    public const string Fork = "wait.mode.placement.fork";

    /// <summary>The Wait is in a Loop or For Each body.</summary>
    public const string Loop = "wait.mode.placement.loop";

    /// <summary>The Wait is on a Sequence output path that is not linear: a nested region, iterator or Sequence, or a Sequence that is itself in a region.</summary>
    public const string Nested = "wait.mode.placement.nested";

    /// <summary>The definition has no execution edge table, so no placement can be proven.</summary>
    public const string Unproven = "wait.mode.placement.unproven";
}

/// <summary>The state a latent-wait run loop reads at a quiescent halt (Decision 0081, 2026-12-05).</summary>
/// <param name="Due">Waits claimed at this halt, in the order their timers fired; each has already been settled <c>wait.elapsed</c> and is returned exactly once.</param>
/// <param name="Pending">Latent waits still parked after the claim.</param>
/// <param name="Stopping">The run was stopped, cancelled or disposed: every pending wait was settled cancelled or interrupted and nothing may be sent.</param>
/// <param name="Cancelled">With <paramref name="Stopping"/>: the stop was a host cancel (the waits settled <c>wait.cancelled</c>), which the runner ends as Cancelled even before the host's token is cancelled. An owner dispose is not a cancel: its waits settle <c>wait.interrupted</c> and the run ends Failed.</param>
public readonly record struct WorkflowLatentHalt(IReadOnlyList<Guid> Due, int Pending, bool Stopping, bool Cancelled = false);

/// <summary>Why the runner settles still-parked latent waits before the run's terminal event.</summary>
public enum WorkflowLatentSettlement
{
    /// <summary>The host stopped or cancelled the run.</summary>
    Cancelled,
    /// <summary>A sibling output or node failed, so the run is ending as failed.</summary>
    SiblingFailed,
    /// <summary>The run ended for another reason (for example it was abandoned after its cancel grace).</summary>
    RunEnded
}

/// <summary>
/// Optional trusted capability of an <see cref="IWorkflowExecutionGate"/>: run a latent Wait, letting sibling Sequence outputs execute during
/// the wait (Decision 0081, 2026-12-05, c1 "halt then send"). It is separate from <see cref="IWorkflowWaitGate"/> so a host opts in explicitly and a
/// gate that lacks it fails closed: <see cref="WorkflowLatentWaits.CanRun"/> is false for a definition that contains a latent Wait, and the runner
/// refuses to start one with <see cref="WorkflowLatentWaitCodes.Unsupported"/>. Timers only enqueue signals: the runner reads
/// <see cref="ReadQuiescentHalt"/> only after a halt (nothing executing), and every claim is exactly-once. Resume waits for sibling work to halt;
/// this is not Delay parity, and a latent wait has no durable form (a crash leaves <c>wait.requested</c> unsettled).
/// A gate must set <see cref="WorkflowLatentHalt.Cancelled"/> when a stopping halt is a host cancel: a stop reported without it is treated as an owner dispose,
/// so the run ends failed with its parked waits settled as interrupted (fail-safe, but not a cancelled run). A host cancel racing an owner dispose ends
/// cancelled with the waits already settled as interrupted by the dispose.
/// </summary>
public interface IWorkflowLatentWaitGate
{
    /// <summary>Host cap on latent waits parked at once in one run. The workflow's own limit is derived from the definition and capped by this value.</summary>
    int MaximumConcurrentWaits { get; }

    /// <summary>
    /// Called by the Wait node while it is executing. Records <c>wait.requested</c> and starts a timer that only signals. It does not touch the in-flight
    /// count or the execution slot: siblings may still be executing, so the slot is released and a pause acknowledged only at a quiescent halt
    /// (<see cref="ReadQuiescentHalt"/>) or a later boundary. Returns the wait's unique id.
    /// </summary>
    Guid RegisterLatentWait(WorkflowWaitRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Called by the run loop at a halt it has read (no handler is executing, nothing has been sent since). Under the host's lock it first checks stop,
    /// cancel and dispose (settling every pending wait and returning <see cref="WorkflowLatentHalt.Stopping"/>), then rebalances the in-flight count to
    /// zero (finished nodes never decrement it), claims each due wait exactly once (recording <c>wait.elapsed</c> at the claim), and, when waits remain
    /// parked with none due, releases the execution slot and acknowledges a requested pause.
    /// </summary>
    WorkflowLatentHalt ReadQuiescentHalt();

    /// <summary>Completes when a timer has fired, or the run was stopped, cancelled, resumed or disposed; otherwise waits. Throws when <paramref name="cancellationToken"/> is cancelled.</summary>
    Task WhenLatentSignalAsync(CancellationToken cancellationToken);

    /// <summary>Called by the continuation of a claimed wait: reacquires execution ownership (honouring pause and stop) before the node completes.</summary>
    ValueTask ResumeLatentWaitAsync(Guid waitId, CancellationToken cancellationToken);

    /// <summary>Settles every still-parked latent wait <c>wait.cancelled</c> with an additive reason. Idempotent; called before the run's terminal event.</summary>
    void SettleLatentWaits(WorkflowLatentSettlement reason);
}

/// <summary>Fail-closed helpers for latent Waits.</summary>
public static class WorkflowLatentWaits
{
    /// <summary>True when the definition, or any pinned child it calls, holds a Wait whose mode is <see cref="WorkflowWaitModes.Latent"/>.</summary>
    public static bool Contains(WorkflowDefinition definition) =>
        WorkflowWaitClosure.Analyze(definition).Waits.Any(wait => string.Equals(wait.Mode, WorkflowWaitModes.Latent, StringComparison.Ordinal));

    /// <summary>
    /// Fail-closed form of <see cref="Contains"/>: true when a latent Wait is found OR the closure could not inspect some child
    /// (an unresolvable pinned child or interface call, a cycle, excess depth, a missing pin). Such a child may hold a latent Wait, so
    /// it must be treated as one, exactly as <see cref="WorkflowWaitClosureResult.Unverified"/> documents. <see cref="Contains"/> keeps
    /// its precise meaning for callers that want only proven latent Waits.
    /// </summary>
    public static bool MayContain(WorkflowDefinition definition)
    {
        var closure = WorkflowWaitClosure.Analyze(definition);
        return closure.Unverified.Count > 0 ||
            closure.Waits.Any(wait => string.Equals(wait.Mode, WorkflowWaitModes.Latent, StringComparison.Ordinal));
    }

    /// <summary>True only when the gate implements <see cref="IWorkflowLatentWaitGate"/>. A null or ordinary wait gate does not.</summary>
    public static bool IsSupportedBy(object? gate) => gate is IWorkflowLatentWaitGate;

    /// <summary>Whether a host with this gate may start the definition: always when it cannot contain a latent Wait (see <see cref="MayContain"/>), otherwise only with a latent-capable gate.</summary>
    public static bool CanRun(WorkflowDefinition definition, object? gate) => !MayContain(definition) || IsSupportedBy(gate);
}

/// <summary>A workflow's waits exceed a host-owned bound. The definition is rejected, never clamped.</summary>
public sealed class WorkflowWaitAdmissionException(ImmutableArray<ValidationIssue> issues)
    : ArgumentException("The workflow's waits exceed a host-owned bound: " + string.Join(" ", issues.Select(issue => issue.Message)))
{
    public ImmutableArray<ValidationIssue> Issues { get; } = issues;
}
