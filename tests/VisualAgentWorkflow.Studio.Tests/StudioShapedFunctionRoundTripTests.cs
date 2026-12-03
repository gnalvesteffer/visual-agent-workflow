using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Studio;
using Xunit;

namespace VisualAgentWorkflow.Studio.Tests;

/// <summary>Decision 0082 function-port shapes, step 4: the Studio library and project folder accept, persist and reload a shaped json function.</summary>
public sealed class StudioShapedFunctionRoundTripTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-shaped-functions-" + Guid.NewGuid().ToString("N"));

    private static JsonObjectShape Shape() => new([new("quantity", "Units", "integer", true), new("note", "Note", "string", false)]);

    private static ImmutableSortedDictionary<string, T> Sorted<T>(params (string Key, T Value)[] items) =>
        items.ToImmutableSortedDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);

    private static GraphFunctionDefinition Passthrough(int version = 1, JsonObjectShape? shape = null) => new(
        "order.passthrough", version, "Pass order", "Returns the order unchanged.",
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = shape ?? Shape() })),
        Sorted(("order", new GraphFunctionPort("Order", WorkflowDataTypes.Json) { Shape = shape ?? Shape() })),
        Sorted(
            ("input", new NodeDefinition(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "order", OutputDataType = WorkflowDataTypes.Json }),
            ("output", new NodeDefinition(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "order", InputDataType = WorkflowDataTypes.Json })),
        Sorted(("wire", new ConnectionDefinition(new("input", "out"), new("output", "in"), "data"))));

    [Fact]
    public void The_function_library_saves_and_reloads_a_shaped_json_function_with_a_stable_hash()
    {
        var function = Passthrough();
        var library = new StudioGraphFunctionLibrary(directory);
        library.Add(function, "Orders");
        var reopened = Assert.Single(new StudioGraphFunctionLibrary(directory).List());
        Assert.Equal(GraphFunctionJson.ComputeHash(function), reopened.Function.ContentHash);
        Assert.Equal(Shape().Fields.ToArray(), reopened.Function.Definition.Inputs["order"].Shape!.Fields.ToArray());
    }

    [Fact]
    public void Changing_the_shape_is_a_new_version_with_a_new_hash_and_the_old_revision_stays()
    {
        var library = new StudioGraphFunctionLibrary(directory);
        var first = library.SaveNewVersion(Passthrough(), "Orders", WorkflowLayout.Create(StudioGraphFunctionAsset.Draft(Passthrough())));
        var changed = new JsonObjectShape([new("quantity", "Units", "integer", true)]);
        var second = library.SaveNewVersion(Passthrough(2, changed), "Orders", WorkflowLayout.Create(StudioGraphFunctionAsset.Draft(Passthrough(2, changed))));
        Assert.NotEqual(first.Function.ContentHash, second.Function.ContentHash);
        Assert.Equal(2, new StudioGraphFunctionLibrary(directory).List().Count);
    }

    [Fact]
    public void The_project_folder_catalog_saves_a_shaped_function_and_lists_it_after_reload()
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, StudioProjectSourceArchive.ManifestFileName),
            """{"formatVersion":"1.0","projectId":"project-shaped","projectName":"Shaped","files":[]}""");
        var catalog = new StudioFolderGraphFunctionCatalog(directory);
        var manifestHash = StudioProjectSourceArchive.ComputeManifestHash(StudioProjectSourceDirectory.Read(directory).Manifest);
        var saved = catalog.SaveNewVersion(Passthrough(), "Orders", manifestHash);
        var listed = Assert.Single(new StudioFolderGraphFunctionCatalog(directory).List());
        Assert.Equal(GraphFunctionJson.ComputeHash(Passthrough()), listed.Function.ContentHash);
        Assert.Equal(saved.Item.Function.ContentHash, listed.Function.ContentHash);
        Assert.Equal(WorkflowDataTypes.Json, listed.Function.Definition.Outputs["order"].DataType);
        Assert.Equal(Shape().Fields.ToArray(), listed.Function.Definition.Outputs["order"].Shape!.Fields.ToArray());
    }

    [Fact]
    public void A_json_port_without_a_shape_is_still_rejected_by_the_library()
    {
        var unshaped = Passthrough() with { Inputs = Passthrough().Inputs.SetItem("order", new("Order", WorkflowDataTypes.Json)) };
        var exception = Assert.Throws<ArgumentException>(() => new StudioGraphFunctionLibrary(directory).Add(unshaped, ""));
        Assert.Contains("shape", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
}
