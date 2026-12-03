using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Slice (b) unblocker 8 (decision 0070): pass-scoped sequence.* evidence is readable only by a reader that opted in.
/// Histories are synthetic; no production run records this shape yet.
/// </summary>
public sealed class ForEachSequenceEvidenceGateTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-seq-gate-" + Guid.NewGuid());
    private IWorkflowRunStore Store(bool sqlite) =>
        sqlite ? new SqliteWorkflowRunStore(Path.Combine(directory, "runs.sqlite3")) : new FileRunJournal(directory);

    private static WorkflowRevision Revision()
    {
        var nodes = new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"a\",\"b\"]") },
            ["each"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String },
            ["body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        };
        var data = new Dictionary<string, ConnectionDefinition>
        {
            ["items-each"] = new(new("items", "out"), new("each", "array"), "data"),
            ["item-output"] = new(new("each", "item"), new("output", "in"), "data")
        };
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "gate", "input",
            nodes.ToImmutableSortedDictionary(StringComparer.Ordinal), data.ToImmutableSortedDictionary(StringComparer.Ordinal))
        {
            ExecutionConnections = new Dictionary<string, ConnectionDefinition>
            {
                ["start"] = new(new("input", "then"), new("each", "execute"), "execution"),
                ["body-start"] = new(new("each", "body"), new("body", "execute"), "execution"),
                ["body-return"] = new(new("body", "then"), new("each", "feedback"), "execution"),
                ["complete"] = new(new("each", "completed"), new("output", "execute"), "execution")
            }.ToImmutableSortedDictionary(StringComparer.Ordinal)
        };
        return WorkflowRevision.Create(definition, "test");
    }

    private static ExecutionEvent Event(RunSnapshot run, long sequence, string kind, string? scope) =>
        new(run.Header.RunId, run.Header.RevisionId, sequence, DateTimeOffset.UtcNow, kind) { ScopeId = scope };

    private static RunSnapshot Seed(IWorkflowRunStore store, params string?[] sequenceScopes) =>
        Seed(store, Revision(), sequenceScopes);

    private static RunSnapshot Seed(IWorkflowRunStore store, WorkflowRevision revision, params string?[] sequenceScopes)
    {
        var run = store.Create(revision, "go");
        var events = new List<ExecutionEvent> { Event(run, 1, ExecutionEventKinds.Started, null) };
        foreach (var scope in sequenceScopes)
            events.Add(Event(run, events.Count + 1, ExecutionEventKinds.SequenceStarted, scope));
        return store.Append(run.Header.RunId, 0, events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_default_reader_refuses_pass_scoped_sequence_evidence_with_the_named_reason_after_reopen(bool sqlite)
    {
        var seeded = Seed(Store(sqlite), "each/1");
        var reopened = Store(sqlite).Get(seeded.Header.RunId)!;

        Assert.True(ForEachSequenceEvidenceGate.ContainsPassScopedSequenceEvidence(reopened));
        var assessment = WorkflowCheckpointRecovery.Assess(reopened, null);
        Assert.False(assessment.CanResume);
        Assert.StartsWith(ForEachSequenceEvidenceGate.ReasonCode, assessment.Reason);
        Assert.Equal(ForEachSequenceEvidenceGate.RefusalReason, assessment.Reason);
    }

    [Fact]
    public void An_opted_in_reader_does_not_refuse_with_the_gate_reason()
    {
        var run = Seed(Store(true), "each/1", "each/2");

        var assessment = WorkflowCheckpointRecovery.Assess(run, null, allowForEachSequencePassEvidence: true);

        Assert.False(assessment.CanResume);
        Assert.DoesNotContain(ForEachSequenceEvidenceGate.ReasonCode, assessment.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("each/1/call")]
    [InlineData("each/0")]
    [InlineData("each/x")]
    [InlineData("other/1")]
    [InlineData("each")]
    public void Root_child_call_and_unrelated_scopes_are_not_the_gated_shape(string? scope)
    {
        var run = Seed(Store(true), scope);

        Assert.False(ForEachSequenceEvidenceGate.ContainsPassScopedSequenceEvidence(run));
        Assert.DoesNotContain(ForEachSequenceEvidenceGate.ReasonCode, WorkflowCheckpointRecovery.Assess(run, null).Reason);
    }

    /// <summary>
    /// The root holds For Each <c>each</c>, a nested For Each <c>inner</c> in its body, and in that body a pinned call <c>call</c>
    /// whose child holds its own For Each <c>each</c>. Only the definitions matter to the gate; the histories are synthetic.
    /// </summary>
    private static WorkflowRevision NestedRevision()
    {
        var child = Revision();
        var nodes = new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"a\",\"b\"]") },
            ["inner-items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"1\",\"2\"]") },
            ["each"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String },
            ["inner"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String },
            ["body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["inner-body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["call"] = new(NodeTypes.WorkflowCall, "1.0.0")
            {
                WorkflowCall = new(child.Definition.WorkflowId, child.RevisionId, 1, child.ContentHash, child.Definition)
            },
            ["done-text"] = new(NodeTypes.StringConstant, "1.0.0") { StringConstant = new("done") },
            ["output"] = new(NodeTypes.Output, "1.0.0")
        };
        var data = new Dictionary<string, ConnectionDefinition>
        {
            ["items-each"] = new(new("items", "out"), new("each", "array"), "data"),
            ["items-inner"] = new(new("inner-items", "out"), new("inner", "array"), "data"),
            ["item-call"] = new(new("inner", "item"), new("call", "in"), "data"),
            ["result"] = new(new("done-text", "out"), new("output", "in"), "data")
        };
        var definition = new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "gate-nested", "input",
            nodes.ToImmutableSortedDictionary(StringComparer.Ordinal), data.ToImmutableSortedDictionary(StringComparer.Ordinal))
        {
            ExecutionConnections = new Dictionary<string, ConnectionDefinition>
            {
                ["start"] = new(new("input", "then"), new("each", "execute"), "execution"),
                ["body-start"] = new(new("each", "body"), new("body", "execute"), "execution"),
                ["enter-inner"] = new(new("body", "then"), new("inner", "execute"), "execution"),
                ["inner-start"] = new(new("inner", "body"), new("inner-body", "execute"), "execution"),
                ["process"] = new(new("inner-body", "then"), new("call", "execute"), "execution"),
                ["inner-return"] = new(new("call", "out"), new("inner", "feedback"), "execution"),
                ["body-return"] = new(new("inner", "completed"), new("each", "feedback"), "execution"),
                ["complete"] = new(new("each", "completed"), new("output", "execute"), "execution")
            }.ToImmutableSortedDictionary(StringComparer.Ordinal)
        };
        return WorkflowRevision.Create(definition, "test");
    }

    [Theory]
    [InlineData("each/1/inner/2")]
    [InlineData("inner/3/each/1")]
    [InlineData("each/2/other/1")]
    [InlineData("call/each/1")]
    [InlineData("each/1/call/each/2")]
    [InlineData("each/01/inner/2")]
    [InlineData("each/1/inner/0")]
    [InlineData("each/1/unknown/each/1")]
    public void Nested_and_child_level_pass_scoped_sequence_evidence_is_the_gated_shape(string scope)
    {
        var run = Seed(Store(true), NestedRevision(), scope);

        Assert.True(ForEachSequenceEvidenceGate.ContainsPassScopedSequenceEvidence(run));
        Assert.Equal(ForEachSequenceEvidenceGate.RefusalReason, WorkflowCheckpointRecovery.Assess(run, null).Reason);
    }

    [Theory]
    [InlineData("call")]
    [InlineData("each/1/call")]
    [InlineData("each/2/inner/1/call")]
    [InlineData("each/1/call/other/1")]
    [InlineData("inner/0/each/x")]
    [InlineData("each/1/inner")]
    [InlineData("each/1/unknown")]
    [InlineData("other/1/inner/01")]
    public void Child_call_sequence_evidence_under_a_pass_and_scopes_without_a_canonical_pass_are_not_the_gated_shape(string scope)
    {
        var run = Seed(Store(true), NestedRevision(), scope);

        Assert.False(ForEachSequenceEvidenceGate.ContainsPassScopedSequenceEvidence(run));
        Assert.DoesNotContain(ForEachSequenceEvidenceGate.ReasonCode, WorkflowCheckpointRecovery.Assess(run, null).Reason);
    }

    [Fact]
    public void Non_sequence_events_in_a_pass_scope_are_not_the_gated_shape()
    {
        var store = Store(true);
        var run = store.Create(Revision(), "go");
        run = store.Append(run.Header.RunId, 0, [Event(run, 1, ExecutionEventKinds.Started, null),
            Event(run, 2, ExecutionEventKinds.NodeStarted, "each/1")]);

        Assert.False(ForEachSequenceEvidenceGate.ContainsPassScopedSequenceEvidence(run));
    }

    [Fact]
    public void Host_option_defaults_off()
    {
        Assert.False(new CheckpointWorkflowHostOptions().AllowForEachSequencePassEvidence);
        Assert.False(new CheckpointWorkflowHostOptions(AllowForEachCheckpointRecovery: true).AllowForEachSequencePassEvidence);
    }

    [Fact]
    public async Task Resume_through_a_default_host_fails_closed_on_pass_scoped_sequence_evidence_and_an_opted_in_host_does_not()
    {
        var store = new SqliteWorkflowRunStore(Path.Combine(directory, "host.sqlite3"));
        RunSnapshot saved;
        await using (var host = new CheckpointWorkflowHost(store, new(AllowForEachCheckpointRecovery: true)))
            saved = await host.StartAsync(PureRevision(), "go", 2);
        var checkpoint = store.GetCheckpoint(saved.Header.RunId)!;
        store.Append(saved.Header.RunId, saved.Events.Length,
            [Event(saved, saved.Events.Length + 1, ExecutionEventKinds.SequenceStarted, "each/1")]);

        await using (var older = new CheckpointWorkflowHost(new SqliteWorkflowRunStore(Path.Combine(directory, "host.sqlite3")),
            new(AllowForEachCheckpointRecovery: true)))
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                older.ResumeAsync(saved.Header.RunId, checkpoint.Native.CheckpointId));
            Assert.Equal(ForEachSequenceEvidenceGate.RefusalReason, refused.Message);
        }
        await using var optedIn = new CheckpointWorkflowHost(new SqliteWorkflowRunStore(Path.Combine(directory, "host.sqlite3")),
            new(AllowForEachCheckpointRecovery: true, AllowForEachSequencePassEvidence: true));
        var other = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            optedIn.ResumeAsync(saved.Header.RunId, checkpoint.Native.CheckpointId));
        Assert.DoesNotContain(ForEachSequenceEvidenceGate.ReasonCode, other.Message);
    }

    private static WorkflowRevision PureRevision()
    {
        var revision = Revision();
        var nodes = revision.Definition.Nodes.SetItem("upper", new(NodeTypes.Uppercase, "1.0.0"))
            .SetItem("rev", new(NodeTypes.Reverse, "1.0.0"));
        var data = revision.Definition.Connections.Remove("item-output")
            .Add("item-upper", new(new("each", "item"), new("upper", "in"), "data"))
            .Add("upper-rev", new(new("upper", "out"), new("rev", "in"), "data"))
            .Add("rev-output", new(new("rev", "out"), new("output", "in"), "data"));
        return WorkflowRevision.Create(revision.Definition with { Nodes = nodes, Connections = data }, "test");
    }

    public void Dispose() { try { Directory.Delete(directory, true); } catch (IOException) { } }
}
