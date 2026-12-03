using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor;

/// <summary>
/// Which recorded events the run viewer attributes to a node of the root definition. Read-only playback helper.
/// A scope id is a slash path of call node ids and iterator frame pairs (<c>loop/3</c>, nested <c>outer/1/inner/2</c>);
/// a call's child run is scoped <c>[frame pairs/]call[/...]</c>. Segments are compared whole, never as string prefixes.
/// </summary>
internal static class RunEventAttribution
{
    /// <summary>
    /// The node's own events in the root definition (unscoped or in an iterator pass), plus, for a call node, every event of
    /// its child run. A child-workflow node that shares the id, and body nodes inside an iterator's passes, are not included.
    /// </summary>
    public static IEnumerable<ExecutionEvent> EventsForNode(WorkflowDefinition definition, IEnumerable<ExecutionEvent> events, string nodeId)
    {
        var isCall = definition.Nodes.GetValueOrDefault(nodeId)?.Type is NodeTypes.WorkflowCall or NodeTypes.WorkflowInterfaceCall;
        return events.Where(evt => evt.NodeId == nodeId && WorkflowWaitScope.IsRootScope(evt.ScopeId) ||
            isCall && IsWithinCall(evt.ScopeId, nodeId));
    }

    /// <summary>True when the scope is the child run of root call <paramref name="callNodeId"/> or a scope nested inside it.</summary>
    public static bool IsWithinCall(string? scopeId, string callNodeId)
    {
        if (string.IsNullOrEmpty(scopeId)) return false;
        var segments = scopeId.Split('/');
        for (var index = 0; index < segments.Length; index += 2)
        {
            if (segments[index] == callNodeId) return true;
            // Otherwise only a root iterator frame pair (name/number) may precede the call.
            if (index + 1 >= segments.Length || !IsPassNumber(segments[index + 1])) return false;
        }
        return false;
    }

    /// <summary>True when the scope is an iterator pass of the root definition: frame pairs only, no call segment.</summary>
    public static bool IsRootPassScope(string? scopeId) => !string.IsNullOrEmpty(scopeId) && WorkflowWaitScope.IsRootScope(scopeId);

    private static bool IsPassNumber(string segment) => segment.Length > 0 && segment.All(char.IsAsciiDigit);
}
