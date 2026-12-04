using System.Collections.Immutable;

namespace VisualAgentWorkflow.Core;

/// <summary>
/// One typed reader of a shaped Input (or function input port) as the edit guards see it. <see cref="Address"/> is the top-level field ID
/// followed by the descendant field IDs the reader reads; a reader that reads an array of objects through a For Each has the array field
/// first and then the element field path, with <see cref="Derived"/> set. <see cref="ReadsItems"/> marks a get that declares an item shape.
/// </summary>
internal readonly record struct ShapeReader(string NodeId, ImmutableArray<string> Address, bool Derived, bool ReadsItems)
{
    public static ShapeReader Direct(string nodeId, ObjectGetConfiguration get) =>
        new(nodeId, [get.FieldId, .. get.Path is { IsDefault: false } steps ? steps : []], false, get.ItemShape is not null);

    /// <summary>The reader and, for a derived one, how it reaches the field: <c>get2 (items.[].zip through For Each)</c>.</summary>
    public string Describe() => !Derived ? NodeId : $"{NodeId} ({Address[0]}.[].{string.Join('.', Address.Skip(1))} through For Each)";
}

/// <summary>
/// The one reader resolver the edit guards share. A direct reader is a get wired from the Input. A get that declares an item shape also
/// exposes the typed reads of its For Each (one hop, found by the same derivation the validator and the runtime use,
/// <see cref="JsonObjectShapes.ForEachItemSource"/>): <c>get(itemShape) -&gt; For Each array -&gt; get on item</c> reads
/// <c>&lt;arrayField&gt;.[].&lt;path&gt;</c>.
/// </summary>
internal static class ObjectGetReaders
{
    public static ImmutableArray<ShapeReader> ForInput(WorkflowDefinition definition, string inputId)
    {
        var readers = ImmutableArray.CreateBuilder<ShapeReader>();
        foreach (var edge in definition.Connections.Values.Where(edge => edge.Source.NodeId == inputId && edge.Target.PortId == "in"))
        {
            if (!definition.Nodes.TryGetValue(edge.Target.NodeId, out var node) || node.ObjectGet is not { } get) continue;
            var direct = ShapeReader.Direct(edge.Target.NodeId, get);
            readers.Add(direct);
            if (get.ItemShape is null) continue;
            foreach (var forEach in definition.Connections.Values.Where(wire => wire.Source.NodeId == edge.Target.NodeId && wire.Source.PortId == "out" && wire.Target.PortId == "array"))
            {
                // The wire into the For Each array comes from this get by construction; the shared derivation decides whether the arm applies.
                if (JsonObjectShapes.ForEachItemSource(definition, forEach.Target.NodeId) is null) continue;
                foreach (var item in definition.Connections.Values.Where(wire => wire.Source.NodeId == forEach.Target.NodeId && wire.Source.PortId == "item" && wire.Target.PortId == "in"))
                    if (definition.Nodes.TryGetValue(item.Target.NodeId, out var itemReader) && itemReader.ObjectGet is { } itemGet)
                        readers.Add(new(item.Target.NodeId, [get.FieldId, itemGet.FieldId, .. itemGet.Path is { IsDefault: false } steps ? steps : []], true, false));
            }
        }
        return readers.ToImmutable();
    }
}
