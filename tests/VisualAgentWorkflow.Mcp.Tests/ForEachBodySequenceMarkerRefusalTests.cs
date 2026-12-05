using System.Collections.Immutable;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Mcp;
using VisualAgentWorkflow.Studio;
using Xunit;

namespace VisualAgentWorkflow.Mcp.Tests;

/// <summary>
/// Decision 0070, inline Sequence in For Each, increment 1: the MCP broker is a run entry and refuses a definition that carries the
/// marker with <c>foreach.sequence.entry</c> before it resolves any tool or grant. The marker makes validation pass; only execution refuses.
/// </summary>
public sealed class ForEachBodySequenceMarkerRefusalTests
{
    private static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) => new(new(from, fromPin), new(to, toPin), "execution");

    private static WorkflowDefinition MarkedDefinition() => new WorkflowDefinition(WorkflowSchemaVersions.UnifiedWorkflowGraph, "marked", "input",
        ImmutableSortedDictionary<string, NodeDefinition>.Empty
            .Add("input", new(NodeTypes.Input, "1.0.0"))
            .Add("items", new(NodeTypes.ArrayLiteral, "1.0.0") { ArrayLiteral = new(WorkflowDataTypes.String, "[\"a\",\"b\"]") })
            .Add("each", new(NodeTypes.ForEach, "1.0.0") { ArrayElementType = WorkflowDataTypes.String, ForEach = new(ForEachBodySequenceModes.PerItemBarrier) })
            .Add("body", new(NodeTypes.LoopBody, "1.0.0"))
            .Add("sequence", new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) })
            .Add("step-a", new(NodeTypes.SequenceReverse, "1.0.0"))
            .Add("step-b", new(NodeTypes.SequenceUppercase, "1.0.0"))
            .Add("output", new(NodeTypes.Output, "1.0.0")),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("items-each", new(new("items", "out"), new("each", "array"), "data"))
            .Add("item-a", new(new("each", "item"), new("step-a", "in"), "data"))
            .Add("item-b", new(new("each", "item"), new("step-b", "in"), "data"))
            .Add("result", new(new("step-a", "out"), new("output", "in"), "data"))) with
    {
        ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty
            .Add("start", Exec("input", "then", "each", "execute"))
            .Add("body-start", Exec("each", "body", "body", "execute"))
            .Add("body-sequence", Exec("body", "then", "sequence", "execute"))
            .Add("first-a", Exec("sequence", "then.first", "step-a", "execute"))
            .Add("second-b", Exec("sequence", "then.second", "step-b", "execute"))
            .Add("return-a", Exec("step-a", "then", "each", "feedback"))
            .Add("return-b", Exec("step-b", "then", "each", "feedback"))
            .Add("done", Exec("each", "completed", "output", "execute"))
    };

    [Fact]
    public void The_broker_refuses_a_marked_revision_before_opening_any_scope()
    {
        var definition = MarkedDefinition();
        Assert.Empty(WorkflowValidator.Validate(definition));
        // A stored revision is rehydrated without the publish-time refusal, so the broker's own entry check is what stops it.
        var revision = WorkflowRevision.Rehydrate(Guid.NewGuid(), definition, "stored", null, DateTimeOffset.UtcNow, WorkflowJson.ComputeHash(definition));
        var broker = new McpToolBroker([], new StudioToolPolicy());
        var invocation = new NodeInvocationContext(Guid.NewGuid(), revision, "step-a", Guid.NewGuid(), (_, _) => ValueTask.CompletedTask);

        var error = Assert.Throws<ArgumentException>(() => broker.OpenScope(invocation));

        Assert.Contains("foreach.sequence.entry", error.Message, StringComparison.Ordinal);
    }
}
