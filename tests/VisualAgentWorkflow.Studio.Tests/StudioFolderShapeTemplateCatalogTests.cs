using System.Collections.Immutable;
using System.Text;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Studio;
using Xunit;

namespace VisualAgentWorkflow.Studio.Tests;

/// <summary>Decision 0082, "Records first slice": the template library is a project-folder file that no workflow, hash or older reader depends on.</summary>
public sealed class StudioFolderShapeTemplateCatalogTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-shape-templates-" + Guid.NewGuid().ToString("N"));

    private static JsonObjectShape Order() => new(
    [
        new("customer", "Customer", "string", true),
        new("lines", "Lines", "array", true) { ElementShape = new([new("sku", "SKU", "string", true)]) }
    ]);

    private StudioFolderShapeTemplateCatalog NewProject()
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, StudioProjectSourceArchive.ManifestFileName),
            """{"formatVersion":"1.0","projectId":"project-templates","projectName":"Project templates","files":[]}""");
        return new(directory);
    }

    private string ManifestHash() => StudioProjectSourceArchive.ComputeManifestHash(StudioProjectSourceDirectory.Read(directory).Manifest);

    [Fact]
    public void Templates_round_trip_replace_by_name_and_delete()
    {
        var catalog = NewProject();
        Assert.Empty(catalog.List());
        var saved = catalog.Save("  Order  ", Order());
        Assert.Equal("Order", saved.Name);
        Assert.Equal(Order(), Assert.Single(new StudioFolderShapeTemplateCatalog(directory).List()).Shape);

        var replaced = catalog.Save("order", new JsonObjectShape([new("only", "Only", "string", true)]));
        Assert.Equal(saved.Id, replaced.Id);
        Assert.Single(catalog.List().Single().Shape.Fields);

        Assert.False(catalog.Delete("missing"));
        Assert.True(catalog.Delete(saved.Id));
        Assert.Empty(catalog.List());
        Assert.False(File.Exists(Path.Combine(directory, StudioFolderShapeTemplateCatalog.FileName)));
    }

    private static WorkflowDefinition Workflow() => new(
        WorkflowSchemaVersions.UnifiedWorkflowGraph, "intake", "input",
        ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0") { InputDataType = "json" })
            .Add("output", new(NodeTypes.Output, "1.0.0") { OutputDataType = "json" }),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("data", new(new("input", "out"), new("output", "in"), "data")))
    {
        ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("run", new(new("input", "then"), new("output", "execute"), "execution"))
    };

    [Fact]
    public void Editing_or_deleting_a_template_leaves_saved_workflows_byte_identical_and_valid()
    {
        var catalog = NewProject();
        var template = catalog.Save("Order", Order());
        var inserted = GraphEditing.InsertInputShape(Workflow(), "input", catalog.List().Single().Shape);
        var workflows = new StudioFolderWorkflowSource(directory);
        var saved = workflows.Save(inserted, WorkflowLayout.Create(inserted), null);
        var workflowPath = Path.Combine(directory, saved.RelativePath);
        var savedBytes = File.ReadAllBytes(workflowPath);
        var manifestBefore = ManifestHash();

        catalog.Save("Order", new JsonObjectShape([new("changed", "Changed", "integer", true)]));
        Assert.Equal(savedBytes, File.ReadAllBytes(workflowPath));
        catalog.Save("Order", Order());
        Assert.True(catalog.Delete(template.Id));
        Assert.Empty(catalog.List());

        Assert.Equal(savedBytes, File.ReadAllBytes(workflowPath));
        Assert.Equal(manifestBefore, ManifestHash());
        var reread = StudioProjectSourceArchive.DeserializeWorkflowSource(File.ReadAllBytes(workflowPath)).Definition;
        Assert.Empty(WorkflowValidator.Validate(reread));
        Assert.Equal(inserted.Nodes["input"].InputShape, reread.Nodes["input"].InputShape);
        Assert.DoesNotContain(template.Id, Encoding.UTF8.GetString(savedBytes), StringComparison.Ordinal);
    }

    [Fact]
    public void A_template_file_is_ignored_by_the_manifest_reader_export_and_older_readers()
    {
        var catalog = NewProject();
        var before = ManifestHash();
        var manifestBytes = File.ReadAllBytes(Path.Combine(directory, StudioProjectSourceArchive.ManifestFileName));
        catalog.Save("Order", Order());

        // The manifest is untouched and the folder still reads: an older Studio only opens files the manifest lists, so it never sees the sidecar.
        Assert.Equal(manifestBytes, File.ReadAllBytes(Path.Combine(directory, StudioProjectSourceArchive.ManifestFileName)));
        var (manifest, files) = StudioProjectSourceDirectory.Read(directory);
        Assert.Equal(before, StudioProjectSourceArchive.ComputeManifestHash(manifest));
        Assert.Empty(manifest.Files);
        Assert.DoesNotContain(StudioFolderShapeTemplateCatalog.FileName, files.Keys);
        Assert.DoesNotContain(manifest.Files, file => file.Path == StudioFolderShapeTemplateCatalog.FileName);
        Assert.Equal(before, ManifestHash());

        // A new asset kind in the manifest is what makes an older reader refuse the whole folder; this storage never adds one.
        var hazard = """{"formatVersion":"1.3","projectId":"project-templates","projectName":"x","files":[{"kind":"shape-template","id":"a","version":"1","path":"templates/a.template","sha256":"0000000000000000000000000000000000000000000000000000000000000000"}],"directories":["templates"]}""";
        Assert.Throws<InvalidDataException>(() => StudioProjectSourceArchive.DeserializeManifest(Encoding.UTF8.GetBytes(hazard)));
    }

    [Fact]
    public void A_corrupt_or_record_typed_template_file_is_refused_on_read_and_never_repaired_silently()
    {
        var catalog = NewProject();
        var path = Path.Combine(directory, StudioFolderShapeTemplateCatalog.FileName);
        foreach (var json in new[]
        {
            "{ not json",
            """{"formatVersion":"2.0","templates":[]}""",
            """{"formatVersion":"1.0","templates":[{"id":"a","name":"Bad","shape":{"fields":[{"id":"a","name":"A","type":"record<x@1>","required":true}]}}]}""",
            """{"formatVersion":"1.0","templates":[{"id":"a","name":"A","shape":{"fields":[{"id":"a","name":"A","type":"string","required":true}]},"extra":1}]}""",
            """{"formatVersion":"1.0","templates":[{"id":"a","name":"A","shape":{"fields":[{"id":"a","name":"A","type":"string","required":true}]}},{"id":"b","name":"a","shape":{"fields":[{"id":"a","name":"A","type":"string","required":true}]}}]}"""
        })
        {
            File.WriteAllText(path, json);
            Assert.Throws<InvalidDataException>(() => catalog.List());
            Assert.ThrowsAny<Exception>(() => catalog.Save("Other", Order()));
            Assert.Equal(json, File.ReadAllText(path));
        }
        // The project itself still opens: the template file never affects the manifest reader.
        Assert.NotNull(StudioProjectSourceDirectory.Read(directory).Manifest);
    }

    [Fact]
    public void Saving_refuses_bad_names_unsaveable_shapes_and_a_full_library()
    {
        var catalog = NewProject();
        Assert.Throws<ArgumentException>(() => catalog.Save(" ", Order()));
        Assert.Throws<ArgumentException>(() => catalog.Save("Empty", new JsonObjectShape([])));
        Assert.Throws<ArgumentException>(() => catalog.Save("Bad", new JsonObjectShape([new("a", "A", "record<x@1>", true)])));
        for (var index = 0; index < ShapeTemplates.MaximumTemplates; index++) catalog.Save("Template " + index, Order());
        Assert.Throws<ArgumentException>(() => catalog.Save("One too many", Order()));
        Assert.Equal(ShapeTemplates.MaximumTemplates, catalog.List().Count);
        catalog.Save("template 0", new JsonObjectShape([new("a", "A", "string", true)]));
        Assert.Equal(ShapeTemplates.MaximumTemplates, catalog.List().Count);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
