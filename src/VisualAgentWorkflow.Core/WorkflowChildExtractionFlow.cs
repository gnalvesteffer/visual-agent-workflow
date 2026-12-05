using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>Codes the flow adds around the planner's own <see cref="WorkflowChildExtractionCodes"/>.</summary>
public static class WorkflowChildExtractionFlowCodes
{
    /// <summary>The node is not a Sequence on the body path of a For Each.</summary>
    public const string NoRegion = "extract.region.not-found";
}

public enum WorkflowChildExtractionStatus
{
    /// <summary>The child is saved and published and the returned definition and layout replace the region with a pinned call.</summary>
    Extracted,
    /// <summary>The planner or parent pre-validation refused. Nothing was written.</summary>
    Refused,
    /// <summary>The parent changed since the dialog opened. Nothing was written.</summary>
    ParentChanged,
    /// <summary>The child ID belongs to a different workflow. Nothing was written; <c>SuggestedChildId</c> is free.</summary>
    IdInUse,
    /// <summary>The catalog failed before it accepted the child draft.</summary>
    NotSaved,
    /// <summary>The child draft exists but was not published (or differs from the plan).</summary>
    SavedNotPublished,
    /// <summary>The child revision is published but the graph was not updated.</summary>
    PublishedNotBound
}

/// <summary>What the caller knows when the extraction dialog opens, plus the hashes to detect a changed parent at apply time.</summary>
public sealed record WorkflowChildExtractionRequest(WorkflowDefinition Parent, WorkflowLayout ParentLayout, string SequenceNodeId,
    string ChildId, string? CallLabel, string OpenedDefinitionHash, string OpenedLayoutHash);

public sealed record WorkflowChildExtractionPreview(WorkflowChildExtractionPlan? Plan, ImmutableArray<string> RegionNodeIds,
    ImmutableArray<WorkflowChildExtractionDiagnostic> Diagnostics)
{
    public bool CanExtract => Plan is { IsExtractable: true } && !Diagnostics.Any(diagnostic => diagnostic.Severity == "error");
}

public enum WorkflowChildDiscardStatus
{
    /// <summary>The unused child was moved to Deleted workflows (reversible; its revision and history are kept).</summary>
    Archived,
    /// <summary>A saved draft or published revision of another workflow still calls the child. Nothing was changed.</summary>
    InUse,
    /// <summary>The child was edited, published again or has another version since the extraction created it. Nothing was changed.</summary>
    Changed,
    /// <summary>The child workflow no longer exists (or is already deleted). Nothing was changed.</summary>
    NotFound,
    /// <summary>The catalog cannot remove workflows. Nothing was changed.</summary>
    Unsupported,
    /// <summary>The catalog failed. Nothing was changed.</summary>
    Failed
}

public sealed record WorkflowChildDiscardOutcome(WorkflowChildDiscardStatus Status, string Message)
{
    public bool Succeeded => Status == WorkflowChildDiscardStatus.Archived;
}

public sealed record WorkflowChildExtractionOutcome(WorkflowChildExtractionStatus Status, string Message,
    WorkflowDefinition? Definition = null, WorkflowLayout? Layout = null, string? CallNodeId = null,
    string? ChildWorkflowId = null, int? Version = null, string? SuggestedChildId = null, bool ReusedChild = false,
    ImmutableArray<WorkflowChildExtractionDiagnostic> Diagnostics = default)
{
    public bool Succeeded => Status == WorkflowChildExtractionStatus.Extracted;
    /// <summary>The content hash of the child this extraction created or reused; what <see cref="WorkflowChildExtractionFlow.DiscardUnusedChildAsync"/> must still find.</summary>
    public string? ChildContentHash { get; init; }
}

/// <summary>
/// One-step "extract a Sequence in a For Each body to a pinned child workflow" (Decision 0070, "Studio extract-to-child action:
/// review outcome"). Order: parent hash check, plan and parent pre-validation (nothing is written when either refuses), child save
/// with expected generation 0, publish, published-hash check, bind. Failures after a write say exactly what exists; a retry reuses
/// the saved or published child with the planned content hash instead of creating <c>-2</c>.
/// </summary>
public sealed class WorkflowChildExtractionFlow(IWorkflowDesignCatalog catalog)
{
    private const int MaximumRegionNodes = 300;
    private const string KnownInlineSequenceIssue = "foreach.sequence.unsupported";

    /// <summary>The For Each whose body path reaches <paramref name="sequenceNodeId"/> by execution wires, or <c>null</c> for any other node.</summary>
    public static string? FindForEachOwner(WorkflowDefinition definition, string sequenceNodeId)
    {
        if (!definition.Nodes.TryGetValue(sequenceNodeId, out var node) || node.Type != NodeTypes.Sequence) return null;
        var incoming = (definition.ExecutionConnections ?? ImmutableSortedDictionary<string, ConnectionDefinition>.Empty).Values
            .ToLookup(edge => edge.Target.NodeId);
        var visited = new HashSet<string>(StringComparer.Ordinal) { sequenceNodeId };
        var pending = new Queue<string>([sequenceNodeId]);
        while (pending.TryDequeue(out var current))
            foreach (var edge in incoming[current])
            {
                var source = edge.Source.NodeId;
                if (!definition.Nodes.TryGetValue(source, out var sourceNode)) continue;
                if (sourceNode.Type == NodeTypes.ForEach)
                {
                    if (edge.Source.PortId == "body") return source;
                    continue;
                }
                if (visited.Add(source)) pending.Enqueue(source);
            }
        return null;
    }

    /// <summary>The Sequence and every node its routes pass through, up to the For Each feedback pin. Empty when the node is not in a For Each body.</summary>
    public static ImmutableArray<string> DeriveRegion(WorkflowDefinition definition, string sequenceNodeId)
    {
        if (FindForEachOwner(definition, sequenceNodeId) is null) return [];
        var outgoing = (definition.ExecutionConnections ?? ImmutableSortedDictionary<string, ConnectionDefinition>.Empty).Values
            .ToLookup(edge => edge.Source.NodeId);
        var region = new HashSet<string>(StringComparer.Ordinal) { sequenceNodeId };
        var pending = new Queue<string>([sequenceNodeId]);
        while (pending.TryDequeue(out var current))
            foreach (var edge in outgoing[current])
            {
                var target = edge.Target.NodeId;
                if (definition.Nodes.TryGetValue(target, out var targetNode) && targetNode.Type == NodeTypes.ForEach && edge.Target.PortId == "feedback") continue;
                if (region.Count >= MaximumRegionNodes) return [.. region.Order(StringComparer.Ordinal)];
                if (region.Add(target)) pending.Enqueue(target);
            }
        return [.. region.Order(StringComparer.Ordinal)];
    }

    /// <summary>Pure: derives the region, runs the planner and checks the parent has no problem besides the known inline Sequence.</summary>
    public static WorkflowChildExtractionPreview Preview(WorkflowDefinition parent, WorkflowLayout layout, string sequenceNodeId, string childId)
    {
        var region = DeriveRegion(parent, sequenceNodeId);
        if (region.IsDefaultOrEmpty)
            return new(null, [], [new(WorkflowChildExtractionFlowCodes.NoRegion, "error", $"nodes.{sequenceNodeId}",
                "Only a Sequence inside a For Each body can be extracted to a child workflow.")]);
        WorkflowChildExtractionPlan plan;
        try { plan = WorkflowChildExtraction.Prepare(parent, layout, region, childId); }
        catch (ArgumentException exception)
        {
            return new(null, region, [new(WorkflowChildExtractionCodes.NotRegion, "error", "selection", exception.Message)]);
        }
        var diagnostics = plan.Diagnostics;
        if (plan.IsExtractable)
        {
            // The parent as it is (an inline Sequence in a For Each) fails many validator rules, so it cannot be validated directly.
            // Dry-run the bind against an unpublished revision of the exact planned child: it validates the parent after the call
            // replaces the region, so any other problem refuses here, before anything is written.
            WorkflowChildExtractionBinding dryRun;
            try { dryRun = plan.Bind(new(1, WorkflowRevision.Create(plan.ChildDraft!, "extract-preview"))); }
            catch (ArgumentException exception)
            {
                return new(plan, region, diagnostics.Add(new(WorkflowChildExtractionCodes.BindParentInvalid, "error", "definition", exception.Message)));
            }
            if (!dryRun.IsBound) diagnostics = diagnostics.AddRange(dryRun.Diagnostics);
        }
        return new(plan, region, diagnostics);
    }

    /// <summary>The first <c>-N</c> suffix (from 2) of <paramref name="childId"/> that no workflow in the catalog uses.</summary>
    public async Task<string> SuggestFreeIdAsync(string childId)
    {
        var stem = childId.Length > 120 ? childId[..120] : childId;
        for (var suffix = 2; suffix < 1000; suffix++)
            if (await catalog.GetDraftAsync($"{stem}-{suffix}") is null) return $"{stem}-{suffix}";
        return $"{stem}-{Guid.NewGuid():N}"[..Math.Min(128, stem.Length + 33)];
    }

    public async Task<WorkflowChildExtractionOutcome> ExtractAsync(WorkflowChildExtractionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (WorkflowJson.ComputeDraftHash(request.Parent) != request.OpenedDefinitionHash ||
            WorkflowLayoutJson.ComputeHash(request.ParentLayout, request.Parent) != request.OpenedLayoutHash)
            return new(WorkflowChildExtractionStatus.ParentChanged,
                "The workflow changed while this dialog was open. Nothing was written. Close the dialog and open it again.");

        var preview = Preview(request.Parent, request.ParentLayout, request.SequenceNodeId, request.ChildId);
        if (!preview.CanExtract)
            return new(WorkflowChildExtractionStatus.Refused,
                "Nothing was written. " + (preview.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == "error")?.Message ?? "The selection cannot be extracted."),
                Diagnostics: preview.Diagnostics);
        var plan = preview.Plan!;
        var childId = plan.Boundary!.ChildWorkflowId;
        var expectedHash = plan.ExpectedContentHash!;

        PublishedWorkflowRevision? published = null;
        WorkflowDraft? saved = null;
        var reused = false;
        try
        {
            saved = (await catalog.SaveDesignAsync(plan.ChildDraft!, plan.ChildLayout!, 0)).Draft;
        }
        catch (WorkflowConflictException)
        {
            // The ID is taken. It is ours to reuse only when a published revision or the draft has exactly the planned content.
            var reuse = await FindReusableAsync(childId, expectedHash);
            if (reuse.Published is null && reuse.Draft is null)
                return new(WorkflowChildExtractionStatus.IdInUse,
                    $"A workflow with the ID '{childId}' already exists and has different content. Nothing was written.",
                    ChildWorkflowId: childId, SuggestedChildId: await SuggestFreeIdAsync(childId));
            published = reuse.Published;
            saved = reuse.Draft;
            reused = true;
        }
        catch (Exception exception)
        {
            return new(WorkflowChildExtractionStatus.NotSaved,
                $"The child workflow '{childId}' could not be saved, so nothing was written: {exception.Message}", ChildWorkflowId: childId);
        }

        if (published is null)
        {
            if (!SameContent(saved!.Definition, expectedHash))
                return new(WorkflowChildExtractionStatus.SavedNotPublished,
                    $"Child draft {childId} was saved; nothing published. The catalog stored different content than the plan, so it was not published.",
                    ChildWorkflowId: childId);
            try { published = await catalog.PublishAsync(childId, saved.Generation); }
            catch (Exception exception)
            {
                return new(WorkflowChildExtractionStatus.SavedNotPublished,
                    $"Child draft {childId} was saved; nothing published: {exception.Message}", ChildWorkflowId: childId);
            }
        }

        if (!string.Equals(published.Revision.ContentHash, expectedHash, StringComparison.Ordinal))
            return new(WorkflowChildExtractionStatus.PublishedNotBound,
                $"Workflow {childId} version {published.Version} was published but your graph was not updated: its content differs from the plan.",
                ChildWorkflowId: childId, Version: published.Version);

        WorkflowChildExtractionBinding binding;
        try { binding = plan.Bind(published); }
        catch (Exception exception)
        {
            return new(WorkflowChildExtractionStatus.PublishedNotBound,
                $"Workflow {childId} version {published.Version} was published but your graph was not updated: {exception.Message}",
                ChildWorkflowId: childId, Version: published.Version);
        }
        if (!binding.IsBound)
            return new(WorkflowChildExtractionStatus.PublishedNotBound,
                $"Workflow {childId} version {published.Version} was published but your graph was not updated: " +
                string.Join(" ", binding.Diagnostics.Select(diagnostic => diagnostic.Message)),
                ChildWorkflowId: childId, Version: published.Version, Diagnostics: binding.Diagnostics);

        var layout = binding.Layout!;
        if (!string.IsNullOrWhiteSpace(request.CallLabel) && binding.CallNodeId is { } callId && layout.Nodes.TryGetValue(callId, out var presentation))
        {
            var label = request.CallLabel.Trim();
            layout = layout with { Nodes = layout.Nodes.SetItem(callId, presentation with { Label = label.Length > 160 ? label[..160] : label }) };
        }
        return new(WorkflowChildExtractionStatus.Extracted,
            $"Created and published workflow {childId} (version {published.Version}) and replaced {preview.RegionNodeIds.Length} nodes with a call to it.",
            binding.Definition, layout, binding.CallNodeId, childId, published.Version, ReusedChild: reused) { ChildContentHash = expectedHash };
    }

    /// <summary>
    /// Moves the child an extraction created to Deleted workflows once the extraction was undone. It is a reversible archive, never a hard delete,
    /// and it is refused (nothing changes) unless the child is still exactly what the extraction made: one published version with the planned
    /// content hash, a draft that was not edited since, and no saved draft or published revision of any other workflow that calls it. Not scanned:
    /// archived workflows and interface implementation libraries (a pin there needs a deliberate manual step).
    /// </summary>
    public async Task<WorkflowChildDiscardOutcome> DiscardUnusedChildAsync(string childId, string expectedContentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(childId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedContentHash);
        if (catalog is not IWorkflowArchiveCatalog archive)
            return new(WorkflowChildDiscardStatus.Unsupported, $"This catalog cannot remove workflows, so workflow {childId} was left as it is.");
        try
        {
            var draft = await catalog.GetDraftAsync(childId);
            if (draft is null)
                return new(WorkflowChildDiscardStatus.NotFound, $"Workflow {childId} no longer exists, so there is nothing to remove.");
            var revisions = await catalog.ListRevisionsAsync(childId);
            if (revisions.Count != 1 || !string.Equals(revisions[0].Revision.ContentHash, expectedContentHash, StringComparison.Ordinal))
                return new(WorkflowChildDiscardStatus.Changed, $"Workflow {childId} has been published again or has another version since it was created, so it was not removed.");
            if (!SameContent(draft.Definition, expectedContentHash))
                return new(WorkflowChildDiscardStatus.Changed, $"Workflow {childId} was edited since it was created, so it was not removed.");
            foreach (var other in await catalog.ListDraftsAsync())
            {
                var otherId = other.Definition.WorkflowId;
                if (string.Equals(otherId, childId, StringComparison.Ordinal)) continue;
                if (CallsWorkflow(other.Definition, childId))
                    return new(WorkflowChildDiscardStatus.InUse, $"The saved draft of workflow {otherId} still calls {childId}, so it was not removed. Save or edit {otherId} first.");
                foreach (var published in await catalog.ListRevisionsAsync(otherId))
                    if (CallsWorkflow(published.Revision.Definition, childId))
                        return new(WorkflowChildDiscardStatus.InUse, $"Version {published.Version} of workflow {otherId} is published with a call to {childId}, so it was not removed.");
            }
            await archive.ArchiveWorkflowAsync(childId, draft.Generation);
            return new(WorkflowChildDiscardStatus.Archived,
                $"Moved workflow {childId} to Deleted workflows. Its published version stays and you can restore it from there.");
        }
        catch (Exception exception)
        {
            return new(WorkflowChildDiscardStatus.Failed, $"Workflow {childId} could not be removed and was left as it is: {exception.Message}");
        }
    }

    /// <summary>True when any node of the definition, or of a pinned child embedded in it, calls <paramref name="workflowId"/>.</summary>
    public static bool CallsWorkflow(WorkflowDefinition definition, string workflowId) =>
        definition.Nodes.Values.Any(node => node.WorkflowCall is { } call &&
            (string.Equals(call.WorkflowId, workflowId, StringComparison.Ordinal) || CallsWorkflow(call.Definition, workflowId)));

    private async Task<(WorkflowDraft? Draft, PublishedWorkflowRevision? Published)> FindReusableAsync(string childId, string expectedHash)
    {
        try
        {
            var revisions = await catalog.ListRevisionsAsync(childId);
            if (revisions.FirstOrDefault(item => string.Equals(item.Revision.ContentHash, expectedHash, StringComparison.Ordinal)) is { } match)
                return (null, match);
            var draft = await catalog.GetDraftAsync(childId);
            return draft is not null && SameContent(draft.Definition, expectedHash) ? (draft, null) : (null, null);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    private static bool SameContent(WorkflowDefinition definition, string expectedHash)
    {
        try { return string.Equals(WorkflowJson.ComputeHash(WorkflowJson.Deserialize(WorkflowJson.Serialize(definition))), expectedHash, StringComparison.Ordinal); }
        catch (Exception) { return false; }
    }
}
