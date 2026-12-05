using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0070, inline Sequence in For Each, increment 1: the persisted member. Unmarked definitions keep their bytes and hashes, the marked
/// definition has a pinned golden, an older strict reader fails closed on the member, and the reader row names it. Older readers are simulated
/// with slim strict pre-change records fed the real serialized text of this build.
/// </summary>
public sealed class ForEachBodySequenceMarkerPersistenceTests
{
    private const string Row = "for-each-body-sequence";

    // Pinned from the unmarked barrier graph (identical bytes before this change, since the member is omitted when null) and the marked one.
    internal const string UnmarkedBarrierHash = "047ce652aafe15436d88640b25aea078a21e2a7a7050ed967c301a42b7015435";
    internal const string MarkedBarrierHash = "e66bf99ce24071350cb19f22724297a803f8dde1aa6beea8b08dd21be60cd62c";

    /// <summary>A build that predates the member: the node members it wrote before, strictly (unknown members fail).</summary>
    private sealed record OldNode(
        [property: JsonPropertyName("type"), JsonRequired] string Type,
        [property: JsonPropertyName("typeVersion"), JsonRequired] string TypeVersion)
    {
        [JsonPropertyName("arrayElementType")] public string? ArrayElementType { get; init; }
        [JsonPropertyName("arrayLiteral")] public JsonElement? ArrayLiteral { get; init; }
        [JsonPropertyName("sequence")] public JsonElement? Sequence { get; init; }
        [JsonPropertyName("loop")] public JsonElement? Loop { get; init; }
        [JsonPropertyName("objectMake")] public JsonElement? ObjectMake { get; init; }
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

    private static string RealJson() => NodesOnly(WorkflowJson.Serialize(ForEachBodySequenceMarkerTests.Marked()));

    [Fact]
    public void The_marker_serializes_as_forEach_bodySequence_last_on_its_node_and_only_when_present()
    {
        var marked = JsonNode.Parse(WorkflowJson.Serialize(ForEachBodySequenceMarkerTests.Marked()))!["nodes"]!["each"]!.AsObject();
        var unmarked = JsonNode.Parse(WorkflowJson.SerializeDraft(ForEachBodySequenceMarkerTests.Marked(mark: false)))!["nodes"]!["each"]!.AsObject();

        Assert.Equal("per-item-barrier", (string?)marked["forEach"]!["bodySequence"]);
        Assert.Equal(new[] { "bodySequence" }, marked["forEach"]!.AsObject().Select(pair => pair.Key).ToArray());
        Assert.Equal("forEach", marked.Last().Key);
        Assert.False(unmarked.ContainsKey("forEach"));
        Assert.DoesNotContain("forEach", WorkflowJson.SerializeDraft(ForEachBodySequenceMarkerTests.Marked(mark: false)), StringComparison.Ordinal);
        Assert.Equal("2.0", (string?)JsonNode.Parse(WorkflowJson.Serialize(ForEachBodySequenceMarkerTests.Marked()))!["schemaVersion"]);
    }

    [Fact]
    public void Unmarked_and_marked_definitions_have_pinned_goldens_and_the_marker_changes_only_the_marked_hash()
    {
        Assert.Equal(UnmarkedBarrierHash, WorkflowJson.ComputeDraftHash(ForEachBodySequenceMarkerTests.Marked(mark: false)));
        Assert.Equal(MarkedBarrierHash, WorkflowJson.ComputeHash(ForEachBodySequenceMarkerTests.Marked()));
        Assert.NotEqual(UnmarkedBarrierHash, MarkedBarrierHash);
    }

    [Fact]
    public void An_older_strict_reader_fails_closed_on_the_real_member_and_only_the_node_scoped_marker_names_it()
    {
        var json = RealJson();
        Assert.Contains("\"forEach\":{\"bodySequence\":\"per-item-barrier\"}", json, StringComparison.Ordinal);
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition>(json, OldReader));
        // The REAL failing path ends at the unmapped member itself (`forEach`), never at its `bodySequence` child.
        Assert.Contains("'forEach'", error.Message, StringComparison.Ordinal);
        Assert.Matches(@"^\$\.nodes(\.|\[')each('\])?\.forEach$", error.Path!);
        Assert.Equal(Row, ReaderFeatureRegistry.Default.Classify(error)!.Id);
        var named = Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition>(json, OldReader));
        Assert.Equal($"requires newer reader: {Row}", named.Message);
        // The same graph without the marker still loads in the older reader.
        var withoutMarker = JsonNode.Parse(json)!;
        withoutMarker["nodes"]!["each"]!.AsObject().Remove("forEach");
        Assert.NotNull(JsonSerializer.Deserialize<OldDefinition>(withoutMarker.ToJsonString(), OldReader));
        // The member path of the child would not have classified the failure: this is why the row's marker is node-scoped.
        using (ReaderFeatureRegistry.Use(new([new("child-only", "Child only", ["**.forEach.bodySequence"])])))
            Assert.Null(ReaderFeatureRegistry.Current.Classify(error));
    }

    [Fact]
    public void The_row_sits_next_to_the_for_each_row_with_its_exact_marker_and_other_rows_are_untouched()
    {
        var features = ReaderFeatureRegistry.Default.Features;
        var row = Assert.Single(features, feature => feature.Id == Row);
        Assert.Equal(new[] { "**.nodes.*.forEach" }, row.Markers.ToArray());
        var ids = features.Select(feature => feature.Id).ToList();
        Assert.Equal(ids.IndexOf("for-each") + 1, ids.IndexOf(Row));
        Assert.Equal(new[] { "**.type=core.for-each", "**.type=core.break" }, features.Single(feature => feature.Id == "for-each").Markers.ToArray());
    }

    [Fact]
    public void A_registry_without_the_row_leaves_the_failure_generic_and_a_scoped_row_names_it()
    {
        var json = RealJson();
        using (ReaderFeatureRegistry.Use(Without(Row)))
            Assert.IsNotType<NewerReaderFeatureException>(Assert.Throws<JsonException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition>(json, OldReader)));
        // No other default row claims the member.
        using (ReaderFeatureRegistry.Use(Without(Row)))
            Assert.Null(ReaderFeatureRegistry.Current.Classify(Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition>(json, OldReader))));
        using (ReaderFeatureRegistry.Use(new([new("future-foreach", "Future For Each", ["**.nodes.*.forEach"])])))
            Assert.Equal("future-foreach", Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition>(json, OldReader)).Feature.Id);
    }

    [Fact]
    public void Required_features_flag_the_marker_and_nothing_else_does_or_is_flagged_by_it()
    {
        var marked = WorkflowRequiredFeatures.Of(ForEachBodySequenceMarkerTests.Marked());
        Assert.Contains(Row, marked);
        Assert.Contains("for-each", marked);
        var unmarked = WorkflowRequiredFeatures.Of(ForEachBodySequenceMarkerTests.Marked(mark: false));
        Assert.Contains("for-each", unmarked);
        Assert.DoesNotContain(Row, unmarked);
        foreach (var existing in new[] { ShapedJsonObjectMakeTests.MakeGraph(), ShapedJsonArrayOfObjectsTests.ListGraph() })
            Assert.DoesNotContain(Row, WorkflowRequiredFeatures.Of(existing));
        // A node whose id is "forEach" is not the member.
        var lookalike = ForEachBodySequenceMarkerTests.Marked(mark: false);
        lookalike = lookalike with { Nodes = lookalike.Nodes.Add("forEach", new(NodeTypes.Reverse, "1.0.0")) };
        Assert.DoesNotContain(Row, WorkflowRequiredFeatures.Of(lookalike));
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(ForEachBodySequenceMarkerTests.Marked(), WorkflowLayout.Create(ForEachBodySequenceMarkerTests.Marked())));
        Assert.Contains(Row, WorkflowRequiredFeatures.Of(package));
    }

    [Fact]
    public void The_marker_survives_strict_draft_and_package_round_trips_with_one_hash()
    {
        var definition = ForEachBodySequenceMarkerTests.Marked();
        var hash = WorkflowJson.ComputeHash(definition);

        var strict = WorkflowJson.Deserialize(WorkflowJson.Serialize(definition));
        var draft = WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(definition));
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(definition, WorkflowLayout.Create(definition))).Definition;

        foreach (var loaded in new[] { strict, draft, package })
        {
            Assert.Equal(ForEachBodySequenceModes.PerItemBarrier, loaded.Nodes["each"].ForEach!.BodySequence);
            Assert.Equal(hash, WorkflowJson.ComputeHash(loaded));
        }
    }

    [Fact]
    public void A_stored_marked_definition_read_by_a_member_dropping_older_reader_fails_the_content_hash()
    {
        var definition = ForEachBodySequenceMarkerTests.Marked();
        var hash = WorkflowJson.ComputeHash(definition);
        // A lenient older reader (run stores read with Web defaults) drops the unknown member; the hash it recomputes no longer matches.
        var dropped = JsonNode.Parse(WorkflowJson.Serialize(definition))!;
        dropped["nodes"]!["each"]!.AsObject().Remove("forEach");
        var olderView = JsonSerializer.Deserialize<WorkflowDefinition>(dropped.ToJsonString(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.False(WorkflowJson.MatchesHash(olderView, hash));
        Assert.True(WorkflowJson.MatchesHash(definition, hash));
    }
}
