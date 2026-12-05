using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>The result of adding a make node to a function body: the new function and the generated node ID.</summary>
public sealed record FunctionObjectMakeAdded(GraphFunctionDefinition Function, string NodeId);

/// <summary>
/// Editing of <see cref="NodeTypes.ObjectMake"/> nodes inside a graph-function body (Decision 0082, "Make inside function bodies"). The function
/// counterpart of the make helpers in <see cref="GraphEditing"/>: pure, each operation returns a new function and throws
/// <see cref="ArgumentException"/> on a rejected edit. A body make declares scalar and <c>array&lt;scalar&gt;</c> fields only, so a nested object or a list
/// of objects is refused with <see cref="JsonObjectShapes.MakeFunctionCode"/> and every field is addressed by its single generated ID.
/// The shape a shaped function Output is checked against is the make shape itself: after changing the make, <see cref="GraphFunctionShapeEditing.SetOutputShapeFromSource"/>
/// copies <see cref="GraphFunctionShapeEditing.ConnectedShape"/> again.
/// </summary>
public static class GraphFunctionObjectMakeEditing
{
    /// <summary>Adds an unconnected make node declaring one generated required string field, or <paramref name="shape"/> when given (it must be a scalar-only make shape).</summary>
    public static FunctionObjectMakeAdded AddObjectMake(GraphFunctionDefinition function, JsonObjectShape? shape = null)
    {
        ArgumentNullException.ThrowIfNull(function);
        if (function.Nodes.Count >= GraphFunctionLimits.MaximumNodes) throw new ArgumentException($"The function graph is at its {GraphFunctionLimits.MaximumNodes}-node limit.", nameof(function));
        shape ??= new(JsonObjectShapeFieldEditing.Add([], nameof(shape)));
        RequireBodyShape(shape, nameof(shape));
        string id;
        do id = "object-make-" + Guid.NewGuid().ToString("N")[..12];
        while (function.Nodes.ContainsKey(id));
        return new(function with { Nodes = function.Nodes.Add(id, new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = shape }) }, id);
    }

    /// <summary>Appends one generated required string field (and so one input pin).</summary>
    public static GraphFunctionDefinition AddField(GraphFunctionDefinition function, string nodeId) =>
        WithFields(function, nodeId, fields => JsonObjectShapeFieldEditing.Add(fields, nameof(nodeId)));

    /// <summary>Removes a field and its pin. Refused while the pin is wired and while a get reads the field of the make output; removing the last field is refused (remove the node instead).</summary>
    public static GraphFunctionDefinition RemoveField(GraphFunctionDefinition function, string nodeId, string fieldId)
    {
        var (_, fields) = Make(function, nodeId);
        JsonObjectShapeFieldEditing.IndexOf(fields, fieldId);
        Guard(function, nodeId, fieldId, "removed");
        return WithFields(function, nodeId, level => JsonObjectShapeFieldEditing.Remove(level, fieldId));
    }

    /// <summary>Changes a field to a scalar type or to <c>array</c> of a scalar <paramref name="element"/>. Refused while the pin is wired or a get reads the field and its type would change; <c>object</c> is refused in a body.</summary>
    public static GraphFunctionDefinition SetFieldType(GraphFunctionDefinition function, string nodeId, string fieldId, string type, string? element = null)
    {
        var (_, fields) = Make(function, nodeId);
        var existing = fields[JsonObjectShapeFieldEditing.IndexOf(fields, fieldId)];
        JsonObjectShapeFieldEditing.RequireFieldType(type, element);
        if (type == JsonObjectShapes.ObjectFieldType) throw new ArgumentException(Unsupported, nameof(type));
        if (existing.Type != type || !string.Equals(existing.Element, element, StringComparison.Ordinal))
            Guard(function, nodeId, fieldId, "retyped");
        return WithFields(function, nodeId, level => JsonObjectShapeFieldEditing.SetType(level, fieldId, type, element));
    }

    /// <summary>Marks a field required or optional. Allowed while the pin is wired: it never invalidates a wire, and a required pin without a wire is the draftable <c>object.make.pin.missing</c> issue.</summary>
    public static GraphFunctionDefinition SetFieldRequired(GraphFunctionDefinition function, string nodeId, string fieldId, bool required) =>
        WithFields(function, nodeId, level => JsonObjectShapeFieldEditing.SetRequired(level, fieldId, required));

    /// <summary>Changes only the display name (the pin label); the field ID, the wires and the accepted values are untouched.</summary>
    public static GraphFunctionDefinition RenameField(GraphFunctionDefinition function, string nodeId, string fieldId, string name) =>
        WithFields(function, nodeId, level => JsonObjectShapeFieldEditing.Rename(level, fieldId, name));

    /// <summary>Moves one field up (-1) or down (+1). Order is display-only: pins and wires address fields by ID.</summary>
    public static GraphFunctionDefinition MoveField(GraphFunctionDefinition function, string nodeId, string fieldId, int direction) =>
        WithFields(function, nodeId, level => JsonObjectShapeFieldEditing.Move(level, fieldId, direction));

    private const string Unsupported = JsonObjectShapes.MakeFunctionCode + ": a function body can make only scalar and scalar-array fields; a nested object or a list of objects needs an element shape that function ports do not declare.";

    private static void RequireBodyShape(JsonObjectShape shape, string parameterName)
    {
        if (JsonObjectShapes.CheckMakeShape(shape) is { } problem) throw new ArgumentException(problem.Message, parameterName);
        if (shape.Fields.Any(field => JsonObjectShapes.IsObjectField(field) || JsonObjectShapes.IsObjectListField(field))) throw new ArgumentException(Unsupported, parameterName);
    }

    private static (NodeDefinition Node, ImmutableArray<JsonObjectFieldShape> Fields) Make(GraphFunctionDefinition function, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(function);
        if (!function.Nodes.TryGetValue(nodeId, out var node) || node is not { Type: NodeTypes.ObjectMake })
            throw new ArgumentException("Choose a Make object node in the function body.", nameof(nodeId));
        return (node, node.ObjectMake is { Fields.IsDefault: false } shape ? shape.Fields : []);
    }

    private static GraphFunctionDefinition WithFields(GraphFunctionDefinition function, string nodeId,
        Func<ImmutableArray<JsonObjectFieldShape>, ImmutableArray<JsonObjectFieldShape>> change)
    {
        var (node, fields) = Make(function, nodeId);
        var edited = change(fields);
        if (edited.IsEmpty) throw new ArgumentException("A make needs at least one field; remove the node instead.", nameof(nodeId));
        var shape = new JsonObjectShape(edited);
        RequireBodyShape(shape, nameof(nodeId));
        return function with { Nodes = function.Nodes.SetItem(nodeId, node with { ObjectMake = shape }) };
    }

    /// <summary>The name the author sees for a field (its display name, else its generated ID), so a refusal does not quote an ID nobody typed.</summary>
    private static string DisplayName(GraphFunctionDefinition function, string nodeId, string fieldId) =>
        function.Nodes[nodeId].ObjectMake?.Fields.FirstOrDefault(field => field.Id == fieldId)?.Name is { Length: > 0 } name && !string.IsNullOrWhiteSpace(name) ? name.Trim() : fieldId;

    /// <summary>The wire into the pin and the gets that read the field refuse a remove or a retype, exactly like the workflow make.</summary>
    private static void Guard(GraphFunctionDefinition function, string nodeId, string fieldId, string action)
    {
        if (function.Connections.Values.Any(edge => edge.Kind == "data" && edge.Target.NodeId == nodeId && edge.Target.PortId == fieldId))
            throw new ArgumentException($"Field '{DisplayName(function, nodeId, fieldId)}' cannot be {action} while a wire is connected to its pin; disconnect the pin first.", nameof(fieldId));
        var draft = new WorkflowDefinition(WorkflowSchemaVersions.PureGraphFunctions, "function-body", function.Nodes.Keys.First(), function.Nodes, function.Connections);
        JsonObjectShapeFieldEditing.RequireNoReaders(ObjectGetReaders.ForInput(draft, nodeId), [fieldId], action);
    }
}
