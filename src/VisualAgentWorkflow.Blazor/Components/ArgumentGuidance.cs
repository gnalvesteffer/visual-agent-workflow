using System.Text.RegularExpressions;

namespace VisualAgentWorkflow.Blazor.Components;

/// <summary>
/// <see cref="ArgumentException.Message"/> ends with " (Parameter 'name')", a C# argument name that is not author
/// guidance. Editors that show a Core refusal to the author show it without that suffix.
/// </summary>
internal static partial class ArgumentGuidance
{
    public static string Of(ArgumentException exception) => WithoutParameterSuffix(exception.Message);

    public static string WithoutParameterSuffix(string message) => ParameterSuffix().Replace(message, "");

    [GeneratedRegex(@" \(Parameter '[^']*'\)$")]
    private static partial Regex ParameterSuffix();
}
