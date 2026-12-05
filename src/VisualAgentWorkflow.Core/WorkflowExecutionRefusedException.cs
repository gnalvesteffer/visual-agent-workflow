namespace VisualAgentWorkflow.Core;

/// <summary>
/// A run entry or run control refused a definition by a named rule (<c>foreach.sequence.entry</c>, <c>foreach.sequence.control</c>) before
/// anything was admitted or written. It is an <see cref="ArgumentException"/> so existing handlers still catch it, and it carries the
/// actionable <see cref="Issue"/> so a host can show the message instead of a generic invalid-definition error.
/// </summary>
public sealed class WorkflowExecutionRefusedException(ValidationIssue issue, string? paramName = null)
    : ArgumentException($"{issue.Code} at {issue.Path}: {issue.Message}")
{
    public ValidationIssue Issue { get; } = issue;

    /// <summary>The refused argument; kept out of <see cref="Exception.Message"/> so the text stays a clean, displayable sentence.</summary>
    public string? RefusedArgument { get; } = paramName;
}
