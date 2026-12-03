using Microsoft.Extensions.Configuration;

namespace VisualAgentWorkflow.Studio;

/// <summary>
/// Host-level editor options. Read only from operator configuration, never from workflow content or the browser.
/// </summary>
/// <param name="AllowIteratorAuthoring">
/// Whether Studio offers creating For each and Break (<c>WorkflowStudio:AllowIteratorAuthoring</c>, environment
/// <c>WorkflowStudio__AllowIteratorAuthoring</c>). Default on since the 2026-12-03 public gate (Decision 0070); set it to
/// <c>false</c> to switch creation off. Existing iterator nodes work regardless.
/// </param>
public sealed record StudioEditorOptions(bool AllowIteratorAuthoring)
{
    public const string AllowIteratorAuthoringKey = "WorkflowStudio:AllowIteratorAuthoring";

    /// <summary>An unparseable value throws rather than silently enabling or hiding creation.</summary>
    public static StudioEditorOptions FromConfiguration(IConfiguration configuration) =>
        new(configuration.GetValue(AllowIteratorAuthoringKey, true));
}
