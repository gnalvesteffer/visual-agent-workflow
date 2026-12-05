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

    /// <summary>
    /// The nested closed shape of a <see cref="JsonObjectShapes.ObjectFieldType"/> field (one level of nesting, depth at most
    /// <see cref="JsonObjectShapeLimits.MaximumShapeDepth"/>); null on every other field. Declared after <see cref="Element"/> and
    /// init-only so a null value is omitted and every existing shape keeps its bytes and hash; an older strict reader rejects the
    /// unknown member instead of reading the object as a scalar (Decision 0082, nested object fields).
    /// </summary>
    [JsonPropertyName("shape"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObjectShape? Shape { get; init; }

    /// <summary>
    /// The closed shape of every item of an array-of-objects field: <c>type: "array"</c> with this member and no <see cref="Element"/>
    /// (the two are exclusive). Top level only, one level (an element shape holds scalar and scalar-array fields, never an object field or
    /// another element shape). Declared after <see cref="Shape"/> and init-only so a null value is omitted and every existing shape keeps
    /// its bytes and hash; an older strict reader rejects the unknown member (Decision 0082, arrays of objects).
    /// </summary>
    [JsonPropertyName("elementShape"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObjectShape? ElementShape { get; init; }
}

/// <summary>
/// Closed-object annotation for a <c>json</c> boundary: 1 to <see cref="JsonObjectShapeLimits.MaximumFields"/> fields per level, each a
/// scalar, an array of one scalar type, or (one level down only) a nested object with its own shape. The wire type stays <c>json</c>;
/// the shape is an additional constraint checked where a value enters the graph. Equality is structural (field order and content).
/// </summary>
public sealed record JsonObjectShape(
    [property: JsonPropertyName("fields"), JsonRequired] ImmutableArray<JsonObjectFieldShape> Fields)
{
    public bool Equals(JsonObjectShape? other) =>
        other is not null && (Fields.IsDefault ? other.Fields.IsDefault : !other.Fields.IsDefault && Fields.SequenceEqual(other.Fields));

    public override int GetHashCode() => Fields.IsDefault ? 0 : Fields.Aggregate(17, (hash, field) => HashCode.Combine(hash, field));
}

public static class JsonObjectShapeLimits
{
    public const int MaximumFields = 32;
    public const int MaximumIdCharacters = 64;
    public const int MaximumNameCharacters = JsonProjectionLimits.MaximumNameCharacters;
    public const int MaximumPayloadCharacters = JsonProjectionLimits.MaximumPayloadCharacters;
    public const int MaximumDepth = 32;
    /// <summary>Most levels of a shape: the top level is 1 and one nested object field level is 2, so objects never nest in objects.</summary>
    public const int MaximumShapeDepth = 2;
    /// <summary>
    /// Most leaf fields across every level of one shape. A leaf is a scalar field or a scalar-array field (an array is one leaf);
    /// an object field is a container and never counts, only the leaves inside it do. An array of objects is one leaf in its parent and the
    /// leaves of its element shape count once, at the declaration (never per item).
    /// </summary>
    public const int MaximumLeafFields = 64;
    /// <summary>Most items an array field may hold.</summary>
    public const int MaximumArrayItems = WorkflowJsonArrayLimits.MaximumItems;
}

/// <summary>Pure validation of shapes and of values against a shape. No I/O and no host state.</summary>
public static class JsonObjectShapes
{
    /// <summary>The one non-scalar field type string; the element type travels in <see cref="JsonObjectFieldShape.Element"/>, never in this string.</summary>
    public const string ArrayFieldType = "array";

    /// <summary>The nested-object field type string; the nested fields travel in <see cref="JsonObjectFieldShape.Shape"/>. Never a scalar, element or get type.</summary>
    public const string ObjectFieldType = "object";

    /// <summary>A scalar field type or scalar array element type: string, integer, number or boolean.</summary>
    public static bool IsFieldType(string? type) =>
        type is WorkflowDataTypes.String or WorkflowDataTypes.Integer or WorkflowDataTypes.Number or WorkflowDataTypes.Boolean;

    /// <summary>Named validator and reader codes for arrays of objects (Decision 0082). Each is reported instead of the generic <c>object.shape</c>.</summary>
    public const string ElementsTypeCode = "object.shape.elements.type";
    public const string ElementsExclusiveCode = "object.shape.elements.exclusive";
    /// <summary>An element shape was declared below the top level (inside a nested object field).</summary>
    public const string ElementsDepthCode = "object.shape.elements.depth";
    /// <summary>An element shape was declared inside an element shape (an array of arrays of objects).</summary>
    public const string ElementsNestedCode = "object.shape.elements.nested";
    /// <summary>An object field was declared inside an element shape.</summary>
    public const string ElementsObjectCode = "object.shape.elements.object";
    /// <summary>A graph-function port shape declared an element shape; function ports refuse arrays of objects in this version.</summary>
    public const string FunctionElementsCode = "object.shape.function.elements";

    /// <summary>Named validator codes for a typed <c>core.object.make</c> (Decision 0082, typed make).</summary>
    public const string MakeConfigurationCode = "object.make.configuration";
    /// <summary>
    /// Retired: builds that predate nested make pins refuse an object field with this code. Kept so a test can name the refusal an older build
    /// reports for the current content; this build never reports it.
    /// </summary>
    public const string MakeNestedCode = "object.make.shape.nested";
    /// <summary>Retired like <see cref="MakeNestedCode"/>: the refusal of an array-of-objects field by a build that predates list pins.</summary>
    public const string MakeElementsCode = "object.make.shape.elements";
    /// <summary>
    /// The source wired into a nested-object or list-of-objects pin does not guarantee a shape (an unshaped json source such as project or merge,
    /// or an <c>array&lt;json&gt;</c> that is not a get carrying its item shape). Deliberately stricter than the Output rule: a make constructs.
    /// </summary>
    public const string MakePinShapeCode = "object.make.pin.shape";
    /// <summary>A required field's input pin has no wire; a draftable state that is never publishable.</summary>
    public const string MakeMissingPinCode = "object.make.pin.missing";
    /// <summary>A function-body make declared a nested object or list-of-objects field; bodies make only scalar and scalar-array fields.</summary>
    public const string MakeFunctionCode = "function.object.make.unsupported";

    /// <summary>
    /// The wire type of the input pin a make node exposes for <paramref name="field"/>: the scalar type, <c>array&lt;T&gt;</c> for a
    /// scalar-array field, <c>json</c> for a nested object field and <c>array&lt;json&gt;</c> for an array of objects. Null for a malformed field.
    /// </summary>
    public static string? MakeWireType(JsonObjectFieldShape? field) =>
        field is null ? null :
        IsObjectField(field) && field.Element is null && field.ElementShape is null ? WorkflowDataTypes.Json :
        IsObjectListField(field) && field.Shape is null ? WorkflowDataTypes.JsonArray :
        field.Shape is not null || field.ElementShape is not null ? null :
        IsFieldType(field.Type) && field.Element is null ? field.Type :
        IsArrayField(field) ? WorkflowDataTypes.ArrayOf(field.Element!) : null;

    /// <summary>The input pins of a make node: one per well-formed field, keyed by field ID, in declaration order. Empty without a shape.</summary>
    public static ImmutableArray<WorkflowPort> MakePins(JsonObjectShape? shape) =>
        shape is { Fields.IsDefault: false }
            ? [.. shape.Fields.Where(field => field is { Id.Length: > 0 }).GroupBy(field => field.Id, StringComparer.Ordinal).Select(group => group.First())
                .Select(field => (field.Id, Wire: MakeWireType(field))).Where(pair => pair.Wire is not null).Select(pair => new WorkflowPort(pair.Id, pair.Wire!))]
            : [];

    /// <summary>
    /// The first problem that keeps <paramref name="shape"/> from being the shape of a make node: a missing shape, or any structural problem of
    /// the shape (including its depth rules: one nested level, element shapes only at the top level, no object or list inside an element shape).
    /// Null when a make can assemble every field.
    /// </summary>
    public static ShapeProblem? CheckMakeShape(JsonObjectShape? shape) =>
        shape is null || shape.Fields.IsDefault
            ? new(MakeConfigurationCode, "Declare the fields this make assembles; a make requires 1 to 32 fields.")
            : ValidateIssue(shape);

    /// <summary>A structural problem with a shape and the named code that reports it.</summary>
    public readonly record struct ShapeProblem(string Code, string Message);

    /// <summary>True for an array-of-objects field: <c>type: "array"</c> with an element shape and no scalar element.</summary>
    public static bool IsObjectListField(JsonObjectFieldShape? field) => field is { Type: ArrayFieldType, Element: null, ElementShape: not null };

    /// <summary>True when any field, at any level of <paramref name="shape"/>, declares an element shape.</summary>
    public static bool ContainsElementShape(JsonObjectShape? shape) =>
        shape is { Fields.IsDefault: false } && shape.Fields.Any(field => field is not null && (field.ElementShape is not null || ContainsElementShape(field.Shape)));

    /// <summary>True when <paramref name="field"/> is an array field with a valid scalar element.</summary>
    public static bool IsArrayField(JsonObjectFieldShape? field) => field is { Type: ArrayFieldType } && IsFieldType(field.Element);

    /// <summary>
    /// The wire type a <c>core.object.get</c> of this field produces: the scalar type, or the existing <c>array&lt;T&gt;</c> type for an array
    /// field. Null for a malformed array field (no valid element).
    /// </summary>
    public static string? WireType(JsonObjectFieldShape field) =>
        field.Type == ArrayFieldType ? (IsFieldType(field.Element) ? WorkflowDataTypes.ArrayOf(field.Element!) : IsObjectListField(field) ? WorkflowDataTypes.JsonArray : null) :
        field.Type == ObjectFieldType ? null : field.Type;

    /// <summary>True for a field that carries a nested shape.</summary>
    public static bool IsObjectField(JsonObjectFieldShape? field) => field is { Type: ObjectFieldType, Shape: not null };

    /// <summary>
    /// A type a get node may declare: a scalar or an array of one scalar, or <c>array&lt;json&gt;</c> only together with an item shape (an array
    /// of objects). Never json, and never <c>array&lt;json&gt;</c> without <paramref name="itemShape"/>.
    /// </summary>
    public static bool IsGetDataType(string? type, JsonObjectShape? itemShape = null) =>
        itemShape is null
            ? IsFieldType(type) || WorkflowDataTypes.TryGetArrayElementType(type, out var element) && IsFieldType(element)
            : type == WorkflowDataTypes.JsonArray;

    /// <summary>Why a type and element pair cannot declare a field, or null when it can (used by readers, validation and editing).</summary>
    public static string? FieldTypeProblem(string fieldId, string? type, string? element) => FieldTypeProblem(fieldId, type, element, null);

    /// <summary>As the three-argument form, also checking the nested <paramref name="shape"/>: required by an object, forbidden on anything else.</summary>
    public static string? FieldTypeProblem(string fieldId, string? type, string? element, JsonObjectShape? shape) =>
        FieldTypeProblem(fieldId, type, element, shape, null);

    /// <summary>As the four-argument form, also checking <paramref name="elementShape"/>: only an array may declare one, and it excludes a scalar element.</summary>
    public static string? FieldTypeProblem(string fieldId, string? type, string? element, JsonObjectShape? shape, JsonObjectShape? elementShape)
    {
        if (elementShape is not null)
        {
            if (type != ArrayFieldType) return $"Field '{fieldId}' declares an element shape but is not an array.";
            if (element is not null) return $"Field '{fieldId}' declares both an element type and an element shape; an array holds scalars or objects, not both.";
            return shape is null ? null : $"Field '{fieldId}' declares a shape but is not an object.";
        }
        if (type == ArrayFieldType)
        {
            if (element is null) return $"Field '{fieldId}' is an array and requires an element type; use string, integer, number or boolean.";
            if (!IsFieldType(element)) return $"Field '{fieldId}' has unsupported element type '{element}'; use string, integer, number or boolean.";
            return shape is null ? null : $"Field '{fieldId}' declares a shape but is not an object.";
        }
        if (type == ObjectFieldType)
        {
            if (element is not null) return $"Field '{fieldId}' declares an element type but is not an array.";
            return shape is null ? $"Field '{fieldId}' is an object and requires a shape." : null;
        }
        if (!IsFieldType(type)) return $"Field '{fieldId}' has unsupported type '{type}'; use string, integer, number, boolean, array or object.";
        if (element is not null) return $"Field '{fieldId}' declares an element type but is not an array.";
        return shape is null ? null : $"Field '{fieldId}' declares a shape but is not an object.";
    }

    /// <summary>A stable field ID starts with an ASCII letter and continues with ASCII letters, digits, '-' or '_'.</summary>
    public static bool IsValidFieldId(string? id)
    {
        if (id is not { Length: > 0 and <= JsonObjectShapeLimits.MaximumIdCharacters } || !char.IsAsciiLetter(id[0])) return false;
        foreach (var character in id) if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')) return false;
        return true;
    }

    /// <summary>
    /// Returns the first structural problem with a shape, or null when the shape is well formed: 1 to 32 fields per level, depth at most
    /// <see cref="JsonObjectShapeLimits.MaximumShapeDepth"/>, at most <see cref="JsonObjectShapeLimits.MaximumLeafFields"/> leaf fields in total.
    /// </summary>
    public static string? Validate(JsonObjectShape? shape) => ValidateIssue(shape)?.Message;

    /// <summary>As <see cref="Validate"/>, with the named code of the problem (<c>object.shape</c> unless one of the element-shape codes applies).</summary>
    public static ShapeProblem? ValidateIssue(JsonObjectShape? shape)
    {
        var leaves = 0;
        return ValidateLevel(shape, 1, string.Empty, ref leaves, ShapeLevel.Top);
    }

    /// <summary>
    /// Validates the item shape of an array of objects on its own (a get's <c>itemShape</c>): well formed as an element level, so no object
    /// field, no element shape, 1 to 32 scalar and scalar-array fields.
    /// </summary>
    public static ShapeProblem? ValidateElementShape(JsonObjectShape? shape)
    {
        var leaves = 0;
        return ValidateLevel(shape, MaximumDepthForElements, "[].", ref leaves, ShapeLevel.Element);
    }

    private const int MaximumDepthForElements = JsonObjectShapeLimits.MaximumShapeDepth;

    private enum ShapeLevel { Top, Nested, Element }

    private static ShapeProblem Problem(string message) => new("object.shape", message);

    private static ShapeProblem? ValidateLevel(JsonObjectShape? shape, int depth, string prefix, ref int leaves, ShapeLevel level)
    {
        if (shape is null || shape.Fields.IsDefault) return Problem("A JSON object shape requires a field list.");
        if (shape.Fields.Length is 0 or > JsonObjectShapeLimits.MaximumFields)
            return Problem($"A JSON object shape requires 1 to {JsonObjectShapeLimits.MaximumFields} fields.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in shape.Fields)
        {
            if (field is null) return Problem("A JSON object shape field cannot be null.");
            var label = prefix + field.Id;
            if (!IsValidFieldId(field.Id))
                return Problem($"Field ID '{label}' must be 1 to {JsonObjectShapeLimits.MaximumIdCharacters} ASCII letters, digits, '-' or '_' and start with a letter.");
            if (!ids.Add(field.Id)) return Problem($"Field ID '{label}' is declared more than once.");
            if (string.IsNullOrWhiteSpace(field.Name) || field.Name.Length > JsonObjectShapeLimits.MaximumNameCharacters)
                return Problem($"Field '{label}' needs a display name of 1 to {JsonObjectShapeLimits.MaximumNameCharacters} characters.");
            if (field.ElementShape is not null)
            {
                if (field.Type != ArrayFieldType) return new(ElementsTypeCode, FieldTypeProblem(label, field.Type, field.Element, field.Shape, field.ElementShape)!);
                if (field.Element is not null) return new(ElementsExclusiveCode, FieldTypeProblem(label, field.Type, field.Element, field.Shape, field.ElementShape)!);
                if (field.Shape is not null) return Problem(FieldTypeProblem(label, field.Type, field.Element, field.Shape, field.ElementShape)!);
                if (level == ShapeLevel.Element)
                    return new(ElementsNestedCode, $"Field '{label}' is an array of arrays of objects; an element shape cannot declare another element shape.");
                if (level == ShapeLevel.Nested)
                    return new(ElementsDepthCode, $"Field '{label}' declares an element shape below the top level; an array of objects is allowed only at the top level of a shape.");
                if (++leaves > JsonObjectShapeLimits.MaximumLeafFields)
                    return Problem($"A JSON object shape can declare at most {JsonObjectShapeLimits.MaximumLeafFields} leaf fields across all levels; a scalar, an array of scalars or an array of objects is one leaf, and an element shape's fields count once.");
                if (ValidateLevel(field.ElementShape, depth + 1, label + "[].", ref leaves, ShapeLevel.Element) is { } elementProblem) return elementProblem;
                continue;
            }
            if (level == ShapeLevel.Element && field.Type == ObjectFieldType)
                return new(ElementsObjectCode, $"Field '{label}' is an object inside an element shape; an array of objects holds scalar and scalar-array fields only.");
            if (FieldTypeProblem(label, field.Type, field.Element, field.Shape) is { } typeProblem) return Problem(typeProblem);
            if (field.Type == ObjectFieldType)
            {
                if (depth >= JsonObjectShapeLimits.MaximumShapeDepth)
                    return Problem($"Field '{label}' nests deeper than {JsonObjectShapeLimits.MaximumShapeDepth} levels; an object field cannot contain another object field.");
                if (ValidateLevel(field.Shape, depth + 1, label + ".", ref leaves, ShapeLevel.Nested) is { } nestedProblem) return nestedProblem;
            }
            else if (++leaves > JsonObjectShapeLimits.MaximumLeafFields)
                return Problem($"A JSON object shape can declare at most {JsonObjectShapeLimits.MaximumLeafFields} leaf fields across all levels; a scalar or an array of scalars is one leaf.");
        }
        return null;
    }

    /// <summary>
    /// Shape-to-shape compatibility for a value that flows from <paramref name="source"/> into <paramref name="target"/>.
    /// Objects are closed, so the two shapes must declare exactly the same stable field IDs with the same scalar types; display
    /// names and declaration order are ignored. A field the source may omit cannot feed a field the target requires.
    /// Returns a clear error or null when compatible.
    /// </summary>
    public static string? CheckCompatible(JsonObjectShape source, JsonObjectShape target) => CheckCompatible(source, target, 1, string.Empty);

    private static string? CheckCompatible(JsonObjectShape source, JsonObjectShape target, int depth, string prefix)
    {
        if (depth > JsonObjectShapeLimits.MaximumShapeDepth) return $"Field '{prefix.TrimEnd('.')}' nests deeper than {JsonObjectShapeLimits.MaximumShapeDepth} levels.";
        foreach (var field in source.Fields)
        {
            var label = prefix + field.Id;
            var counterpart = Find(target, field.Id);
            if (counterpart is null) return $"Field '{label}' is declared by the source shape but not by the target shape, so the closed target would reject it.";
            if (counterpart.Type != field.Type) return $"Field '{label}' is {Describe(field)} in the source shape but {Describe(counterpart)} in the target shape.";
            if (!string.Equals(counterpart.Element, field.Element, StringComparison.Ordinal))
                return $"Field '{label}' is {Describe(field)} in the source shape but {Describe(counterpart)} in the target shape.";
            if (!field.Required && counterpart.Required) return $"Field '{label}' is optional in the source shape but required by the target shape.";
            if (field.ElementShape is not null || counterpart.ElementShape is not null)
            {
                if (field.ElementShape is null || counterpart.ElementShape is null)
                    return $"Field '{label}' is {Describe(field)} in the source shape but {Describe(counterpart)} in the target shape.";
                if (CheckCompatible(field.ElementShape, counterpart.ElementShape, depth + 1, label + "[].") is { } element) return element;
                continue;
            }
            if (field.Type != ObjectFieldType) continue;
            if (field.Shape is null || counterpart.Shape is null) return $"Field '{label}' is an object without a shape.";
            if (CheckCompatible(field.Shape, counterpart.Shape, depth + 1, label + ".") is { } nested) return nested;
        }
        foreach (var field in target.Fields)
            if (Find(source, field.Id) is null) return $"Field '{prefix}{field.Id}' is declared by the target shape but not by the source shape.";
        return null;
    }

    private static string Describe(JsonObjectFieldShape field) =>
        field.Type == ArrayFieldType ? (field.ElementShape is not null ? "an array of objects" : $"an array of {field.Element}") : field.Type == ObjectFieldType ? "an object" : field.Type;

    /// <summary>
    /// Assembles the value of a make node: <paramref name="values"/> holds the typed value of every wired pin keyed by field ID (string, long,
    /// double, bool, a <see cref="JsonElement"/> array for an array field or a list of objects, or a <see cref="JsonElement"/> object for a nested object), and a field with no entry is absent. The object is written once and then goes through
    /// <see cref="TryCanonicalize"/>, so keys are ordinal, scalars use the shared encoder and the 16 KiB cap applies to the canonical text;
    /// a null value, a value of the wrong type, a required field without a value and an undeclared key are refused.
    /// </summary>
    public static bool TryMake(JsonObjectShape shape, IReadOnlyDictionary<string, object?> values, out string canonical, out string? error)
    {
        canonical = string.Empty;
        if (CheckMakeShape(shape) is { } shapeProblem) { error = shapeProblem.Message; return false; }
        foreach (var key in values.Keys)
            if (Find(shape, key) is null) { error = $"Field '{Safe(key)}' is not declared by the shape."; return false; }
        using var stream = new MemoryStream();
        try
        {
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var field in shape.Fields)
                {
                    if (!values.TryGetValue(field.Id, out var value))
                    {
                        if (!field.Required) continue;
                        error = $"Required field '{field.Id}' is missing.";
                        return false;
                    }
                    writer.WritePropertyName(field.Id);
                    if (!TryWriteMakeValue(writer, field, value, out error)) return false;
                }
                writer.WriteEndObject();
            }
        }
        catch (InvalidOperationException)
        {
            error = "The value contains text that is not valid Unicode (an unpaired surrogate escape).";
            return false;
        }
        catch (ArgumentException)
        {
            error = "The value contains text that is not valid Unicode (an unpaired surrogate escape).";
            return false;
        }
        return TryCanonicalize(shape, System.Text.Encoding.UTF8.GetString(stream.ToArray()), out canonical, out error);
    }

    private static bool IsWellFormedUtf16(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1])) index++;
            else if (char.IsSurrogate(text[index])) return false;
        }
        return true;
    }

    private static bool TryWriteMakeValue(Utf8JsonWriter writer, JsonObjectFieldShape field, object? value, out string? error)
    {
        error = null;
        switch (value)
        {
            case null:
                error = $"Field '{field.Id}' has no value; a make never writes null.";
                return false;
            case string text when field.Type == WorkflowDataTypes.String:
                // The writer would silently replace an unpaired surrogate; a make refuses it, as reading one back from a document does.
                if (!IsWellFormedUtf16(text)) { error = "The value contains text that is not valid Unicode (an unpaired surrogate escape)."; return false; }
                writer.WriteStringValue(text);
                return true;
            case long integer when field.Type == WorkflowDataTypes.Integer: writer.WriteNumberValue(integer); return true;
            case double number when field.Type == WorkflowDataTypes.Number:
                if (!double.IsFinite(number)) { error = $"Field '{field.Id}' must be a finite number."; return false; }
                writer.WriteNumberValue(number);
                return true;
            case bool flag when field.Type == WorkflowDataTypes.Boolean: writer.WriteBooleanValue(flag); return true;
            case JsonElement { ValueKind: JsonValueKind.Array } items when field.Type == ArrayFieldType: items.WriteTo(writer); return true;
            // A nested object arrives as the canonical JSON of its source; canonicalization below validates it against the nested shape.
            case JsonElement { ValueKind: JsonValueKind.Object } nested when field.Type == ObjectFieldType: nested.WriteTo(writer); return true;
            default:
                error = $"Field '{field.Id}' must be {(field.Type is ArrayFieldType or ObjectFieldType ? Describe(field) : $"{Article(field.Type)} {field.Type} value")}.";
                return false;
        }
    }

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
            using (var writer = new Utf8JsonWriter(stream)) WriteObject(writer, shape, document.RootElement);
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
    /// The well-formed object shape a data source guarantees on its <c>out</c> pin: a shaped Input's <c>inputShape</c>, the
    /// <c>objectMake</c> shape of a make node (any shape <see cref="CheckMakeShape"/> accepts), or the <c>outputShape</c> of the single Output of a pinned schema 2.0 child behind a workflow call. Other nodes, including pure
    /// JSON transforms, guarantee no shape. Null when the source declares none.
    /// </summary>
    public static JsonObjectShape? SourceShape(WorkflowDefinition definition, PortReference source)
    {
        if (definition.Nodes is not null && definition.Nodes.TryGetValue(source.NodeId, out var callNode) && callNode?.Type == NodeTypes.FunctionCall)
            return FunctionCallOutputShape(callNode, source.PortId);
        if (source.PortId == ForEachItemPort && definition.Nodes is not null && definition.Nodes.TryGetValue(source.NodeId, out var forEachNode) && forEachNode?.Type == NodeTypes.ForEach)
            return ForEachItemShape(definition, source.NodeId);
        if (source.PortId != "out" || definition.Nodes is null || !definition.Nodes.TryGetValue(source.NodeId, out var node) || node is null) return null;
        var shape = node.Type switch
        {
            NodeTypes.Input => node.InputShape,
            NodeTypes.WorkflowCall when node.WorkflowCall?.Definition is { SchemaVersion: WorkflowSchemaVersions.UnifiedWorkflowGraph, Nodes: { } childNodes } =>
                SingleJsonOutputShape(childNodes.Values),
            // A make guarantees exactly the shape it declares, provided it is well formed (the output is canonicalized against it).
            NodeTypes.ObjectMake when CheckMakeShape(node.ObjectMake) is null => node.ObjectMake,
            _ => null
        };
        return shape is not null && Validate(shape) is null ? shape : null;
    }

    private const string ForEachItemPort = "item";

    /// <summary>
    /// The derived shape of the <c>item</c> port of a For Each whose <c>array</c> input wire comes directly from a get that declares an item
    /// shape (an array of objects): that item shape. One hop only, persisted nowhere, and the pin itself stays plain <c>json</c>; the shape
    /// is used by typed reads (the validator, the runtime and the edit guards share this one derivation). Null otherwise.
    /// </summary>
    public static JsonObjectShape? ForEachItemShape(WorkflowDefinition definition, string forEachNodeId) =>
        ForEachItemSource(definition, forEachNodeId) is { } get ? get.ObjectGet!.ItemShape : null;

    /// <summary>The get node (with its configuration) that feeds a For Each array with an item shape, or null when the derived arm does not apply.</summary>
    public static NodeDefinition? ForEachItemSource(WorkflowDefinition definition, string forEachNodeId)
    {
        if (definition.Nodes is null || definition.Connections is null || !definition.Nodes.TryGetValue(forEachNodeId, out var forEach) ||
            forEach is not { Type: NodeTypes.ForEach } || (forEach.ArrayElementType ?? WorkflowDataTypes.Json) != WorkflowDataTypes.Json) return null;
        var wire = definition.Connections.Values.FirstOrDefault(edge => edge?.Kind == "data" && edge.Target?.NodeId == forEachNodeId && edge.Target.PortId == "array");
        if (wire?.Source is not { PortId: "out" } source || !definition.Nodes.TryGetValue(source.NodeId, out var get) ||
            get is not { Type: NodeTypes.ObjectGet, ObjectGet: { ItemShape: { } itemShape, Path: null, DataType: WorkflowDataTypes.JsonArray } }) return null;
        return ValidateElementShape(itemShape) is null ? get : null;
    }

    /// <summary>The shape a function-call output pin guarantees: the declared shape of a json port of the pinned function; null otherwise.</summary>
    private static JsonObjectShape? FunctionCallOutputShape(NodeDefinition call, string portId) =>
        call.GraphFunction?.Definition?.Outputs is { } outputs && outputs.TryGetValue(portId, out var port) &&
        port is { DataType: WorkflowDataTypes.Json, Shape: { } shape } && Validate(shape) is null && !ContainsElementShape(shape) ? shape : null;

    /// <summary>The shape a function-call input pin requires: the declared shape of a json input port of the pinned function; null otherwise.</summary>
    public static JsonObjectShape? FunctionCallInputShape(NodeDefinition call, string portId) =>
        call.GraphFunction?.Definition?.Inputs is { } inputs && inputs.TryGetValue(portId, out var port) &&
        port is { DataType: WorkflowDataTypes.Json, Shape: { } shape } && Validate(shape) is null && !ContainsElementShape(shape) ? shape : null;

    /// <summary>
    /// The shape guaranteed on a pin inside a function body: a FunctionInput whose declared port is a shaped json port, or a make node whose
    /// well-formed shape holds only scalar and scalar-array fields (function ports declare no nested objects or element shapes, so a body make
    /// that declares them guarantees nothing here and is refused by the body validator).
    /// </summary>
    public static JsonObjectShape? SourceShape(GraphFunctionDefinition function, PortReference source)
    {
        if (source.PortId != "out" || function.Nodes is null || function.Inputs is null ||
            !function.Nodes.TryGetValue(source.NodeId, out var node) || node is null) return null;
        if (node.Type == NodeTypes.ObjectMake)
            return node.ObjectMake is { } made && CheckMakeShape(made) is null && !made.Fields.Any(field => IsObjectField(field) || IsObjectListField(field)) ? made : null;
        return node is { Type: NodeTypes.FunctionInput, FunctionPortId: { } portId } &&
               function.Inputs.TryGetValue(portId, out var port) && port is { DataType: WorkflowDataTypes.Json, Shape: { } shape } &&
               Validate(shape) is null && !ContainsElementShape(shape) && (node.OutputDataType ?? port.DataType) == WorkflowDataTypes.Json ? shape : null;
    }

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
            return root.ValueKind != JsonValueKind.Object ? "The value must be a JSON object." : ValidateObject(shape, root, string.Empty, 1);
        }
    }

    private static string? ValidateObject(JsonObjectShape shape, JsonElement value, string prefix, int depth)
    {
        if (depth > JsonObjectShapeLimits.MaximumShapeDepth) return $"The value nests deeper than {JsonObjectShapeLimits.MaximumShapeDepth} levels.";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return $"Field '{prefix}{Safe(property.Name)}' appears more than once.";
            var field = Find(shape, property.Name);
            if (field is null) return $"Field '{prefix}{Safe(property.Name)}' is not declared by the shape.";
            var label = prefix + field.Id;
            if (field.Type == ObjectFieldType)
            {
                if (property.Value.ValueKind != JsonValueKind.Object) return $"Field '{label}' must be an object.";
                if (field.Shape is null) return $"Field '{label}' is an object and requires a shape.";
                if (ValidateObject(field.Shape, property.Value, label + ".", depth + 1) is { } nested) return nested;
            }
            else if (field.Type == ArrayFieldType)
            {
                if (property.Value.ValueKind != JsonValueKind.Array) return $"Field '{label}' must be an array of {(field.ElementShape is not null ? "objects" : field.Element + " values")}.";
                if (property.Value.GetArrayLength() > JsonObjectShapeLimits.MaximumArrayItems)
                    return $"Field '{label}' may hold at most {JsonObjectShapeLimits.MaximumArrayItems} items.";
                var index = 0;
                foreach (var item in property.Value.EnumerateArray())
                {
                    if (field.ElementShape is { } elementShape)
                    {
                        // An item is one closed object: null and non-objects are refused, and a problem names the item and the field (items[2].zip).
                        if (item.ValueKind != JsonValueKind.Object) return $"Field '{label}' item {index} must be an object.";
                        if (ValidateObject(elementShape, item, $"{label}[{index}].", depth + 1) is { } itemProblem) return itemProblem;
                    }
                    else if (!MatchesType(item, field.Element!)) return $"Field '{label}' item {index} must be {Article(field.Element!)} {field.Element} value.";
                    index++;
                }
            }
            else if (!MatchesType(property.Value, field.Type))
                return $"Field '{label}' must be {Article(field.Type)} {field.Type} value.";
        }
        foreach (var field in shape.Fields)
            if (field.Required && !seen.Contains(field.Id)) return $"Required field '{prefix}{field.Id}' is missing.";
        return null;
    }

    /// <summary>Reads one declared top-level field as its typed value (string, long, double, bool, or a <see cref="JsonElement"/> array for an array field); false when absent.</summary>
    public static bool TryReadField(JsonObjectShape shape, string json, string fieldId, out object? value, out string? error) =>
        TryReadField(shape, json, fieldId, null, out value, out error);

    /// <summary>
    /// Reads the leaf at <paramref name="fieldId"/> followed by the descendant IDs in <paramref name="path"/> as its typed value. The whole
    /// value is validated first; an absent optional intermediate or leaf is an error, and a path that ends at an object or passes through a
    /// non-object is refused.
    /// </summary>
    public static bool TryReadField(JsonObjectShape shape, string json, string fieldId, ImmutableArray<string>? path, out object? value, out string? error)
    {
        value = null;
        error = ValidateValue(shape, json);
        if (error is not null) return false;
        string[] segments = [fieldId, .. path is { IsDefault: false } steps ? steps : []];
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = JsonObjectShapeLimits.MaximumDepth });
        var current = shape;
        var element = document.RootElement;
        var label = string.Empty;
        for (var index = 0; index < segments.Length; index++)
        {
            var field = Find(current, segments[index]);
            label = index == 0 ? segments[0] : $"{label}.{segments[index]}";
            if (field is null) { error = $"Field '{label}' is not declared by the shape."; return false; }
            var last = index == segments.Length - 1;
            if (!last && !IsObjectField(field))
            {
                error = IsObjectListField(field)
                    ? $"Field '{label}' is an array of objects, so it has no field '{segments[index + 1]}'; read the array, iterate it with For Each and read the item."
                    : $"Field '{label}' is not an object, so it has no field '{segments[index + 1]}'.";
                return false;
            }
            if (!element.TryGetProperty(field.Id, out var child))
            {
                error = $"Field '{label}' is absent from the object.";
                return false;
            }
            if (!last) { current = field.Shape!; element = child; continue; }
            if (field.Type == ObjectFieldType)
            {
                error = $"Field '{label}' is an object; read one of its fields with a path, because a get never returns json.";
                return false;
            }
            return TryReadLeaf(field, child, out value, out error);
        }
        error = "A field to read is required.";
        return false;
    }

    private static bool TryReadLeaf(JsonObjectFieldShape field, JsonElement element, out object? value, out string? error)
    {
        value = null;
        error = null;
        if (field.Type == ArrayFieldType)
        {
            // The same normalization every typed array in the graph uses; the canonical text is already bounded by the shape checks.
            // An array of objects is an array<json> whose every item was just validated against the element shape.
            try
            {
                if (!WorkflowArrayLiteral.TryNormalizeValue(field.ElementShape is not null ? WorkflowDataTypes.Json : field.Element!, element.GetRawText(), out var normalized, out error)) return false;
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

    /// <summary>The dotted id path a get reads, used in messages: <c>customer.name</c>, or just the field ID for a flat read.</summary>
    public static string GetLabel(ObjectGetConfiguration get) =>
        get.Path is { IsDefault: false } steps ? string.Join('.', steps.Insert(0, get.FieldId)) : get.FieldId;

    /// <summary>A problem with where an object get reads: the member that is wrong ("" for the node, else fieldId, path or dataType) and why.</summary>
    public readonly record struct GetSourceProblem(string Member, string Message);

    /// <summary>
    /// Checks a get configuration against the connected <paramref name="source"/> shape: every step of the id path must exist and every
    /// step before the last must be an object field; the last must be a leaf whose wire type is the configured data type. Null when it resolves.
    /// </summary>
    public static GetSourceProblem? CheckGetSource(JsonObjectShape? source, ObjectGetConfiguration get, string missingSourceMessage)
    {
        if (source is null) return new(string.Empty, missingSourceMessage);
        string[] segments = [get.FieldId, .. get.Path is { IsDefault: false } steps ? steps : []];
        var current = source;
        var label = string.Empty;
        for (var index = 0; index < segments.Length; index++)
        {
            label = index == 0 ? segments[0] : $"{label}.{segments[index]}";
            var field = Find(current, segments[index]);
            var member = index == 0 ? "fieldId" : "path";
            if (field is null) return new(member, $"The connected shape declares no field '{label}'.");
            if (index < segments.Length - 1)
            {
                if (!IsObjectField(field)) return new("path", $"Field '{label}' is not an object, so it has no field '{segments[index + 1]}'.");
                current = field.Shape!;
                continue;
            }
            if (field.Type == ObjectFieldType)
                return new("path", $"Field '{label}' is an object; read one of its fields with a path, because a get never returns json.");
            if (WireType(field) != get.DataType)
                return new("dataType", $"Field '{label}' is {WireType(field) ?? field.Type} in the connected shape, not {get.DataType}.");
            if (IsObjectListField(field))
            {
                if (get.ItemShape is null)
                    return new("itemShape", $"Field '{label}' is an array of objects; a get of it needs the item shape declared by the connected shape.");
                if (!field.ElementShape!.Equals(get.ItemShape))
                    return new("itemShape", $"The item shape of this get does not match the element shape of field '{label}' in the connected shape.");
            }
            else if (get.ItemShape is not null)
                return new("itemShape", $"Field '{label}' is not an array of objects, so this get cannot declare an item shape.");
        }
        return null;
    }

    /// <summary>
    /// True when a get configuration is well formed on its own: a valid field ID, a scalar or scalar-array type (never json), and either no
    /// path or a non-empty path of valid descendant IDs that fits the shape depth.
    /// </summary>
    public static bool IsValidGetConfiguration(ObjectGetConfiguration? get) =>
        get is not null && IsValidFieldId(get.FieldId) && IsGetDataType(get.DataType, get.ItemShape) &&
        (get.ItemShape is null ? get.Path is not { } path || !path.IsDefault && path.Length is >= 1 and <= JsonObjectShapeLimits.MaximumShapeDepth - 1 && path.All(IsValidFieldId)
            : get.Path is null && ValidateElementShape(get.ItemShape) is null);

    /// <summary>Writes an already validated object with keys in ordinal ID order at this level and, recursively, at every nested level.</summary>
    private static void WriteObject(Utf8JsonWriter writer, JsonObjectShape shape, JsonElement value)
    {
        writer.WriteStartObject();
        foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
        {
            writer.WritePropertyName(property.Name);
            var field = Find(shape, property.Name)!;
            if (field.Type == ObjectFieldType) WriteObject(writer, field.Shape!, property.Value);
            else if (field.Type == ArrayFieldType)
            {
                writer.WriteStartArray();
                foreach (var item in property.Value.EnumerateArray())
                    if (field.ElementShape is not null) WriteObject(writer, field.ElementShape, item);
                    else WriteScalar(writer, field.Element!, item);
                writer.WriteEndArray();
            }
            else WriteScalar(writer, field.Type, property.Value);
        }
        writer.WriteEndObject();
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

/// <summary>
/// Configuration of a <see cref="NodeTypes.ObjectGet"/> node: the stable top-level field ID and the scalar or scalar-array wire type of
/// the leaf, derived from the shape. A nested read adds <see cref="Path"/>.
/// </summary>
public sealed record ObjectGetConfiguration(
    [property: JsonPropertyName("fieldId"), JsonRequired] string FieldId,
    [property: JsonPropertyName("dataType"), JsonRequired] string DataType)
{
    /// <summary>
    /// The descendant field IDs below <see cref="FieldId"/> for a nested read (<c>fieldId</c> is the top-level ID); null for a flat read.
    /// <see cref="DataType"/> is always the leaf's wire type, never json. An init-only member so a flat read keeps its bytes and hash and
    /// an older strict reader rejects the unknown member instead of reading the object field as a scalar (Decision 0082).
    /// </summary>
    [JsonPropertyName("path"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<string>? Path { get; init; }

    /// <summary>
    /// For a get of an array-of-objects field (<see cref="DataType"/> <c>array&lt;json&gt;</c>), the element shape of that field; it must equal the
    /// connected shape's <see cref="JsonObjectFieldShape.ElementShape"/>. Null on every other get. Declared after <see cref="Path"/> and
    /// init-only so a null value is omitted and every existing get keeps its bytes and hash; an older strict reader rejects the unknown member.
    /// </summary>
    [JsonPropertyName("itemShape"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObjectShape? ItemShape { get; init; }

    public bool Equals(ObjectGetConfiguration? other) =>
        other is not null && FieldId == other.FieldId && DataType == other.DataType && Equals(ItemShape, other.ItemShape) &&
        (Path is null ? other.Path is null : other.Path is { } otherPath && !Path.Value.IsDefault && !otherPath.IsDefault && Path.Value.SequenceEqual(otherPath));

    public override int GetHashCode() => HashCode.Combine(FieldId, DataType, Path is { IsDefault: false } path ? path.Aggregate(0, HashCode.Combine) : 0, ItemShape);
}
