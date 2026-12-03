using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor;

/// <summary>
/// Read-only playback text for For each and Loop passes, derived only from recorded events (Decision 0070).
/// A pass scope is <c>iteratorId/N</c> with N the one-based item or pass number. Nothing here infers a route or a value.
/// </summary>
internal static class IteratorPlayback
{
    /// <summary>Execution nodes between an iterator's <c>body</c> output and its <c>feedback</c> input, including nested iterators.</summary>
    public static ImmutableHashSet<string> BodyNodeIds(WorkflowDefinition definition, string iteratorId)
    {
        var edges = definition.ExecutionConnections?.Values.ToArray() ?? [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(edges.Where(edge => edge.Source.NodeId == iteratorId && edge.Source.PortId == "body").Select(edge => edge.Target.NodeId));
        while (queue.TryDequeue(out var id))
        {
            if (id == iteratorId || !seen.Add(id)) continue;
            foreach (var edge in edges.Where(edge => edge.Source.NodeId == id)) queue.Enqueue(edge.Target.NodeId);
        }
        return [.. seen];
    }

    /// <summary>
    /// "Item 2" (For each) or "Pass 2" (Loop) when <paramref name="evt"/> was recorded in a pass of an iterator whose body owns its node.
    /// The continuation after a For each is recorded in the iterator's parent scope (the root, for a top-level one), not in a pass scope, and is not body work either way, so it gets no label.
    /// </summary>
    public static string? PassLabel(WorkflowDefinition definition, ExecutionEvent evt)
    {
        if (evt.NodeId is null || string.IsNullOrEmpty(evt.ScopeId)) return null;
        var segments = evt.ScopeId.Split('/');
        if (segments.Length < 2 || segments.Length % 2 != 0 ||
            !int.TryParse(segments[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return null;
        var iteratorId = segments[^2];
        if (definition.Nodes.GetValueOrDefault(iteratorId)?.Type is not (NodeTypes.ForEach or NodeTypes.Loop) ||
            !BodyNodeIds(definition, iteratorId).Contains(evt.NodeId)) return null;
        return definition.Nodes[iteratorId].Type == NodeTypes.ForEach ? $"Item {number}" : $"Pass {number}";
    }

    /// <summary>Where a For each stands at this playback position: the item in progress, or why it stopped.</summary>
    public static string? ForEachProgress(IReadOnlyList<ExecutionEvent> events, string nodeId)
    {
        var activity = events.LastOrDefault(evt => evt.NodeId == nodeId &&
            evt.Kind is ExecutionEventKinds.LoopIterationStarted or ExecutionEventKinds.LoopIterationCompleted or ExecutionEventKinds.LoopStopped);
        if (activity is null) return null;
        var total = events.LastOrDefault(evt => evt.NodeId == nodeId && evt.Kind == ExecutionEventKinds.LoopIterationStarted) is { } started
            ? Read(started, "maximumIterations") : null;
        var iteration = Read(activity, "iteration") ?? Read(activity, "iterations");
        var reason = ReadText(activity, "reason");
        return activity.Kind switch
        {
            ExecutionEventKinds.LoopIterationStarted when iteration is { } n && total is { } count => $"Item {n} of {count} · index {n - 1}",
            ExecutionEventKinds.LoopIterationStarted when iteration is { } n => $"Item {n} · index {n - 1}",
            ExecutionEventKinds.LoopIterationCompleted when iteration is { } n && total is { } count => $"Finished item {n} of {count}",
            ExecutionEventKinds.LoopIterationCompleted when iteration is { } n => $"Finished item {n}",
            ExecutionEventKinds.LoopStopped when reason == "array-exhausted" && iteration is { } n => $"All {n} item{(n == 1 ? "" : "s")} processed",
            ExecutionEventKinds.LoopStopped when reason == "break" && iteration is { } n => $"Stopped early by Break after item {n}",
            _ => null
        };
    }

    private static int? Read(ExecutionEvent evt, string name)
    {
        try
        {
            using var data = JsonDocument.Parse(evt.Data ?? "{}");
            return data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? ReadText(ExecutionEvent evt, string name)
    {
        try
        {
            using var data = JsonDocument.Parse(evt.Data ?? "{}");
            return data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
