using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>
/// A named, reusable field list kept by an authoring tool (Decision 0082, "Records first slice"). It is a template, not a type: inserting it
/// copies the fields into a boundary and keeps no link, so a template never appears in a definition, a hash or a run.
/// </summary>
public sealed record ShapeTemplate(string Id, string Name, JsonObjectShape Shape);

/// <summary>The tool-owned library of shape templates. Implementations store files outside any workflow definition.</summary>
public interface IShapeTemplateCatalog
{
    IReadOnlyList<ShapeTemplate> List();

    /// <summary>Saves <paramref name="shape"/> under <paramref name="name"/>, replacing a template of the same name (case-insensitive). Throws <see cref="ArgumentException"/> on a refused name or shape.</summary>
    ShapeTemplate Save(string name, JsonObjectShape shape);

    /// <summary>Removes a template; workflows that already hold a copy are untouched. False when no template has the id.</summary>
    bool Delete(string id);
}

/// <summary>Pure rules for saving and inserting shape templates. No I/O.</summary>
public static class ShapeTemplates
{
    public const int MaximumTemplates = 64;
    public const int MaximumNameCharacters = 80;

    /// <summary>Returns the trimmed template name, or throws <see cref="ArgumentException"/> with the reason.</summary>
    public static string RequireName(string? name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > MaximumNameCharacters || trimmed.Any(char.IsControl))
            throw new ArgumentException($"Give the template a name of 1 to {MaximumNameCharacters} characters.", nameof(name));
        return trimmed;
    }

    /// <summary>Refuses a shape that could not be inserted anywhere: not well formed or over a depth, field or leaf limit.</summary>
    public static JsonObjectShape RequireValidShape(JsonObjectShape? shape)
    {
        if (shape is null) throw new ArgumentException("There is no shape to use. Declare at least one field first.", nameof(shape));
        if (JsonObjectShapes.Validate(shape) is { } problem) throw new ArgumentException(problem, nameof(shape));
        return shape;
    }

    /// <summary>
    /// A deep copy of <paramref name="template"/> with every field ID regenerated at every level, so no ID is shared with the template, with a
    /// previous insert, or with <paramref name="replaced"/> (the shape the copy replaces). The result is validated and never truncated: an
    /// over-limit template throws, it is not cut down.
    /// </summary>
    public static JsonObjectShape CopyForInsert(JsonObjectShape? template, JsonObjectShape? replaced = null)
    {
        RequireValidShape(template);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        CollectIds(replaced, taken);
        var copy = Regenerate(template!, taken);
        if (JsonObjectShapes.Validate(copy) is { } problem) throw new ArgumentException(problem, nameof(template));
        return copy;
    }

    private static JsonObjectShape Regenerate(JsonObjectShape shape, HashSet<string> taken)
    {
        var level = new HashSet<string>(taken, StringComparer.Ordinal);
        var fields = ImmutableArray.CreateBuilder<JsonObjectFieldShape>(shape.Fields.Length);
        foreach (var field in shape.Fields)
        {
            var id = JsonObjectShapeFieldEditing.NewFieldId(level);
            level.Add(id);
            fields.Add(field with
            {
                Id = id,
                Shape = field.Shape is null ? null : Regenerate(field.Shape, taken),
                ElementShape = field.ElementShape is null ? null : Regenerate(field.ElementShape, taken)
            });
        }
        return new JsonObjectShape(fields.MoveToImmutable());
    }

    private static void CollectIds(JsonObjectShape? shape, HashSet<string> ids)
    {
        if (shape is not { Fields.IsDefault: false }) return;
        foreach (var field in shape.Fields)
        {
            ids.Add(field.Id);
            CollectIds(field.Shape, ids);
            CollectIds(field.ElementShape, ids);
        }
    }
}
