using System.Text.RegularExpressions;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor;

/// <summary>
/// Editor display text for a validator issue path. Core paths such as <c>nodes.break-0c66…</c> stay the stable
/// contract; the Problems panels show the node as the author sees it (label or kind name) and keep the raw path in a tooltip.
/// </summary>
public static partial class IssueLocation
{
    private const string NodesPrefix = "nodes.";

    public static string Describe(WorkflowDefinition definition, WorkflowLayout? layout, string path)
    {
        if (!path.StartsWith(NodesPrefix, StringComparison.Ordinal)) return path;
        var rest = path[NodesPrefix.Length..];
        var dot = rest.IndexOf('.');
        var id = dot < 0 ? rest : rest[..dot];
        if (definition.Nodes is null || !definition.Nodes.TryGetValue(id, out var node) || node is null) return path;
        var name = Name(id, node, layout);
        var siblings = definition.Nodes.Where(pair => pair.Value is not null && Name(pair.Key, pair.Value, layout) == name).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
        if (siblings.Length > 1) name = $"{name} {Array.IndexOf(siblings, id) + 1} of {siblings.Length}";
        return dot < 0 ? name : $"{name} · {Member(node, rest[(dot + 1)..])}";
    }

    private const string FunctionDefinitionPrefix = "graphFunction.definition.";

    /// <summary>
    /// The same display text for a graph-function validator path (<c>graphFunction.definition.nodes.&lt;id&gt;...</c>): the node by its label or kind name
    /// and a Make object pin by the field's display name. <paramref name="draft"/> is the function editor's node draft; any other path is returned unchanged.
    /// </summary>
    public static string DescribeFunctionIssue(WorkflowDefinition draft, WorkflowLayout? layout, string path) =>
        path.StartsWith(FunctionDefinitionPrefix + NodesPrefix, StringComparison.Ordinal) ? Describe(draft, layout, path[FunctionDefinitionPrefix.Length..]) : path;

    /// <summary>
    /// A validator message for a Make object pin quotes the generated field ID (<c>'field-1a2b'</c>); the author knows the field by its display name,
    /// so the quoted ID is replaced with it. Messages for any other path are returned unchanged.
    /// </summary>
    public static string DescribeFunctionIssueMessage(WorkflowDefinition draft, string path, string message)
    {
        const string nodes = FunctionDefinitionPrefix + NodesPrefix;
        if (!path.StartsWith(nodes, StringComparison.Ordinal)) return message;
        var parts = path[nodes.Length..].Split('.');
        if (parts.Length < 3 || parts[1] != "inputs" || draft.Nodes is null || !draft.Nodes.TryGetValue(parts[0], out var node) || node is null || node.Type != NodeTypes.ObjectMake) return message;
        return JsonObjectShapes.Find(node.ObjectMake, parts[2]) is { Name: { Length: > 0 } name } && !string.IsNullOrWhiteSpace(name)
            ? message.Replace($"'{parts[2]}'", $"'{name.Trim()}'", StringComparison.Ordinal) : message;
    }

    /// <summary>A Make object pin is keyed by a generated field ID; the author knows it by its display name.</summary>
    private static string Member(NodeDefinition node, string member) =>
        node.Type == NodeTypes.ObjectMake && member.StartsWith("inputs.", StringComparison.Ordinal) &&
        JsonObjectShapes.Find(node.ObjectMake, member["inputs.".Length..]) is { Name: { Length: > 0 } fieldName } && !string.IsNullOrWhiteSpace(fieldName)
            ? $"pin {fieldName.Trim()}" : member;

    private static string Name(string id, NodeDefinition node, WorkflowLayout? layout) =>
        layout?.Nodes.GetValueOrDefault(id)?.Label is { Length: > 0 } label && !string.IsNullOrWhiteSpace(label) ? label : WorkflowGraphCanvas.FriendlyName(node);

    /// <summary>
    /// Rewrites a graph-edit refusal message for display: <c>nodes.&lt;id&gt;</c> becomes the node's label or kind name and a
    /// leading validator code (<c>data.degree at </c>) is dropped. An id that is not in the definition (a refused new node)
    /// is reduced to its kind by removing the generated 32-hex suffix.
    /// </summary>
    public static string Humanize(string message, WorkflowDefinition definition, WorkflowLayout? layout)
    {
        var withoutCodes = CodeBeforeNodePath().Replace(message, "");
        return NodePath().Replace(withoutCodes, match =>
        {
            var token = match.Groups["tok"].Value.TrimEnd('.');
            var trailing = match.Groups["tok"].Value[token.Length..];
            var segments = token.Split('.');
            for (var count = segments.Length; count >= 1; count--)
            {
                var id = string.Join('.', segments.Take(count));
                if (definition.Nodes is not null && definition.Nodes.ContainsKey(id))
                    return Describe(definition, layout, NodesPrefix + token) + trailing;
            }
            var generated = Generated().Match(token);
            if (!generated.Success) return match.Value;
            var kind = generated.Groups["kind"].Value;
            if (kind.StartsWith("core.", StringComparison.Ordinal)) kind = kind["core.".Length..];
            kind = kind.Replace('-', ' ').Replace('.', ' ');
            kind = char.ToUpperInvariant(kind[0]) + kind[1..];
            var rest = generated.Groups["rest"].Value;
            return (rest.Length > 0 ? $"{kind} · {rest.TrimStart('.')}" : kind) + trailing;
        });
    }

    [GeneratedRegex(@"\b[a-z][a-z0-9-]*(?:\.[a-z0-9-]+)+ at (?=nodes\.)")]
    private static partial Regex CodeBeforeNodePath();

    [GeneratedRegex(@"nodes\.(?<tok>[A-Za-z0-9_\-.]+)")]
    private static partial Regex NodePath();

    [GeneratedRegex(@"^(?<kind>[A-Za-z0-9_.\-]*?)-[0-9a-f]{32}(?<rest>\..*)?$")]
    private static partial Regex Generated();
}
