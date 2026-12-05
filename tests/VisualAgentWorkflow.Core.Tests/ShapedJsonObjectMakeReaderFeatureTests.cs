using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082, 2026-12-03 ruling "Typed core.object.make reopened", gate (5): the reader rows. An older strict reader must fail closed on the
/// <c>objectMake</c> member, a build that carries the member row names the feature, and a node type string it does not know round-trips past the
/// strict loader, so the node row (first in the registry) is what names it in validation. Older readers are simulated with strict pre-change
/// records fed with the real serialized text of this build.
/// </summary>
public sealed class ShapedJsonObjectMakeReaderFeatureTests
{
    private const string NodeRow = "object-make-node";
    private const string MemberRow = "object-make-shape";

    /// <summary>A build that predates the member: the node members this build wrote before it, strictly.</summary>
    private sealed record OldNode(
        [property: JsonPropertyName("type"), JsonRequired] string Type,
        [property: JsonPropertyName("typeVersion"), JsonRequired] string TypeVersion)
    {
        [JsonPropertyName("inputDataType")] public string? InputDataType { get; init; }
        [JsonPropertyName("outputDataType")] public string? OutputDataType { get; init; }
        [JsonPropertyName("outputShape")] public JsonElement? OutputShape { get; init; }
        [JsonPropertyName("stringConstant")] public JsonElement? StringConstant { get; init; }
        [JsonPropertyName("integerConstant")] public JsonElement? IntegerConstant { get; init; }
        [JsonPropertyName("arrayLiteral")] public JsonElement? ArrayLiteral { get; init; }
    }

    private sealed record OldDefinition([property: JsonPropertyName("nodes"), JsonRequired] Dictionary<string, OldNode> Nodes);

    private static readonly JsonSerializerOptions OldReader = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private static string NodesOnly(string json) => new JsonObject { ["nodes"] = JsonNode.Parse(json)!["nodes"]!.DeepClone() }.ToJsonString();

    private static ReaderFeatureRegistry Without(params string[] ids) => new(ReaderFeatureRegistry.Default.Features.Where(feature => !ids.Contains(feature.Id)));

    private static string RealJson() => NodesOnly(WorkflowJson.Serialize(ShapedJsonObjectMakeTests.MakeGraph()));

    [Fact]
    public void The_default_registry_carries_the_node_row_before_the_member_row_with_their_exact_markers()
    {
        var features = ReaderFeatureRegistry.Default.Features;
        var node = Assert.Single(features, feature => feature.Id == NodeRow);
        var member = Assert.Single(features, feature => feature.Id == MemberRow);
        Assert.Equal(new[] { "**.type=core.object.make" }, node.Markers.ToArray());
        Assert.Equal(new[] { "**.objectMake" }, member.Markers.ToArray());
        var ids = features.Select(feature => feature.Id).ToList();
        Assert.True(ids.IndexOf(NodeRow) < ids.IndexOf(MemberRow));
        // Existing rows are untouched and keep their order.
        Assert.True(ids.IndexOf("shaped-json-array-of-objects") < ids.IndexOf(NodeRow));
        Assert.Contains("for-each", ids);
    }

    [Fact]
    public void An_older_strict_reader_fails_closed_on_the_real_object_make_member_and_the_row_names_it()
    {
        var json = RealJson();
        Assert.Contains("\"objectMake\":{\"fields\":[", json, StringComparison.Ordinal);
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition>(json, OldReader));
        Assert.Contains("'objectMake'", error.Message, StringComparison.Ordinal);
        Assert.Matches(@"^\$\.nodes(\.|\[')make('\])?\.objectMake$", error.Path!);
        Assert.Equal(MemberRow, ReaderFeatureRegistry.Default.Classify(error)!.Id);
        var named = Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition>(json, OldReader));
        Assert.Equal($"requires newer reader: {MemberRow}", named.Message);
        Assert.Equal(MemberRow, named.Feature.Id);
        // The same graph without a make still loads in the older reader.
        var withoutMake = JsonNode.Parse(json)!;
        withoutMake["nodes"]!.AsObject().Remove("make");
        Assert.NotNull(JsonSerializer.Deserialize<OldDefinition>(withoutMake.ToJsonString(), OldReader));
    }

    [Fact]
    public void A_registry_without_the_member_row_leaves_the_failure_generic_and_a_scoped_row_names_it()
    {
        var json = RealJson();
        using (ReaderFeatureRegistry.Use(Without(MemberRow)))
            Assert.IsNotType<NewerReaderFeatureException>(Assert.Throws<JsonException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition>(json, OldReader)));
        // Neither the node row nor an earlier shape row claims the member.
        using (ReaderFeatureRegistry.Use(Without(MemberRow, "for-each")))
            Assert.Null(ReaderFeatureRegistry.Current.Classify(Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition>(json, OldReader))));
        using (ReaderFeatureRegistry.Use(new([new("future-make", "Future make", ["**.objectMake"])])))
            Assert.Equal("future-make", Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition>(json, OldReader)).Feature.Id);
    }

    [Fact]
    public void A_make_with_array_fields_still_fails_on_the_make_member_first_because_it_precedes_its_fields()
    {
        // The shape's own `element` members are known to a build with array fields; the older reader never reaches them.
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition>(RealJson(), OldReader));
        Assert.EndsWith("objectMake", error.Path, StringComparison.Ordinal);
        Assert.Equal(MemberRow, ReaderFeatureRegistry.Default.Classify(error)!.Id);
    }

    [Fact]
    public void An_unknown_node_type_round_trips_past_the_strict_loader_and_only_the_node_row_names_it_in_validation()
    {
        var graph = ShapedJsonObjectMakeTests.MakeGraph();
        // An older validator does not know the type, or its implementation version: same node.unsupported path, same row lookup.
        var future = graph with { Nodes = graph.Nodes.SetItem("make", graph.Nodes["make"] with { TypeVersion = "9.0.0" }) };
        var issue = Assert.Single(WorkflowValidator.Validate(future), candidate => candidate.Code == "node.unsupported" && candidate.Path == "nodes.make");
        Assert.Contains($"requires newer reader: {NodeRow}", issue.Message, StringComparison.Ordinal);
        using (ReaderFeatureRegistry.Use(Without(NodeRow)))
        {
            var generic = Assert.Single(WorkflowValidator.Validate(future), candidate => candidate.Code == "node.unsupported" && candidate.Path == "nodes.make");
            Assert.DoesNotContain("requires newer reader", generic.Message, StringComparison.Ordinal);
        }
        // The type string itself carries no new member, so a strict load accepts a node of an unknown type and only its value marks the feature.
        var unknown = JsonNode.Parse(RealJson())!;
        unknown["nodes"]!["make"]!.AsObject().Remove("objectMake");
        Assert.NotNull(JsonSerializer.Deserialize<OldDefinition>(unknown.ToJsonString(), OldReader));
        Assert.Equal(NodeRow, ReaderFeatureRegistry.Default.FeatureForNodeType(NodeTypes.ObjectMake)!.Id);
        using (ReaderFeatureRegistry.Use(new([new("future-make", "Future", ["**.type=core.object.make"])])))
            Assert.Contains("requires newer reader: future-make", Assert.Single(WorkflowValidator.Validate(future), candidate => candidate.Code == "node.unsupported").Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Required_features_flag_a_make_with_both_rows_and_only_a_make_does()
    {
        var graph = ShapedJsonObjectMakeTests.MakeGraph();
        var required = WorkflowRequiredFeatures.Of(graph);
        Assert.Contains(NodeRow, required);
        Assert.Contains(MemberRow, required);
        // The array field of the shape is also a use of the earlier array-fields row; nothing about arrays of objects or nested objects is.
        Assert.Contains("shaped-json-array-fields", required);
        Assert.DoesNotContain("shaped-json-array-of-objects", required);
        Assert.DoesNotContain("shaped-json-nested-fields", required);
        var scalarOnly = ShapedJsonObjectMakeTests.MakeGraph(ShapedJsonObjectMakeTests.Shape(ShapedJsonObjectMakeTests.Scalar("a", "string")));
        Assert.Equal(new[] { MemberRow, NodeRow }.Order(StringComparer.Ordinal), WorkflowRequiredFeatures.Of(scalarOnly).Order(StringComparer.Ordinal));
        foreach (var existing in new[] { ShapedJsonArrayOfObjectsTests.ListGraph(), ShapedJsonNestedFieldTests.GetGraph(ShapedJsonNestedFieldTests.Order, "customer", ["name"], "string"),
                     ShapedJsonArrayFieldTests.ArrayGraph(ShapedJsonArrayFieldTests.Basket) })
        {
            Assert.DoesNotContain(NodeRow, WorkflowRequiredFeatures.Of(existing));
            Assert.DoesNotContain(MemberRow, WorkflowRequiredFeatures.Of(existing));
        }
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(graph, WorkflowLayout.Create(graph)));
        Assert.Contains(MemberRow, WorkflowRequiredFeatures.Of(package));
        Assert.Equal(WorkflowJson.ComputeHash(graph), WorkflowJson.ComputeHash(package.Definition));
    }

    [Fact]
    public void The_new_markers_do_not_collide_with_any_earlier_row_and_earlier_members_never_name_a_make_row()
    {
        var rows = ReaderFeatureRegistry.Default.Features;
        var make = rows.Where(feature => feature.Id is NodeRow or MemberRow).ToArray();
        foreach (var feature in make)
            foreach (var other in rows.Where(candidate => candidate.Id != feature.Id))
                Assert.Empty(feature.Markers.Intersect(other.Markers));
        // Real unmapped members of the earlier features classify to their own rows, never to a make row.
        var old = new JsonSerializerOptions(OldReader);
        foreach (var (json, expected) in new[]
        {
            ("""{"fields":[{"id":"a","name":"A","type":"array","required":true,"element":"string"}]}""", "shaped-json-array-fields"),
            ("""{"fields":[{"id":"a","name":"A","type":"object","required":true,"shape":{"fields":[]}}]}""", "shaped-json-nested-fields"),
            ("""{"fields":[{"id":"a","name":"A","type":"array","required":true,"elementShape":{"fields":[]}}]}""", "shaped-json-array-of-objects")
        })
        {
            var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BareShape>(json, old));
            Assert.Equal(expected, ReaderFeatureRegistry.Default.Classify(error)!.Id);
        }
    }

    private sealed record BareField(
        [property: JsonPropertyName("id"), JsonRequired] string Id,
        [property: JsonPropertyName("name"), JsonRequired] string Name,
        [property: JsonPropertyName("type"), JsonRequired] string Type,
        [property: JsonPropertyName("required"), JsonRequired] bool Required);

    private sealed record BareShape([property: JsonPropertyName("fields"), JsonRequired] ImmutableArray<BareField> Fields);

    [Fact]
    public void A_strict_loader_in_this_build_loads_and_draft_loads_a_make_and_a_scoped_row_does_not_change_that()
    {
        var graph = ShapedJsonObjectMakeTests.MakeGraph();
        using var _ = ReaderFeatureRegistry.Use(new([new("future-make", "Future make", ["**.objectMake"])]));
        Assert.Equal(WorkflowJson.ComputeHash(graph), WorkflowJson.ComputeHash(WorkflowJson.Deserialize(WorkflowJson.Serialize(graph))));
        var draft = WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(ShapedJsonObjectMakeTests.MakeGraph(skip: ["qty"])));
        Assert.Equal(ShapedJsonObjectMakeTests.Person, draft.Nodes["make"].ObjectMake);
    }

    [Fact]
    public void The_member_serializes_in_the_node_after_every_earlier_member_and_the_type_value_carries_the_node_row()
    {
        var text = WorkflowJson.Serialize(ShapedJsonObjectMakeTests.MakeGraph());
        var make = JsonNode.Parse(text)!["nodes"]!["make"]!.AsObject();
        Assert.Equal(new[] { "type", "typeVersion", "objectMake" }, make.Select(pair => pair.Key).ToArray());
        Assert.Equal(NodeTypes.ObjectMake, make["type"]!.GetValue<string>());
        Assert.Contains(NodeRow, ReaderFeatureRegistry.Default.RequiredFeatures(JsonDocument.Parse(text).RootElement));
    }
}
