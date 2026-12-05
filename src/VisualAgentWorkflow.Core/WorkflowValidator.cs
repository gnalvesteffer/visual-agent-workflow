using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VisualAgentWorkflow.Core;

public sealed record ValidationIssue(string Code, string Path, string Message);

public static class WorkflowValidator
{
    /// <summary>
    /// Decision 0070 slice (b) unblocker 4 (internal only): the validator arm for a For Each body that holds one
    /// body-local Sequence barrier. <see cref="Validate"/> never calls it, so the shape stays rejected as
    /// <c>foreach.sequence.unsupported</c>; this checks only the barrier shape for internal and test entry points.
    /// </summary>
    internal static ImmutableArray<ValidationIssue> ValidateBodyLocalSequenceBarrierCandidate(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!StructuredActivationGraphPlan.TryCreateForBodyLocalSequenceBarrier(definition, out var plan, out var topologyIssues))
            return [.. topologyIssues.Select(issue => new ValidationIssue(issue.Code, issue.Path, issue.Message))];
        var barrier = plan!.SequenceBarriersByLoopNodeId.Values.Single();
        var issues = ImmutableArray.CreateBuilder<ValidationIssue>();
        if (definition.Nodes.Values.Count(node => node?.Type == NodeTypes.Sequence) != 1)
            issues.Add(new("foreach.sequence-barrier.sequence-count", "nodes",
                "A body-local Sequence barrier candidate holds exactly one Sequence."));
        if (definition.Nodes.Values.Count(node => node?.Type is NodeTypes.ForEach or NodeTypes.Loop) != 1)
            issues.Add(new("foreach.sequence-barrier.iterator-count", "nodes",
                "A body-local Sequence barrier candidate holds exactly one iterator."));
        // Interim conservative allowlist (needs review): straight data steps only. Concurrency (Fork/Join, rendezvous),
        // suspension (Wait, approval-gated MCP), termination, child runs and nested control stay out of the routes.
        foreach (var nodeId in barrier.RouteNodeIds)
            if (definition.Nodes.GetValueOrDefault(nodeId)?.Type is { } type && !IsBodyLocalSequenceBarrierRouteNode(type))
                issues.Add(new("foreach.sequence-barrier.route-node", $"nodes.{nodeId}",
                    $"A '{type}' node is not allowed on a body-local Sequence barrier route."));
        return issues.ToImmutable();
    }

    private static bool IsBodyLocalSequenceBarrierRouteNode(string type) =>
        type is NodeTypes.Agent or NodeTypes.SequenceReverse or NodeTypes.SequenceUppercase;

    /// <summary>
    /// Non-blocking notes about how a definition will run. They are never returned by <see cref="Validate"/>, never block saving,
    /// publishing or running, and reuse <see cref="ValidationIssue"/> only for its code/path/message shape. Notes are
    /// <c>sequence.outputs.sequential</c> on each Sequence named by <see cref="WorkflowWaitPlacement.SequencesWithWaitingOutputs"/>:
    /// its outputs currently run one at a time (Decision 0081, 2026-12-03; current behaviour, not a permanent contract), and
    /// <c>sequence.outputs.latent</c> on each Sequence named by <see cref="WorkflowWaitPlacement.SequencesWithLatentWaitingOutputs"/>:
    /// its outputs start together and a latent Wait yields (Decision 0081, 2026-12-05).
    /// </summary>
    public static ImmutableArray<ValidationIssue> Notes(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return [.. WorkflowWaitPlacement.SequencesWithWaitingOutputs(definition).Select(sequenceId => new ValidationIssue(
            "sequence.outputs.sequential", $"nodes.{sequenceId}",
            "Outputs currently run one at a time, because an output contains a Wait: each output starts only after the previous one finishes. This is current behaviour, not a permanent contract.")),
            .. WorkflowWaitPlacement.SequencesWithLatentWaitingOutputs(definition).Select(sequenceId => new ValidationIssue(
            "sequence.outputs.latent", $"nodes.{sequenceId}",
            "Outputs start together; a Wait yields. A latent Wait lets sibling outputs run during the wait, and it resumes only after sibling work halts. This is not Delay parity."))];
    }

    public static ImmutableArray<ValidationIssue> Validate(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var issues = ValidateDefinition(definition).ToBuilder();
        if (definition.Nodes is not null)
        {
            var ancestry = new HashSet<string>(StringComparer.Ordinal) { definition.WorkflowId };
            var expandedNodes = definition.Nodes.Count;
            ValidateNested(definition, 1, "", ancestry, ref expandedNodes, issues);
        }
        return issues.ToImmutable();
    }

    private static void ValidateNested(WorkflowDefinition definition, int depth, string path,
        HashSet<string> ancestry, ref int expandedNodes, ImmutableArray<ValidationIssue>.Builder issues)
    {
        foreach (var (nodeId, node) in definition.Nodes)
        {
            var child = node?.WorkflowCall?.Definition;
            var childWorkflowId = node?.WorkflowCall?.WorkflowId;
            var callPath = $"{path}nodes.{nodeId}.workflowCall";
            if (node?.WorkflowInterfaceCall is { } interfaceCall)
            {
                callPath = $"{path}nodes.{nodeId}.workflowInterfaceCall";
                try
                {
                    var resolved = WorkflowInterfaceResolver.ResolveOperation(interfaceCall.Implementation, interfaceCall.OperationId);
                    child = resolved.Workflow.Definition;
                    childWorkflowId = resolved.Workflow.WorkflowId;
                }
                catch (ArgumentException)
                {
                    continue;
                }
            }
            if (child?.Nodes is not { } childNodes || childWorkflowId is null) continue;
            if (depth >= WorkflowCallLimits.MaximumDepth)
            {
                issues.Add(new("workflowCall.depth", callPath, $"Nested workflow calls are limited to {WorkflowCallLimits.MaximumDepth - 1} levels."));
                continue;
            }
            if (ancestry.Contains(childWorkflowId))
            {
                issues.Add(new("workflowCall.cycle", callPath + ".workflowId", "A workflow cannot call itself through a nested prefab."));
                continue;
            }
            expandedNodes += childNodes.Count;
            if (expandedNodes > WorkflowCallLimits.MaximumExpandedNodes)
            {
                issues.Add(new("workflowCall.size", callPath, $"Expanded workflows are limited to {WorkflowCallLimits.MaximumExpandedNodes} total nodes."));
                return;
            }
            ancestry.Add(childWorkflowId);
            var childPath = callPath + ".definition.";
            issues.AddRange(ValidateDefinition(child).Select(issue => issue with { Path = childPath + issue.Path }));
            // Decision 0081 (2026-11-30): a child's own Wait is validated by ValidateDefinition(child) above, with the same
            // placement rules as a top-level Wait. Only the call nodes that reach a Wait are placement-checked in the caller.
            // Decision 0081 (2026-12-03): the one-at-a-time Sequence output lift is root-only; a child's Sequence output Wait stays rejected.
            if (child.ExecutionConnections is { } childEdges)
                foreach (var waitId in WorkflowWaitPlacement.WaitsOnLinearSequenceOutputs(child, childEdges).Order(StringComparer.Ordinal))
                    issues.Add(new("wait.placement", $"{childPath}nodes.{waitId}",
                        "A wait in a Sequence output is legal only in the root workflow, not inside a sub-workflow."));
            ValidateNested(child, depth + 1, childPath, ancestry, ref expandedNodes, issues);
            ancestry.Remove(childWorkflowId);
        }
    }

    private static ImmutableArray<ValidationIssue> ValidateDefinition(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var issues = ImmutableArray.CreateBuilder<ValidationIssue>();
        void Error(string code, string path, string message)
        {
            // Schemas 1.53 and 1.54 reuse the mature JSON data nodes introduced by earlier schemas.
            // Keep the historical version gates intact for older graphs while admitting those
            // nodes in the new bounded WorkflowCall composition contract.
            if (definition.SchemaVersion is WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonChainGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph &&
                path.StartsWith("nodes.", StringComparison.Ordinal) &&
                definition.Nodes?.TryGetValue(path["nodes.".Length..].Split('.')[0], out var gatedNode) == true &&
                gatedNode?.Type is NodeTypes.Input or NodeTypes.Output or NodeTypes.JsonSelectString or NodeTypes.JsonProject or NodeTypes.JsonToArray or NodeTypes.ArrayLength &&
                code is "node.schema" or "input.dataType" or "output.dataType" or "json.projection.schema")
                return;
            issues.Add(new(code, path, message));
        }

        if (!WorkflowSchemaCatalog.IsSupported(definition.SchemaVersion))
        Error("schema.unsupported", "schemaVersion", "Supported schema versions are 1.0 through 1.58 and 2.0.");
        if (string.IsNullOrWhiteSpace(definition.WorkflowId))
            Error("workflow.id", "workflowId", "A workflow ID is required.");
        if (definition.DisplayName is { } displayName &&
            (string.IsNullOrWhiteSpace(displayName) || displayName != displayName.Trim() ||
                displayName.Length > WorkflowMetadataEditing.MaximumDisplayNameLength || displayName.Any(char.IsControl)))
            Error("workflow.display-name", "displayName", $"A workflow name must contain 1 to {WorkflowMetadataEditing.MaximumDisplayNameLength} printable characters.");
        if (definition.Nodes is null || definition.Connections is null)
        {
            Error("graph.missing", "nodes", "Nodes and connections must be present.");
            return issues.ToImmutable();
        }
        if (definition.Nodes.Count is < 2 or > 256 || definition.Connections.Count > (WorkflowSchemaVersions.UsesExplicitGraph(definition) || definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.4" or "1.5" or "1.6" or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.16" or "1.17" or "1.18" or "1.19" or "1.20" or "1.21" or "1.22" ? 510 : 255))
            Error("graph.limit", "nodes", "A graph requires 2–256 nodes and at most 255 connections (510 for routed and explicit-graph schemas).");

        var parameters = definition.Parameters ?? ImmutableSortedDictionary<string, WorkflowParameterDefinition>.Empty;
        if (parameters.Count > 64)
            Error("parameters.limit", "parameters", "A workflow can define at most 64 parameters.");
        if (definition.Parameters is { Count: > 0 } && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.6" or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph))
            Error("parameters.schema", "parameters", "Workflow parameters require schema 1.6 or later.");
        var allowsArrayParameters = definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph;
        foreach (var (id, parameter) in parameters)
        {
            var isArrayParameter = parameter is not null && WorkflowDataTypes.TryGetArrayElementType(parameter.Type, out _);
            if (!ValidParameterId(id) || parameter is null || string.IsNullOrWhiteSpace(parameter.DisplayName) ||
                parameter.DisplayName.Length > 128 || parameter.DefaultValue is null || parameter.DefaultValue.Length > 16_384 ||
                parameter.Description?.Length > 512 ||
                parameter.Type is not (null or "string" or "integer" or "number" or "boolean" or "choice") && !isArrayParameter ||
                isArrayParameter && !allowsArrayParameters ||
                parameter.Type is not (null or "string") && !isArrayParameter && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph) ||
                parameter.Type == "choice" && (parameter.Choices is not { Length: > 0 and <= 32 } choices ||
                    choices.Any(choice => string.IsNullOrEmpty(choice) || choice.Length > 128) || choices.Distinct(StringComparer.Ordinal).Count() != choices.Length) ||
                parameter.Type != "choice" && parameter.Choices is not null)
                Error("parameter.definition", $"parameters.{id}", "Parameters require a safe ID, display name up to 128 characters, and a string default up to 16,384 characters.");
        }
        foreach (var (id, parameter) in parameters)
            if (parameter is not null && !WorkflowParameters.IsValidValue(parameter, parameter.DefaultValue,
                definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph,
                allowsArrayParameters, allowsArrayParameters))
                Error("parameter.default", $"parameters.{id}.defaultValue", "The default must match its declared type and allowed choices.");
        if (parameters.Sum(parameter => (long)parameter.Key.Length + (parameter.Value?.DisplayName.Length ?? 0) + (parameter.Value?.DefaultValue.Length ?? 0) + (parameter.Value?.Description?.Length ?? 0)) > 128_000)
            Error("parameters.size", "parameters", "Combined parameter IDs, display names, descriptions, and defaults must not exceed 128,000 characters.");
        var variables = definition.Variables ?? ImmutableSortedDictionary<string, WorkflowVariableDefinition>.Empty;
        if (variables.Count > 64)
            Error("variables.limit", "variables", "A workflow can define at most 64 variables.");
        if (definition.Variables is { Count: > 0 } && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.MutableVariablesGraph or WorkflowSchemaVersions.LoopVariablesGraph))
            Error("variables.schema", "variables", "Mutable variables require schema 1.44 or 1.45.");
        foreach (var (id, variable) in variables)
        {
            var type = variable?.Type ?? WorkflowDataTypes.String;
            var typedArray = WorkflowDataTypes.IsArrayType(type);
            var validDefault = false;
            try { validDefault = variable is not null && WorkflowDataTypeCatalog.IsSupported(type) && type != WorkflowDataTypes.Json &&
                    (!typedArray || definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph) &&
                    WorkflowVariableStore.Parse(type, variable.DefaultValue) is not null; }
            catch (ArgumentException) { }
            if (!ValidParameterId(id) || variable is null || string.IsNullOrWhiteSpace(variable.DisplayName) ||
                variable.DisplayName.Length > 128 || variable.DefaultValue is null || variable.DefaultValue.Length > 16_384 ||
                variable.Description?.Length > 512 || type is not (WorkflowDataTypes.String or WorkflowDataTypes.Boolean or WorkflowDataTypes.Integer or WorkflowDataTypes.Number) && !typedArray ||
                !validDefault)
                Error("variable.definition", $"variables.{id}", "Variables require a safe ID, display name up to 128 characters, a supported scalar or unified-schema typed array type, and a bounded default matching that type.");
        }
        if (variables.Sum(variable => (long)variable.Key.Length + (variable.Value?.DisplayName.Length ?? 0) + (variable.Value?.DefaultValue.Length ?? 0) + (variable.Value?.Description?.Length ?? 0)) > 128_000)
            Error("variables.size", "variables", "Combined variable IDs, display names, descriptions, and defaults must not exceed 128,000 characters.");
        var skills = definition.Skills ?? ImmutableSortedDictionary<string, WorkflowSkill>.Empty;
        if (skills.Count > 32 || skills.Values.Sum(skill => (long)(skill?.Instructions?.Length ?? 0)) > 65_536)
            Error("skills.limit", "skills", "A workflow can include at most 32 skills and 65,536 instruction characters.");
        if (skills.Count > 0 && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph))
            Error("skills.schema", "skills", "Portable skills require schema 1.7.");
        foreach (var (key, skill) in skills)
            if (skill is null || key != skill.Id + "@" + skill.Version || !ValidParameterId(skill.Id) ||
                string.IsNullOrWhiteSpace(skill.Version) || skill.Version.Length > 64 ||
                string.IsNullOrWhiteSpace(skill.Name) || skill.Name.Length > 128 ||
                string.IsNullOrWhiteSpace(skill.Instructions) || skill.Instructions.Length > 8192 ||
                !string.Equals(skill.ContentHash, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(skill.Instructions))), StringComparison.Ordinal))
                Error("skill.definition", $"skills.{key}", "A skill needs a valid identity, bounded text and matching content hash.");

        var profiles = definition.AgentProfiles ?? ImmutableSortedDictionary<string, AgentProfile>.Empty;
        if (profiles.Count > 32 || profiles.Values.Sum(profile => (long)(profile?.Instructions?.Length ?? 0) +
            (profile?.Skills ?? []).Sum(skill => (long)(skill?.Instructions?.Length ?? 0))) > 65_536)
            Error("agentProfiles.limit", "agentProfiles", "A workflow can include at most 32 agent profiles and 65,536 instruction characters.");
        if (profiles.Count > 0 && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph))
            Error("agentProfiles.schema", "agentProfiles", "Embedded agent profiles require schema 1.11 or later.");
        foreach (var (key, profile) in profiles)
        {
            var expected = profile is null ? null : AgentProfile.Create(profile.Id, profile.Version, profile.Name, profile.Description,
                profile.ProviderId, profile.ProviderVersion, profile.Instructions, profile.Tools, profile.Skills,
                profile.ReasoningEffort, profile.MaxOutputTokens, profile.Channels);
            if (profile is null || key != profile.Id + "@" + profile.Version || !ValidParameterId(profile.Id) ||
                string.IsNullOrWhiteSpace(profile.Version) || profile.Version.Length > 64 ||
                string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 128 ||
                string.IsNullOrWhiteSpace(profile.Description) || profile.Description.Length > 512 ||
                string.IsNullOrWhiteSpace(profile.ProviderId) || profile.ProviderId.Length > 128 ||
                string.IsNullOrWhiteSpace(profile.Instructions) || profile.Instructions.Length > 8192 ||
                profile.Tools.IsDefault || profile.Tools.Any(tool => tool is null || !ValidBinding(tool)) ||
                profile.Tools.Select(tool => tool.BindingId).Distinct(StringComparer.Ordinal).Count() != profile.Tools.Length ||
                profile.Skills is { } profileSkills && (profileSkills.IsDefault || profileSkills.Length > 8 ||
                    profileSkills.Select(skill => skill is null ? "" : skill.Id + "@" + skill.Version).Distinct(StringComparer.Ordinal).Count() != profileSkills.Length ||
                    profileSkills.Any(skill => skill is null || skill.ContentHash != WorkflowSkill.Create(skill.Id, skill.Version, skill.Name, skill.Instructions).ContentHash)) ||
                profile.Channels is { } channels && (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) || channels.IsDefault || channels.Length > 8 ||
                    channels.Distinct(StringComparer.Ordinal).Count() != channels.Length || channels.Any(channel => !ValidChannelId(channel))) ||
                profile.ReasoningEffort is { } profileEffort && !Enum.IsDefined(profileEffort) ||
                profile.MaxOutputTokens is { } outputTokens && outputTokens is < AgentOutputTokenLimits.Minimum or > AgentOutputTokenLimits.Maximum ||
                profile.ContentHash != expected?.ContentHash)
                Error("agentProfile.definition", $"agentProfiles.{key}", "A profile needs a valid identity, bounded instructions, a model connection ID, pinned tool/skill requirements and a matching content hash.");
        }

        var collaborationRegions = definition.ParallelCollaborationRegions;
        if (collaborationRegions is not null && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph))
            Error("parallel.collaboration.unexpected", "parallelCollaborationRegions", "Parallel collaboration regions require schema 1.33 or 1.35.");
        if ((definition.SchemaVersion is WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph ||
             definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && definition.Nodes.Values.Any(node => node?.Type == NodeTypes.ParallelRendezvous)) && collaborationRegions is null)
            Error("parallel.collaboration.missing", "parallelCollaborationRegions", "Collaboration schemas require one explicitly configured collaboration region.");
        if (collaborationRegions is { Count: > 0 } &&
            definition.Nodes.Values.Any(node => node?.Type is NodeTypes.Loop or NodeTypes.LoopBody or NodeTypes.ForEach))
            Error("parallel.collaboration.loop", "nodes", "Collaborative parallel regions cannot be re-entered by bounded workflow loops; remove the loop or the collaborative region.");
        if (collaborationRegions is not null)
        {
            if (collaborationRegions.Count > 1)
                Error("parallel.collaboration.count", "parallelCollaborationRegions", "Collaboration schemas support exactly one collaboration region.");
            foreach (var (key, region) in collaborationRegions)
            {
                if (string.IsNullOrWhiteSpace(key) || region is null || key != region.RendezvousNodeId)
                    Error("parallel.collaboration.identity", $"parallelCollaborationRegions.{key}", "A region key must be the exact rendezvous node ID.");
                if (region is null) continue;
                if (definition.SchemaVersion == WorkflowSchemaVersions.PhasedCollaborativeParallelGraph && string.IsNullOrWhiteSpace(region.SecondRendezvousNodeId) ||
                    definition.SchemaVersion == WorkflowSchemaVersions.CollaborativeParallelGraph && region.SecondRendezvousNodeId is not null)
                    Error("parallel.collaboration.barriers", $"parallelCollaborationRegions.{key}.secondRendezvousNodeId", "Schema 1.35 requires a second rendezvous node; schema 1.33 does not allow one.");
                var channelIds = region.ChannelIds;
                var configuredChannelIds = channelIds.IsDefault ? ImmutableArray<string>.Empty : channelIds;
                if (channelIds.IsDefault || channelIds.Length is < 1 or > ParallelCollaborationLimits.MaximumChannels ||
                    channelIds.Distinct(StringComparer.Ordinal).Count() != channelIds.Length ||
                    channelIds.Any(channel => !ParallelCollaborationLimits.IsValidChannelId(channel)))
                    Error("parallel.collaboration.channels", $"parallelCollaborationRegions.{key}.channelIds", $"Declare 1–{ParallelCollaborationLimits.MaximumChannels} unique channel IDs using lowercase letters, digits, dots, dashes, and underscores.");
                if (region.TimeoutSeconds is <= 0)
                    Error("parallel.collaboration.timeout", $"parallelCollaborationRegions.{key}.timeoutSeconds", "A configured timeout must be a positive number of seconds; omit it to use the host default.");
                if (region.Branches.IsDefault || region.Branches.Length is < ParallelBranchLimits.MinimumBranches or > ParallelGraphLimits.MaximumExplicitBranches ||
                    region.Branches.Any(branch => branch is null || !ParallelBranchLimits.IsValidId(branch.BranchId)) ||
                    region.Branches.Select(branch => branch?.BranchId).Distinct(StringComparer.Ordinal).Count() != region.Branches.Length)
                    Error("parallel.collaboration.branches", $"parallelCollaborationRegions.{key}.branches", "A region requires 2–8 unique branches identified by stable fork branch IDs.");
                foreach (var branch in region.Branches.IsDefault ? [] : region.Branches)
                {
                    if (branch is null || branch.Agents.IsDefault)
                    {
                        Error("parallel.collaboration.grants", $"parallelCollaborationRegions.{key}.branches", "Each branch grant collection must be explicitly provided, even when empty.");
                        continue;
                    }
                    var grantedAgents = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var grant in branch.Agents)
                    {
                        var validGrant = grant is not null && !string.IsNullOrWhiteSpace(grant.AgentNodeId) && grantedAgents.Add(grant.AgentNodeId) &&
                            (definition.SchemaVersion == WorkflowSchemaVersions.PhasedCollaborativeParallelGraph ||
                             definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && region.SecondRendezvousNodeId is not null
                                ? (grant.Phase is ParallelCollaborationPhases.Phase1 or ParallelCollaborationPhases.Phase2) && (grant.Role is ParallelCollaborationRoles.Publish or ParallelCollaborationRoles.Read)
                                : (grant.Phase is ParallelCollaborationPhases.Publish or ParallelCollaborationPhases.Read) && grant.Role is null) &&
                            !grant.Channels.IsDefault && grant.Channels.Length >= 1 && grant.Channels.Distinct(StringComparer.Ordinal).Count() == grant.Channels.Length &&
                            grant.Channels.All(channel => channel is not null && configuredChannelIds.Contains(channel, StringComparer.Ordinal));
                        if (!validGrant)
                            Error("parallel.collaboration.grant", $"parallelCollaborationRegions.{key}.branches.{branch.BranchId}.agents", "Each grant must uniquely name an Agent node, one valid role/phase assignment, and one or more configured channels.");
                    }
                }
            }
        }

        var incoming = definition.Nodes.Keys.ToDictionary(id => id, _ => 0);
        var outgoing = definition.Nodes.Keys.ToDictionary(id => id, _ => new List<string>());
        var hasTerminationExit = definition.Nodes.Values.Any(n => n?.Type == NodeTypes.Terminate);
        foreach (var (id, node) in definition.Nodes)
        {
            if (string.IsNullOrWhiteSpace(id)) Error("node.id", "nodes", "Node IDs must be nonempty.");
            if (node is null || !WorkflowNodeContractCatalog.TryGet(node.Type, out var nodeContract) ||
                node.TypeVersion != nodeContract.TypeVersion)
                Error("node.unsupported", $"nodes.{id}", ReaderFeatureRegistry.Current.FeatureForNodeType(node?.Type) is { } newer
                    ? $"Unknown node type or implementation version; requires newer reader: {newer.Id}."
                    : "Unknown node type or implementation version.");
            if (node is null) continue;
            if (WorkflowNodeDescriptorRegistry.TryGetForNode(node, out var staticDescriptor))
            {
                foreach (var issue in WorkflowNodeDescriptorConformance.Validate(staticDescriptor))
                    Error("node.descriptor", $"nodes.{id}.descriptor.{issue.Code}", issue.Message);
            }
            else if (WorkflowNodeContractCatalog.TryGet(node.Type, out _))
            {
                foreach (var issue in WorkflowNodeDescriptorConformance.ValidateResolved(node))
                    Error("node.descriptor", $"nodes.{id}.descriptor.{issue.Code}", issue.Message);
            }
            if (node.McpArgumentsJson is { } mcpArguments &&
                (node.Type != NodeTypes.McpTool ||
                 mcpArguments.Length > 65_536 || !IsJsonObject(mcpArguments)))
                Error("mcp.arguments", $"nodes.{id}.mcpArgumentsJson", "MCP arguments must be a JSON object of at most 65,536 characters.");
            if (node.McpInputPorts is not null &&
                (!WorkflowSchemaVersions.UsesDirectMcpPins(definition.SchemaVersion) || node.Type != NodeTypes.McpTool ||
                 node.McpInputPorts.Value.Any(port => port is null || string.IsNullOrWhiteSpace(port.Id) || string.IsNullOrWhiteSpace(port.Name) ||
                     port.Id.Length > 256 || port.Name.Length > 256 || !WorkflowDataTypeCatalog.IsSupported(port.DataType) ||
                     WorkflowDataTypes.TryGetArrayElementType(port.DataType, out _) && definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph ||
                     !port.Id.StartsWith("arg.", StringComparison.Ordinal))))
                Error("mcp.input-ports", $"nodes.{id}.mcpInputPorts", "Direct MCP input pins must have unique bounded arg.* IDs and names and use a data type supported by the workflow schema.");
            if (node.McpInputPorts is { } inputPorts && inputPorts.Select(port => port.Id).Distinct(StringComparer.Ordinal).Count() != inputPorts.Length)
                Error("mcp.input-ports", $"nodes.{id}.mcpInputPorts", "MCP input pin IDs must be unique.");
            if (node.McpInputPorts is { } namedPorts && namedPorts.Select(port => port.Name).Distinct(StringComparer.Ordinal).Count() != namedPorts.Length)
                Error("mcp.input-ports", $"nodes.{id}.mcpInputPorts", "MCP input property names must be unique.");
            if (node.Type == NodeTypes.WorkflowCall)
            {
                var call = node.WorkflowCall;
                var hashMatches = false;
                if (call?.Definition is { } child)
                {
                    try { hashMatches = WorkflowJson.MatchesHash(child, call.ContentHash); }
                    catch (ArgumentException) { }
                }
        if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.19" or "1.22" or "1.21" or "1.20" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.SequenceWorkflowCallGraph or WorkflowSchemaVersions.SequenceWorkflowCallTransformGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonChainGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph) || call is null || string.IsNullOrWhiteSpace(call.WorkflowId) ||
                    call.WorkflowId.Length > 256 || call.WorkflowId != call.Definition?.WorkflowId || call.RevisionId == Guid.Empty ||
                    call.Version < 1 || !ValidHash(call.ContentHash) || !hashMatches || call.Definition is { } childDefinition && !HasSupportedWorkflowCallContract(childDefinition))
                    Error("workflowCall.configuration", $"nodes.{id}.workflowCall", "Workflow call nodes require schema 1.19 and an embedded, hash-matching workflow with string or JSON input and output contracts.");
                if (call?.ParameterMappings is { } mappings)
                {
                    var childParameters = call.Definition?.Parameters ?? ImmutableSortedDictionary<string, WorkflowParameterDefinition>.Empty;
                    if (mappings.IsDefault || mappings.Length > 64)
                        Error("workflowCall.parameters.limit", $"nodes.{id}.workflowCall.parameterMappings", "A workflow call can map at most 64 child parameters.");
                    else
                    {
                        if (mappings.Select(mapping => mapping?.ChildParameterId).Distinct(StringComparer.Ordinal).Count() != mappings.Length)
                            Error("workflowCall.parameters.duplicate", $"nodes.{id}.workflowCall.parameterMappings", "Each child parameter can be mapped only once.");
                        foreach (var mapping in mappings)
                        {
                            if (mapping is null || string.IsNullOrEmpty(mapping.ChildParameterId) || string.IsNullOrEmpty(mapping.ParentParameterId) ||
                                !childParameters.TryGetValue(mapping.ChildParameterId, out var childParameter) || childParameter is null ||
                                !parameters.TryGetValue(mapping.ParentParameterId, out var parentParameter) || parentParameter is null)
                            {
                                Error("workflowCall.parameters.reference", $"nodes.{id}.workflowCall.parameterMappings", "Mappings must reference a parameter declared by both the child and parent workflows.");
                                continue;
                            }

                            if (!WorkflowParameters.AreCompatible(parentParameter, childParameter))
                                Error("workflowCall.parameters.type", $"nodes.{id}.workflowCall.parameterMappings.{mapping.ChildParameterId}", "Mapped parameters must have compatible types; parent choice values must all be allowed by the child parameter.");
                        }
                    }
                }
            }
            else if (node.WorkflowCall is not null)
                Error("workflowCall.unexpected", $"nodes.{id}.workflowCall", "Only workflow call nodes may declare a nested workflow revision.");
            if (node.Type == NodeTypes.WorkflowInterfaceCall)
            {
                var config = node.WorkflowInterfaceCall;
                try
                {
                    if (definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph || config is null)
                        throw new ArgumentException("Interface calls require schema 2.0 and a pinned implementation operation.");
                    var operation = WorkflowInterfaceResolver.ResolveOperation(config.Implementation, config.OperationId);
                    if (operation.Signature.Inputs is not { IsDefaultOrEmpty: false } ||
                        operation.Signature.Outputs is not { IsDefaultOrEmpty: false })
                        throw new ArgumentException("Interface calls require schema 1.1 operations with at least one named input and output field.");
                }
                catch (ArgumentException exception)
                {
                    Error("workflowInterfaceCall.configuration", $"nodes.{id}.workflowInterfaceCall", exception.Message);
                }
            }
            else if (node.WorkflowInterfaceCall is not null)
                Error("workflowInterfaceCall.unexpected", $"nodes.{id}.workflowInterfaceCall", "Only workflow interface call nodes may declare an interface operation.");
            if (node.Type == NodeTypes.FunctionCall)
            {
                var function = node.GraphFunction;
                var hashMatches = false;
                if (function?.Definition is { } functionDefinition)
                {
                    try { hashMatches = GraphFunctionJson.ComputeHash(functionDefinition) == function.ContentHash; }
                    catch (ArgumentException) { }
                }
                if (!WorkflowSchemaVersions.UsesExplicitGraph(definition) || definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.PureGraphFunctions or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph) || function is null ||
                    !ValidHash(function.ContentHash) || !hashMatches)
                    Error("graphFunction.configuration", $"nodes.{id}.graphFunction", "Graph function calls require schema 1.27 and an immutable, hash-matching function snapshot.");
                foreach (var issue in GraphFunctionJson.Validate(function?.Definition,
                    definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph,
                    definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.NumberArithmeticGraph,
                    definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph,
                    allowJsonArrays: definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph,
                    allowJsonPorts: definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph))
                    Error(issue.Code, $"nodes.{id}.{issue.Path}", issue.Message);
                if (definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && function?.Definition?.Inputs is { } functionInputs)
                    foreach (var inputKey in functionInputs.Keys)
                        if (JsonObjectShapes.FunctionCallInputShape(node, inputKey) is { } requiredShape &&
                            definition.Connections.Values.FirstOrDefault(edge => edge?.Kind == "data" && edge.Target?.NodeId == id && edge.Target.PortId == inputKey) is { } functionSource)
                        {
                            // Deliberately stricter than workflow calls: a pure function has no run-time guard, so an unshaped source is rejected.
                            if (JsonObjectShapes.SourceShape(definition, functionSource.Source) is not { } providedShape)
                                Error("graphFunction.shape.source-required", $"nodes.{id}.graphFunction", $"Function input '{inputKey}' requires a shaped JSON object; connect a source that declares a compatible shape.");
                            else if (JsonObjectShapes.CheckCompatible(providedShape, requiredShape) is { } functionMismatch)
                                Error("object.shape.incompatible", $"nodes.{id}.graphFunction", $"The connected source shape is not compatible with function input '{inputKey}'. {functionMismatch}");
                        }
            }
            else if (node.GraphFunction is not null)
                Error("graphFunction.unexpected", $"nodes.{id}.graphFunction", "Only graph function call nodes may declare a function snapshot.");
            if (node.Type is NodeTypes.VariableGet or NodeTypes.VariableSet)
            {
                if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.MutableVariablesGraph or WorkflowSchemaVersions.LoopVariablesGraph) ||
                    node.VariableId is not { Length: > 0 } variableId || !variables.TryGetValue(variableId, out var variable) || variable is null)
                    Error("variable.reference", $"nodes.{id}.variableId", "Variable nodes require a variable declared by schema 1.44 or 1.45.");
                else
                {
                    var expectedType = variable.Type ?? WorkflowDataTypes.String;
                    var actualType = node.Type == NodeTypes.VariableGet ? node.OutputDataType : node.InputDataType;
                    if (!string.Equals(actualType ?? WorkflowDataTypes.String, expectedType, StringComparison.Ordinal))
                        Error("variable.type", $"nodes.{id}", $"The variable node pin type must match variable '{variableId}' ({expectedType}).");
                }
            }
            else if (node.VariableId is not null)
                Error("variable.unexpected", $"nodes.{id}.variableId", "Only variable Get and Set nodes may declare a variable ID.");
            if (node.Type is NodeTypes.FunctionInput or NodeTypes.FunctionOutput || node.FunctionPortId is not null)
                Error("graphFunction.boundary", $"nodes.{id}", "Function boundary nodes are only valid inside an embedded pure function definition.");
            if (node.Type is NodeTypes.Condition or NodeTypes.Merge && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.4" or "1.5" or "1.6" or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.16" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph))
                Error("node.schema", $"nodes.{id}", "Conditional and merge nodes require schema 1.4.");
            if (node.Type == NodeTypes.WorkflowValue)
            {
                if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.6" or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph)) Error("node.schema", $"nodes.{id}", "Workflow value nodes require schema 1.6 or later.");
                if (node.ParameterId is not { } parameterId || !parameters.ContainsKey(parameterId))
                    Error("parameter.reference", $"nodes.{id}.parameterId", "Select a parameter defined by this workflow.");
                if (definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph &&
                    (node.OutputDataType is not { } valueType || node.ParameterId is not { } valueParameter ||
                        !parameters.TryGetValue(valueParameter, out var valueDefinition) ||
                        valueType != WorkflowParameterGraphTypes.DataType(valueDefinition,
                            definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph,
                            definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph,
                            definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph)))
                    Error("parameter.type", $"nodes.{id}.outputDataType", "Typed workflow value pins must match the parameter's supported scalar or schema-2.0 array type.");
            }
            else if (node.ParameterId is not null)
                Error("parameter.unexpected", $"nodes.{id}.parameterId", "Only workflow value nodes may reference a parameter.");
            if (node.InputDataType is not null && node.Type != NodeTypes.VariableSet &&
                (node.Type != NodeTypes.Input ||
                 node.InputDataType != WorkflowDataTypes.Json &&
                    !(definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && WorkflowDataTypes.IsPrimitiveArrayType(node.InputDataType)) ||
                 node.InputDataType == WorkflowDataTypes.Json && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph)))
                Error("input.dataType", $"nodes.{id}.inputDataType", "Input nodes support text or JSON in historical schemas; schema 2.0 also supports bounded primitive array types supplied as JSON text.");
            if (node.OutputDataType is not null && node.Type is not (NodeTypes.WorkflowValue or NodeTypes.Output or NodeTypes.VariableGet) ||
                node.OutputDataType is not null && node.Type == NodeTypes.Output &&
                    (definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph
                        ? !WorkflowDataTypeCatalog.IsSupported(node.OutputDataType) ||
                          WorkflowDataTypes.TryGetArrayElementType(node.OutputDataType, out _) &&
                          !WorkflowDataTypes.IsPrimitiveArrayType(node.OutputDataType) && node.OutputDataType != WorkflowDataTypes.JsonArray
                        : definition.SchemaVersion is WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.StringIntegerConversionGraph or WorkflowSchemaVersions.MutableVariablesGraph or WorkflowSchemaVersions.LoopVariablesGraph
                        ? node.OutputDataType is not ("string" or "integer" or "boolean" or "json")
                        : node.OutputDataType != "json" || definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph)) ||
                node.OutputDataType is not null && node.Type == NodeTypes.WorkflowValue && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph))
                Error("output.dataType", $"nodes.{id}.outputDataType", "Output nodes support JSON from schema 1.13; schema 2.0 also supports bounded typed array values.");
            if (node.Type == NodeTypes.JsonSelectString)
            {
                if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph)) Error("node.schema", $"nodes.{id}", "JSON selection nodes require schema 1.9 or later.");
                if (node.JsonPropertySelection is not { } selection || !ValidJsonPointer(selection.Pointer))
                    Error("json.selection", $"nodes.{id}.jsonPropertySelection", "Provide a valid RFC 6901 JSON pointer with at most 16 segments and 1,024 characters.");
            }
            else if (node.JsonPropertySelection is not null)
                Error("json.selection.unexpected", $"nodes.{id}.jsonPropertySelection", "Only JSON selection nodes can declare a JSON property pointer.");
            if (node.Type == NodeTypes.JsonProject)
            {
                if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph)) Error("node.schema", $"nodes.{id}", "JSON projection nodes require schema 1.13 or later.");
                if (!ValidJsonProjection(node.JsonProjection)) Error("json.projection", $"nodes.{id}.jsonProjection", "Map 1–16 unique JSON property names to valid bounded JSON Pointers.");
                if (node.JsonProjection?.Fields.Any(field => field?.ValueType is not null) == true && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph))
                    Error("json.projection.schema", $"nodes.{id}.jsonProjection", "Typed JSON projection fields require schema 1.15.");
                if (node.JsonProjection?.Fields.Any(field => field?.ValueSchema is not null) == true && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.16" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph))
                    Error("json.projection.schema", $"nodes.{id}.jsonProjection", "Nested JSON mapping schemas require schema 1.16 or later.");
            }
            else if (node.JsonProjection is not null)
                Error("json.projection.unexpected", $"nodes.{id}.jsonProjection", "Only JSON projection nodes may declare JSON field mappings.");
            if (node.InputShape is not null)
            {
                if (node.Type != NodeTypes.Input || node.InputDataType != WorkflowDataTypes.Json || definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph)
                    Error("object.shape.unexpected", $"nodes.{id}.inputShape", "Only a schema 2.0 Input node of type json may declare a JSON object shape.");
                else if (JsonObjectShapes.ValidateIssue(node.InputShape) is { } shapeProblem)
                    Error(shapeProblem.Code, $"nodes.{id}.inputShape", shapeProblem.Message);
            }
            if (node.OutputShape is not null)
            {
                if (node.Type != NodeTypes.Output || node.OutputDataType != WorkflowDataTypes.Json || definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph)
                    Error("object.shape.unexpected", $"nodes.{id}.outputShape", "Only a schema 2.0 Output node of type json may declare a JSON object shape.");
                else if (JsonObjectShapes.ValidateIssue(node.OutputShape) is { } outputShapeProblem)
                    Error(outputShapeProblem.Code, $"nodes.{id}.outputShape", outputShapeProblem.Message);
                else if (IncomingShape(definition, id, "in") is { } outputSource &&
                         JsonObjectShapes.CheckCompatible(outputSource, node.OutputShape) is { } outputMismatch)
                    Error("object.shape.incompatible", $"nodes.{id}.outputShape", $"The connected source shape is not compatible with this Output's shape. {outputMismatch}");
            }
            if (node.Type == NodeTypes.WorkflowCall && definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph &&
                JsonObjectShapes.CallInputShape(node) is { } childInputShape && IncomingShape(definition, id, "in") is { } callSource &&
                JsonObjectShapes.CheckCompatible(callSource, childInputShape) is { } callMismatch)
                Error("object.shape.incompatible", $"nodes.{id}.workflowCall", $"The connected source shape is not compatible with the pinned child's input shape. {callMismatch}");
            if (node.Type == NodeTypes.ObjectGet)
            {
                if (definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph)
                    Error("node.schema", $"nodes.{id}", "Object get nodes require schema 2.0.");
                if (node.ObjectGet is not { } objectGet || !JsonObjectShapes.IsValidGetConfiguration(objectGet))
                    Error("object.get.configuration", $"nodes.{id}.objectGet", "Select a field ID, an optional path of at most one nested field ID, and one scalar type (string, integer, number or boolean) or an array of one; a get never returns json. An array of objects is array<json> and requires its item shape (and no path).");
                else
                {
                    var source = definition.Connections.Values.FirstOrDefault(edge => edge?.Target?.NodeId == id && edge.Target.PortId == "in");
                    if (source is not null &&
                        JsonObjectShapes.CheckGetSource(JsonObjectShapes.SourceShape(definition, source.Source), objectGet,
                            "Object get reads a shaped JSON object directly; connect it to an Input that declares a JSON object shape, or to a workflow call whose child Output declares one.") is { } problem)
                        Error("object.get.source", problem.Member.Length == 0 ? $"nodes.{id}" : $"nodes.{id}.objectGet.{problem.Member}", problem.Message);
                }
            }
            else if (node.ObjectGet is not null)
                Error("object.get.unexpected", $"nodes.{id}.objectGet", "Only object get nodes may declare a field selection.");
            if (node.Type == NodeTypes.ObjectMake)
            {
                if (definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph)
                    Error("node.schema", $"nodes.{id}", "Object make nodes require schema 2.0.");
                if (JsonObjectShapes.CheckMakeShape(node.ObjectMake) is { } makeProblem)
                    Error(makeProblem.Code, $"nodes.{id}.objectMake", makeProblem.Message);
                else
                    // A pin the field requires but no wire feeds is a draft state, never publishable. Extra, mistyped and doubled pins are refused
                    // by the connection checks (connection.port, data.degree) like any other node.
                {
                    foreach (var field in node.ObjectMake!.Fields.Where(field => field.Required))
                        if (!definition.Connections.Values.Any(edge => edge?.Kind == "data" && edge.Target?.NodeId == id && edge.Target.PortId == field.Id))
                            Error(JsonObjectShapes.MakeMissingPinCode, $"nodes.{id}.inputs.{field.Id}", $"The required field '{field.Id}' has no wire; connect a value to its pin or make the field optional.");
                    // A nested object or list pin takes a wire only from a source that guarantees a compatible shape: a make constructs a value,
                    // so (unlike an Output) an unshaped json source is refused rather than checked at run time.
                    foreach (var field in node.ObjectMake!.Fields.Where(field => JsonObjectShapes.IsObjectField(field) || JsonObjectShapes.IsObjectListField(field)))
                        if (definition.Connections.Values.FirstOrDefault(edge => edge?.Kind == "data" && edge.Target?.NodeId == id && edge.Target.PortId == field.Id) is { } pinWire &&
                            CheckMakePinSource(definition, field, pinWire.Source) is { } pinProblem)
                            Error(pinProblem.Code, $"nodes.{id}.inputs.{field.Id}", pinProblem.Message);
                }
            }
            else if (node.ObjectMake is not null)
                Error("object.make.unexpected", $"nodes.{id}.objectMake", "Only object make nodes may declare a make shape.");
            if (node.Type == NodeTypes.JsonMerge && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph))
                Error("node.schema", $"nodes.{id}", "JSON merge nodes require schema 1.55 or later.");
            if (node.Type is NodeTypes.ArrayAppend or NodeTypes.ArrayInsert or NodeTypes.ArrayReplace or NodeTypes.ArrayRemove or NodeTypes.ArrayConcatenate or NodeTypes.ArrayContains && definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph)
                Error("node.schema", $"nodes.{id}", "Typed array transformation nodes require unified schema 2.0.");
            if (node.Type is NodeTypes.JsonToArray or NodeTypes.ArrayLength && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph))
                Error("node.schema", $"nodes.{id}", "Typed JSON-array nodes require schema 1.56 or later.");
            if (node.Type == NodeTypes.ArrayGet && definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph)
                Error("node.schema", $"nodes.{id}", "Array get is available in unified schema 2.0.");
            if (node.Type is NodeTypes.ParallelFork or NodeTypes.ParallelBranch or NodeTypes.ParallelJoin && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.14" or "1.15" or "1.16" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph))
                Error("node.schema", $"nodes.{id}", "Parallel graph nodes require schema 1.14.");
            if (node.Type == NodeTypes.ParallelRendezvous && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph))
                Error("node.schema", $"nodes.{id}", "Parallel rendezvous nodes require schema 1.33.");
            if (node.Type == NodeTypes.ParallelFork && definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph)
            {
                var branches = node.ParallelFork?.Branches ?? [];
                if (node.ParallelFork is null || branches.IsDefault || branches.Length is < ParallelBranchLimits.MinimumBranches or > ParallelGraphLimits.MaximumExplicitBranches ||
                    branches.Select(branch => branch?.Id).Distinct(StringComparer.Ordinal).Count() != branches.Length ||
                    branches.Any(branch => branch is null || !ParallelBranchLimits.IsValidId(branch.Id) ||
                        string.IsNullOrWhiteSpace(branch.Label) || branch.Label.Length > ParallelBranchLimits.MaximumLabelLength ||
                        branch.AnchorNodeId is null || !definition.Nodes.TryGetValue(branch.AnchorNodeId, out var anchor) ||
                        anchor?.Type != NodeTypes.ParallelBranch))
                    Error("parallel.fork.configuration", $"nodes.{id}.parallelFork", $"A configurable parallel fork requires {ParallelBranchLimits.MinimumBranches}–{ParallelGraphLimits.MaximumExplicitBranches} uniquely identified branches with labels and existing branch anchors.");
            }
            else if (node.ParallelFork is not null)
                Error("parallel.fork.unexpected", $"nodes.{id}.parallelFork", "Only schema 1.32 parallel fork nodes may declare branch descriptors.");
            if (node.Type == NodeTypes.ParallelBranch && definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph)
            {
                if (node.ParallelBranch is not { } branch || !ParallelBranchLimits.IsValidId(branch.BranchId) ||
                    string.IsNullOrWhiteSpace(branch.ForkNodeId) || !definition.Nodes.TryGetValue(branch.ForkNodeId, out var fork) ||
                    fork?.Type != NodeTypes.ParallelFork || fork.ParallelFork?.Branches.All(item => item?.Id != branch.BranchId || item.AnchorNodeId != id) != false)
                    Error("parallel.branch.configuration", $"nodes.{id}.parallelBranch", "A configurable parallel branch must match one branch descriptor on its referenced fork.");
            }
            else if (node.ParallelBranch is not null)
                Error("parallel.branch.unexpected", $"nodes.{id}.parallelBranch", "Only schema 1.32 parallel branch anchors may declare branch identity.");
            if (node.Type == NodeTypes.ParallelJoin && definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph)
            {
                var branchIds = node.ParallelJoin?.BranchIds ?? [];
                if (node.ParallelJoin is not { } join || string.IsNullOrWhiteSpace(join.ForkNodeId) ||
                    !definition.Nodes.TryGetValue(join.ForkNodeId, out var fork) || fork?.Type != NodeTypes.ParallelFork ||
                    branchIds.IsDefault || branchIds.Length is < ParallelBranchLimits.MinimumBranches or > ParallelGraphLimits.MaximumExplicitBranches ||
                    branchIds.Distinct(StringComparer.Ordinal).Count() != branchIds.Length ||
                    branchIds.Any(branchId => !ParallelBranchLimits.IsValidId(branchId)) ||
                    fork.ParallelFork?.Branches.Select(branch => branch.Id).Order(StringComparer.Ordinal)
                        .SequenceEqual(branchIds.Order(StringComparer.Ordinal)) != true)
                    Error("parallel.join.configuration", $"nodes.{id}.parallelJoin", "A configurable parallel join must match every branch ID on exactly one referenced fork.");
            }
            else if (node.ParallelJoin is not null)
                Error("parallel.join.unexpected", $"nodes.{id}.parallelJoin", "Only schema 1.32 parallel joins may declare branch identities.");
            if (node.Type == NodeTypes.ParallelRendezvous && definition.SchemaVersion is WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph)
            {
                var branchIds = node.ParallelRendezvous?.BranchIds ?? [];
                if (node.ParallelRendezvous is null || branchIds.IsDefault || branchIds.Length is < ParallelBranchLimits.MinimumBranches or > ParallelGraphLimits.MaximumExplicitBranches ||
                    branchIds.Any(branchId => !ParallelBranchLimits.IsValidId(branchId)) || branchIds.Distinct(StringComparer.Ordinal).Count() != branchIds.Length)
                    Error("parallel.rendezvous.configuration", $"nodes.{id}.parallelRendezvous", "A rendezvous requires 2–8 unique stable fork branch IDs.");
            }
            else if (node.ParallelRendezvous is not null)
                Error("parallel.rendezvous.unexpected", $"nodes.{id}.parallelRendezvous", "Only schema 1.33 rendezvous nodes may declare branch identities.");
            if (node.Type == NodeTypes.Loop && (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.17" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.LoopVariablesGraph) || node.Loop is not { } loop ||
                loop.MaximumIterations is < 1 or > WorkflowLoopLimits.MaximumIterations || !ValidStringCondition(loop.ContinueWhile)))
                Error("loop.configuration", $"nodes.{id}.loop", $"Loops require schema 1.17 or later, an approved continue-while predicate, and 1–{WorkflowLoopLimits.MaximumIterations} maximum iterations.");
            if (node.Type != NodeTypes.Loop && node.Loop is not null)
                Error("loop.unexpected", $"nodes.{id}.loop", "Only loop nodes may declare loop configuration.");
            if (node.Type == NodeTypes.TextTemplate)
            {
                if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph)) Error("node.schema", $"nodes.{id}", "Text template nodes require schema 1.7 or later.");
                if (!ValidTextTemplate(node.TextTemplate, parameters))
                    Error("text.template", $"nodes.{id}.textTemplate", "Use 1–64 bounded literal, input, or declared-parameter parts.");
            }
            else if (node.TextTemplate is not null)
                Error("text.template.unexpected", $"nodes.{id}.textTemplate", "Only text template nodes may declare a template.");
            if (node.Type == NodeTypes.Approval)
            {
                if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.5" or "1.6" or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph)) Error("node.schema", $"nodes.{id}", "Approval nodes require schema 1.5 or later.");
                if (node.Approval is not { } approval || string.IsNullOrWhiteSpace(approval.Prompt) || approval.Prompt.Length > 2000)
                    Error("approval.configuration", $"nodes.{id}.approval", "An approval prompt of 1–2000 characters is required.");
                var targets = (definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph
                        ? definition.ExecutionConnections?.Values ?? [] : definition.Connections.Values)
                    .Where(e => e?.Source?.NodeId == id).ToArray();
                if (targets.Length != 1 || targets[0]?.Target?.NodeId is not { } targetId ||
                    !definition.Nodes.TryGetValue(targetId, out var targetNode) || targetNode?.Type != NodeTypes.McpTool)
                    Error("approval.target", $"nodes.{id}", "An approval must immediately precede exactly one MCP tool node.");
            }
            else if (node.Approval is not null)
                Error("approval.unexpected", $"nodes.{id}.approval", "Only approval nodes may declare an approval prompt.");
            if (node.Type == NodeTypes.Wait)
            {
                if (definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph)
                    Error("wait.schema", $"nodes.{id}", "Wait nodes require schema 2.0.");
                if (node.Wait is not { } wait || wait.DurationMilliseconds is < WorkflowWaitLimits.MinimumDurationMilliseconds or > WorkflowWaitLimits.MaximumDurationMilliseconds)
                    Error("wait.duration", $"nodes.{id}.wait.durationMilliseconds",
                        $"A wait requires a duration of {WorkflowWaitLimits.MinimumDurationMilliseconds} to {WorkflowWaitLimits.MaximumDurationMilliseconds} milliseconds (24 hours). It is rejected, never clamped.");
            }
            else if (node.Wait is not null)
                Error("wait.unexpected", $"nodes.{id}.wait", "Only wait nodes may declare a wait duration or mode.");
            if (node.Type == NodeTypes.Wait && node.Wait?.Mode is { } waitMode &&
                !string.Equals(waitMode, WorkflowWaitModes.Latent, StringComparison.Ordinal))
                Error(WorkflowLatentWaitCodes.Invalid, $"nodes.{id}.wait.mode", "The only wait mode is \"latent\"; omit the member for a serial wait.");
            if (node.Type == NodeTypes.Condition)
            {
                if (node.Condition is not { } condition || condition.Operator is not ("equals" or "contains" or "starts-with" or "is-empty") ||
                    condition.Operand is null || condition.Operand.Length > 1024 || condition.Operator == "is-empty" && condition.Operand.Length != 0)
                    Error("condition.configuration", $"nodes.{id}.condition", "Use an approved ordinal string predicate and an operand up to 1024 characters; is-empty requires an empty operand.");
            }
            else if (node.Condition is not null)
                Error("condition.unexpected", $"nodes.{id}.condition", "Only conditional nodes may declare a predicate.");
            if (node.Type == NodeTypes.StringConstant)
            {
                if (!WorkflowSchemaVersions.UsesExplicitGraph(definition) || node.StringConstant is not { Value.Length: <= 16_384 })
                    Error("constant.configuration", $"nodes.{id}.stringConstant", "String constants require schema 1.23 or later and a value up to 16,384 characters.");
            }
            else if (node.StringConstant is not null)
                Error("constant.unexpected", $"nodes.{id}.stringConstant", "Only string constant nodes may declare a constant value.");
            if (node.Type == NodeTypes.BooleanConstant)
            {
                if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.TypedBooleanGraph or WorkflowSchemaVersions.BooleanTopologyGraph or WorkflowSchemaVersions.PureGraphFunctions or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.DirectMcpPinsGraph or WorkflowSchemaVersions.MutableVariablesGraph) || node.BooleanConstant is null)
                    Error("constant.configuration", $"nodes.{id}.booleanConstant", "Boolean constants require schema 1.25 or later and an explicit Boolean value.");
            }
            else if (node.BooleanConstant is not null)
                Error("constant.unexpected", $"nodes.{id}.booleanConstant", "Only Boolean constant nodes may declare a Boolean value.");
            if (node.Type == NodeTypes.IntegerConstant)
            {
                if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.DirectMcpPinsGraph or WorkflowSchemaVersions.StringIntegerConversionGraph or WorkflowSchemaVersions.IntegerStringConversionGraph or WorkflowSchemaVersions.NumberGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph or WorkflowSchemaVersions.MutableVariablesGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph) || node.IntegerConstant is null)
                    Error("constant.configuration", $"nodes.{id}.integerConstant", "Integer constants require schema 1.31 and an explicit signed 64-bit value.");
            }
            else if (node.IntegerConstant is not null)
                Error("constant.unexpected", $"nodes.{id}.integerConstant", "Only integer constant nodes may declare an integer value.");
            if (node.Type == NodeTypes.NumberConstant)
            {
                if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.NumberGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph or WorkflowSchemaVersions.MutableVariablesGraph) || node.NumberConstant is not { Value: var value } || !double.IsFinite(value))
                    Error("constant.configuration", $"nodes.{id}.numberConstant", "Number constants require schema 1.40 or later and a finite IEEE-754 double value.");
            }
            else if (node.NumberConstant is not null)
                Error("constant.unexpected", $"nodes.{id}.numberConstant", "Only number constant nodes may declare a number value.");
            if (node.Type == NodeTypes.ArrayLiteral)
            {
                if (definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph)
                    Error("node.schema", $"nodes.{id}", "Typed array literals require unified schema 2.0.");
                if (!WorkflowArrayLiteral.TryParse(node.ArrayLiteral, out _, out var arrayError))
                    Error("array.literal", $"nodes.{id}.arrayLiteral", arrayError);
            }
            else if (node.ArrayLiteral is not null)
                Error("array.literal.unexpected", $"nodes.{id}.arrayLiteral", "Only Array literal nodes may declare literal values.");
            if (node.ArrayElementType is not null &&
                (node.Type is not (NodeTypes.ForEach or NodeTypes.ArrayLength or NodeTypes.ArrayGet or NodeTypes.ArrayAppend or NodeTypes.ArrayInsert or NodeTypes.ArrayReplace or NodeTypes.ArrayRemove or NodeTypes.ArrayConcatenate or NodeTypes.ArrayContains) ||
                 definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph ||
                 !WorkflowDataTypes.IsArrayType(node.ArrayElementType is null ? null : $"array<{node.ArrayElementType}>")))
                Error("array.element-type", $"nodes.{id}.arrayElementType", "Typed array operations require a supported element type in unified schema 2.0; legacy JSON array nodes omit this field.");
            if (node.Type == NodeTypes.ArrayContains && !WorkflowDataTypes.IsPrimitiveArrayType(
                    node.ArrayElementType is null ? null : $"array<{node.ArrayElementType}>"))
                Error("array.contains.type", $"nodes.{id}.arrayElementType", "Array contains requires a primitive element type; JSON structural equality is not defined.");
            if (node.Type is not (NodeTypes.ForEach or NodeTypes.ArrayLength or NodeTypes.ArrayGet or NodeTypes.ArrayAppend or NodeTypes.ArrayInsert or NodeTypes.ArrayReplace or NodeTypes.ArrayRemove or NodeTypes.ArrayConcatenate or NodeTypes.ArrayContains) && node.ArrayElementType is not null)
                Error("array.element-type.unexpected", $"nodes.{id}.arrayElementType", "Only array operations may declare an array element type.");
            if (node.Type is NodeTypes.IntegerAdd or NodeTypes.IntegerEquals && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.StringIntegerConversionGraph or WorkflowSchemaVersions.IntegerStringConversionGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph))
                Error("node.schema", $"nodes.{id}", "Integer arithmetic nodes require schema 1.31.");
            if (node.Type == NodeTypes.StringToInteger && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.StringIntegerConversionGraph))
                Error("node.schema", $"nodes.{id}", "String-to-integer conversion requires schema 1.39.");
            if (node.Type == NodeTypes.IntegerToString && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.IntegerStringConversionGraph))
                Error("node.schema", $"nodes.{id}", "Integer-to-string conversion requires schema 1.58.");
            if (node.Type == NodeTypes.TextConcat && !WorkflowSchemaVersions.UsesExplicitGraph(definition))
                Error("node.schema", $"nodes.{id}", "Pure text concatenation requires an explicit graph schema.");
            if (node.Type is NodeTypes.StringEquals or NodeTypes.BooleanBranch && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.ExplicitBranchGraph or WorkflowSchemaVersions.TypedBooleanGraph or WorkflowSchemaVersions.BooleanTopologyGraph or WorkflowSchemaVersions.PureGraphFunctions or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph))
                Error("node.schema", $"nodes.{id}", "Pure string equality and Boolean Branch nodes require schema 1.24.");
            if (node.Type is NodeTypes.BooleanNot or NodeTypes.BooleanConstant && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.TypedBooleanGraph or WorkflowSchemaVersions.BooleanTopologyGraph or WorkflowSchemaVersions.PureGraphFunctions or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph))
                Error("node.schema", $"nodes.{id}", "Boolean constants and NOT require schema 1.25 or later.");
            if (node.Origin is { } origin && (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.3" or "1.4" or "1.5" or "1.6" or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) ||
                string.IsNullOrWhiteSpace(origin.WorkflowId) || origin.WorkflowId.Length > 256 ||
                string.IsNullOrWhiteSpace(origin.NodeId) || origin.NodeId.Length > 256 || origin.RevisionId == Guid.Empty ||
                origin.Version < 1 || !ValidHash(origin.ContentHash)))
                Error("node.origin", $"nodes.{id}.origin", "Reusable steps require schema 1.3 and a bounded published source identity.");
            if (node.Type == NodeTypes.McpTool)
            {
                if (definition.SchemaVersion == "1.0")
                    Error("node.schema", $"nodes.{id}", "MCP nodes require schema 1.1.");
                if (node.Tool is not { } tool || !ValidBinding(tool))
                    Error("tool.binding", $"nodes.{id}.tool", "A logical binding and SHA-256 contract hash are required.");
            }
            else if (node.Tool is not null)
                Error("tool.unexpected", $"nodes.{id}.tool", "This node type cannot declare an MCP tool.");
            if (node.Type == NodeTypes.Agent)
            {
                if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.2" or "1.3" or "1.4" or "1.5" or "1.6" or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.SequenceAgentPathGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph)) Error("node.schema", $"nodes.{id}", "Agent nodes require schema 1.2 or later.");
                if (node.Agent is not { } agent || string.IsNullOrWhiteSpace(agent.ProviderId) || agent.ProviderId.Length > 128 ||
                    agent.Instructions is null || agent.Instructions.Length > 8192 || agent.Tools.IsDefault ||
                    agent.Tools.Any(t => t is null || !ValidBinding(t)) || agent.Tools.Select(t => t.BindingId).Distinct(StringComparer.Ordinal).Count() != agent.Tools.Length)
                    Error("agent.configuration", $"nodes.{id}.agent", "An agent requires a model connection ID, bounded instructions, and unique tool requirements.");
                if (node.Agent is { } configured)
                {
                    if (configured.ProviderContractHash is not null &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.SequenceAgentPathGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph) || !ValidHash(configured.ProviderContractHash)))
                        Error("agent.providerContract", $"nodes.{id}.agent.providerContractHash", "Provider contract hashes require schema 1.46 and a lowercase SHA-256 value.");
                    if (definition.SchemaVersion is (WorkflowSchemaVersions.SequenceAgentPathGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph) && !ValidHash(configured.ProviderContractHash ?? ""))
                        Error("agent.providerContract", $"nodes.{id}.agent.providerContractHash", "Bounded Sequence Agent nodes require an immutable provider contract hash.");
                    if (configured.Routes is { } routes &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.AgentExecutionRoutes) || routes.IsDefault || routes.Length is < 1 or > AgentExecutionRouteLimits.MaximumRoutes ||
                         routes.Any(route => route is null || !ValidParameterId(route.Id) || route.Label is null || string.IsNullOrWhiteSpace(route.Label) || route.Label.Length > AgentExecutionRouteLimits.MaximumLabelLength || route.Label.Any(char.IsControl) || route.Description is null || route.Description.Length > AgentExecutionRouteLimits.MaximumDescriptionLength) ||
                         routes.Select(route => route.Id).Distinct(StringComparer.Ordinal).Count() != routes.Length))
                        Error("agent.routes", $"nodes.{id}.agent.routes", $"Agent routes require schema 1.30 and 1–{AgentExecutionRouteLimits.MaximumRoutes} unique routes with stable IDs, labels, and bounded descriptions.");
                    if (configured.UserMessage is { } template)
                    {
                        if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) || template.Parts.IsDefault || template.Parts.Length is < 1 or > 64 ||
                            template.Parts.Any(part => part is null || part.Value is null || part.Value.Length > 8192 ||
                                part.Kind is not ("literal" or "input" or "parameter") ||
                                part.Kind == "parameter" && !parameters.ContainsKey(part.Value)))
                            Error("agent.prompt", $"nodes.{id}.agent.userMessage", "Use up to 64 literal, input or declared-parameter prompt parts in schema 1.7.");
                    }
                    if (configured.Skills is { } references)
                    {
                        if (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) || references.IsDefault || references.Length > 8 ||
                            references.Distinct().Count() != references.Length || references.Any(reference => reference is null ||
                                !skills.TryGetValue(reference.Id + "@" + reference.Version, out var skill) || skill.ContentHash != reference.ContentHash))
                            Error("agent.skills", $"nodes.{id}.agent.skills", "Each assigned skill must match an embedded immutable revision.");
                    }
                    if (configured.ReasoningEffort is not null &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) || !Enum.IsDefined(configured.ReasoningEffort.Value) ||
                         configured.ReasoningEffort == AgentReasoningEffort.Off && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) ||
                         configured.ReasoningEffortParameterId is not null))
                        Error("agent.reasoning", $"nodes.{id}.agent.reasoningEffort", "Reasoning effort requires schema 1.7; explicit off requires schema 1.10.");
                    if (configured.MaxOutputTokens is { } maxOutputTokens &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.SequenceAgentPathGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph) || maxOutputTokens is < AgentOutputTokenLimits.Minimum or > AgentOutputTokenLimits.Maximum))
                        Error("agent.outputTokens", $"nodes.{id}.agent.maxOutputTokens", "Maximum output tokens require schema 1.10 and a value from 1 to 16,384.");
                    if (configured.MaxOutputTokensParameterId is { } outputParameter &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) || configured.MaxOutputTokens is not null ||
                         !parameters.TryGetValue(outputParameter, out var outputDefinition) || outputDefinition.Type != "integer" ||
                         !int.TryParse(outputDefinition.DefaultValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var outputDefault) ||
                         outputDefault is < AgentOutputTokenLimits.Minimum or > AgentOutputTokenLimits.Maximum))
                        Error("agent.outputTokens.parameter", $"nodes.{id}.agent.maxOutputTokensParameterId", $"Maximum output token bindings require schema 1.29, an integer parameter with a default from {AgentOutputTokenLimits.Minimum} to {AgentOutputTokenLimits.Maximum}, and no static output limit.");
                    if (configured.MaxTotalTokens is { } maxTotalTokens &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.22" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.SequenceAgentPathGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph) || maxTotalTokens is < AgentTotalTokenLimits.Minimum or > AgentTotalTokenLimits.Maximum))
                        Error("agent.totalTokens", $"nodes.{id}.agent.maxTotalTokens", $"Maximum total tokens require schema 1.22 and a value from {AgentTotalTokenLimits.Minimum} to {AgentTotalTokenLimits.Maximum}.");
                    if (configured.MaxTotalTokensParameterId is { } totalParameter &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) || configured.MaxTotalTokens is not null ||
                         !parameters.TryGetValue(totalParameter, out var totalDefinition) || totalDefinition.Type != "integer" ||
                         !int.TryParse(totalDefinition.DefaultValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var totalDefault) ||
                         totalDefault is < AgentTotalTokenLimits.Minimum or > AgentTotalTokenLimits.Maximum))
                        Error("agent.totalTokens.parameter", $"nodes.{id}.agent.maxTotalTokensParameterId", $"Maximum total-token bindings require schema 1.29, an integer parameter with a default from {AgentTotalTokenLimits.Minimum} to {AgentTotalTokenLimits.Maximum}, and no static total-token limit.");
                    if (configured.MaxTurns is { } maxTurns &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.21" or "1.22" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.SequenceAgentPathGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph) || !AgentExecutionLimits.IsValidMaximumTurns(maxTurns)))
                        Error("agent.maxTurns", $"nodes.{id}.agent.maxTurns", "Maximum turns require schema 1.21 or later and must be -1 (unlimited) or a positive integer.");
                    if (configured.TimeoutSeconds is { } timeoutSeconds &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.21" or "1.22" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) || !AgentExecutionLimits.IsValidTimeoutSeconds(timeoutSeconds)))
                        Error("agent.timeout", $"nodes.{id}.agent.timeoutSeconds", "Agent timeout requires schema 1.21 or later and a positive whole number of seconds.");
                    if (configured.RequireStructuredResult is { } structuredResult &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.21" or "1.22" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) || !structuredResult))
                        Error("agent.structuredResult", $"nodes.{id}.agent.requireStructuredResult", "Structured agent results require schema 1.21 or later and must be enabled explicitly.");
                    if (configured.ReasoningEffortParameterId is { } reasoningParameter &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) || !parameters.TryGetValue(reasoningParameter, out var reasoningDefinition) ||
                         reasoningDefinition.Type != "choice" || reasoningDefinition.Choices is not { } effortChoices ||
                         !effortChoices.Contains("default") || !effortChoices.Contains("low") || !effortChoices.Contains("medium") || !effortChoices.Contains("high") ||
                         effortChoices.Contains("off") && definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph)))
                        Error("agent.reasoning.parameter", $"nodes.{id}.agent.reasoningEffortParameterId", "Use a schema 1.8 choice parameter containing default, low, medium, and high.");
                    if (configured.Delegates is { } delegates &&
                        (definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or "1.16" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) || delegates.IsDefault || delegates.Length > 4 || delegates.Distinct().Count() != delegates.Length ||
                         delegates.Any(reference => reference is null || !profiles.TryGetValue(reference.Id + "@" + reference.Version, out var profile) || profile is null ||
                             profile.ContentHash != reference.ContentHash ||
                             (profile.Skills ?? []).Any(profileSkill => !skills.TryGetValue(profileSkill.Id + "@" + profileSkill.Version, out var workflowSkill) || workflowSkill != profileSkill))))
                        Error("agent.delegates", $"nodes.{id}.agent.delegates", "Assign up to four embedded, immutable agent profile revisions in schema 1.11 or later.");
                    if (configured.GraphFunctionTools is { } graphFunctionTools)
                    {
                        var invalidFunctionTool = graphFunctionTools.IsDefault || graphFunctionTools.Any(function => function is null ||
                            !ValidHash(function.ContentHash) || function.Definition is null ||
                            !string.Equals(GraphFunctionJson.ComputeHash(function.Definition), function.ContentHash, StringComparison.Ordinal) ||
                            !GraphFunctionJson.Validate(function.Definition,
                                allowNumber: true,
                                allowNumberAdd: definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph,
                                allowPrimitiveArrays: definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph,
                                allowJsonArrays: definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph).IsEmpty);
                        if (!WorkflowSchemaVersions.UsesExplicitGraph(definition) || definition.SchemaVersion is not (WorkflowSchemaVersions.UnifiedWorkflowGraph or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph) ||
                            graphFunctionTools.Length > AgentGraphFunctionToolLimits.MaximumAssignedFunctions || invalidFunctionTool ||
                            graphFunctionTools.Select(function => function.Definition.FunctionId).Distinct(StringComparer.Ordinal).Count() != graphFunctionTools.Length)
                            Error("agent.graphFunctionTools", $"nodes.{id}.agent.graphFunctionTools", $"Assign up to {AgentGraphFunctionToolLimits.MaximumAssignedFunctions} unique, valid, immutable pure graph-function revisions in schema 1.28.");
                    }
                }
            }
            else if (node.Agent is not null)
                Error("agent.unexpected", $"nodes.{id}.agent", "Only agent nodes may declare agent configuration.");
        }

        if (string.IsNullOrWhiteSpace(definition.EntryNodeId) ||
            !definition.Nodes.TryGetValue(definition.EntryNodeId, out var entry) || entry?.Type != NodeTypes.Input)
            Error("entry.invalid", "entryNodeId", "The entry must reference an input node.");

        foreach (var waitId in WorkflowWaitPlacement.NodesInsideRegions(definition))
            Error("wait.placement", $"nodes.{waitId}",
                "A wait is legal only on a top-level execution path, a sequential Loop or For Each body, or a linear Sequence output path (whose Sequence then runs its outputs one at a time); not inside a Fork/Join branch or a region nested in a Sequence output. Put the wait before the Sequence or Fork, or put the waiting work in a pinned child workflow that a top-level path calls (a waiting call inside a Fork branch is also rejected).");

        foreach (var verdict in WorkflowWaitPlacement.LatentWaitVerdicts(definition))
            if (!verdict.Eligible && definition.Nodes[verdict.NodeId].Wait?.Mode == WorkflowWaitModes.Latent)
                Error(verdict.Code!, $"nodes.{verdict.NodeId}.wait.mode",
                    "A latent wait is legal only on a linear, top-level Sequence output path (not a Fork branch, a Loop or For Each body, a nested region, or a path no Sequence output reaches).");

        // A call whose pinned child (at any depth) contains a Wait holds a wait slot while the call runs, so it follows the Wait rule.
        foreach (var callId in WorkflowWaitPlacement.WaitingCallsInsideRegions(definition))
            Error("wait.placement", $"nodes.{callId}",
                "A call whose sub-workflow contains a wait is legal only on a top-level execution path: not inside a Sequence output or Fork/Join branch (a sequential Loop or For Each body is allowed). Put the call before the Sequence or Fork, on a top-level path.");

        foreach (var approvalId in WorkflowWaitPlacement.NodesInsideConcurrentSequenceOutputs(definition))
            Error("approval.placement", $"nodes.{approvalId}",
                "An approval is not allowed inside a Sequence output of a Sequence with more than one output, because those outputs run concurrently. Place the approval before the Sequence or on a path that is not a Sequence output.");

        // Decision 0070 (slice (b) unblocker 2): a graph with a Sequence runs on the Sequence runtime, which has no For Each
        // or Loop runtime. Reject every iterator in such a graph explicitly instead of relying on each Sequence topology
        // contract to leave it off its paths (the schema 1.57 control contract checks only the first output).
        // A Loop needs the activation frame owner only on the unified schema, so older Sequence schemas keep their Loop rules.
        ForEachBodySequence.ValidateMember(definition, Error);
        // Increment 1 carve-out (inline Sequence in For Each): a valid marker on a For Each exempts that iterator, and only that one, from the
        // graph-wide rule below; the marked graph is then validated by the loop arm with the Sequence barrier rule (see ValidateUnifiedGraph) instead.
        if (definition.Nodes.Values.Any(node => node?.Type == NodeTypes.Sequence))
            foreach (var (iteratorId, iterator) in definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ForEach &&
                !(definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph && entry.Value.ForEach?.BodySequence == ForEachBodySequenceModes.PerItemBarrier) ||
                entry.Value?.Type == NodeTypes.Loop && definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph))
                Error(iterator.Type == NodeTypes.ForEach ? "foreach.sequence.unsupported" : "loop.sequence.unsupported", $"nodes.{iteratorId}",
                    iterator.Type == NodeTypes.ForEach
                        ? "A For Each cannot contain a Sequence in this build, and a graph that contains a Sequence cannot also contain a For Each: ordered per-item dispatch is not supported inline. Put the per-item work in a pinned child workflow and call it from the For Each body (in Studio, use 'Extract to child workflow…' on this Problems row). Alternatively mark the For Each to run one linear Sequence once per item (experimental; in Studio, 'Run a Sequence once per item' on the For each, which also needs a host abandon grace)."
                        : "A Loop cannot be in a graph that contains a Sequence. To repeat Sequence work, call a pinned child workflow that contains the Sequence from the Loop body.");

        if (WorkflowSchemaVersions.UsesExplicitGraph(definition))
        {
            if (definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph)
                ValidateUnifiedGraph(definition, Error);
            else if (definition.SchemaVersion == WorkflowSchemaVersions.MutableVariablesGraph)
                ValidateMutableVariableGraph(definition, Error);
            else if (definition.SchemaVersion == WorkflowSchemaVersions.LoopVariablesGraph)
                ValidateLoopVariableGraph(definition, Error);
            else if (definition.SchemaVersion is WorkflowSchemaVersions.SequenceGraph or WorkflowSchemaVersions.SequencePathGraph or WorkflowSchemaVersions.SequenceAgentPathGraph or WorkflowSchemaVersions.SequenceTransformPathGraph or WorkflowSchemaVersions.SequenceReversePathGraph or WorkflowSchemaVersions.SequenceTransformChainGraph or WorkflowSchemaVersions.SequenceWorkflowCallGraph or WorkflowSchemaVersions.SequenceWorkflowCallTransformGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonChainGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph)
                ValidateSequenceGraph(definition, Error);
            else if (definition.SchemaVersion == WorkflowSchemaVersions.IntegerStringConversionGraph && definition.Nodes.Values.Any(node => node?.Type == NodeTypes.Sequence))
                ValidateSequenceGraph(definition with { SchemaVersion = WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph }, Error);
            else
            if (definition.SchemaVersion is WorkflowSchemaVersions.DirectMcpGraph or WorkflowSchemaVersions.DirectMcpPinsGraph or WorkflowSchemaVersions.NumberGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph)
                ValidateDirectMcpGraph(definition, Error);
            else if (definition.SchemaVersion == WorkflowSchemaVersions.ExplicitGraph)
                ValidateExplicitGraph(definition, Error);
            else if (definition.SchemaVersion == WorkflowSchemaVersions.ConfigurableParallelGraph)
            {
                ValidateExplicitBranchGraph(definition, Error, allowBooleanTopology: true, allowGraphFunctions: true,
                    allowAgentNodes: true, allowConfigurableParallel: true);
                ValidateConfigurableParallelGraph(definition, Error);
            }
            else if (definition.SchemaVersion == WorkflowSchemaVersions.CollaborativeParallelGraph)
            {
                ValidateExplicitBranchGraph(definition, Error, allowBooleanTopology: true, allowGraphFunctions: true,
                    allowAgentNodes: true, allowConfigurableParallel: true, allowCollaborativeParallel: true);
                ValidateCollaborativeParallelGraph(definition, Error);
            }
            else if (definition.SchemaVersion == WorkflowSchemaVersions.PhasedCollaborativeParallelGraph)
            {
                ValidateExplicitBranchGraph(definition, Error, allowBooleanTopology: true, allowGraphFunctions: true,
                    allowAgentNodes: true, allowConfigurableParallel: true, allowCollaborativeParallel: true);
                ValidatePhasedCollaborativeParallelGraph(definition, Error);
            }
            else if (definition.SchemaVersion == WorkflowSchemaVersions.BranchLocalParallelGraph)
            {
                ValidateExplicitBranchGraph(definition, Error, allowBooleanTopology: true, allowGraphFunctions: true,
                    allowAgentNodes: true, allowConfigurableParallel: true);
                ValidateConfigurableParallelGraph(definition, Error, allowBranchLocalRouting: true);
            }
            else if (definition.SchemaVersion is WorkflowSchemaVersions.StringIntegerConversionGraph or WorkflowSchemaVersions.IntegerStringConversionGraph)
                ValidateExplicitBranchGraph(definition, Error, allowSimpleDataGraph: true);
            else if (definition.SchemaVersion is WorkflowSchemaVersions.BooleanTopologyGraph or WorkflowSchemaVersions.PureGraphFunctions or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph)
                ValidateExplicitBranchGraph(definition, Error, allowBooleanTopology: true,
                    allowGraphFunctions: definition.SchemaVersion is WorkflowSchemaVersions.PureGraphFunctions or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph,
                    allowAgentNodes: definition.SchemaVersion is WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph);
            else if (definition.SchemaVersion is WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph)
                ValidateExplicitBranchGraph(definition, Error, allowBooleanTopology: true, allowGraphFunctions: true,
                    allowAgentNodes: true, allowFiniteNumbers: true);
            else
                ValidateExplicitBranchGraph(definition, Error);
            return issues.ToImmutable();
        }
        if (definition.ExecutionConnections is not null)
            Error("execution.schema", "executionConnections", "Explicit execution edges require schema 1.23 or later.");

        var pairs = new HashSet<(string, string, string, string)>();
        foreach (var (id, edge) in definition.Connections)
        {
            var path = $"connections.{id}";
            if (string.IsNullOrWhiteSpace(id)) Error("connection.id", path, "Connection IDs must be nonempty.");
            if (edge?.Source?.NodeId is not { } source || edge.Target?.NodeId is not { } target ||
                !definition.Nodes.ContainsKey(source) || !definition.Nodes.ContainsKey(target))
            {
                Error("connection.reference", path, "Both endpoints must reference existing nodes.");
                continue;
            }
            var sourcePort = WorkflowPorts.Outputs(definition.Nodes[source]!).FirstOrDefault(port => port.Id == edge.Source.PortId);
            var targetPort = WorkflowPorts.Inputs(definition.Nodes[target]!).FirstOrDefault(port => port.Id == edge.Target.PortId);
            if (edge.Kind != "data" || sourcePort is null || targetPort is null || !WorkflowDataTypeCatalog.AreCompatible(sourcePort.DataType, targetPort.DataType))
                Error("connection.port", path, DataConnectionDiagnostic(edge, sourcePort, targetPort));
            if (!pairs.Add((source, edge.Source.PortId, target, edge.Target.PortId))) Error("connection.duplicate", path, "Duplicate connection.");
            incoming[target]++;
            outgoing[source].Add(target);
        }

        foreach (var (id, node) in definition.Nodes)
        {
            if (node is null) continue;
            if (node.Type == NodeTypes.Terminate && definition.SchemaVersion is not ("1.18" or "1.19" or "1.22" or "1.21" or "1.20" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph))
                Error("termination.schema", $"nodes.{id}", "Explicit workflow termination requires schema 1.18 or later.");
            if (node.Termination is not null && node.Type != NodeTypes.Terminate)
                Error("termination.configuration", $"nodes.{id}.termination", "Termination outcome settings are only valid on a terminate node.");
            if (node.Termination is { } termination &&
                (definition.SchemaVersion is not ("1.20" or "1.22" or "1.21" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph) || termination.Outcome is not (WorkflowTerminationOutcomes.Success or WorkflowTerminationOutcomes.Failure)))
                Error("termination.outcome", $"nodes.{id}.termination.outcome", "Configured termination outcomes require schema 1.20 or 1.21 and must be success or failure.");
            if (definition.SchemaVersion is "1.4" or "1.5" or "1.6" or "1.7" or "1.8" or "1.9" or "1.10" or "1.11" or "1.12" or "1.13" or "1.14" or "1.15" or "1.16" or "1.17" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18")
            {
                var validIncoming = node.Type == NodeTypes.Input ? incoming[id] == 0 : node.Type == NodeTypes.Terminate ? incoming[id] == 1 : node.Type == NodeTypes.Output && hasTerminationExit && incoming[id] == 0 ? true : node.Type is NodeTypes.Merge or NodeTypes.Output
                    ? incoming[id] is >= 1 and <= 16 : node.Type == NodeTypes.ParallelJoin ? incoming[id] == 2 : node.Type == NodeTypes.Loop ? incoming[id] == 2 : incoming[id] == 1;
                var expected = WorkflowPorts.Outputs(node);
                var edges = definition.Connections.Values.Where(e => e?.Source?.NodeId == id).ToArray();
                if (!validIncoming || edges.Length != expected.Length || expected.Any(p => edges.Count(e => e.Source.PortId == p.Id) != 1))
                    Error("graph.degree", $"nodes.{id}", "Each output pin must connect once; loops have one initial and one body return input, normal nodes have one input, parallel joins have two branch inputs, exclusive merges and output accept 1–16 paths, and input has none.");
                continue;
            }
            var expectedIncoming = node.Type == NodeTypes.Input ? 0 : 1;
            var expectedOutgoing = node.Type == NodeTypes.Output ? 0 : 1;
            if (incoming[id] != expectedIncoming || outgoing[id].Count != expectedOutgoing)
                Error("workflow.degree", $"nodes.{id}", "Only a single input-to-output workflow is supported; branches and joins are not yet supported.");
        }
        var terminators = definition.Nodes.Where(n => n.Value?.Type == NodeTypes.Terminate).Select(n => n.Key).ToHashSet(StringComparer.Ordinal);
        if (definition.Nodes.Values.Count(n => n?.Type == NodeTypes.Terminate) > 16)
            Error("graph.termination.limit", "nodes", "A workflow may have at most 16 termination exits.");
        if (definition.Nodes.Values.Count(n => n?.Type == NodeTypes.Input) != 1 ||
            definition.Nodes.Values.Count(n => n?.Type == NodeTypes.Output) != 1)
            Error("workflow.terminals", "nodes", "Exactly one input and one output node are required.");

        ValidateParallelRegion(definition, Error);

        var loopBackConnection = ValidateLoopRegion(definition, incoming, Error);

        if (WorkflowGraph.TopologicalOrder(definition, loopBackConnection).Length != definition.Nodes.Count)
            Error("graph.cycle", "connections", "Only the single validated bounded loop-back edge is supported; other cycles are invalid.");
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        if (definition.EntryNodeId is { } entryId && outgoing.ContainsKey(entryId)) pending.Push(entryId);
        while (pending.TryPop(out var id))
        {
            if (!visited.Add(id)) continue;
            foreach (var next in outgoing[id]) pending.Push(next);
        }
        if (hasTerminationExit && definition.Connections.Values.All(edge => edge.Target.NodeId != definition.Nodes.Single(n => n.Value?.Type == NodeTypes.Output).Key))
            visited.Add(definition.Nodes.Single(n => n.Value?.Type == NodeTypes.Output).Key);
        if (visited.Count != definition.Nodes.Count)
            Error("graph.unreachable", "nodes", "Every node must be reachable from the entry.");
        return issues.ToImmutable();
    }

    private static void ValidateUnifiedGraph(WorkflowDefinition definition, Action<string, string, string> error)
    {
        if (definition.Nodes.Values.Any(node => node is null)) return;
        var hasArrayVariables = definition.Variables?.Values.Any(variable => variable is not null &&
            WorkflowDataTypes.IsArrayType(variable.Type)) == true;
        if (hasArrayVariables && definition.Nodes.Values.Any(node => node?.Type is
                NodeTypes.Sequence or NodeTypes.WorkflowCall or NodeTypes.WorkflowInterfaceCall or NodeTypes.ParallelFork or
                NodeTypes.ParallelBranch or NodeTypes.ParallelJoin or NodeTypes.ParallelRendezvous or NodeTypes.FunctionCall))
            error("variable.array.placement", "nodes", "Typed array variables support linear and bounded-loop execution; Sequence, nested calls, parallel regions, and graph functions are not supported.");
        foreach (var (id, node) in definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.VariableSet &&
                     pair.Value.InputDataType == WorkflowDataTypes.JsonArray))
        {
            var source = definition.Connections.Values
                .Where(edge => edge.Target.NodeId == id && edge.Target.PortId == "value")
                .Select(edge => definition.Nodes.GetValueOrDefault(edge.Source.NodeId))
                .FirstOrDefault();
            if (source?.Type is not (NodeTypes.ArrayLiteral or NodeTypes.WorkflowValue or NodeTypes.VariableGet or
                    NodeTypes.ArrayAppend or NodeTypes.ArrayInsert or NodeTypes.ArrayReplace or NodeTypes.ArrayRemove or
                    NodeTypes.ArrayConcatenate))
                error("variable.jsonArray.transform", $"nodes.{id}.value",
                    "Mutable JSON array variables accept bounded values from literals, parameters, variables, and immutable array transformations.");
        }
        // Current graphs share typed-pin validation. Specialized control regions
        // retain their bounded contracts, selected from the authored topology.
        if (ForEachBodySequence.IsMarked(definition))
        {
            ForEachBodySequence.ValidateCounts(definition, error);
            ValidateUnifiedLoopGraph(definition, error, allowBodySequenceBarrier: true);
            return;
        }
        if (definition.Nodes.Values.Any(node => node?.Type == NodeTypes.Sequence))
        {
            if (definition.Nodes.Values.Any(node => node?.Type == NodeTypes.WorkflowCall) &&
                !definition.Nodes.Values.Any(node => node?.Type == NodeTypes.WorkflowInterfaceCall))
                ValidateSequenceGraph(definition with { SchemaVersion = WorkflowExecutionShape.SequenceContract(definition) }, error);
            else
                ValidateUnifiedSequenceGraph(definition, error);
            return;
        }
        if (definition.Nodes.Values.Any(node => node?.Type is NodeTypes.Loop or NodeTypes.ForEach))
        {
            ValidateUnifiedLoopGraph(definition, error);
            return;
        }
        ValidateExplicitBranchGraph(definition, error,
            allowBooleanTopology: true,
            allowGraphFunctions: true,
            allowAgentNodes: true,
            allowWorkflowInterfaceCall: true,
            allowConfigurableParallel: definition.Nodes.Values.Any(node => node?.Type == NodeTypes.ParallelFork),
            allowCollaborativeParallel: definition.Nodes.Values.Any(node => node?.Type == NodeTypes.ParallelRendezvous),
            allowFiniteNumbers: true);
        if (definition.Nodes.Values.Any(node => node?.Type is NodeTypes.ParallelFork or NodeTypes.ParallelJoin or NodeTypes.ParallelBranch))
        {
            if (definition.ParallelCollaborationRegions?.Values.Any(region => region?.SecondRendezvousNodeId is not null) == true)
                ValidatePhasedCollaborativeParallelGraph(definition, error);
            else if (definition.Nodes.Values.Any(node => node?.Type == NodeTypes.ParallelRendezvous))
                ValidateCollaborativeParallelGraph(definition, error);
            else
                ValidateConfigurableParallelGraph(definition, error, allowBranchLocalRouting: true);
        }
    }

    private static string DataConnectionDiagnostic(ConnectionDefinition edge, WorkflowPort? sourcePort, WorkflowPort? targetPort)
    {
        var source = sourcePort is null
            ? $"source pin '{edge.Source?.PortId ?? "?"}' (undeclared)"
            : $"source pin '{sourcePort.Id}' ({sourcePort.DataType})";
        var target = targetPort is null
            ? $"target pin '{edge.Target?.PortId ?? "?"}' (undeclared)"
            : $"target pin '{targetPort.Id}' ({targetPort.DataType})";
        return $"Data edge connects {source} to {target}; data pins require the same declared type and an explicit conversion node when a conversion is needed.";
    }

    private static void ValidateUnifiedMcpInputs(WorkflowDefinition definition, string id, NodeDefinition node,
        Dictionary<(string Node, string Port), int> incoming, Action<string, string, string> error)
    {
        if (!WorkflowNodeDescriptorResolver.TryResolveMcpArguments(node, out var arguments))
        {
            error("mcp.input-ports", $"nodes.{id}.mcpInputPorts", "MCP input pins must match the resolved tool argument descriptor.");
            return;
        }
        foreach (var argument in arguments)
        {
            var count = incoming.GetValueOrDefault((id, argument.Port.Id));
            if (count > 1 || count == 0 && argument.Port.Required && !HasStaticArgument(node.McpArgumentsJson, argument.Argument))
                error("data.degree", $"nodes.{id}.inputs.{argument.Port.Id}", "Each MCP argument accepts one data edge or a configured static value; required arguments must be supplied.");
        }
    }

    private static void ValidateUnifiedLoopGraph(WorkflowDefinition definition, Action<string, string, string> error, bool allowBodySequenceBarrier = false)
    {
        var dataLoopId = definition.Nodes.FirstOrDefault(pair => pair.Value?.Type == NodeTypes.Loop).Key;
        if (definition.Variables is not { Count: > 0 } &&
            definition.Nodes.Values.All(node => node?.Type is not (NodeTypes.VariableGet or NodeTypes.VariableSet)) &&
            dataLoopId is not null &&
            definition.Connections.Values.Any(edge => edge?.Target == new PortReference(dataLoopId, "in")))
        {
            ValidateUnifiedDataLoopGraph(definition, error);
            return;
        }

        var loops = definition.Nodes.Where(entry => entry.Value?.Type is NodeTypes.Loop or NodeTypes.ForEach).ToArray();
        var anchors = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.LoopBody).ToArray();
        if (loops.Length == 0 || anchors.Length != loops.Length || definition.ExecutionConnections is not { } execution)
        {
            error("loop.count", "nodes", "Bounded loops require one body anchor per loop and explicit execution connections.");
            return;
        }
        var invalidEdge = false;
        foreach (var (edgeId, edge) in execution)
        {
            if (edge?.Source is not { } source || edge.Target is not { } target ||
                !definition.Nodes.TryGetValue(source.NodeId, out var sourceNode) || sourceNode is null ||
                !definition.Nodes.TryGetValue(target.NodeId, out var targetNode) || targetNode is null)
            {
                error("execution.reference", $"executionConnections.{edgeId}", "Both execution endpoints must reference existing nodes and ports.");
                invalidEdge = true;
                continue;
            }
            if (edge.Kind != "execution" || !WorkflowPorts.ExplicitExecutionOutputs(sourceNode).Contains(source.PortId) ||
                !WorkflowPorts.ExplicitExecutionInputs(targetNode).Contains(target.PortId))
            {
                error("execution.port", $"executionConnections.{edgeId}", "Loop edges must connect declared execution pins and have execution kind.");
                invalidEdge = true;
            }
        }
        if (invalidEdge) return;

        // The marker-keyed carve-out asks the proof for the body-local Sequence barrier rule, which needs the explicit feedback pin.
        var topology = LoopFeedbackTopologyProofAnalyzer.Analyze(definition,
            LoopFeedbackPinShape.ExplicitFeedbackInput, allowBodySequenceBarrier);
        if (!allowBodySequenceBarrier && loops.Length == 1 && topology.Issues.Any(issue => issue.Code == "loop.feedback.pin"))
            topology = LoopFeedbackTopologyProofAnalyzer.Analyze(definition,
                LoopFeedbackPinShape.InferredFromBodyTopology);
        foreach (var issue in topology.Issues)
            error(issue.Code, issue.Path, issue.Message);
        if (!topology.IsValid) return;
        if (allowBodySequenceBarrier) ForEachBodySequence.ValidateTopology(definition, topology, error);

        var ownedBodyNodes = topology.Regions.SelectMany(region => region.BodyNodeIds)
            .ToImmutableHashSet(StringComparer.Ordinal);
        foreach (var (parallelNodeId, parallelNode) in definition.Nodes.Where(pair => pair.Value?.Type is
                     NodeTypes.ParallelFork or NodeTypes.ParallelBranch or NodeTypes.ParallelJoin))
            if (!ownedBodyNodes.Contains(parallelNodeId))
                error("loop.parallel.placement", $"nodes.{parallelNodeId}",
                    "Every parallel region in a loop workflow must be owned by a loop body.");

        var hasParallel = definition.Nodes.Values.Any(node => node?.Type is
            NodeTypes.ParallelFork or NodeTypes.ParallelBranch or NodeTypes.ParallelJoin);
        if (loops.Length > 1 && hasParallel)
        {
            error("loop.parallel.nested", "nodes", "Nested Loop and Fork/Join composition must be validated as a complete combined topology.");
            return;
        }

        var supportedBodyNodes = new HashSet<string>(StringComparer.Ordinal)
        {
            NodeTypes.Loop, NodeTypes.ForEach, NodeTypes.LoopBody, NodeTypes.VariableGet, NodeTypes.VariableSet,
            NodeTypes.Agent, NodeTypes.McpTool, NodeTypes.SequenceUppercase, NodeTypes.SequenceReverse,
            NodeTypes.WorkflowCall, NodeTypes.WorkflowInterfaceCall,
            // Decision 0081 (2026-11-25): a Wait is a sequential body node. Placement and the static budget are owned by
            // WorkflowWaitPlacement and WorkflowWaitOptions.Check, not by this profile.
            NodeTypes.Wait
        };
        if (allowBodySequenceBarrier) supportedBodyNodes.Add(NodeTypes.Sequence);
        if (loops.Length == 1)
            supportedBodyNodes.UnionWith([NodeTypes.ParallelFork, NodeTypes.ParallelBranch, NodeTypes.ParallelJoin]);
        foreach (var region in topology.Regions)
        {
            if (region.BodyNodeIds.Length > LoopVariableTopologyAnalyzer.MaximumBodyNodes)
                error("loop.body.limit", $"nodes.{region.LoopNodeId}",
                    $"A bounded Loop body may contain at most {LoopVariableTopologyAnalyzer.MaximumBodyNodes} nodes.");
            foreach (var bodyNodeId in region.BodyNodeIds)
                if (!definition.Nodes.TryGetValue(bodyNodeId, out var bodyNode) || bodyNode is null ||
                    !supportedBodyNodes.Contains(bodyNode.Type) &&
                    !(definition.Nodes[region.LoopNodeId].Type == NodeTypes.ForEach &&
                        bodyNode.Type is NodeTypes.Condition or NodeTypes.BooleanBranch or NodeTypes.Break))
                    error("loop.body.node", $"nodes.{bodyNodeId}",
                        "A bounded Loop body may contain supported processing nodes and nested Loops.");
        }

        // A body Sequence barrier returns once per output; every joined return is a feedback edge removed for the DAG analysis.
        var feedbackConnections = topology.Regions
            .SelectMany(region => region.SequenceBarrier?.ReturnConnectionIds ?? [region.FeedbackConnectionId])
            .ToImmutableHashSet(StringComparer.Ordinal);
        var returnPinPaths = feedbackConnections.Select(connectionId => execution[connectionId])
            .Select(edge => $"nodes.{edge.Source.NodeId}.outputs.{edge.Source.PortId}")
            .ToHashSet(StringComparer.Ordinal);
        void CheckAcyclicRemainder(string code, string path, string message)
        {
            // Proven feedback edges are removed only for DAG analysis. Their
            // source pins remain required by the original graph contract.
            if (code == "graph.degree" && returnPinPaths.Contains(path)) return;
            error(code, path, message);
        }
        var acyclicExecution = execution.RemoveRange(feedbackConnections);
        ValidateExplicitBranchGraph(definition with { ExecutionConnections = acyclicExecution }, CheckAcyclicRemainder,
            allowBooleanTopology: true, allowGraphFunctions: true, allowAgentNodes: true,
            allowConfigurableParallel: true, allowFiniteNumbers: true);
        if (loops.Length == 1 && hasParallel)
            ValidateConfigurableParallelGraph(definition, error, allowBranchLocalRouting: true);
    }

    private static void ValidateUnifiedDataLoopGraph(WorkflowDefinition definition, Action<string, string, string> error)
    {
        var topology = LoopDataTopologyAnalyzer.Analyze(definition);
        if (topology is null)
        {
            error("loop.data-topology", "connections", "A data-carried loop requires one bounded body path with one initial input and one return value.");
            return;
        }

        var allowedNodes = new HashSet<string>(StringComparer.Ordinal)
        {
            NodeTypes.Input, NodeTypes.Output, NodeTypes.Loop, NodeTypes.LoopBody,
            NodeTypes.Uppercase, NodeTypes.Reverse
        };
        foreach (var (id, node) in definition.Nodes)
            if (node is null || !allowedNodes.Contains(node.Type))
                error("loop.data-node", $"nodes.{id}", "Data-carried loops currently support only Input, Output, one Loop, one LoopBody, and pure uppercase/reverse transforms.");

        var inputs = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.Input).ToArray();
        var outputs = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.Output).ToArray();
        if (inputs.Length != 1 || outputs.Length != 1 || inputs[0].Key != definition.EntryNodeId)
        {
            error("workflow.terminals", "nodes", "A data-carried loop requires one Input entry and one Output node.");
            return;
        }

        var loopIncoming = definition.Connections.Values.Count(edge => edge?.Target == new PortReference(topology.LoopNodeId, "in"));
        if (loopIncoming != 2)
            error("loop.input", $"nodes.{topology.LoopNodeId}.in", "The loop requires one initial value and one body-return value.");

        var feedbackExecution = new HashSet<(PortReference Source, PortReference Target)>
        {
            (new(inputs[0].Key, "then"), new(topology.LoopNodeId, "execute")),
            (new(topology.LoopNodeId, "body"), new(topology.BodyAnchorNodeId, "execute")),
            (new(topology.BodyAnchorNodeId, "then"), new(topology.LoopNodeId, "feedback")),
            (new(topology.LoopNodeId, "done"), new(outputs[0].Key, "execute"))
        };
        var legacyExecution = new HashSet<(PortReference Source, PortReference Target)>(feedbackExecution)
        {
            (new(topology.BodyAnchorNodeId, "then"), new(topology.LoopNodeId, "execute"))
        };
        legacyExecution.Remove((new(topology.BodyAnchorNodeId, "then"), new(topology.LoopNodeId, "feedback")));
        var execution = definition.ExecutionConnections;
        if (execution is null ||
            !(execution.Count == feedbackExecution.Count && execution.Values.Where(edge => edge is not null)
                  .Select(edge => (edge.Source, edge.Target)).ToHashSet().SetEquals(feedbackExecution) ||
              execution.Count == legacyExecution.Count && execution.Values.Where(edge => edge is not null)
                  .Select(edge => (edge.Source, edge.Target)).ToHashSet().SetEquals(legacyExecution)))
        {
            error("loop.execution-topology", "executionConnections", "A data-carried loop requires explicit Input-to-Loop, Loop-to-Body, Body-to-Loop, and Loop-to-Output execution wires.");
            return;
        }

        var loopBackConnectionId = ValidateLoopRegion(definition,
            new Dictionary<string, int>(StringComparer.Ordinal) { [topology.LoopNodeId] = loopIncoming }, error);
        if (loopBackConnectionId != topology.BodyReturnConnectionId) return;

        var bodyReturnExecution = execution.Single(edge => edge.Value.Source == new PortReference(topology.BodyAnchorNodeId, "then"));
        var returnPinPath = $"nodes.{bodyReturnExecution.Value.Source.NodeId}.outputs.{bodyReturnExecution.Value.Source.PortId}";
        void CheckLoopRemainder(string code, string path, string message)
        {
            if (code == "graph.degree" && path == returnPinPath) return;
            error(code, path, message);
        }

        ValidateExplicitBranchGraph(definition with
        {
            ExecutionConnections = execution.Remove(bodyReturnExecution.Key)
        }, CheckLoopRemainder, allowBooleanTopology: true, allowGraphFunctions: true,
            allowAgentNodes: true, allowFiniteNumbers: true, loopDataReturnConnectionId: loopBackConnectionId);
    }

    private static void ValidateUnifiedSequenceGraph(WorkflowDefinition definition, Action<string, string, string> error)
    {
        ValidateExplicitBranchGraph(definition, error, allowBooleanTopology: true,
            allowGraphFunctions: true, allowAgentNodes: true, allowFiniteNumbers: true);
        if (definition.Nodes.Values.Any(node => node?.Type is NodeTypes.Condition or NodeTypes.BooleanBranch))
        {
            var topology = SequenceBranchTopologyAnalyzer.Analyze(definition);
            foreach (var issue in topology.Issues)
                error(issue.Code, issue.Path, issue.Message);

            var supportedPathNodes = new HashSet<string>(StringComparer.Ordinal)
            {
                NodeTypes.Input, NodeTypes.Sequence, NodeTypes.Output, NodeTypes.Condition,
                NodeTypes.BooleanBranch, NodeTypes.Merge, NodeTypes.Agent, NodeTypes.McpTool,
                NodeTypes.SequenceUppercase, NodeTypes.SequenceReverse, NodeTypes.WorkflowInterfaceCall,
                // Decision 0081 (2026-12-03): a Wait on a Sequence output path; the Sequence then runs its outputs one at a time.
                NodeTypes.Wait
            };
            foreach (var (nodeId, node) in definition.Nodes)
                if (node is not null &&
                    (WorkflowPorts.ExplicitExecutionInputs(node).Length > 0 || WorkflowPorts.ExplicitExecutionOutputs(node).Length > 0) &&
                    !supportedPathNodes.Contains(node.Type))
                    error("sequence.path.node", $"nodes.{nodeId}", "A branchable Sequence path contains an unsupported execution node.");
            return;
        }

        var sequences = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.Sequence).ToArray();
        var outputs = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.Output).ToArray();
        if (sequences.Length != 1 || outputs.Length != 1 || definition.ExecutionConnections is not { } execution)
        {
            error("sequence.count", "nodes", "Sequence requires one ordered dispatch node and one Output barrier.");
            return;
        }
        var sequence = sequences[0];
        var configuration = sequence.Value.Sequence;
        if (configuration is null || configuration.Outputs.IsDefault ||
            configuration.Outputs.Length is < SequenceOutputLimits.MinimumOutputs or > SequenceOutputLimits.MaximumOutputs ||
            configuration.Outputs.Any(output => output is null || !SequenceOutputLimits.IsValidId(output.Id) ||
                string.IsNullOrWhiteSpace(output.Label) || output.Label.Length > SequenceOutputLimits.MaximumLabelLength) ||
            configuration.Outputs.Select(output => output.Id).Distinct(StringComparer.Ordinal).Count() != configuration.Outputs.Length)
        {
            error("sequence.configuration", $"nodes.{sequence.Key}.sequence", "Declare bounded, uniquely identified ordered Sequence outputs with labels.");
            return;
        }
        var entryEdges = execution.Values.Where(edge => edge?.Source.NodeId == definition.EntryNodeId).ToArray();
        if (entryEdges.Length != 1 || entryEdges[0].Target != new PortReference(sequence.Key, "execute"))
            error("sequence.entry", "executionConnections", "Input must activate the Sequence once.");
        var owned = new HashSet<string>(StringComparer.Ordinal) { definition.EntryNodeId, sequence.Key, outputs[0].Key };
        foreach (var output in configuration.Outputs)
        {
            var roots = execution.Values.Where(edge => edge?.Source == new PortReference(sequence.Key, SequenceOutputLimits.PinId(output.Id))).ToArray();
            if (roots.Length != 1) continue; // Required pin validation reports the missing/duplicate root.
            var current = roots[0].Target.NodeId;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (current != outputs[0].Key && visited.Add(current))
            {
                if (visited.Count > SequencePathTopologyAnalyzer.MaximumPathNodes || !owned.Add(current) ||
                    !definition.Nodes.TryGetValue(current, out var node) || node.Type is not
                        (NodeTypes.Agent or NodeTypes.McpTool or NodeTypes.SequenceUppercase or NodeTypes.SequenceReverse or NodeTypes.WorkflowInterfaceCall or NodeTypes.Wait))
                {
                    error("sequence.path.node", $"nodes.{current}", "Each Sequence output requires a bounded, disjoint linear processing path ending at Output.");
                    break;
                }
                if (execution.Values.Count(edge => edge?.Target.NodeId == current) != 1)
                    error("sequence.path.shared", $"nodes.{current}", "Sequence paths cannot share processing nodes.");
                var next = execution.Values.Where(edge => edge?.Source.NodeId == current).ToArray();
                if (next.Length != 1)
                {
                    error("sequence.path.linear", $"nodes.{current}", "Each path node requires one execution successor.");
                    break;
                }
                current = next[0].Target.NodeId;
            }
            if (current != outputs[0].Key)
                error("sequence.path.terminal", $"nodes.{sequence.Key}.outputs.{output.Id}", "The Sequence path must reach Output.");
        }
        if (definition.Nodes.Any(entry => WorkflowPorts.ExplicitExecutionInputs(entry.Value).Length > 0 && !owned.Contains(entry.Key)))
            error("sequence.path.unreachable", "nodes", "Every processing node must belong to one Sequence path.");
        if (execution.Values.Count(edge => edge?.Target.NodeId == outputs[0].Key) != configuration.Outputs.Length)
            error("sequence.path.barrier", $"nodes.{outputs[0].Key}", "Output requires one arrival from every ordered Sequence path.");
    }

    private static void ValidateMutableVariableGraph(WorkflowDefinition definition, Action<string, string, string> error)
    {
        if (definition.ExecutionConnections is null)
        {
            error("execution.missing", "executionConnections", "Schema 1.44 requires explicit execution connections.");
            return;
        }

        var supported = new HashSet<string>(StringComparer.Ordinal)
        {
            NodeTypes.Input, NodeTypes.Output, NodeTypes.VariableGet, NodeTypes.VariableSet,
            NodeTypes.StringConstant, NodeTypes.BooleanConstant, NodeTypes.IntegerConstant, NodeTypes.NumberConstant
        };
        foreach (var (id, node) in definition.Nodes)
            if (node is null || !supported.Contains(node.Type))
                error("execution.node.unsupported", $"nodes.{id}", "Schema 1.44 supports a linear Input/Set/Get/Output graph with scalar constants as data sources; parallel, loop, function, and child-workflow state is not yet supported.");

        var inputs = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.Input).Select(pair => pair.Key).ToArray();
        var outputs = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.Output).Select(pair => pair.Key).ToArray();
        if (inputs.Length != 1 || outputs.Length != 1 || inputs[0] != definition.EntryNodeId)
            error("workflow.terminals", "nodes", "A variable graph requires one input entry and one output node.");

        var dataIncoming = new Dictionary<(string Node, string Port), int>();
        var dataOutgoing = new Dictionary<string, int>(StringComparer.Ordinal);
        var executionIncoming = new Dictionary<string, int>(StringComparer.Ordinal);
        var executionOutgoing = new Dictionary<string, int>(StringComparer.Ordinal);
        var executionAdjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var seen = new HashSet<(string Kind, string Source, string SourcePort, string Target, string TargetPort)>();

        foreach (var (id, edge) in definition.Connections)
        {
            var path = $"connections.{id}";
            if (edge?.Source?.NodeId is not { } source || edge.Target?.NodeId is not { } target ||
                !definition.Nodes.TryGetValue(source, out var sourceNode) || !definition.Nodes.TryGetValue(target, out var targetNode) ||
                sourceNode is null || targetNode is null)
            {
                error("connection.reference", path, "Both data-edge endpoints must reference existing nodes and ports.");
                continue;
            }
            var sourcePort = WorkflowPorts.ExplicitDataOutputs(sourceNode).FirstOrDefault(port => port.Id == edge.Source.PortId);
            var targetPort = WorkflowPorts.ExplicitDataInputs(targetNode).FirstOrDefault(port => port.Id == edge.Target.PortId);
            if (edge.Kind != "data" || sourcePort is null || targetPort is null || !WorkflowDataTypeCatalog.AreCompatible(sourcePort.DataType, targetPort.DataType))
                error("connection.port", path, DataConnectionDiagnostic(edge, sourcePort, targetPort));
            if (!seen.Add(("data", source, edge.Source.PortId, target, edge.Target.PortId)))
                error("connection.duplicate", path, "Duplicate data edge.");
            dataIncoming[(target, edge.Target.PortId)] = dataIncoming.GetValueOrDefault((target, edge.Target.PortId)) + 1;
            dataOutgoing[source] = dataOutgoing.GetValueOrDefault(source) + 1;
            if (targetNode.Type is not (NodeTypes.VariableSet or NodeTypes.Output) || sourceNode.Type is not (NodeTypes.Input or NodeTypes.StringConstant or NodeTypes.BooleanConstant or NodeTypes.IntegerConstant or NodeTypes.NumberConstant or NodeTypes.VariableGet))
                error("variable.data-route", path, "Schema 1.44 data edges may only feed Set.value or Output.in from the input, a scalar constant, or Get.value.");
        }

        foreach (var (id, edge) in definition.ExecutionConnections)
        {
            var path = $"executionConnections.{id}";
            if (edge?.Source?.NodeId is not { } source || edge.Target?.NodeId is not { } target ||
                !definition.Nodes.TryGetValue(source, out var sourceNode) || !definition.Nodes.TryGetValue(target, out var targetNode) ||
                sourceNode is null || targetNode is null)
            {
                error("execution.reference", path, "Both execution-edge endpoints must reference existing nodes and ports.");
                continue;
            }
            if (edge.Kind != "execution" || !WorkflowPorts.ExplicitExecutionOutputs(sourceNode).Contains(edge.Source.PortId) ||
                !WorkflowPorts.ExplicitExecutionInputs(targetNode).Contains(edge.Target.PortId))
                error("execution.port", path, "Execution edges must connect declared variable-graph execution pins.");
            if (sourceNode.Type is not (NodeTypes.Input or NodeTypes.VariableGet or NodeTypes.VariableSet) ||
                targetNode.Type is not (NodeTypes.VariableGet or NodeTypes.VariableSet or NodeTypes.Output) || edge.Target.PortId != "execute")
                error("execution.target", path, "Schema 1.44 execution paths are linear and may only connect Input/Set/Get to Set/Get/Output.");
            if (!seen.Add(("execution", source, edge.Source.PortId, target, edge.Target.PortId)))
                error("execution.duplicate", path, "Duplicate execution edge.");
            executionIncoming[target] = executionIncoming.GetValueOrDefault(target) + 1;
            executionOutgoing[source] = executionOutgoing.GetValueOrDefault(source) + 1;
            if (!executionAdjacency.TryGetValue(source, out var next)) executionAdjacency[source] = next = [];
            next.Add(target);
        }

        foreach (var (id, node) in definition.Nodes)
        {
            if (node is null || !supported.Contains(node.Type)) continue;
            if (node.Type is NodeTypes.StringConstant or NodeTypes.BooleanConstant or NodeTypes.IntegerConstant or NodeTypes.NumberConstant)
            {
                if (dataOutgoing.GetValueOrDefault(id) != 1)
                    error("data.unused", $"nodes.{id}", "Every scalar constant in schema 1.44 must feed a Set value input.");
                continue;
            }
            var expectedInput = node.Type == NodeTypes.Input ? 0 : 1;
            var expectedOutput = node.Type == NodeTypes.Output ? 0 : 1;
            if (executionIncoming.GetValueOrDefault(id) != expectedInput || executionOutgoing.GetValueOrDefault(id) != expectedOutput)
                error("graph.degree", $"nodes.{id}", "Every variable-graph node must have one linear execution predecessor and successor, except Input and Output.");
            foreach (var port in WorkflowPorts.Explicit(node).Where(port => port.Direction == WorkflowPortDirection.Input && port.Kind == WorkflowPortKind.Data && port.Required))
                if (dataIncoming.GetValueOrDefault((id, port.Id)) != 1)
                    error("data.degree", $"nodes.{id}.inputs.{port.Id}", "Every required variable-graph data input must have exactly one compatible data edge.");
            if (node.Type == NodeTypes.Output && definition.Connections.Values.Count(edge => edge.Target.NodeId == id && edge.Target.PortId == "in") != 1)
                error("data.route", $"nodes.{id}", "Output must receive one data value.");
            if (node.Type == NodeTypes.Output && definition.Connections.Values.Any(edge => edge.Target.NodeId == id && definition.Nodes[edge.Source.NodeId].Type != NodeTypes.VariableGet))
                error("variable.output", $"nodes.{id}", "Schema 1.44 Output must read its value from a Get variable node.");
            if (node.Type == NodeTypes.VariableGet && dataOutgoing.GetValueOrDefault(id) != 1)
                error("data.unused", $"nodes.{id}", "Every Get variable output must feed the workflow Output.");
        }

        if (HasCycle(executionAdjacency, definition.Nodes.Keys))
            error("graph.cycle", "executionConnections", "Schema 1.44 execution routes must be acyclic.");
        var reached = new HashSet<string>(StringComparer.Ordinal);
        if (inputs.FirstOrDefault() is { } entry)
        {
            var pending = new Stack<string>([entry]);
            while (pending.TryPop(out var current))
            {
                if (!reached.Add(current)) continue;
                foreach (var next in executionAdjacency.GetValueOrDefault(current) ?? []) pending.Push(next);
            }
        }
        var executable = definition.Nodes.Where(pair => WorkflowPorts.ExplicitExecutionInputs(pair.Value).Length > 0 ||
            WorkflowPorts.ExplicitExecutionOutputs(pair.Value).Length > 0).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        if (executable.Any(id => !reached.Contains(id)))
            error("graph.unreachable", "executionConnections", "Every executable schema 1.44 node must be reachable from the input entry.");
    }

    private static void ValidateLoopVariableGraph(WorkflowDefinition definition, Action<string, string, string> error)
    {
        foreach (var issue in LoopVariableTopologyAnalyzer.Analyze(definition).Issues)
            error(issue.Code, issue.Path, issue.Message);

        var incoming = new Dictionary<(string Node, string Port), int>();
        var outgoing = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (id, edge) in definition.Connections)
        {
            var path = $"connections.{id}";
            if (edge?.Source?.NodeId is not { } source || edge.Target?.NodeId is not { } target ||
                !definition.Nodes.TryGetValue(source, out var sourceNode) || sourceNode is null ||
                !definition.Nodes.TryGetValue(target, out var targetNode) || targetNode is null)
                continue;

            var sourcePort = WorkflowPorts.Outputs(sourceNode).FirstOrDefault(port => port.Id == edge.Source.PortId);
            var targetPort = WorkflowPorts.Inputs(targetNode).FirstOrDefault(port => port.Id == edge.Target.PortId);
            if (edge.Kind != "data" || sourcePort is null || targetPort is null ||
                !WorkflowDataTypeCatalog.AreCompatible(sourcePort.DataType, targetPort.DataType))
                error("connection.port", path, DataConnectionDiagnostic(edge, sourcePort, targetPort));
            if (targetNode.Type is not (NodeTypes.VariableSet or NodeTypes.Output) ||
                sourceNode.Type is not (NodeTypes.Input or NodeTypes.StringConstant or NodeTypes.BooleanConstant or NodeTypes.IntegerConstant or NodeTypes.NumberConstant or NodeTypes.VariableGet))
                error("variable.data-route", path, "Loop-variable data edges may only feed Set.value or Output.in from Input, a scalar constant, or Get.value.");
            incoming[(target, edge.Target.PortId)] = incoming.GetValueOrDefault((target, edge.Target.PortId)) + 1;
            outgoing[source] = outgoing.GetValueOrDefault(source) + 1;
        }

        foreach (var (id, node) in definition.Nodes)
        {
            if (node is null) continue;
            if (node.Type == NodeTypes.VariableSet && incoming.GetValueOrDefault((id, "value")) != 1)
                error("data.degree", $"nodes.{id}.inputs.value", "Every Set node must receive exactly one value edge.");
            if (node.Type == NodeTypes.VariableGet && outgoing.GetValueOrDefault(id) != 1)
                error("data.unused", $"nodes.{id}", "Every Get node must feed exactly one Output data input.");
            if (node.Type == NodeTypes.Output && incoming.GetValueOrDefault((id, "in")) != 1)
                error("data.degree", $"nodes.{id}.inputs.in", "Output must receive exactly one value edge from Get.");
            if (node.Type is NodeTypes.StringConstant or NodeTypes.BooleanConstant or NodeTypes.IntegerConstant or NodeTypes.NumberConstant && outgoing.GetValueOrDefault(id) != 1)
                error("data.unused", $"nodes.{id}", "Every scalar constant must feed exactly one Set value input.");
        }
    }

    private static bool IsJsonObject(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 32 });
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void ValidateSequenceGraph(WorkflowDefinition definition, Action<string, string, string> error)
    {
        if (definition.ExecutionConnections is null)
        {
            error("execution.missing", "executionConnections", $"Schema {definition.SchemaVersion} requires explicit execution connections.");
            return;
        }

        if (definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph)
        {
            var controlTopology = SequenceWorkflowCallJsonControlTopology.Analyze(definition);
            foreach (var issue in controlTopology.Issues)
                error(issue.Code, issue.Path, issue.Message);
            return;
        }

        var isPathGraph = definition.SchemaVersion is WorkflowSchemaVersions.SequencePathGraph or WorkflowSchemaVersions.SequenceAgentPathGraph or WorkflowSchemaVersions.SequenceTransformPathGraph or WorkflowSchemaVersions.SequenceReversePathGraph or WorkflowSchemaVersions.SequenceTransformChainGraph or WorkflowSchemaVersions.SequenceWorkflowCallGraph or WorkflowSchemaVersions.SequenceWorkflowCallTransformGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonChainGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph or WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph;
        var isWorkflowCallJsonComposition = definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph &&
            SequenceWorkflowCallJsonTopology.IsJsonCompositionGraph(definition);
        var isWorkflowCallJsonChainComposition = definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonChainGraph;
        var isWorkflowCallJsonMergeGraph = definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonMergeGraph;
        var isWorkflowCallJsonArrayGraph = definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonArrayGraph;
        var isWorkflowCallJsonControlGraph = definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonControlGraph;
        var isAgentPathGraph = definition.SchemaVersion is WorkflowSchemaVersions.SequenceAgentPathGraph or WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph ||
            definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph && !isWorkflowCallJsonComposition;
        var isTransformPathGraph = definition.SchemaVersion is WorkflowSchemaVersions.SequenceTransformPathGraph or WorkflowSchemaVersions.SequenceReversePathGraph or WorkflowSchemaVersions.SequenceTransformChainGraph;
        var isTransformChainGraph = definition.SchemaVersion == WorkflowSchemaVersions.SequenceTransformChainGraph;
        var isWorkflowCallGraph = definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallGraph;
        var isWorkflowCallTransformGraph = definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallTransformGraph;
        var isWorkflowCallAgentGraph = definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallAgentGraph;
        var isWorkflowCallJsonGraph = definition.SchemaVersion == WorkflowSchemaVersions.SequenceWorkflowCallJsonGraph;
        var supported = new HashSet<string>(StringComparer.Ordinal) { NodeTypes.Input, NodeTypes.Sequence, NodeTypes.Output };
        if (isPathGraph) supported.Add(NodeTypes.McpTool);
        if (isAgentPathGraph) supported.Add(NodeTypes.Agent);
        if (isWorkflowCallGraph) supported.Add(NodeTypes.WorkflowCall);
        if (isWorkflowCallTransformGraph)
        {
            supported.Add(NodeTypes.WorkflowCall);
            supported.Add(NodeTypes.SequenceUppercase);
            supported.Add(NodeTypes.SequenceReverse);
        }
        if (isWorkflowCallAgentGraph || isWorkflowCallJsonGraph && !isWorkflowCallJsonComposition)
        {
            supported.Add(NodeTypes.WorkflowCall);
            supported.Add(NodeTypes.SequenceUppercase);
            supported.Add(NodeTypes.SequenceReverse);
        }
        if ((isWorkflowCallJsonGraph && isWorkflowCallJsonComposition) || isWorkflowCallJsonChainComposition || isWorkflowCallJsonMergeGraph)
        {
            supported.Add(NodeTypes.WorkflowCall);
            supported.Add(NodeTypes.JsonSelectString);
            supported.Add(NodeTypes.JsonProject);
            if (isWorkflowCallJsonMergeGraph)
                supported.Add(NodeTypes.JsonMerge);
        }
        if (isWorkflowCallJsonArrayGraph || isWorkflowCallJsonControlGraph)
        {
            supported.Add(NodeTypes.WorkflowCall);
            supported.Add(NodeTypes.JsonSelectString);
            supported.Add(NodeTypes.JsonProject);
            supported.Add(NodeTypes.JsonMerge);
            supported.Add(NodeTypes.JsonToArray);
            supported.Add(NodeTypes.ArrayLength);
        }
        if (isWorkflowCallJsonControlGraph)
        {
            supported.Add(NodeTypes.IntegerEquals);
            supported.Add(NodeTypes.IntegerConstant);
            supported.Add(NodeTypes.BooleanBranch);
            supported.Add(NodeTypes.Terminate);
        }
        if (isTransformPathGraph)
        {
            // Schema 1.48 is additive: existing uppercase paths remain valid while
            // the new reverse step is available to newly authored paths.
            supported.Add(NodeTypes.SequenceUppercase);
            supported.Add(NodeTypes.SequenceReverse);
        }
        foreach (var (id, node) in definition.Nodes)
            if (node is null || !supported.Contains(node.Type))
                error("execution.node.unsupported", $"nodes.{id}", isPathGraph
                    ? isAgentPathGraph
                                ? "Schema 1.46 supports input, Sequence, direct MCP tool, terminal plain-text Agent, and output nodes; paths are linear and disjoint."
                        : isTransformPathGraph
                            ? isTransformChainGraph
                                ? "Schema 1.49 supports input, Sequence, direct MCP tool, at most one uppercase and one reverse deterministic text step, and output nodes; paths are linear and disjoint."
                                : "Schema 1.47/1.48 supports input, Sequence, direct MCP tool, one terminal deterministic text step, and output nodes; paths are linear and disjoint."
                                : isWorkflowCallTransformGraph
                                    ? "Schema 1.51 supports input, Sequence, direct MCP nodes, one pinned string WorkflowCall, one terminal deterministic text step, and output nodes; paths are linear and disjoint."
                                : isWorkflowCallAgentGraph
                                    ? "Schema 1.52 supports input, Sequence, direct MCP nodes, one pinned string WorkflowCall, and one terminal plain-text Agent or deterministic text step; paths are linear and disjoint."
                                : isWorkflowCallJsonMergeGraph
                                    ? "Schema 1.55 supports input, Sequence, direct MCP nodes, one pinned JSON WorkflowCall, one projection, and one bounded object merge; paths are linear and disjoint while the data graph has one explicit fan-out/fan-in."
                                : isWorkflowCallJsonChainComposition
                                    ? "Schema 1.54 supports input, Sequence, direct MCP nodes, one pinned JSON WorkflowCall, and up to two linear JSON composition nodes; paths are linear and disjoint."
                                : isWorkflowCallJsonGraph
                                    ? "Schema 1.53 supports input, Sequence, direct MCP nodes, one pinned JSON WorkflowCall, one JSON selector/project, and output nodes; paths are linear and disjoint."
                                : isWorkflowCallGraph
                                    ? "Schema 1.50 supports input, Sequence, direct MCP tool, one terminal pinned string WorkflowCall, and output nodes; paths are linear and disjoint."
                                    : "Schema 1.43 supports input, Sequence, direct MCP tool, and output nodes; paths are linear and disjoint."
                    : "Schema 1.38 supports input, Sequence, and output nodes.");

        var sequenceNodes = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.Sequence).ToArray();
        if (sequenceNodes.Length != 1)
            error("sequence.count", "nodes", "A Sequence graph requires exactly one Sequence node.");

        foreach (var (id, node) in definition.Nodes)
        {
            if (node is null) continue;
            if (node.Type == NodeTypes.Sequence)
            {
                var outputs = node.Sequence?.Outputs ?? [];
                if (node.Sequence is null || outputs.IsDefault || outputs.Length is < SequenceOutputLimits.MinimumOutputs or > SequenceOutputLimits.MaximumOutputs ||
                    outputs.Any(output => output is null || !SequenceOutputLimits.IsValidId(output.Id) || string.IsNullOrWhiteSpace(output.Label) || output.Label.Length > SequenceOutputLimits.MaximumLabelLength) ||
                    outputs.Select(output => output.Id).Distinct(StringComparer.Ordinal).Count() != outputs.Length)
                    error("sequence.configuration", $"nodes.{id}.sequence", $"A Sequence requires {SequenceOutputLimits.MinimumOutputs}–{SequenceOutputLimits.MaximumOutputs} uniquely identified outputs with labels.");
            }
            else if (node.Sequence is not null)
                error("sequence.unexpected", $"nodes.{id}.sequence", "Only Sequence nodes may declare ordered outputs.");
        }

        var input = definition.Nodes.SingleOrDefault(pair => pair.Value?.Type == NodeTypes.Input).Key;
        var sequence = sequenceNodes.SingleOrDefault().Key;
        var output = definition.Nodes.SingleOrDefault(pair => pair.Value?.Type == NodeTypes.Output).Key;
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(sequence) || string.IsNullOrWhiteSpace(output) || input != definition.EntryNodeId)
            error("workflow.terminals", "nodes", "A Sequence graph requires one input entry, one Sequence node, and one output node.");

        var incoming = new Dictionary<(string Node, string Port), int>();
        var outgoing = new Dictionary<(string Node, string Port), int>();
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, edge) in definition.ExecutionConnections)
        {
            var path = $"executionConnections.{id}";
            if (edge?.Source?.NodeId is not { } source || edge.Target?.NodeId is not { } target ||
                !definition.Nodes.TryGetValue(source, out var sourceNode) || !definition.Nodes.TryGetValue(target, out var targetNode) ||
                sourceNode is null || targetNode is null)
            {
                error("execution.reference", path, "Both execution-edge endpoints must reference existing nodes and ports.");
                continue;
            }
            string sourceId = source;
            string targetId = target;
            var validPorts = edge.Kind == "execution" && WorkflowPorts.ExplicitExecutionOutputs(sourceNode).Contains(edge.Source.PortId) &&
                WorkflowPorts.ExplicitExecutionInputs(targetNode).Contains(edge.Target.PortId);
            var sequenceOutput = sourceNode.Type == NodeTypes.Sequence &&
                sourceNode.Sequence?.Outputs.Any(candidate => SequenceOutputLimits.PinId(candidate.Id) == edge.Source.PortId) == true;
            var validRoute = sourceId == input && targetId == sequence && edge.Source.PortId == "then" && edge.Target.PortId == "execute" ||
                sequenceOutput && targetId != input && targetId != sequence && edge.Target.PortId == "execute" &&
                (isPathGraph || targetId == output) ||
                isPathGraph && sourceId != input && sourceId != sequence && targetId != input && targetId != sequence &&
                edge.Target.PortId == "execute";
            if (!validPorts) error("execution.port", path, "Execution edges must connect declared Sequence execution ports.");
            if (!validRoute) error("execution.target", path, isPathGraph
                        ? $"Schema {(isAgentPathGraph ? "1.46" : isTransformPathGraph ? "1.47/1.48" : "1.43")} routes each ordered Sequence output through a bounded linear path to the output node."
                : "Schema 1.38 routes input to Sequence and each ordered Sequence output to the output node.");
            incoming[(targetId, edge.Target.PortId)] = incoming.GetValueOrDefault((targetId, edge.Target.PortId)) + 1;
            outgoing[(sourceId, edge.Source.PortId)] = outgoing.GetValueOrDefault((sourceId, edge.Source.PortId)) + 1;
            if (!adjacency.TryGetValue(sourceId, out var next)) adjacency[sourceId] = next = [];
            next.Add(targetId);
        }

        if (input is not null && definition.Nodes.TryGetValue(input, out var inputNode) &&
            outgoing.GetValueOrDefault((input, "then")) != 1)
            error("graph.degree", $"nodes.{input}", "Input must activate Sequence exactly once.");
        if (sequence is not null && definition.Nodes.TryGetValue(sequence, out var sequenceNode))
        {
            if (incoming.GetValueOrDefault((sequence, "execute")) != 1)
                error("graph.degree", $"nodes.{sequence}", "Sequence requires exactly one execution input.");
            foreach (var pin in WorkflowPorts.ExplicitExecutionOutputs(sequenceNode))
                if (outgoing.GetValueOrDefault((sequence, pin)) != 1)
                    error("graph.degree", $"nodes.{sequence}.outputs.{pin}", "Every Sequence output must connect exactly once.");
        }
        if (output is not null && incoming.GetValueOrDefault((output, "execute")) != sequenceNodes.FirstOrDefault().Value?.Sequence?.Outputs.Length)
            error("graph.degree", $"nodes.{output}", "Output must receive one activation from every Sequence output.");

        if (isPathGraph && sequence is not null && output is not null)
        {
            var sequenceOutputs = sequenceNodes.SingleOrDefault().Value?.Sequence?.Outputs ?? [];
            var sequenceOutputIds = sequenceOutputs.Select(candidate => candidate.Id).ToArray();
            string SequenceOutputName(string outputId) => sequenceOutputs.FirstOrDefault(candidate => candidate.Id == outputId) is { } descriptor
                ? $"'{descriptor.Label}' ({SequenceOutputLimits.PinId(outputId)})"
                : SequenceOutputLimits.PinId(outputId);
            var outputRoots = new HashSet<string>(StringComparer.Ordinal);
            var ownedNodes = new HashSet<string>(StringComparer.Ordinal) { input!, sequence!, output };
            var pathOwners = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var outputId in sequenceOutputIds)
            {
                var rootEdges = definition.ExecutionConnections.Values.Where(edge => edge.Source.NodeId == sequence &&
                    edge.Source.PortId == SequenceOutputLimits.PinId(outputId)).ToArray();
                if (rootEdges.Length == 0)
                {
                    error("sequence.path.root", $"nodes.{sequence}.sequence.outputs.{outputId}",
                            $"Sequence output {SequenceOutputName(outputId)} has no downstream path. Connect it to a bounded direct-MCP path ending at the workflow Output, optionally with one terminal plain-text Agent in schema 1.46 or one terminal deterministic text step in schema 1.47/1.48.");
                    continue;
                }
                if (rootEdges.Length > 1)
                {
                    error("sequence.path.duplicate", $"nodes.{sequence}.sequence.outputs.{outputId}",
                        $"Sequence output {SequenceOutputName(outputId)} starts {rootEdges.Length} downstream paths; connect exactly one path.");
                    continue;
                }
                var current = rootEdges[0].Target.NodeId;
                var pathStart = current;
                var visited = new HashSet<string>(StringComparer.Ordinal);
                var pathLength = 0;
                var agentCount = 0;
                var transformCount = 0;
                var sawUppercase = false;
                var sawReverse = false;
                var transformStarted = false;
                while (current != output && visited.Add(current))
                {
                    pathLength++;
                    if (pathLength > 16)
                    {
                        error("sequence.path.limit", $"nodes.{sequence}.sequence.outputs.{outputId}",
                            $"Sequence output {SequenceOutputName(outputId)} exceeds the 16-node downstream path limit.");
                        break;
                    }
                    if (!definition.Nodes.TryGetValue(current, out var currentNode) || currentNode is null)
                        break;
                    if (currentNode.Type is not (NodeTypes.McpTool or NodeTypes.Agent or NodeTypes.SequenceUppercase or NodeTypes.SequenceReverse or NodeTypes.WorkflowCall))
                        error("sequence.path.node", $"nodes.{current}",
                            isAgentPathGraph
                                ? $"Sequence output {SequenceOutputName(outputId)} reaches '{current}', which is neither a direct MCP tool nor a terminal plain-text Agent."
                                : isTransformPathGraph
                                    ? $"Sequence output {SequenceOutputName(outputId)} reaches '{current}', which is not a direct MCP tool or the terminal deterministic text step allowed by schema 1.47/1.48."
                                    : isWorkflowCallGraph
                                        ? $"Sequence output {SequenceOutputName(outputId)} reaches '{current}', which is not a direct MCP tool or terminal WorkflowCall."
                                        : $"Sequence output {SequenceOutputName(outputId)} reaches '{current}', which is not a direct MCP tool. Schema 1.43 paths may contain only direct MCP tool nodes before the workflow Output.");
                    if (isAgentPathGraph && currentNode.Type == NodeTypes.Agent)
                    {
                        agentCount++;
                        ValidateSequenceAgentLimits(currentNode, current, SequenceOutputName(outputId), error);
                    }
                    if (isAgentPathGraph && currentNode.Type == NodeTypes.Agent && current != pathStart && agentCount > 1)
                        error("sequence.agent.position", $"nodes.{current}", "A bounded path may contain only one terminal Agent after its direct MCP tools.");
                    if (current != output && !ownedNodes.Add(current))
                    {
                        var owner = pathOwners.GetValueOrDefault(current);
                        var ownerText = owner is null ? "another Sequence path" : $"Sequence output {SequenceOutputName(owner)}";
                        error("sequence.path.shared", $"nodes.{current}",
                            $"Sequence output {SequenceOutputName(outputId)} shares '{current}' with {ownerText}; each path must remain disjoint.");
                    }
                    else if (current != output)
                        pathOwners[current] = outputId;
                    var isTransform = currentNode.Type is (NodeTypes.SequenceUppercase or NodeTypes.SequenceReverse);
                    if (isTransformPathGraph && !isTransformChainGraph && isTransform && current != output)
                    {
                        var transformSuccessors = definition.ExecutionConnections.Values.Count(edge => edge.Source.NodeId == current);
                        if (transformSuccessors != 1)
                            error("sequence.transform.position", $"nodes.{current}", "The schema 1.47/1.48 deterministic text step must be the terminal node on its path.");
                    }
                    if (isTransformChainGraph && isTransform)
                    {
                        transformStarted = true;
                        transformCount++;
                        if (transformCount > 2)
                            error("sequence.transform.limit", $"nodes.{current}", "Schema 1.49 permits at most one uppercase and one reverse step per Sequence path.");
                        if (currentNode.Type == NodeTypes.SequenceUppercase && !sawUppercase) sawUppercase = true;
                        else if (currentNode.Type == NodeTypes.SequenceUppercase)
                            error("sequence.transform.duplicate", $"nodes.{current}", "Schema 1.49 permits at most one uppercase step per Sequence path.");
                        if (currentNode.Type == NodeTypes.SequenceReverse && !sawReverse) sawReverse = true;
                        else if (currentNode.Type == NodeTypes.SequenceReverse)
                            error("sequence.transform.duplicate", $"nodes.{current}", "Schema 1.49 permits at most one reverse step per Sequence path.");
                    }
                    if (isTransformChainGraph && currentNode.Type == NodeTypes.McpTool && transformStarted)
                        error("sequence.transform.order", $"nodes.{current}", "Schema 1.49 requires all direct MCP nodes to precede deterministic text steps.");
                    var nextEdges = definition.ExecutionConnections.Values.Where(edge => edge.Source.NodeId == current).ToArray();
                    if (nextEdges.Length != 1)
                    {
                        error("sequence.path.linear", $"nodes.{current}",
                            $"Sequence output {SequenceOutputName(outputId)} reaches '{current}' with {nextEdges.Length} execution successors; each path node must have exactly one successor.");
                        break;
                    }
                    if (currentNode.Type == NodeTypes.McpTool && nextEdges[0].Source.PortId != "then" ||
                        currentNode.Type == NodeTypes.Agent && nextEdges[0].Source.PortId != "out" ||
                        currentNode.Type is (NodeTypes.SequenceUppercase or NodeTypes.SequenceReverse) && nextEdges[0].Source.PortId != "then" ||
                        currentNode.Type == NodeTypes.WorkflowCall && nextEdges[0].Source.PortId != "out")
                        error("sequence.path.port", $"nodes.{current}", "Direct MCP paths must leave through 'then' and Agent paths must leave through 'out'.");
                    if (isTransformChainGraph && isTransform)
                    {
                        var nextNodeId = nextEdges[0].Target.NodeId;
                        var nextIsTransform = definition.Nodes.TryGetValue(nextNodeId, out var nextNode) &&
                            nextNode?.Type is (NodeTypes.SequenceUppercase or NodeTypes.SequenceReverse);
                        if (nextNodeId != output && !nextIsTransform)
                            error("sequence.transform.position", $"nodes.{current}", "Schema 1.49 transform steps may only be followed by the other deterministic text step or Output.");
                    }
                    if (isAgentPathGraph && currentNode.Type == NodeTypes.Agent && nextEdges[0].Target.NodeId != output)
                        error("sequence.agent.terminal", $"nodes.{current}", "A terminal Agent must connect directly to the workflow Output.");
                    if (isWorkflowCallGraph && currentNode.Type == NodeTypes.WorkflowCall && nextEdges[0].Target.NodeId != output)
                        error("sequence.call.terminal", $"nodes.{current}", "A terminal WorkflowCall must connect directly to the workflow Output.");
                    current = nextEdges[0].Target.NodeId;
                }
                if (current != output)
                    error("sequence.path.terminal", $"nodes.{sequence}.sequence.outputs.{outputId}",
                        $"Sequence output {SequenceOutputName(outputId)} does not reach the workflow Output without a cycle or incomplete path.");
                else if (!outputRoots.Add(outputId))
                    error("sequence.path.duplicate", $"nodes.{sequence}.sequence.outputs.{outputId}",
                        $"Sequence output {SequenceOutputName(outputId)} defines more than one downstream path.");
            }
            if ((isWorkflowCallJsonGraph && isWorkflowCallJsonComposition) || isWorkflowCallJsonChainComposition || isWorkflowCallJsonMergeGraph || isWorkflowCallJsonArrayGraph)
                foreach (var jsonNode in definition.Nodes.Where(entry => entry.Value?.Type is NodeTypes.JsonSelectString or NodeTypes.JsonProject))
                    ownedNodes.Add(jsonNode.Key);
            if (isWorkflowCallJsonMergeGraph || isWorkflowCallJsonArrayGraph)
                foreach (var mergeNode in definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.JsonMerge))
                    ownedNodes.Add(mergeNode.Key);
            if (isWorkflowCallJsonArrayGraph)
                foreach (var arrayNode in definition.Nodes.Where(entry => entry.Value?.Type is NodeTypes.JsonToArray or NodeTypes.ArrayLength))
                    ownedNodes.Add(arrayNode.Key);
            if (ownedNodes.Count != definition.Nodes.Count)
                error("graph.unreachable", "nodes", "Every node must belong to the input, Sequence, output, or one disjoint Sequence path.");
        }

        var reached = new HashSet<string>(StringComparer.Ordinal);
        if (input is not null) { var pending = new Stack<string>([input]); while (pending.TryPop(out var current)) { if (!reached.Add(current)) continue; foreach (var next in adjacency.GetValueOrDefault(current) ?? []) pending.Push(next); } }
        if ((isWorkflowCallJsonGraph && isWorkflowCallJsonComposition) || isWorkflowCallJsonChainComposition || isWorkflowCallJsonMergeGraph || isWorkflowCallJsonArrayGraph)
            foreach (var jsonNode in definition.Nodes.Where(entry => entry.Value?.Type is NodeTypes.JsonSelectString or NodeTypes.JsonProject))
                reached.Add(jsonNode.Key);
        if (isWorkflowCallJsonMergeGraph || isWorkflowCallJsonArrayGraph)
            foreach (var mergeNode in definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.JsonMerge))
                reached.Add(mergeNode.Key);
        if (isWorkflowCallJsonArrayGraph)
            foreach (var arrayNode in definition.Nodes.Where(entry => entry.Value?.Type is NodeTypes.JsonToArray or NodeTypes.ArrayLength))
                reached.Add(arrayNode.Key);
        if (reached.Count != definition.Nodes.Count)
            error("graph.unreachable", "nodes", "Every node must be reachable from the input entry.");

        if (isWorkflowCallJsonArrayGraph)
        {
            var arrayTopology = SequenceWorkflowCallJsonArrayTopology.Analyze(definition);
            foreach (var issue in arrayTopology.Issues)
                error(issue.Code, issue.Path, issue.Message);
        }
        else if (isWorkflowCallJsonGraph && isWorkflowCallJsonComposition)
        {
            var callJsonTopology = SequenceWorkflowCallJsonTopology.Analyze(definition);
            foreach (var issue in callJsonTopology.Issues)
                error(issue.Code, issue.Path, issue.Message);
        }
        else if (isWorkflowCallJsonMergeGraph)
        {
            var callJsonMergeTopology = SequenceWorkflowCallJsonMergeTopology.Analyze(definition);
            foreach (var issue in callJsonMergeTopology.Issues)
                error(issue.Code, issue.Path, issue.Message);
        }
        else if (isWorkflowCallJsonChainComposition)
        {
            var callJsonChainTopology = SequenceWorkflowCallJsonChainTopology.Analyze(definition);
            foreach (var issue in callJsonChainTopology.Issues)
                error(issue.Code, issue.Path, issue.Message);
        }
        else if (isWorkflowCallJsonGraph)
        {
            var callAgentTopology = SequenceWorkflowCallAgentTopology.Analyze(definition);
            foreach (var issue in callAgentTopology.Issues)
                error(issue.Code, issue.Path, issue.Message);
        }
        else if (isWorkflowCallTransformGraph)
        {
            var callTransformTopology = SequenceWorkflowCallTransformTopology.Analyze(definition);
            foreach (var issue in callTransformTopology.Issues)
                error(issue.Code, issue.Path, issue.Message);
        }
        else if (isWorkflowCallAgentGraph)
        {
            var callAgentTopology = SequenceWorkflowCallAgentTopology.Analyze(definition);
            foreach (var issue in callAgentTopology.Issues)
                error(issue.Code, issue.Path, issue.Message);
        }
        else
        {
            var callTopology = SequenceWorkflowCallTopology.Analyze(definition);
            foreach (var issue in callTopology.Issues)
                error(issue.Code, issue.Path, issue.Message);
        }
    }

    private static void ValidateSequenceAgentLimits(NodeDefinition node, string nodeId, string outputName,
        Action<string, string, string> error)
    {
        var agent = node.Agent;
        if (agent is null) return;
        if (agent.MaxTurns is < 1 or > AgentExecutionLimits.DefaultMaximumTurns || agent.MaxTotalTokens is not { } ||
            agent.MaxOutputTokensParameterId is not null || agent.MaxTotalTokensParameterId is not null ||
            agent.ReasoningEffortParameterId is not null)
            error("sequence.agent.limits", $"nodes.{nodeId}.agent", $"Sequence output {outputName} requires finite static Agent limits with at most {AgentExecutionLimits.DefaultMaximumTurns} model turns; parameter-bound limits are not allowed.");
        if (agent.RequireStructuredResult == true || agent.Tools.Length != 0 ||
            !agent.Skills.GetValueOrDefault().IsDefaultOrEmpty || !agent.Delegates.GetValueOrDefault().IsDefaultOrEmpty ||
            !agent.GraphFunctionTools.GetValueOrDefault().IsDefaultOrEmpty || !agent.Routes.GetValueOrDefault().IsDefaultOrEmpty)
            error("sequence.agent.restriction", $"nodes.{nodeId}.agent", $"Sequence output {outputName} requires one plain-text Agent with no tools, skills, delegates, graph-function tools, or routes.");
    }

    private static void ValidateDirectMcpGraph(WorkflowDefinition definition, Action<string, string, string> error)
    {
        var pinsGraph = WorkflowSchemaVersions.UsesDirectMcpPins(definition.SchemaVersion);
        if (definition.ExecutionConnections is null)
        {
            error("execution.missing", "executionConnections", $"Schema {definition.SchemaVersion} requires explicit execution connections.");
            return;
        }

        var supportedTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            NodeTypes.Input, NodeTypes.Output, NodeTypes.StringConstant, NodeTypes.TextConcat,
            NodeTypes.IntegerConstant, NodeTypes.BooleanConstant, NodeTypes.McpTool
        };
        if (definition.SchemaVersion is WorkflowSchemaVersions.NumberGraph or WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph)
        {
            supportedTypes.Add(NodeTypes.NumberConstant);
        }
        if (definition.SchemaVersion is WorkflowSchemaVersions.NumberPropagationGraph or WorkflowSchemaVersions.NumberArithmeticGraph)
        {
            supportedTypes.Add(NodeTypes.WorkflowValue);
        }
        if (definition.SchemaVersion == WorkflowSchemaVersions.NumberArithmeticGraph)
            supportedTypes.Add(NodeTypes.NumberAdd);
        foreach (var (id, node) in definition.Nodes)
            if (node is null || !supportedTypes.Contains(node.Type))
                error("execution.node.unsupported", $"nodes.{id}", $"Schema {definition.SchemaVersion} supports input, output, deterministic data nodes, and direct MCP tool nodes.");

        var input = definition.Nodes.SingleOrDefault(pair => pair.Value?.Type == NodeTypes.Input).Key;
        var output = definition.Nodes.SingleOrDefault(pair => pair.Value?.Type == NodeTypes.Output).Key;
        if (definition.Nodes.Count is < 2 or > 256 || definition.Connections.Count + definition.ExecutionConnections.Count > 510)
            error("graph.limit", "nodes", "An explicit graph requires 2–256 nodes and at most 510 total data and execution connections.");
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(output) || input != definition.EntryNodeId ||
            definition.Nodes.Count(node => node.Value?.Type == NodeTypes.Input) != 1 ||
            definition.Nodes.Count(node => node.Value?.Type == NodeTypes.Output) != 1)
            error("workflow.terminals", "nodes", "A direct MCP graph requires one configured input entry and one output node.");

        var seen = new HashSet<(string Kind, string Source, string SourcePort, string Target, string TargetPort)>();
        var dataIncoming = new Dictionary<(string Node, string Port), int>();
        var dataDependencies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, edge) in definition.Connections)
        {
            var path = $"connections.{id}";
            if (edge?.Source?.NodeId is not { } source || edge.Target?.NodeId is not { } target ||
                !definition.Nodes.TryGetValue(source, out var sourceNode) || !definition.Nodes.TryGetValue(target, out var targetNode) ||
                sourceNode is null || targetNode is null)
            {
                error("connection.reference", path, "Both data-edge endpoints must reference existing nodes and ports.");
                continue;
            }
            var sourcePort = WorkflowPorts.ExplicitDataOutputs(sourceNode).FirstOrDefault(port => port.Id == edge.Source.PortId);
            var targetPort = WorkflowPorts.ExplicitDataInputs(targetNode).FirstOrDefault(port => port.Id == edge.Target.PortId);
            if (edge.Kind != "data" || sourcePort is null || targetPort is null || !WorkflowDataTypeCatalog.AreCompatible(sourcePort.DataType, targetPort.DataType))
                error("connection.port", path, DataConnectionDiagnostic(edge, sourcePort, targetPort));
            if (!seen.Add(("data", source, edge.Source.PortId, target, edge.Target.PortId)))
                error("connection.duplicate", path, "Duplicate data edge.");
            dataIncoming[(target, edge.Target.PortId)] = dataIncoming.GetValueOrDefault((target, edge.Target.PortId)) + 1;
            if (!dataDependencies.TryGetValue(target, out var upstream)) dataDependencies[target] = upstream = [];
            upstream.Add(source);
        }

        var executionIncoming = new Dictionary<(string Node, string Port), int>();
        var executionOutgoing = new Dictionary<(string Node, string Port), int>();
        var executionAdjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, edge) in definition.ExecutionConnections)
        {
            var path = $"executionConnections.{id}";
            if (edge?.Source?.NodeId is not { } source || edge.Target?.NodeId is not { } target ||
                !definition.Nodes.TryGetValue(source, out var sourceNode) || !definition.Nodes.TryGetValue(target, out var targetNode) ||
                sourceNode is null || targetNode is null)
            {
                error("execution.reference", path, "Both execution-edge endpoints must reference existing nodes and ports.");
                continue;
            }
            var validPorts = edge.Kind == "execution" && WorkflowPorts.ExplicitExecutionOutputs(sourceNode).Contains(edge.Source.PortId) &&
                WorkflowPorts.ExplicitExecutionInputs(targetNode).Contains(edge.Target.PortId);
            var validRoute = sourceNode.Type is NodeTypes.Input or NodeTypes.McpTool && targetNode.Type is NodeTypes.McpTool or NodeTypes.Output;
            if (!validPorts) error("execution.port", path, "Execution edges must connect declared execution ports and cannot carry data.");
            if (!validRoute) error("execution.target", path, "Direct MCP execution routes must be a single acyclic input/tool/output path.");
            if (!seen.Add(("execution", source, edge.Source.PortId, target, edge.Target.PortId)))
                error("execution.duplicate", path, "Duplicate execution edge.");
            executionIncoming[(target, edge.Target.PortId)] = executionIncoming.GetValueOrDefault((target, edge.Target.PortId)) + 1;
            executionOutgoing[(source, edge.Source.PortId)] = executionOutgoing.GetValueOrDefault((source, edge.Source.PortId)) + 1;
            if (!executionAdjacency.TryGetValue(source, out var downstream)) executionAdjacency[source] = downstream = [];
            downstream.Add(target);
        }

        foreach (var (id, node) in definition.Nodes)
        {
            if (node is null) continue;
            if (pinsGraph && node.Type == NodeTypes.McpTool && node.McpInputPorts is null)
                error("mcp.input-ports", $"nodes.{id}.mcpInputPorts", "Schema 1.37 MCP nodes must persist their discovered top-level input pins.");
            var mcpArguments = ImmutableArray<WorkflowMcpArgumentDescriptor>.Empty;
            var hasResolvedMcpArguments = node.Type != NodeTypes.McpTool || node.McpInputPorts is null ||
                WorkflowNodeDescriptorResolver.TryResolveMcpArguments(node, out mcpArguments);
            if (!hasResolvedMcpArguments)
                error("mcp.input-ports", $"nodes.{id}.mcpInputPorts", "MCP input pins must match the resolved descriptor exactly.");
            var hasConfiguredMcpArguments = node.Type == NodeTypes.McpTool && node.McpArgumentsJson is not null;
            foreach (var port in WorkflowPorts.Explicit(node).Where(port => port.Direction == WorkflowPortDirection.Input && port.Kind == WorkflowPortKind.Data))
            {
                var count = dataIncoming.GetValueOrDefault((id, port.Id));
                if (pinsGraph && node.Type == NodeTypes.McpTool && hasResolvedMcpArguments &&
                    mcpArguments.FirstOrDefault(candidate => candidate.Port.Id == port.Id) is { } inputPort)
                {
                    if (port.Cardinality == WorkflowPortCardinality.AtMostOne && count > 1)
                        error("data.degree", $"nodes.{id}.inputs.{port.Id}", "Each MCP argument pin accepts at most one data edge.");
                    else if (count == 0 && inputPort.Port.Required && !HasStaticArgument(node.McpArgumentsJson, inputPort.Argument))
                        error("data.degree", $"nodes.{id}.inputs.{port.Id}", "Every required MCP argument must be connected or configured as a static argument.");
                }
                else if (node.Type == NodeTypes.McpTool && port.Id == "in" && hasConfiguredMcpArguments)
                {
                    if (port.Cardinality == WorkflowPortCardinality.AtMostOne && count > 1)
                        error("data.degree", $"nodes.{id}.inputs.{port.Id}", "A configured direct MCP tool accepts at most one optional connected input; configured arguments take precedence.");
                }
                else if (port.Required && port.Cardinality == WorkflowPortCardinality.ExactlyOne && count != 1)
                    error("data.degree", $"nodes.{id}.inputs.{port.Id}", "Every required data input must have exactly one compatible data edge.");
            }
            var executionInputs = WorkflowPorts.Explicit(node).Where(port => port.Direction == WorkflowPortDirection.Input && port.Kind == WorkflowPortKind.Execution).ToArray();
            var executionOutputs = WorkflowPorts.Explicit(node).Where(port => port.Direction == WorkflowPortDirection.Output && port.Kind == WorkflowPortKind.Execution).ToArray();
            var incoming = executionInputs.Sum(port => executionIncoming.GetValueOrDefault((id, port.Id)));
            if (node.Type == NodeTypes.Input && incoming != 0 || node.Type is NodeTypes.McpTool or NodeTypes.Output && incoming != 1)
                error("graph.degree", $"nodes.{id}", "Input has no execution input; MCP tools and output require one activation.");
            foreach (var port in executionOutputs)
                if (port.Required && port.Cardinality == WorkflowPortCardinality.ExactlyOne && executionOutgoing.GetValueOrDefault((id, port.Id)) != 1)
                    error("graph.degree", $"nodes.{id}.outputs.{port.Id}", "Every execution output pin must connect exactly once, except the output node which has none.");
            if ((node.Type is NodeTypes.Uppercase or NodeTypes.Reverse or NodeTypes.StringConstant or NodeTypes.TextConcat or NodeTypes.IntegerConstant or NodeTypes.BooleanConstant or NodeTypes.StringToInteger or NodeTypes.NumberConstant) &&
                !definition.Connections.Values.Any(edge => edge.Source.NodeId == id))
                error("data.unused", $"nodes.{id}", "Every pure data node must contribute to a tool input or output value.");
        }

        if (definition.ExecutionConnections.Count < 1 || input is null || output is null ||
            definition.ExecutionConnections.Count != definition.Nodes.Count(node => node.Value?.Type is NodeTypes.Input or NodeTypes.McpTool) ||
            definition.ExecutionConnections.Values.Any(edge => edge.Source.NodeId == output || edge.Target.NodeId == input))
            error("execution.path", "executionConnections", "Direct MCP execution must be one input-to-tool-to-output path.");

        var reached = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        if (input is not null) pending.Push(input);
        while (pending.TryPop(out var current))
        {
            if (!reached.Add(current)) continue;
            foreach (var next in executionAdjacency.GetValueOrDefault(current) ?? []) pending.Push(next);
        }
        if (reached.Count != definition.Nodes.Count(node => node.Value?.Type is NodeTypes.Input or NodeTypes.McpTool or NodeTypes.Output))
            error("graph.unreachable", "executionConnections", "Every executable node must be reachable from the input entry.");
        if (HasCycle(executionAdjacency, reached))
            error("graph.cycle", "executionConnections", "Direct MCP execution routes must be acyclic.");
        if (WorkflowGraph.TopologicalOrder(definition).Length != definition.Nodes.Count)
            error("data.cycle", "connections", "Pure data dependencies must be acyclic.");

        var reachedData = new HashSet<string>(StringComparer.Ordinal);
        if (output is not null) pending = new Stack<string>([output]);
        while (pending.TryPop(out var current))
        {
            if (!reachedData.Add(current)) continue;
            foreach (var dependency in dataDependencies.GetValueOrDefault(current) ?? []) pending.Push(dependency);
        }
        foreach (var (id, node) in definition.Nodes)
            if (node?.Type is (NodeTypes.Uppercase or NodeTypes.Reverse or NodeTypes.StringConstant or NodeTypes.TextConcat or NodeTypes.StringToInteger or NodeTypes.NumberConstant) && !reachedData.Contains(id))
                error("graph.unreachable", $"nodes.{id}", "Every pure data node must contribute to a tool input or output value.");
    }

    private static bool HasStaticArgument(string? arguments, McpInputPortDefinition argument)
    {
        if (arguments is null) return false;
        try
        {
            if (!WorkflowMcpInputPath.TryGetSegments(argument, out var path)) return false;
            var root = JsonNode.Parse(arguments);
            return root is JsonObject && WorkflowMcpInputPath.ContainsValue(root, path);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void ValidateExplicitGraph(WorkflowDefinition definition, Action<string, string, string> error)
    {
        if (definition.ExecutionConnections is null)
        {
            error("execution.missing", "executionConnections", "Schema 1.23 requires an explicit execution-connection collection.");
            return;
        }
        if (definition.Nodes.Count is < 2 or > 256 || definition.Connections.Count + definition.ExecutionConnections.Count > 510)
            error("graph.limit", "nodes", "An explicit graph requires 2–256 nodes and at most 510 total data and execution connections.");

        var supportedTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            NodeTypes.Input, NodeTypes.Output, NodeTypes.Uppercase, NodeTypes.Reverse,
            NodeTypes.StringConstant, NodeTypes.TextConcat
        };
        foreach (var (id, node) in definition.Nodes)
            if (node is null || !supportedTypes.Contains(node.Type))
                error("execution.node.unsupported", $"nodes.{id}", "Schema 1.23 currently supports input, output, deterministic string transforms, string constants, and pure text concatenation nodes.");

        var inputs = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.Input).Select(pair => pair.Key).ToArray();
        var outputs = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.Output).Select(pair => pair.Key).ToArray();
        if (inputs.Length != 1 || outputs.Length != 1 || inputs[0] != definition.EntryNodeId)
            error("workflow.terminals", "nodes", "An explicit graph requires one configured input entry and one output node.");

        var seen = new HashSet<(string Kind, string Source, string SourcePort, string Target, string TargetPort)>();
        var dataIncoming = new Dictionary<(string Node, string Port), int>();
        var dataOutgoing = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, edge) in definition.Connections)
        {
            var path = $"connections.{id}";
            if (string.IsNullOrWhiteSpace(id) || edge?.Source?.NodeId is not { } source || edge.Target?.NodeId is not { } target ||
                !definition.Nodes.TryGetValue(source, out var sourceNode) || !definition.Nodes.TryGetValue(target, out var targetNode) ||
                sourceNode is null || targetNode is null)
            {
                error("connection.reference", path, "Both data-edge endpoints must reference existing nodes and ports.");
                continue;
            }
            var sourcePort = WorkflowPorts.ExplicitDataOutputs(sourceNode).FirstOrDefault(port => port.Id == edge.Source.PortId);
            var targetPort = WorkflowPorts.ExplicitDataInputs(targetNode).FirstOrDefault(port => port.Id == edge.Target.PortId);
            if (edge.Kind != "data" || sourcePort is null || targetPort is null || !WorkflowDataTypeCatalog.AreCompatible(sourcePort.DataType, targetPort.DataType))
                error("connection.port", path, DataConnectionDiagnostic(edge, sourcePort, targetPort));
            if (!seen.Add(("data", source, edge.Source.PortId, target, edge.Target.PortId)))
                error("connection.duplicate", path, "Duplicate data edge.");
            dataIncoming[(target, edge.Target.PortId)] = dataIncoming.GetValueOrDefault((target, edge.Target.PortId)) + 1;
            if (!dataOutgoing.TryGetValue(target, out var upstream)) dataOutgoing[target] = upstream = [];
            upstream.Add(source);
        }

        var executionIncoming = new Dictionary<(string Node, string Port), int>();
        var executionOutgoing = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, edge) in definition.ExecutionConnections)
        {
            var path = $"executionConnections.{id}";
            if (string.IsNullOrWhiteSpace(id) || edge?.Source?.NodeId is not { } source || edge.Target?.NodeId is not { } target ||
                !definition.Nodes.TryGetValue(source, out var sourceNode) || !definition.Nodes.TryGetValue(target, out var targetNode) ||
                sourceNode is null || targetNode is null)
            {
                error("execution.reference", path, "Both execution-edge endpoints must reference existing nodes and ports.");
                continue;
            }
            var sourcePorts = WorkflowPorts.ExplicitExecutionOutputs(sourceNode);
            var targetPorts = WorkflowPorts.ExplicitExecutionInputs(targetNode);
            if (edge.Kind != "execution" || !sourcePorts.Contains(edge.Source.PortId) || !targetPorts.Contains(edge.Target.PortId))
                error("execution.port", path, "Execution edges must connect declared execution ports and cannot carry data.");
            if (!seen.Add(("execution", source, edge.Source.PortId, target, edge.Target.PortId)))
                error("execution.duplicate", path, "Duplicate execution edge.");
            executionIncoming[(target, edge.Target.PortId)] = executionIncoming.GetValueOrDefault((target, edge.Target.PortId)) + 1;
            if (!executionOutgoing.TryGetValue(source, out var downstream)) executionOutgoing[source] = downstream = [];
            downstream.Add(target);
        }

        foreach (var (id, node) in definition.Nodes)
        {
            if (node is null) continue;
            foreach (var port in WorkflowPorts.Explicit(node).Where(port => port.Direction == WorkflowPortDirection.Input && port.Kind == WorkflowPortKind.Data))
                if (port.Required && port.Cardinality == WorkflowPortCardinality.ExactlyOne && dataIncoming.GetValueOrDefault((id, port.Id)) != 1)
                    error("data.degree", $"nodes.{id}.inputs.{port.Id}", "Every required data input must have exactly one compatible data edge.");
            if (node.Type == NodeTypes.Input && executionIncoming.GetValueOrDefault((id, "execute")) != 0)
                error("execution.degree", $"nodes.{id}", "The input entry has no execution input.");
            if (node.Type == NodeTypes.Output && executionIncoming.GetValueOrDefault((id, "execute")) != 1)
                error("execution.degree", $"nodes.{id}", "The output node requires exactly one execution activation.");
            if (node.Type is NodeTypes.Input or NodeTypes.Uppercase or NodeTypes.Reverse or NodeTypes.StringConstant or NodeTypes.TextConcat or NodeTypes.StringToInteger)
                if (WorkflowPorts.ExplicitDataOutputs(node).Length != 0 &&
                    definition.Connections.Values.Count(edge => edge?.Source?.NodeId == id) == 0 && node.Type != NodeTypes.Input)
                    error("data.unused", $"nodes.{id}", "Every pure data node must contribute to the output value.");
            if (node.Type == NodeTypes.Input && executionOutgoing.GetValueOrDefault(id)?.Count != 1)
                error("execution.degree", $"nodes.{id}", "The input entry requires exactly one execution output connection.");
            if (node.Type == NodeTypes.Output && executionOutgoing.GetValueOrDefault(id)?.Count > 0)
                error("execution.degree", $"nodes.{id}", "The output node cannot have execution outputs.");
            if (node.Type is (NodeTypes.Uppercase or NodeTypes.Reverse or NodeTypes.StringConstant or NodeTypes.TextConcat or NodeTypes.StringToInteger) && executionOutgoing.GetValueOrDefault(id)?.Count > 0)
                error("execution.pure", $"nodes.{id}", "Pure data nodes do not expose execution pins.");
        }

        if (definition.ExecutionConnections.Values.Count(edge => edge?.Source is { NodeId: var sourceId, PortId: "then" } &&
                edge.Target is { NodeId: var targetId, PortId: "execute" } &&
                sourceId == inputs.FirstOrDefault() && targetId == outputs.FirstOrDefault()) != 1 || definition.ExecutionConnections.Count != 1)
            error("execution.path", "executionConnections", "The initial explicit execution subset is one input activation connected directly to the output node.");

        var dataOrder = WorkflowGraph.TopologicalOrder(definition);
        if (dataOrder.Length != definition.Nodes.Count)
            error("data.cycle", "connections", "Pure data dependencies must be acyclic.");
        if (outputs.Length == 1)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>();
            pending.Push(outputs[0]);
            while (pending.TryPop(out var current))
            {
                if (!visited.Add(current)) continue;
                foreach (var dependency in dataOutgoing.GetValueOrDefault(current) ?? []) pending.Push(dependency);
            }
            foreach (var (id, node) in definition.Nodes)
                if (node?.Type is (NodeTypes.Uppercase or NodeTypes.Reverse or NodeTypes.StringConstant or NodeTypes.TextConcat or NodeTypes.StringToInteger) && !visited.Contains(id))
                    error("data.unreachable", $"nodes.{id}", "Every pure data node must be reachable from an output input.");
        }
    }

    private static void ValidateExplicitBranchGraph(WorkflowDefinition definition, Action<string, string, string> error,
        bool allowBooleanTopology = false, bool allowGraphFunctions = false, bool allowAgentNodes = false,
        bool allowWorkflowInterfaceCall = false,
        bool allowConfigurableParallel = false, bool allowCollaborativeParallel = false, bool allowSimpleDataGraph = false,
        bool allowFiniteNumbers = false, string? loopDataReturnConnectionId = null)
    {
        var unified = definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph;
        if (definition.ExecutionConnections is null)
        {
            error("execution.missing", "executionConnections", "Schema 1.24 requires an explicit execution-connection collection.");
            return;
        }
        if (definition.Nodes.Count is < 2 or > 256 || definition.Connections.Count + definition.ExecutionConnections.Count > 510)
            error("graph.limit", "nodes", "An explicit graph requires 2–256 nodes and at most 510 total data and execution connections.");

        var supportedTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            NodeTypes.Input, NodeTypes.Output, NodeTypes.StringConstant, NodeTypes.TextConcat,
            NodeTypes.StringEquals, NodeTypes.BooleanBranch, NodeTypes.Terminate
        };
        if (definition.SchemaVersion is WorkflowSchemaVersions.TypedBooleanGraph or WorkflowSchemaVersions.BooleanTopologyGraph or WorkflowSchemaVersions.PureGraphFunctions or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph)
        {
            supportedTypes.Add(NodeTypes.BooleanConstant);
            supportedTypes.Add(NodeTypes.BooleanNot);
        }
        if (allowGraphFunctions) supportedTypes.Add(NodeTypes.FunctionCall);
        if (allowAgentNodes) supportedTypes.Add(NodeTypes.Agent);
        if (allowWorkflowInterfaceCall) supportedTypes.Add(NodeTypes.WorkflowInterfaceCall);
        if (allowConfigurableParallel)
        {
            supportedTypes.Add(NodeTypes.ParallelFork);
            supportedTypes.Add(NodeTypes.ParallelBranch);
            supportedTypes.Add(NodeTypes.ParallelJoin);
        }
        if (allowCollaborativeParallel) supportedTypes.Add(NodeTypes.ParallelRendezvous);
        if (definition.SchemaVersion is WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.StringIntegerConversionGraph or WorkflowSchemaVersions.IntegerStringConversionGraph)
        {
            supportedTypes.Add(NodeTypes.WorkflowValue);
            supportedTypes.Add(NodeTypes.IntegerConstant);
            supportedTypes.Add(NodeTypes.IntegerAdd);
            supportedTypes.Add(NodeTypes.IntegerEquals);
            supportedTypes.Add(NodeTypes.StringToInteger);
            supportedTypes.Add(NodeTypes.IntegerToString);
        }
        if (allowFiniteNumbers)
        {
            supportedTypes.Add(NodeTypes.NumberConstant);
            supportedTypes.Add(NodeTypes.WorkflowValue);
        }
        if (unified)
            supportedTypes.UnionWith(WorkflowNodeContractCatalog.All
                .Where(contract => contract.Type is not (NodeTypes.FunctionInput or NodeTypes.FunctionOutput))
                .Select(contract => contract.Type));
        foreach (var (id, node) in definition.Nodes)
            if (node is null || !supportedTypes.Contains(node.Type))
                error("execution.node.unsupported", $"nodes.{id}", allowAgentNodes
                    ? "Schema 1.28 supports bounded Boolean branch graphs with Agent execution steps and pure graph functions."
                    : definition.SchemaVersion is WorkflowSchemaVersions.TypedBooleanGraph or WorkflowSchemaVersions.BooleanTopologyGraph or WorkflowSchemaVersions.PureGraphFunctions or WorkflowSchemaVersions.AgentGraphFunctionTools
                    ? "This schema supports the schema 1.24 branch nodes plus Boolean constants and Boolean NOT."
                    : "Schema 1.24 supports input, output, string constants, text concatenation, string equality, Boolean Branch, and termination nodes.");

        var inputs = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.Input).Select(pair => pair.Key).ToArray();
        var outputs = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.Output).Select(pair => pair.Key).ToArray();
        var branches = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.BooleanBranch).Select(pair => pair.Key).ToArray();
        var terminators = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.Terminate).Select(pair => pair.Key).ToArray();
        if (inputs.Length != 1 || outputs.Length != 1 || inputs.FirstOrDefault() != definition.EntryNodeId)
            error("workflow.terminals", "nodes", "An explicit graph requires one configured input entry and one output node.");
        if (allowSimpleDataGraph)
        {
            if (branches.Length != 0 || terminators.Length != 0)
                error("graph.degree", "nodes", "Schema 1.39 conversion graphs do not contain Boolean Branch or Terminate nodes.");
        }
        else if (allowBooleanTopology)
        {
            if ((!allowAgentNodes && branches.Length < 1) || branches.Length > 8)
                error("graph.limit", "nodes", "Schema 1.26 requires 1–8 Boolean Branch nodes.");
            if (terminators.Length > 16)
                error("graph.limit", "nodes", "Schema 1.26 supports up to 16 termination nodes.");
        }
        else if (branches.Length != 1 || terminators.Length != 1)
            error("graph.degree", "nodes", "The schema 1.24 proof graph requires one Boolean Branch and one termination node.");

        var seen = new HashSet<(string Kind, string Source, string SourcePort, string Target, string TargetPort)>();
        var dataIncoming = new Dictionary<(string Node, string Port), int>();
        var dataDependencies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, edge) in definition.Connections)
        {
            var path = $"connections.{id}";
            if (string.IsNullOrWhiteSpace(id) || edge?.Source?.NodeId is not { } source || edge.Target?.NodeId is not { } target ||
                !definition.Nodes.TryGetValue(source, out var sourceNode) || !definition.Nodes.TryGetValue(target, out var targetNode) ||
                sourceNode is null || targetNode is null)
            {
                error("connection.reference", path, "Both data-edge endpoints must reference existing nodes and ports.");
                continue;
            }
            var sourcePort = WorkflowPorts.ExplicitDataOutputs(sourceNode).FirstOrDefault(port => port.Id == edge.Source.PortId);
            var targetPort = WorkflowPorts.ExplicitDataInputs(targetNode).FirstOrDefault(port => port.Id == edge.Target.PortId);
            if (edge.Kind != "data" || sourcePort is null || targetPort is null || !WorkflowDataTypeCatalog.AreCompatible(sourcePort.DataType, targetPort.DataType))
                error("connection.port", path, DataConnectionDiagnostic(edge, sourcePort, targetPort));
            if (!seen.Add(("data", source, edge.Source.PortId, target, edge.Target.PortId)))
                error("connection.duplicate", path, "Duplicate data edge.");
            dataIncoming[(target, edge.Target.PortId)] = dataIncoming.GetValueOrDefault((target, edge.Target.PortId)) + 1;
            if (!dataDependencies.TryGetValue(target, out var upstream)) dataDependencies[target] = upstream = [];
            upstream.Add(source);
        }

        var executionIncoming = new Dictionary<(string Node, string Port), int>();
        var executionOutgoing = new Dictionary<(string Node, string Port), int>();
        var executionAdjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, edge) in definition.ExecutionConnections)
        {
            var path = $"executionConnections.{id}";
            if (string.IsNullOrWhiteSpace(id) || edge?.Source?.NodeId is not { } source || edge.Target?.NodeId is not { } target ||
                !definition.Nodes.TryGetValue(source, out var sourceNode) || !definition.Nodes.TryGetValue(target, out var targetNode) ||
                sourceNode is null || targetNode is null)
            {
                error("execution.reference", path, "Both execution-edge endpoints must reference existing nodes and ports.");
                continue;
            }
            var sourcePorts = WorkflowPorts.ExplicitExecutionOutputs(sourceNode);
            var targetPorts = WorkflowPorts.ExplicitExecutionInputs(targetNode);
            if (edge.Kind != "execution" || !sourcePorts.Contains(edge.Source.PortId) || !targetPorts.Contains(edge.Target.PortId))
                error("execution.port", path, "Execution edges must connect declared execution ports and cannot carry data.");
            if (!unified && (definition.SchemaVersion == WorkflowSchemaVersions.BranchLocalParallelGraph && allowConfigurableParallel &&
                    !IsAllowedBranchLocalParallelEdge(sourceNode, edge.Source.PortId, targetNode, edge.Target.PortId, allowCollaborativeParallel) ||
                definition.SchemaVersion != WorkflowSchemaVersions.BranchLocalParallelGraph && allowCollaborativeParallel &&
                    !IsAllowedCollaborativeParallelEdge(sourceNode, edge.Source.PortId, targetNode, edge.Target.PortId) ||
                definition.SchemaVersion != WorkflowSchemaVersions.BranchLocalParallelGraph && allowConfigurableParallel && !allowCollaborativeParallel &&
                    !IsAllowedConfigurableParallelEdge(sourceNode, edge.Source.PortId, targetNode, edge.Target.PortId) ||
                !allowSimpleDataGraph && allowBooleanTopology && !allowConfigurableParallel && (sourceNode.Type == NodeTypes.Input && targetNode.Type is not (NodeTypes.BooleanBranch or NodeTypes.Agent) ||
                sourceNode.Type == NodeTypes.BooleanBranch && targetNode.Type is not (NodeTypes.BooleanBranch or NodeTypes.Output or NodeTypes.Terminate or NodeTypes.Agent) ||
                sourceNode.Type == NodeTypes.Agent && targetNode.Type is not (NodeTypes.BooleanBranch or NodeTypes.Output or NodeTypes.Terminate))))
                error("execution.target", path, allowAgentNodes
                    ? "Schema 1.28 routes Input to an Agent or Branch, an Agent to a Branch/Output/Terminate, and Branches to a Branch/Agent/Output/Terminate."
                    : "Schema 1.26 routes Input to a Boolean Branch and each Branch arm to a Branch, Output, or Terminate node.");
            if (!seen.Add(("execution", source, edge.Source.PortId, target, edge.Target.PortId)))
                error("execution.duplicate", path, "Duplicate execution edge.");
            executionIncoming[(target, edge.Target.PortId)] = executionIncoming.GetValueOrDefault((target, edge.Target.PortId)) + 1;
            executionOutgoing[(source, edge.Source.PortId)] = executionOutgoing.GetValueOrDefault((source, edge.Source.PortId)) + 1;
            if (!executionAdjacency.TryGetValue(source, out var downstream)) executionAdjacency[source] = downstream = [];
            downstream.Add(target);
        }

        foreach (var (id, node) in definition.Nodes)
        {
            if (node is null) continue;
            foreach (var port in WorkflowPorts.Explicit(node).Where(port => port.Direction == WorkflowPortDirection.Input && port.Kind == WorkflowPortKind.Data))
                if (!(loopDataReturnConnectionId is not null && node.Type == NodeTypes.Loop && port.Id == "in") &&
                    !(unified && node.Type == NodeTypes.Output && definition.Nodes.Values.Any(candidate => candidate?.Type == NodeTypes.Sequence) &&
                        !definition.Connections.Values.Any(edge => edge?.Target == new PortReference(id, port.Id))) &&
                    !(unified && node.Type == NodeTypes.McpTool && node.McpInputPorts is null && node.McpArgumentsJson is not null) &&
                    (port.Required && port.Cardinality == WorkflowPortCardinality.ExactlyOne && dataIncoming.GetValueOrDefault((id, port.Id)) != 1 ||
                     unified && port.Cardinality != WorkflowPortCardinality.Many && dataIncoming.GetValueOrDefault((id, port.Id)) > 1))
                    error("data.degree", $"nodes.{id}.inputs.{port.Id}", "Every required data input must have exactly one compatible data edge.");
            if (unified && node.Type == NodeTypes.Merge &&
                dataIncoming.GetValueOrDefault((id, "in")) is not (>= 1 and <= 16))
                error("merge.data.degree", $"nodes.{id}.inputs.in", "A merge requires 1–16 incoming data paths.");
            var actualExecutionInput = WorkflowPorts.Explicit(node)
                .Where(port => port.Direction == WorkflowPortDirection.Input && port.Kind == WorkflowPortKind.Execution)
                .Sum(port => executionIncoming.GetValueOrDefault((id, port.Id)));
            if (unified)
            {
                var pins = WorkflowPorts.ExplicitExecutionInputs(node);
                if (node.Type == NodeTypes.Input && actualExecutionInput != 0 ||
                    pins.Length > 0 && actualExecutionInput is < 1 or > 16)
                    error("graph.degree", $"nodes.{id}", "Every executable node requires an incoming activation; Input has none.");
                if (node.Type is NodeTypes.ParallelJoin or NodeTypes.ParallelRendezvous &&
                    pins.Any(pin => executionIncoming.GetValueOrDefault((id, pin)) != 1))
                    error("graph.degree", $"nodes.{id}", "Every barrier branch pin requires exactly one activation.");
            }
            else if (allowSimpleDataGraph)
            {
                if (node.Type == NodeTypes.Input && actualExecutionInput != 0 ||
                    node.Type == NodeTypes.Output && actualExecutionInput != 1)
                    error("graph.degree", $"nodes.{id}", "Input has no execution input and Output requires one activation.");
            }
            else if (allowBooleanTopology)
            {
                if (node.Type == NodeTypes.Input && actualExecutionInput != 0 ||
                    node.Type is NodeTypes.Agent or NodeTypes.Output or NodeTypes.BooleanBranch or NodeTypes.Terminate or NodeTypes.ParallelRendezvous && actualExecutionInput is < 1 or > 16 ||
                    allowConfigurableParallel && node.Type is NodeTypes.ParallelFork or NodeTypes.ParallelBranch && actualExecutionInput != 1 ||
                    allowConfigurableParallel && node.Type == NodeTypes.ParallelJoin && actualExecutionInput != node.ParallelJoin?.BranchIds.Length ||
                    allowCollaborativeParallel && node.Type == NodeTypes.ParallelRendezvous && actualExecutionInput != node.ParallelRendezvous?.BranchIds.Length)
                    error("graph.degree", $"nodes.{id}", "Input has no execution input; Agent, Output, Branch, Rendezvous, and Terminate require 1–16 alternative activations.");
            }
            else
            {
                var expectedExecutionInput = node.Type == NodeTypes.Input ? 0 : node.Type is NodeTypes.Output or NodeTypes.BooleanBranch or NodeTypes.Terminate ? 1 : 0;
                if (actualExecutionInput != expectedExecutionInput)
                    error("graph.degree", $"nodes.{id}", "Input has no execution input; output, Branch, and termination require one activation.");
            }
            foreach (var port in WorkflowPorts.Explicit(node).Where(port => port.Direction == WorkflowPortDirection.Output && port.Kind == WorkflowPortKind.Execution))
                if (port.Required && port.Cardinality == WorkflowPortCardinality.ExactlyOne && executionOutgoing.GetValueOrDefault((id, port.Id)) != 1)
                    error("graph.degree", $"nodes.{id}.outputs.{port.Id}", "Every execution output pin must connect exactly once.");
            if (unified && node.Type == NodeTypes.McpTool)
                ValidateUnifiedMcpInputs(definition, id, node, dataIncoming, error);
            if (node.Type is NodeTypes.StringConstant or NodeTypes.TextConcat or NodeTypes.StringEquals or NodeTypes.BooleanConstant or NodeTypes.BooleanNot or NodeTypes.IntegerConstant or NodeTypes.IntegerAdd or NodeTypes.IntegerEquals or NodeTypes.NumberConstant or NodeTypes.WorkflowValue or NodeTypes.FunctionCall or NodeTypes.ArrayLiteral or NodeTypes.ArrayLength or NodeTypes.ArrayGet or NodeTypes.ArrayContains or NodeTypes.JsonToArray &&
                WorkflowPorts.ExplicitDataOutputs(node).Length > 0 && !definition.Connections.Values.Any(edge => edge.Source.NodeId == id))
                error("data.unused", $"nodes.{id}", "Every pure data node must contribute to a Branch condition or Output value.");
            if (node.Type == NodeTypes.Terminate && node.Termination is { Outcome: not (WorkflowTerminationOutcomes.Success or WorkflowTerminationOutcomes.Failure) })
                error("termination.outcome", $"nodes.{id}.termination.outcome", "Termination outcome must be success or failure.");
        }

        if (!allowSimpleDataGraph && !allowBooleanTopology && branches.Length == 1 && inputs.Length == 1 && outputs.Length == 1 && terminators.Length == 1)
        {
            var inputId = inputs[0];
            var outputId = outputs[0];
            var branchId = branches[0];
            var terminateId = terminators[0];
            var expectedRoutes = new[]
            {
                (inputId, "then", branchId, "execute"),
                (branchId, "true", outputId, "execute"),
                (branchId, "false", terminateId, "execute")
            };
            if (definition.ExecutionConnections.Count != expectedRoutes.Length || expectedRoutes.Any(route =>
                !definition.ExecutionConnections.Values.Any(edge => edge.Source.NodeId == route.Item1 && edge.Source.PortId == route.Item2 &&
                    edge.Target.NodeId == route.Item3 && edge.Target.PortId == route.Item4)))
                error("graph.degree", "executionConnections", "Wire Input to Branch, Branch true to Output, and Branch false to Terminate.");
            if (definition.Nodes.TryGetValue(terminateId, out var terminator) && terminator.Termination?.Outcome != WorkflowTerminationOutcomes.Failure)
                error("graph.degree", $"nodes.{terminateId}.termination", "The Branch false route must end at a failure termination.");
        }

        var pendingExecution = new Stack<string>();
        if (inputs.FirstOrDefault() is { } entryId) pendingExecution.Push(entryId);
        var reachedExecution = new HashSet<string>(StringComparer.Ordinal);
        while (pendingExecution.TryPop(out var current))
        {
            if (!reachedExecution.Add(current)) continue;
            foreach (var next in executionAdjacency.GetValueOrDefault(current) ?? []) pendingExecution.Push(next);
        }
        var executableIds = definition.Nodes.Where(pair => WorkflowPorts.ExplicitExecutionInputs(pair.Value).Length > 0 ||
            WorkflowPorts.ExplicitExecutionOutputs(pair.Value).Length > 0).Select(pair => pair.Key);
        if (executableIds.Any(id => !reachedExecution.Contains(id)))
            error("graph.unreachable", "executionConnections", "Every executable node must be reachable from the input entry.");
        if (HasCycle(executionAdjacency, executableIds))
            error("graph.cycle", "executionConnections", "Explicit execution routes must be acyclic.");

        var dataGraph = loopDataReturnConnectionId is null ? definition : definition with
        {
            Connections = definition.Connections.Remove(loopDataReturnConnectionId)
        };
        var dataOrder = WorkflowGraph.TopologicalOrder(dataGraph);
        if (dataOrder.Length != definition.Nodes.Count)
            error("graph.cycle", "connections", "Pure data dependencies must be acyclic.");
        var reachedData = new HashSet<string>(StringComparer.Ordinal);
        var pendingData = new Stack<string>(unified ? executableIds : outputs.Concat(branches));
        while (pendingData.TryPop(out var current))
        {
            if (!reachedData.Add(current)) continue;
            foreach (var dependency in dataDependencies.GetValueOrDefault(current) ?? []) pendingData.Push(dependency);
        }
        foreach (var (id, node) in definition.Nodes)
            if (node?.Type is NodeTypes.StringConstant or NodeTypes.TextConcat or NodeTypes.StringEquals or NodeTypes.BooleanConstant or NodeTypes.BooleanNot or NodeTypes.IntegerConstant or NodeTypes.IntegerAdd or NodeTypes.IntegerEquals or NodeTypes.NumberConstant or NodeTypes.StringToInteger or NodeTypes.WorkflowValue or NodeTypes.FunctionCall or NodeTypes.ArrayLiteral or NodeTypes.ArrayLength or NodeTypes.ArrayGet or NodeTypes.ArrayContains or NodeTypes.JsonToArray && !reachedData.Contains(id))
                error("graph.unreachable", $"nodes.{id}", "Every pure data node must contribute to a Branch condition or Output value.");
    }

    private static bool IsAllowedConfigurableParallelEdge(NodeDefinition source, string sourcePort,
        NodeDefinition target, string targetPort)
    {
        var allowedTarget = source.Type switch
        {
            NodeTypes.Input => target.Type is NodeTypes.Agent or NodeTypes.BooleanBranch or NodeTypes.ParallelFork,
            NodeTypes.BooleanBranch => target.Type is NodeTypes.BooleanBranch or NodeTypes.Agent or NodeTypes.Output or NodeTypes.Terminate or NodeTypes.ParallelFork,
            NodeTypes.Agent => target.Type is NodeTypes.Agent or NodeTypes.BooleanBranch or NodeTypes.Output or NodeTypes.Terminate or NodeTypes.ParallelFork or NodeTypes.ParallelJoin,
            NodeTypes.ParallelFork => target.Type == NodeTypes.ParallelBranch,
            NodeTypes.ParallelBranch => target.Type is NodeTypes.Agent or NodeTypes.ParallelJoin,
            NodeTypes.ParallelJoin => target.Type is NodeTypes.Agent or NodeTypes.BooleanBranch or NodeTypes.Output or NodeTypes.Terminate,
            _ => false
        };
        var validTargetPort = target.Type == NodeTypes.ParallelJoin
            ? targetPort.StartsWith("branch.", StringComparison.Ordinal)
            : targetPort == "execute";
        return allowedTarget && validTargetPort && sourcePort.Length > 0;
    }

    private static bool IsAllowedCollaborativeParallelEdge(NodeDefinition source, string sourcePort,
        NodeDefinition target, string targetPort)
    {
        var allowed = source.Type switch
        {
            NodeTypes.Input => target.Type is NodeTypes.Agent or NodeTypes.BooleanBranch or NodeTypes.ParallelFork,
            NodeTypes.BooleanBranch => target.Type is NodeTypes.BooleanBranch or NodeTypes.Agent or NodeTypes.Output or NodeTypes.Terminate or NodeTypes.ParallelFork,
            NodeTypes.Agent => target.Type is NodeTypes.Agent or NodeTypes.BooleanBranch or NodeTypes.Output or NodeTypes.Terminate or NodeTypes.ParallelFork or NodeTypes.ParallelJoin or NodeTypes.ParallelRendezvous,
            NodeTypes.ParallelFork => target.Type == NodeTypes.ParallelBranch,
            NodeTypes.ParallelBranch => target.Type is NodeTypes.Agent or NodeTypes.ParallelRendezvous,
            NodeTypes.ParallelRendezvous => target.Type is NodeTypes.Agent or NodeTypes.ParallelJoin,
            NodeTypes.ParallelJoin => target.Type is NodeTypes.Agent or NodeTypes.BooleanBranch or NodeTypes.Output or NodeTypes.Terminate,
            _ => false
        };
        if (!allowed || string.IsNullOrEmpty(sourcePort)) return false;
        return target.Type switch
        {
            NodeTypes.ParallelJoin => targetPort.StartsWith("branch.", StringComparison.Ordinal),
            NodeTypes.ParallelRendezvous => targetPort.StartsWith("branch.", StringComparison.Ordinal),
            _ => targetPort == "execute"
        };
    }

    private static bool IsAllowedBranchLocalParallelEdge(NodeDefinition source, string sourcePort,
        NodeDefinition target, string targetPort, bool collaborationEnabled)
    {
        if (IsAllowedCollaborativeParallelEdge(source, sourcePort, target, targetPort) ||
            IsAllowedConfigurableParallelEdge(source, sourcePort, target, targetPort)) return true;

        var extraTarget = source.Type switch
        {
            NodeTypes.ParallelBranch => target.Type == NodeTypes.BooleanBranch,
            NodeTypes.BooleanBranch => target.Type is NodeTypes.ParallelJoin or NodeTypes.ParallelRendezvous,
            _ => false
        };
        var targetPortIsValid = target.Type switch
        {
            NodeTypes.ParallelJoin => targetPort.StartsWith("branch.", StringComparison.Ordinal),
            NodeTypes.ParallelRendezvous => collaborationEnabled && targetPort.StartsWith("branch.", StringComparison.Ordinal),
            _ => targetPort == "execute"
        };
        return extraTarget && sourcePort is "then" or "true" or "false" && targetPortIsValid;
    }

    private static void ValidatePhasedCollaborativeParallelGraph(WorkflowDefinition definition,
        Action<string, string, string> error)
    {
        var forks = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ParallelFork).ToArray();
        var joins = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ParallelJoin).ToArray();
        var rendezvousNodes = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ParallelRendezvous).ToArray();
        var regions = definition.ParallelCollaborationRegions;
        if (forks.Length != 1 || joins.Length != 1 || rendezvousNodes.Length != 2 || regions is not { Count: 1 })
        {
            error("parallel.collaboration.topology.count", "nodes", "Schema 1.35 requires one matched fork, two ordered rendezvous nodes, one join, and one collaboration region.");
            return;
        }

        var (regionKey, region) = regions.Single();
        if (region is null || region.SecondRendezvousNodeId is not { Length: > 0 } secondRendezvousId ||
            !definition.Nodes.TryGetValue(region.ForkNodeId, out var fork) || fork?.Type != NodeTypes.ParallelFork ||
            !definition.Nodes.TryGetValue(region.RendezvousNodeId, out var firstRendezvous) || firstRendezvous?.Type != NodeTypes.ParallelRendezvous ||
            !definition.Nodes.TryGetValue(secondRendezvousId, out var secondRendezvous) || secondRendezvous?.Type != NodeTypes.ParallelRendezvous ||
            !definition.Nodes.TryGetValue(region.JoinNodeId, out var join) || join?.Type != NodeTypes.ParallelJoin ||
            forks[0].Key != region.ForkNodeId || joins[0].Key != region.JoinNodeId ||
            rendezvousNodes.Select(node => node.Key).ToHashSet(StringComparer.Ordinal).SetEquals([region.RendezvousNodeId, secondRendezvousId]) is false ||
            region.RendezvousNodeId == secondRendezvousId || regionKey != region.RendezvousNodeId)
        {
            error("parallel.collaboration.topology.reference", $"parallelCollaborationRegions.{regionKey}", "The region must identify distinct first and second rendezvous nodes between its exact fork and join.");
            return;
        }

        var descriptors = fork.ParallelFork?.Branches ?? [];
        var branchIds = descriptors.IsDefault ? [] : descriptors.Select(branch => branch?.Id ?? "").ToArray();
        if (descriptors.IsDefault || branchIds.Length is < ParallelBranchLimits.MinimumBranches or > ParallelGraphLimits.MaximumExplicitBranches ||
            branchIds.Distinct(StringComparer.Ordinal).Count() != branchIds.Length ||
            !string.Equals(join.ParallelJoin?.ForkNodeId, region.ForkNodeId, StringComparison.Ordinal) ||
            join.ParallelJoin?.BranchIds.IsDefault != false ||
            !branchIds.Order(StringComparer.Ordinal).SequenceEqual(join.ParallelJoin!.BranchIds.Order(StringComparer.Ordinal)) ||
            firstRendezvous.ParallelRendezvous?.BranchIds.IsDefault != false ||
            !branchIds.Order(StringComparer.Ordinal).SequenceEqual(firstRendezvous.ParallelRendezvous!.BranchIds.Order(StringComparer.Ordinal)) ||
            secondRendezvous.ParallelRendezvous?.BranchIds.IsDefault != false ||
            !branchIds.Order(StringComparer.Ordinal).SequenceEqual(secondRendezvous.ParallelRendezvous!.BranchIds.Order(StringComparer.Ordinal)) ||
            !branchIds.Order(StringComparer.Ordinal).SequenceEqual(region.Branches.IsDefault ? [] : region.Branches.Select(branch => branch?.BranchId ?? "").Order(StringComparer.Ordinal)))
        {
            error("parallel.collaboration.topology.branches", $"parallelCollaborationRegions.{regionKey}.branches", "Fork, both rendezvous nodes, join, and region must declare the same stable branch IDs.");
            return;
        }

        var edges = definition.ExecutionConnections?.Values.Where(edge => edge is not null).ToArray() ?? [];
        if (edges.Count(edge => edge.Target.NodeId == region.ForkNodeId) != 1)
            error("parallel.collaboration.topology.entry", $"nodes.{region.ForkNodeId}", "The fork must have one activation input.");
        var occupied = new HashSet<string>(StringComparer.Ordinal)
        {
            region.ForkNodeId, region.RendezvousNodeId, secondRendezvousId, region.JoinNodeId
        };
        var anchors = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ParallelBranch).ToArray();
        if (anchors.Length != descriptors.Length)
            error("parallel.collaboration.topology.anchors", "nodes", "Every declared fork branch requires exactly one matching anchor.");

        foreach (var descriptor in descriptors)
        {
            if (descriptor is null || !definition.Nodes.TryGetValue(descriptor.AnchorNodeId, out var anchor) ||
                anchor?.Type != NodeTypes.ParallelBranch || anchor.ParallelBranch is not { } identity ||
                identity.ForkNodeId != region.ForkNodeId || identity.BranchId != descriptor.Id)
            {
                error("parallel.collaboration.topology.anchor", $"nodes.{region.ForkNodeId}", "Each fork descriptor must point to an anchor with matching fork and branch IDs.");
                continue;
            }
            var branchPin = ParallelBranchLimits.PinId(descriptor.Id);
            var forkEdges = edges.Where(edge => edge.Source.NodeId == region.ForkNodeId && edge.Source.PortId == branchPin).ToArray();
            if (forkEdges.Length != 1 || forkEdges[0].Target.NodeId != descriptor.AnchorNodeId || forkEdges[0].Target.PortId != "execute")
                error("parallel.collaboration.topology.fork-route", $"nodes.{region.ForkNodeId}.outputs.{descriptor.Id}", "Each fork output must activate its matching branch anchor.");

            var grantBranch = region.Branches.FirstOrDefault(item => item?.BranchId == descriptor.Id);
            var beforeFirst = WalkSegment(descriptor.AnchorNodeId, region.RendezvousNodeId, descriptor.Id, "anchor", postRendezvous: false);
            var between = WalkSegment(region.RendezvousNodeId, secondRendezvousId, descriptor.Id, "rendezvous", postRendezvous: true);
            var afterSecond = WalkSegment(secondRendezvousId, region.JoinNodeId, descriptor.Id, "rendezvous", postRendezvous: true);
            ValidatePhaseGrants(grantBranch, descriptor.Id, beforeFirst, between, afterSecond);

            List<string> WalkSegment(string startNodeId, string targetNodeId, string branchId, string startKind, bool postRendezvous)
            {
                var agents = new List<string>();
                var current = startNodeId;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var arrived = false;
                for (var steps = 0; steps <= definition.Nodes.Count; steps++)
                {
                    if (!seen.Add(current)) break;
                    var outgoing = edges.Where(edge => edge.Source.NodeId == current).ToArray();
                    if (current == startNodeId && startKind == "rendezvous")
                    {
                        var route = outgoing.SingleOrDefault(edge => edge.Source.PortId == branchPin);
                        if (route is null || outgoing.Count(edge => edge.Source.PortId == branchPin) != 1)
                            error("parallel.collaboration.topology.rendezvous-route", $"nodes.{current}.outputs.{branchId}", "Each rendezvous output must continue only on its matching branch pin.");
                        else if (route.Target.NodeId == targetNodeId && route.Target.PortId == branchPin)
                            arrived = true;
                        else if (definition.Nodes.TryGetValue(route.Target.NodeId, out var next) && next?.Type == NodeTypes.Agent && route.Target.PortId == "execute")
                            current = route.Target.NodeId;
                        else
                            error("parallel.collaboration.topology.segment-route", "executionConnections", "Each rendezvous output may continue only through Agent nodes to the next ordered barrier or join.");
                    }
                    else
                    {
                        var node = definition.Nodes.GetValueOrDefault(current);
                        if (node?.Type == NodeTypes.Agent)
                        {
                            if (node.Agent?.Routes is { IsDefaultOrEmpty: false })
                                error("parallel.collaboration.topology.agent-route", $"nodes.{current}", "Agents in a collaboration branch cannot have conditional execution routes.");
                            agents.Add(current);
                        }
                        else if (!(current == startNodeId && startKind == "anchor" && node?.Type == NodeTypes.ParallelBranch))
                        {
                            error("parallel.collaboration.topology.segment-node", $"nodes.{current}", "A collaboration segment may contain only its branch anchor and Agent nodes.");
                            break;
                        }
                        if (outgoing.Length != 1) break;
                        var nextEdge = outgoing[0];
                        if (nextEdge.Target.NodeId == targetNodeId)
                        {
                            if (nextEdge.Target.PortId != branchPin)
                                error("parallel.collaboration.topology.branch-pin", "executionConnections", "A branch must enter the next ordered rendezvous or join input bearing its own stable ID.");
                            arrived = true;
                        }
                        else if (definition.Nodes.TryGetValue(nextEdge.Target.NodeId, out var nextNode) && nextNode?.Type == NodeTypes.Agent && nextEdge.Target.PortId == "execute")
                            current = nextEdge.Target.NodeId;
                        else
                        {
                            error("parallel.collaboration.topology.bypass", "executionConnections", "Every branch must pass through both matching rendezvous nodes in order before its matching join input.");
                            break;
                        }
                    }
                    if (arrived) break;
                }
                if (!arrived)
                    error("parallel.collaboration.topology.incomplete", $"nodes.{startNodeId}", "Each branch segment must form a straight-line Agent path to its next ordered barrier or join input.");
                foreach (var nodeId in seen.Where(nodeId => nodeId != region.RendezvousNodeId && nodeId != secondRendezvousId && nodeId != region.JoinNodeId && nodeId != region.ForkNodeId))
                    if (!occupied.Add(nodeId))
                        error("parallel.collaboration.topology.cross-branch", $"nodes.{nodeId}", "A collaboration path cannot share nodes with another branch or segment.");
                return agents;
            }

            void ValidatePhaseGrants(ParallelCollaborationBranch? branch, string branchId,
                List<string> beforeFirst, List<string> between, List<string> afterSecond)
            {
                if (branch is null || branch.Agents.IsDefault) return;
                var locations = beforeFirst.ToDictionary(agent => agent,
                    _ => new[] { (ParallelCollaborationPhases.Phase1, ParallelCollaborationRoles.Publish) }, StringComparer.Ordinal);
                foreach (var agent in between)
                    locations[agent] = [(ParallelCollaborationPhases.Phase1, ParallelCollaborationRoles.Read),
                        (ParallelCollaborationPhases.Phase2, ParallelCollaborationRoles.Publish)];
                foreach (var agent in afterSecond)
                    locations[agent] = [(ParallelCollaborationPhases.Phase2, ParallelCollaborationRoles.Read)];
                foreach (var grant in branch.Agents)
                {
                    if (grant is null || !locations.TryGetValue(grant.AgentNodeId, out var allowed))
                    {
                        error("parallel.collaboration.grant.node", $"parallelCollaborationRegions.{regionKey}.branches.{branchId}", "A grant must reference an Agent node on this branch.");
                        continue;
                    }
                    if (!allowed.Any(assignment => assignment.Item1 == grant.Phase && assignment.Item2 == grant.Role))
                        error("parallel.collaboration.grant.phase", $"parallelCollaborationRegions.{regionKey}.branches.{branchId}.agents.{grant.AgentNodeId}", "A grant must match the Agent's exact phase and role at its position between the ordered barriers.");
                }
            }
        }

        if (anchors.Any(anchor => !occupied.Contains(anchor.Key)))
            error("parallel.collaboration.topology.orphan", "nodes", "All branch anchors must belong to the collaboration region.");
    }

    private static void ValidateCollaborativeParallelGraph(WorkflowDefinition definition,
        Action<string, string, string> error)
    {
        var forks = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ParallelFork).ToArray();
        var joins = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ParallelJoin).ToArray();
        var rendezvousNodes = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ParallelRendezvous).ToArray();
        var regions = definition.ParallelCollaborationRegions;
        if (forks.Length != 1 || joins.Length != 1 || rendezvousNodes.Length != 1 || regions is not { Count: 1 })
        {
            error("parallel.collaboration.topology.count", "nodes", "Schema 1.33 requires exactly one matched fork, rendezvous, join, and collaboration region.");
            return;
        }

        var regionEntry = regions.Single();
        var region = regionEntry.Value;
        if (region is null || string.IsNullOrWhiteSpace(region.ForkNodeId) || string.IsNullOrWhiteSpace(region.RendezvousNodeId) || string.IsNullOrWhiteSpace(region.JoinNodeId) ||
            !definition.Nodes.TryGetValue(region.ForkNodeId, out var fork) || fork?.Type != NodeTypes.ParallelFork ||
            !definition.Nodes.TryGetValue(region.RendezvousNodeId, out var rendezvous) || rendezvous?.Type != NodeTypes.ParallelRendezvous ||
            !definition.Nodes.TryGetValue(region.JoinNodeId, out var join) || join?.Type != NodeTypes.ParallelJoin ||
            forks[0].Key != region.ForkNodeId || rendezvousNodes[0].Key != region.RendezvousNodeId || joins[0].Key != region.JoinNodeId)
        {
            error("parallel.collaboration.topology.reference", $"parallelCollaborationRegions.{regionEntry.Key}", "The region must reference the workflow's exact fork, rendezvous, and join nodes.");
            return;
        }

        var descriptors = fork.ParallelFork?.Branches ?? [];
        var joinConfiguration = join.ParallelJoin;
        var branchIds = descriptors.IsDefault ? [] : descriptors.Select(item => item?.Id ?? "").ToArray();
        if (descriptors.IsDefault || descriptors.Length is < ParallelBranchLimits.MinimumBranches or > ParallelGraphLimits.MaximumExplicitBranches ||
            branchIds.Distinct(StringComparer.Ordinal).Count() != branchIds.Length ||
            !string.Equals(joinConfiguration?.ForkNodeId, region.ForkNodeId, StringComparison.Ordinal) ||
            joinConfiguration?.BranchIds.IsDefault != false ||
            !branchIds.Order(StringComparer.Ordinal).SequenceEqual(joinConfiguration!.BranchIds.Order(StringComparer.Ordinal)) ||
            rendezvous.ParallelRendezvous?.BranchIds.IsDefault != false ||
            !branchIds.Order(StringComparer.Ordinal).SequenceEqual(rendezvous.ParallelRendezvous!.BranchIds.Order(StringComparer.Ordinal)) ||
            !branchIds.Order(StringComparer.Ordinal).SequenceEqual(region.Branches.IsDefault ? [] : region.Branches.Select(item => item?.BranchId ?? "").Order(StringComparer.Ordinal)))
        {
            error("parallel.collaboration.topology.branches", $"parallelCollaborationRegions.{regionEntry.Key}.branches", "Fork, rendezvous, join, and region must declare the same stable branch IDs.");
            return;
        }

        var edges = definition.ExecutionConnections?.Values.Where(edge => edge is not null).ToArray() ?? [];
        if (edges.Count(edge => edge.Target.NodeId == region.ForkNodeId) != 1)
            error("parallel.collaboration.topology.entry", $"nodes.{region.ForkNodeId}", "The fork must have one activation input.");
        var occupied = new HashSet<string>(StringComparer.Ordinal) { region.ForkNodeId, region.RendezvousNodeId, region.JoinNodeId };
        var anchors = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ParallelBranch).ToArray();
        if (anchors.Length != descriptors.Length)
            error("parallel.collaboration.topology.anchors", "nodes", "Every declared fork branch requires exactly one matching anchor.");

        foreach (var descriptor in descriptors)
        {
            if (descriptor is null || !definition.Nodes.TryGetValue(descriptor.AnchorNodeId, out var anchor) ||
                anchor?.Type != NodeTypes.ParallelBranch || anchor.ParallelBranch is not { } identity ||
                identity.ForkNodeId != region.ForkNodeId || identity.BranchId != descriptor.Id)
            {
                error("parallel.collaboration.topology.anchor", $"nodes.{region.ForkNodeId}", "Each fork descriptor must point to an anchor with matching fork and branch IDs.");
                continue;
            }
            var forkEdges = edges.Where(edge => edge.Source.NodeId == region.ForkNodeId && edge.Source.PortId == ParallelBranchLimits.PinId(descriptor.Id)).ToArray();
            if (forkEdges.Length != 1 || forkEdges[0].Target.NodeId != descriptor.AnchorNodeId || forkEdges[0].Target.PortId != "execute")
                error("parallel.collaboration.topology.fork-route", $"nodes.{region.ForkNodeId}.outputs.{descriptor.Id}", "Each fork output must activate its matching branch anchor.");
            var branchConfig = region.Branches.FirstOrDefault(item => item?.BranchId == descriptor.Id);
            var preAgents = WalkSegment(descriptor.AnchorNodeId, descriptor.Id, postRendezvous: false);
            var postAgents = WalkSegment(region.RendezvousNodeId, descriptor.Id, postRendezvous: true);
            ValidateGrants(branchConfig, descriptor.Id, preAgents, postAgents);

            List<string> WalkSegment(string startNodeId, string branchId, bool postRendezvous)
            {
                var agents = new List<string>();
                var current = startNodeId;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var arrived = false;
                var branchPin = ParallelBranchLimits.PinId(branchId);
                for (var steps = 0; steps <= definition.Nodes.Count; steps++)
                {
                    if (!seen.Add(current)) break;
                    var outgoing = edges.Where(edge => edge.Source.NodeId == current).ToArray();
                    if (postRendezvous && current == region.RendezvousNodeId)
                    {
                        var route = outgoing.SingleOrDefault(edge => edge.Source.PortId == branchPin);
                        if (route is null || outgoing.Count(edge => edge.Source.PortId == branchPin) != 1)
                            error("parallel.collaboration.topology.rendezvous-route", $"nodes.{region.RendezvousNodeId}.outputs.{branchId}", "Each rendezvous output must continue only on its matching branch pin.");
                        else if (route.Target.NodeId == region.JoinNodeId && route.Target.PortId == branchPin)
                            arrived = true;
                        else if (definition.Nodes.TryGetValue(route.Target.NodeId, out var next) && next?.Type == NodeTypes.Agent && route.Target.PortId == "execute")
                            current = route.Target.NodeId;
                        else
                            error("parallel.collaboration.topology.post-node", "executionConnections", "A rendezvous branch may continue only through Agent nodes to its matching join input.");
                    }
                    else
                    {
                        var node = definition.Nodes.GetValueOrDefault(current);
                        if (node?.Type == NodeTypes.Agent)
                        {
                            if (node.Agent?.Routes is { IsDefaultOrEmpty: false })
                                error("parallel.collaboration.topology.agent-route", $"nodes.{current}", "Agents in a collaboration branch cannot have conditional execution routes.");
                            agents.Add(current);
                        }
                        else if (!(current == startNodeId && node?.Type == NodeTypes.ParallelBranch && !postRendezvous))
                        {
                            error("parallel.collaboration.topology.segment-node", $"nodes.{current}", "A collaboration segment may contain only its anchor and Agent nodes.");
                            break;
                        }
                        if (outgoing.Length != 1) break;
                        var nextEdge = outgoing[0];
                        var segmentTargetId = postRendezvous ? region.JoinNodeId : region.RendezvousNodeId;
                        if (nextEdge.Target.NodeId == segmentTargetId)
                        {
                            if (nextEdge.Target.PortId != branchPin)
                                error("parallel.collaboration.topology.branch-pin", "executionConnections", postRendezvous
                                    ? "A branch must enter the matching join input bearing its own stable ID."
                                    : "A branch must arrive at the rendezvous input bearing its own stable ID.");
                            arrived = true;
                        }
                        else if (definition.Nodes.TryGetValue(nextEdge.Target.NodeId, out var nextNode) && nextNode?.Type == NodeTypes.Agent && nextEdge.Target.PortId == "execute")
                            current = nextEdge.Target.NodeId;
                        else
                        {
                            error("parallel.collaboration.topology.bypass", $"executionConnections", "Every fork branch must pass through its matching rendezvous and then reach its matching join input.");
                            break;
                        }
                    }
                    if (arrived) break;
                }
                if (!arrived)
                    error("parallel.collaboration.topology.incomplete", $"nodes.{startNodeId}", "Each branch must form an acyclic Agent path through its matching rendezvous to its matching join input.");
                foreach (var nodeId in seen.Where(nodeId => nodeId != region.RendezvousNodeId && nodeId != region.JoinNodeId && nodeId != region.ForkNodeId))
                    if (!occupied.Add(nodeId))
                        error("parallel.collaboration.topology.cross-branch", $"nodes.{nodeId}", "A collaboration path cannot share nodes with another branch.");
                return agents;
            }

            void ValidateGrants(ParallelCollaborationBranch? branch, string branchId,
                List<string> publishAgents, List<string> readAgents)
            {
                if (branch is null || branch.Agents.IsDefault) return;
                var publish = publishAgents.ToHashSet(StringComparer.Ordinal);
                var read = readAgents.ToHashSet(StringComparer.Ordinal);
                foreach (var grant in branch.Agents)
                {
                    if (grant is null || string.IsNullOrWhiteSpace(grant.AgentNodeId) ||
                        !definition.Nodes.TryGetValue(grant.AgentNodeId, out var grantedNode) || grantedNode?.Type != NodeTypes.Agent)
                    {
                        error("parallel.collaboration.grant.node", $"parallelCollaborationRegions.{regionEntry.Key}.branches.{branchId}", "A grant must reference an existing Agent node on this branch.");
                        continue;
                    }
                    var inPublishSegment = publish.Contains(grant.AgentNodeId);
                    var inReadSegment = read.Contains(grant.AgentNodeId);
                    if (grant.Phase == ParallelCollaborationPhases.Publish && !inPublishSegment ||
                        grant.Phase == ParallelCollaborationPhases.Read && !inReadSegment || !inPublishSegment && !inReadSegment)
                        error("parallel.collaboration.grant.phase", $"parallelCollaborationRegions.{regionEntry.Key}.branches.{branchId}.agents.{grant.AgentNodeId}", "Publish grants must target an Agent before the rendezvous; read grants must target an Agent after it on the same branch.");
                }
            }
        }

        var inRegion = occupied;
        var allAnchors = anchors.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        if (allAnchors.Any(anchor => !inRegion.Contains(anchor)))
            error("parallel.collaboration.topology.orphan", "nodes", "All branch anchors must belong to the collaboration region.");
    }

    private static void ValidateConfigurableParallelGraph(WorkflowDefinition definition,
        Action<string, string, string> error, bool allowBranchLocalRouting = false)
    {
        if (definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph)
        {
            ValidateUnifiedNestedParallelGraph(definition, error);
            return;
        }
        var forks = definition.Nodes.Where(node => node.Value?.Type == NodeTypes.ParallelFork).ToArray();
        var joins = definition.Nodes.Where(node => node.Value?.Type == NodeTypes.ParallelJoin).ToArray();
        var anchors = definition.Nodes.Where(node => node.Value?.Type == NodeTypes.ParallelBranch).ToArray();
        if (forks.Length != 1 || joins.Length != 1)
        {
            error("parallel.block.count", "nodes", "Schema 1.32 currently requires one matched parallel fork and join block.");
            return;
        }

        var forkId = forks[0].Key;
        var joinId = joins[0].Key;
        var descriptors = forks[0].Value.ParallelFork?.Branches ?? [];
        var joinConfiguration = joins[0].Value.ParallelJoin;
        if (descriptors.IsDefault || descriptors.Length is < ParallelBranchLimits.MinimumBranches or > ParallelGraphLimits.MaximumExplicitBranches ||
            joinConfiguration is null || !string.Equals(joinConfiguration.ForkNodeId, forkId, StringComparison.Ordinal))
            return;

        if (anchors.Length != descriptors.Length)
            error("parallel.anchor.count", "nodes", "Each fork branch requires exactly one matching branch anchor.");
        var edges = definition.ExecutionConnections?.Values.ToArray() ?? [];
        var occupied = new HashSet<string>(StringComparer.Ordinal);
        if (edges.Count(edge => edge.Target.NodeId == forkId) != 1)
            error("parallel.fork.entry", $"nodes.{forkId}", "A parallel fork must have exactly one activation input.");

        foreach (var descriptor in descriptors)
        {
            if (descriptor is null || !definition.Nodes.TryGetValue(descriptor.AnchorNodeId, out var anchor) ||
                anchor?.Type != NodeTypes.ParallelBranch || anchor.ParallelBranch is not { } identity ||
                identity.ForkNodeId != forkId || identity.BranchId != descriptor.Id)
                continue;

            var forkEdges = edges.Where(edge => edge.Source.NodeId == forkId &&
                edge.Source.PortId == ParallelBranchLimits.PinId(descriptor.Id)).ToArray();
            if (forkEdges.Length != 1 || forkEdges[0].Target.NodeId != descriptor.AnchorNodeId || forkEdges[0].Target.PortId != "execute")
                error("parallel.fork.route", $"nodes.{forkId}.outputs.{descriptor.Id}", "Each named fork output must activate its matching branch anchor.");

            var branchNodes = new HashSet<string>(StringComparer.Ordinal) { descriptor.AnchorNodeId };
            var branchDecisionIds = new HashSet<string>(StringComparer.Ordinal);
            var active = new HashSet<string>(StringComparer.Ordinal);
            bool Walk(string current)
            {
                if (current == joinId) return false;
                if (!active.Add(current))
                {
                    error("parallel.branch.cycle", $"nodes.{current}", "Parallel branch paths cannot contain cycles.");
                    return false;
                }
                branchNodes.Add(current);
                if (!definition.Nodes.TryGetValue(current, out var currentNode) || currentNode is null)
                {
                    active.Remove(current);
                    return false;
                }
                var outgoing = edges.Where(edge => edge.Source.NodeId == current).ToArray();
                if (currentNode.Type == NodeTypes.BooleanBranch)
                    branchDecisionIds.Add(current);
                var expectedPins = currentNode.Type switch
                {
                    NodeTypes.ParallelBranch => new[] { "then" },
                    NodeTypes.BooleanBranch when allowBranchLocalRouting => new[] { "true", "false" },
                    NodeTypes.Agent when currentNode.Agent?.Routes is not { IsDefaultOrEmpty: false } => new[] { "out" },
                    NodeTypes.McpTool when definition.SchemaVersion == WorkflowSchemaVersions.UnifiedWorkflowGraph => new[] { "then" },
                    _ => []
                };
                if (currentNode.Type != NodeTypes.ParallelBranch && currentNode.Type != NodeTypes.BooleanBranch &&
                    (currentNode.Type is not (NodeTypes.Agent or NodeTypes.McpTool) ||
                        currentNode.Type == NodeTypes.Agent && currentNode.Agent?.Routes is { IsDefaultOrEmpty: false } ||
                        currentNode.Type == NodeTypes.McpTool && definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph))
                {
                    error("parallel.branch.node", $"nodes.{current}", "A static parallel branch may contain only its anchor, supported Agent and MCP tool steps, and the schema 1.34 Boolean Branch.");
                    active.Remove(current);
                    return false;
                }
                if (outgoing.Length != expectedPins.Length || expectedPins.Any(pin => outgoing.Count(edge => edge.Source.PortId == pin) != 1))
                {
                    error("parallel.branch.path", $"nodes.{current}", currentNode.Type == NodeTypes.BooleanBranch
                        ? "Both Boolean Branch outcomes must connect to one in-branch continuation each."
                        : "Every parallel branch step must connect to exactly one following step.");
                    active.Remove(current);
                    return false;
                }
                var allComplete = true;
                foreach (var edge in outgoing)
                {
                    if (edge.Target.NodeId == joinId)
                    {
                        if (edge.Target.PortId != ParallelBranchLimits.PinId(descriptor.Id))
                            error("parallel.join.route", $"executionConnections.{descriptor.Id}", "A branch must connect to the join pin with its own stable branch ID.");
                        continue;
                    }
                    if (!definition.Nodes.TryGetValue(edge.Target.NodeId, out var targetNode) || targetNode is null ||
                        targetNode.Type is not (NodeTypes.Agent or NodeTypes.BooleanBranch or NodeTypes.McpTool) ||
                        targetNode.Type == NodeTypes.BooleanBranch && !allowBranchLocalRouting ||
                        targetNode.Type == NodeTypes.McpTool && definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph ||
                        edge.Target.PortId != "execute")
                    {
                        error("parallel.branch.node", $"nodes.{edge.Target.NodeId}", "A branch outcome must stay within its owning branch and reach its matching join.");
                        allComplete = false;
                        continue;
                    }
                    if (!Walk(edge.Target.NodeId)) allComplete = false;
                }
                active.Remove(current);
                return allComplete;
            }
            var completed = Walk(descriptor.AnchorNodeId);
            if (branchDecisionIds.Count > (allowBranchLocalRouting ? 1 : 0))
                error("parallel.branch.decision.count", $"nodes.{descriptor.AnchorNodeId}", "A static parallel branch may contain at most one Boolean Branch node.");
            if (!completed)
                error("parallel.branch.join", $"nodes.{descriptor.AnchorNodeId}", "Every parallel branch must reach the matching join.");
            foreach (var branchNode in branchNodes)
            {
                if (!occupied.Add(branchNode))
                    error("parallel.branch.overlap", $"nodes.{branchNode}", "Parallel branches cannot share Agent, Branch, or anchor nodes.");
                var incoming = edges.Where(edge => edge.Target.NodeId == branchNode).ToArray();
                if (branchNode == descriptor.AnchorNodeId
                    ? incoming.Length != 1 || incoming[0].Source.NodeId != forkId
                    : incoming.Length < 1 || incoming.Any(edge => !branchNodes.Contains(edge.Source.NodeId)))
                    error("parallel.branch.entry", $"nodes.{branchNode}", "Every branch node must be activated only from its owning branch; local reconvergence is exclusive routing.");
            }
        }

        var joinInputs = edges.Where(edge => edge.Target.NodeId == joinId).ToArray();
        if (joinInputs.Length != descriptors.Length || joinInputs.Select(edge => edge.Target.PortId).Distinct(StringComparer.Ordinal).Count() != descriptors.Length)
            error("parallel.join.inputs", $"nodes.{joinId}", "The join requires exactly one completed result from every configured branch.");
        if (edges.Count(edge => edge.Source.NodeId == joinId) != 1)
            error("parallel.join.output", $"nodes.{joinId}", "The join must continue through exactly one execution output.");
    }

    private static void ValidateUnifiedNestedParallelGraph(WorkflowDefinition definition,
        Action<string, string, string> error)
    {
        var edges = definition.ExecutionConnections?.Values.ToArray() ?? [];
        var forks = definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.ParallelFork)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var joinsByFork = definition.Nodes
            .Where(pair => pair.Value?.Type == NodeTypes.ParallelJoin)
            .GroupBy(pair => pair.Value.ParallelJoin?.ForkNodeId ?? string.Empty, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        if (forks.Count == 0)
            return;

        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var reachableForks = new List<string>();
        var pending = new Queue<string>();
        pending.Enqueue(definition.EntryNodeId);
        while (pending.TryDequeue(out var current))
        {
            if (!reachable.Add(current))
                continue;
            if (forks.ContainsKey(current))
                reachableForks.Add(current);
            foreach (var edge in edges.Where(edge => edge.Source.NodeId == current))
                pending.Enqueue(edge.Target.NodeId);
        }
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var validated = new HashSet<string>(StringComparer.Ordinal);
        var activeForks = new HashSet<string>(StringComparer.Ordinal);
        var allRegionNodes = new HashSet<string>(StringComparer.Ordinal);
        var branchOwnedNodes = new HashSet<string>(StringComparer.Ordinal);

        HashSet<string> ValidateRegion(string forkId, string? owner)
        {
            var regionNodes = new HashSet<string>(StringComparer.Ordinal) { forkId };
            if (owner is not null && !owners.TryAdd(forkId, owner))
            {
                error("parallel.nested.owner", $"nodes.{forkId}", "A nested fork must have exactly one parent-branch owner and cannot be shared or activated more than once by that owner.");
                return regionNodes;
            }
            if (!activeForks.Add(forkId))
            {
                error("parallel.branch.cycle", $"nodes.{forkId}", "Nested fork regions cannot contain execution cycles.");
                return regionNodes;
            }

            if (!forks.TryGetValue(forkId, out var fork) || fork.ParallelFork?.Branches is not { IsDefault: false } branches ||
                branches.Length is < ParallelBranchLimits.MinimumBranches or > ParallelGraphLimits.MaximumExplicitBranches)
            {
                error("parallel.fork.configuration", $"nodes.{forkId}", "A fork requires between two and eight named branches.");
                activeForks.Remove(forkId);
                return regionNodes;
            }
            if (!joinsByFork.TryGetValue(forkId, out var matchingJoins) || matchingJoins.Length != 1)
            {
                error("parallel.join.match", $"nodes.{forkId}", "Each fork must have exactly one matching join.");
                activeForks.Remove(forkId);
                return regionNodes;
            }
            var joinId = matchingJoins[0].Key;
            var join = matchingJoins[0].Value;
            if (join.ParallelJoin?.BranchIds is not { IsDefault: false } joinBranchIds ||
                !joinBranchIds.SequenceEqual(branches.Select(branch => branch.Id), StringComparer.Ordinal))
                error("parallel.join.configuration", $"nodes.{joinId}", "Join branch IDs and order must exactly match the owning fork.");

            if (owner is null && edges.Count(edge => edge.Target.NodeId == forkId) != 1)
                error("parallel.fork.entry", $"nodes.{forkId}", "A root fork must have exactly one activation input.");

            var occupied = new HashSet<string>(StringComparer.Ordinal);
            foreach (var branch in branches)
            {
                if (branch is null || !definition.Nodes.TryGetValue(branch.AnchorNodeId, out var anchor) ||
                    anchor?.Type != NodeTypes.ParallelBranch || anchor.ParallelBranch is not { } identity ||
                    identity.ForkNodeId != forkId || identity.BranchId != branch.Id)
                {
                    error("parallel.anchor.identity", $"nodes.{forkId}", "Each branch requires an anchor with the same fork and stable branch identity.");
                    continue;
                }

                var forkEdges = edges.Where(edge => edge.Source.NodeId == forkId &&
                    edge.Source.PortId == ParallelBranchLimits.PinId(branch.Id)).ToArray();
                if (forkEdges.Length != 1 || forkEdges[0].Target.NodeId != branch.AnchorNodeId || forkEdges[0].Target.PortId != "execute")
                    error("parallel.fork.route", $"nodes.{forkId}.outputs.{branch.Id}", "Each named fork output must activate its matching branch anchor.");

                var branchNodes = new HashSet<string>(StringComparer.Ordinal) { branch.AnchorNodeId };
                var decisions = new HashSet<string>(StringComparer.Ordinal);
                var path = new HashSet<string>(StringComparer.Ordinal);

                bool ContinueFrom(ConnectionDefinition edge)
                {
                    if (edge.Target.NodeId == joinId)
                    {
                        if (edge.Target.PortId != ParallelBranchLimits.PinId(branch.Id))
                            error("parallel.join.route", $"executionConnections.{branch.Id}", "A branch must connect to the join pin with its own stable branch ID.");
                        return true;
                    }
                    if (forks.ContainsKey(edge.Target.NodeId))
                    {
                        var childForkId = edge.Target.NodeId;
                        var childOwner = $"{forkId}/{branch.Id}";
                        branchNodes.Add(childForkId);
                        var childNodes = ValidateRegion(childForkId, childOwner);
                        branchNodes.UnionWith(childNodes);
                        var childJoins = joinsByFork.GetValueOrDefault(childForkId) ?? [];
                        var childJoinId = childJoins.Length == 1 ? childJoins[0].Key : null;
                        var childOutput = edges.Where(candidate => candidate.Source.NodeId == childJoinId).ToArray();
                        if (childOutput.Length != 1 || childOutput[0].Source.PortId != "then" || childOutput[0].Target.PortId != "execute")
                        {
                            error("parallel.join.output", $"nodes.{childJoinId}", "A nested join must continue through one execution output to its owning branch.");
                            return false;
                        }
                        return ContinueFrom(childOutput[0]);
                    }
                    // A For each Break may end a branch, but only as a Boolean Branch outcome: the branch's other
                    // outcome still reaches its join, and the runner cancels the in-flight siblings.
                    if (edge.Target.PortId == "execute" && definition.Nodes.TryGetValue(edge.Target.NodeId, out var breakTarget) &&
                        breakTarget?.Type == NodeTypes.Break && definition.Nodes.TryGetValue(edge.Source.NodeId, out var breakSource) &&
                        breakSource?.Type == NodeTypes.BooleanBranch && edge.Source.PortId is "true" or "false")
                    {
                        branchNodes.Add(edge.Target.NodeId);
                        return true;
                    }
                    if (!definition.Nodes.TryGetValue(edge.Target.NodeId, out var target) || target is null ||
                        target.Type is not (NodeTypes.Agent or NodeTypes.BooleanBranch or NodeTypes.McpTool or NodeTypes.WorkflowCall) ||
                        target.Type == NodeTypes.WorkflowCall &&
                            WorkflowPorts.Outputs(target).SingleOrDefault()?.DataType != WorkflowDataTypes.String ||
                        target.Type == NodeTypes.McpTool && definition.SchemaVersion != WorkflowSchemaVersions.UnifiedWorkflowGraph ||
                        edge.Target.PortId != "execute")
                    {
                        error("parallel.branch.node", $"nodes.{edge.Target.NodeId}", "A branch outcome must remain inside its owner and reach its matching join; WorkflowCall steps must return string values.");
                        return false;
                    }
                    return WalkPath(edge.Target.NodeId, isAnchor: false);
                }

                bool WalkPath(string current, bool isAnchor)
                {
                    if (!path.Add(current))
                    {
                        error("parallel.branch.cycle", $"nodes.{current}", "Parallel branch paths cannot contain cycles.");
                        return false;
                    }
                    branchNodes.Add(current);
                    if (!definition.Nodes.TryGetValue(current, out var node) || node is null)
                    {
                        path.Remove(current);
                        return false;
                    }
                    if (node.Type == NodeTypes.BooleanBranch)
                        decisions.Add(current);
                    var expectedPins = node.Type switch
                    {
                        NodeTypes.ParallelBranch when isAnchor => new[] { "then" },
                        NodeTypes.BooleanBranch => new[] { "true", "false" },
                        NodeTypes.Agent when node.Agent?.Routes is not { IsDefaultOrEmpty: false } => new[] { "out" },
                        NodeTypes.McpTool => new[] { "then" },
                        NodeTypes.WorkflowCall when WorkflowPorts.Outputs(node).SingleOrDefault()?.DataType == WorkflowDataTypes.String => new[] { "out" },
                        _ => []
                    };
                    if (expectedPins.Length == 0)
                    {
                        error("parallel.branch.node", $"nodes.{current}", "A parallel branch may contain its anchor, Agents, direct MCP tools, string-result WorkflowCalls, Boolean Branches, and nested Fork/Join regions.");
                        path.Remove(current);
                        return false;
                    }
                    var outgoing = edges.Where(edge => edge.Source.NodeId == current).ToArray();
                    if (outgoing.Length != expectedPins.Length || expectedPins.Any(pin => outgoing.Count(edge => edge.Source.PortId == pin) != 1))
                    {
                        error("parallel.branch.path", $"nodes.{current}", "Every branch step must connect each required execution output exactly once.");
                        path.Remove(current);
                        return false;
                    }
                    var completed = outgoing.All(ContinueFrom);
                    path.Remove(current);
                    return completed;
                }

                if (!WalkPath(branch.AnchorNodeId, isAnchor: true))
                    error("parallel.branch.join", $"nodes.{branch.AnchorNodeId}", "Every branch path must reach its matching join.");
                if (decisions.Count > 1)
                    error("parallel.branch.decision.count", $"nodes.{branch.AnchorNodeId}", "A parallel branch may contain at most one Boolean Branch node.");
                foreach (var nodeId in branchNodes)
                {
                    regionNodes.Add(nodeId);
                    branchOwnedNodes.Add(nodeId);
                    if (!occupied.Add(nodeId))
                        error("parallel.branch.overlap", $"nodes.{nodeId}", "Parallel branches cannot share nodes.");
                    var incoming = edges.Where(edge => edge.Target.NodeId == nodeId).ToArray();
                    if (nodeId == branch.AnchorNodeId
                        ? incoming.Length != 1 || incoming[0].Source.NodeId != forkId
                        : incoming.Length < 1 || incoming.Any(edge => !branchNodes.Contains(edge.Source.NodeId)))
                        error("parallel.branch.entry", $"nodes.{nodeId}", "Every node must be activated only from its owning branch.");
                }
            }

            var joinInputs = edges.Where(edge => edge.Target.NodeId == joinId).ToArray();
            if (joinInputs.Length != branches.Length || joinInputs.Select(edge => edge.Target.PortId).Distinct(StringComparer.Ordinal).Count() != branches.Length)
                error("parallel.join.inputs", $"nodes.{joinId}", "The join requires exactly one completed result from every configured branch.");
            if (edges.Count(edge => edge.Source.NodeId == joinId) != 1)
                error("parallel.join.output", $"nodes.{joinId}", "The join must continue through exactly one execution output.");

            regionNodes.Add(joinId);
            allRegionNodes.UnionWith(regionNodes);
            activeForks.Remove(forkId);
            validated.Add(forkId);
            return regionNodes;
        }

        foreach (var forkId in reachableForks)
        {
            if (validated.Contains(forkId))
                continue;
            var incomingSource = edges.FirstOrDefault(edge => edge.Target.NodeId == forkId)?.Source.NodeId;
            if (incomingSource is not null && branchOwnedNodes.Contains(incomingSource))
                error("parallel.nested.owner", $"nodes.{forkId}", "Every nested fork must be reachable from exactly one owning parent branch.");
            else
                ValidateRegion(forkId, owner: null);
        }
        foreach (var forkId in forks.Keys.Where(id => !reachableForks.Contains(id, StringComparer.Ordinal)))
            error("parallel.root.reachability", $"nodes.{forkId}", "Every fork region must be reachable from the workflow entry.");
        foreach (var anchor in definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.ParallelBranch))
            if (!allRegionNodes.Contains(anchor.Key))
                error("parallel.anchor.owner", $"nodes.{anchor.Key}", "Every branch anchor must belong to exactly one validated fork region.");
        foreach (var join in definition.Nodes.Where(pair => pair.Value?.Type == NodeTypes.ParallelJoin))
            if (!allRegionNodes.Contains(join.Key))
                error("parallel.join.owner", $"nodes.{join.Key}", "Every join must belong to exactly one validated fork region.");
    }

    private static bool HasCycle(IReadOnlyDictionary<string, List<string>> adjacency, IEnumerable<string> nodes)
    {
        var state = new Dictionary<string, byte>(StringComparer.Ordinal);
        bool Visit(string id)
        {
            if (state.GetValueOrDefault(id) == 1) return true;
            if (state.GetValueOrDefault(id) == 2) return false;
            state[id] = 1;
            foreach (var next in adjacency.GetValueOrDefault(id) ?? [])
                if (Visit(next)) return true;
            state[id] = 2;
            return false;
        }
        return nodes.Any(Visit);
    }

    /// <summary>
    /// The named refusal (<c>foreach.sequence.entry</c>) for a run entry that may not run a definition carrying the inline For Each
    /// Sequence marker, or null. Validation admits a correctly shaped marker so it can be edited, saved, packaged and published; this
    /// is the run-entry rule (Decision 0070, increment 2). Only <see cref="ForEachSequenceEntry.Ordinary"/> with a nonzero
    /// <paramref name="abandonGrace"/> is allowed. It is deliberately not part of <see cref="Validate"/>. Without an entry argument the
    /// call asks for the ordinary entry with no grace, which refuses every marked definition.
    /// </summary>
    public static ValidationIssue? ExecutionRefusal(WorkflowDefinition definition,
        ForEachSequenceEntry entry = ForEachSequenceEntry.Ordinary, TimeSpan? abandonGrace = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return ForEachBodySequence.ExecutionRefusal(definition, entry, abandonGrace);
    }

    /// <summary>Throws <see cref="ArgumentException"/> naming <c>foreach.sequence.entry</c> when the entry may not run the definition; otherwise does nothing.</summary>
    public static void ThrowIfExecutionRefused(WorkflowDefinition definition,
        ForEachSequenceEntry entry = ForEachSequenceEntry.Ordinary, TimeSpan? abandonGrace = null)
    {
        if (ExecutionRefusal(definition, entry, abandonGrace) is { } refusal)
            throw new WorkflowExecutionRefusedException(refusal, nameof(definition));
    }

    /// <summary>Throws <see cref="WorkflowExecutionRefusedException"/> naming <c>foreach.sequence.control</c> for pause, step, breakpoints or a paused start on a marked definition.</summary>
    public static void ThrowIfControlRefused(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (ForEachBodySequence.ControlRefusal(definition) is { } refusal)
            throw new WorkflowExecutionRefusedException(refusal, nameof(definition));
    }

    /// <summary>
    /// <see cref="ThrowIfInvalid"/> for executors and brokers inside a run. A marked definition is valid here: the run entry
    /// (<see cref="ThrowIfExecutionRefused"/>) already applied the entry rules before any executor was reached.
    /// </summary>
    public static void ThrowIfInvalidForExecution(WorkflowDefinition definition) => ThrowIfInvalid(definition);

    public static void ThrowIfInvalid(WorkflowDefinition definition)
    {
        var issues = Validate(definition);
        if (issues.Length > 0)
            throw new ArgumentException(string.Join("; ", issues.Select(i => $"{i.Code} at {i.Path}: {i.Message}")), nameof(definition));
    }

    private static bool ValidBinding(ToolBindingRequest tool) =>
        !string.IsNullOrWhiteSpace(tool.BindingId) && tool.BindingId.Length <= 128 &&
        ValidHash(tool.ContractHash) && (tool.DescriptionHash is null || ValidHash(tool.DescriptionHash));

    /// <summary>
    /// The problem with the source wired into a nested-object or list-of-objects make pin, or null. An object pin needs <c>SourceShape</c> to be
    /// compatible with the field's shape; a list pin needs a get that carries an item shape equal to the field's element shape.
    /// </summary>
    private static JsonObjectShapes.ShapeProblem? CheckMakePinSource(WorkflowDefinition definition, JsonObjectFieldShape field, PortReference source)
    {
        const string Guidance = "read it with a Get of a shaped Input or connect a shaped Input, child Output or Make object";
        if (JsonObjectShapes.IsObjectField(field))
        {
            if (JsonObjectShapes.SourceShape(definition, source) is not { } provided)
                return new(JsonObjectShapes.MakePinShapeCode, $"Field '{field.Id}' is a nested object and its pin needs a source that declares a shape; {Guidance}. Project and merge results carry no shape.");
            return JsonObjectShapes.CheckCompatible(provided, field.Shape!) is { } mismatch
                ? new("object.shape.incompatible", $"The connected source shape is not compatible with the nested object '{field.Id}'. {mismatch}")
                : null;
        }
        if (source.PortId != "out" || !definition.Nodes.TryGetValue(source.NodeId, out var sourceNode) ||
            sourceNode is not { Type: NodeTypes.ObjectGet, ObjectGet: { ItemShape: { } itemShape, Path: null, DataType: WorkflowDataTypes.JsonArray } })
            return new(JsonObjectShapes.MakePinShapeCode, $"Field '{field.Id}' is a list of objects and its pin needs a Get of a shaped list that carries its item shape; connect a Get of an array of objects.");
        return field.ElementShape!.Equals(itemShape)
            ? null
            : new("object.shape.incompatible", $"The item shape of the connected get does not match the element shape of the list of objects '{field.Id}'. The make field and the get must declare the same fields, names and order.");
    }

    private static JsonObjectShape? IncomingShape(WorkflowDefinition definition, string nodeId, string portId) =>
        definition.Connections.Values.FirstOrDefault(edge => edge?.Kind == "data" && edge.Target?.NodeId == nodeId && edge.Target.PortId == portId) is { } incoming
            ? JsonObjectShapes.SourceShape(definition, incoming.Source)
            : null;

    private static bool HasSupportedWorkflowCallContract(WorkflowDefinition definition)
    {
        if (definition.Nodes is null ||
            !definition.Nodes.TryGetValue(definition.EntryNodeId, out var input) || input?.Type != NodeTypes.Input ||
            definition.Nodes.Values.Count(node => node?.Type == NodeTypes.Output) != 1)
            return false;

        var output = definition.Nodes.Values.Single(node => node?.Type == NodeTypes.Output)!;
        var inputType = WorkflowPorts.Outputs(input).SingleOrDefault()?.DataType;
        var outputType = WorkflowPorts.Inputs(output).SingleOrDefault()?.DataType;
        return (inputType is "string" or "json") && (outputType is "string" or "json");
    }

    private static bool ValidStringCondition(StringCondition? condition) => condition is not null &&
        (condition.Operator is "equals" or "contains" or "starts-with" or "is-empty") && condition.Operand is not null &&
        condition.Operand.Length <= 1024 && (condition.Operator != "is-empty" || condition.Operand.Length == 0);

    private static string? ValidateLoopRegion(WorkflowDefinition definition, IReadOnlyDictionary<string, int> incoming,
        Action<string, string, string> error)
    {
        var loops = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.Loop).Select(entry => entry.Key).ToArray();
        var bodyAnchors = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.LoopBody).Select(entry => entry.Key).ToArray();
        if (loops.Length == 0)
        {
            if (bodyAnchors.Length > 0) error("loop.body.unexpected", "nodes", "Loop body anchors require one bounded loop node.");
            return null;
        }

        if (loops.Length != 1 || bodyAnchors.Length != 1)
        {
            error("loop.count", "nodes", "A workflow may contain one bounded loop and its single loop-body anchor.");
            return null;
        }
        if (definition.SchemaVersion is not ("1.17" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph or WorkflowSchemaVersions.UnifiedWorkflowGraph)) error("loop.schema", "nodes", "Bounded loops require schema 1.17 or later.");

        var unsupportedControls = definition.Nodes.Where(entry => entry.Value?.Type is NodeTypes.Condition or NodeTypes.Merge or
            NodeTypes.Approval or NodeTypes.ParallelFork or NodeTypes.ParallelBranch or NodeTypes.ParallelJoin or NodeTypes.Terminate).Select(entry => entry.Key).ToArray();
        if (unsupportedControls.Length > 0)
            error("loop.control.nesting", "nodes", "This bounded-loop version supports one linear body; nested conditions, approvals, merges, and parallel blocks are not supported.");

        var loopId = loops[0];
        var anchorId = bodyAnchors[0];
        var bodyEdges = definition.Connections.Where(entry => entry.Value?.Source?.NodeId == loopId && entry.Value?.Source?.PortId == "body").ToArray();
        if (bodyEdges.Length != 1 || bodyEdges[0].Value?.Target?.NodeId != anchorId)
        {
            error("loop.body.start", $"nodes.{loopId}.body", "Connect the loop body output to its loop-body anchor.");
            return null;
        }

        var allowedBodyTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            NodeTypes.LoopBody, NodeTypes.Uppercase, NodeTypes.Reverse, NodeTypes.TextTemplate,
            NodeTypes.WorkflowValue, NodeTypes.Agent, NodeTypes.McpTool
        };
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = anchorId;
        string? backConnection = null;
        while (visited.Add(current) && visited.Count <= definition.Nodes.Count)
        {
            if (!definition.Nodes.TryGetValue(current, out var bodyNode) || bodyNode is null || !allowedBodyTypes.Contains(bodyNode.Type))
            {
                error("loop.body.node", $"nodes.{current}", "A loop body may contain only its anchor, text operations, workflow values, agents, or MCP tools.");
                break;
            }
            if (current != anchorId && bodyNode.Type == NodeTypes.LoopBody)
            {
                error("loop.body.anchor", $"nodes.{current}", "The loop-body anchor can appear only at the beginning of the loop body.");
                break;
            }

            var outgoing = definition.Connections.Where(entry => entry.Value?.Source?.NodeId == current).ToArray();
            if (outgoing.Length != 1)
            {
                error("loop.body.path", $"nodes.{current}", "Each loop-body node must connect to exactly one next node or back to the loop input.");
                break;
            }
            if (outgoing[0].Value?.Target?.NodeId == loopId)
            {
                if (outgoing[0].Value?.Target?.PortId != "in")
                    error("loop.body.return", $"connections.{outgoing[0].Key}", "The loop body must return to the loop input pin.");
                backConnection = outgoing[0].Key;
                break;
            }
            if (outgoing[0].Value?.Target?.NodeId is not { } target) break;
            current = target;
        }
        if (backConnection is null)
            error("loop.body.return", $"nodes.{loopId}", "The loop body must form one linear path that returns to the loop input.");

        var loopInputs = definition.Connections.Where(entry => entry.Value?.Target?.NodeId == loopId && entry.Value?.Target?.PortId == "in").ToArray();
        if (loopInputs.Length != 2 || backConnection is null || !loopInputs.Any(entry => entry.Key == backConnection) ||
            loopInputs.Count(entry => entry.Key != backConnection) != 1 || incoming.GetValueOrDefault(loopId) != 2)
            error("loop.input", $"nodes.{loopId}.in", "The loop input requires exactly one initial value and one return connection from its body.");

        return backConnection;
    }

    private static bool ValidParameterId(string id) => id.Length is > 0 and <= 64 &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static bool ValidChannelId(string? id) => id is { Length: > 0 and <= 64 } && id[0] is >= 'a' and <= 'z' &&
        id.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '.');

    private static bool ValidJsonPointer(string? pointer)
    {
        try { WorkflowJsonPointer.Parse(pointer!); return true; }
        catch (ArgumentException) { return false; }
    }

    private static bool ValidTextTemplate(PromptTemplate? template, IReadOnlyDictionary<string, WorkflowParameterDefinition> parameters) =>
        template is { Parts.IsDefault: false, Parts.Length: >= 1 and <= 64 } &&
        template.Parts.Sum(part => (long)(part?.Value?.Length ?? 0)) <= 8192 &&
        template.Parts.All(part => part is not null && part.Value is not null && part.Value.Length <= 8192 &&
            (part.Kind is "literal" or "input" or "parameter") && (part.Kind != "parameter" || parameters.ContainsKey(part.Value)));

    private static bool ValidJsonProjection(JsonProjectionConfiguration? projection)
    {
        if (projection is not { Fields.IsDefault: false, Fields.Length: >= 1 and <= JsonProjectionLimits.MaximumFields } ||
            projection.Fields.Select(field => field?.Name).Distinct(StringComparer.Ordinal).Count() != projection.Fields.Length)
            return false;

        var nodeCount = 0;
        long configurationCharacters = 0;
        foreach (var field in projection.Fields)
        {
            if (field is null || string.IsNullOrWhiteSpace(field.Name) || field.Name.Length > JsonProjectionLimits.MaximumNameCharacters ||
                !ValidJsonPointer(field.Pointer) || field.ValueType is not (null or "any" or "string" or "number" or "integer" or "boolean" or "object" or "array" or "null") ||
                field.ValueType is not null && field.ValueSchema is not null)
                return false;

            configurationCharacters += field.Name.Length + field.Pointer.Length;
            if (field.ValueSchema is not null && !ValidJsonValueSchema(field.ValueSchema, 1, ref nodeCount, ref configurationCharacters))
                return false;
        }
        return configurationCharacters <= JsonProjectionLimits.MaximumConfigurationCharacters;
    }

    private static bool ValidJsonValueSchema(JsonValueSchema? schema, int depth, ref int nodeCount, ref long configurationCharacters)
    {
        if (schema is null || depth > JsonProjectionLimits.MaximumSchemaDepth || ++nodeCount > JsonProjectionLimits.MaximumSchemaNodes ||
            schema.Type is not ("any" or "string" or "number" or "integer" or "boolean" or "object" or "array" or "null"))
            return false;
        configurationCharacters += schema.Type.Length;
        if (configurationCharacters > JsonProjectionLimits.MaximumConfigurationCharacters) return false;

        if (schema.Type == "object")
        {
            if (schema.Properties is not { } properties || properties.IsDefault || properties.Length > JsonProjectionLimits.MaximumFields || schema.Items is not null ||
                properties.Select(property => property?.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
                return false;
            foreach (var property in properties)
            {
                if (property is null || string.IsNullOrWhiteSpace(property.Name) || property.Name.Length > JsonProjectionLimits.MaximumNameCharacters ||
                    !ValidJsonPointer(property.Pointer)) return false;
                configurationCharacters += property.Name.Length + property.Pointer.Length;
                if (configurationCharacters > JsonProjectionLimits.MaximumConfigurationCharacters ||
                    !ValidJsonValueSchema(property.Schema, depth + 1, ref nodeCount, ref configurationCharacters)) return false;
            }
            return true;
        }

        if (schema.Type == "array")
            return schema.Properties is null && schema.Items is not null && ValidJsonValueSchema(schema.Items, depth + 1, ref nodeCount, ref configurationCharacters);

        return schema.Properties is null && schema.Items is null;
    }

    private static void ValidateParallelRegion(WorkflowDefinition definition, Action<string, string, string> error)
    {
        var forks = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ParallelFork).Select(entry => entry.Key).ToArray();
        var joins = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ParallelJoin).Select(entry => entry.Key).ToArray();
        var branchNodes = definition.Nodes.Where(entry => entry.Value?.Type == NodeTypes.ParallelBranch).Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        if (forks.Length == 0 && joins.Length == 0 && branchNodes.Count == 0) return;
        if (definition.SchemaVersion is not ("1.14" or "1.15" or "1.16" or "1.19" or "1.22" or "1.21" or "1.20" or "1.18" or "1.17" or WorkflowSchemaVersions.AgentGraphFunctionTools or WorkflowSchemaVersions.AgentParameterBindings or WorkflowSchemaVersions.AgentExecutionRoutes or WorkflowSchemaVersions.IntegerGraph or WorkflowSchemaVersions.ConfigurableParallelGraph or WorkflowSchemaVersions.CollaborativeParallelGraph or WorkflowSchemaVersions.BranchLocalParallelGraph or WorkflowSchemaVersions.PhasedCollaborativeParallelGraph)) error("parallel.schema", "nodes", "Parallel blocks require schema 1.14.");
        var multiBlock = definition.SchemaVersion is "1.20" or "1.22" or "1.21";
        if (forks.Length == 0 || forks.Length != joins.Length || joins.Length != branchNodes.Count / 2 ||
            !multiBlock && forks.Length != 1 || forks.Length > ParallelGraphLimits.MaximumBlocks)
        {
            error("parallel.pair", "nodes", multiBlock
                ? $"Schemas 1.20 and 1.21 support up to {ParallelGraphLimits.MaximumBlocks} matched parallel fork and join blocks."
                : "This schema supports one matched parallel fork and join block.");
            return;
        }

        var usedBranches = new HashSet<string>(StringComparer.Ordinal);
        var usedJoins = new HashSet<string>(StringComparer.Ordinal);
        var connections = definition.Connections.Values.ToArray();
        foreach (var forkId in forks)
        {
            var branchJoins = new HashSet<string>(StringComparer.Ordinal);
            var approvalBearingBranches = 0;
            foreach (var branchPort in new[] { "branch_1", "branch_2" })
            {
                var firstEdges = connections.Where(edge => edge.Source.NodeId == forkId && edge.Source.PortId == branchPort).ToArray();
                if (firstEdges.Length != 1 || !branchNodes.Contains(firstEdges[0].Target.NodeId))
                {
                    error("parallel.branch.start", $"nodes.{forkId}.{branchPort}", "Each fork output must begin with its own parallel branch node.");
                    continue;
                }

                var current = firstEdges[0].Target.NodeId;
                var pathNodes = new HashSet<string>(StringComparer.Ordinal);
                var reachedJoin = false;
                var branchContainsNestedApproval = false;
                while (pathNodes.Add(current) && pathNodes.Count <= definition.Nodes.Count)
                {
                    usedBranches.Add(current);
                    if (current != firstEdges[0].Target.NodeId && branchNodes.Contains(current))
                    {
                        error("parallel.branch.nested", $"nodes.{current}", "A parallel branch path cannot contain another branch anchor.");
                        break;
                    }
                    var outgoing = connections.Where(edge => edge.Source.NodeId == current).ToArray();
                    if (outgoing.Length != 1)
                    {
                        error("parallel.branch.path", $"nodes.{current}", "Each parallel branch must form one path to its matching join input.");
                        break;
                    }
                    var edge = outgoing[0];
                    if (joins.Contains(edge.Target.NodeId, StringComparer.Ordinal))
                    {
                        if (edge.Target.PortId != branchPort)
                            error("parallel.branch.target", $"connections.{edge.Target.PortId}", "A branch must connect to the join input with the same branch number.");
                        branchJoins.Add(edge.Target.NodeId);
                        reachedJoin = true;
                        break;
                    }
                    if (!definition.Nodes.TryGetValue(edge.Target.NodeId, out var target) || target is null ||
                        target.Type is NodeTypes.Input or NodeTypes.Output or NodeTypes.Condition or NodeTypes.Merge or NodeTypes.Approval or NodeTypes.ParallelFork or NodeTypes.ParallelJoin ||
                        !definition.Nodes.TryGetValue(current, out var source) || source is null ||
                        WorkflowPorts.Outputs(source).Length != 1 || WorkflowPorts.Outputs(source)[0].DataType != "string")
                    {
                        error("parallel.branch.node", $"nodes.{edge.Target.NodeId}", "Parallel paths may contain only ordinary string-processing nodes.");
                        break;
                    }
                    branchContainsNestedApproval |= target.Type == NodeTypes.WorkflowCall && ContainsNestedApproval(target.WorkflowCall?.Definition, 0);
                    current = edge.Target.NodeId;
                }
                if (branchContainsNestedApproval) approvalBearingBranches++;
                if (!reachedJoin) error("parallel.branch.incomplete", $"nodes.{forkId}.{branchPort}", "Every parallel branch must reach a matching join input.");
            }

            if (branchJoins.Count != 1)
                error("parallel.pair", $"nodes.{forkId}", "Both branches of a fork must reach the same unique join.");
            else if (!usedJoins.Add(branchJoins.Single()))
                error("parallel.pair", $"nodes.{forkId}", "Each parallel join must be paired with exactly one fork.");
            if (approvalBearingBranches > 1)
                error("parallel.approval.concurrent", $"nodes.{forkId}", "Both parallel branches cannot contain nested approvals because this run can suspend at only one approval request at a time.");
        }
        if (branchNodes.Except(usedBranches, StringComparer.Ordinal).Any())
            error("parallel.branch.orphan", "nodes", "Every parallel branch node must belong to a fork-to-join block.");
        if (joins.Except(usedJoins, StringComparer.Ordinal).Any())
            error("parallel.join.orphan", "nodes", "Every parallel join must be paired with the same fork's two branches.");

        if (forks.Length > 1)
        {
            var reachable = forks.ToDictionary(id => id, id => ReachableNodes(id, connections), StringComparer.Ordinal);
            var sequential = forks.SelectMany((left, index) => forks.Skip(index + 1).Select(right => (left, right)))
                .All(pair => reachable[pair.left].Contains(pair.right) || reachable[pair.right].Contains(pair.left));
            if (!sequential)
                error("parallel.blocks.order", "nodes", "Multiple parallel blocks must be sequential; nested or independently concurrent blocks are not supported.");
        }
    }

    private static HashSet<string> ReachableNodes(string start, IReadOnlyList<ConnectionDefinition> connections)
    {
        var outgoing = connections.GroupBy(edge => edge.Source.NodeId)
            .ToDictionary(group => group.Key, group => group.Select(edge => edge.Target.NodeId).ToArray(), StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(start);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current) || !outgoing.TryGetValue(current, out var next)) continue;
            foreach (var node in next) pending.Push(node);
        }
        return visited;
    }

    private static bool ContainsNestedApproval(WorkflowDefinition? definition, int depth)
    {
        if (definition is null || depth >= WorkflowCallLimits.MaximumDepth) return false;
        return definition.Nodes.Values.Any(node => node?.Type == NodeTypes.Approval ||
            node?.WorkflowCall?.Definition is { } child && ContainsNestedApproval(child, depth + 1));
    }

    private static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
