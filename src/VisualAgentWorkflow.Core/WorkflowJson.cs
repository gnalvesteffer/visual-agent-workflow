using System.Security.Cryptography;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisualAgentWorkflow.Core;

public static class WorkflowJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 32
    };

    public static string Serialize(WorkflowDefinition definition)
    {
        WorkflowValidator.ThrowIfInvalid(definition);
        return SerializeNormalized(definition);
    }

    /// <summary>Canonical representation for editor working state; never use this to publish or execute.</summary>
    public static string SerializeDraft(WorkflowDefinition definition)
    {
        ValidateDraft(definition);
        return SerializeNormalized(definition);
    }

    /// <summary>Reads editable working state while accepting incomplete graph topology. Never use for publish or execution.</summary>
    public static WorkflowDefinition DeserializeDraft(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (Encoding.UTF8.GetByteCount(json) > 1_048_576)
            throw new ArgumentException("Definition exceeds the 1 MiB import limit.", nameof(json));
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        JsonDocumentSafety.RejectDuplicateProperties(document.RootElement);
        var definition = ReaderFeatureRegistry.Deserialize<WorkflowDefinition>(json, Options)
            ?? throw new JsonException("A definition is required.");
        ValidateDraft(definition);
        return definition;
    }

    private static void ValidateDraft(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var issues = WorkflowValidator.Validate(definition);
        // Schema 1.33 collaboration regions are configured in stages: authors add the node first,
        // then define its branch pins, region channels, timeout, grants, and finally wire the routes.
        // Keep every intermediate state editable and persistable as a draft. Strict serialization,
        // publication, and execution still use WorkflowValidator.ThrowIfInvalid.
        // Schema 1.34 branch-local routes are also authored incrementally; preserve incomplete branch
        // outcomes for draft recovery while strict serialization, publication, and execution stay strict.
        var blockingIssue = issues.FirstOrDefault(issue => !IsDraftableIssue(definition, issue));
        if (blockingIssue is not null)
            throw new ArgumentException($"Draft structure is invalid at {blockingIssue.Path}: {blockingIssue.Message}", nameof(definition));
    }

    internal static bool HasOnlyDraftableIssues(WorkflowDefinition definition)
    {
        var issues = WorkflowValidator.Validate(definition);
        return !issues.IsEmpty && issues.All(issue => IsDraftableIssue(definition, issue));
    }

    internal static bool IsDraftableIssue(WorkflowDefinition definition, ValidationIssue issue) =>
        definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
        (issue.Code is "array.literal" or "array.element-type" or "array.contains.type" ||
         issue.Code == "variable.definition" ||
         // A latent Wait is an editable, unpublishable draft state until the latent runtime exists (Decision 0081, 2026-12-05). Placement
         // and invalid-mode codes stay blocking. Strict serialization, publication, packaging and execution refuse it.
         issue.Code == WorkflowLatentWaitCodes.Unavailable ||
         issue.Code == "node.descriptor" && issue.Path.StartsWith("nodes.", StringComparison.Ordinal) &&
         definition.Nodes.TryGetValue(issue.Path["nodes.".Length..].Split('.')[0], out var arrayNode) &&
         arrayNode?.Type is NodeTypes.ForEach or NodeTypes.ArrayLiteral or NodeTypes.ArrayLength or NodeTypes.ArrayGet or NodeTypes.ArrayAppend or NodeTypes.ArrayInsert or NodeTypes.ArrayReplace or NodeTypes.ArrayRemove or NodeTypes.ArrayConcatenate or NodeTypes.ArrayContains) ||
        definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
        issue.Code.StartsWith("unified.json-array.", StringComparison.Ordinal) && issue.Code != "unified.json-array.schema" ||
        definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
        (issue.Code.StartsWith("sequence.", StringComparison.Ordinal) ||
         issue.Code.StartsWith("loop.", StringComparison.Ordinal) ||
         // Like loop.sequence.unsupported, an inline Sequence in a For Each is an editable, unpublishable draft state: it is the
         // source shape of the Studio extract-to-child action (Decision 0070). Strict serialization, publication and execution refuse it.
         issue.Code == "foreach.sequence.unsupported" ||
         issue.Code is "variable.reference" or "parameter.reference" or "sequence.configuration" or
             "workflowCall.configuration" or "workflowInterfaceCall.configuration" or "graphFunction.configuration" or "data.cycle" or
             "approval.target" or "approval.configuration" or "condition.configuration" or
             "json.selection" or "json.projection" or "object.get.configuration" or "object.get.source" or "object.shape.incompatible" or
             "object.make.configuration" or "object.make.shape.nested" or "object.make.shape.elements" or "object.make.pin.missing" or "object.make.pin.shape" or "graphFunction.shape.source-required" or "text.template" or "variables.missing") ||
            definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && issue.Code == "connection.port" && IsBoundaryTypeMismatchDraftable(definition, issue) ||
            IsDraftableIssue(issue) || (definition.SchemaVersion is WorkflowSchemaVersions.SequenceTransformChainGraph or WorkflowSchemaVersions.SequenceWorkflowCallGraph or WorkflowSchemaVersions.SequenceWorkflowCallTransformGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonChainGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph) &&
        definition.Nodes.Values.Any(node => node.Type == NodeTypes.WorkflowCall) &&
        (issue.Code == "execution.node.unsupported" || issue.Code.StartsWith("workflowCall.", StringComparison.Ordinal) ||
            issue.Code.StartsWith("sequence.call.", StringComparison.Ordinal));

    private static bool IsDraftableIssue(ValidationIssue issue) =>
        issue.Code is "workflow.degree" or "graph.degree" or "graph.unreachable" or "graph.cycle" or "data.unreachable" or
            "data.degree" or "data.unused" or "execution.port" or "execution.target" or "execution.degree" or
            "execution.pure" or "execution.path" or "parallel.rendezvous.configuration" or "parallel.block.count" ||
        issue.Code.StartsWith("parallel.branch.", StringComparison.Ordinal) ||
        issue.Code.StartsWith("parallel.join.", StringComparison.Ordinal) ||
        issue.Code.StartsWith("parallel.fork.", StringComparison.Ordinal) ||
        issue.Code.StartsWith("parallel.anchor.", StringComparison.Ordinal) ||
        issue.Code.StartsWith("parallel.collaboration.", StringComparison.Ordinal);

    private static bool IsBoundaryTypeMismatchDraftable(WorkflowDefinition definition, ValidationIssue issue)
    {
        const string prefix = "connections.";
        if (!issue.Path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var connectionId = issue.Path[prefix.Length..];
        if (!definition.Connections.TryGetValue(connectionId, out var edge)) return false;
        return definition.Nodes.TryGetValue(edge.Source.NodeId, out var source) &&
                source?.Type is NodeTypes.Input or NodeTypes.Output ||
            definition.Nodes.TryGetValue(edge.Target.NodeId, out var target) &&
                target?.Type is NodeTypes.Input or NodeTypes.Output;
    }

    private static string SerializeNormalized(WorkflowDefinition definition)
    {
        var normalized = definition with
        {
            Nodes = definition.Nodes.ToImmutableSortedDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            Connections = definition.Connections.ToImmutableSortedDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            ExecutionConnections = definition.ExecutionConnections?.ToImmutableSortedDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
        };
        // System.Text.Json writes environment-native indented line endings. Definitions and their hashes
        // must be byte-stable across Windows and Unix, so the portable form always uses LF.
        return JsonSerializer.Serialize(normalized, Options).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    public static WorkflowDefinition Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (Encoding.UTF8.GetByteCount(json) > 1_048_576)
            throw new ArgumentException("Definition exceeds the 1 MiB import limit.", nameof(json));
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        JsonDocumentSafety.RejectDuplicateProperties(document.RootElement);
        var definition = ReaderFeatureRegistry.Deserialize<WorkflowDefinition>(json, Options)
            ?? throw new JsonException("A definition is required.");
        WorkflowValidator.ThrowIfInvalid(definition);
        return definition;
    }

    // This is our v1 canonical representation, not a general JSON canonicalization standard.
    public static string ComputeHash(WorkflowDefinition definition) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Serialize(definition))));

    /// <summary>Hashes normalized graph evidence without admitting it for publication or execution.</summary>
    internal static string ComputeEvidenceHash(WorkflowDefinition definition) => Hash(SerializeNormalized(definition));

    /// <summary>Draft-state hash for editor change tracking; it is not a content identity or publishable hash.</summary>
    public static string ComputeDraftHash(WorkflowDefinition definition) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(SerializeDraft(definition))));

    public static string ComputeTextHash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>Checks content identity independently of current validation rules, including archived run evidence.</summary>
    public static bool MatchesHash(WorkflowDefinition definition, string? hash)
    {
        if (hash is null) return false;
        // A stored run is historical evidence. A later validator may reject an old definition even though
        // the bytes and captured hash are intact. Callers that accept executable revisions validate separately.
        var serialized = SerializeNormalized(definition);
        if (string.Equals(Hash(serialized), hash, StringComparison.Ordinal)) return true;

        // Before the cross-platform serialization fix, Windows hashed the same JSON with CRLF indentation.
        return string.Equals(Hash(serialized.Replace("\n", "\r\n", StringComparison.Ordinal)), hash, StringComparison.Ordinal);
    }

    private static string Hash(string serialized) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)));

}
