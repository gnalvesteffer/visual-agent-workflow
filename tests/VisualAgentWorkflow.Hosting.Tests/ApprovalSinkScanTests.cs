using System.Collections.Immutable;
using System.Text.RegularExpressions;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>
/// Decision 0075 Stage 0(a): follows one approved sentinel string through an Approval-to-MCP run and pins every
/// persisted location that contains it. The expected sinks are data (<see cref="ConfirmedSinks"/>), so a new sink or a
/// vanished sink fails with a readable diff. Characterization of today's behaviour, not a statement of the target.
/// </summary>
public sealed class ApprovalSinkScanTests : IDisposable
{
    private const string Sentinel = "sentinel-7c1e9a52b04d";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-sink-scan-" + Guid.NewGuid());

    /// <summary>Schema variants. "linear" is the string-input 1.x path; "unified" is schema 2.0 with typed MCP pins.</summary>
    public enum Variant { Linear, Unified }

    private static WorkflowDefinition Definition(Variant variant) => variant == Variant.Linear
        ? GraphEditing.InsertApprovalBefore(
            WorkflowEditing.ReplaceNode(WorkflowTemplates.Create("uppercase"), "step-1",
                new(NodeTypes.McpTool, "1.0.0", new("fixture.tool", new string('0', 64)))), "step-1")
        : UnifiedDefinition();

    /// <summary>Input -> Approval -> MCP over explicit data edges (the Hosting runtime requires the approval-to-tool data edge, so typed pins are not used).</summary>
    private static WorkflowDefinition UnifiedDefinition() => new(
        WorkflowSchemaVersions.UnifiedWorkflowGraph, "approval-sink-scan", "input",
        new Dictionary<string, NodeDefinition>
        {
            ["input"] = new(NodeTypes.Input, "1.0.0"),
            ["approval"] = new(NodeTypes.Approval, "1.0.0") { Approval = new("Review the exact MCP call before allowing it.") },
            ["tool"] = new(NodeTypes.McpTool, "1.0.0", new ToolBindingRequest("fixture.tool", new string('0', 64))),
            ["output"] = new(NodeTypes.Output, "1.0.0")
        }.ToImmutableSortedDictionary(StringComparer.Ordinal),
        new Dictionary<string, ConnectionDefinition>
        {
            ["approval-input"] = new(new("input", "out"), new("approval", "in"), "data"),
            ["approved-input"] = new(new("approval", "out"), new("tool", "in"), "data"),
            ["output-value"] = new(new("tool", "out"), new("output", "in"), "data")
        }.ToImmutableSortedDictionary(StringComparer.Ordinal))
    {
        ExecutionConnections = new Dictionary<string, ConnectionDefinition>
        {
            ["activate-approval"] = new(new("input", "then"), new("approval", "execute"), "execution"),
            ["approved-tool"] = new(new("approval", "then"), new("tool", "execute"), "execution"),
            ["complete"] = new(new("tool", "then"), new("output", "execute"), "execution")
        }.ToImmutableSortedDictionary(StringComparer.Ordinal)
    };

    /// <summary>
    /// The confirmed sink list for an approved or rejected run, as "artifact:kind@node:json-path". A path of
    /// "data" means the event's Data is the plain string itself; "data.x.y" is a member inside Data JSON.
    /// Matching is ordinal-ignore-case because the fixture broker upper-cases its result.
    /// </summary>
    private static readonly Dictionary<(Variant, bool), string[]> ConfirmedSinks = new()
    {
        [(Variant.Linear, true)] =
        [
            "event:approval.requested@approval:data.action.input",
            "event:connection.received@approval:data",
            "event:connection.received@output:data",
            "event:connection.received@step-1:data",
            "event:node.completed@approval:data",
            "event:node.completed@input:data",
            "event:node.completed@output:data",
            "event:node.started@approval:data",
            "event:node.started@input:data",
            "event:run.completed:data",
            "header:input"
        ],
        [(Variant.Linear, false)] =
        [
            "event:approval.requested@approval:data.action.input",
            "event:connection.received@approval:data",
            "event:node.completed@input:data",
            "event:node.started@approval:data",
            "event:node.started@input:data",
            "header:input"
        ],
        [(Variant.Unified, true)] =
        [
            "event:approval.requested@approval:data.action.input.query",
            "event:data.evaluated@input:data.value.query",
            "event:node.completed@approval:data.query",
            "event:node.completed@input:data.query",
            "event:node.started@approval:data.query",
            "event:node.started@input:data.query",
            "event:run.completed:data.QUERY",
            "header:input.query"
        ],
        [(Variant.Unified, false)] =
        [
            "event:approval.requested@approval:data.action.input.query",
            "event:data.evaluated@input:data.value.query",
            "event:node.completed@input:data.query",
            "event:node.started@approval:data.query",
            "event:node.started@input:data.query",
            "header:input.query"
        ]
    };

    public static TheoryData<Variant, bool, bool> Scenarios => new()
    {
        { Variant.Linear, false, true }, { Variant.Linear, false, false }, { Variant.Linear, true, true }, { Variant.Linear, true, false },
        { Variant.Unified, false, true }, { Variant.Unified, false, false }, { Variant.Unified, true, true }, { Variant.Unified, true, false }
    };

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task ApprovedSentinelAppearsOnlyInTheConfirmedPersistedSinks(Variant variant, bool sqlite, bool approve)
    {
        var sinks = await RunAndScan(variant, sqlite, approve);
        var expected = ExpectedFor(variant, approve);
        var missing = expected.Except(sinks.Keys).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var added = sinks.Keys.Except(expected).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.True(missing.Length == 0 && added.Length == 0,
            $"Decision 0075 sink list changed ({variant}, {(sqlite ? "sqlite" : "file")}, {(approve ? "approve" : "reject")}).{Environment.NewLine}" +
            $"Sinks that disappeared (update the confirmed list and the decision's sink table): [{string.Join("; ", missing)}]{Environment.NewLine}" +
            $"NEW sinks (a new plaintext copy of approved input): [{string.Join("; ", added)}]{Environment.NewLine}" +
            $"Observed: [{string.Join("; ", sinks.Keys.OrderBy(x => x, StringComparer.Ordinal))}]");
    }

    /// <summary>
    /// Decision 0075 write-side slice, gate 3. With the experimental <c>ProtectApprovalPayloads</c> option ON the pinned table changes
    /// in exactly one way: the <c>approval.requested</c> sink disappears. Every other sink (the caller-owned run header input, the
    /// Input and Approval nodes' node.started/node.completed, connection.received, data.evaluated, run.completed) stays plaintext,
    /// which is the deliberate, documented diff. The flag-off table above is unchanged.
    /// </summary>
    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task WithProtectionOnlyTheApprovalRequestedSinkDisappears(Variant variant, bool sqlite, bool approve)
    {
        var sinks = await RunAndScan(variant, sqlite, approve, protect: true);
        var expected = ExpectedFor(variant, approve).Where(k => !k.StartsWith("event:approval.requested@", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var missing = expected.Except(sinks.Keys).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var added = sinks.Keys.Except(expected).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.True(missing.Length == 0 && added.Length == 0,
            $"Protected sink list changed ({variant}, {(sqlite ? "sqlite" : "file")}, {(approve ? "approve" : "reject")}). " +
            $"Vanished: [{string.Join("; ", missing)}] New: [{string.Join("; ", added)}] Observed: [{string.Join("; ", sinks.Keys)}]");
        Assert.DoesNotContain(sinks.Keys, k => k.StartsWith("event:approval.requested@", StringComparison.Ordinal));
        // The caller-owned and upstream copies are still there: this is not a privacy claim for the whole history.
        Assert.Contains(sinks.Keys, k => k.StartsWith("header:input", StringComparison.Ordinal));
    }

    /// <summary>The Decision 0075 target, kept as a documented skip so the gap is visible and cannot be mistaken for shipped behaviour.</summary>
    [Fact(Skip = "Decision 0075 target, not shipped behaviour: today the approved input is also persisted in connection.received, node.started, " +
        "node.completed, run.completed (and data.evaluated in schema 2.0). Enable only when a reviewed protected-payload stage removes those copies.")]
    public async Task AspirationalNoSinkOtherThanApprovalRequestedContainsTheApprovedInput()
    {
        var sinks = await RunAndScan(Variant.Linear, sqlite: false, approve: true);
        // header:input is the caller-owned run input, not an approval copy; the scan reports it separately.
        var others = sinks.Keys.Where(k => !k.StartsWith("event:approval.requested@", StringComparison.Ordinal) && !k.StartsWith("header:input", StringComparison.Ordinal)).ToArray();
        Assert.True(others.Length == 0, "Approved input still persisted outside approval.requested: " + string.Join("; ", others));
    }

    private static IReadOnlySet<string> ExpectedFor(Variant variant, bool approve) => ConfirmedSinks[(variant, approve)].ToHashSet(StringComparer.Ordinal);

    private async Task<SortedDictionary<string, int>> RunAndScan(Variant variant, bool sqlite, bool approve, bool protect = false)
    {
        var path = Path.Combine(directory, sqlite ? "scan.db" : "journal");
        Directory.CreateDirectory(directory);
        IWorkflowRunStore store = sqlite ? new SqliteWorkflowRunStore(path) : new FileRunJournal(path);
        Guid runId;
        using (var runtime = new LocalWorkflowRuntime(store, NullLogger<LocalWorkflowRuntime>.Instance, new Broker()) { ProtectApprovalPayloads = protect })
        {
            await runtime.StartAsync(CancellationToken.None);
            try
            {
                var started = await runtime.StartRunAsync(Definition(variant), variant == Variant.Linear ? Sentinel : JsonSerializer.Serialize(new { query = Sentinel }));
                runId = started.Header.RunId;
                var waiting = await WaitFor(runtime, runId, r => r.Status == "waiting-approval");
                var request = WorkflowApprovalEvidence.Pending(waiting)!;
                await runtime.DecideApprovalAsync(runId, request.RequestId, request.ActionHash, approve);
                var finished = await WaitFor(runtime, runId, r => r.IsTerminal);
                Assert.Equal(approve ? "completed" : "failed", finished.Status);
            }
            finally { await runtime.StopAsync(CancellationToken.None); }
        }
        var sinks = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var persistedEvents = store.Get(runId)!.Events.Length;
        var scannedEvents = 0;
        foreach (var (artifact, json) in sqlite ? SqliteArtifacts(path) : FileArtifacts(path))
            scannedEvents += Scan(artifact, json, sinks);
        Assert.Equal(persistedEvents, scannedEvents);
        return sinks;
    }

    private static async Task<RunSnapshot> WaitFor(LocalWorkflowRuntime runtime, Guid id, Func<RunSnapshot, bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var run = (await runtime.GetRunAsync(id))!;
            if (condition(run)) return run;
            await Task.Delay(10, deadline.Token);
        }
    }

    /// <summary>Every file the file journal wrote. Event lines are labelled "event"; other JSON files by name kind.</summary>
    private static IEnumerable<(string Artifact, string Json)> FileArtifacts(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            var text = File.ReadAllText(file);
            if (name.EndsWith(".snapshot.json", StringComparison.Ordinal))
            {
                // The file journal publishes one snapshot document per run: { header, events[] }.
                using var snapshot = JsonDocument.Parse(text);
                yield return ("header", snapshot.RootElement.GetProperty("header").GetRawText());
                foreach (var evt in snapshot.RootElement.GetProperty("events").EnumerateArray()) yield return ("event", evt.GetRawText());
            }
            else if (name.EndsWith(".events.jsonl", StringComparison.Ordinal))
                foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries)) yield return ("event", line);
            else if (name.EndsWith(".run.json", StringComparison.Ordinal)) yield return ("header", text);
            else yield return ("file:" + Regex.Replace(name, "[0-9a-f]{8}-[0-9a-f-]{27}", "<id>"), text);
        }
    }

    /// <summary>Every column of every table in the SQLite file (events, headers, checkpoints, decisions).</summary>
    private static IEnumerable<(string Artifact, string Json)> SqliteArtifacts(string db)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        connection.Open();
        var tables = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var reader = list.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }
        foreach (var table in tables)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\"";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    if (reader.IsDBNull(i)) continue;
                    var value = Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!;
                    var column = reader.GetName(i);
                    var artifact = table == "run_events" && column == "event_json" ? "event"
                        : table == "runs" && column == "header_json" ? "header" : $"sqlite:{table}.{column}";
                    yield return (artifact, value);
                }
        }
    }

    /// <summary>Records every sink in one artifact; returns 1 when the artifact was an event, else 0.</summary>
    private static int Scan(string artifact, string text, SortedDictionary<string, int> sinks)
    {
        if (!Contains(text, Sentinel)) return artifact == "event" ? 1 : 0;
        JsonDocument? document = null;
        try { document = JsonDocument.Parse(text); } catch (JsonException) { }
        if (document is null) { Add(sinks, $"{artifact}:<raw>"); return artifact == "event" ? 1 : 0; }
        using (document)
        {
            var prefix = artifact;
            if (artifact == "event" && document.RootElement.TryGetProperty("kind", out var kind))
            {
                var node = document.RootElement.TryGetProperty("nodeId", out var n) && n.ValueKind == JsonValueKind.String ? "@" + n.GetString() : "";
                prefix = $"event:{kind.GetString()}{Regex.Replace(node, "approval-[0-9a-f]{32}", "approval")}";
            }
            Walk(prefix, "", document.RootElement, sinks);
        }
        return artifact == "event" ? 1 : 0;
    }

    private static void Walk(string prefix, string path, JsonElement element, SortedDictionary<string, int> sinks)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject()) Walk(prefix, path.Length == 0 ? property.Name : path + "." + property.Name, property.Value, sinks);
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray()) Walk(prefix, $"{path}[{index++}]", item, sinks);
                break;
            case JsonValueKind.String:
                var value = element.GetString()!;
                if (!Contains(value, Sentinel)) break;
                // Evidence payloads (Data) are JSON documents in a string; descend so the sink names the member.
                if (value.Length > 0 && value[0] is '{' or '[' && TryParse(value) is { } inner)
                {
                    using (inner) Walk(prefix, path, inner.RootElement, sinks);
                }
                else Add(sinks, $"{prefix}:{path}");
                break;
            default:
                if (Contains(element.GetRawText(), Sentinel)) Add(sinks, $"{prefix}:{path}");
                break;
        }
    }

    private static JsonDocument? TryParse(string text) { try { return JsonDocument.Parse(text); } catch (JsonException) { return null; } }
    private static void Add(SortedDictionary<string, int> sinks, string key) => sinks[key] = sinks.GetValueOrDefault(key) + 1;
    private static bool Contains(string text, string needle) => text.Contains(needle, StringComparison.OrdinalIgnoreCase);

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

    private sealed class Broker : INodeToolBroker
    {
        public Task<IReadOnlyList<ToolBindingDescriptor>> ListBindingsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
        public INodeToolScope OpenScope(NodeInvocationContext invocation) => new Scope(invocation);
        private sealed class Scope(NodeInvocationContext invocation) : INodeToolScope
        {
            public Task<IReadOnlyList<ToolBindingDescriptor>> ListToolsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ToolBindingDescriptor>>([]);
            public async Task<string> InvokeAsync(string bindingId, string input, CancellationToken cancellationToken = default)
            {
                // Mirrors McpToolBroker's direct-MCP-node evidence (payloadState "redacted", sizes only) so the scan
                // does not attribute a fixture leak to the platform; the real broker is scanned in Mcp.Tests.
                await invocation.Record(ExecutionEventKinds.ToolRequested, bindingId);
                await invocation.Record(ExecutionEventKinds.ToolAuthorized, JsonSerializer.Serialize(new { bindingId, payloadState = "redacted", inputCharacters = input.Length }));
                var output = input.ToUpperInvariant();
                await invocation.Record(ExecutionEventKinds.ToolCompleted, JsonSerializer.Serialize(new { bindingId, payloadState = "redacted", outputCharacters = output.Length }));
                return output;
            }
            public Task<string> InvokeJsonAsync(string bindingId, JsonElement arguments, CancellationToken cancellationToken = default) =>
                InvokeAsync(bindingId, arguments.GetRawText(), cancellationToken);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
