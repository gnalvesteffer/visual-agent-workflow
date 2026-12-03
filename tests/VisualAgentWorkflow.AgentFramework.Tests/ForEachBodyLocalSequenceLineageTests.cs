using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.AgentFramework.Tests;

/// <summary>
/// Decision 0070, "Slice (b) enablement review", increment 4 (internal test seam only): every event, tool call and
/// admission ticket produced downstream of a body-local Sequence route inside a For Each pass carries that pass's scope
/// and the owning Sequence invocation and route lineage, as the root Sequence records it for its descendants.
/// Production validation and the public runner still refuse the shape (see <see cref="ForEachBodyLocalSequenceRunnerTests"/>).
/// </summary>
public sealed class ForEachBodyLocalSequenceLineageTests
{
    private static readonly string[] PassScopes = ["each/1", "each/2", "each/3"];
    private const string ToolBindingId = "proof.pass-lookup";

    /// <summary>
    /// The three-item barrier graph with an Agent at the head of the first route: Sequence → Agent → Sequence Reverse →
    /// feedback, and Sequence → Sequence Uppercase → feedback on the second.
    /// </summary>
    private static WorkflowDefinition AgentRouteBarrierWorkflow()
    {
        var definition = ForEachBodyLocalSequenceRunnerTests.ThreeItemBarrierWorkflow();
        var agent = new NodeDefinition(NodeTypes.Agent, "1.0.0")
        {
            Agent = new AgentConfiguration("pass-proof", null, "Look the item up once and return it.",
                [new ToolBindingRequest(ToolBindingId, new string('b', 64))])
            {
                MaxTurns = 2,
                MaxTotalTokens = 4000
            }
        };
        return definition with
        {
            Nodes = definition.Nodes.Add("agent", agent),
            Connections = definition.Connections.Add("item-agent", new(new("each", "item"), new("agent", "in"), "data")),
            ExecutionConnections = definition.ExecutionConnections!
                .Remove("first-a")
                .Add("first-agent", new(new("sequence", "then.first"), new("agent", "execute"), "execution"))
                .Add("agent-a", new(new("agent", "out"), new("step-a", "execute"), "execution"))
        };
    }

    private sealed class Probe
    {
        public ConcurrentQueue<ExecutionEvent> Events { get; } = new();
        public ConcurrentQueue<(string Target, string? CurrentPass, string[] Scopes)> Tickets { get; } = new();
        public WorkflowDispatchAdmissionOwner? Admission { get; set; }
        private string? currentPass;
        public string? CurrentPass => Volatile.Read(ref currentPass);
        public void Observe(ExecutionEvent evt)
        {
            if (evt.Kind == ExecutionEventKinds.LoopIterationStarted) Volatile.Write(ref currentPass, evt.ScopeId);
            Events.Enqueue(evt);
        }
    }

    private static async Task<(WorkflowExecutionResult Result, Probe Probe, PassToolBroker Tools)> RunOnSeamAsync()
    {
        var probe = new Probe();
        var tools = new PassToolBroker();
        var descendants = new HashSet<string>(StringComparer.Ordinal)
        {
            "agent", "step-a", "step-b", SequenceDispatchEdgeTable.CollectorId
        };
        var result = await new WorkflowRunner(tools, new ToolCallingAgentExecutor(tools))
            .ExecuteBodyLocalSequenceBarrierProofAsync(Guid.NewGuid(),
                WorkflowRevision.CreateProofOnly(AgentRouteBarrierWorkflow(), "for-each-sequence-barrier-lineage"), "input",
                evt => { probe.Observe(evt); return ValueTask.CompletedTask; },
                onAdmitted: ticket =>
                {
                    if (!descendants.Contains(ticket.TargetNodeId)) return;
                    probe.Tickets.Enqueue((ticket.TargetNodeId, probe.CurrentPass, PassScopes
                        .Where(scope => probe.Admission!.OutstandingIn(scope).Contains($"{ticket.TargetNodeId}:Admitted"))
                        .ToArray()));
                },
                ownerProbe: owner => probe.Admission = owner);
        return (result, probe, tools);
    }

    private static bool IsAgentDescendantKind(string kind) =>
        kind.StartsWith("agent.", StringComparison.Ordinal) || kind.StartsWith("model.", StringComparison.Ordinal) ||
        kind.StartsWith("tool.", StringComparison.Ordinal);

    private sealed record Lineage(Guid SequenceInvocationId, string SequenceNodeId, string OutputId, int Ordinal,
        Guid OutputActivationId, string ConnectionId, string? DescendantScopeId);

    private static Lineage? ReadLineage(ExecutionEvent evt)
    {
        if (string.IsNullOrWhiteSpace(evt.Data)) return null;
        try
        {
            using var document = JsonDocument.Parse(evt.Data);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("sequenceLineage", out var lineage)
                ? lineage.Deserialize<Lineage>(JsonSerializerOptions.Web)
                : null;
        }
        catch (JsonException) { return null; }
    }

    [Fact]
    public async Task Agent_route_tool_calls_and_downstream_steps_carry_their_pass_scope_and_owning_sequence_lineage()
    {
        var (result, probe, tools) = await RunOnSeamAsync();
        var events = probe.Events.OrderBy(evt => evt.Sequence).ToArray();

        Assert.False(result.Failed, string.Join(" | ", events.Select(evt => $"{evt.Kind}:{evt.NodeId}:{evt.ScopeId}:{evt.Data}")));
        Assert.Equal("fe", result.Output);
        Assert.Equal(["ab", "cd", "ef"], tools.Inputs.OrderBy(input => input, StringComparer.Ordinal));

        // The owning invocation and the per-output activation of each pass, as the pass's Sequence recorded them.
        var invocationByScope = events.Where(evt => evt.Kind == ExecutionEventKinds.SequenceStarted)
            .ToDictionary(evt => evt.ScopeId!, evt => evt.InvocationId!.Value);
        Assert.Equal(PassScopes, invocationByScope.Keys.Order(StringComparer.Ordinal));
        var activationByScopeAndOutput = events.Where(evt => evt.Kind == ExecutionEventKinds.SequenceOutputDispatched)
            .Select(evt => (evt.ScopeId!, Evidence: SequenceEvidence.TryRead(evt, out var evidence) ? evidence! : null!))
            .ToDictionary(entry => (entry.Item1, entry.Evidence.OutputId!), entry => entry.Evidence.ActivationId!.Value);
        Assert.Equal(6, activationByScopeAndOutput.Count);

        var routeOutput = new Dictionary<string, (string OutputId, int Ordinal, string ConnectionId)>(StringComparer.Ordinal)
        {
            ["agent"] = ("first", 0, "first-agent"),
            ["step-a"] = ("first", 0, "first-agent"),
            ["step-b"] = ("second", 1, "second-b")
        };

        // Scope: every event of a route node and every Agent, model and tool event is in exactly one pass scope.
        // Events after loop.stopped belong to the continuation (root scope): the post-loop Output reads the last pass's
        // step outputs, and records that read as its own evidence, not as a pass-scoped route event.
        var loopStopped = events.Single(evt => evt.Kind == ExecutionEventKinds.LoopStopped).Sequence;
        var descendantEvents = events.Where(evt => evt.Sequence < loopStopped).Where(evt => evt.NodeId is { } node && routeOutput.ContainsKey(node) ||
            IsAgentDescendantKind(evt.Kind)).ToArray();
        Assert.NotEmpty(descendantEvents);
        Assert.All(descendantEvents, evt => Assert.Contains(evt.ScopeId ?? "<root>", PassScopes));

        foreach (var scope in PassScopes)
        {
            var pass = descendantEvents.Where(evt => evt.ScopeId == scope).ToArray();
            foreach (var kind in new[]
                     {
                         ExecutionEventKinds.AgentStarted, ExecutionEventKinds.ModelRequested, ExecutionEventKinds.ModelResponded,
                         ExecutionEventKinds.ToolRequested, ExecutionEventKinds.ToolAuthorized, ExecutionEventKinds.ToolCompleted,
                         ExecutionEventKinds.AgentCompleted
                     })
                Assert.Single(pass, evt => evt.Kind == kind);
            foreach (var node in routeOutput.Keys)
            {
                Assert.Single(pass, evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.NodeId == node);
                Assert.Single(pass, evt => evt.Kind == ExecutionEventKinds.NodeCompleted && evt.NodeId == node);
            }
            // Every Agent, model and tool event belongs to the pass's one Agent invocation.
            var agentInvocation = Assert.Single(pass, evt => evt.Kind == ExecutionEventKinds.NodeStarted && evt.NodeId == "agent")
                .InvocationId;
            Assert.All(pass.Where(evt => IsAgentDescendantKind(evt.Kind) && !evt.Kind.StartsWith("model.", StringComparison.Ordinal)),
                evt => Assert.Equal(agentInvocation, evt.InvocationId));
        }

        // Lineage: every Agent, model and tool event and every route activation names the pass's own Sequence
        // invocation and its output activation, exactly as the root Sequence records its descendants.
        var lineageCarriers = events.Where(evt => IsAgentDescendantKind(evt.Kind) ||
            evt.Kind == ExecutionEventKinds.ExecutionActivated && evt.NodeId is { } node && routeOutput.ContainsKey(node)).ToArray();
        Assert.Equal(3 * 7 + 3 * 3, lineageCarriers.Length);
        Assert.All(lineageCarriers, evt =>
        {
            var lineage = ReadLineage(evt);
            Assert.True(lineage is not null, $"{evt.Kind} on {evt.NodeId} in {evt.ScopeId} has no Sequence lineage: {evt.Data}");
            var nodeId = evt.NodeId!;
            var (outputId, ordinal, connectionId) = routeOutput[nodeId];
            Assert.Equal(invocationByScope[evt.ScopeId!], lineage!.SequenceInvocationId);
            Assert.Equal("sequence", lineage.SequenceNodeId);
            Assert.Equal((outputId, ordinal, connectionId), (lineage.OutputId, lineage.Ordinal, lineage.ConnectionId));
            Assert.Equal(activationByScopeAndOutput[(evt.ScopeId!, outputId)], lineage.OutputActivationId);
            Assert.Equal($"{evt.ScopeId}/sequence/{outputId}", lineage.DescendantScopeId);
        });

        // Passive playback reads each pass's Agent and model calls against that pass's own output activation.
        foreach (var scope in PassScopes)
        {
            Assert.True(SequenceAgentEvidence.TryReconstructPlayback(events.Where(evt => evt.ScopeId == scope), out var playback),
                $"pass {scope} playback failed");
            Assert.Equal(invocationByScope[scope], playback!.Sequence.SequenceInvocationId);
            var agent = Assert.Single(playback.Agents);
            Assert.Equal(("agent", "first", activationByScopeAndOutput[(scope, "first")], "completed"),
                (agent.NodeId, agent.OutputId, agent.ActivationId, agent.State));
            Assert.Equal("completed", Assert.Single(playback.ModelCalls).State);
        }

        // Every ticket into a route node or the collector was admitted in the running pass's scope, and only there.
        Assert.Equal(3 * 4 + 3, probe.Tickets.Count);
        Assert.All(probe.Tickets, ticket =>
        {
            Assert.NotNull(ticket.CurrentPass);
            Assert.Equal([ticket.CurrentPass!], ticket.Scopes);
        });
        Assert.Empty(probe.Admission!.Outstanding());
    }

    [Fact]
    public async Task Each_route_settlement_is_recorded_on_the_sequence_node_in_its_pass_scope_not_on_the_collector()
    {
        var (result, probe, _) = await RunOnSeamAsync();
        var events = probe.Events.OrderBy(evt => evt.Sequence).ToArray();

        Assert.False(result.Failed);
        // Production path review, step 1b (this test pinned the old shape before it): the collector records nothing
        // under its pseudo-node id. A route's settlement is its pass invocation's sequence.output.completed on the
        // Sequence node, in the pass scope, naming the route's dispatch connection; passes never share a scope.
        Assert.DoesNotContain(events, evt => evt.NodeId == SequenceDispatchEdgeTable.CollectorId);
        var settlements = events.Where(evt => evt.Kind == ExecutionEventKinds.SequenceOutputCompleted).ToArray();
        Assert.Equal(6, settlements.Length);
        Assert.All(settlements, evt => Assert.Equal("sequence", evt.NodeId));
        var expected = PassScopes.SelectMany(scope => new[] { (scope, "first-agent"), (scope, "second-b") })
            .Order().ToArray();
        Assert.Equal(expected, settlements.Select(evt => (evt.ScopeId ?? "", evt.ConnectionId ?? "")).Order());
    }

    /// <summary>A scripted Agent that makes one model call and one tool call through the configured broker.</summary>
    private sealed class ToolCallingAgentExecutor(INodeToolBroker tools) : IAgentNodeExecutor
    {
        public Task<IReadOnlyList<AgentProviderDescriptor>> ListProvidersAsync() =>
            Task.FromResult<IReadOnlyList<AgentProviderDescriptor>>([new("pass-proof", "Proof", "proof", false)]);

        public async Task<string> ExecuteAsync(NodeInvocationContext invocation, string input,
            CancellationToken cancellationToken = default)
        {
            await invocation.RecordEventAsync(ExecutionEventKinds.AgentStarted,
                JsonSerializer.Serialize(new { provider = new { modelId = "pass-proof" } }));
            var modelCallId = Guid.NewGuid();
            await invocation.RecordEventForAsync(modelCallId, ExecutionEventKinds.ModelRequested,
                JsonSerializer.Serialize(new { modelCallId, input }));
            string looked;
            await using (var scope = tools.OpenScope(invocation))
            {
                using var arguments = JsonDocument.Parse(JsonSerializer.Serialize(new { text = input }));
                looked = await scope.InvokeJsonAsync(ToolBindingId, arguments.RootElement, cancellationToken);
            }
            await invocation.RecordEventForAsync(modelCallId, ExecutionEventKinds.ModelResponded,
                JsonSerializer.Serialize(new { modelCallId, output = looked }));
            await invocation.RecordEventAsync(ExecutionEventKinds.AgentCompleted, looked);
            return looked;
        }
    }

    /// <summary>A tool broker whose scope records tool evidence through the invocation's recorder, as the MCP broker does.</summary>
    private sealed class PassToolBroker : INodeToolBroker
    {
        private readonly ConcurrentQueue<string> inputs = new();
        public string[] Inputs => [.. inputs];

        public Task<IReadOnlyList<ToolBindingDescriptor>> ListBindingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);

        public INodeToolScope OpenScope(NodeInvocationContext invocation) => new Scope(this, invocation);

        private sealed class Scope(PassToolBroker owner, NodeInvocationContext invocation) : INodeToolScope
        {
            public Task<IReadOnlyList<ToolBindingDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);

            public Task<string> InvokeAsync(string bindingId, string input, CancellationToken cancellationToken = default) =>
                Task.FromException<string>(new NotSupportedException("The proof expects structured tool arguments."));

            public async Task<string> InvokeJsonAsync(string bindingId, JsonElement arguments,
                CancellationToken cancellationToken = default)
            {
                var toolCallId = Guid.NewGuid();
                await invocation.RecordEventAsync(ExecutionEventKinds.ToolRequested,
                    JsonSerializer.Serialize(new { toolCallId, bindingId }));
                await invocation.RecordEventAsync(ExecutionEventKinds.ToolAuthorized,
                    JsonSerializer.Serialize(new { toolCallId, bindingId }));
                var text = arguments.GetProperty("text").GetString()!;
                owner.inputs.Enqueue(text);
                await invocation.RecordEventAsync(ExecutionEventKinds.ToolCompleted,
                    JsonSerializer.Serialize(new { toolCallId, bindingId, outputCharacters = text.Length }));
                return text;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
