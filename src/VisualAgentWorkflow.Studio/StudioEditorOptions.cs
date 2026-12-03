using Microsoft.Extensions.Configuration;

namespace VisualAgentWorkflow.Studio;

/// <summary>
/// Host-level editor options. Read only from operator configuration, never from workflow content or the browser.
/// </summary>
/// <param name="AllowIteratorAuthoring">
/// Preview gate for creating For each and Break (<c>WorkflowStudio:AllowIteratorAuthoring</c>, environment
/// <c>WorkflowStudio__AllowIteratorAuthoring</c>). Default off; existing iterator nodes work regardless.
/// </param>
public sealed record StudioEditorOptions(bool AllowIteratorAuthoring)
{
    public const string AllowIteratorAuthoringKey = "WorkflowStudio:AllowIteratorAuthoring";

    /// <summary>An unparseable value throws rather than silently enabling or hiding the preview.</summary>
    public static StudioEditorOptions FromConfiguration(IConfiguration configuration) =>
        new(configuration.GetValue<bool>(AllowIteratorAuthoringKey));
}
