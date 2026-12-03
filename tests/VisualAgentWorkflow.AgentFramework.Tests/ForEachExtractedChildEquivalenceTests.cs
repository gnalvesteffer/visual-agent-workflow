using System.Collections.Concurrent;
using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, "Extract selection to child workflow: review outcome (2026-12-03)", runtime equivalence: the parent built by
/// <c>WorkflowChildExtraction.Prepare</c> then <c>Bind</c> runs like the hand-built pinned child in
/// <see cref="ForEachSequenceChildMirrorTests"/>: same outputs, same agent calls, same per-pass call scopes, same pool use.
/// </summary>
public sealed class ForEachExtractedChildEquivalenceTests
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    private sealed class ItemAgent(Func<string, Task<string>>? behavior = null) : IAgentNodeExecutor
    {
        public ConcurrentQueue<string> Inputs { get; } = new();

        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([new("fixture", "Fixture", "fixture", false)]);

        public Task<string> ExecuteAsync(NodeInvocationContext invocation, string input, CancellationToken cancellationToken = default)
        {
            Inputs.Enqueue(input);
            return behavior is null ? Task.FromResult(input) : behavior(input);
        }
    }

    private static ConnectionDefinition Execution(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "execution");

    private static ConnectionDefinition Data(string from, string fromPin, string to, string toPin) =>
        new(new(from, fromPin), new(to, toPin), "data");

    /// <summary>The same For Each over three items as the mirror's parent, with the Sequence and its two routes inline in the body.</summary>
    private static WorkflowDefinition InlineSource() => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "inline-parent", "input",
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

    private static WorkflowDefinition ExtractedParent()
    {
        var source = InlineSource();
        var plan = WorkflowChildExtraction.Prepare(source, WorkflowLayout.Create(source), ["sequence", "agent", "upper"], "extracted-child");
        Assert.True(plan.IsExtractable, string.Join("; ", plan.Diagnostics.Select(diagnostic => diagnostic.Message)));
        var binding = plan.Bind(new(1, WorkflowRevision.Create(plan.ChildDraft!, "planner")));
        Assert.True(binding.IsBound, string.Join("; ", binding.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.Empty(WorkflowValidator.Validate(binding.Definition!));
        return binding.Definition!;
    }

    private static WorkflowDefinition HandBuiltParent() => ForEachSequenceChildMirrorTests.ForEachParent("oracle-parent",
        WorkflowRevision.Create(ForEachSequenceChildMirrorTests.SequenceChild("oracle-child"), "test"));

    private sealed record Observed(WorkflowExecutionResult? Result, Exception? Failure, string[] Shape, string[] Scopes,
        int BodyPasses, int Owners, ItemAgent Agent);

    private static async Task<Observed> RunAsync(WorkflowDefinition parent, ItemAgent agent)
    {
        var revision = WorkflowRevision.Create(WorkflowJson.Deserialize(WorkflowJson.Serialize(parent)), "equivalence");
        var events = new ConcurrentQueue<ExecutionEvent>();
        var owners = new ConcurrentBag<WorkflowDispatchAdmissionOwner>();
        WorkflowRunner.StructuredActivationFrameOwner? rootFrameOwner = null;
        WorkflowExecutionResult? result = null;
        Exception? failure = null;
        try
        {
            result = await new WorkflowRunner(agents: agent).ExecuteWithProductionDispatchAdmissionProofAsync(Guid.NewGuid(), revision,
                "start", _ => { }, evt => { events.Enqueue(evt); return ValueTask.CompletedTask; },
                ownerProbe: owner => owners.Add(owner), frameOwnerProbe: owner => rootFrameOwner ??= owner).WaitAsync(Window);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        // Child runs record their node events concurrently, so compare as multisets of kind, node and scope.
        var shape = events.Select(evt => $"{evt.Kind}|{evt.NodeId}|{evt.ScopeId}").Order(StringComparer.Ordinal).ToArray();
        var scopes = events.Where(evt => evt.Kind == ExecutionEventKinds.SequenceCompleted).Select(evt => evt.ScopeId!)
            .Order(StringComparer.Ordinal).ToArray();
        return new(result, failure, shape, scopes, rootFrameOwner!.RunBudget.Reservation.BodyPassesUsed, owners.Count, agent);
    }

    [Fact]
    public async Task The_extracted_parent_runs_a_three_item_for_each_like_the_hand_built_pinned_child()
    {
        var extracted = await RunAsync(ExtractedParent(), new ItemAgent());
        var oracle = await RunAsync(HandBuiltParent(), new ItemAgent());

        Assert.True(oracle.Failure is null && !oracle.Result!.Failed, oracle.Failure?.ToString());
        Assert.True(extracted.Failure is null && !extracted.Result!.Failed, extracted.Failure?.ToString());
        Assert.Equal(oracle.Result!.Output, extracted.Result!.Output);
        Assert.Equal("c", extracted.Result.Output);
        Assert.Equal(["a", "b", "c"], extracted.Agent.Inputs);
        Assert.Equal(oracle.Shape, extracted.Shape);
        Assert.Equal(["each/1/call", "each/2/call", "each/3/call"], extracted.Scopes);
        Assert.Equal(oracle.Scopes, extracted.Scopes);
        Assert.Equal((3, 4), (extracted.BodyPasses, extracted.Owners));
        Assert.Equal((oracle.BodyPasses, oracle.Owners), (extracted.BodyPasses, extracted.Owners));
    }

    [Fact]
    public async Task The_extracted_parent_stops_on_a_failing_item_exactly_as_the_hand_built_one_does()
    {
        Task<string> FailOnB(string input) => input == "b" ? throw new InvalidOperationException("item failed") : Task.FromResult(input);

        var extracted = await RunAsync(ExtractedParent(), new ItemAgent(FailOnB));
        var oracle = await RunAsync(HandBuiltParent(), new ItemAgent(FailOnB));

        Assert.True(oracle.Failure is not null || oracle.Result!.Failed);
        Assert.True(extracted.Failure is not null || extracted.Result!.Failed);
        Assert.Equal(["a", "b"], extracted.Agent.Inputs);
        Assert.Equal(oracle.Agent.Inputs, extracted.Agent.Inputs);
        Assert.Equal(oracle.BodyPasses, extracted.BodyPasses);
        Assert.DoesNotContain(extracted.Shape, entry => entry.EndsWith("each/3/call", StringComparison.Ordinal) || entry.Contains("|each/3", StringComparison.Ordinal));
    }
}
