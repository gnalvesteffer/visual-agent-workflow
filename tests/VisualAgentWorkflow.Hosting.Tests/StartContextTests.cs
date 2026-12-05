using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Core;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>Decision 0080: header-level, host-asserted operation-start provenance. Never an event, never hashed.</summary>
public sealed class StartContextTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-startctx-" + Guid.NewGuid());
    private string Database => Path.Combine(directory, "runs.sqlite3");
    public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(directory, true); } catch (IOException) { } }

    private IWorkflowRunStore Store(bool sqlite) => sqlite ? new SqliteWorkflowRunStore(Database) : new FileRunJournal(directory);
    private static WorkflowRevision Revision() => WorkflowRevision.Create(WorkflowTemplates.Create("reverse"), "test");
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static WorkflowStartContext Context(string? requestId = "req-1", string? actor = "alice") =>
        new(WorkflowStartContext.CurrentSchema, "sample.api", Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"), "echo") { RequestId = requestId, Actor = actor };

    private static ExecutionEvent Event(RunSnapshot run, long sequence, string kind = ExecutionEventKinds.Started) =>
        new(run.Header.RunId, run.Header.RevisionId, sequence, DateTimeOffset.UtcNow, kind);

    /// <summary>A store with only the base capability, to exercise the gate.</summary>
    private sealed class BaseOnlyStore(IWorkflowRunStore inner) : IWorkflowRunStore
    {
        public RunSnapshot Create(WorkflowRevision revision, string input) => inner.Create(revision, input);
        public RunSnapshot? Get(Guid runId) => inner.Get(runId);
        public IReadOnlyList<RunSnapshot> List() => inner.List();
        public RunSnapshot Append(Guid runId, long expectedSequence, IReadOnlyList<ExecutionEvent> events) =>
            inner.Append(runId, expectedSequence, events);
    }

    /// <summary>An older build's view of the header: no StartContext member, read with the same Web options.</summary>
    private sealed record OlderHeader(Guid RunId, Guid RevisionId, Guid? ParentRevisionId, string Author,
        DateTimeOffset CreatedAt, string ContentHash, WorkflowDefinition Definition, string Input)
    {
        public ImmutableSortedDictionary<string, string>? Parameters { get; init; }
        public WorkflowLayout? Layout { get; init; }
        public WorkflowRunProvenance? SourceProvenance { get; init; }
    }

    private sealed record OlderSnapshot(OlderHeader Header, ImmutableArray<ExecutionEvent> Events);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryStartHeaderIsByteIdenticalAndEveryHashIsUnchanged(bool sqlite)
    {
        var store = Store(sqlite);
        var revision = Revision();
        var ordinary = store.Create(revision, "hello");
        var json = JsonSerializer.Serialize(ordinary.Header, Web);
        using var document = JsonDocument.Parse(json);
        // Golden: the exact property set an ordinary header has always had. No startContext key, not even null.
        Assert.Equal(["runId", "revisionId", "parentRevisionId", "author", "createdAt", "contentHash", "definition", "input"],
            document.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("startContext", json, StringComparison.OrdinalIgnoreCase);
        Assert.Null(store.Get(ordinary.Header.RunId)!.Header.StartContext);

        var withContext = ((IStartContextWorkflowRunStore)store).Create(revision, "hello", null, Context());
        Assert.Equal(ordinary.Header.ContentHash, withContext.Header.ContentHash);
        Assert.Equal(revision.ContentHash, withContext.Header.ContentHash);
        // The context is the only difference: removing it restores the ordinary header JSON apart from run identity.
        var stripped = JsonSerializer.Serialize(withContext.Header with { StartContext = null, RunId = ordinary.Header.RunId, CreatedAt = ordinary.Header.CreatedAt }, Web);
        Assert.Equal(json, stripped);
        // Evidence hashes are computed over events only; a context run's empty evidence hashes like an ordinary run's.
        Assert.Equal(WorkflowCheckpointFrame.ComputeEvidenceHash(ordinary.Events), WorkflowCheckpointFrame.ComputeEvidenceHash(withContext.Events));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartContextRoundTripsWithAndWithoutTheMember(bool sqlite)
    {
        var store = (IStartContextWorkflowRunStore)Store(sqlite);
        var full = store.Create(Revision(), "a", null, Context());
        var partial = store.Create(Revision(), "b", null, Context(null, null));
        var none = store.Create(Revision(), "c", null, null);
        var reopened = Store(sqlite);
        Assert.Equal(Context(), reopened.Get(full.Header.RunId)!.Header.StartContext);
        Assert.Equal(Context(null, null), reopened.Get(partial.Header.RunId)!.Header.StartContext);
        Assert.Null(reopened.Get(none.Header.RunId)!.Header.StartContext);
        Assert.Equal(3, reopened.List().Count);
        Assert.Equal(3, reopened.ListReadable().Runs.Count);
        Assert.Empty(reopened.ListReadable().Skipped);
        Assert.DoesNotContain("requestId", JsonSerializer.Serialize(partial.Header, Web));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurrentBuildAppendPreservesTheStartContext(bool sqlite)
    {
        var store = Store(sqlite);
        var run = ((IStartContextWorkflowRunStore)store).Create(Revision(), "x", null, Context());
        var next = store.Append(run.Header.RunId, 0, [Event(run, 1), Event(run, 2, ExecutionEventKinds.Completed) with { Data = "x" }]);
        Assert.Equal(Context(), next.Header.StartContext);
        Assert.Equal(Context(), Store(sqlite).Get(run.Header.RunId)!.Header.StartContext);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoreRefusesOutOfBoundsContextBeforeWritingAnything(bool sqlite)
    {
        var store = (IStartContextWorkflowRunStore)Store(sqlite);
        Assert.Throws<ArgumentException>(() => store.Create(Revision(), "x", null, Context("bad\nid")));
        Assert.Throws<ArgumentException>(() => store.Create(Revision(), "x", null, Context(actor: new string('a', 129))));
        Assert.Throws<ArgumentException>(() => store.Create(Revision(), "x", null, Context() with { Schema = "9.9" }));
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task GatedStoreRefusesOperationStartWithNotSupportedAndWritesNothing()
    {
        var impl = WorkflowOperationStartTests.Implementation();
        var inner = new FileRunJournal(directory);
        using var runtime = new LocalWorkflowRuntime(new BaseOnlyStore(inner), NullLogger<LocalWorkflowRuntime>.Instance);
        await Assert.ThrowsAsync<NotSupportedException>(() => runtime.StartOperationAsync(
            WorkflowOperationStartTests.Request(impl, "echo", """{"text":"x"}"""), impl));
        Assert.Empty(inner.List());
        Assert.Empty(Directory.EnumerateFiles(directory));
    }

    public static TheoryData<string?, string?, string> BadLabels() => new()
    {
        { "", null, "invalid_request_id" },
        { new string('r', 129), null, "invalid_request_id" },
        { "a\u0007b", null, "invalid_request_id" },
        { "a\tb", null, "invalid_request_id" },
        { null, "", "invalid_actor" },
        { null, new string('a', 129), "invalid_actor" },
        { null, "al\nice", "invalid_actor" },
    };

    [Theory]
    [MemberData(nameof(BadLabels))]
    public async Task OutOfBoundsRequestIdOrActorIsRefusedBeforeAnythingIsWritten(string? requestId, string? actor, string code)
    {
        var impl = WorkflowOperationStartTests.Implementation();
        var store = new FileRunJournal(directory);
        using var runtime = new LocalWorkflowRuntime(store, NullLogger<LocalWorkflowRuntime>.Instance);
        var result = await runtime.StartOperationAsync(WorkflowOperationStartTests.Request(impl, "echo", """{"text":"x"}"""), impl, actor, requestId);
        Assert.False(result.Started);
        Assert.Contains(result.Errors, e => e.Code == code);
        Assert.Empty(store.List());
        Assert.Empty(Directory.EnumerateFiles(directory));
    }

    [Fact]
    public async Task BoundaryLengthLabelsAreAcceptedAndRecordedInTheHeaderOnly()
    {
        var impl = WorkflowOperationStartTests.Implementation();
        var store = new FileRunJournal(directory);
        using var runtime = new LocalWorkflowRuntime(store, NullLogger<LocalWorkflowRuntime>.Instance);
        var id = new string('r', 128);
        var result = await runtime.StartOperationAsync(WorkflowOperationStartTests.Request(impl, "echo", """{"text":"x"}"""), impl, new string('a', 128), id);
        Assert.True(result.Started);
        var context = store.Get(result.Run!.Header.RunId)!.Header.StartContext!;
        Assert.Equal(id, context.RequestId);
        Assert.Equal("sample.api", context.InterfaceId);
        Assert.Equal("echo", context.OperationId);
        Assert.Equal(impl.Definition.Interface.RevisionId, context.InterfaceRevision);
        Assert.Equal(impl.RevisionId, context.ImplementationRevision);
        Assert.DoesNotContain(id, JsonSerializer.Serialize(store.Get(result.Run.Header.RunId)!.Events, Web));
    }

    [Fact]
    public void OlderFileReaderIgnoresTheMemberAndAnOlderAppendDropsIt()
    {
        var run = new FileRunJournal(directory).Create(Revision(), "x", null, Context());
        var path = Directory.EnumerateFiles(directory, "*.snapshot.json").Single();
        // Current build wrote the member into the published snapshot.
        Assert.Contains("startContext", File.ReadAllText(path));
        // An older build reads the same bytes with JsonSerializerDefaults.Web: unmapped members are ignored, not rejected.
        var older = JsonSerializer.Deserialize<OlderSnapshot>(File.ReadAllText(path), Web)!;
        Assert.Equal(run.Header.RunId, older.Header.RunId);
        // An older append republishes the complete snapshot from its own model: the member is silently dropped.
        var rewritten = JsonSerializer.Serialize(older, Web);
        Assert.DoesNotContain("startContext", rewritten);
        File.WriteAllText(path, rewritten);
        Assert.Null(new FileRunJournal(directory).Get(run.Header.RunId)!.Header.StartContext);
    }

    [Fact]
    public void OlderSqliteReaderIgnoresTheMemberInTheStoredHeader()
    {
        var run = new SqliteWorkflowRunStore(Database).Create(Revision(), "x", null, Context());
        using var connection = new SqliteConnection($"Data Source={Database}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT header_json FROM runs";
        var json = (string)command.ExecuteScalar()!;
        Assert.Contains("startContext", json);
        var older = JsonSerializer.Deserialize<OlderHeader>(json, Web)!;
        Assert.Equal(run.Header.RunId, older.RunId);
        Assert.Equal(run.Header.ContentHash, older.ContentHash);
        // SQLite appends never rewrite header_json, so a header-preserving append keeps the member for current builds.
        Assert.Equal(Context(), new SqliteWorkflowRunStore(Database).Get(run.Header.RunId)!.Header.StartContext);
    }
}
