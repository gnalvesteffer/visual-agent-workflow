using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VisualAgentWorkflow.Core;

/// <summary>
/// One persisted-format capability that a reader must understand to load content that uses it. A marker is a
/// JSON path pattern over the persisted shape: <c>**.outputShape</c> matches a non-null member at any depth,
/// <c>*</c> matches exactly one segment, and <c>path=value</c> matches a string value (for type identifiers).
/// </summary>
public sealed record ReaderFeature(string Id, string DisplayName, ImmutableArray<string> Markers);

/// <summary>Thrown instead of a generic JSON error when strict loading fails on a marker of a known newer feature.</summary>
public sealed class NewerReaderFeatureException : JsonException
{
    /// <summary>Stable diagnostic code for older-reader failures.</summary>
    public const string Code = "reader.feature.unsupported";

    public NewerReaderFeatureException(ReaderFeature feature, JsonException inner)
        : base($"requires newer reader: {feature.Id}", inner.Path, inner.LineNumber, inner.BytePositionInLine, inner) =>
        Feature = feature;

    public ReaderFeature Feature { get; }
}

/// <summary>
/// Small data-driven registry of newer-format features. A loader that rejects content with
/// <c>UnmappedMemberHandling.Disallow</c> classifies the failure here: a known marker yields the named diagnostic,
/// anything else keeps the generic error. Adding a feature is one row in <see cref="Default"/>.
/// The registry has value only in builds that contain a row, so a build that predates a feature reports it only if it
/// shipped the row first; this build knows its own features and loads them.
/// </summary>
public sealed class ReaderFeatureRegistry(IEnumerable<ReaderFeature> features)
{
    private static readonly AsyncLocal<ReaderFeatureRegistry?> Scoped = new();
    private static readonly Regex SegmentPattern = new(@"\['([^']*)'\]|\.([^.\[]+)", RegexOptions.CultureInvariant);

    public static ReaderFeatureRegistry Default { get; } = new(
    [
        new("shaped-json-output", "JSON object shape on a node Output", ["**.outputShape"]),
        new("shaped-json-function-ports", "JSON object shape and json type on graph-function ports",
            ["**.inputs.*.shape", "**.outputs.*.shape", "**.inputs.*.dataType=json", "**.outputs.*.dataType=json"]),
        // `element` is the last path segment of a new member inside any shape (inputShape, outputShape or a port shape), so one marker
        // covers every carrier; array indices never appear in a path. A reader without this row sees only a generic JSON error.
        new("shaped-json-array-fields", "Array fields in JSON object shapes", ["**.fields.element"]),
        // One row for the nested-fields feature, two markers: `shape` is the last segment of a new member of a field (a port's own shape ends in
        // `<port>.shape`, so `inputs.*.shape` never matches `fields.shape`; the one ambiguous spelling is a port literally named "fields", which the
        // earlier function-ports row names first), and `path` is the new member of a get configuration. Both fail a strict older load.
        new("shaped-json-nested-fields", "Nested object fields in JSON object shapes and typed nested reads", ["**.fields.shape", "**.objectGet.path"]),
        // Arrays of objects: `elementShape` is the last segment of a new member of a field, `itemShape` of a get configuration. One row, because a
        // build ships both members or neither. A function port never carries either (function ports refuse element shapes), so no port row is involved.
        new("shaped-json-array-of-objects", "Arrays of objects in JSON object shapes and typed item reads", ["**.fields.elementShape", "**.objectGet.itemShape"]),
        // Type-value markers cannot fail a strict load (a node type is just a string); an older reader rejects them in
        // validation as node.unsupported, which names this feature through FeatureForNodeType.
        new("for-each", "Typed For Each and Break nodes", [$"**.type={NodeTypes.ForEach}", $"**.type={NodeTypes.Break}"]),
        // Inline Sequence in For Each (Decision 0070): the marker is a new member of a node, so a strict older reader fails on `forEach` itself
        // (path `nodes.<id>.forEach`), not on its `bodySequence` child; the marker therefore names the member under `nodes.*`, which
        // also keeps a node whose id is "forEach" from matching. Required-feature derivation matches the same path.
        new("for-each-body-sequence", "Inline Sequence in a For Each body", ["**.nodes.*.forEach"]),
        // Typed Make object: two rows, the node row first. A type value cannot fail a strict load, so an older reader that sees only the node
        // type reports node.unsupported, which names this row through FeatureForNodeType. The member row names the strict-load failure on the
        // `objectMake` member (the last path segment of a new node member, ahead of the shape's own members, so the shape rows never match first).
        new("object-make-node", "Typed Make object node", [$"**.type={NodeTypes.ObjectMake}"]),
        new("object-make-shape", "Typed Make object shape on a node", ["**.objectMake"]),
        // `mode` is the last segment of a new member of a Wait node's `wait` configuration (nodes.<id>.wait.mode). An older strict reader
        // fails on it; an older validator never sees it. No other node member is named `wait`, so no earlier row can match first. The one ambiguous spelling is a node whose id is "wait" with a stray `mode` member, which has no feature to name anyway.
        new("latent-wait", "Latent Wait mode on a Wait node", ["**.wait.mode"])
    ]);

    /// <summary>The registry loaders consult: a scoped override (tests, hosts) or <see cref="Default"/>.</summary>
    public static ReaderFeatureRegistry Current => Scoped.Value ?? Default;

    public ImmutableArray<ReaderFeature> Features { get; } = [.. features];

    /// <summary>Makes <paramref name="registry"/> current for this async flow until disposed. Intended for tests and embedding hosts.</summary>
    public static IDisposable Use(ReaderFeatureRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var previous = Scoped.Value;
        Scoped.Value = registry;
        return new Restore(previous);
    }

    /// <summary>Deserializes with <paramref name="options"/>, converting a known-newer-feature failure to the named diagnostic.</summary>
    public static T? Deserialize<T>(string json, JsonSerializerOptions options)
    {
        try { return JsonSerializer.Deserialize<T>(json, options); }
        catch (JsonException exception) when (Current.Classify(exception) is { } feature)
        { throw new NewerReaderFeatureException(feature, exception); }
    }

    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json, JsonSerializerOptions options)
    {
        try { return JsonSerializer.Deserialize<T>(utf8Json, options); }
        catch (JsonException exception) when (Current.Classify(exception) is { } feature)
        { throw new NewerReaderFeatureException(feature, exception); }
    }

    /// <summary>The feature whose member marker caused an unmapped-member failure, or null for any other failure.</summary>
    public ReaderFeature? Classify(JsonException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is NewerReaderFeatureException known) return known.Feature;
        var segments = Segments(exception.Path);
        if (segments.Length == 0) return null;
        // System.Text.Json names the unmapped member in quotes; a type or value error on the same path must not match.
        return Features.FirstOrDefault(feature => feature.Markers.Any(marker => !marker.Contains('=') &&
            Matches(marker.Split('.'), segments) && exception.Message.Contains($"'{segments[^1]}'", StringComparison.Ordinal)));
    }

    /// <summary>The feature whose <c>**.type=</c> marker names <paramref name="nodeType"/>, or null when it is not a registered node type.</summary>
    public ReaderFeature? FeatureForNodeType(string? nodeType) => nodeType is null ? null : Features.FirstOrDefault(feature =>
        feature.Markers.Any(marker => marker.StartsWith("**.type=", StringComparison.Ordinal) &&
            string.Equals(marker["**.type=".Length..], nodeType, StringComparison.Ordinal)));

    /// <summary>Ids of registry features the content uses, derived from its serialized shape. Persisted formats are unchanged.</summary>
    public ImmutableArray<string> RequiredFeatures(JsonElement content)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        Walk(content, [], used);
        return [.. used.Order(StringComparer.Ordinal)];
    }

    private void Walk(JsonElement element, List<string> path, HashSet<string> used)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    path.Add(property.Name);
                    Record(property.Value, path, used);
                    Walk(property.Value, path, used);
                    path.RemoveAt(path.Count - 1);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) Walk(item, path, used);
                break;
        }
    }

    private void Record(JsonElement value, List<string> path, HashSet<string> used)
    {
        if (value.ValueKind == JsonValueKind.Null) return;
        foreach (var feature in Features)
            foreach (var marker in feature.Markers)
            {
                var separator = marker.IndexOf('=');
                var expected = separator < 0 ? null : marker[(separator + 1)..];
                var pattern = (separator < 0 ? marker : marker[..separator]).Split('.');
                if (Matches(pattern, [.. path]) &&
                    (expected is null || value.ValueKind == JsonValueKind.String && value.GetString() == expected))
                    used.Add(feature.Id);
            }
    }

    private static bool Matches(string[] pattern, string[] path)
    {
        var anyDepth = pattern is ["**", ..];
        var fixedPattern = anyDepth ? pattern[1..] : pattern;
        if (path.Length < fixedPattern.Length || !anyDepth && path.Length != fixedPattern.Length) return false;
        var offset = path.Length - fixedPattern.Length;
        return fixedPattern.Select((part, index) => part == "*" || part == path[offset + index]).All(match => match);
    }

    private static string[] Segments(string? path) => string.IsNullOrEmpty(path) ? [] :
        [.. SegmentPattern.Matches(path).Select(match => match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value)];

    private sealed class Restore(ReaderFeatureRegistry? previous) : IDisposable
    {
        public void Dispose() => Scoped.Value = previous;
    }
}

/// <summary>Capability markers derived from content; nothing here is persisted or hashed.</summary>
public static class WorkflowRequiredFeatures
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { MaxDepth = 64 };

    public static ImmutableArray<string> Of(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return ReaderFeatureRegistry.Current.RequiredFeatures(JsonSerializer.SerializeToElement(definition, Options));
    }

    public static ImmutableArray<string> Of(GraphFunctionDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return ReaderFeatureRegistry.Current.RequiredFeatures(JsonSerializer.SerializeToElement(definition, Options));
    }

    public static ImmutableArray<string> Of(WorkflowPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return Of(package.Definition);
    }
}
