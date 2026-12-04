using System.Collections.Concurrent;
using System.Collections.Immutable;
using VisualAgentWorkflow.AgentFramework;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0070, "Studio extract-to-child action: review outcome (2026-12-03)": the one-step flow against a real SQLite catalog,
/// with a fault-injecting wrapper for the failure and retry boundaries.
/// </summary>
public sealed class WorkflowChildExtractionFlowTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-extract-flow-" + Guid.NewGuid());
    private SqliteWorkflowCatalog Sqlite => new(Path.Combine(directory, "workflows.db"), "extract-flow");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }

    private static ConnectionDefinition Execution(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "execution");

    private static ConnectionDefinition Data(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "data");

    /// <summary>The invalid shape: a For Each over three items whose body holds an inline Sequence with two deterministic routes reading <c>item</c>.</summary>
    internal static WorkflowDefinition InlineParent(string workflowId = "inline-parent", bool secondInput = false) =>
        WithSecondInput(Base(workflowId), secondInput);

    /// <summary>The Sequence's second route reads the For Each index (as text) as well as the item: two outside values, which the planner refuses.</summary>
    private static WorkflowDefinition WithSecondInput(WorkflowDefinition parent, bool secondInput) => !secondInput ? parent : parent with
    {
        Nodes = parent.Nodes.Add("index-text", new(NodeTypes.IntegerToString, "1.0.0")),
        Connections = parent.Connections.SetItem("item-upper", Data("index-text", "out", "upper", "in"))
            .Add("index-link", Data("each", "index", "index-text", "in"))
    };

    private static WorkflowDefinition Base(string workflowId) => new(
        WorkflowSchemaVersions.UnifiedWorkflowGraph, workflowId, "input",
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["items"] = new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"a\",\"b\",\"c\"]") },
            ["each"] = new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String },
            ["body"] = new(NodeTypes.LoopBody, "1.0.0"),
            ["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "Agent"), new("second", "Transform")]) },
            ["agent"] = new(NodeTypes.Agent, "1.0.0", Agent: new("fixture", null, "Process input", [])),
            ["upper"] = new(NodeTypes.SequenceUppercase, "1.0.0"),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        }.ToImmutableSortedDictionary(),
        new Dictionary<string, ConnectionDefinition>
        {
            ["items-each"] = Data("items", "out", "each", "array"),
            ["item-agent"] = Data("each", "item", "agent", "in"),
            ["item-upper"] = Data("each", "item", "upper", "in"),
            ["result"] = Data("agent", "out", "output", "in")
        }.ToImmutableSortedDictionary())
    {
        ExecutionConnections = new Dictionary<string, ConnectionDefinition>
        {
            ["start"] = Execution("input", "then", "each", "execute"),
            ["body-start"] = Execution("each", "body", "body", "execute"),
            ["body-sequence"] = Execution("body", "then", "sequence", "execute"),
            ["sequence-first"] = Execution("sequence", "then.first", "agent", "execute"),
            ["sequence-second"] = Execution("sequence", "then.second", "upper", "execute"),
            ["first-return"] = Execution("agent", "out", "each", "feedback"),
            ["second-return"] = Execution("upper", "then", "each", "feedback"),
            ["complete"] = Execution("each", "completed", "output", "execute")
        }.ToImmutableSortedDictionary()
    };

    private sealed class FaultingCatalog(IWorkflowDesignCatalog inner) : IWorkflowDesignCatalog
    {
        public Func<Exception?>? FailSave { get; set; }
        public Func<Exception?>? FailPublish { get; set; }
        public Func<PublishedWorkflowRevision, PublishedWorkflowRevision>? AlterPublished { get; set; }
        public ConcurrentQueue<string> Calls { get; } = new();

        public Task<WorkflowDraft?> GetDraftAsync(string workflowId) => inner.GetDraftAsync(workflowId);
        public Task<IReadOnlyList<WorkflowDraft>> ListDraftsAsync() => inner.ListDraftsAsync();
        public Task<WorkflowDraft> SaveDraftAsync(WorkflowDefinition definition, long expectedGeneration) => inner.SaveDraftAsync(definition, expectedGeneration);
        public async Task<PublishedWorkflowRevision> PublishAsync(string workflowId, long expectedGeneration)
        {
            Calls.Enqueue("publish:" + workflowId);
            if (FailPublish?.Invoke() is { } fault) throw fault;
            var published = await inner.PublishAsync(workflowId, expectedGeneration);
            return AlterPublished?.Invoke(published) ?? published;
        }
        public Task<PublishedWorkflowRevision?> GetRevisionAsync(Guid revisionId) => inner.GetRevisionAsync(revisionId);
        public Task<IReadOnlyList<PublishedWorkflowRevision>> ListRevisionsAsync(string workflowId) => inner.ListRevisionsAsync(workflowId);
        public Task<WorkflowDraft> RestoreDraftAsync(string workflowId, Guid revisionId, long expectedGeneration) => inner.RestoreDraftAsync(workflowId, revisionId, expectedGeneration);
        public Task<WorkflowDraft> ActivateAsync(string workflowId, Guid revisionId, long expectedGeneration) => inner.ActivateAsync(workflowId, revisionId, expectedGeneration);
        public Task<IReadOnlyList<WorkflowAuditEntry>> ReadAuditAsync(string workflowId) => inner.ReadAuditAsync(workflowId);
        public Task<WorkflowDesign?> GetDesignAsync(string workflowId) => inner.GetDesignAsync(workflowId);
        public Task<WorkflowLayout?> GetRevisionLayoutAsync(Guid revisionId) => inner.GetRevisionLayoutAsync(revisionId);
        public Task<WorkflowDesign> SaveDesignAsync(WorkflowDefinition definition, WorkflowLayout layout, long expectedGeneration)
        {
            Calls.Enqueue("save:" + definition.WorkflowId);
            if (FailSave?.Invoke() is { } fault) throw fault;
            return inner.SaveDesignAsync(definition, layout, expectedGeneration);
        }
    }

    private static WorkflowChildExtractionRequest Request(WorkflowDefinition parent, string childId = "extracted-child", string? label = null,
        WorkflowLayout? layout = null)
    {
        layout ??= WorkflowLayout.Create(parent);
        return new(parent, layout, "sequence", childId, label, WorkflowJson.ComputeDraftHash(parent), WorkflowLayoutJson.ComputeHash(layout, parent));
    }

    private static async Task<string[]> WorkflowIds(IWorkflowCatalog catalog) => [.. (await catalog.ListDraftsAsync()).Select(d => d.Definition.WorkflowId).Order()];

    [Fact]
    public async Task The_invalid_inline_draft_becomes_a_valid_parent_and_a_published_child_and_the_parent_runs_and_publishes()
    {
        var catalog = Sqlite;
        var parent = InlineParent();
        await catalog.SaveDesignAsync(parent, WorkflowLayout.Create(parent), 0); // an invalid draft is saveable
        Assert.Contains(WorkflowValidator.Validate(parent), issue => issue.Code == "foreach.sequence.unsupported");

        var outcome = await new WorkflowChildExtractionFlow(catalog).ExtractAsync(Request(parent, label: "Process item"));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal((1, "extracted-child"), (outcome.Version, outcome.ChildWorkflowId));
        Assert.Empty(WorkflowValidator.Validate(outcome.Definition!));
        WorkflowLayoutJson.Validate(outcome.Layout!, outcome.Definition!);
        Assert.Equal("Process item", outcome.Layout!.Nodes[outcome.CallNodeId!].Label);
        var call = outcome.Definition!.Nodes[outcome.CallNodeId!].WorkflowCall!;
        var publication = Assert.Single(await catalog.ListRevisionsAsync("extracted-child"));
        Assert.Equal((publication.Revision.RevisionId, publication.Version), (call.RevisionId, call.Version));
        Assert.Equal(publication.Revision.ContentHash, call.ContentHash);
        Assert.Empty(WorkflowValidator.Validate(publication.Revision.Definition));
        Assert.Equal(["extracted-child", "inline-parent"], await WorkflowIds(catalog));

        // The valid parent saves, publishes and runs end to end through the existing runner.
        var savedParent = await catalog.SaveDesignAsync(outcome.Definition!, outcome.Layout!, 1);
        var parentRevision = await catalog.PublishAsync("inline-parent", savedParent.Draft.Generation);
        var inputs = new ConcurrentQueue<string>();
        var result = await new WorkflowRunner(agents: new EchoAgent(inputs)).ExecuteWithOutcomeAsync(Guid.NewGuid(), parentRevision.Revision, "start", null,
            _ => ValueTask.CompletedTask).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(result.Failed);
        Assert.Equal("c", result.Output);
        Assert.Equal(["a", "b", "c"], inputs);
    }

    private sealed class EchoAgent(ConcurrentQueue<string> inputs) : IAgentNodeExecutor
    {
        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([new("fixture", "Fixture", "fixture", false)]);

        public Task<string> ExecuteAsync(NodeInvocationContext invocation, string input, CancellationToken cancellationToken = default)
        {
            inputs.Enqueue(input);
            return Task.FromResult(input);
        }
    }

    [Fact]
    public async Task A_refused_plan_writes_nothing()
    {
        var catalog = new FaultingCatalog(Sqlite);
        var parent = InlineParent(secondInput: true); // two outside values would have to cross into the child

        var outcome = await new WorkflowChildExtractionFlow(catalog).ExtractAsync(Request(parent));

        Assert.Equal(WorkflowChildExtractionStatus.Refused, outcome.Status);
        Assert.Contains(outcome.Diagnostics, diagnostic => diagnostic.Code == WorkflowChildExtractionCodes.MultipleCrossingInputs);
        Assert.StartsWith("Nothing was written.", outcome.Message, StringComparison.Ordinal);
        Assert.Empty(catalog.Calls);
        Assert.Empty(await catalog.ListDraftsAsync());
    }

    [Fact]
    public void Only_a_sequence_on_a_for_each_body_path_has_a_region()
    {
        var parent = InlineParent();

        Assert.Equal("each", WorkflowChildExtractionFlow.FindForEachOwner(parent, "sequence"));
        Assert.Equal(["agent", "sequence", "upper"], WorkflowChildExtractionFlow.DeriveRegion(parent, "sequence").ToArray());
        Assert.Null(WorkflowChildExtractionFlow.FindForEachOwner(parent, "agent"));
        Assert.Null(WorkflowChildExtractionFlow.FindForEachOwner(parent, "each"));
        var preview = WorkflowChildExtractionFlow.Preview(parent, WorkflowLayout.Create(parent), "agent", "child");
        Assert.False(preview.CanExtract);
        Assert.Equal(WorkflowChildExtractionFlowCodes.NoRegion, Assert.Single(preview.Diagnostics).Code);
        // A Sequence outside any For Each (here: the For Each's completed route) has no owner either.
        var outside = parent with { ExecutionConnections = parent.ExecutionConnections!.Remove("body-sequence").Remove("body-start")
            .Add("start-sequence", Execution("input", "then", "sequence", "execute")).Remove("start") };
        Assert.Null(WorkflowChildExtractionFlow.FindForEachOwner(outside, "sequence"));
    }

    [Fact]
    public async Task A_parent_with_another_problem_is_refused_before_anything_is_written()
    {
        var catalog = new FaultingCatalog(Sqlite);
        var parent = InlineParent();
        parent = parent with { Connections = parent.Connections.Remove("items-each") }; // the For Each array is unwired

        var outcome = await new WorkflowChildExtractionFlow(catalog).ExtractAsync(Request(parent));

        Assert.Equal(WorkflowChildExtractionStatus.Refused, outcome.Status);
        Assert.Contains(outcome.Diagnostics, diagnostic => diagnostic.Code == WorkflowChildExtractionCodes.BindParentInvalid);
        Assert.Empty(catalog.Calls);
    }

    [Fact]
    public async Task A_parent_edited_after_the_dialog_opened_is_refused_before_anything_is_written()
    {
        var catalog = new FaultingCatalog(Sqlite);
        var parent = InlineParent();
        var opened = Request(parent);
        var edited = parent with { Nodes = parent.Nodes.SetItem("items", parent.Nodes["items"] with { ArrayLiteral = new(WorkflowDataTypes.String, "[\"x\"]") }) };
        var changedLayout = WorkflowLayout.Create(parent) with { Nodes = WorkflowLayout.Create(parent).Nodes.SetItem("agent", new(new(1, 2), "Moved")) };

        var staleDefinition = await new WorkflowChildExtractionFlow(catalog).ExtractAsync(opened with { Parent = edited, ParentLayout = WorkflowLayout.Create(edited) });
        var staleLayout = await new WorkflowChildExtractionFlow(catalog).ExtractAsync(opened with { ParentLayout = changedLayout });

        Assert.Equal(WorkflowChildExtractionStatus.ParentChanged, staleDefinition.Status);
        Assert.Equal(WorkflowChildExtractionStatus.ParentChanged, staleLayout.Status);
        Assert.Empty(catalog.Calls);
    }

    [Fact]
    public async Task An_id_used_by_a_different_workflow_is_never_overwritten_and_suggests_the_next_free_slug()
    {
        var catalog = new FaultingCatalog(Sqlite);
        var other = WorkflowTemplates.Create("uppercase") with { WorkflowId = "extracted-child" };
        var taken = await catalog.SaveDesignAsync(other, WorkflowLayout.Create(other), 0);
        await catalog.SaveDesignAsync(other with { WorkflowId = "extracted-child-2" }, WorkflowLayout.Create(other), 0);

        var outcome = await new WorkflowChildExtractionFlow(catalog).ExtractAsync(Request(InlineParent()));

        Assert.Equal(WorkflowChildExtractionStatus.IdInUse, outcome.Status);
        Assert.Equal("extracted-child-3", outcome.SuggestedChildId);
        Assert.Contains("Nothing was written", outcome.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("publish:extracted-child", catalog.Calls);
        var unchanged = (await catalog.GetDraftAsync("extracted-child"))!;
        Assert.Equal(taken.Draft.Generation, unchanged.Generation);
        Assert.Equal(WorkflowJson.ComputeDraftHash(other), WorkflowJson.ComputeDraftHash(unchanged.Definition));
        Assert.Empty(await catalog.ListRevisionsAsync("extracted-child"));
    }

    [Fact]
    public async Task A_failure_while_saving_the_child_reports_that_nothing_was_written()
    {
        var catalog = new FaultingCatalog(Sqlite) { FailSave = () => new IOException("disk full") };

        var outcome = await new WorkflowChildExtractionFlow(catalog).ExtractAsync(Request(InlineParent()));

        Assert.Equal(WorkflowChildExtractionStatus.NotSaved, outcome.Status);
        Assert.Contains("nothing was written", outcome.Message, StringComparison.Ordinal);
        Assert.Contains("disk full", outcome.Message, StringComparison.Ordinal);
        Assert.Empty(await catalog.ListDraftsAsync());
    }

    [Fact]
    public async Task A_publish_failure_leaves_the_saved_draft_and_the_retry_reuses_it_without_a_second_id()
    {
        var catalog = new FaultingCatalog(Sqlite) { FailPublish = () => new InvalidOperationException("publish refused") };
        var flow = new WorkflowChildExtractionFlow(catalog);
        var request = Request(InlineParent());

        var failed = await flow.ExtractAsync(request);

        Assert.Equal(WorkflowChildExtractionStatus.SavedNotPublished, failed.Status);
        Assert.Equal("Child draft extracted-child was saved; nothing published: publish refused", failed.Message);
        Assert.Null(failed.Definition);
        Assert.Empty(await catalog.ListRevisionsAsync("extracted-child"));

        catalog.FailPublish = null;
        var retried = await flow.ExtractAsync(request);

        Assert.True(retried.Succeeded, retried.Message);
        Assert.True(retried.ReusedChild);
        Assert.Equal(1, retried.Version);
        Assert.Equal(["extracted-child"], await WorkflowIds(catalog));
        Assert.Single(await catalog.ListRevisionsAsync("extracted-child"));
    }

    [Fact]
    public async Task A_published_revision_that_differs_from_the_plan_is_not_bound_and_the_retry_reuses_the_genuine_one()
    {
        var catalog = new FaultingCatalog(Sqlite)
        {
            AlterPublished = published => published with { Revision = WorkflowRevision.Create(WorkflowTemplates.Create("uppercase") with { WorkflowId = "extracted-child" }, "forged") }
        };
        var flow = new WorkflowChildExtractionFlow(catalog);
        var request = Request(InlineParent());

        var failed = await flow.ExtractAsync(request);

        Assert.Equal(WorkflowChildExtractionStatus.PublishedNotBound, failed.Status);
        Assert.StartsWith("Workflow extracted-child version 1 was published but your graph was not updated", failed.Message, StringComparison.Ordinal);
        Assert.Null(failed.Definition);

        catalog.AlterPublished = null;
        var retried = await flow.ExtractAsync(request);

        Assert.True(retried.Succeeded, retried.Message);
        Assert.True(retried.ReusedChild);
        Assert.Equal(["extracted-child"], await WorkflowIds(catalog));
        Assert.Single(await catalog.ListRevisionsAsync("extracted-child"));
        Assert.Equal(1, catalog.Calls.Count(call => call == "publish:extracted-child"));
    }

    [Fact]
    public async Task A_saved_child_whose_content_was_edited_since_is_an_id_collision_not_a_reuse()
    {
        var catalog = Sqlite;
        var flow = new WorkflowChildExtractionFlow(new FaultingCatalog(catalog) { FailPublish = () => new InvalidOperationException("stop") });
        var request = Request(InlineParent());
        await flow.ExtractAsync(request);
        var saved = (await catalog.GetDesignAsync("extracted-child"))!;
        var edited = saved.Draft.Definition with { Nodes = saved.Draft.Definition.Nodes.Remove("upper"),
            Connections = saved.Draft.Definition.Connections.RemoveRange(saved.Draft.Definition.Connections.Where(p => p.Value.Target.NodeId == "upper" || p.Value.Source.NodeId == "upper").Select(p => p.Key)),
            ExecutionConnections = saved.Draft.Definition.ExecutionConnections!.RemoveRange(saved.Draft.Definition.ExecutionConnections.Where(p => p.Value.Target.NodeId == "upper" || p.Value.Source.NodeId == "upper").Select(p => p.Key)) };
        await catalog.SaveDraftAsync(edited, saved.Draft.Generation);

        var outcome = await new WorkflowChildExtractionFlow(catalog).ExtractAsync(request);

        Assert.Equal(WorkflowChildExtractionStatus.IdInUse, outcome.Status);
        Assert.Equal("extracted-child-2", outcome.SuggestedChildId);
    }
}
