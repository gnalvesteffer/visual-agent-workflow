using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Blazor.Components;

/// <summary>
/// How the shared shape editors name and retype a shape field: a scalar, or a list (<c>type: "array"</c>) of one scalar element
/// (Decision 0082). One implementation serves the workflow Input editor, the function-port editor, the Output copy view and the summaries.
/// </summary>
public static class JsonObjectFieldKinds
{
    /// <summary>The kind value that selects a list field in the kind select.</summary>
    public const string List = JsonObjectShapes.ArrayFieldType;

    /// <summary>The kind value that selects a nested object field; offered at the top level only (depth is capped at 2).</summary>
    public const string Object = JsonObjectShapes.ObjectFieldType;

    /// <summary>The kind value that selects a list of objects (<c>type: "array"</c> with an element shape); offered at the top level of a workflow Input only (Decision 0082).</summary>
    public const string ObjectList = "objects";

    /// <summary>The kind a field is shown as in the kind select: <see cref="ObjectList"/> for a list of objects, otherwise its type.</summary>
    public static string KindOf(JsonObjectFieldShape field) => JsonObjectShapes.IsObjectListField(field) ? ObjectList : field.Type;

    /// <summary>The element a field becomes a list of when its kind is switched to a list without choosing one.</summary>
    public const string DefaultElement = WorkflowDataTypes.String;

    /// <summary>The scalar element types a list can hold, in picker order.</summary>
    public static readonly (string Value, string Label)[] ElementTypes =
        [(WorkflowDataTypes.String, "Text"), (WorkflowDataTypes.Integer, "Integer"), (WorkflowDataTypes.Number, "Number"), (WorkflowDataTypes.Boolean, "Boolean")];

    /// <summary>Plain-language type of a field for summaries: <c>integer</c>, <c>list of string</c> for an array field, <c>list of objects (2 fields)</c> or <c>object (3 fields)</c>.</summary>
    public static string Describe(JsonObjectFieldShape field) => field.Type switch
    {
        List when JsonObjectShapes.IsObjectListField(field) => field.ElementShape is { Fields.IsDefault: false } element
            ? $"list of objects ({element.Fields.Length} {(element.Fields.Length == 1 ? "field" : "fields")})" : "list of objects",
        List => $"list of {field.Element ?? "?"}",
        Object => field.Shape is { Fields.IsDefault: false } shape ? $"object ({shape.Fields.Length} {(shape.Fields.Length == 1 ? "field" : "fields")})" : "object",
        _ => field.Type
    };

    /// <summary>The type and element a kind-select change asks for: switching to a list keeps a valid element or starts at text; any scalar clears the element.</summary>
    public static (string Type, string? Element) ChangeKind(JsonObjectFieldShape field, string kind) =>
        kind == List ? (List, JsonObjectShapes.IsFieldType(field.Element) ? field.Element : DefaultElement) : (kind, null);

    /// <summary>The type and element an element-select change asks for on a list field.</summary>
    public static (string Type, string? Element) ChangeElement(string element) => (List, element);
}
