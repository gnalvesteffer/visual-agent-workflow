using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Core.Tests;

/// <summary>
/// Decision 0075 write-side slice, gate 1: the experimental protected request shape, the four-state classification and
/// the v2 action hash. The legacy bytes stay pinned by <see cref="ApprovalPayloadCharacterizationTests"/>; these tests
/// add the protected shape beside them and prove each tampering fails closed.
/// </summary>
public sealed class ApprovalProtectedPayloadTests
{
    private const string Input = "sentinel-5d2f \U0001F30D \"quoted\"";
    private static readonly byte[] Salt = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly Guid RequestId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly DateTimeOffset RequestedAt = new(2026, 12, 5, 10, 11, 12, TimeSpan.Zero);

    private static (RunSnapshot Snapshot, WorkflowApprovalRequest Memory, WorkflowApprovalRequest Evidence, ApprovalPayloadProtection Protection) Protected(string input = Input)
    {
        var graph = GraphEditing.InsertApprovalBefore(new WorkflowDefinition("1.1", "approval-protected", "input",
            new Dictionary<string, NodeDefinition>
            {
                ["input"] = new(NodeTypes.Input, "1.0.0"), ["tool"] = new(NodeTypes.McpTool, "1.0.0", new("fixture.tool", new string('0', 64))),
                ["output"] = new(NodeTypes.Output, "1.0.0")
            }.ToImmutableSortedDictionary(), new Dictionary<string, ConnectionDefinition>
            {
                ["a"] = new(new("input", "out"), new("tool", "in"), "data"), ["b"] = new(new("tool", "out"), new("output", "in"), "data")
            }.ToImmutableSortedDictionary()), "tool");
        var approvalId = graph.Nodes.Single(n => n.Value.Type == NodeTypes.Approval).Key;
        var revision = WorkflowRevision.Create(graph, "fixture");
        var runId = Guid.NewGuid();
        var invocation = Guid.NewGuid();
        var protection = ApprovalPayloadProtection.CreateWithSalt(input, Salt);
        var action = new WorkflowApprovalAction(runId, revision.RevisionId, revision.ContentHash, approvalId, invocation, "tool", Guid.NewGuid(),
            graph.Nodes["tool"].Tool!, input, WorkflowApprovalAction.HashInput(input)) { Protection = protection };
        var memory = new WorkflowApprovalRequest(RequestId, action, action.ComputeBoundHash(), graph.Nodes[approvalId].Approval!.Prompt, RequestedAt)
        { Payload = protection.Descriptor };
        var evidence = memory with { Action = action.ForEvidence() };
        var header = new RunHeader(runId, revision.RevisionId, null, revision.Author, revision.CreatedAt, revision.ContentHash, graph, "caller");
        var data = JsonSerializer.Serialize(evidence, JsonSerializerOptions.Web);
        var snapshot = new RunSnapshot(header, [
            new(runId, revision.RevisionId, 1, RequestedAt, ExecutionEventKinds.Started),
            new(runId, revision.RevisionId, 2, RequestedAt, ExecutionEventKinds.ApprovalRequested, approvalId, invocation, Data: data)]);
        return (snapshot, memory, evidence, protection);
    }

    private static RunSnapshot WithData(RunSnapshot snapshot, Func<JsonObject, JsonObject> mutate)
    {
        var node = JsonNode.Parse(snapshot.Events[^1].Data!)!.AsObject();
        var edited = snapshot.Events[^1] with { Data = mutate(node).ToJsonString() };
        return snapshot with { Events = snapshot.Events.SetItem(snapshot.Events.Length - 1, edited) };
    }

    [Fact]
    public void ProtectedRequestCarriesTheDescriptorAndNeitherInputNorInputHash()
    {
        var (snapshot, _, _, protection) = Protected();
        var data = snapshot.Events[^1].Data!;
        Assert.DoesNotContain("sentinel-5d2f", data);
        Assert.DoesNotContain("\"input\"", data);
        Assert.DoesNotContain("\"inputHash\"", data);
        Assert.DoesNotContain(Convert.ToBase64String(Salt), data);
        Assert.DoesNotContain(Convert.ToHexStringLower(Salt), data);
        var payload = JsonNode.Parse(data)!["payload"]!.AsObject();
        Assert.Equal(["state", "commitment", "inputCharacters", "hashVersion"], payload.Select(p => p.Key));
        Assert.Equal("protected", (string?)payload["state"]);
        Assert.Equal(2, (int?)payload["hashVersion"]);
        Assert.Equal(Input.Length, (int?)payload["inputCharacters"]);
        Assert.Equal(protection.Descriptor.Commitment, (string?)payload["commitment"]);
        Assert.Matches("^[0-9a-f]{64}$", protection.Descriptor.Commitment);
    }

    [Fact]
    public void CommitmentIsHmacSha256OfTheUtf8InputKeyedBySaltAndTheSaltNeverEntersTheHash()
    {
        var (_, memory, evidence, protection) = Protected();
        Assert.Equal(Convert.ToHexStringLower(HMACSHA256.HashData(Salt, Encoding.UTF8.GetBytes(Input))), protection.Descriptor.Commitment);
        Assert.True(protection.Verify(Input));
        Assert.False(protection.Verify(Input + "x"));
        Assert.False(protection.Verify(""));

        // The v2 hash is a function of the serialized fields only: the same descriptor with a different salt, or with the
        // salt removed, gives the same hash, and the evidence copy (no salt, no input) recomputes it.
        var otherSalt = ApprovalPayloadProtection.CreateWithSalt(Input, Enumerable.Repeat((byte)9, 32).ToArray());
        Assert.NotEqual(protection.Descriptor.Commitment, otherSalt.Descriptor.Commitment);
        Assert.Equal(memory.ActionHash, memory.Action.ComputeProtectedHash(protection.Descriptor));
        Assert.Equal(memory.ActionHash, evidence.Action.ComputeProtectedHash(evidence.Payload!));
        Assert.Equal(memory.ActionHash, (memory.Action with { Protection = otherSalt }).ComputeProtectedHash(protection.Descriptor));
        Assert.NotEqual(memory.ActionHash, memory.Action.ComputeHash());
    }

    [Fact]
    public void ClearedProtectionCanNoLongerVerifyTheInput()
    {
        var (_, _, _, protection) = Protected();
        protection.Clear();
        Assert.False(protection.Verify(Input));
    }

    [Fact]
    public void ProtectedRequestIsVerifiableFromTheSerializedFieldsAloneAndClassifiesAsProtected()
    {
        var (snapshot, memory, _, _) = Protected();
        var pending = WorkflowApprovalEvidence.Pending(snapshot);
        Assert.NotNull(pending);
        Assert.Equal(memory.ActionHash, pending!.ActionHash);
        Assert.Null(pending.Action.Input);
        Assert.Null(pending.Action.InputHash);
        Assert.Equal(ApprovalPayloadState.Protected, WorkflowApprovalEvidence.Classify(pending));
        Assert.Equal(ApprovalPayloadState.Protected, WorkflowApprovalEvidence.Classify(pending, payloadAvailable: true));
        Assert.Equal(ApprovalPayloadState.ProtectedUnavailable, WorkflowApprovalEvidence.Classify(pending, payloadAvailable: false));
        Assert.Equal("waiting-approval", snapshot.Status);
    }

    [Fact]
    public void TheEmptyInputStillProtectsAndIsNotConfusedWithAnAbsentInput()
    {
        var (snapshot, _, _, protection) = Protected("");
        Assert.Equal(0, protection.Descriptor.InputCharacters);
        var pending = WorkflowApprovalEvidence.Pending(snapshot);
        Assert.NotNull(pending);
        Assert.Equal(ApprovalPayloadState.Protected, WorkflowApprovalEvidence.Classify(pending));
    }

    public static TheoryData<string> Tamperings => new()
    {
        "flip-commitment", "flip-input-characters", "hash-version-1", "hash-version-3", "state-withheld", "state-missing", "drop-payload",
        "readd-input", "readd-input-hash", "swap-action-hash-for-legacy-hash", "flip-action-hash", "retarget-node",
        "other-run", "commitment-uppercase", "commitment-short", "input-characters-negative", "input-characters-too-large"
    };

    [Theory]
    [MemberData(nameof(Tamperings))]
    public void EveryTamperingOfAProtectedRequestFailsClosed(string tampering)
    {
        var (snapshot, memory, _, _) = Protected();
        Assert.NotNull(WorkflowApprovalEvidence.Pending(snapshot));
        var legacyHash = memory.Action.ComputeHash();
        var tampered = WithData(snapshot, node =>
        {
            var payload = node["payload"]?.AsObject();
            var action = node["action"]!.AsObject();
            switch (tampering)
            {
                case "flip-commitment": payload!["commitment"] = (((string)payload["commitment"]!)[0] == 'a' ? "b" : "a") + ((string)payload["commitment"]!)[1..]; break;
                case "flip-input-characters": payload!["inputCharacters"] = (int)payload["inputCharacters"]! + 1; break;
                case "hash-version-1": payload!["hashVersion"] = 1; break;
                case "hash-version-3": payload!["hashVersion"] = 3; break;
                case "state-withheld": payload!["state"] = "withheld"; break;
                case "state-missing": payload!.Remove("state"); break;
                case "drop-payload": node.Remove("payload"); break;
                case "readd-input": action["input"] = Input; break;
                case "readd-input-hash": action["inputHash"] = WorkflowApprovalAction.HashInput(Input); break;
                case "swap-action-hash-for-legacy-hash": node["actionHash"] = legacyHash; break;
                case "flip-action-hash": node["actionHash"] = new string('0', 64); break;
                case "retarget-node": action["targetNodeId"] = "other"; break;
                case "other-run": action["runId"] = Guid.NewGuid(); break;
                case "commitment-uppercase": payload!["commitment"] = ((string)payload["commitment"]!).ToUpperInvariant() + ""; payload["commitment"] = "A" + ((string)payload["commitment"]!)[1..]; break;
                case "commitment-short": payload!["commitment"] = ((string)payload["commitment"]!)[..63]; break;
                case "input-characters-negative": payload!["inputCharacters"] = -1; break;
                case "input-characters-too-large": payload!["inputCharacters"] = 16_385; break;
                default: throw new InvalidOperationException(tampering);
            }
            return node;
        });
        Assert.Null(WorkflowApprovalEvidence.Pending(tampered));
        Assert.Equal("waiting-approval", tampered.Status);
    }

    [Fact]
    public void PayloadShapesClassifyAsProtectedLegacyPlaintextOrAbsent()
    {
        var (_, memory, evidence, _) = Protected();
        Assert.Equal(ApprovalPayloadState.Protected, WorkflowApprovalEvidence.Classify(evidence));
        // Legacy: no payload, an input present.
        var legacy = new WorkflowApprovalRequest(RequestId, memory.Action with { Protection = null }, memory.Action.ComputeHash(), memory.Prompt, RequestedAt);
        Assert.Equal(ApprovalPayloadState.LegacyPlaintext, WorkflowApprovalEvidence.Classify(legacy));
        // Absent: neither a payload nor an input (stripped, truncated or malformed), and a payload whose state this build does not know.
        var absent = evidence with { Payload = null };
        Assert.Equal(ApprovalPayloadState.Absent, WorkflowApprovalEvidence.Classify(absent));
        Assert.Equal(ApprovalPayloadState.Absent, WorkflowApprovalEvidence.Classify(evidence with { Payload = evidence.Payload! with { State = "withheld" } }));
        Assert.Equal(ApprovalPayloadState.Absent, WorkflowApprovalEvidence.Classify(evidence with { Payload = evidence.Payload! with { HashVersion = 3 } }));
        // A payload together with a present input is inconsistent, never Protected.
        Assert.Equal(ApprovalPayloadState.Absent, WorkflowApprovalEvidence.Classify(memory with { Action = memory.Action with { Protection = null } }));
        Assert.Equal(ApprovalPayloadState.Absent, WorkflowApprovalEvidence.Classify(null));
    }

    [Fact]
    public void LegacyRequestsKeepTheirHashAndBoundHashIsTheLegacyHashWithoutProtection()
    {
        var legacy = ApprovalPayloadCharacterizationTests.GoldenRequest();
        Assert.Equal(legacy.ActionHash, legacy.Action.ComputeBoundHash());
        Assert.Equal(ApprovalPayloadState.LegacyPlaintext, WorkflowApprovalEvidence.Classify(legacy));
        Assert.DoesNotContain("payload", JsonSerializer.Serialize(legacy, JsonSerializerOptions.Web));
        Assert.Contains("\"input\":", JsonSerializer.Serialize(legacy, JsonSerializerOptions.Web));
    }

    [Fact]
    public void ProtectedV2HashIsGolden()
    {
        // Pins the v2 canonical form so a later change to the binding fields is a deliberate, visible diff.
        var (_, memory, evidence, protection) = Protected();
        var golden = memory.Action with
        {
            RunId = Guid.Parse("11111111-1111-1111-1111-111111111111"), RevisionId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            WorkflowHash = new string('a', 64), ApprovalNodeId = "approval-1", ApprovalInvocationId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            TargetNodeId = "tool", TargetInvocationId = Guid.Parse("44444444-4444-4444-4444-444444444444"), Tool = new("fixture.tool", new string('0', 64))
        };
        Assert.Equal(GoldenProtectedBinding, JsonSerializer.Serialize(golden.ForEvidence(), JsonSerializerOptions.Web));
        Assert.Equal(GoldenProtectedHash, golden.ComputeProtectedHash(protection.Descriptor));
        Assert.Equal(GoldenCommitment, protection.Descriptor.Commitment);
        Assert.NotNull(evidence.Payload);
    }

    private const string GoldenProtectedBinding = """{"runId":"11111111-1111-1111-1111-111111111111","revisionId":"22222222-2222-2222-2222-222222222222","workflowHash":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","approvalNodeId":"approval-1","approvalInvocationId":"33333333-3333-3333-3333-333333333333","targetNodeId":"tool","targetInvocationId":"44444444-4444-4444-4444-444444444444","tool":{"bindingId":"fixture.tool","contractHash":"0000000000000000000000000000000000000000000000000000000000000000"}}""";
    private const string GoldenProtectedHash = "93e6e0b553c9720848b26bb1322175f5b187f458ee80763fd26b3d0e809cee01";
    private const string GoldenCommitment = "701e26677319c144acff47f26dbc2a12d9c5084705e1c98b134f478e202a0671";
}
