using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Hosting;
using VisualAgentWorkflow.Studio;
using Xunit;

namespace VisualAgentWorkflow.Studio.Tests;

/// <summary>
/// Decision 0082 P3 minimum, per-entry isolation. Entries that need a newer reader are simulated with a scoped registry row
/// for a port member this build's strict loader rejects.
/// </summary>
public sealed class StudioUnsupportedEntryTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-unsupported-" + Guid.NewGuid().ToString("N"));
    private const string FutureFunctionId = "future.fn";

    private static ReaderFeatureRegistry Future() =>
        new([new("test-future-port-member", "A function port member from a newer build", ["**.inputs.*.futurePortMember"])]);

    private static GraphFunctionDefinition Function(string id, int version) => new(
        id, version, "Append suffix", "Appends a fixed suffix to text.",
        new Dictionary<string, GraphFunctionPort> { ["text"] = new("Text", "string") }.ToImmutableSortedDictionary(StringComparer.Ordinal),
        new Dictionary<string, GraphFunctionPort> { ["result"] = new("Result", "string") }.ToImmutableSortedDictionary(StringComparer.Ordinal),
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.FunctionInput, "1.0.0") { FunctionPortId = "text", OutputDataType = "string" },
            ["suffix"] = new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("!") },
            ["concat"] = new(NodeTypes.TextConcat, "1.0.0"),
            ["output"] = new(NodeTypes.FunctionOutput, "1.0.0") { FunctionPortId = "result", InputDataType = "string" }
        }.ToImmutableSortedDictionary(StringComparer.Ordinal),
        new Dictionary<string, ConnectionDefinition>
        {
            ["argument"] = new(new("input", "out"), new("concat", "left"), "data"),
            ["suffix"] = new(new("suffix", "out"), new("concat", "right"), "data"),
            ["result"] = new(new("concat", "out"), new("output", "in"), "data")
        }.ToImmutableSortedDictionary(StringComparer.Ordinal));

    private static WorkflowDefinition Caller(GraphFunctionDefinition function, string workflowId)
    {
        var call = new NodeDefinition(NodeTypes.FunctionCall, "1.0.0")
        { GraphFunction = new(function, GraphFunctionJson.ComputeHash(function)) };
        return new("1.27", workflowId, "input",
            new Dictionary<string, NodeDefinition>
            {
                ["input"] = new(NodeTypes.Input, "1.0.0"),
                ["condition"] = new(NodeTypes.BooleanConstant, "1.0.0") { BooleanConstant = new(true) },
                ["branch"] = new(NodeTypes.BooleanBranch, "1.0.0"),
                ["call"] = call,
                ["output"] = new(NodeTypes.Output, "1.0.0"),
                ["failure"] = new(NodeTypes.Terminate, "1.0.0") { Termination = new(WorkflowTerminationOutcomes.Failure) }
            }.ToImmutableSortedDictionary(StringComparer.Ordinal),
            new Dictionary<string, ConnectionDefinition>
            {
                ["condition"] = new(new("condition", "out"), new("branch", "condition"), "data"),
                ["argument"] = new(new("input", "out"), new("call", "text"), "data"),
                ["result"] = new(new("call", "result"), new("output", "in"), "data")
            }.ToImmutableSortedDictionary(StringComparer.Ordinal))
        {
            ExecutionConnections = new Dictionary<string, ConnectionDefinition>
            {
                ["activate"] = new(new("input", "then"), new("branch", "execute"), "execution"),
                ["success"] = new(new("branch", "true"), new("output", "execute"), "execution"),
                ["failure"] = new(new("branch", "false"), new("failure", "execute"), "execution")
            }.ToImmutableSortedDictionary(StringComparer.Ordinal)
        };
    }

    private static byte[] FunctionBytes(GraphFunctionDefinition function, string? injectedMember = null)
    {
        var item = new GraphFunctionCatalogEntry(new(function, GraphFunctionJson.ComputeHash(function)), "Text");
        var json = JsonNode.Parse(StudioProjectSourceArchive.SerializeGraphFunctionAsset(item))!;
        if (injectedMember is not null) json["item"]!["function"]!["definition"]!["inputs"]!["text"]![injectedMember] = 1;
        return Encoding.UTF8.GetBytes(json.ToJsonString());
    }

    private static byte[] WorkflowBytes(WorkflowDefinition definition) =>
        Encoding.UTF8.GetBytes(StudioProjectSourceArchive.SerializeWorkflowSource(definition, WorkflowLayout.Create(definition)));

    private static (StudioProjectManifest Manifest, SortedDictionary<string, byte[]> Files) Project(
        params (string Kind, string Id, string Version, string Path, byte[] Content)[] entries)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var manifestFiles = new List<StudioProjectFile>();
        foreach (var (kind, id, version, path, content) in entries)
        {
            files.Add(path, content);
            manifestFiles.Add(new(kind, id, version, path, StudioProjectSourceArchive.ComputeContentHash(content)));
        }
        return (new("1.0", "project-skip", "Skip project", [.. manifestFiles]), files);
    }

    private static byte[] Zip((StudioProjectManifest Manifest, SortedDictionary<string, byte[]> Files) project)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var entry = archive.CreateEntry(StudioProjectSourceArchive.ManifestFileName).Open())
                entry.Write(Encoding.UTF8.GetBytes(StudioProjectSourceArchive.SerializeManifest(project.Manifest)));
            foreach (var (path, content) in project.Files)
            {
                using var entry = archive.CreateEntry(path).Open();
                entry.Write(content);
            }
        }
        return output.ToArray();
    }

    private (byte[] Archive, StudioProjectStore Store, StudioProjectWorkspace Workspace) Target(
        (StudioProjectManifest Manifest, SortedDictionary<string, byte[]> Files) project)
    {
        var store = new StudioProjectStore(directory);
        var runtime = new LocalWorkflowRuntime(new FileRunJournal(Path.Combine(directory, "runs")),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LocalWorkflowRuntime>.Instance);
        return (Zip(project), store, new StudioProjectWorkspace(directory, store, runtime));
    }

    private static (string Kind, string Id, string Version, string Path, byte[] Content) UnreadableFunction() =>
        ("graph-function", FutureFunctionId, "1", "functions/future.fn/1.function", FunctionBytes(Function(FutureFunctionId, 1), "futurePortMember"));

    private static (string Kind, string Id, string Version, string Path, byte[] Content) ReadableFunction() =>
        ("graph-function", "ok.fn", "1", "functions/ok.fn/1.function", FunctionBytes(Function("ok.fn", 1)));

    [Fact]
    public void The_import_notice_stays_short_enough_for_a_redirect_when_many_entries_are_skipped()
    {
        var skipped = Enumerable.Range(0, 200).Select(index => new StudioSkippedEntry($"functions/f{index}.fn/1.function", "graph-function",
            $"f{index}.fn", "1", "reader.feature.unsupported", "x", "requires newer reader: " + new string('x', 400))).ToImmutableArray();

        var notice = StudioSkippedEntry.Notice(skipped);

        Assert.StartsWith("Imported with 200 entries skipped: functions/f0.fn/1.function", notice);
        Assert.EndsWith("; and 195 more.", notice);
        Assert.DoesNotContain("f5.fn", notice);
        Assert.True(Uri.EscapeDataString(notice).Length < 3000, "the escaped notice must fit a request line with room for the rest of the URL");
        Assert.Equal("Imported with 1 entry skipped: a (b)", StudioSkippedEntry.Notice([new("a", "k", "i", "1", "c", "f", "b")]));
    }

    [Fact]
    public async Task Import_skips_an_unreadable_unreferenced_function_by_name_and_imports_the_rest()
    {
        var (archive, store, workspace) = Target(Project(UnreadableFunction(), ReadableFunction()));
        using var _ = ReaderFeatureRegistry.Use(Future());

        var result = await StudioProjectSourceArchive.ImportAsNewProjectSkippingUnsupportedAsync(archive, store, workspace);

        var skipped = Assert.Single(result.Skipped);
        Assert.Equal("functions/future.fn/1.function", skipped.Path);
        Assert.Equal(FutureFunctionId, skipped.Id);
        Assert.Equal("reader.feature.unsupported", skipped.Code);
        Assert.Equal("test-future-port-member", skipped.Feature);
        Assert.Equal("requires newer reader: test-future-port-member", skipped.Message);
        Assert.Equal(["ok.fn"], workspace.Functions.List().Select(item => item.Function.Definition.FunctionId).ToArray());
    }

    [Fact]
    public async Task Strict_import_and_read_still_fail_closed_with_the_named_diagnostic()
    {
        var (archive, store, workspace) = Target(Project(UnreadableFunction(), ReadableFunction()));
        using var _ = ReaderFeatureRegistry.Use(Future());

        var error = await Assert.ThrowsAsync<NewerReaderFeatureException>(() =>
            StudioProjectSourceArchive.ImportAsNewProjectAsync(archive, store, workspace));
        Assert.Equal("test-future-port-member", error.Feature.Id);
        Assert.Throws<NewerReaderFeatureException>(() => StudioProjectSourceArchive.Read(archive));
        Assert.Single(store.List());
    }

    [Fact]
    public async Task Import_refuses_everything_when_an_imported_workflow_references_a_skipped_entry()
    {
        var caller = Caller(Function(FutureFunctionId, 1), "caller-workflow");
        var (archive, store, workspace) = Target(Project(UnreadableFunction(), ReadableFunction(),
            ("workflow", "caller-workflow", "draft", "workflows/caller-workflow.workflow", WorkflowBytes(caller))));
        using var _ = ReaderFeatureRegistry.Use(Future());

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            StudioProjectSourceArchive.ImportAsNewProjectSkippingUnsupportedAsync(archive, store, workspace));

        Assert.Contains("workflows/caller-workflow.workflow", error.Message);
        Assert.Contains(FutureFunctionId, error.Message);
        Assert.Contains("functions/future.fn/1.function", error.Message);
        Assert.Contains("dangling reference", error.Message);
        Assert.Single(store.List());
    }

    [Fact]
    public async Task Another_version_of_the_skipped_function_is_not_a_referrer()
    {
        var (archive, store, workspace) = Target(Project(UnreadableFunction(),
            ("graph-function", FutureFunctionId, "2", "functions/future.fn/2.function", FunctionBytes(Function(FutureFunctionId, 2)))));
        using var _ = ReaderFeatureRegistry.Use(Future());

        var result = await StudioProjectSourceArchive.ImportAsNewProjectSkippingUnsupportedAsync(archive, store, workspace);

        Assert.Equal("functions/future.fn/1.function", Assert.Single(result.Skipped).Path);
        Assert.Equal(2, Assert.Single(workspace.Functions.List()).Function.Definition.Version);
    }

    [Fact]
    public async Task Ordinary_unreadable_entries_stay_fatal_even_when_skipping_unsupported_entries()
    {
        var (archive, store, workspace) = Target(Project(
            ("graph-function", "bad.fn", "1", "functions/bad.fn/1.function", FunctionBytes(Function("bad.fn", 1), "garbage")),
            ReadableFunction()));
        using var _ = ReaderFeatureRegistry.Use(Future());

        var error = await Assert.ThrowsAnyAsync<JsonException>(() =>
            StudioProjectSourceArchive.ImportAsNewProjectSkippingUnsupportedAsync(archive, store, workspace));
        Assert.IsNotType<NewerReaderFeatureException>(error);
        Assert.Single(store.List());
    }

    [Fact]
    public void Catalog_listing_skips_an_unreadable_function_by_name_and_lists_the_rest()
    {
        WriteFolder(UnreadableFunction(), ReadableFunction());
        var catalog = new StudioFolderGraphFunctionCatalog(directory);
        using var _ = ReaderFeatureRegistry.Use(Future());

        var (assets, skipped) = catalog.ListAssetsWithSkipped();

        Assert.Equal("ok.fn", Assert.Single(assets).Item.Function.Definition.FunctionId);
        Assert.Equal("functions/future.fn/1.function", Assert.Single(skipped).Path);
        Assert.Equal("ok.fn", Assert.Single(catalog.List()).Function.Definition.FunctionId);
        // Writes stay fail-closed while an unreadable entry is present.
        Assert.Throws<NewerReaderFeatureException>(() => catalog.SaveNewVersion(Function("ok.fn", 2), "Text", WorkflowLayout.Create(StudioGraphFunctionAsset.Draft(Function("ok.fn", 2)))));
    }

    [Fact]
    public void Catalog_listing_fails_closed_when_a_folder_workflow_references_the_unreadable_function()
    {
        var caller = Caller(Function(FutureFunctionId, 1), "caller-workflow");
        WriteFolder(UnreadableFunction(), ReadableFunction(),
            ("workflow", "caller-workflow", "draft", "workflows/caller-workflow.workflow", WorkflowBytes(caller)));
        var catalog = new StudioFolderGraphFunctionCatalog(directory);
        using var _ = ReaderFeatureRegistry.Use(Future());

        var error = Assert.Throws<InvalidDataException>(() => catalog.ListAssets());
        Assert.Contains("workflows/caller-workflow.workflow", error.Message);
        Assert.Contains(FutureFunctionId, error.Message);
    }

    private void WriteFolder(params (string Kind, string Id, string Version, string Path, byte[] Content)[] entries)
    {
        var (manifest, files) = Project(entries);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, StudioProjectSourceArchive.ManifestFileName),
            StudioProjectSourceArchive.SerializeManifest(manifest));
        foreach (var (path, content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(directory, path))!);
            File.WriteAllBytes(Path.Combine(directory, path), content);
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
