using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisualAgentWorkflow.Core;

/// <summary>
/// One field of a closed JSON object shape (Decision 0082, P5). The stable <see cref="Id"/> is the key in the value and the
/// handle every node uses; <see cref="Name"/> is display text only, so renaming never changes wiring or stored values.
/// </summary>
public sealed record JsonObjectFieldShape(
    [property: JsonPropertyName("id"), JsonRequired] string Id,
    [property: JsonPropertyName("name"), JsonRequired] string Name,
    [property: JsonPropertyName("type"), JsonRequired] string Type,
    [property: JsonPropertyName("required"), JsonRequired] bool Required)
{
    /// <summary>
    /// The scalar element type of an <see cref="JsonObjectShapes.ArrayFieldType"/> field (string, integer, number or boolean); null on a
    /// scalar field. An init-only member rather than a positional parameter so a null value is omitted and every existing shape keeps its
    /// bytes and hash; an older strict reader rejects the unknown member instead of misreading the field (Decision 0082).
    /// </summary>
    [JsonPropertyName("element"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Element { get; init; }
}

/// <summary>
/// Closed-object annotation for a <c>json</c> boundary: 1 to <see cref="JsonObjectShapeLimits.MaximumFields"/> flat fields, each a
/// scalar or an array of one scalar type. The wire type stays <c>json</c>; the shape is an additional constraint checked where a value enters the graph.
/// </summary>
public sealed record JsonObjectShape(
    [property: JsonPropertyName("fields"), JsonRequired] ImmutableArray<JsonObjectFieldShape> Fields);

public static class JsonObjectShapeLimits
{
    public const int MaximumFields = 32;
    public const int MaximumIdCharacters = 64;
    public const int MaximumNameCharacters = JsonProjectionLimits.MaximumNameCharacters;
    public const int MaximumPayloadCharacters = JsonProjectionLimits.MaximumPayloadCharacters;
    public const int MaximumDepth = 32;
    /// <summary>Most items an array field may hold.</summary>
    public const int MaximumArrayItems = WorkflowJsonArrayLimits.MaximumItems;
}

/// <summary>Pure validation of shapes and of values against a shape. No I/O and no host state.</summary>
public static class JsonObjectShapes
{
    /// <summary>The one non-scalar field type string; the element type travels in <see cref="JsonObjectFieldShape.Element"/>, never in this string.</summary>
    public const string ArrayFieldType = "array";

    /// <summary>A scalar field type or scalar array element type: string, integer, number or boolean.</summary>
    public static bool IsFieldType(string? type) =>
        type is WorkflowDataTypes.String or WorkflowDataTypes.Integer or WorkflowDataTypes.Number or WorkflowDataTypes.Boolean;

    /// <summary>True when <paramref name="field"/> is an array field with a valid scalar element.</summary>
    public static bool IsArrayField(JsonObjectFieldShape? field) => field is { Type: ArrayFieldType } && IsFieldType(field.Element);

    /// <summary>
    /// The wire type a <c>core.object.get</c> of this field produces: the scalar type, or the existing <c>array&lt;T&gt;</c> type for an array
    /// field. Null for a malformed array field (no valid element).
    /// </summary>
    public static string? WireType(JsonObjectFieldShape field) =>
        field.Type == ArrayFieldType ? (IsFieldType(field.Element) ? WorkflowDataTypes.ArrayOf(field.Element!) : null) : field.Type;

    /// <summary>A type a get node may declare: a scalar or an array of one scalar (never array&lt;json&gt;).</summary>
    public static bool IsGetDataType(string? type) =>
        IsFieldType(type) || WorkflowDataTypes.TryGetArrayElementType(type, out var element) && IsFieldType(element);

    /// <summary>Why a type and element pair cannot declare a field, or null when it can (used by readers, validation and editing).</summary>
    public static string? FieldTypeProblem(string fieldId, string? type, string? element)
    {
        if (type == ArrayFieldType)
        {
            if (element is null) return $"Field '{fieldId}' is an array and requires an element type; use string, integer, number or boolean.";
            if (!IsFieldType(element)) return $"Field '{fieldId}' has unsupported element type '{element}'; use string, integer, number or boolean.";
            return null;
        }
        if (!IsFieldType(type)) return $"Field '{fieldId}' has unsupported type '{type}'; use string, integer, number or boolean.";
        return element is null ? null : $"Field '{fieldId}' declares an element type but is not an array.";
    }

    /// <summary>A stable field ID starts with an ASCII letter and continues with ASCII letters, digits, '-' or '_'.</summary>
    public static bool IsValidFieldId(string? id)
    {
        if (id is not { Length: > 0 and <= JsonObjectShapeLimits.MaximumIdCharacters } || !char.IsAsciiLetter(id[0])) return false;
        foreach (var character in id) if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')) return false;
        return true;
    }

    /// <summary>Returns the first structural problem with a shape, or null when the shape is well formed.</summary>
    public static string? Validate(JsonObjectShape? shape)
    {
        if (shape is null || shape.Fields.IsDefault) return "A JSON object shape requires a field list.";
        if (shape.Fields.Length is 0 or > JsonObjectShapeLimits.MaximumFields)
            return $"A JSON object shape requires 1 to {JsonObjectShapeLimits.MaximumFields} fields.";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in shape.Fields)
        {
            if (field is null) return "A JSON object shape field cannot be null.";
            if (!IsValidFieldId(field.Id))
                return $"Field ID '{field.Id}' must be 1 to {JsonObjectShapeLimits.MaximumIdCharacters} ASCII letters, digits, '-' or '_' and start with a letter.";
            if (!ids.Add(field.Id)) return $"Field ID '{field.Id}' is declared more than once.";
            if (string.IsNullOrWhiteSpace(field.Name) || field.Name.Length > JsonObjectShapeLimits.MaximumNameCharacters)
                return $"Field '{field.Id}' needs a display name of 1 to {JsonObjectShapeLimits.MaximumNameCharacters} characters.";
            if (FieldTypeProblem(field.Id, field.Type, field.Element) is { } typeProblem) return typeProblem;
        }
        return null;
    }

    /// <summary>
    /// Shape-to-shape compatibility for a value that flows from <paramref name="source"/> into <paramref name="target"/>.
    /// Objects are closed, so the two shapes must declare exactly the same stable field IDs with the same scalar types; display
    /// names and declaration order are ignored. A field the source may omit cannot feed a field the target requires.
    /// Returns a clear error or null when compatible.
    /// </summary>
    public static string? CheckCompatible(JsonObjectShape source, JsonObjectShape target)
    {
        foreach (var field in source.Fields)
        {
            var counterpart = Find(target, field.Id);
            if (counterpart is null) return $"Field '{field.Id}' is declared by the source shape but not by the target shape, so the closed target would reject it.";
            if (counterpart.Type != field.Type) return $"Field '{field.Id}' is {Describe(field)} in the source shape but {Describe(counterpart)} in the target shape.";
            if (!string.Equals(counterpart.Element, field.Element, StringComparison.Ordinal))
                return $"Field '{field.Id}' is {Describe(field)} in the source shape but {Describe(counterpart)} in the target shape.";
            if (!field.Required && counterpart.Required) return $"Field '{field.Id}' is optional in the source shape but required by the target shape.";
        }
        foreach (var field in target.Fields)
            if (Find(source, field.Id) is null) return $"Field '{field.Id}' is declared by the target shape but not by the source shape.";
        return null;
    }

    private static string Describe(JsonObjectFieldShape field) => field.Type == ArrayFieldType ? $"an array of {field.Element}" : field.Type;

    /// <summary>
    /// Validates a value against a shape and writes it in canonical form: keys ordered by ordinal field ID, scalars spelled by
    /// <see cref="WorkflowCanonicalValueEncoding"/>, no insignificant whitespace. The 16 KiB cap applies to the canonical text.
    /// </summary>
    public static bool TryCanonicalize(JsonObjectShape shape, string json, out string canonical, out string? error)
    {
        canonical = string.Empty;
        error = ValidateValue(shape, json);
        if (error is not null) return false;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = JsonObjectShapeLimits.MaximumDepth });
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var property in document.RootElement.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    var field = Find(shape, property.Name)!;
                    if (field.Type == ArrayFieldType)
                    {
                        writer.WriteStartArray();
                        foreach (var item in property.Value.EnumerateArray()) WriteScalar(writer, field.Element!, item);
                        writer.WriteEndArray();
                    }
                    else WriteScalar(writer, field.Type, property.Value);
                }
                writer.WriteEndObject();
            }
            canonical = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (InvalidOperationException)
        {
            error = "The value contains text that is not valid Unicode (an unpaired surrogate escape).";
            return false;
        }
        if (canonical.Length > JsonObjectShapeLimits.MaximumPayloadCharacters)
        {
            error = $"JSON object exceeds {JsonObjectShapeLimits.MaximumPayloadCharacters} characters in canonical form.";
            canonical = string.Empty;
            return false;
        }
        return true;
    }

    /// <summary>
    /// The well-formed object shape a data source guarantees on its <c>out</c> pin: a shaped Input's <c>inputShape</c>, or the
    /// <c>outputShape</c> of the single Output of a pinned schema 2.0 child behind a workflow call. Other nodes, including pure
    /// JSON transforms, guarantee no shape. Null when the source declares none.
    /// </summary>
    public static JsonObjectShape? SourceShape(WorkflowDefinition definition, PortReference source)
    {
        if (definition.Nodes is not null && definition.Nodes.TryGetValue(source.NodeId, out var callNode) && callNode?.Type == NodeTypes.FunctionCall)
            return FunctionCallOutputShape(callNode, source.PortId);
        if (source.PortId != "out" || definition.Nodes is null || !definition.Nodes.TryGetValue(source.NodeId, out var node) || node is null) return null;
        var shape = node.Type switch
        {
            NodeTypes.Input => node.InputShape,
            NodeTypes.WorkflowCall when node.WorkflowCall?.Definition is { SchemaVersion: WorkflowSchemaVersions.UnifiedWorkflowGraph, Nodes: { } childNodes } =>
                SingleJsonOutputShape(childNodes.Values),
            _ => null
        };
        return shape is not null && Validate(shape) is null ? shape : null;
    }

    /// <summary>The shape a function-call output pin guarantees: the declared shape of a json port of the pinned function; null otherwise.</summary>
    private static JsonObjectShape? FunctionCallOutputShape(NodeDefinition call, string portId) =>
        call.GraphFunction?.Definition?.Outputs is { } outputs && outputs.TryGetValue(portId, out var port) &&
        port is { DataType: WorkflowDataTypes.Json, Shape: { } shape } && Validate(shape) is null ? shape : null;

    /// <summary>The shape a function-call input pin requires: the declared shape of a json input port of the pinned function; null otherwise.</summary>
    public static JsonObjectShape? FunctionCallInputShape(NodeDefinition call, string portId) =>
        call.GraphFunction?.Definition?.Inputs is { } inputs && inputs.TryGetValue(portId, out var port) &&
        port is { DataType: WorkflowDataTypes.Json, Shape: { } shape } && Validate(shape) is null ? shape : null;

    /// <summary>The shape guaranteed on a pin inside a function body: only a FunctionInput whose declared port is a shaped json port.</summary>
    public static JsonObjectShape? SourceShape(GraphFunctionDefinition function, PortReference source) =>
        source.PortId == "out" && function.Nodes is not null && function.Inputs is not null &&
        function.Nodes.TryGetValue(source.NodeId, out var node) && node is { Type: NodeTypes.FunctionInput, FunctionPortId: { } portId } &&
        function.Inputs.TryGetValue(portId, out var port) && port is { DataType: WorkflowDataTypes.Json, Shape: { } shape } &&
        Validate(shape) is null && (node.OutputDataType ?? port.DataType) == WorkflowDataTypes.Json ? shape : null;

    /// <summary>The shape of the only Output, and only when it is json; hand-edited children with several Outputs or a non-json Output yield none.</summary>
    private static JsonObjectShape? SingleJsonOutputShape(IEnumerable<NodeDefinition?> nodes)
    {
        var outputs = nodes.Where(child => child?.Type == NodeTypes.Output).Take(2).ToList();
        return outputs is [{ OutputDataType: WorkflowDataTypes.Json } only] ? only!.OutputShape : null;
    }

    public static JsonObjectShape? SourceShape(WorkflowDefinition definition, string nodeId) => SourceShape(definition, new PortReference(nodeId, "out"));

    /// <summary>The shape the pinned child of a workflow call requires on its entry Input; null when the child declares none.</summary>
    public static JsonObjectShape? CallInputShape(NodeDefinition call) =>
        call.WorkflowCall?.Definition is { SchemaVersion: WorkflowSchemaVersions.UnifiedWorkflowGraph, Nodes: { } childNodes } child &&
        childNodes.TryGetValue(child.EntryNodeId, out var entry) && entry is { Type: NodeTypes.Input, InputShape: { } shape } && Validate(shape) is null
            ? shape : null;

    public static JsonObjectFieldShape? Find(JsonObjectShape? shape, string? fieldId) =>
        shape is { Fields.IsDefault: false } ? shape.Fields.FirstOrDefault(field => field is not null && string.Equals(field.Id, fieldId, StringComparison.Ordinal)) : null;

    /// <summary>
    /// Checks one JSON text against a shape: a single object, no duplicate keys, no extra keys, every required field present,
    /// and every present field exactly its declared scalar type (null is never accepted). Returns a clear error or null.
    /// </summary>
    public static string? ValidateValue(JsonObjectShape shape, string json)
    {
        try { return ValidateValueCore(shape, json); }
        catch (InvalidOperationException) { return "The value contains text that is not valid Unicode (an unpaired surrogate escape)."; }
    }

    /// <summary>Caller-controlled key names never enter messages whole: at most 64 characters, then an ellipsis.</summary>
    private static string Safe(string name) => name.Length <= 64 ? name : name[..64] + "…";

    private static string? ValidateValueCore(JsonObjectShape shape, string json)
    {
        if (json.Length > JsonObjectShapeLimits.MaximumPayloadCharacters)
            return $"JSON object exceeds {JsonObjectShapeLimits.MaximumPayloadCharacters} characters.";
        JsonDocument document;
        try { document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = JsonObjectShapeLimits.MaximumDepth }); }
        catch (JsonException) { return $"The value must be valid JSON with a maximum depth of {JsonObjectShapeLimits.MaximumDepth}."; }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "The value must be a JSON object.";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!seen.Add(property.Name)) return $"Field '{Safe(property.Name)}' appears more than once.";
                var field = Find(shape, property.Name);
                if (field is null) return $"Field '{Safe(property.Name)}' is not declared by the shape.";
                if (field.Type == ArrayFieldType)
                {
                    if (property.Value.ValueKind != JsonValueKind.Array) return $"Field '{field.Id}' must be an array of {field.Element} values.";
                    if (property.Value.GetArrayLength() > JsonObjectShapeLimits.MaximumArrayItems)
                        return $"Field '{field.Id}' may hold at most {JsonObjectShapeLimits.MaximumArrayItems} items.";
                    var index = 0;
                    foreach (var item in property.Value.EnumerateArray())
                    {
                        if (!MatchesType(item, field.Element!)) return $"Field '{field.Id}' item {index} must be {Article(field.Element!)} {field.Element} value.";
                        index++;
                    }
                }
                else if (!MatchesType(property.Value, field.Type))
                    return $"Field '{field.Id}' must be {Article(field.Type)} {field.Type} value.";
            }
            foreach (var field in shape.Fields)
                if (field.Required && !seen.Contains(field.Id)) return $"Required field '{field.Id}' is missing.";
        }
        return null;
    }

    /// <summary>Reads one declared field as its typed value (string, long, double, bool, or a <see cref="JsonElement"/> array for an array field); false when absent.</summary>
    public static bool TryReadField(JsonObjectShape shape, string json, string fieldId, out object? value, out string? error)
    {
        value = null;
        error = ValidateValue(shape, json);
        if (error is not null) return false;
        var field = Find(shape, fieldId);
        if (field is null) { error = $"Field '{fieldId}' is not declared by the shape."; return false; }
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = JsonObjectShapeLimits.MaximumDepth });
        if (!document.RootElement.TryGetProperty(fieldId, out var element))
        {
            error = $"Field '{fieldId}' is absent from the object.";
            return false;
        }
        if (field.Type == ArrayFieldType)
        {
            // The same normalization every typed array in the graph uses; the canonical text is already bounded by the shape checks.
            try
            {
                if (!WorkflowArrayLiteral.TryNormalizeValue(field.Element!, element.GetRawText(), out var normalized, out error)) return false;
                using var items = JsonDocument.Parse(normalized);
                value = items.RootElement.Clone();
                return true;
            }
            catch (InvalidOperationException)
            {
                error = "The value contains text that is not valid Unicode (an unpaired surrogate escape).";
                return false;
            }
        }
        value = field.Type switch
        {
            WorkflowDataTypes.String => element.GetString(),
            WorkflowDataTypes.Integer => element.GetInt64(),
            WorkflowDataTypes.Number => element.GetDouble(),
            _ => element.GetBoolean()
        };
        return true;
    }

    private static void WriteScalar(Utf8JsonWriter writer, string type, JsonElement value)
    {
        switch (type)
        {
            case WorkflowDataTypes.String: WorkflowCanonicalValueEncoding.WriteString(writer, value.GetString()); break;
            case WorkflowDataTypes.Integer: WorkflowCanonicalValueEncoding.WriteInteger(writer, value.GetInt64()); break;
            case WorkflowDataTypes.Number: WorkflowCanonicalValueEncoding.WriteNumber(writer, value.GetDouble()); break;
            default: WorkflowCanonicalValueEncoding.WriteBoolean(writer, value.GetBoolean()); break;
        }
    }

    private static bool MatchesType(JsonElement element, string type) => type switch
    {
        WorkflowDataTypes.String => element.ValueKind == JsonValueKind.String && element.GetString() is not null,
        WorkflowDataTypes.Boolean => element.ValueKind is JsonValueKind.True or JsonValueKind.False,
        WorkflowDataTypes.Integer => element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out _),
        WorkflowDataTypes.Number => element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var number) && double.IsFinite(number),
        _ => false
    };

    private static string Article(string type) => type is WorkflowDataTypes.Integer ? "an" : "a";
}

/// <summary>Configuration of a <see cref="NodeTypes.ObjectGet"/> node: the stable field ID and the scalar type derived from the shape.</summary>
public sealed record ObjectGetConfiguration(
    [property: JsonPropertyName("fieldId"), JsonRequired] string FieldId,
    [property: JsonPropertyName("dataType"), JsonRequired] string DataType);
