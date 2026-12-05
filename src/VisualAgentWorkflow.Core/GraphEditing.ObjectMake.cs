using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>The result of adding a make node: the new definition and the generated node ID.</summary>
public sealed record ObjectMakeAdded(WorkflowDefinition Definition, string NodeId);

/// <summary>
/// Editing of <see cref="NodeTypes.ObjectMake"/> nodes (Decision 0082, typed make). Pure like every <see cref="GraphEditing"/> operation: each helper
/// returns a new definition and throws <see cref="ArgumentException"/> on a rejected edit, so a host's undo and redo are snapshots of immutable
/// definitions. Field IDs are generated, never typed; they are the pin IDs. A make carries scalar, scalar-array, nested object (one level) and list-of-objects fields; an inner field is addressed by its id path, top-level ID first.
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
    public static WorkflowDefinition AddObjectMakeField(WorkflowDefinition definition, string nodeId) => AddObjectMakeField(definition, nodeId, []);

    /// <summary>
    /// Appends a generated required string field to the make itself (<paramref name="parentPath"/> empty) or to the nested object or list-of-objects
    /// field at the id path. Refused inside a field whose pin is wired (the source must keep matching) and while a get reads the items of a list.
    /// </summary>
    public static WorkflowDefinition AddObjectMakeField(WorkflowDefinition definition, string nodeId, ImmutableArray<string> parentPath)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        if (!parentPath.IsDefaultOrEmpty)
        {
            RequireNoInnerMakeWire(definition, nodeId, fields, parentPath, "extended", MakeEditKind.Structural);
            RequireNoMakeElementReaders(definition, nodeId, parentPath, "extended");
        }
        return WithMakeShape(definition, nodeId, node, JsonObjectShapeFieldEditing.EditAt(fields, parentPath.IsDefault ? [] : parentPath, level => JsonObjectShapeFieldEditing.Add(level, nameof(nodeId))));
    }

    /// <summary>
    /// Removes one field and its pin; removing the last field leaves the node unconfigured (an editable draft). Rejected while a wire is attached
    /// to the pin and while a get reads the field of the make output.
    /// </summary>
    public static WorkflowDefinition RemoveObjectMakeField(WorkflowDefinition definition, string nodeId, string fieldId) =>
        RemoveObjectMakeField(definition, nodeId, [fieldId]);

    /// <summary>
    /// Removes the field at an id path (top-level ID first). Rejected while the pin is wired (or, for an inner field, the pin of its top-level
    /// field), while a get reads the field or a field inside it, directly or through a For Each, and when it would leave a nested object empty.
    /// </summary>
    public static WorkflowDefinition RemoveObjectMakeField(WorkflowDefinition definition, string nodeId, ImmutableArray<string> fieldPath)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        JsonObjectShapeFieldEditing.Locate(fields, fieldPath);
        GuardMakeEdit(definition, nodeId, fields, fieldPath, "removed", MakeEditKind.Structural);
        return WithMakeShape(definition, nodeId, node, InMakeLevel(fields, fieldPath, (level, id) => JsonObjectShapeFieldEditing.Remove(level, id)));
    }

    /// <summary>
    /// Changes a field to a scalar type, to <c>array</c> with a scalar <paramref name="element"/>, or to <c>object</c> (a nested shape with one
    /// generated field; the pin becomes <c>json</c>). A list of objects is made by <see cref="SetObjectMakeFieldToObjectList"/>. Rejected while a
    /// wire is attached to the pin or a get reads the field and its type or element would change.
    /// </summary>
    public static WorkflowDefinition SetObjectMakeFieldType(WorkflowDefinition definition, string nodeId, string fieldId, string type, string? element = null) =>
        SetObjectMakeFieldType(definition, nodeId, [fieldId], type, element);

    public static WorkflowDefinition SetObjectMakeFieldType(WorkflowDefinition definition, string nodeId, ImmutableArray<string> fieldPath, string type, string? element = null)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        var existing = JsonObjectShapeFieldEditing.Locate(fields, fieldPath);
        JsonObjectShapeFieldEditing.RequireFieldType(type, element);
        if (existing.Type != type || !string.Equals(existing.Element, element, StringComparison.Ordinal) || existing.ElementShape is not null)
            GuardMakeEdit(definition, nodeId, fields, fieldPath, "retyped", MakeEditKind.Structural);
        return WithMakeShape(definition, nodeId, node, InMakeLevel(fields, fieldPath, (level, id) => JsonObjectShapeFieldEditing.SetType(level, id, type, element)));
    }

    /// <summary>
    /// Makes a top-level field an array of objects: <c>type: "array"</c> with an element shape of one generated field (the pin becomes
    /// <c>array&lt;json&gt;</c>; a field that already is one keeps its element shape). Rejected while a wire or a reader depends on the current type.
    /// </summary>
    public static WorkflowDefinition SetObjectMakeFieldToObjectList(WorkflowDefinition definition, string nodeId, string fieldId)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        ImmutableArray<string> fieldPath = [fieldId];
        var existing = JsonObjectShapeFieldEditing.Locate(fields, fieldPath);
        if (!JsonObjectShapes.IsObjectListField(existing)) GuardMakeEdit(definition, nodeId, fields, fieldPath, "retyped", MakeEditKind.Structural);
        return WithMakeShape(definition, nodeId, node, InMakeLevel(fields, fieldPath, (level, id) => JsonObjectShapeFieldEditing.SetObjectList(level, id)));
    }

    /// <summary>
    /// Gives a nested-object or list-of-objects field the shape of the source wired into its pin (the make-side counterpart of
    /// <see cref="SetOutputShapeFromSource"/>): field IDs are generated, so an author cannot type a shape that matches a source. An object pin takes
    /// <see cref="JsonObjectShapes.SourceShape(WorkflowDefinition, PortReference)"/>; a list pin takes the item shape of the wired Get. This is the one
    /// edit that changes the inner shape of a wired field, so it is refused while a get (or a For Each over one) reads the field.
    /// </summary>
    public static WorkflowDefinition SetObjectMakeFieldShapeFromSource(WorkflowDefinition definition, string nodeId, string fieldId)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        var existing = JsonObjectShapeFieldEditing.Locate(fields, [fieldId]);
        var isList = JsonObjectShapes.IsObjectListField(existing);
        if (!isList && !JsonObjectShapes.IsObjectField(existing))
            throw new ArgumentException($"Field '{fieldId}' is not a nested object or a list of objects, so it has no shape to copy.", nameof(fieldId));
        var edge = definition.Connections.Values.FirstOrDefault(candidate => candidate.Kind == "data" && candidate.Target.NodeId == nodeId && candidate.Target.PortId == fieldId)
            ?? throw new ArgumentException($"Connect a source to the pin of field '{fieldId}' first.", nameof(fieldId));
        JsonObjectShape copied = (isList
            ? definition.Nodes.TryGetValue(edge.Source.NodeId, out var source) && edge.Source.PortId == "out" ? source?.ObjectGet?.ItemShape : null
            : JsonObjectShapes.SourceShape(definition, edge.Source))
            ?? throw new ArgumentException(isList
                ? $"The pin of field '{fieldId}' needs a Get object field that carries an item shape; connect one first."
                : $"The pin of field '{fieldId}' needs a source that declares a shape (a shaped Input, a child Output or another Make object); connect one first.", nameof(fieldId));
        var readers = ObjectGetReaders.ForInput(definition, nodeId);
        JsonObjectShapeFieldEditing.RequireNoReaders(readers, [fieldId], "given the connected shape");
        JsonObjectShapeFieldEditing.RequireNoElementReaders(readers, [fieldId], "given the connected shape");
        return WithMakeShape(definition, nodeId, node, InMakeLevel(fields, [fieldId], (level, id) =>
            [.. level.Select(field => field.Id == id ? (isList ? field with { ElementShape = copied } : field with { Shape = copied }) : field)]));
    }

    /// <summary>
    /// Marks a field required or optional. Allowed on a top-level field while the pin is wired, like the same edit of a shaped Input: it never
    /// invalidates a wire, and a required pin without a wire is the draftable <c>object.make.pin.missing</c> issue. Inside a wired field it is refused.
    /// </summary>
    public static WorkflowDefinition SetObjectMakeFieldRequired(WorkflowDefinition definition, string nodeId, string fieldId, bool required) =>
        SetObjectMakeFieldRequired(definition, nodeId, [fieldId], required);

    public static WorkflowDefinition SetObjectMakeFieldRequired(WorkflowDefinition definition, string nodeId, ImmutableArray<string> fieldPath, bool required)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        JsonObjectShapeFieldEditing.Locate(fields, fieldPath);
        GuardMakeEdit(definition, nodeId, fields, fieldPath, "made " + (required ? "required" : "optional"), MakeEditKind.Required);
        return WithMakeShape(definition, nodeId, node, InMakeLevel(fields, fieldPath, (level, id) => JsonObjectShapeFieldEditing.SetRequired(level, id, required)));
    }

    /// <summary>Changes only the display name (the pin label); the field ID, the wires and the accepted values are untouched.</summary>
    public static WorkflowDefinition RenameObjectMakeField(WorkflowDefinition definition, string nodeId, string fieldId, string name) =>
        RenameObjectMakeField(definition, nodeId, [fieldId], name);

    public static WorkflowDefinition RenameObjectMakeField(WorkflowDefinition definition, string nodeId, ImmutableArray<string> fieldPath, string name)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        JsonObjectShapeFieldEditing.Locate(fields, fieldPath);
        GuardMakeEdit(definition, nodeId, fields, fieldPath, "renamed", MakeEditKind.Presentation);
        return WithMakeShape(definition, nodeId, node, InMakeLevel(fields, fieldPath, (level, id) => JsonObjectShapeFieldEditing.Rename(level, id, name)));
    }

    /// <summary>Moves one field up (-1) or down (+1). Order is display-only: pins, wires and values address fields by ID.</summary>
    public static WorkflowDefinition MoveObjectMakeField(WorkflowDefinition definition, string nodeId, string fieldId, int direction) =>
        MoveObjectMakeField(definition, nodeId, [fieldId], direction);

    public static WorkflowDefinition MoveObjectMakeField(WorkflowDefinition definition, string nodeId, ImmutableArray<string> fieldPath, int direction)
    {
        var (node, fields) = MakeFields(definition, nodeId);
        JsonObjectShapeFieldEditing.Locate(fields, fieldPath);
        // Reordering the top level never changes an element shape or a nested shape; reordering inside one does for a list.
        if (fieldPath.Length > 1) GuardMakeEdit(definition, nodeId, fields, fieldPath, "moved", MakeEditKind.Presentation);
        return WithMakeShape(definition, nodeId, node, InMakeLevel(fields, fieldPath, (level, id) => JsonObjectShapeFieldEditing.Move(level, id, direction)));
    }

    /// <summary>
    /// What an edit does to the things that depend on a field. <see cref="Structural"/> (add, remove, retype) and <see cref="Required"/> change what a
    /// source must provide; <see cref="Presentation"/> (rename, move) changes nothing a nested object's source is checked against, but a list's
    /// wired get carries a structurally equal copy of the whole element shape, names and order included.
    /// </summary>
    private enum MakeEditKind { Structural, Required, Presentation }

    /// <summary>The guards every make field edit shares: the wire into the pin and the gets that read the field, directly or through a For Each.</summary>
    private static void GuardMakeEdit(WorkflowDefinition definition, string nodeId, ImmutableArray<JsonObjectFieldShape> fields,
        ImmutableArray<string> fieldPath, string action, MakeEditKind kind)
    {
        if (fieldPath.Length == 1)
        {
            if (kind == MakeEditKind.Structural) RequireNoMakeWire(definition, nodeId, fieldPath[0], action);
        }
        else RequireNoInnerMakeWire(definition, nodeId, fields, fieldPath, action, kind);
        var readers = ObjectGetReaders.ForInput(definition, nodeId);
        if (kind == MakeEditKind.Structural) JsonObjectShapeFieldEditing.RequireNoReaders(readers, fieldPath, action);
        JsonObjectShapeFieldEditing.RequireNoElementReaders(readers, fieldPath, action);
    }

    private static void RequireNoMakeElementReaders(WorkflowDefinition definition, string nodeId, ImmutableArray<string> fieldPath, string action) =>
        JsonObjectShapeFieldEditing.RequireNoElementReaders(ObjectGetReaders.ForInput(definition, nodeId), fieldPath, action);

    private static void RequireNoInnerMakeWire(WorkflowDefinition definition, string nodeId, ImmutableArray<JsonObjectFieldShape> fields,
        ImmutableArray<string> fieldPath, string action, MakeEditKind kind)
    {
        var top = fields[JsonObjectShapeFieldEditing.IndexOf(fields, fieldPath[0])];
        if (kind == MakeEditKind.Presentation && !JsonObjectShapes.IsObjectListField(top)) return;
        if (!HasMakeWire(definition, nodeId, fieldPath[0])) return;
        throw new ArgumentException($"Field '{string.Join('.', fieldPath)}' cannot be {action} while a wire is connected to its pin '{fieldPath[0]}'; the source shape must keep matching, so disconnect the pin first.", nameof(fieldPath));
    }

    private static ImmutableArray<JsonObjectFieldShape> InMakeLevel(ImmutableArray<JsonObjectFieldShape> fields, ImmutableArray<string> fieldPath,
        Func<ImmutableArray<JsonObjectFieldShape>, string, ImmutableArray<JsonObjectFieldShape>> edit)
    {
        JsonObjectShapeFieldEditing.RequirePath(fieldPath);
        return JsonObjectShapeFieldEditing.EditAt(fields, fieldPath.RemoveAt(fieldPath.Length - 1), level => edit(level, fieldPath[^1]));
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

    private static bool HasMakeWire(WorkflowDefinition definition, string nodeId, string pinId) =>
        definition.Connections.Values.Any(edge => edge.Kind == "data" && edge.Target.NodeId == nodeId && edge.Target.PortId == pinId);

    private static void RequireNoMakeWire(WorkflowDefinition definition, string nodeId, string fieldId, string action)
    {
        if (HasMakeWire(definition, nodeId, fieldId))
            throw new ArgumentException($"Field '{fieldId}' cannot be {action} while a wire is connected to its pin; disconnect the pin first.", nameof(fieldId));
    }
}
