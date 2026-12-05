using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>The result of adding a make node: the new definition and the generated node ID.</summary>
public sealed record ObjectMakeAdded(WorkflowDefinition Definition, string NodeId);

/// <summary>
/// Editing of <see cref="NodeTypes.ObjectMake"/> nodes (Decision 0082, typed make). Pure like every <see cref="GraphEditing"/> operation: each helper
/// returns a new definition and throws <see cref="ArgumentException"/> on a rejected edit, so a host's undo and redo are snapshots of immutable
/// definitions. Field IDs are generated, never typed; they are the pin IDs. A make carries top-level scalar and scalar-array fields only.
/// </summary>
public static partial class GraphEditing
{
    /// <summary>
    /// Adds an unconnected make node. Without a <paramref name="shape"/> it declares one generated required string field; a given shape must be one
    /// a make can assemble. The node is an editable draft until every required pin has a wire.
    /// </summary>
    public static ObjectMakeAdded AddObjectMake(WorkflowDefinition definition, JsonObjectShape? shape = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph)
            throw new ArgumentException("A Make object node belongs to a schema 2.0 workflow.", nameof(definition));
        shape ??= new(JsonObjectShapeFieldEditing.Add([], nameof(shape)));
        if (JsonObjectShapes.CheckMakeShape(shape) is { } problem) throw new ArgumentException(problem.Message, nameof(shape));
        var added = AddUnconnectedNode(definition, new(NodeTypes.ObjectMake, "1.0.0") { ObjectMake = shape });
        return new(added, added.Nodes.Keys.Except(definition.Nodes.Keys, StringComparer.Ordinal).Single());
    }

    /// <summary>Appends one generated required string field (and so one input pin) to a make node.</summary>
    public static WorkflowDefinition AddObjectMakeField(WorkflowDefinition definition, string nodeId)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        return WithMakeShape(definition, nodeId, node, JsonObjectShapeFieldEditing.Add(fields, nameof(nodeId)));
    }

    /// <summary>
    /// Removes one field and its pin; removing the last field leaves the node unconfigured (an editable draft). Rejected while a wire is attached
    /// to the pin and while a get reads the field of the make output.
    /// </summary>
    public static WorkflowDefinition RemoveObjectMakeField(WorkflowDefinition definition, string nodeId, string fieldId)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        JsonObjectShapeFieldEditing.IndexOf(fields, fieldId);
        RequireNoMakeWire(definition, nodeId, fieldId, "removed");
        JsonObjectShapeFieldEditing.RequireNoReaders(ObjectGetReaders.ForInput(definition, nodeId), [fieldId], "removed");
        return WithMakeShape(definition, nodeId, node, JsonObjectShapeFieldEditing.Remove(fields, fieldId));
    }

    /// <summary>
    /// Changes a field to a scalar type or to <c>array</c> with a scalar <paramref name="element"/>; the pin takes the new wire type. Rejected while
    /// a wire is attached to the pin or a get reads the field and its type or element would change. A nested object is never a make field.
    /// </summary>
    public static WorkflowDefinition SetObjectMakeFieldType(WorkflowDefinition definition, string nodeId, string fieldId, string type, string? element = null)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        var existing = fields[JsonObjectShapeFieldEditing.IndexOf(fields, fieldId)];
        if (type == JsonObjectShapes.ObjectFieldType)
            throw new ArgumentException("A make assembles scalar and scalar-array fields only; nested objects are not supported.", nameof(type));
        JsonObjectShapeFieldEditing.RequireFieldType(type, element);
        if (existing.Type != type || !string.Equals(existing.Element, element, StringComparison.Ordinal))
        {
            RequireNoMakeWire(definition, nodeId, fieldId, "retyped");
            JsonObjectShapeFieldEditing.RequireNoReaders(ObjectGetReaders.ForInput(definition, nodeId), [fieldId], "retyped");
        }
        return WithMakeShape(definition, nodeId, node, JsonObjectShapeFieldEditing.SetType(fields, fieldId, type, element));
    }

    /// <summary>
    /// Marks a field required or optional. Allowed while the pin is wired, like the same edit of a shaped Input: it never invalidates a wire, and a
    /// required pin without a wire is the draftable <c>object.make.pin.missing</c> issue.
    /// </summary>
    public static WorkflowDefinition SetObjectMakeFieldRequired(WorkflowDefinition definition, string nodeId, string fieldId, bool required)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        return WithMakeShape(definition, nodeId, node, JsonObjectShapeFieldEditing.SetRequired(fields, fieldId, required));
    }

    /// <summary>Changes only the display name (the pin label); the field ID, the wires and the accepted values are untouched.</summary>
    public static WorkflowDefinition RenameObjectMakeField(WorkflowDefinition definition, string nodeId, string fieldId, string name)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        return WithMakeShape(definition, nodeId, node, JsonObjectShapeFieldEditing.Rename(fields, fieldId, name));
    }

    /// <summary>Moves one field up (-1) or down (+1). Order is display-only: pins, wires and values address fields by ID.</summary>
    public static WorkflowDefinition MoveObjectMakeField(WorkflowDefinition definition, string nodeId, string fieldId, int direction)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        return WithMakeShape(definition, nodeId, node, JsonObjectShapeFieldEditing.Move(fields, fieldId, direction));
    }

    private static (NodeDefinition Node, ImmutableArray<JsonObjectFieldShape> Fields) MakeFields(WorkflowDefinition definition, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph ||
            !definition.Nodes.TryGetValue(nodeId, out var node) || node is not { Type: NodeTypes.ObjectMake })
            throw new ArgumentException("Choose a Make object node in a schema 2.0 workflow.", nameof(nodeId));
        return (node, node.ObjectMake is { Fields.IsDefault: false } shape ? shape.Fields : []);
    }

    private static WorkflowDefinition WithMakeShape(WorkflowDefinition definition, string nodeId, NodeDefinition node, ImmutableArray<JsonObjectFieldShape> fields)
    {
        JsonObjectShape? shape = fields.IsEmpty ? null : new(fields);
        if (shape is not null && JsonObjectShapes.CheckMakeShape(shape) is { } problem) throw new ArgumentException(problem.Message, nameof(fields));
        return ReplaceNode(definition, nodeId, node with { ObjectMake = shape });
    }

    private static void RequireNoMakeWire(WorkflowDefinition definition, string nodeId, string fieldId, string action)
    {
        if (definition.Connections.Values.Any(edge => edge.Kind == "data" && edge.Target.NodeId == nodeId && edge.Target.PortId == fieldId))
            throw new ArgumentException($"Field '{fieldId}' cannot be {action} while a wire is connected to its pin; disconnect the pin first.", nameof(fieldId));
    }
}
