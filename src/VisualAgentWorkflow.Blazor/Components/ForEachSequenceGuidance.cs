using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

/// <summary>
/// Author-facing wording for the inline For Each Sequence (Decision 0070, increment 3): the honest limits next to the Studio toggle and the
/// recovery guidance for each validator code that can appear as a Problems row. The workflow definition owns the marker; this only describes it.
/// </summary>
internal static class ForEachSequenceGuidance
{
    public const string UnsupportedCode = "foreach.sequence.unsupported";

    public const string ToggleLimits =
        "Experimental. The body's one Sequence runs for every item and all of its outputs finish before the next item starts. " +
        "Limits: one linear Sequence of 2 to 4 outputs; each output may only hold an Agent (no tools), Reverse or Uppercase node; " +
        "the host must set an abandon grace (Studio: WorkflowStudio:SequenceAbandonGrace) or a run is refused; " +
        "no pause, step or breakpoints; no checkpoint, resume or pinned child workflow. " +
        "An output still running when the grace ends is abandoned: its outcome is unknown, so read reconciliation, not run status.";

    /// <summary>Whether an issue row is one of the marker-related codes that this guidance covers.</summary>
    public static bool Covers(string code) => code is "foreach.sequence.shape" or "foreach.sequence.route" or "foreach.sequence.budget" or "foreach.sequence.entry";

    /// <summary>What to do about a marker-related issue, or <c>null</c> for any other code.</summary>
    public static string? Recovery(string code) => code switch
    {
        "foreach.sequence.shape" =>
            "A per-item Sequence is one linear Sequence of 2 to 4 outputs inside a single For each, with nothing else in its body. Remove the extra iterator, Sequence or body node, " +
            "or keep Run a Sequence once per item off and use Extract to child workflow to run the per-item work in a pinned child instead.",
        "foreach.sequence.route" =>
            "Each Sequence output may only hold an Agent without tools, Reverse or Uppercase. Replace the other node, remove the Agent's tools, " +
            "or keep Run a Sequence once per item off and use Extract to child workflow to keep MCP, Wait or approval work in a pinned child.",
        "foreach.sequence.budget" =>
            "The array bound times (1 + outputs) is above the run's body-pass pool. Use fewer Sequence outputs, or keep Run a Sequence once per item off and extract the per-item work to a child workflow, which draws from its own pool.",
        "foreach.sequence.entry" =>
            "This host does not allow the run. Set a nonzero abandon grace (Studio: WorkflowStudio:SequenceAbandonGrace, in seconds) and run normally: pause, step, breakpoints, checkpoint, resume and child workflows are not supported for a per-item Sequence.",
        _ => null
    };

    /// <summary>The For Each node an issue path such as <c>nodes.each.forEach</c> or <c>nodes.step.agent.tools</c> belongs to, when the issue sits on a node.</summary>
    public static string? NodeIdOf(string issuePath) =>
        issuePath.StartsWith("nodes.", StringComparison.Ordinal) ? issuePath["nodes.".Length..].Split('.')[0] : null;
}
