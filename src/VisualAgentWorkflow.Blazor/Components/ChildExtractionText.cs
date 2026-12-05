using System.Text.RegularExpressions;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

/// <summary>Plain-language text for the extract-to-child dialog (Decision 0070). The stable code stays as secondary detail.</summary>
public static partial class ChildExtractionText
{
    public const string ConsentFormat =
        "Creates and publishes workflow {0} (version 1) and replaces {1} nodes with a call to it. Undo restores this graph and offers to delete the unused workflow; if you skip that, the published workflow remains and can be deleted from Deleted workflows.";

    public const string FolderProjectUnavailable =
        "Extract to child workflow is not available here. A call must pin an immutable published revision, and this editor has no workflow catalog to publish the child into (folder projects keep draft source files only, with no revisions). In Studio, use Download source snapshot on Projects, choose Import as new project, and extract in that catalog project.";

    public const string ToolPermissions =
        "Agents inside the child use the same tool permissions as this workflow.";

    /// <summary>The confirmation for moving an unused extracted child to Deleted workflows; reversible, so it says how to get it back.</summary>
    public static string DiscardConsent(string childId) =>
        $"Move workflow {childId} to Deleted workflows? Nothing is destroyed: its published version and history are kept and you can restore it from Deleted workflows. If you redo the extraction, the call still works because it embeds that version.";

    public static string Packing(int count) =>
        $"The routes read {count} outside values, so the child takes one object input. This workflow gets a Make object node named Pack inputs that fills it, and the child reads each field back.";

    public static string Consent(string childId, int nodeCount) => string.Format(System.Globalization.CultureInfo.InvariantCulture, ConsentFormat, childId, nodeCount);

    /// <summary>One actionable sentence for every planner and flow refusal code; unknown codes fall back to the diagnostic's own message.</summary>
    public static string Plain(WorkflowChildExtractionDiagnostic diagnostic) => diagnostic.Code switch
    {
        WorkflowChildExtractionFlowCodes.NoRegion =>
            "Only a Sequence inside a For each body can be extracted. Select a Sequence node that sits between a For each's body pin and its return pin.",
        WorkflowChildExtractionCodes.NotRegion =>
            "The Sequence and its routes do not form one path. The loop body must enter the Sequence once, and every route must start at a Sequence output and end at the For each's return pin without branching or merging.",
        WorkflowChildExtractionCodes.RouteLeavesRegion =>
            "A route from the Sequence does not return to the For each. Connect the end of every route to the For each's return pin, give every Sequence output exactly one route, and remove paths that continue elsewhere.",
        WorkflowChildExtractionCodes.UnsupportedNode =>
            "A node on the routes cannot move into a child workflow (for example Break, Wait, Condition, Branch, Merge, Fork or another loop). Move it before or after the Sequence, or remove it.",
        WorkflowChildExtractionCodes.VariableAccess =>
            "A node on the routes reads or writes a workflow variable. Variables are not shared with a called workflow; pass the value in through the Sequence's input instead.",
        WorkflowChildExtractionCodes.ShapedJson =>
            "A route passes a JSON object with a declared shape into or out of the Sequence. Children carry plain text or JSON only; remove the shape or convert the value first.",
        WorkflowChildExtractionCodes.MultipleExits =>
            "The routes send more than one value to the rest of the graph, but a child workflow returns exactly one value. Keep a single result wire.",
        WorkflowChildExtractionCodes.CrossingType =>
            "A route reads a value that is not text or JSON (for example the item position). A child workflow takes text or JSON only; convert the value to text first or read the item itself.",
        WorkflowChildExtractionCodes.MultipleCrossingInputs =>
            "The routes read several values from outside the Sequence, and they cannot all be packed into the child's one object input. Only text, whole numbers, numbers and true/false values pack, up to 32 of them; convert a JSON or list value to text first, or read fewer values.",
        WorkflowChildExtractionCodes.ChildId =>
            "Choose a child workflow ID of up to 128 letters, digits, dots, dashes or underscores that starts with a letter or digit and is not this workflow's own ID.",
        WorkflowChildExtractionCodes.Limit =>
            "The extracted region is too large: a workflow holds at most 256 nodes and a call maps at most 64 parameters.",
        WorkflowChildExtractionCodes.ChildInvalid =>
            "The extracted child would not be a valid workflow. Fix the problems listed under details first.",
        WorkflowChildExtractionCodes.BindParentInvalid =>
            "This workflow has other problems that would remain after the extraction. Fix them in the Problems list first, then try again.",
        WorkflowChildExtractionCodes.BindHash or WorkflowChildExtractionCodes.BindBoundary =>
            "The published child does not match the plan, so the graph was not changed. Close the dialog and try again.",
        _ => diagnostic.Message
    };

    /// <summary>The diagnostic's own message with node ids replaced by the names the author sees and generated id suffixes removed.</summary>
    public static string Detail(WorkflowChildExtractionDiagnostic diagnostic, WorkflowDefinition definition, WorkflowLayout? layout) =>
        Humanize(diagnostic.Message, definition, layout);

    public static string Humanize(string text, WorkflowDefinition definition, WorkflowLayout? layout)
    {
        foreach (var id in definition.Nodes.Keys.OrderByDescending(id => id.Length))
            text = text.Replace($"'{id}'", $"'{IssueLocation.Describe(definition, layout, "nodes." + id)}'", StringComparison.Ordinal);
        text = IssueLocation.Humanize(text, definition, layout);
        return GeneratedSuffix().Replace(text, "");
    }

    [GeneratedRegex("-[0-9a-f]{32}\\b")]
    private static partial Regex GeneratedSuffix();
}
