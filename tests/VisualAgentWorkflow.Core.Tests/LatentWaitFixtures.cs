using System.Collections.Immutable;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>Shared definitions for the latent Wait contract tests (Decision 0081, 2026-12-05, increment 1).</summary>
internal static class LatentWaitFixtures
{
    public static ConnectionDefinition Exec(string from, string fromPin, string to, string toPin) => new(new(from, fromPin), new(to, toPin), "execution");

    public static NodeDefinition Tool(string binding) =>
        new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest(binding, new string('a', 64))) { McpArgumentsJson = "{}" };

    /// <summary>A serial Wait (no mode member) or, when <paramref name="mode"/> is given, a Wait carrying it.</summary>
    public static NodeDefinition Wait(string? mode = null) =>
        new(NodeTypes.Wait, "1.0.0") { Wait = new(1_000) { Mode = mode } };

    /// <summary>input -then-> wait -then-> output.</summary>
    public static WorkflowDefinition TopLevel(string? mode = null) => new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "latent-top", "input",
        ImmutableSortedDictionary<string, NodeDefinition>.Empty.WithComparers(StringComparer.Ordinal)
            .Add("input", new(NodeTypes.Input, "1.0.0")).Add("wait", Wait(mode)).Add("output", new(NodeTypes.Output, "1.0.0")),
        ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.Add("value", new(new("input", "out"), new("output", "in"), "data")))
    {
        ExecutionConnections = ImmutableSortedDictionary<string, ConnectionDefinition>.Empty.WithComparers(StringComparer.Ordinal)
            .Add("a", Exec("input", "then", "wait", "execute")).Add("b", Exec("wait", "then", "output", "execute"))
    };

    /// <summary>input -> Sequence[first, second] -> Output. Each output is a linear chain of the given node IDs; ids starting "wait" are Waits.</summary>
    public static WorkflowDefinition Sequence(string[] first, string[] second, string? mode = null,
        Action<ImmutableSortedDictionary<string, NodeDefinition>.Builder>? nodes = null)
    {
        var builder = ImmutableSortedDictionary.CreateBuilder<string, NodeDefinition>(StringComparer.Ordinal);
        builder["input"] = new(NodeTypes.Input, "1.0.0");
        builder["sequence"] = new(NodeTypes.Sequence, "1.0.0") { Sequence = new([new("first", "First"), new("second", "Second")]) };
        builder["output"] = new(NodeTypes.Output, "1.0.0");
        foreach (var id in first.Concat(second))
            builder[id] = id.StartsWith("wait", StringComparison.Ordinal) ? Wait(mode) : Tool("demo." + id);
        nodes?.Invoke(builder);
        var execution = ImmutableSortedDictionary.CreateBuilder<string, ConnectionDefinition>(StringComparer.Ordinal);
        execution["input-sequence"] = Exec("input", "then", "sequence", "execute");
        void Chain(string outputId, string[] ids)
        {
            var previous = ("sequence", SequenceOutputLimits.PinId(outputId));
            foreach (var id in ids)
            {
                execution[$"{previous.Item1}-{id}"] = Exec(previous.Item1, previous.Item2, id, "execute");
                previous = (id, "then");
            }
            execution[$"{previous.Item1}-output"] = Exec(previous.Item1, previous.Item2, "output", "execute");
        }
        Chain("first", first);
        Chain("second", second);
        return new(WorkflowSchemaVersions.UnifiedWorkflowGraph, "latent-seq", "input", builder.ToImmutable(),
            ImmutableSortedDictionary<string, ConnectionDefinition>.Empty)
        {
            ExecutionConnections = execution.ToImmutable()
        };
    }
}

/// <summary>A latent-capable gate with no behaviour: the Core tests only ask whether the capability exists.</summary>
internal sealed class InertLatentGate : IWorkflowLatentWaitGate
{
    public int MaximumConcurrentWaits => 4;
    public Guid RegisterLatentWait(WorkflowWaitRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    public WorkflowLatentHalt ReadQuiescentHalt() => throw new NotSupportedException();
    public Task WhenLatentSignalAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public ValueTask ResumeLatentWaitAsync(Guid waitId, CancellationToken cancellationToken) => throw new NotSupportedException();
    public void SettleLatentWaits(WorkflowLatentSettlement reason) => throw new NotSupportedException();
}
