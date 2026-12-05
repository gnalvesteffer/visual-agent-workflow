using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0082 P3 minimum. The current build understands its own features, so the older-reader path is exercised with a
/// scoped registry row whose marker the strict loaders genuinely reject (an unmapped member).
/// </summary>
public sealed class WorkflowReaderFeatureTests
{
    private static ReaderFeatureRegistry FutureRegistry() => new(
    [
        new("test-future-node-member", "A node member from a newer build", ["**.futureNodeMember"]),
        new("test-future-port-member", "A function port member from a newer build", ["**.inputs.*.futurePortMember"])
    ]);

    private static WorkflowDefinition ShapedChild()
    {
        var shape = new JsonObjectShape([new("quantity", "Units", "integer", true)]);
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "shaped-child", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json", InputShape = shape })
                .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json", OutputShape = shape }),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("v", new(new("input", "out"), new("output", "in"), "data")))
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("x", new(new("input", "then"), new("output", "execute"), "execution"))
        };
    }

    private static string WithMember(string json, string nodePath, string member)
    {
        var root = JsonNode.Parse(json)!;
        var target = root;
        foreach (var segment in nodePath.Split('.')) target = target![segment];
        target!.AsObject()[member] = 1;
        return root.ToJsonString();
    }

    private static NewerReaderFeatureException AssertNamed(Action load, string feature)
    {
        var error = Assert.Throws<NewerReaderFeatureException>(load);
        Assert.Equal($"requires newer reader: {feature}", error.Message);
        Assert.Equal("reader.feature.unsupported", NewerReaderFeatureException.Code);
        Assert.Equal(feature, error.Feature.Id);
        Assert.IsAssignableFrom<JsonException>(error);
        Assert.NotNull(error.InnerException);
        return error;
    }

    [Fact]
    public void A_definition_with_a_registered_newer_member_is_reported_by_feature_instead_of_a_generic_json_error()
    {
        var json = WithMember(WorkflowJson.Serialize(ShapedChild()), "nodes.output", "futureNodeMember");
        using var _ = ReaderFeatureRegistry.Use(FutureRegistry());

        AssertNamed(() => WorkflowJson.Deserialize(json), "test-future-node-member");
        AssertNamed(() => WorkflowJson.DeserializeDraft(json), "test-future-node-member");
    }

    [Fact]
    public void A_package_with_a_registered_newer_member_in_its_definition_is_reported_by_feature()
    {
        var definition = ShapedChild();
        var package = WorkflowPackageJson.Serialize(definition, WorkflowLayout.Create(definition));
        var json = WithMember(package, "definition.nodes.output", "futureNodeMember");
        using var _ = ReaderFeatureRegistry.Use(FutureRegistry());

        AssertNamed(() => WorkflowPackageJson.Deserialize(json), "test-future-node-member");
    }

    [Fact]
    public void A_graph_function_with_a_registered_newer_port_member_is_reported_by_feature()
    {
        var function = TextFunction();
        var json = WithMember(GraphFunctionJson.Serialize(function), "inputs.text", "futurePortMember");
        using var _ = ReaderFeatureRegistry.Use(FutureRegistry());

        AssertNamed(() => GraphFunctionJson.Deserialize(json), "test-future-port-member");
    }

    [Fact]
    public void Unknown_garbage_and_unregistered_members_keep_the_generic_json_error()
    {
        var json = WithMember(WorkflowJson.Serialize(ShapedChild()), "nodes.output", "garbage");
        using var _ = ReaderFeatureRegistry.Use(FutureRegistry());

        var error = Assert.ThrowsAny<JsonException>(() => WorkflowJson.Deserialize(json));
        Assert.IsNotType<NewerReaderFeatureException>(error);
        Assert.Contains("'garbage'", error.Message);
    }

    [Fact]
    public void A_registered_member_name_in_the_wrong_place_or_with_a_wrong_value_type_is_not_misreported()
    {
        // outputShape is known to this build, so a malformed value is an ordinary type error, not a newer feature.
        var malformed = WithMember(WorkflowJson.Serialize(ShapedChild()), "nodes.output", "outputShape");
        var wrongType = JsonNode.Parse(malformed)!;
        wrongType["nodes"]!["output"]!["outputShape"] = "not-an-object";
        Assert.IsNotType<NewerReaderFeatureException>(
            Assert.ThrowsAny<JsonException>(() => WorkflowJson.Deserialize(wrongType.ToJsonString())));

        // A port-scoped marker does not match the same member name on a node.
        var misplaced = WithMember(WorkflowJson.Serialize(ShapedChild()), "nodes.output", "futurePortMember");
        using var _ = ReaderFeatureRegistry.Use(FutureRegistry());
        Assert.IsNotType<NewerReaderFeatureException>(
            Assert.ThrowsAny<JsonException>(() => WorkflowJson.Deserialize(misplaced)));
    }

    [Fact]
    public void The_default_registry_names_the_registered_features_and_this_build_still_loads_them()
    {
        Assert.Equal(["for-each", "for-each-body-sequence", "latent-wait", "object-make-node", "object-make-shape", "shaped-json-array-fields", "shaped-json-array-of-objects", "shaped-json-function-ports", "shaped-json-nested-fields", "shaped-json-output"],
            ReaderFeatureRegistry.Default.Features.Select(feature => feature.Id).Order(StringComparer.Ordinal));
        var definition = ShapedChild();
        var roundTripped = WorkflowJson.Deserialize(WorkflowJson.Serialize(definition));
        Assert.Equal(WorkflowJson.ComputeHash(definition), WorkflowJson.ComputeHash(roundTripped));
    }

    [Fact]
    public void Required_features_are_derived_from_content_without_changing_hashes()
    {
        var shaped = ShapedChild();
        var hashBefore = WorkflowJson.ComputeHash(shaped);
        var unshaped = shaped with { Nodes = shaped.Nodes.SetItem("output", shaped.Nodes["output"] with { OutputShape = null }) };

        Assert.Equal(new[] { "shaped-json-output" }, WorkflowRequiredFeatures.Of(shaped).ToArray());
        var roundTripped = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(shaped, WorkflowLayout.Create(shaped)));
        Assert.Equal(new[] { "shaped-json-output" }, WorkflowRequiredFeatures.Of(roundTripped).ToArray());
        Assert.Empty(WorkflowRequiredFeatures.Of(unshaped));
        Assert.Empty(WorkflowRequiredFeatures.Of(TextFunction()));
        Assert.Equal(hashBefore, WorkflowJson.ComputeHash(shaped));
    }

    [Fact]
    public void A_function_with_a_json_port_requires_the_function_port_feature()
    {
        var function = TextFunction();
        var jsonPort = function with { Inputs = function.Inputs.SetItem("text", new("Text", "json")) };

        Assert.Equal(new[] { "shaped-json-function-ports" }, WorkflowRequiredFeatures.Of(jsonPort).ToArray());
    }

    private static GraphFunctionDefinition TextFunction() => new(
        "text.append-suffix", 1, "Append suffix", "Appends a fixed suffix to text.",
        ImmutableSortedDictionary<string, GraphFunctionPort>.Empty.WithComparers(StringComparer.Ordinal).Add("text", new("Text", "string")),
        ImmutableSortedDictionary<string, GraphFunctionPort>.Empty.WithComparers(StringComparer.Ordinal).Add("result", new("Result", "string")),
        ImmutableSortedDictionary<string, NodeDefinition>.Empty.WithComparers(StringComparer.Ordinal)
            .Add("input", new(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "text", OutputDataType = "string" })
            .Add("output", new(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "result", InputDataType = "string" }),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.WithComparers(StringComparer.Ordinal)
            .Add("result", new(new("input", "out"), new("output", "in"), "data")));
}
