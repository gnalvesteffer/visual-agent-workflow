using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Studio;

/// <summary>
/// The shape-template library of one project folder (Decision 0082, "Records first slice"): one JSON file beside the manifest.
/// </summary>
/// <remarks>
/// The file is deliberately NOT a manifest-indexed asset. An older Studio rejects a manifest entry of an unknown kind and then cannot open the
/// whole folder (the function-body-make hazard), whereas it only ever reads files the manifest lists, so it never sees this one. The cost is that
/// archive exports and restore points, which carry indexed assets only, leave templates out; Git users get the file as it is. A template
/// is a copy source only: nothing in a workflow definition refers to it.
/// </remarks>
public sealed class StudioFolderShapeTemplateCatalog(string projectDirectory) : IShapeTemplateCatalog
{
    public const string FileName = "vaw.shape-templates.json";
    private const string FormatVersion = "1.0";
    private const int MaximumFileBytes = 512 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private readonly string root = Path.GetFullPath(projectDirectory);
    private string TemplatePath => Path.Combine(root, FileName);

    public IReadOnlyList<ShapeTemplate> List()
    {
        lock (StudioFolderSourceWriter.LockFor(root)) return Load();
    }

    public ShapeTemplate Save(string name, JsonObjectShape shape)
    {
        name = ShapeTemplates.RequireName(name);
        ShapeTemplates.RequireValidShape(shape);
        lock (StudioFolderSourceWriter.LockFor(root))
        {
            var templates = Load().ToList();
            var index = templates.FindIndex(template => string.Equals(template.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0 && templates.Count >= ShapeTemplates.MaximumTemplates)
                throw new ArgumentException($"A project holds at most {ShapeTemplates.MaximumTemplates} shape templates. Delete one first.", nameof(name));
            var saved = new ShapeTemplate(index < 0 ? "shape-" + Guid.NewGuid().ToString("N")[..12] : templates[index].Id, name, shape);
            if (index < 0) templates.Add(saved); else templates[index] = saved;
            Write(templates);
            return saved;
        }
    }

    public bool Delete(string id)
    {
        lock (StudioFolderSourceWriter.LockFor(root))
        {
            var templates = Load().ToList();
            if (templates.RemoveAll(template => template.Id == id) == 0) return false;
            if (templates.Count == 0) File.Delete(TemplatePath); else Write(templates);
            return true;
        }
    }

    private List<ShapeTemplate> Load()
    {
        if (!File.Exists(TemplatePath)) return [];
        StudioProjectSourceDirectory.RejectPathLinks(root, TemplatePath);
        var bytes = StudioProjectSourceDirectory.ReadBounded(TemplatePath, MaximumFileBytes, "The shape template file exceeds the supported size.");
        TemplateFile? file;
        try { file = JsonSerializer.Deserialize<TemplateFile>(bytes, JsonOptions); }
        catch (JsonException exception) { throw new InvalidDataException($"The shape template file {FileName} is not valid: {exception.Message}"); }
        if (file is null || file.FormatVersion != FormatVersion || file.Templates.IsDefault || file.Templates.Length > ShapeTemplates.MaximumTemplates)
            throw new InvalidDataException($"The shape template file {FileName} is incomplete or uses an unsupported format version.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var template in file.Templates)
        {
            if (template is null || string.IsNullOrWhiteSpace(template.Id) || template.Id.Length > 64 || !ids.Add(template.Id) ||
                template.Shape is null || !names.Add(ShapeTemplates.RequireName(template.Name)) ||
                JsonObjectShapes.Validate(template.Shape) is not null)
                throw new InvalidDataException($"The shape template file {FileName} contains an invalid or duplicate template.");
        }
        return [.. file.Templates.OrderBy(template => template.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private void Write(List<ShapeTemplate> templates)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new TemplateFile(FormatVersion, [.. templates.OrderBy(template => template.Name, StringComparer.OrdinalIgnoreCase)]), JsonOptions) + "\n");
        if (bytes.Length > MaximumFileBytes) throw new ArgumentException("The shape template file would exceed the supported size. Delete a template first.", nameof(templates));
        if (File.Exists(TemplatePath)) StudioProjectSourceDirectory.RejectPathLinks(root, TemplatePath);
        var temporary = TemplatePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) output.Write(bytes);
            File.Move(temporary, TemplatePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private sealed record TemplateFile(
        [property: JsonPropertyName("formatVersion")] string FormatVersion,
        [property: JsonPropertyName("templates")] ImmutableArray<ShapeTemplate> Templates);
}
