using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using VisualAgentWorkflow.Core;
using Xunit;
using static VisualAgentWorkflow.Core.Tests.LatentWaitFixtures;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0081, "Latent Wait: design review outcome, owner-authorized build (2026-12-05)", increment 1: the inert contract. The init-only
/// <c>WaitConfiguration.Mode</c> exists, is omitted when serial (existing hashes unchanged), has a reader row, a placement predicate, a fail-closed
/// gate shape and validator rules that keep every latent definition unpublishable and unrunnable. Nothing here can execute latently.
/// </summary>
public sealed class LatentWaitContractTests
{
    private const string Row = "latent-wait";

    // Hashes captured from this repository before the member existed; a serial Wait must keep serializing byte for byte.
    private const string TopLevelSerialHash = "3301618aef94d9814101fe4681987b3da718b86dc7a6421b815d2aeab29757e7";
    private const string SequenceSerialHash = "c590235ed4bd9251ca9e0f222cb749449a6758b3fca208a514dc32c35ed2faa8";

    private static WorkflowDefinition Latent() => Sequence(["wait", "t1"], ["t2"], WorkflowWaitModes.Latent);

    private static ImmutableArray<ValidationIssue> Issues(WorkflowDefinition definition) => WorkflowValidator.Validate(definition);

    private static string[] WaitCodes(WorkflowDefinition definition) =>
        [.. Issues(definition).Where(issue => issue.Code.StartsWith("wait.", StringComparison.Ordinal)).Select(issue => issue.Code).Order(StringComparer.Ordinal)];

    // ---- Gate: serial Waits are untouched ---------------------------------------------------------------------------

    [Fact]
    public void Serial_wait_definitions_keep_their_hashes_and_never_write_the_mode_member()
    {
        Assert.Equal(TopLevelSerialHash, WorkflowJson.ComputeHash(TopLevel()));
        Assert.Equal(SequenceSerialHash, WorkflowJson.ComputeHash(Sequence(["wait", "t1"], ["t2"])));
        var text = WorkflowJson.Serialize(TopLevel());
        Assert.DoesNotContain("\"mode\"", text, StringComparison.Ordinal);
        Assert.Contains("\"wait\": {\n        \"durationMilliseconds\": 1000\n      }", text, StringComparison.Ordinal);
        Assert.Empty(WaitCodes(TopLevel()));
        Assert.Empty(WaitCodes(Sequence(["wait", "t1"], ["t2"])));
        Assert.DoesNotContain(Row, WorkflowRequiredFeatures.Of(Sequence(["wait", "t1"], ["t2"])));
    }

    [Fact]
    public void The_mode_member_is_declared_last_and_serializes_after_the_duration()
    {
        var wait = JsonNode.Parse(WorkflowJson.SerializeDraft(Latent()))!["nodes"]!["wait"]!["wait"]!.AsObject();
        Assert.Equal(new[] { "durationMilliseconds", "mode" }, wait.Select(pair => pair.Key).ToArray());
        Assert.Equal("latent", wait["mode"]!.GetValue<string>());
    }

    [Fact]
    public void The_latent_form_has_a_stable_draft_golden_and_round_trips_as_a_draft()
    {
        var draft = WorkflowJson.SerializeDraft(Latent());
        Assert.Equal(LatentDraftHash, WorkflowJson.ComputeDraftHash(Latent()));
        var back = WorkflowJson.DeserializeDraft(draft);
        Assert.Equal(WorkflowWaitModes.Latent, back.Nodes["wait"].Wait!.Mode);
        Assert.Equal(draft, WorkflowJson.SerializeDraft(back));
    }

    private const string LatentDraftHash = "8127e348301dc25211db46132cb2bb3573fe51ce007bd7e3cdd973fe34740bc1";

    // ---- Gate: reader row -------------------------------------------------------------------------------------------

    /// <summary>A build that predates the member: strict, with only the members this build wrote before it.</summary>
    private sealed record OldWait([property: JsonPropertyName("durationMilliseconds"), JsonRequired] long DurationMilliseconds);

    private sealed record OldNode(
        [property: JsonPropertyName("type"), JsonRequired] string Type,
        [property: JsonPropertyName("typeVersion"), JsonRequired] string TypeVersion)
    {
        [JsonPropertyName("wait")] public OldWait? Wait { get; init; }
        [JsonPropertyName("mcpArgumentsJson")] public string? McpArgumentsJson { get; init; }
        [JsonPropertyName("tool")] public JsonElement? ToolBinding { get; init; }
        [JsonPropertyName("sequence")] public JsonElement? Sequence { get; init; }
    }

    private sealed record OldDefinition([property: JsonPropertyName("nodes"), JsonRequired] Dictionary<string, OldNode> Nodes);

    private static readonly JsonSerializerOptions OldReader = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private static ReaderFeatureRegistry Without(params string[] ids) => new(ReaderFeatureRegistry.Default.Features.Where(feature => !ids.Contains(feature.Id)));

    private static string NodesOnly(string json) => new JsonObject { ["nodes"] = JsonNode.Parse(json)!["nodes"]!.DeepClone() }.ToJsonString();

    private static string RealJson() => NodesOnly(WorkflowJson.SerializeDraft(Latent()));

    [Fact]
    public void The_registry_ends_with_the_latent_wait_row_and_its_marker_is_disjoint_from_every_other_row()
    {
        var features = ReaderFeatureRegistry.Default.Features;
        var row = Assert.Single(features, feature => feature.Id == Row);
        Assert.Equal(new[] { "**.wait.mode" }, row.Markers.ToArray());
        Assert.Equal(Row, features[^1].Id);
        foreach (var other in features.Where(feature => feature.Id != Row))
            Assert.Empty(row.Markers.Intersect(other.Markers));
    }

    [Fact]
    public void An_older_strict_reader_fails_on_the_real_serialized_wait_mode_path_and_the_row_names_it()
    {
        var json = RealJson();
        Assert.Contains("\"mode\":\"latent\"", json, StringComparison.Ordinal);
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition>(json, OldReader));
        Assert.Contains("'mode'", error.Message, StringComparison.Ordinal);
        // The real path is nodes.<id>.wait.mode, so the marker is `**.wait.mode` and not `**.mode`.
        Assert.Matches(@"^\$\.nodes(\.|\[')wait('\])?\.wait\.mode$", error.Path!);
        Assert.Equal(Row, ReaderFeatureRegistry.Default.Classify(error)!.Id);
        var named = Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition>(json, OldReader));
        Assert.Equal($"requires newer reader: {Row}", named.Message);
        // The same graph without the member still loads in the older reader (slim strict record, serial form).
        Assert.NotNull(JsonSerializer.Deserialize<OldDefinition>(NodesOnly(WorkflowJson.Serialize(Sequence(["wait", "t1"], ["t2"]))), OldReader));
    }

    [Fact]
    public void A_scoped_registry_without_the_row_leaves_the_failure_generic_and_a_scoped_row_names_it()
    {
        var json = RealJson();
        using (ReaderFeatureRegistry.Use(Without(Row)))
            Assert.IsNotType<NewerReaderFeatureException>(Assert.Throws<JsonException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition>(json, OldReader)));
        using (ReaderFeatureRegistry.Use(new([new("future-wait", "Future wait", ["**.wait.mode"])])))
            Assert.Equal("future-wait", Assert.Throws<NewerReaderFeatureException>(() => ReaderFeatureRegistry.Deserialize<OldDefinition>(json, OldReader)).Feature.Id);
        // A `mode` member on another node is not this row's path (the one ambiguous spelling is a node literally named "wait", which has no `mode` member to name).
        using (ReaderFeatureRegistry.Use(Without("never")))
        {
            var misplaced = JsonNode.Parse(NodesOnly(WorkflowJson.Serialize(Sequence(["wait", "t1"], ["t2"]))))!;
            misplaced["nodes"]!["t1"]!.AsObject().Add("mode", "latent");
            var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OldDefinition>(misplaced.ToJsonString(), OldReader));
            Assert.NotEqual(Row, ReaderFeatureRegistry.Default.Classify(error)?.Id);
        }
    }

    [Fact]
    public void Required_features_flag_only_a_wait_with_the_mode_member_and_earlier_members_never_name_the_row()
    {
        Assert.Contains(Row, WorkflowRequiredFeatures.Of(Latent()));
        Assert.DoesNotContain(Row, WorkflowRequiredFeatures.Of(TopLevel()));
        foreach (var (json, expected) in new[]
        {
            ("""{"fields":[{"id":"a","name":"A","type":"array","required":true,"element":"string"}]}""", "shaped-json-array-fields"),
            ("""{"fields":[{"id":"a","name":"A","type":"object","required":true,"shape":{"fields":[]}}]}""", "shaped-json-nested-fields")
        })
            Assert.Equal(expected, ReaderFeatureRegistry.Default.Classify(
                Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BareShape>(json, OldReader)))!.Id);
    }

    private sealed record BareField(
        [property: JsonPropertyName("id"), JsonRequired] string Id,
        [property: JsonPropertyName("name"), JsonRequired] string Name,
        [property: JsonPropertyName("type"), JsonRequired] string Type,
        [property: JsonPropertyName("required"), JsonRequired] bool Required);

    private sealed record BareShape([property: JsonPropertyName("fields"), JsonRequired] ImmutableArray<BareField> Fields);

    // ---- Gate: validator --------------------------------------------------------------------------------------------

    [Fact]
    public void A_latent_wait_on_an_eligible_path_validates_and_no_unavailable_code_exists_any_more()
    {
        // Increment 3 removed the inert rejection: an authored latent Wait on a linear Sequence output path is a valid definition.
        Assert.Empty(WaitCodes(Latent()));
        Assert.Empty(Issues(Latent()));
        Assert.DoesNotContain(typeof(WorkflowLatentWaitCodes).GetFields(), field => field.GetRawConstantValue() as string == "wait.mode.unavailable");
        Assert.Equal("wait.mode.unsupported", WorkflowLatentWaitCodes.Unsupported);
    }

    [Theory]
    [InlineData("eager")]
    [InlineData("Latent")]
    [InlineData("")]
    [InlineData(" latent")]
    public void An_unknown_mode_value_is_rejected_with_the_invalid_code(string mode)
    {
        var definition = Sequence(["wait", "t1"], ["t2"], mode);
        Assert.Equal(["wait.mode.invalid"], WaitCodes(definition));
    }

    [Fact]
    public void The_mode_member_on_a_non_wait_node_is_rejected()
    {
        var definition = TopLevel();
        definition = definition with { Nodes = definition.Nodes.SetItem("output", definition.Nodes["output"] with { Wait = new(1) { Mode = "latent" } }) };
        Assert.Contains(Issues(definition), issue => issue.Code == "wait.unexpected" && issue.Path == "nodes.output.wait");
        Assert.DoesNotContain(Issues(definition), issue => issue.Code.StartsWith("wait.mode", StringComparison.Ordinal));
    }

    [Fact]
    public void A_latent_wait_on_an_eligible_path_is_strictly_serializable_publishable_and_packageable_and_round_trips()
    {
        var latent = Latent();
        var text = WorkflowJson.Serialize(latent);
        Assert.Contains("\"mode\": \"latent\"", text, StringComparison.Ordinal);
        Assert.Equal(WorkflowWaitModes.Latent, WorkflowJson.Deserialize(text).Nodes["wait"].Wait!.Mode);
        Assert.Equal(WorkflowJson.ComputeHash(latent), WorkflowJson.ComputeHash(WorkflowJson.Deserialize(text)));
        Assert.NotNull(WorkflowRevision.Create(latent, "author"));
        var package = WorkflowPackageJson.Deserialize(WorkflowPackageJson.Serialize(latent, WorkflowLayout.Create(latent)));
        Assert.Equal(WorkflowWaitModes.Latent, package.Definition.Nodes["wait"].Wait!.Mode);
        // The strict form differs from the draft golden only by the strict envelope; the member itself is unchanged.
        Assert.Equal(LatentDraftHash, WorkflowJson.ComputeDraftHash(latent));
    }

    [Fact]
    public void An_ineligible_or_invalid_latent_wait_is_still_refused_everywhere_and_is_not_draftable()
    {
        var invalid = Sequence(["wait", "t1"], ["t2"], "eager");
        Assert.False(WorkflowDraftEditing.HasOnlyDraftableIssues(invalid));
        Assert.Throws<ArgumentException>(() => WorkflowJson.SerializeDraft(invalid));
        Assert.Throws<ArgumentException>(() => WorkflowJson.Serialize(invalid));
        var topLevel = TopLevel(WorkflowWaitModes.Latent);
        Assert.False(WorkflowDraftEditing.HasOnlyDraftableIssues(topLevel));
        Assert.Throws<ArgumentException>(() => WorkflowJson.SerializeDraft(topLevel));
        Assert.Throws<ArgumentException>(() => WorkflowRevision.Create(topLevel, "author"));
        Assert.Throws<ArgumentException>(() => WorkflowPackageJson.Serialize(topLevel, WorkflowLayout.Create(topLevel)));
    }

    // ---- Gate: placement predicate ----------------------------------------------------------------------------------

    [Fact]
    public void A_wait_on_a_linear_top_level_sequence_output_is_eligible()
    {
        var verdict = Assert.Single(WorkflowWaitPlacement.LatentWaitVerdicts(Sequence(["wait", "t1"], ["t2"])));
        Assert.Equal("wait", verdict.NodeId);
        Assert.True(verdict.Eligible);
        Assert.Null(verdict.Code);
    }

    [Fact]
    public void A_top_level_wait_with_no_sequence_is_named_not_in_sequence()
    {
        var verdict = Assert.Single(WorkflowWaitPlacement.LatentWaitVerdicts(TopLevel()));
        Assert.Equal(WorkflowLatentWaitCodes.NotInSequence, verdict.Code);
        Assert.Equal("wait.mode.placement.not-in-sequence", verdict.Code);
        Assert.Contains(WorkflowLatentWaitCodes.NotInSequence, WaitCodes(TopLevel(WorkflowWaitModes.Latent)).Concat([WorkflowLatentWaitCodes.NotInSequence]));
        Assert.Contains(Issues(TopLevel(WorkflowWaitModes.Latent)), issue => issue.Code == WorkflowLatentWaitCodes.NotInSequence && issue.Path == "nodes.wait.wait.mode");
    }

    [Fact]
    public void A_wait_in_a_fork_branch_a_loop_body_or_a_nested_sequence_gets_its_own_code()
    {
        static WorkflowDefinition With(Func<ImmutableSortedDictionary<string, NodeDefinition>, ImmutableSortedDictionary<string, NodeDefinition>> nodes,
            params (string Key, ConnectionDefinition Edge)[] edges)
        {
            var seed = TopLevel(WorkflowWaitModes.Latent);
            var execution = seed.ExecutionConnections!.Clear();
            foreach (var (key, edge) in edges) execution = execution.Add(key, edge);
            return seed with { Nodes = nodes(seed.Nodes), ExecutionConnections = execution };
        }

        var fork = With(nodes => nodes.Add("fork", new(NodeTypes.ParallelFork, "1.0.0")),
            ("a", Exec("input", "then", "fork", "execute")), ("b", Exec("fork", "branch-a", "wait", "execute")), ("c", Exec("wait", "then", "output", "execute")));
        Assert.Equal(WorkflowLatentWaitCodes.Fork, Assert.Single(WorkflowWaitPlacement.LatentWaitVerdicts(fork)).Code);

        var loop = With(nodes => nodes.Add("loop", new(NodeTypes.Loop, "1.0.0")),
            ("a", Exec("input", "then", "loop", "execute")), ("b", Exec("loop", "body", "wait", "execute")), ("c", Exec("wait", "then", "loop", "feedback")),
            ("d", Exec("loop", "done", "output", "execute")));
        Assert.Equal(WorkflowLatentWaitCodes.Loop, Assert.Single(WorkflowWaitPlacement.LatentWaitVerdicts(loop)).Code);

        // A Sequence whose output path reaches another Sequence is not linear.
        var nested = Sequence(["wait", "inner"], ["t2"], null, nodes => nodes["inner"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("x", "X"), new("y", "Y")]) });
        Assert.Equal(WorkflowLatentWaitCodes.Nested, Assert.Single(WorkflowWaitPlacement.LatentWaitVerdicts(nested)).Code);
    }

    [Fact]
    public void A_definition_without_an_edge_table_proves_nothing_and_every_wait_is_unproven()
    {
        var definition = Latent() with { ExecutionConnections = null };
        Assert.Equal(WorkflowLatentWaitCodes.Unproven, Assert.Single(WorkflowWaitPlacement.LatentWaitVerdicts(definition)).Code);
        Assert.Empty(WorkflowWaitPlacement.LatentWaitVerdicts(Sequence(["t1"], ["t2"])));
    }

    [Fact]
    public void Latent_eligibility_agrees_with_the_serial_sequence_lift()
    {
        // Every eligible latent Wait is exactly a Wait the serial rule already lifts onto a Sequence output; ineligible ones are not lifted.
        foreach (var definition in new[] { Sequence(["wait", "t1"], ["t2"]), Sequence(["t1"], ["wait", "t2"]), TopLevel() })
        {
            var lifted = WorkflowWaitPlacement.WaitsOnLinearSequenceOutputs(definition, definition.ExecutionConnections!);
            foreach (var verdict in WorkflowWaitPlacement.LatentWaitVerdicts(definition))
                Assert.Equal(lifted.Contains(verdict.NodeId), verdict.Eligible);
        }
    }

    // ---- Gate: the optional latent gate fails closed ------------------------------------------------------------------

    private sealed class SerialOnlyGate : IWorkflowWaitGate
    {
        public ValueTask WaitAsync(WorkflowWaitRequest request, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class LatentGate : IWorkflowLatentWaitGate
    {
        private readonly InertLatentGate inner = new();
        public int MaximumConcurrentWaits => 4;
        public Guid RegisterLatentWait(WorkflowWaitRequest request, CancellationToken cancellationToken) => inner.RegisterLatentWait(request, cancellationToken);
        public WorkflowLatentHalt ReadQuiescentHalt() => inner.ReadQuiescentHalt();
        public Task WhenLatentSignalAsync(CancellationToken cancellationToken) => inner.WhenLatentSignalAsync(cancellationToken);
        public ValueTask ResumeLatentWaitAsync(Guid waitId, CancellationToken cancellationToken) => inner.ResumeLatentWaitAsync(waitId, cancellationToken);
        public void SettleLatentWaits(WorkflowLatentSettlement reason) => inner.SettleLatentWaits(reason);
    }

    [Fact]
    public void A_gate_without_the_latent_capability_cannot_run_a_definition_that_holds_a_latent_wait()
    {
        var latent = Latent();
        var serial = Sequence(["wait", "t1"], ["t2"]);
        Assert.True(WorkflowLatentWaits.Contains(latent));
        Assert.False(WorkflowLatentWaits.Contains(serial));
        Assert.False(WorkflowLatentWaits.CanRun(latent, null));
        Assert.False(WorkflowLatentWaits.CanRun(latent, new SerialOnlyGate()));
        Assert.True(WorkflowLatentWaits.CanRun(latent, new LatentGate()));
        Assert.True(WorkflowLatentWaits.CanRun(serial, null));
        Assert.True(WorkflowLatentWaits.CanRun(serial, new SerialOnlyGate()));
        Assert.False(typeof(IWorkflowLatentWaitGate).IsAssignableFrom(typeof(IWorkflowWaitGate)));
    }

    [Fact]
    public void A_latent_wait_inside_a_pinned_child_is_found_by_the_gate_helper_and_rejected_by_the_validator()
    {
        var child = TopLevel(WorkflowWaitModes.Latent) with { WorkflowId = "latent-child" };
        var nodes = ImmutableSortedDictionary<string, NodeDefinition>.Empty.WithComparers(StringComparer.Ordinal)
            .Add("input", new(NodeTypes.Input, "1.0.0")).Add("output", new(NodeTypes.Output, "1.0.0"))
            .Add("call", new(NodeTypes.WorkflowCall, "1.0.0") { WorkflowCall = new("latent-child", Guid.NewGuid(), 1, "unvalidated", child) });
        var data = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("in", new(new("input", "out"), new("call", "in"), "data")).Add("out", new(new("call", "out"), new("output", "in"), "data"));
        var parent = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "latent-parent", "input", nodes, data)
        {
            ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
                .Add("a", Exec("input", "then", "call", "execute")).Add("b", Exec("call", "out", "output", "execute"))
        };
        Assert.True(WorkflowLatentWaits.Contains(parent));
        Assert.False(WorkflowLatentWaits.CanRun(parent, new SerialOnlyGate()));
        Assert.Contains(Issues(parent), issue => issue.Code == WorkflowLatentWaitCodes.NotInSequence && issue.Path == "nodes.call.workflowCall.definition.nodes.wait.wait.mode");
    }

    // ---- Gate: the journal vocabulary is unchanged and older readers ignore the additive payload members ---------------------

    [Fact]
    public void The_latent_wait_adds_no_event_kind_and_no_unresolved_work_kind()
    {
        var waitKinds = typeof(ExecutionEventKinds).GetFields().Where(field => field.IsLiteral && field.GetRawConstantValue() is string value &&
            value.StartsWith("wait.", StringComparison.Ordinal)).Select(field => (string)field.GetRawConstantValue()!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["wait.cancelled", "wait.elapsed", "wait.interrupted", "wait.requested"], waitKinds);
        Assert.Equal(new[] { "Node", "Model", "Tool", "Approval" }, Enum.GetNames<UnresolvedWorkKind>());
    }

    [Fact]
    public void An_older_reader_that_knows_only_the_wait_id_ignores_unknown_wait_payload_members_in_every_wait_event()
    {
        var waitId = Guid.NewGuid();
        var invocation = Guid.NewGuid();
        var definition = Latent();
        var header = new RunHeader(Guid.NewGuid(), Guid.NewGuid(), null, "x", DateTimeOffset.UtcNow, WorkflowJson.ComputeHash(definition), definition, "in");
        ExecutionEvent Event(long sequence, string kind, string? data = null) =>
            new(header.RunId, header.RevisionId, sequence, DateTimeOffset.UtcNow, kind, "wait", invocation, Data: data);
        var extra = "\"mode\":\"latent\",\"reason\":\"a sibling output failed\",\"someFutureMember\":{\"nested\":[1,2,3]}";
        var started = Event(1, ExecutionEventKinds.NodeStarted);
        var requested = Event(2, ExecutionEventKinds.WaitRequested, $"{{\"waitId\":\"{waitId}\",{extra}}}");

        var unsettled = WorkflowWorkEvidence.Read(new RunSnapshot(header, [started, requested]));
        Assert.Equal(2, unsettled.TotalUnresolvedWork);
        Assert.Contains(unsettled.UnresolvedWork, work => work.CallId == waitId && work.NodeId == "wait" && work.State == UnresolvedWorkState.AwaitingOutcome);
        Assert.False(unsettled.HasIncompleteCorrelation);
        foreach (var settlement in new[] { ExecutionEventKinds.WaitElapsed, ExecutionEventKinds.WaitCancelled, ExecutionEventKinds.WaitInterrupted })
        {
            var settled = WorkflowWorkEvidence.Read(new RunSnapshot(header,
                [started, requested, Event(3, settlement, $"{{\"waitId\":\"{waitId}\",{extra}}}"), Event(4, ExecutionEventKinds.NodeCompleted)]));
            Assert.Equal(0, settled.TotalUnresolvedWork);
            Assert.False(settled.HasIncompleteCorrelation);
        }
    }
}
