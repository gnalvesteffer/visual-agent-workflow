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
        string fieldId;
        do fieldId = "field-" + Guid.NewGuid().ToString("N")[..8];
        while (fields.Any(field => field.Id == fieldId));
        return fields.Add(new(fieldId, $"Field {fields.Length + 1}", WorkflowDataTypes.String, true));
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

    /// <summary>Sets a scalar type (no element) or <c>array</c> with its scalar element; the element is cleared on a scalar.</summary>
    public static ImmutableArray<JsonObjectFieldShape> SetType(ImmutableArray<JsonObjectFieldShape> fields, string fieldId, string type, string? element = null)
    {
        var index = IndexOf(fields, fieldId);
        RequireFieldType(type, element);
        return fields.SetItem(index, fields[index] with { Type = type, Element = element });
    }

    public static void RequireFieldType(string type, string? element)
    {
        if (type == JsonObjectShapes.ArrayFieldType)
        {
            if (!JsonObjectShapes.IsFieldType(element)) throw new ArgumentException("An array field needs an element type: string, integer, number or boolean.", nameof(element));
        }
        else if (!JsonObjectShapes.IsFieldType(type)) throw new ArgumentException("Choose string, integer, number, boolean or array.", nameof(type));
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
        var boundaryType = isInput ? NodeTypes.FunctionInput : NodeTypes.FunctionOutput;
        var nodes = function.Nodes;
        foreach (var (id, node) in function.Nodes.Where(pair => pair.Value.Type == boundaryType && pair.Value.FunctionPortId == portId).ToArray())
            nodes = nodes.SetItem(id, isInput ? node with { OutputDataType = type } : node with { InputDataType = type });
        return WithPort(function, isInput, portId, updated) with { Nodes = nodes };
    }

    public static GraphFunctionDefinition AddField(GraphFunctionDefinition function, string inputPortId) =>
        Edit(function, inputPortId, fields => JsonObjectShapeFieldEditing.Add(fields, nameof(inputPortId)));

    public static GraphFunctionDefinition RemoveField(GraphFunctionDefinition function, string inputPortId, string fieldId)
    {
        RequireNoReaders(function, inputPortId, fieldId, "removed");
        return Edit(function, inputPortId, fields => JsonObjectShapeFieldEditing.Remove(fields, fieldId));
    }

    public static GraphFunctionDefinition MoveField(GraphFunctionDefinition function, string inputPortId, string fieldId, int direction) =>
        Edit(function, inputPortId, fields => JsonObjectShapeFieldEditing.Move(fields, fieldId, direction));

    public static GraphFunctionDefinition RenameField(GraphFunctionDefinition function, string inputPortId, string fieldId, string name) =>
        Edit(function, inputPortId, fields => JsonObjectShapeFieldEditing.Rename(fields, fieldId, name));

    public static GraphFunctionDefinition SetFieldType(GraphFunctionDefinition function, string inputPortId, string fieldId, string type, string? element = null)
    {
        var fields = Fields(Port(function, true, inputPortId));
        var existing = fields[JsonObjectShapeFieldEditing.IndexOf(fields, fieldId)];
        JsonObjectShapeFieldEditing.RequireFieldType(type, element);
        if (existing.Type != type || !string.Equals(existing.Element, element, StringComparison.Ordinal)) RequireNoReaders(function, inputPortId, fieldId, "retyped");
        return Edit(function, inputPortId, current => JsonObjectShapeFieldEditing.SetType(current, fieldId, type, element));
    }

    public static GraphFunctionDefinition SetFieldRequired(GraphFunctionDefinition function, string inputPortId, string fieldId, bool required) =>
        Edit(function, inputPortId, fields => JsonObjectShapeFieldEditing.SetRequired(fields, fieldId, required));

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

    public static GraphFunctionDefinition RemoveOutputShape(GraphFunctionDefinition function, string outputPortId) =>
        WithPort(function, false, outputPortId, Port(function, false, outputPortId) with { Shape = null });

    private static GraphFunctionDefinition Edit(GraphFunctionDefinition function, string inputPortId, Func<ImmutableArray<JsonObjectFieldShape>, ImmutableArray<JsonObjectFieldShape>> change)
    {
        var port = Port(function, true, inputPortId);
        if (port.DataType != WorkflowDataTypes.Json) throw new ArgumentException("A shape belongs to a json input port.", nameof(inputPortId));
        return WithPort(function, true, inputPortId, port with { Shape = JsonObjectShapeFieldEditing.ToShape(change(Fields(port))) });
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

    private static void RequireNoReaders(GraphFunctionDefinition function, string inputPortId, string fieldId, string action)
    {
        var inputNodes = function.Nodes.Where(pair => pair.Value.Type == NodeTypes.FunctionInput && pair.Value.FunctionPortId == inputPortId).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        var readers = function.Connections.Values
            .Where(edge => inputNodes.Contains(edge.Source.NodeId) && edge.Target.PortId == "in" &&
                           function.Nodes.TryGetValue(edge.Target.NodeId, out var reader) && reader.ObjectGet?.FieldId == fieldId)
            .Select(edge => edge.Target.NodeId).ToArray();
        if (readers.Length > 0)
            throw new ArgumentException($"Field '{fieldId}' cannot be {action} while {string.Join(", ", readers)} reads it; retarget or remove the reader first.", nameof(fieldId));
    }
}
