using System.Collections.Immutable;
using System.Text.Json.Nodes;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0070 increment A: the typed For Each / Break node types are a registered reader feature, the For Each + Break
/// workflow survives package export/import with identical hashes, and package import re-validates topology through the
/// same validator Core uses.
/// </summary>
public sealed class ForEachReaderFeatureAndPackageTests
{
    private static WorkflowDefinition Plain() => ForEachNodeTests.Workflow();
    private static WorkflowDefinition WithBreak() => ForEachNodeTests.BreakWorkflow();

    [Fact]
    public void Required_features_name_for_each_for_content_using_either_node_type()
    {
        Assert.Equal(new[] { "for-each" }, WorkflowRequiredFeatures.Of(Plain()).ToArray());
        Assert.Equal(new[] { "for-each" }, WorkflowRequiredFeatures.Of(WithBreak()).ToArray());
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(WithBreak(), WorkflowLayout.Create(WithBreak())));
        Assert.Equal(new[] { "for-each" }, WorkflowRequiredFeatures.Of(package).ToArray());
    }

    [Fact]
    public void Content_without_the_node_types_does_not_require_the_feature()
    {
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "plain", "input",
            ImmutableSortedDictionary<string, NodeDefinition>.Empty
                .Add("input", new(NodeTypes.Input, "1.0.0")).Add("output", new(NodeTypes.Output, "1.0.0")),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("v", ForEachNodeTests.Data("input", "out", "output", "in")))
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("x", ForEachNodeTests.Execution("input", "then", "output", "execute"))
        };
        Assert.Empty(WorkflowRequiredFeatures.Of(definition));
    }

    [Fact]
    public void An_unknown_node_version_of_a_registered_feature_names_the_feature_without_changing_the_code()
    {
        var definition = ForEachNodeTests.Workflow(nodes: nodes =>
        {
            nodes["each"] = new(NodeTypes.ForEach, "9.0.0") { ArrayElementType = WorkflowDataTypes.String };
            return nodes;
        });

        var issue = Assert.Single(WorkflowValidator.Validate(definition), i => i.Code == "node.unsupported" && i.Path == "nodes.each");
        Assert.Contains("requires newer reader: for-each", issue.Message);
    }

    [Fact]
    public void An_unknown_node_type_that_is_not_a_registered_feature_keeps_the_generic_message()
    {
        var definition = ForEachNodeTests.Workflow(nodes: nodes =>
        {
            nodes["each"] = new("core.for-each.from-the-future", "1.0.0") { ArrayElementType = WorkflowDataTypes.String };
            return nodes;
        });

        var issue = Assert.Single(WorkflowValidator.Validate(definition), i => i.Code == "node.unsupported" && i.Path == "nodes.each");
        Assert.DoesNotContain("requires newer reader", issue.Message);
    }

    [Fact]
    public void A_scoped_registry_row_names_its_own_feature_for_an_unknown_node_type()
    {
        var definition = ForEachNodeTests.Workflow(nodes: nodes =>
        {
            nodes["each"] = new("core.for-each.from-the-future", "1.0.0") { ArrayElementType = WorkflowDataTypes.String };
            return nodes;
        });
        using var _ = ReaderFeatureRegistry.Use(new([new("future-iterator", "Future iterator", ["**.type=core.for-each.from-the-future"])]));

        var issue = Assert.Single(WorkflowValidator.Validate(definition), i => i.Code == "node.unsupported" && i.Path == "nodes.each");
        Assert.Contains("requires newer reader: future-iterator", issue.Message);
        Assert.Equal(new[] { "future-iterator" }, WorkflowRequiredFeatures.Of(definition).ToArray());
    }

    [Fact]
    public void For_each_and_break_package_round_trips_with_identical_content_and_revision_hashes()
    {
        var definition = WithBreak();
        var layout = WorkflowLayout.Create(definition);
        var json = WorkflowPackageJson.Serialize(definition, layout);
        var imported = WorkflowPackageJson.Deserialize(json);

        Assert.Equal(WorkflowJson.ComputeHash(definition), WorkflowJson.ComputeHash(imported.Definition));
        Assert.Equal(WorkflowRevision.Create(definition, "test").ContentHash, WorkflowRevision.Create(imported.Definition, "test").ContentHash);
        Assert.Equal(json, WorkflowPackageJson.Serialize(imported.Definition, imported.Layout));
        Assert.Equal(WorkflowJson.ComputeHash(definition), imported.DefinitionHash);
    }

    [Fact]
    public void Package_requirements_list_both_node_types_and_the_project_archive_carries_them()
    {
        var definition = WithBreak();
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(definition, WorkflowLayout.Create(definition)));
        Assert.Contains(package.Requirements, r => r.Kind == "node" && r.Id == NodeTypes.ForEach && r.Version == "1.0.0");
        Assert.Contains(package.Requirements, r => r.Kind == "node" && r.Id == NodeTypes.Break && r.Version == "1.0.0");

        var archive = WorkflowProjectPackageJson.CreateArchive("project-1", "Loops", [package]);
        var read = WorkflowProjectPackageJson.Read(archive);
        Assert.Contains(read.Manifest.Requirements, r => r.Kind == "node" && r.Id == NodeTypes.ForEach);
        Assert.Contains(read.Manifest.Requirements, r => r.Kind == "node" && r.Id == NodeTypes.Break);
        Assert.Equal(package.DefinitionHash, WorkflowJson.ComputeHash(read.Workflows[definition.WorkflowId].Definition));
    }

    [Theory]
    [InlineData(NodeTypes.ForEach, "each")]
    [InlineData(NodeTypes.Break, "break")]
    public void Capability_projection_resolves_for_each_and_break_from_the_catalog(string type, string nodeId)
    {
        var node = WithBreak().Nodes[nodeId];
        var projection = WorkflowNodeCapabilityProjectionResolver.Resolve(node);

        Assert.Equal(type, projection.NodeType);
        // For Each has element-type-dependent pins, so it resolves as Configured like other dynamic-pin nodes; Break is Static.
        Assert.Equal(type == NodeTypes.ForEach ? WorkflowNodeCapabilityResolutionKind.Configured : WorkflowNodeCapabilityResolutionKind.Static,
            projection.ResolutionKind);
        Assert.False(projection.RequiresHostCapability);
        Assert.Contains(projection.Ports, port => port.Id == "execute");
        if (type == NodeTypes.ForEach)
            Assert.Contains(projection.Ports, port => port.Id is "body" or "completed");
    }

    private static string Tamper(WorkflowDefinition definition, Action<JsonObject> edit)
    {
        var root = JsonNode.Parse(WorkflowPackageJson.Serialize(definition, WorkflowLayout.Create(definition)))!.AsObject();
        edit(root["definition"]!.AsObject());
        return root.ToJsonString();
    }

    private static string[] CodesOf(WorkflowDefinition definition) =>
        [.. WorkflowValidator.Validate(definition).Select(i => i.Code).Distinct().Order(StringComparer.Ordinal)];

    private static void AssertPackageRejectsLikeCore(WorkflowDefinition tampered, string packageJson)
    {
        var coreCodes = CodesOf(tampered);
        Assert.NotEmpty(coreCodes);
        var exception = Assert.ThrowsAny<Exception>(() => WorkflowPackageJson.Deserialize(packageJson));
        foreach (var code in coreCodes) Assert.Contains(code + " at ", exception.Message);
    }

    [Fact]
    public void Package_import_rejects_a_break_outside_a_for_each_body_with_the_same_codes_as_core()
    {
        var tamperedDefinition = ForEachNodeTests.BreakWorkflow(execution: edges => edges.Remove("cond-break")
            .Add("stray", ForEachNodeTests.Execution("input", "then", "break", "execute")));
        var json = Tamper(WithBreak(), definition =>
        {
            var execution = definition["executionConnections"]!.AsObject();
            execution.Remove("cond-break");
            execution["stray"] = JsonNode.Parse("""{"source":{"nodeId":"input","portId":"then"},"target":{"nodeId":"break","portId":"execute"},"kind":"execution"}""");
        });

        AssertPackageRejectsLikeCore(tamperedDefinition, json);
    }

    [Fact]
    public void Package_import_rejects_a_non_linear_break_path_with_the_same_codes_as_core()
    {
        // The body anchor fanning out to two targets makes the body path non-linear.
        var tamperedDefinition = ForEachNodeTests.BreakWorkflow(execution: edges => edges
            .Add("body-fan", ForEachNodeTests.Execution("body", "then", "step", "execute")));
        var json = Tamper(WithBreak(), definition =>
            definition["executionConnections"]!.AsObject()["body-fan"] = JsonNode.Parse(
                """{"source":{"nodeId":"body","portId":"then"},"target":{"nodeId":"step","portId":"execute"},"kind":"execution"}"""));

        AssertPackageRejectsLikeCore(tamperedDefinition, json);
    }

    [Fact]
    public void Package_import_rejects_a_second_break_target_edge_with_the_same_codes_as_core()
    {
        var tamperedDefinition = ForEachNodeTests.BreakWorkflow(execution: edges => edges
            .Add("also-break", ForEachNodeTests.Execution("cond", "false", "break", "execute")));
        var json = Tamper(WithBreak(), definition =>
            definition["executionConnections"]!.AsObject()["also-break"] = JsonNode.Parse(
                """{"source":{"nodeId":"cond","portId":"false"},"target":{"nodeId":"break","portId":"execute"},"kind":"execution"}"""));

        AssertPackageRejectsLikeCore(tamperedDefinition, json);
    }
}
