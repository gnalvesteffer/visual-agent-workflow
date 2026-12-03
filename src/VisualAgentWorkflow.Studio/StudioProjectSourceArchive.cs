using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Studio;

public sealed record StudioProjectFile(string Kind, string Id, string Version, string Path, string Sha256);
public sealed record StudioProjectManifest(string FormatVersion, string ProjectId, string ProjectName,
    ImmutableArray<StudioProjectFile> Files, ImmutableArray<string> Directories = default);
public sealed record StudioWorkflowSource(string FormatVersion, WorkflowDefinition Definition, WorkflowLayout Layout);

/// <summary>Deterministic, credential-free source snapshot export. Not a consumer runtime installer.</summary>
/// <summary>An archive or folder entry that could not be read because it needs a newer reader.</summary>
public sealed record StudioSkippedEntry(string Path, string Kind, string Id, string Version, string Code, string Feature, string Message)
{
    internal static StudioSkippedEntry From(StudioProjectFile file, NewerReaderFeatureException exception) =>
        new(file.Path, file.Kind, file.Id, file.Version, NewerReaderFeatureException.Code, exception.Feature.Id, exception.Message);

    private const int ListedEntries = 5;
    private const int MaximumMessageCharacters = 160;

    /// <summary>The import notice carried in a redirect query string. It names the first few skipped entries and counts the rest, so an
    /// archive with many unreadable entries cannot push the redirect past the request-line limit and replace the notice with an error page.</summary>
    public static string Notice(ImmutableArray<StudioSkippedEntry> skipped)
    {
        var listed = skipped.Take(ListedEntries).Select(entry => $"{entry.Path} ({Truncate(entry.Message)})");
        var remainder = skipped.Length - ListedEntries;
        return $"Imported with {skipped.Length} entr{(skipped.Length == 1 ? "y" : "ies")} skipped: " + string.Join("; ", listed) +
            (remainder > 0 ? $"; and {remainder} more." : string.Empty);
    }

    private static string Truncate(string message) =>
        message.Length <= MaximumMessageCharacters ? message : message[..MaximumMessageCharacters].TrimEnd() + "…";
}

public sealed record StudioProjectImportResult(StudioProject Project, ImmutableArray<StudioSkippedEntry> Skipped);

public static class StudioProjectSourceArchive
{
    public const string ManifestFileName = "vaw.project.json";
    public const string FormatVersion = "1.3";
    public const string FolderFormatVersion = "1.1";
    public const string LegacyFormatVersion = "1.0";
    public const string DocumentationFormatVersion = "1.2";
    public const string WorkflowSourceFormatVersion = "1.0";
    public const int MaximumFiles = 2_000;
    public const int MaximumFileBytes = 3 * 1024 * 1024;
    public const int MaximumArchiveBytes = 32 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 64
    };

    public static async Task<byte[]> CreateAsync(StudioProjectWorkspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var sourceFiles = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var assetEntries = new List<StudioProjectFile>();

        foreach (var draft in await workspace.Catalog.ListDraftsAsync().WaitAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var layout = workspace.Catalog is IWorkflowDesignCatalog designs
                ? (await designs.GetDesignAsync(draft.Definition.WorkflowId).WaitAsync(cancellationToken))?.Layout
                : null;
            var json = SerializeWorkflowSource(draft.Definition, layout ?? WorkflowLayout.Create(draft.Definition));
            Add(sourceFiles, assetEntries, "workflow", draft.Definition.WorkflowId, "draft",
                WorkflowDraftPath(draft.Definition.WorkflowId, Hash(System.Text.Encoding.UTF8.GetBytes(json))), json);
        }

        foreach (var item in workspace.Skills.List())
        {
            var json = SerializeSkillAsset(item);
            var contentHash = ComputeContentHash(System.Text.Encoding.UTF8.GetBytes(json));
            Add(sourceFiles, assetEntries, "skill", item.Skill.Id, item.Skill.Version,
                SkillAssetPath(item.Skill.Id, item.Skill.Version, contentHash), json);
        }
        foreach (var item in workspace.AgentProfiles.List())
            Add(sourceFiles, assetEntries, "agent-profile", item.Profile.Id, item.Profile.Version,
                AssetPath("agents", item.Profile.Id, item.Profile.Version), JsonSerializer.Serialize(item, JsonOptions));
        foreach (var asset in workspace.Functions.ListAssets())
        {
            var item = asset.Item;
            var version = item.Function.Definition.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Add(sourceFiles, assetEntries, "graph-function", item.Function.Definition.FunctionId, version,
                AssetPath("functions", item.Function.Definition.FunctionId, version), SerializeGraphFunctionAsset(item, asset.Layout));
        }
        foreach (var revision in workspace.Interfaces.ListInterfaceRevisions())
            Add(sourceFiles, assetEntries, "workflow-interface", revision.Definition.InterfaceId,
                revision.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                VersionedAssetPath("interfaces", revision.Definition.InterfaceId,
                    revision.Version.ToString(System.Globalization.CultureInfo.InvariantCulture), revision.ContentHash),
                WorkflowInterfaceJson.Serialize(revision));
        foreach (var revision in workspace.Interfaces.ListImplementationRevisions())
            Add(sourceFiles, assetEntries, "workflow-interface-implementation", revision.Definition.ImplementationId,
                revision.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                VersionedAssetPath("implementations", revision.Definition.ImplementationId,
                    revision.Version.ToString(System.Globalization.CultureInfo.InvariantCulture), revision.ContentHash),
                WorkflowInterfaceJson.Serialize(revision));

        var manifest = new StudioProjectManifest(FormatVersion, workspace.CurrentProjectId, workspace.CurrentProjectName,
            assetEntries.OrderBy(file => file.Path, StringComparer.Ordinal).ToImmutableArray(),
            DirectoriesForPaths(assetEntries.Select(file => file.Path)));
        if (assetEntries.Count > MaximumFiles) throw new InvalidDataException("Project contains too many assets.");
        return CreateArchive(manifest, sourceFiles);
    }

    public static byte[] CreateArchive(StudioProjectManifest manifest, IReadOnlyDictionary<string, byte[]> files) =>
        CreateArchive(manifest, files, skipUnsupported: false);

    internal static byte[] CreateArchive(StudioProjectManifest manifest, IReadOnlyDictionary<string, byte[]> files, bool skipUnsupported)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(manifest);
        // Format 1.0/1.1 manifests predate explicit directory entries.
        // Normalize their optional field before validation and JSON serialization.
        var normalizedManifest = manifest.Directories.IsDefault ? manifest with { Directories = [] } : manifest;
        ValidateManifest(normalizedManifest);
        ValidateFiles(normalizedManifest, files, skipUnsupported);
        if (files.Count > MaximumFiles || files.Values.Any(content => content.Length > MaximumFileBytes))
            throw new InvalidDataException("Project source exceeds the supported file limits.");
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(normalizedManifest, JsonOptions);
        if (manifestBytes.Length > MaximumFileBytes || files.Values.Sum(content => (long)content.Length) + manifestBytes.Length > MaximumArchiveBytes)
            throw new InvalidDataException("Project source exceeds the supported size.");
        var sortedFiles = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in files) sortedFiles.Add(file.Key, file.Value);
        return Zip(manifestBytes, sortedFiles);
    }

    /// <summary>Validates archive paths, bounds, manifest membership, and content hashes without extracting files.</summary>
    public static (StudioProjectManifest Manifest, IReadOnlyDictionary<string, byte[]> Files) Read(ReadOnlyMemory<byte> archive)
    {
        var (manifest, files, _) = ReadCore(archive, skipUnsupported: false);
        return (manifest, files);
    }

    /// <summary>
    /// Like <see cref="Read"/>, but an entry that fails to load only because it needs a newer reader
    /// (<see cref="NewerReaderFeatureException"/>) is reported and left out instead of failing the archive. Any other
    /// failure, and any skipped entry that an accepted entry still references, fails closed.
    /// </summary>
    public static (StudioProjectManifest Manifest, IReadOnlyDictionary<string, byte[]> Files, ImmutableArray<StudioSkippedEntry> Skipped)
        ReadSkippingUnsupported(ReadOnlyMemory<byte> archive) => ReadCore(archive, skipUnsupported: true);

    internal static (StudioProjectManifest Manifest, IReadOnlyDictionary<string, byte[]> Files, ImmutableArray<StudioSkippedEntry> Skipped)
        ReadCoreForDirectory(ReadOnlyMemory<byte> archive, bool skipUnsupported) => ReadCore(archive, skipUnsupported);

    private static (StudioProjectManifest Manifest, IReadOnlyDictionary<string, byte[]> Files, ImmutableArray<StudioSkippedEntry> Skipped)
        ReadCore(ReadOnlyMemory<byte> archive, bool skipUnsupported)
    {
        if (archive.Length is <= 0 or > MaximumArchiveBytes) throw new InvalidDataException("Project archive size is outside the supported limit.");
        using var stream = new MemoryStream(archive.ToArray(), writable: false);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        if (zip.Entries.Count is < 1 or > MaximumFiles + 1) throw new InvalidDataException("Project archive has an unsupported number of files.");

        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var uniquePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalBytes = 0;
        foreach (var entry in zip.Entries)
        {
            ValidatePath(entry.FullName);
            if (entry.FullName.EndsWith('/')) throw new InvalidDataException("Project archive must not contain directory entries.");
            if ((entry.ExternalAttributes & 0xF0000000) == 0xA0000000)
                throw new InvalidDataException("Project archive must not contain symbolic links.");
            if (!uniquePaths.Add(entry.FullName)) throw new InvalidDataException("Project archive contains duplicate or case-colliding paths.");
            if (entry.Length is < 0 or > MaximumFileBytes) throw new InvalidDataException("A project file exceeds the supported size.");
            totalBytes = checked(totalBytes + (int)entry.Length);
            if (totalBytes > MaximumArchiveBytes) throw new InvalidDataException("Project contents exceed the supported size.");
            using var entryStream = entry.Open();
            var content = ReadBounded(entryStream, (int)entry.Length);
            if (!files.TryAdd(entry.FullName, content)) throw new InvalidDataException("Project archive contains duplicate paths.");
        }

        if (!files.Remove(ManifestFileName, out var manifestBytes)) throw new InvalidDataException("Project manifest is missing.");
        var manifest = DeserializeManifest(manifestBytes);
        var skipped = ValidateFiles(manifest, files, skipUnsupported);
        return (manifest, files, skipped);
    }

    /// <summary>Imports a validated source snapshot as a new local project. Run history and host settings are not imported.</summary>
    public static async Task<StudioProject> ImportAsNewProjectAsync(ReadOnlyMemory<byte> archive,
        StudioProjectStore store, StudioProjectWorkspace workspace, CancellationToken cancellationToken = default) =>
        (await ImportCoreAsync(archive, store, workspace, skipUnsupported: false, cancellationToken)).Project;

    /// <summary>
    /// Imports like <see cref="ImportAsNewProjectAsync"/> but skips, by name, entries that need a newer reader. The
    /// result lists every skipped entry; callers must show it. Unreferenced skipped entries are the only ones dropped.
    /// </summary>
    public static Task<StudioProjectImportResult> ImportAsNewProjectSkippingUnsupportedAsync(ReadOnlyMemory<byte> archive,
        StudioProjectStore store, StudioProjectWorkspace workspace, CancellationToken cancellationToken = default) =>
        ImportCoreAsync(archive, store, workspace, skipUnsupported: true, cancellationToken);

    private static async Task<StudioProjectImportResult> ImportCoreAsync(ReadOnlyMemory<byte> archive,
        StudioProjectStore store, StudioProjectWorkspace workspace, bool skipUnsupported, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(workspace);

        // Parse and validate the complete archive before creating any project state.
        var (manifest, files, skipped) = ReadCore(archive, skipUnsupported);
        var skippedPaths = skipped.Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);
        var workflows = new List<StudioWorkflowSource>();
        var skills = new List<SkillLibraryItem>();
        var profiles = new List<AgentProfileLibraryItem>();
        var functions = new List<StudioGraphFunctionAsset>();
        var interfaces = new List<WorkflowInterfaceRevision>();
        var implementations = new List<WorkflowInterfaceImplementationRevision>();
        foreach (var file in manifest.Files.Where(file => !skippedPaths.Contains(file.Path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = files[file.Path];
            switch (file.Kind)
            {
                case "workflow": workflows.Add(DeserializeWorkflowSource(content)); break;
                case "skill": skills.Add(JsonSerializer.Deserialize<SkillLibraryItem>(content, JsonOptions)!); break;
                case "agent-profile": profiles.Add(JsonSerializer.Deserialize<AgentProfileLibraryItem>(content, JsonOptions)!); break;
                case "graph-function": functions.Add(DeserializeGraphFunctionSourceAsset(content)); break;
                case "workflow-interface": interfaces.Add(WorkflowInterfaceJson.DeserializeRevision(System.Text.Encoding.UTF8.GetString(content))); break;
                case "workflow-interface-implementation": implementations.Add(WorkflowInterfaceJson.DeserializeImplementationRevision(System.Text.Encoding.UTF8.GetString(content))); break;
            }
        }
        var project = store.Create(manifest.ProjectName);
        var previousProjectId = workspace.CurrentProjectId;
        try
        {
            workspace.Select(project.Id);
            foreach (var source in workflows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (workspace.Catalog is not IWorkflowDesignCatalog designs)
                    throw new InvalidOperationException("The selected workflow catalog does not support workflow layouts.");
                await designs.SaveDesignAsync(source.Definition, source.Layout, 0).WaitAsync(cancellationToken);
            }
            foreach (var item in skills)
            {
                cancellationToken.ThrowIfCancellationRequested();
                workspace.Skills.Add(item.Skill.Id, item.Skill.Version, item.Skill.Name, item.Skill.Instructions, item.Folder);
            }
            foreach (var item in profiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                workspace.AgentProfiles.Add(item.Profile, item.Folder);
            }
            foreach (var item in functions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                workspace.Functions.Add(item.Item.Function.Definition, item.Item.Folder, item.Layout);
            }
            foreach (var revision in interfaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                workspace.Interfaces.Add(revision);
            }
            foreach (var revision in implementations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                workspace.Interfaces.Add(revision);
            }
            return new(project, skipped);
        }
        catch
        {
            // A new imported project must never become the selected workspace after a failed import.
            store.SetArchived(project.Id, true);
            workspace.Select(previousProjectId);
            throw;
        }
    }

    public static string SerializeManifest(StudioProjectManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var normalizedManifest = manifest.Directories.IsDefault ? manifest with { Directories = [] } : manifest;
        ValidateManifest(normalizedManifest);
        return JsonSerializer.Serialize(normalizedManifest, JsonOptions);
    }

    public static string WorkflowDraftPath(string workflowId, string contentHash)
    {
        if (!ValidAssetId(workflowId) || contentHash is null || contentHash.Length != 64 || !contentHash.All(Uri.IsHexDigit))
            throw new ArgumentException("A safe workflow ID and SHA-256 content hash are required.");
        var safeId = Segment(workflowId);
        var idHash = Hash(System.Text.Encoding.UTF8.GetBytes(workflowId))[..8];
        return $"workflows/{safeId}-{idHash}-{contentHash[..16].ToLowerInvariant()}.workflow";
    }

    /// <summary>Returns the stable, Git-friendly source path for a mutable folder workflow.</summary>
    public static string WorkflowSourcePath(string workflowId, string directory = "workflows")
    {
        if (!ValidAssetId(workflowId)) throw new ArgumentException("A safe workflow ID is required.", nameof(workflowId));
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("A workflow directory is required.", nameof(directory));
        var safeId = Segment(workflowId);
        var idHash = Hash(System.Text.Encoding.UTF8.GetBytes(workflowId))[..8];
        return $"{directory.TrimEnd('/')}/{safeId}-{idHash}.workflow";
    }

    public static bool IsStableWorkflowPath(StudioProjectFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var directory = Path.GetDirectoryName(file.Path)?.Replace('\\', '/') ?? string.Empty;
        return file.Kind == "workflow" && string.Equals(file.Path, WorkflowSourcePath(file.Id, directory), StringComparison.Ordinal);
    }

    /// <summary>Returns the deterministic, content-independent source path for a reusable project asset.</summary>
    public static string StableSkillSourcePath(string id, string version) => AssetPath("skills", id, version);

    public static string StableAgentProfileSourcePath(string id, string version) => AssetPath("agents", id, version);

    public static string StableGraphFunctionSourcePath(string id, string version) => AssetPath("functions", id, version);

    public static bool IsStableReusableAssetPath(StudioProjectFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return file.Kind switch
        {
            "skill" => string.Equals(file.Path, StableSkillSourcePath(file.Id, file.Version), StringComparison.Ordinal),
            "agent-profile" => string.Equals(file.Path, StableAgentProfileSourcePath(file.Id, file.Version), StringComparison.Ordinal),
            "graph-function" => string.Equals(file.Path, StableGraphFunctionSourcePath(file.Id, file.Version), StringComparison.Ordinal),
            _ => false
        };
    }

    /// <summary>Refreshes manifest hashes for valid, stable workflow source files edited outside Studio.</summary>
    public static StudioProjectManifest RefreshMutableWorkflowHashes(StudioProjectManifest manifest,
        IReadOnlyDictionary<string, byte[]> files)
    {
        var updated = manifest.Files.ToBuilder();
        var changed = false;
        for (var index = 0; index < updated.Count; index++)
        {
            var file = updated[index];
            if (!IsStableWorkflowPath(file) || !files.TryGetValue(file.Path, out var content) ||
                string.Equals(file.Sha256, ComputeContentHash(content), StringComparison.Ordinal)) continue;
            var source = DeserializeWorkflowSource(content);
            if (!string.Equals(source.Definition.WorkflowId, file.Id, StringComparison.Ordinal))
                throw new InvalidDataException($"Project asset '{file.Path}' does not match its workflow ID.");
            updated[index] = file with { Sha256 = ComputeContentHash(content) };
            changed = true;
        }
        return changed ? manifest with { Files = updated.ToImmutable() } : manifest;
    }

    /// <summary>
    /// Refreshes hashes for stable reusable source files edited outside Studio after validating
    /// their declared identity and semantic asset contract. Content-addressed revisions are untouched.
    /// </summary>
    public static StudioProjectManifest RefreshMutableReusableAssetHashes(StudioProjectManifest manifest,
        IReadOnlyDictionary<string, byte[]> files)
    {
        var updated = manifest.Files.ToBuilder();
        var changed = false;
        for (var index = 0; index < updated.Count; index++)
        {
            var file = updated[index];
            if (!IsStableReusableAssetPath(file) || !files.TryGetValue(file.Path, out var content) ||
                string.Equals(file.Sha256, ComputeContentHash(content), StringComparison.Ordinal)) continue;
            ValidateLibraryAsset(file, content);
            updated[index] = file with { Sha256 = ComputeContentHash(content) };
            changed = true;
        }
        return changed ? manifest with { Files = updated.ToImmutable() } : manifest;
    }

    public static string SkillAssetPath(string id, string version, string contentHash)
    {
        if (contentHash is null || contentHash.Length != 64 || !contentHash.All(Uri.IsHexDigit))
            throw new ArgumentException("A SHA-256 content hash is required.", nameof(contentHash));
        var basePath = AssetPath("skills", id, version);
        return basePath[..basePath.LastIndexOf('.')] + "-" + contentHash.ToLowerInvariant() + ".skill";
    }

    public static string VersionedAssetPath(string directory, string id, string version, string contentHash)
    {
        if (directory is not ("agents" or "functions" or "interfaces" or "implementations"))
            throw new ArgumentException("A supported project asset directory is required.", nameof(directory));
        if (contentHash is null || contentHash.Length != 64 || !contentHash.All(Uri.IsHexDigit))
            throw new ArgumentException("A SHA-256 content hash is required.", nameof(contentHash));
        var basePath = AssetPath(directory, id, version);
        var extension = directory switch
        {
            "agents" => ".agent",
            "functions" => ".function",
            "interfaces" => ".interface",
            "implementations" => ".implementation",
            _ => throw new ArgumentException("A supported project asset directory is required.", nameof(directory))
        };
        return basePath[..basePath.LastIndexOf('.')] + "-" + contentHash.ToLowerInvariant() + extension;
    }

    public static string SerializeSkillAsset(SkillLibraryItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return JsonSerializer.Serialize(item, JsonOptions).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    public static SkillLibraryItem DeserializeSkillAsset(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is <= 0 or > MaximumFileBytes)
            throw new InvalidDataException("Project skill size is outside the supported limit.");
        using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicateProperties(document.RootElement);
        return JsonSerializer.Deserialize<SkillLibraryItem>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Project skill is empty.");
    }

    public static string SerializeAgentProfileAsset(AgentProfileLibraryItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return JsonSerializer.Serialize(item, JsonOptions).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    public static AgentProfileLibraryItem DeserializeAgentProfileAsset(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is <= 0 or > MaximumFileBytes)
            throw new InvalidDataException("Project agent profile size is outside the supported limit.");
        using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicateProperties(document.RootElement);
        return JsonSerializer.Deserialize<AgentProfileLibraryItem>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Project agent profile is empty.");
    }

    public static string SerializeGraphFunctionAsset(GraphFunctionCatalogEntry item, WorkflowLayout? layout = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var asset = StudioGraphFunctionAsset.Create(item, layout);
        return JsonSerializer.Serialize(asset, JsonOptions).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    public static GraphFunctionCatalogEntry DeserializeGraphFunctionAsset(ReadOnlySpan<byte> bytes)
        => DeserializeGraphFunctionSourceAsset(bytes).Item;

    public static StudioGraphFunctionAsset DeserializeGraphFunctionSourceAsset(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is <= 0 or > MaximumFileBytes)
            throw new InvalidDataException("Project graph function size is outside the supported limit.");
        return StudioGraphFunctionAsset.Deserialize(bytes, JsonOptions);
    }

    public static string ComputeManifestHash(StudioProjectManifest manifest) =>
        ComputeContentHash(System.Text.Encoding.UTF8.GetBytes(SerializeManifest(manifest)));

    public static string ComputeContentHash(ReadOnlySpan<byte> content) => Hash(content.ToArray());

    public static StudioProjectManifest DeserializeManifest(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is <= 0 or > MaximumFileBytes) throw new InvalidDataException("Project manifest size is outside the supported limit.");
        using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicateProperties(document.RootElement);
        var manifest = JsonSerializer.Deserialize<StudioProjectManifest>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Project manifest is empty.");
        ValidateManifest(manifest);
        return manifest;
    }

    public static string SerializeWorkflowSource(WorkflowDefinition definition, WorkflowLayout layout)
    {
        var normalizedDefinition = WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(definition));
        var normalizedLayout = WorkflowLayoutJson.Deserialize(WorkflowLayoutJson.Serialize(layout, normalizedDefinition), normalizedDefinition);
        return JsonSerializer.Serialize(new StudioWorkflowSource(WorkflowSourceFormatVersion, normalizedDefinition, normalizedLayout), JsonOptions)
            .Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    public static StudioWorkflowSource DeserializeWorkflowSource(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is <= 0 or > MaximumFileBytes) throw new InvalidDataException("Workflow source size is outside the supported limit.");
        using var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
        RejectDuplicateProperties(document.RootElement);
        var source = ReaderFeatureRegistry.Deserialize<StudioWorkflowSource>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Workflow source is empty.");
        if (source.FormatVersion != WorkflowSourceFormatVersion || source.Definition is null || source.Layout is null)
            throw new InvalidDataException("Workflow source is incomplete or uses an unsupported format version.");
        var definition = WorkflowJson.DeserializeDraft(WorkflowJson.SerializeDraft(source.Definition));
        var layout = WorkflowLayoutJson.Deserialize(WorkflowLayoutJson.Serialize(source.Layout, definition), definition);
        return new(source.FormatVersion, definition, layout);
    }

    private static void ValidateManifest(StudioProjectManifest manifest)
    {
        if (manifest.FormatVersion is not (FormatVersion or DocumentationFormatVersion or FolderFormatVersion or LegacyFormatVersion) || !ValidProjectId(manifest.ProjectId) ||
            string.IsNullOrWhiteSpace(manifest.ProjectName) || manifest.ProjectName.Length > 80 ||
            manifest.ProjectName.Any(char.IsControl) || manifest.Files.IsDefault || manifest.Files.Length > MaximumFiles)
            throw new InvalidDataException("Project manifest is invalid or uses an unsupported format version.");

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!manifest.Directories.IsDefault)
        {
            if (manifest.Directories.Length > MaximumFiles)
                throw new InvalidDataException("Project manifest contains too many directories.");
            foreach (var directory in manifest.Directories)
            {
                ValidatePath(directory);
                if (!directories.Add(directory))
                    throw new InvalidDataException("Project manifest contains duplicate or case-colliding directories.");
            }
            foreach (var directory in directories)
            {
                var segments = directory.Split('/');
                if (segments.Length > 1 && !directories.Contains(string.Join('/', segments[..^1])))
                    throw new InvalidDataException("Project manifest must list every parent directory.");
            }
        }
        var assetIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            if (file is null || !ValidAssetId(file.Id) || string.IsNullOrWhiteSpace(file.Version) || file.Version.Length > 64 ||
                file.Version.Any(char.IsControl) || file.Sha256 is null || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit) ||
                file.Kind is not ("workflow" or "skill" or "agent-profile" or "graph-function" or "workflow-interface" or "workflow-interface-implementation" or "documentation"))
                throw new InvalidDataException("Project manifest contains an invalid asset reference.");
            ValidatePath(file.Path);
            var expectedExtension = file.Kind switch
            {
                "workflow" => ".workflow",
                "skill" => ".skill",
                "agent-profile" => ".agent",
                "graph-function" => ".function",
                "workflow-interface" => ".interface",
                "workflow-interface-implementation" => ".implementation",
                _ => ".md"
            };
            var legacyPrefix = file.Kind switch
            {
                "workflow" => "workflows/",
                "skill" => "skills/",
                "agent-profile" => "agents/",
                "graph-function" => "functions/",
                "workflow-interface" => "interfaces/",
                "workflow-interface-implementation" => "implementations/",
                _ => "docs/"
            };
            var actualExtension = Path.GetExtension(file.Path);
            if ((file.Kind is "workflow-interface" or "workflow-interface-implementation") &&
                manifest.FormatVersion != FormatVersion)
                throw new InvalidDataException("Workflow interface assets require project manifest format 1.3 or newer.");
            if (file.Kind == "documentation" && manifest.FormatVersion is not (FormatVersion or DocumentationFormatVersion))
                throw new InvalidDataException("Markdown documentation requires project manifest format 1.2 or newer.");
            if ((!string.Equals(manifest.FormatVersion, LegacyFormatVersion, StringComparison.Ordinal) &&
                 !string.Equals(actualExtension, expectedExtension, StringComparison.OrdinalIgnoreCase) &&
                 (file.Kind == "documentation" || !string.Equals(actualExtension, ".json", StringComparison.OrdinalIgnoreCase))) ||
                (string.Equals(manifest.FormatVersion, LegacyFormatVersion, StringComparison.Ordinal) &&
                 !file.Path.StartsWith(legacyPrefix, StringComparison.Ordinal)) || !paths.Add(file.Path) ||
                !assetIds.Add($"{file.Kind}\0{file.Id}\0{file.Version}"))
                throw new InvalidDataException("Project manifest contains duplicate or incompatible asset paths.");
        }
        foreach (var path in paths)
        {
            var segments = path.Split('/');
            var parentCount = segments.Length - 1;
            for (var index = 1; index <= parentCount; index++)
                if (!directories.Contains(string.Join('/', segments[..index])) && manifest.FormatVersion != LegacyFormatVersion)
                    throw new InvalidDataException("Project manifest must list every parent directory for each asset.");
            if (directories.Contains(path))
                throw new InvalidDataException("Project manifest path cannot be both a file and a directory.");
        }
        foreach (var directory in directories)
            if (paths.Contains(directory)) throw new InvalidDataException("Project manifest path cannot be both a file and a directory.");
    }

    private static void ValidateFiles(StudioProjectManifest manifest, IReadOnlyDictionary<string, byte[]> files) =>
        ValidateFiles(manifest, files, skipUnsupported: false);

    private static ImmutableArray<StudioSkippedEntry> ValidateFiles(StudioProjectManifest manifest,
        IReadOnlyDictionary<string, byte[]> files, bool skipUnsupported)
    {
        var skipped = new List<StudioSkippedEntry>();
        if (files.Count != manifest.Files.Length) throw new InvalidDataException("Project archive contains files missing from or extra to its manifest.");
        foreach (var file in manifest.Files)
        {
            if (!files.TryGetValue(file.Path, out var content) || !string.Equals(Hash(content), file.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException($"Project asset '{file.Path}' is missing or has a content hash mismatch.");
            if (file.Kind == "workflow")
            {
                try
                {
                    var source = DeserializeWorkflowSource(content);
                    if (!string.Equals(source.Definition.WorkflowId, file.Id, StringComparison.Ordinal))
                        throw new InvalidDataException($"Project asset '{file.Path}' does not match its workflow ID.");
                }
                catch (NewerReaderFeatureException exception) when (skipUnsupported)
                { skipped.Add(StudioSkippedEntry.From(file, exception)); }
            }
            else if (file.Kind != "documentation")
            {
                try { ValidateLibraryAsset(file, content); }
                catch (NewerReaderFeatureException exception) when (skipUnsupported)
                { skipped.Add(StudioSkippedEntry.From(file, exception)); }
            }
            else
            {
                try { _ = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(content); }
                catch (System.Text.DecoderFallbackException exception)
                { throw new InvalidDataException($"Project documentation '{file.Path}' must be UTF-8 text.", exception); }
            }
        }
        var skippedPaths = skipped.Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);
        var interfaceRevisions = manifest.Files.Where(file => file.Kind == "workflow-interface" && !skippedPaths.Contains(file.Path))
            .Select(file => WorkflowInterfaceJson.DeserializeRevision(System.Text.Encoding.UTF8.GetString(files[file.Path])))
            .ToDictionary(revision => (revision.Definition.InterfaceId, revision.RevisionId));
        foreach (var file in manifest.Files.Where(file => file.Kind == "workflow-interface-implementation" && !skippedPaths.Contains(file.Path)))
        {
            var implementation = WorkflowInterfaceJson.DeserializeImplementationRevision(System.Text.Encoding.UTF8.GetString(files[file.Path]));
            var contract = implementation.Definition.Interface;
            if (!interfaceRevisions.TryGetValue((contract.Definition.InterfaceId, contract.RevisionId), out var indexed) ||
                indexed.ContentHash != contract.ContentHash)
                throw new InvalidDataException($"Project workflow interface implementation '{file.Path}' references an interface revision that is not indexed.");
        }
        RejectReferencesToSkippedEntries(manifest, files, skipped, skippedPaths);
        return [.. skipped];
    }

    /// <summary>
    /// Referential-integrity rule for skipped entries: if any accepted JSON entry (workflow, function, interface,
    /// implementation, skill, agent profile) contains a string value equal to a skipped entry's manifest ID, the
    /// whole read fails. Entries that share the skipped entry's ID (other versions of it) are not referrers.
    /// The match is deliberately conservative: it may reject a harmless coincidence, never accept a dangling reference.
    /// </summary>
    private static void RejectReferencesToSkippedEntries(StudioProjectManifest manifest,
        IReadOnlyDictionary<string, byte[]> files, List<StudioSkippedEntry> skipped, HashSet<string> skippedPaths)
    {
        if (skipped.Count == 0) return;
        foreach (var entry in skipped)
            foreach (var file in manifest.Files)
            {
                if (file.Kind == "documentation" || skippedPaths.Contains(file.Path) || file.Id == entry.Id) continue;
                using var document = JsonDocument.Parse(files[file.Path], new JsonDocumentOptions { MaxDepth = 64 });
                if (ContainsString(document.RootElement, entry.Id))
                    throw new InvalidDataException(
                        $"Project asset '{file.Path}' references '{entry.Id}' ({entry.Path}), which {entry.Message}. " +
                        "The import was refused instead of leaving a dangling reference.");
            }
    }

    private static bool ContainsString(JsonElement element, string value) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() == value,
        JsonValueKind.Array => element.EnumerateArray().Any(item => ContainsString(item, value)),
        JsonValueKind.Object => element.EnumerateObject().Any(property => ContainsString(property.Value, value)),
        _ => false
    };

    private static void ValidateLibraryAsset(StudioProjectFile file, byte[] content)
    {
        switch (file.Kind)
        {
            case "skill":
            {
                var item = DeserializeSkillAsset(content);
                if (item?.Skill is not { } skill || skill != WorkflowSkill.Create(skill.Id, skill.Version, skill.Name, skill.Instructions) ||
                    skill.Id != file.Id || skill.Version != file.Version || !ValidFolder(item.Folder))
                    throw new InvalidDataException($"Project skill '{file.Path}' is invalid or does not match its manifest entry.");
                break;
            }
            case "agent-profile":
            {
                var item = DeserializeAgentProfileAsset(content);
                if (item?.Profile is not { } profile || profile.Id != file.Id || profile.Version != file.Version ||
                    !ValidFolder(item.Folder) || profile.ContentHash != AgentProfile.Create(profile.Id, profile.Version,
                        profile.Name, profile.Description, profile.ProviderId, profile.ProviderVersion, profile.Instructions,
                        profile.Tools, profile.Skills, profile.ReasoningEffort, profile.MaxOutputTokens, profile.Channels).ContentHash ||
                    !IsValidAgentProfile(profile, item.Folder))
                    throw new InvalidDataException($"Project agent profile '{file.Path}' is invalid or does not match its manifest entry.");
                break;
            }
            case "graph-function":
            {
                var asset = DeserializeGraphFunctionSourceAsset(content);
                var item = asset.Item;
                if (item?.Function is not { } function ||
                    !int.TryParse(file.Version, System.Globalization.CultureInfo.InvariantCulture, out var version) ||
                    function.Definition.FunctionId != file.Id || function.Definition.Version != version ||
                    !ValidFolder(item.Folder) || !GraphFunctionJson.Validate(function.Definition, allowNumber: true, allowNumberAdd: true,
                        allowPrimitiveArrays: true, allowJsonArrays: true, allowJsonPorts: true).IsEmpty ||
                    function.ContentHash != GraphFunctionJson.ComputeHash(function.Definition))
                    throw new InvalidDataException($"Project graph function '{file.Path}' is invalid or does not match its manifest entry.");
                break;
            }
            case "workflow-interface":
            {
                var revision = WorkflowInterfaceJson.DeserializeRevision(System.Text.Encoding.UTF8.GetString(content));
                if (revision.Definition.InterfaceId != file.Id ||
                    revision.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) != file.Version)
                    throw new InvalidDataException($"Project workflow interface '{file.Path}' does not match its manifest entry.");
                break;
            }
            case "workflow-interface-implementation":
            {
                var revision = WorkflowInterfaceJson.DeserializeImplementationRevision(System.Text.Encoding.UTF8.GetString(content));
                if (revision.Definition.ImplementationId != file.Id ||
                    revision.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) != file.Version)
                    throw new InvalidDataException($"Project workflow interface implementation '{file.Path}' does not match its manifest entry.");
                break;
            }
        }
    }

    private static bool IsValidAgentProfile(AgentProfile profile, string folder)
    {
        try
        {
            StudioAgentProfileLibrary.Validate(profile, folder);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    private static bool ValidFolder(string? folder) => folder is not null && folder.Length <= 256 &&
        folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Length <= 8 &&
        folder.Split('/').All(part => part is not "." and not ".." && part.Length <= 64 && !part.Contains('\\'));

    private static byte[] Zip(byte[] manifest, SortedDictionary<string, byte[]> files)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, ManifestFileName, manifest);
            foreach (var file in files) AddEntry(archive, file.Key, file.Value);
        }
        if (stream.Length > MaximumArchiveBytes) throw new InvalidDataException("Project archive exceeds the supported size.");
        return stream.ToArray();
    }

    private static void AddEntry(ZipArchive archive, string path, byte[] content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        entry.LastWriteTime = DateTimeOffset.UnixEpoch.AddYears(10); // ZIP's earliest supported timestamp: 1980-01-01.
        using var destination = entry.Open();
        destination.Write(content);
    }

    private static void Add(IDictionary<string, byte[]> files, ICollection<StudioProjectFile> entries,
        string kind, string id, string version, string path, string json)
    {
        var content = System.Text.Encoding.UTF8.GetBytes(json);
        if (content.Length > MaximumFileBytes) throw new InvalidDataException($"Project asset '{path}' exceeds the supported size.");
        if (!files.TryAdd(path, content)) throw new InvalidDataException("Project assets produced a duplicate source path.");
        entries.Add(new(kind, id, version, path, Hash(content)));
    }

    private static string AssetPath(string directory, string id, string version)
    {
        var safeId = Segment(id);
        var safeVersion = Segment(version);
        var extension = directory switch { "skills" => ".skill", "agents" => ".agent", "functions" => ".function", _ => ".json" };
        var file = directory == "workflows" ? $"{safeId}-{Hash(System.Text.Encoding.UTF8.GetBytes(id))[..8]}{extension}" :
            $"{safeId}/{safeVersion}-{Hash(System.Text.Encoding.UTF8.GetBytes(version))[..8]}{extension}";
        return $"{directory}/{file}";
    }

    public static string AssetPathInDirectory(string directory, string fileName, string extension, string contentHash)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_' and not '.'))
            throw new ArgumentException("Project asset file names may contain letters, numbers, dots, hyphens, and underscores.", nameof(fileName));
        if (extension is not (".workflow" or ".skill" or ".agent" or ".function" or ".interface" or ".implementation" or ".md"))
            throw new ArgumentException("A supported project asset extension is required.", nameof(extension));
        if (contentHash.Length != 64 || !contentHash.All(Uri.IsHexDigit))
            throw new ArgumentException("A SHA-256 content hash is required.", nameof(contentHash));
        if (!string.IsNullOrEmpty(directory)) ValidatePath(directory);
        var path = $"{fileName}-{contentHash[..12].ToLowerInvariant()}{extension}";
        return string.IsNullOrEmpty(directory) ? path : $"{directory}/{path}";
    }

    public static ImmutableArray<string> DirectoriesForPaths(IEnumerable<string> paths, IEnumerable<string>? existing = null)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existing is ImmutableArray<string> immutableExisting)
        {
            if (!immutableExisting.IsDefault)
                foreach (var path in immutableExisting.Where(path => !string.IsNullOrWhiteSpace(path))) directories.Add(path);
        }
        else if (existing is not null)
            foreach (var path in existing.Where(path => !string.IsNullOrWhiteSpace(path))) directories.Add(path);
        foreach (var path in paths)
        {
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var length = 1; length < parts.Length; length++)
                directories.Add(string.Join('/', parts[..length]));
        }
        return directories.OrderBy(path => path.Count(character => character == '/'))
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.Ordinal)
            .ToImmutableArray();
    }

    public static string SafeAssetFileStem(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var safe = new string(value.Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_').ToArray());
        return safe.Length is > 0 and <= 64 && safe is not "." and not ".." ? safe : "asset";
    }

    public static void ValidateProjectPath(string path) => ValidatePath(path);

    private static string Segment(string value)
    {
        var safe = new string(value.Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_').ToArray());
        return safe.Length is > 0 and <= 64 && safe is not "." and not ".." ? safe : "asset";
    }

    private static void ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 240 || path.StartsWith('/') || path.Contains('\\') ||
            path.Split('/').Any(segment => segment is "" or "." or ".." || segment.Contains(':') || segment.Any(char.IsControl)))
            throw new InvalidDataException("Project asset path must be a safe relative path within the project.");
    }

    private static byte[] ReadBounded(Stream stream, int declaredLength)
    {
        using var output = new MemoryStream(declaredLength);
        var buffer = new byte[8192];
        while (true)
        {
            var read = stream.Read(buffer);
            if (read == 0) break;
            if (output.Length + read > declaredLength || output.Length + read > MaximumFileBytes)
                throw new InvalidDataException("A project file exceeds its declared size.");
            output.Write(buffer, 0, read);
        }
        if (output.Length != declaredLength) throw new InvalidDataException("A project file was truncated.");
        return output.ToArray();
    }

    private static bool ValidProjectId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 80 &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private static bool ValidAssetId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 256 && !id.Any(char.IsControl);

    private static string Hash(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Project manifest contains a duplicate JSON property.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray()) RejectDuplicateProperties(child);
        }
    }
}
