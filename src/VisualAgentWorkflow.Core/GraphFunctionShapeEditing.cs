using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>
/// Field-list edits shared by the node-based (workflow Input) and port-based (graph-function port) shape editors. Pure: each
/// operation returns a new list and throws <see cref="ArgumentException"/> on a rejected edit, exactly like <see cref="GraphEditing"/>.
/// </summary>
internal static class JsonObjectShapeFieldEditing
{
    public static ImmutableArray<JsonObjectFieldShape> Add(ImmutableArray<JsonObjectFieldShape> fields, string parameterName)
    {
        if (fields.Length >= JsonObjectShapeLimits.MaximumFields)
            throw new ArgumentException($"A JSON object shape can declare at most {JsonObjectShapeLimits.MaximumFields} fields.", parameterName);
        var fieldId = NewFieldId(fields.Select(field => field.Id));
        return fields.Add(new(fieldId, $"Field {fields.Length + 1}", WorkflowDataTypes.String, true));
    }

    /// <summary>The one generator of field IDs: random, never typed, and never one of <paramref name="taken"/> (the siblings, and for a template insert the IDs it replaces).</summary>
    public static string NewFieldId(IEnumerable<string> taken)
    {
        var avoid = taken as ISet<string> ?? taken.ToHashSet(StringComparer.Ordinal);
        string fieldId;
        do fieldId = "field-" + Guid.NewGuid().ToString("N")[..8];
        while (avoid.Contains(fieldId));
        return fieldId;
    }

    public static ImmutableArray<JsonObjectFieldShape> Remove(ImmutableArray<JsonObjectFieldShape> fields, string fieldId) =>
        fields.RemoveAt(IndexOf(fields, fieldId));

    public static ImmutableArray<JsonObjectFieldShape> Move(ImmutableArray<JsonObjectFieldShape> fields, string fieldId, int direction)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        var index = IndexOf(fields, fieldId);
        var destination = index + direction;
        if (destination < 0 || destination >= fields.Length) throw new ArgumentException("The field cannot move past the start or end of the shape.", nameof(direction));
        return fields.RemoveAt(index).Insert(destination, fields[index]);
    }

    public static ImmutableArray<JsonObjectFieldShape> Rename(ImmutableArray<JsonObjectFieldShape> fields, string fieldId, string name)
    {
        var index = IndexOf(fields, fieldId);
        return fields.SetItem(index, fields[index] with { Name = name?.Trim() ?? string.Empty });
    }

    /// <summary>
    /// Sets a scalar type (no element), <c>array</c> with its scalar element, or <c>object</c>. The element is cleared on a scalar, and the
    /// nested shape is kept on an object that stays an object, created with one generated field on a new object, and dropped otherwise.
    /// </summary>
    public static ImmutableArray<JsonObjectFieldShape> SetType(ImmutableArray<JsonObjectFieldShape> fields, string fieldId, string type, string? element = null)
    {
        var index = IndexOf(fields, fieldId);
        RequireFieldType(type, element);
        var existing = fields[index];
        var shape = type != JsonObjectShapes.ObjectFieldType ? null
            : existing.Type == JsonObjectShapes.ObjectFieldType && existing.Shape is not null ? existing.Shape : new JsonObjectShape(Add([], nameof(fieldId)));
        return fields.SetItem(index, existing with { Type = type, Element = element, Shape = shape, ElementShape = null });
    }

    /// <summary>
    /// Makes the field an array of objects: <c>type: "array"</c> with an element shape holding one generated field, no scalar element and no
    /// object shape. Valid only at the top level; keeps the element shape of a field that already is one.
    /// </summary>
    public static ImmutableArray<JsonObjectFieldShape> SetObjectList(ImmutableArray<JsonObjectFieldShape> fields, string fieldId)
    {
        var index = IndexOf(fields, fieldId);
        var existing = fields[index];
        var elementShape = JsonObjectShapes.IsObjectListField(existing) ? existing.ElementShape! : new JsonObjectShape(Add([], nameof(fieldId)));
        return fields.SetItem(index, existing with { Type = JsonObjectShapes.ArrayFieldType, Element = null, Shape = null, ElementShape = elementShape });
    }

    public static void RequireFieldType(string type, string? element)
    {
        if (type == JsonObjectShapes.ArrayFieldType)
        {
            if (!JsonObjectShapes.IsFieldType(element)) throw new ArgumentException("An array field needs an element type: string, integer, number or boolean.", nameof(element));
        }
        else if (type == JsonObjectShapes.ObjectFieldType)
        {
            if (element is not null) throw new ArgumentException("Only an array field has an element type.", nameof(element));
        }
        else if (!JsonObjectShapes.IsFieldType(type)) throw new ArgumentException("Choose string, integer, number, boolean, array or object.", nameof(type));
        else if (element is not null) throw new ArgumentException("Only an array field has an element type.", nameof(element));
    }

    public static ImmutableArray<JsonObjectFieldShape> SetRequired(ImmutableArray<JsonObjectFieldShape> fields, string fieldId, bool required)
    {
        var index = IndexOf(fields, fieldId);
        return fields.SetItem(index, fields[index] with { Required = required });
    }

    public static int IndexOf(ImmutableArray<JsonObjectFieldShape> fields, string fieldId)
    {
        var index = fields.Select((field, position) => (field, position)).FirstOrDefault(pair => pair.field.Id == fieldId, (null!, -1)).position;
        return index >= 0 ? index : throw new ArgumentException($"The shape declares no field '{fieldId}'.", nameof(fieldId));
    }

    /// <summary>The field at an id path (top-level id first), or an <see cref="ArgumentException"/> naming the first id that does not resolve.</summary>
    public static JsonObjectFieldShape Locate(ImmutableArray<JsonObjectFieldShape> fields, ImmutableArray<string> fieldPath, bool intoElements = true)
    {
        RequirePath(fieldPath);
        var current = fields;
        for (var level = 0; ; level++)
        {
            var field = current[IndexOf(current, fieldPath[level])];
            if (level == fieldPath.Length - 1) return field;
            // An id path steps into a nested object's shape and, for editing, into an array of objects' element shape (ids are unique per level).
            var inner = field is { Type: JsonObjectShapes.ObjectFieldType, Shape: { Fields.IsDefault: false } nested } ? nested
                : intoElements && JsonObjectShapes.IsObjectListField(field) && field.ElementShape is { Fields.IsDefault: false } element ? element : null;
            if (inner is null)
                throw new ArgumentException(JsonObjectShapes.IsObjectListField(field)
                    ? $"Field '{string.Join('.', fieldPath.Take(level + 1))}' is an array of objects; read it, iterate it with For Each and read the item instead of addressing its fields."
                    : $"Field '{string.Join('.', fieldPath.Take(level + 1))}' is not an object, so it has no nested fields.", nameof(fieldPath));
            current = inner.Fields;
        }
    }

    /// <summary>Applies <paramref name="change"/> to the field list of the object at <paramref name="parentPath"/> (empty for the top level), rebuilding each ancestor.</summary>
    public static ImmutableArray<JsonObjectFieldShape> EditAt(ImmutableArray<JsonObjectFieldShape> fields, ImmutableArray<string> parentPath,
        Func<ImmutableArray<JsonObjectFieldShape>, ImmutableArray<JsonObjectFieldShape>> change, int level = 0)
    {
        if (level == parentPath.Length) return change(fields);
        var index = IndexOf(fields, parentPath[level]);
        var parent = fields[index];
        var isList = JsonObjectShapes.IsObjectListField(parent) && parent.ElementShape is { Fields.IsDefault: false };
        if (!(parent is { Type: JsonObjectShapes.ObjectFieldType, Shape: { Fields.IsDefault: false } }) && !isList)
            throw new ArgumentException($"Field '{string.Join('.', parentPath.Take(level + 1))}' is not an object, so it has no nested fields.", nameof(parentPath));
        var inner = isList ? parent.ElementShape! : parent.Shape!;
        var edited = EditAt(inner.Fields, parentPath, change, level + 1);
        if (edited.IsEmpty)
            throw new ArgumentException(isList
                ? $"The list of objects '{string.Join('.', parentPath.Take(level + 1))}' needs at least one field per item; retype or remove the list instead."
                : $"Object field '{string.Join('.', parentPath.Take(level + 1))}' needs at least one field; retype or remove the object instead.", nameof(parentPath));
        return fields.SetItem(index, isList ? parent with { ElementShape = new JsonObjectShape(edited) } : parent with { Shape = new JsonObjectShape(edited) });
    }

    public static void RequirePath(ImmutableArray<string> fieldPath)
    {
        if (fieldPath.IsDefaultOrEmpty) throw new ArgumentException("Name the field by its ID path, top-level ID first.", nameof(fieldPath));
    }

    /// <summary>
    /// Refuses an edit that would retype or remove the field at <paramref name="fieldPath"/> (or, by prefix, anything inside it) while a
    /// get still reads it, directly or through a For Each over an array of objects. A reader's address is its top-level field ID followed by
    /// its path (a derived reader's address is the array field, then the element field path).
    /// </summary>
    public static void RequireNoReaders(IEnumerable<ShapeReader> readers, ImmutableArray<string> fieldPath, string action)
    {
        var affected = readers.Where(reader => reader.Address.Length >= fieldPath.Length &&
                                               reader.Address.Take(fieldPath.Length).SequenceEqual(fieldPath, StringComparer.Ordinal))
            .Select(reader => (Reader: reader, Inside: reader.Address.Length > fieldPath.Length)).ToArray();
        if (affected.Length == 0) return;
        var what = affected.All(reader => reader.Inside) ? "a field inside it" : affected.Any(reader => reader.Inside) ? "it or a field inside it" : "it";
        throw new ArgumentException($"Field '{string.Join('.', fieldPath)}' cannot be {action} while {string.Join(", ", affected.Select(reader => reader.Reader.Describe()))} reads {what}; retarget or remove the reader first.", nameof(fieldPath));
    }

    /// <summary>
    /// Refuses a rename, required toggle, move, add, remove or retype that touches an array-of-objects field (<c>fieldPath[0]</c>) or any
    /// field inside its element shape while a get of that array (which carries a copy of the element shape) or a typed read of its items
    /// exists, directly or through a For Each; the item shape must stay structurally equal to the declared element shape.
    /// </summary>
    public static void RequireNoElementReaders(IEnumerable<ShapeReader> readers, ImmutableArray<string> fieldPath, string action)
    {
        if (fieldPath.IsDefaultOrEmpty) return;
        var affected = readers.Where(reader => reader.Address.Length > 0 && string.Equals(reader.Address[0], fieldPath[0], StringComparison.Ordinal) &&
                                               (reader.ReadsItems || reader.Derived)).ToArray();
        if (affected.Length == 0 || !affected.Any(reader => reader.ReadsItems)) return;
        throw new ArgumentException($"Field '{string.Join('.', fieldPath)}' cannot be {action} while {string.Join(", ", affected.Select(reader => reader.Describe()))} reads the items of '{fieldPath[0]}'; the readers carry a copy of the item shape, so retarget or remove them first.", nameof(fieldPath));
    }

    public static JsonObjectShape? ToShape(ImmutableArray<JsonObjectFieldShape> fields)
    {
        JsonObjectShape? shape = fields.IsEmpty ? null : new(fields);
        if (shape is not null && JsonObjectShapes.Validate(shape) is { } problem) throw new ArgumentException(problem, nameof(fields));
        return shape;
    }
}

/// <summary>
/// Port-based counterpart of the shaped-Input editing in <see cref="GraphEditing"/> for graph-function ports (Decision 0082,
/// function-port shapes, step 4). Field IDs are generated, never typed; only a <c>json</c> input port carries editable fields.
/// An output port's shape is only ever copied from the shaped input wired to it (function bodies have no other shape source).
/// Each operation returns a new function definition; a saved revision is always a new immutable version with a new hash.
/// </summary>
public static class GraphFunctionShapeEditing
{
    /// <summary>Changes a port type and the matching boundary override. A shape never outlives a json type.</summary>
    public static GraphFunctionDefinition SetPortType(GraphFunctionDefinition function, bool isInput, string portId, string type)
    {
        var port = Port(function, isInput, portId);
        var updated = port with { DataType = type, Shape = type == WorkflowDataTypes.Json ? port.Shape : null };
        RequireNoElementShape(updated.Shape, nameof(portId));
        var boundaryType = isInput ? NodeTypes.FunctionInput : NodeTypes.FunctionOutput;
        var nodes = function.Nodes;
        foreach (var (id, node) in function.Nodes.Where(pair => pair.Value.Type == boundaryType && pair.Value.FunctionPortId == portId).ToArray())
            nodes = nodes.SetItem(id, isInput ? node with { OutputDataType = type } : node with { InputDataType = type });
        return WithPort(function, isInput, portId, updated) with { Nodes = nodes };
    }

    public static GraphFunctionDefinition AddField(GraphFunctionDefinition function, string inputPortId) => AddField(function, inputPortId, []);

    /// <summary>Appends a generated field to the object at <paramref name="parentPath"/> (empty for the top level of the port shape).</summary>
    public static GraphFunctionDefinition AddField(GraphFunctionDefinition function, string inputPortId, ImmutableArray<string> parentPath) =>
        Edit(function, inputPortId, fields => JsonObjectShapeFieldEditing.EditAt(fields, parentPath, level => JsonObjectShapeFieldEditing.Add(level, nameof(inputPortId))));

    public static GraphFunctionDefinition RemoveField(GraphFunctionDefinition function, string inputPortId, string fieldId) =>
        RemoveField(function, inputPortId, [fieldId]);

    /// <summary>Removes the field at an id path; refused while a get reads it or any field inside it.</summary>
    public static GraphFunctionDefinition RemoveField(GraphFunctionDefinition function, string inputPortId, ImmutableArray<string> fieldPath)
    {
        JsonObjectShapeFieldEditing.RequirePath(fieldPath);
        JsonObjectShapeFieldEditing.Locate(Fields(Port(function, true, inputPortId)), fieldPath);
        RequireNoReaders(function, inputPortId, fieldPath, "removed");
        return Edit(function, inputPortId, fields => InLevel(fields, fieldPath, (level, id) => JsonObjectShapeFieldEditing.Remove(level, id)));
    }

    public static GraphFunctionDefinition MoveField(GraphFunctionDefinition function, string inputPortId, string fieldId, int direction) =>
        MoveField(function, inputPortId, [fieldId], direction);

    public static GraphFunctionDefinition MoveField(GraphFunctionDefinition function, string inputPortId, ImmutableArray<string> fieldPath, int direction) =>
        Edit(function, inputPortId, fields => InLevel(fields, fieldPath, (level, id) => JsonObjectShapeFieldEditing.Move(level, id, direction)));

    public static GraphFunctionDefinition RenameField(GraphFunctionDefinition function, string inputPortId, string fieldId, string name) =>
        RenameField(function, inputPortId, [fieldId], name);

    public static GraphFunctionDefinition RenameField(GraphFunctionDefinition function, string inputPortId, ImmutableArray<string> fieldPath, string name) =>
        Edit(function, inputPortId, fields => InLevel(fields, fieldPath, (level, id) => JsonObjectShapeFieldEditing.Rename(level, id, name)));

    public static GraphFunctionDefinition SetFieldType(GraphFunctionDefinition function, string inputPortId, string fieldId, string type, string? element = null) =>
        SetFieldType(function, inputPortId, [fieldId], type, element);

    /// <summary>Retypes the field at an id path; refused while a get reads it or any field inside it and its type would change.</summary>
    public static GraphFunctionDefinition SetFieldType(GraphFunctionDefinition function, string inputPortId, ImmutableArray<string> fieldPath, string type, string? element = null)
    {
        var existing = JsonObjectShapeFieldEditing.Locate(Fields(Port(function, true, inputPortId)), fieldPath);
        JsonObjectShapeFieldEditing.RequireFieldType(type, element);
        if (existing.Type != type || !string.Equals(existing.Element, element, StringComparison.Ordinal)) RequireNoReaders(function, inputPortId, fieldPath, "retyped");
        return Edit(function, inputPortId, fields => InLevel(fields, fieldPath, (level, id) => JsonObjectShapeFieldEditing.SetType(level, id, type, element)));
    }

    public static GraphFunctionDefinition SetFieldRequired(GraphFunctionDefinition function, string inputPortId, string fieldId, bool required) =>
        SetFieldRequired(function, inputPortId, [fieldId], required);

    public static GraphFunctionDefinition SetFieldRequired(GraphFunctionDefinition function, string inputPortId, ImmutableArray<string> fieldPath, bool required) =>
        Edit(function, inputPortId, fields => InLevel(fields, fieldPath, (level, id) => JsonObjectShapeFieldEditing.SetRequired(level, id, required)));

    /// <summary>Applies an edit of one field to the list that holds it: the top level, or the shape of its parent object.</summary>
    private static ImmutableArray<JsonObjectFieldShape> InLevel(ImmutableArray<JsonObjectFieldShape> fields, ImmutableArray<string> fieldPath,
        Func<ImmutableArray<JsonObjectFieldShape>, string, ImmutableArray<JsonObjectFieldShape>> edit)
    {
        JsonObjectShapeFieldEditing.RequirePath(fieldPath);
        return JsonObjectShapeFieldEditing.EditAt(fields, fieldPath.RemoveAt(fieldPath.Length - 1), level => edit(level, fieldPath[^1]));
    }

    /// <summary>The shape the data wire into a function Output guarantees (a shaped Input), or null when none is wired or shaped.</summary>
    public static JsonObjectShape? ConnectedShape(GraphFunctionDefinition function, string outputPortId)
    {
        ArgumentNullException.ThrowIfNull(function);
        var boundary = function.Nodes.Where(pair => pair.Value.Type == NodeTypes.FunctionOutput && pair.Value.FunctionPortId == outputPortId).Select(pair => pair.Key).FirstOrDefault();
        var wire = boundary is null ? null : function.Connections.Values.FirstOrDefault(edge => edge.Kind == "data" && edge.Target.NodeId == boundary && edge.Target.PortId == "in");
        return wire is null ? null : JsonObjectShapes.SourceShape(function, wire.Source);
    }

    public static GraphFunctionDefinition SetOutputShapeFromSource(GraphFunctionDefinition function, string outputPortId)
    {
        var port = Port(function, false, outputPortId);
        var shape = ConnectedShape(function, outputPortId)
            ?? throw new ArgumentException("Connect the Output directly from a shaped JSON Input first.", nameof(outputPortId));
        return WithPort(function, false, outputPortId, port with { Shape = shape });
    }

    /// <summary>
    /// Gives a json input port a copy of a shape template: every field ID is regenerated (none is reused, including the IDs it replaces) and the
    /// copy carries no link to the template. Refused, with the function unchanged, when the template breaks a shape limit, declares an array of
    /// objects (a function port cannot), or a body Get object field still reads a field the copy would replace.
    /// </summary>
    public static GraphFunctionDefinition InsertShape(GraphFunctionDefinition function, string inputPortId, JsonObjectShape template)
    {
        var port = Port(function, true, inputPortId);
        if (port.DataType != WorkflowDataTypes.Json) throw new ArgumentException("A shape belongs to a json input port.", nameof(inputPortId));
        RequireNoElementShape(template, nameof(template));
        foreach (var field in Fields(port)) RequireNoReaders(function, inputPortId, [field.Id], "replaced");
        var copy = ShapeTemplates.CopyForInsert(template, port.Shape);
        RequireNoElementShape(copy, nameof(template));
        return WithPort(function, true, inputPortId, port with { Shape = copy });
    }

    public static GraphFunctionDefinition RemoveOutputShape(GraphFunctionDefinition function, string outputPortId) =>
        WithPort(function, false, outputPortId, Port(function, false, outputPortId) with { Shape = null });

    private static GraphFunctionDefinition Edit(GraphFunctionDefinition function, string inputPortId, Func<ImmutableArray<JsonObjectFieldShape>, ImmutableArray<JsonObjectFieldShape>> change)
    {
        var port = Port(function, true, inputPortId);
        if (port.DataType != WorkflowDataTypes.Json) throw new ArgumentException("A shape belongs to a json input port.", nameof(inputPortId));
        var shape = JsonObjectShapeFieldEditing.ToShape(change(Fields(port)));
        RequireNoElementShape(shape, nameof(inputPortId));
        return WithPort(function, true, inputPortId, port with { Shape = shape });
    }

    /// <summary>Function ports refuse arrays of objects in this version (code <see cref="JsonObjectShapes.FunctionElementsCode"/>), so no function hash changes.</summary>
    private static void RequireNoElementShape(JsonObjectShape? shape, string parameterName)
    {
        if (JsonObjectShapes.ContainsElementShape(shape))
            throw new ArgumentException($"{JsonObjectShapes.FunctionElementsCode}: a function port cannot declare an array of objects (an element shape).", parameterName);
    }

    private static ImmutableArray<JsonObjectFieldShape> Fields(GraphFunctionPort port) => port.Shape is { Fields.IsDefault: false } shape ? shape.Fields : [];

    private static GraphFunctionPort Port(GraphFunctionDefinition function, bool isInput, string portId)
    {
        ArgumentNullException.ThrowIfNull(function);
        return (isInput ? function.Inputs : function.Outputs).TryGetValue(portId, out var port)
            ? port : throw new ArgumentException($"The function declares no {(isInput ? "input" : "output")} '{portId}'.", nameof(portId));
    }

    private static GraphFunctionDefinition WithPort(GraphFunctionDefinition function, bool isInput, string portId, GraphFunctionPort port) =>
        isInput ? function with { Inputs = function.Inputs.SetItem(portId, port) } : function with { Outputs = function.Outputs.SetItem(portId, port) };

    private static void RequireNoReaders(GraphFunctionDefinition function, string inputPortId, ImmutableArray<string> fieldPath, string action)
    {
        var inputNodes = function.Nodes.Where(pair => pair.Value.Type == NodeTypes.FunctionInput && pair.Value.FunctionPortId == inputPortId).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        var readers = function.Connections.Values
            .Where(edge => inputNodes.Contains(edge.Source.NodeId) && edge.Target.PortId == "in" &&
                           function.Nodes.TryGetValue(edge.Target.NodeId, out var reader) && reader.ObjectGet is not null)
            .Select(edge => ShapeReader.Direct(edge.Target.NodeId, function.Nodes[edge.Target.NodeId].ObjectGet!));
        JsonObjectShapeFieldEditing.RequireNoReaders(readers, fieldPath, action);
    }
}
