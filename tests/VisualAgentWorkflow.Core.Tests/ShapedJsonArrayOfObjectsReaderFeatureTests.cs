using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// The 2026-12-03 arrays-of-objects ruling for readers: an older strict reader must fail closed on <c>elementShape</c> and on
/// <c>objectGet.itemShape</c>, and a build that carries the <c>shaped-json-array-of-objects</c> row names the feature. Older readers are
/// simulated with strict pre-change records fed with the real serialized text of this build.
/// </summary>
public sealed class ShapedJsonArrayOfObjectsReaderFeatureTests
{
    private const string Row = "shaped-json-array-of-objects";

    /// <summary>A build that ships <c>element</c> and <c>shape</c> (nested objects) but not <c>elementShape</c>.</summary>
    private sealed record NestedField(
        [property: JsonPropertyName("id"), JsonRequired] string Id,
        [property: JsonPropertyName("name"), JsonRequired] string Name,
        [property: JsonPropertyName("type"), JsonRequired] string Type,
        [property: JsonPropertyName("required"), JsonRequired] bool Required)
    {
        [JsonPropertyName("element")] public string? Element { get; init; }
        [JsonPropertyName("shape")] public NestedShape? Shape { get; init; }
    }

    private sealed record NestedShape([property: JsonPropertyName("fields"), JsonRequired] ImmutableArray<NestedField> Fields);

    /// <summary>A build that ships <c>objectGet.path</c> but not <c>itemShape</c>.</summary>
    private sealed record PathGet(
        [property: JsonPropertyName("fieldId"), JsonRequired] string FieldId,
        [property: JsonPropertyName("dataType"), JsonRequired] string DataType)
    {
        [JsonPropertyName("path")] public ImmutableArray<string>? Path { get; init; }
    }

    private sealed record OldNode(
        [property: JsonPropertyName("type"), JsonRequired] string Type,
        [property: JsonPropertyName("typeVersion"), JsonRequired] string TypeVersion)
    {
        [JsonPropertyName("inputDataType")] public string? InputDataType { get; init; }
        [JsonPropertyName("inputShape")] public NestedShape? InputShape { get; init; }
        [JsonPropertyName("objectGet")] public PathGet? ObjectGet { get; init; }
        [JsonPropertyName("arrayElementType")] public string? ArrayElementType { get; init; }
        [JsonPropertyName("agent")] public JsonElement? Agent { get; init; }
        [JsonPropertyName("stringConstant")] public JsonElement? StringConstant { get; init; }
    }

    private sealed record OldDefinition([property: JsonPropertyName("nodes"), JsonRequired] Dictionary<string, OldNode> Nodes);

    private sealed record OldPort(
        [property: JsonPropertyName("displayName"), JsonRequired] string DisplayName,
        [property: JsonPropertyName("dataType"), JsonRequired] string DataType)
    {
        [JsonPropertyName("shape")] public NestedShape? Shape { get; init; }
    }

    private sealed record OldPorts([property: JsonPropertyName("inputs"), JsonRequired] Dictionary<string, OldPort> Inputs);

    private sealed record BareField(
        [property: JsonPropertyName("id"), JsonRequired] string Id,
        [property: JsonPropertyName("name"), JsonRequired] string Name,
        [property: JsonPropertyName("type"), JsonRequired] string Type,
        [property: JsonPropertyName("required"), JsonRequired] bool Required);

    private sealed record BareShape([property: JsonPropertyName("fields"), JsonRequired] ImmutableArray<BareField> Fields);

    private static readonly JsonSerializerOptions OldReader = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static string NodesOnly(string json) => new JsonObject { ["nodes"] = JsonNode.Parse(json)!["nodes"]!.DeepClone() }.ToJsonString();

    private static ReaderFeatureRegistry Without(string id) => new(ReaderFeatureRegistry.Default.Features.Where(feature => feature.Id != id));

    private static string RealShapeJson() => JsonSerializer.Serialize(ShapedJsonArrayOfObjectsTests.Lines, Web);

    [Fact]
    public void The_default_registry_carries_one_row_with_the_element_shape_and_the_item_shape_markers_after_the_earlier_rows()
    {
        var row = Assert.Single(ReaderFeatureRegistry.Default.Features, feature => feature.Id == Row);
        Assert.Equal(new[] { "**.fields.elementShape", "**.objectGet.itemShape" }, row.Markers.ToArray());
        var ids = ReaderFeatureRegistry.Default.Features.Select(feature => feature.Id).ToArray();
        Assert.True(System.Array.IndexOf(ids, Row) > System.Array.IndexOf(ids, "shaped-json-nested-fields"));
        Assert.Equal(new[] { "**.fields.shape", "**.objectGet.path" }, Assert.Single(ReaderFeatureRegistry.Default.Features, feature => feature.Id == "shaped-json-nested-fields").Markers.ToArray());
        Assert.Equal(new[] { "**.fields.element" }, Assert.Single(ReaderFeatureRegistry.Default.Features, feature => feature.Id == "shaped-json-array-fields").Markers.ToArray());
        Assert.Contains("**.inputs.*.shape", Assert.Single(ReaderFeatureRegistry.Default.Features, feature => feature.Id == "shaped-json-function-ports").Markers);
    }

    [Fact]
    public void An_older_strict_reader_that_ships_shape_but_not_element_shape_fails_closed_on_a_real_list_shape()
    {
        var json = RealShapeJson();
        Assert.Contains("\"elementShape\":{\"fields\":", json, StringComparison.Ordinal);
        // The same build still reads nested objects and scalar arrays, so only this feature is new to it.
        Assert.NotNull(JsonSerializer.Deserialize<NestedShape>(JsonSerializer.Serialize(ShapedJsonNestedFieldTests.Order, Web), OldReader));
        Assert.NotNull(JsonSerializer.Deserialize<NestedShape>(JsonSerializer.Serialize(ShapedJsonArrayFieldTests.Basket, Web), OldReader));
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<NestedShape>(json, OldReader));
        Assert.Contains("'elementShape'", error.Message, StringComparison.Ordinal);
        Assert.Equal("$.fields[1].elementShape", error.Path);
        Assert.Equal(Row, ReaderFeatureRegistry.Default.Classify(error)!.Id);
        // A plainer older build (no element, no shape) reaches the same first unmapped member, because the list field omits element and shape.
        var bare = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BareShape>(json, OldReader));
        Assert.Equal("$.fields[1].elementShape", bare.Path);
        Assert.Equal(Row, ReaderFeatureRegistry.Default.Classify(bare)!.Id);
    }

    [Fact]
    public void The_named_diagnostic_comes_from_the_row_and_a_scoped_registry_without_it_stays_a_generic_error()
    {
        var json = RealShapeJson();
        using (ReaderFeatureRegistry.Use(Without(Row)))
        {
            var generic = Assert.Throws<JsonException>(() => ReaderFeatureRegistry.Deserialize<NestedShape>(json, OldReader));
            Assert.IsNotType<NewerReaderFeatureException>(generic);
        }
        var named = Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<NestedShape>(json, OldReader));
        Assert.Equal($"requires newer reader: {Row}", named.Message);
        Assert.Equal(Row, named.Feature.Id);
        var scoped = new ReaderFeatureRegistry([new(Row, "Arrays of objects", ["**.fields.elementShape", "**.objectGet.itemShape"])]);
        using (ReaderFeatureRegistry.Use(scoped))
            Assert.Equal(Row, Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<NestedShape>(json, OldReader)).Feature.Id);
        // A registry with only the nested row cannot name it: the member is not that row's.
        using (ReaderFeatureRegistry.Use(new([new("shaped-json-nested-fields", "Nested", ["**.fields.shape", "**.objectGet.path"])])))
            Assert.IsNotType<NewerReaderFeatureException>(Assert.Throws<JsonException>(() => ReaderFeatureRegistry.Deserialize<NestedShape>(json, OldReader)));
    }

    [Fact]
    public void The_element_shape_marker_matches_the_real_serialized_path_inside_a_workflow_at_depth()
    {
        var json = NodesOnly(WorkflowJson.Serialize(ShapedJsonArrayOfObjectsTests.ListGraph()));
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition>(json, OldReader));
        Assert.Matches(@"^\$\.nodes(\.|\[')input('\])?\.inputShape\.fields\[1\]\.elementShape$", error.Path!);
        Assert.Equal(Row, ReaderFeatureRegistry.Default.Classify(error)!.Id);
        var named = Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition>(json, OldReader));
        Assert.Equal(Row, named.Feature.Id);
        using (ReaderFeatureRegistry.Use(Without(Row)))
            Assert.Null(ReaderFeatureRegistry.Current.Classify(error));

        // Behind an Output shape and a pinned child the same member keeps the same last two segments.
        var passThrough = new JsonObject
        {
            ["nodes"] = new JsonObject { ["output"] = new JsonObject { ["type"] = "core.output", ["typeVersion"] = "1.0.0", ["outputShape"] = JsonNode.Parse(RealShapeJson()) } }
        }.ToJsonString();
        Assert.Contains("outputShape", Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition>(passThrough, OldReader)).Message, StringComparison.Ordinal);
        Assert.Equal("shaped-json-output", ReaderFeatureRegistry.Default.Classify(Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition>(passThrough, OldReader)))!.Id);
    }

    [Fact]
    public void The_item_shape_marker_matches_the_real_serialized_path_of_a_get_for_a_reader_that_maps_the_path_member()
    {
        var gets = JsonSerializer.Deserialize<JsonObject>(NodesOnly(WorkflowJson.Serialize(ShapedJsonArrayOfObjectsTests.ListGraph())))!;
        // Remove the shape so the get is the first unmapped member: a build that reads shaped fields but not lists is not the subject here.
        gets["nodes"]!["input"]!.AsObject().Remove("inputShape");
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition>(gets.ToJsonString(), OldReader));
        Assert.Contains("'itemShape'", error.Message, StringComparison.Ordinal);
        Assert.Matches(@"^\$\.nodes(\.|\[')list('\])?\.objectGet\.itemShape$", error.Path!);
        Assert.Equal(Row, ReaderFeatureRegistry.Default.Classify(error)!.Id);
        using (ReaderFeatureRegistry.Use(Without(Row)))
            Assert.Null(ReaderFeatureRegistry.Current.Classify(error));
        Assert.Equal($"requires newer reader: {Row}", Assert.Throws<NewerReaderFeatureException>(() =>
            ReaderFeatureRegistry.Deserialize<OldDefinition>(gets.ToJsonString(), OldReader)).Message);
        // A marker-only scoped registry names it from the get member alone.
        using (ReaderFeatureRegistry.Use(new([new(Row, "Lists", ["**.objectGet.itemShape"])])))
            Assert.Equal(Row, Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition>(gets.ToJsonString(), OldReader)).Feature.Id);
        // A get without an item shape still loads in the older reader, with and without a path.
        var flat = NodesOnly(WorkflowJson.Serialize(ShapedJsonNestedFieldTests.GetGraph(ShapedJsonNestedFieldTests.Order, "customer", ["name"], "string")));
        var withoutShape = JsonSerializer.Deserialize<JsonObject>(flat)!;
        withoutShape["nodes"]!["input"]!.AsObject().Remove("inputShape");
        Assert.NotNull(JsonSerializer.Deserialize<OldDefinition>(withoutShape.ToJsonString(), OldReader));
    }

    [Fact]
    public void The_markers_do_not_collide_with_the_port_shape_marker_the_field_shape_marker_or_each_other()
    {
        var portShape = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BarePorts>(
            """{"inputs":{"order":{"displayName":"Order","dataType":"json","shape":{"fields":[]}}}}""", OldReader));
        Assert.Equal("$.inputs.order.shape", portShape.Path);
        Assert.Equal("shaped-json-function-ports", ReaderFeatureRegistry.Default.Classify(portShape)!.Id);

        var fieldShape = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BareShape>(
            """{"fields":[{"id":"a","name":"A","type":"object","required":true,"shape":{"fields":[]}}]}""", OldReader));
        Assert.Equal("$.fields[0].shape", fieldShape.Path);
        Assert.Equal("shaped-json-nested-fields", ReaderFeatureRegistry.Default.Classify(fieldShape)!.Id);

        var elementUnderPort = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldPorts>(
            """{"inputs":{"order":{"displayName":"Order","dataType":"json","shape":{"fields":[{"id":"a","name":"A","type":"array","required":true,"elementShape":{"fields":[]}}]}}}}""", OldReader));
        Assert.Equal("$.inputs.order.shape.fields[0].elementShape", elementUnderPort.Path);
        Assert.Equal(Row, ReaderFeatureRegistry.Default.Classify(elementUnderPort)!.Id);

        // The three rows' markers never match one another's real paths.
        var rows = ReaderFeatureRegistry.Default.Features.Where(feature => feature.Id is Row or "shaped-json-nested-fields" or "shaped-json-function-ports" or "shaped-json-array-fields").ToArray();
        foreach (var feature in rows)
            foreach (var other in rows.Where(candidate => candidate.Id != feature.Id))
                Assert.Empty(feature.Markers.Intersect(other.Markers));
        // A port literally named fields still resolves to the function-ports row first, never to this one.
        var fieldsPort = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BarePorts>(
            """{"inputs":{"fields":{"displayName":"Order","dataType":"json","shape":{"fields":[]}}}}""", OldReader));
        Assert.Equal("shaped-json-function-ports", ReaderFeatureRegistry.Default.Classify(fieldsPort)!.Id);
    }

    private sealed record BarePort(
        [property: JsonPropertyName("displayName"), JsonRequired] string DisplayName,
        [property: JsonPropertyName("dataType"), JsonRequired] string DataType);

    private sealed record BarePorts([property: JsonPropertyName("inputs"), JsonRequired] Dictionary<string, BarePort> Inputs);

    [Fact]
    public void System_text_json_reports_the_first_unmapped_member_in_parse_order_and_this_build_writes_the_element_shape_after_the_shape()
    {
        // Parse order decides: elementShape first, then another unknown member, names elementShape; the reverse names the other member.
        var elementFirst = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<NestedShape>(
            """{"fields":[{"id":"a","name":"A","type":"array","required":true,"elementShape":{"fields":[]},"zzz":1}]}""", OldReader));
        Assert.Contains("'elementShape'", elementFirst.Message, StringComparison.Ordinal);
        Assert.Equal(Row, ReaderFeatureRegistry.Default.Classify(elementFirst)!.Id);
        var otherFirst = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<NestedShape>(
            """{"fields":[{"id":"a","name":"A","type":"array","required":true,"zzz":1,"elementShape":{"fields":[]}}]}""", OldReader));
        Assert.Contains("'zzz'", otherFirst.Message, StringComparison.Ordinal);
        Assert.Null(ReaderFeatureRegistry.Default.Classify(otherFirst));

        // Serialized order: id, name, type, required, element, shape, elementShape (and path before itemShape on a get).
        var both = JsonSerializer.Serialize(new JsonObjectFieldShape("a", "A", "array", true)
        {
            Element = "string",
            Shape = new([new("b", "B", "string", true)]),
            ElementShape = new([new("c", "C", "string", true)])
        }, Web);
        Assert.True(both.IndexOf("\"element\":", StringComparison.Ordinal) < both.IndexOf("\"shape\":", StringComparison.Ordinal));
        Assert.True(both.IndexOf("\"shape\":", StringComparison.Ordinal) < both.IndexOf("\"elementShape\":", StringComparison.Ordinal));
        var get = JsonSerializer.Serialize(new ObjectGetConfiguration("a", "array<json>") { Path = ["x"], ItemShape = new([new("c", "C", "string", true)]) }, Web);
        Assert.True(get.IndexOf("\"path\":", StringComparison.Ordinal) < get.IndexOf("\"itemShape\":", StringComparison.Ordinal));
    }

    [Fact]
    public void Required_features_flag_a_list_and_an_item_shape_and_nested_or_scalar_only_shapes_never_require_the_row()
    {
        var list = ShapedJsonArrayOfObjectsTests.ListGraph();
        Assert.Contains(Row, WorkflowRequiredFeatures.Of(list));
        Assert.Equal(new[] { "for-each", "shaped-json-array-fields", Row }, WorkflowRequiredFeatures.Of(list).Order(StringComparer.Ordinal).ToArray());
        var itemShapeOnly = list with { Nodes = list.Nodes.SetItem("input", list.Nodes["input"] with { InputShape = null }) };
        Assert.Contains(Row, WorkflowRequiredFeatures.Of(itemShapeOnly));
        Assert.DoesNotContain(Row, WorkflowRequiredFeatures.Of(ShapedJsonNestedFieldTests.GetGraph(ShapedJsonNestedFieldTests.Order, "customer", ["name"], "string")));
        Assert.DoesNotContain(Row, WorkflowRequiredFeatures.Of(ShapedJsonArrayFieldTests.ArrayGraph(ShapedJsonArrayFieldTests.Basket)));
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(list, WorkflowLayout.Create(list)));
        Assert.Contains(Row, WorkflowRequiredFeatures.Of(package.Definition));
        Assert.Equal(WorkflowJson.ComputeHash(list), WorkflowJson.ComputeHash(package.Definition));
    }

    [Fact]
    public void A_strict_loader_in_this_build_loads_the_list_members_and_a_scoped_row_does_not_change_that()
    {
        var graph = ShapedJsonArrayOfObjectsTests.ListGraph();
        using var _ = ReaderFeatureRegistry.Use(new([new(Row, "Lists", ["**.fields.elementShape", "**.objectGet.itemShape"])]));
        Assert.Equal(WorkflowJson.ComputeHash(graph), WorkflowJson.ComputeHash(WorkflowJson.Deserialize(WorkflowJson.Serialize(graph))));
        var draft = WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(graph));
        Assert.Equal(graph.Nodes["list"].ObjectGet, draft.Nodes["list"].ObjectGet);
    }
}
