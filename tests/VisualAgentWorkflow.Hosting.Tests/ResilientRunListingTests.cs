using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Observation.Http;
using VisualAgentWorkflow.Studio;
using Xunit;

namespace VisualAgentWorkflow.Hosting.Tests;

/// <summary>A run written by a newer build carries a header member this build does not map, so the header content hash
/// no longer matches. Listing must survive it; reading that run must stay fail-closed.</summary>
public sealed class ResilientRunListingTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vaw-resilient-" + Guid.NewGuid());
    private static readonly string FutureHash = new('a', 64);

    public ResilientRunListingTests() => Directory.CreateDirectory(directory);

    private static RunSnapshot Seed(IWorkflowRunStore store, string input) =>
        store.Create(WorkflowRevision.Create(WorkflowTemplates.Create("uppercase"), "test"), input);

    private static string AsNewerBuildWrote(string json, bool snapshot)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        var header = (snapshot ? root["header"] : root)!.AsObject();
        header["definition"]!.AsObject()["futureMember"] = "written by a newer build";
        header["contentHash"] = FutureHash;
        return root.ToJsonString();
    }

    private (FileRunJournal Journal, Guid Plain, Guid Bad) FileFixture()
    {
        var journal = new FileRunJournal(directory);
        var plain = Seed(journal, "plain").Header.RunId;
        var bad = Seed(journal, "newer").Header.RunId;
        var path = Path.Combine(directory, $"{bad:D}.snapshot.json");
        File.WriteAllText(path, AsNewerBuildWrote(File.ReadAllText(path), snapshot: true));
        return (journal, plain, bad);
    }

    private (SqliteWorkflowRunStore Store, Guid Plain, Guid Bad) SqliteFixture()
    {
        var database = Path.Combine(directory, "runs.sqlite3");
        var store = new SqliteWorkflowRunStore(database);
        var plain = Seed(store, "plain").Header.RunId;
        var bad = Seed(store, "newer").Header.RunId;
        using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        connection.Open();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT header_json FROM runs WHERE run_id=$id;";
        read.Parameters.AddWithValue("$id", bad.ToString());
        var json = (string)read.ExecuteScalar()!;
        using var write = connection.CreateCommand();
        write.CommandText = "UPDATE runs SET header_json=$json WHERE run_id=$id;";
        write.Parameters.AddWithValue("$json", AsNewerBuildWrote(json, snapshot: false));
        write.Parameters.AddWithValue("$id", bad.ToString());
        write.ExecuteNonQuery();
        return (store, plain, bad);
    }

    [Fact]
    public void FileJournalListsReadableRunsAndReportsTheNewerOneWhileStrictReadsStayClosed()
    {
        var (journal, plain, bad) = FileFixture();
        Assert.Throws<InvalidDataException>(() => journal.List());
        var listing = journal.ListReadable();
        Assert.Equal(plain, Assert.Single(listing.Runs).Header.RunId);
        var skipped = Assert.Single(listing.Skipped);
        Assert.Equal(bad.ToString("D"), skipped.RunRef);
        Assert.Equal(RunListingText.NewerFormatReason, skipped.Reason);
        Assert.Throws<InvalidDataException>(() => journal.Get(bad));
        Assert.NotNull(journal.Get(plain));
    }

    [Fact]
    public void SqliteStoreListsReadableRunsAndReportsTheNewerOneWhileStrictReadsStayClosed()
    {
        var (store, plain, bad) = SqliteFixture();
        Assert.Throws<InvalidDataException>(() => store.List());
        var listing = store.ListReadable();
        Assert.Equal(plain, Assert.Single(listing.Runs).Header.RunId);
        var skipped = Assert.Single(listing.Skipped);
        Assert.Equal(bad.ToString(), skipped.RunRef, ignoreCase: true);
        Assert.Equal(RunListingText.NewerFormatReason, skipped.Reason);
        Assert.Throws<InvalidDataException>(() => store.Get(bad));
        Assert.NotNull(store.Get(plain));
    }

    [Fact]
    public void FileJournalGetFailsWithTheHashIdentityMismatchWhenTheHeaderDefinitionCarriesAnUnmappedMember()
    {
        var (journal, plain, bad) = FileFixture();
        var error = Assert.Throws<InvalidDataException>(() => journal.Get(bad));
        Assert.Equal("Run header identity/content mismatch.", error.Message);
        Assert.NotNull(journal.Get(plain));
    }

    [Fact]
    public void SqliteStoreGetFailsWithTheHashIdentityMismatchWhenTheHeaderDefinitionCarriesAnUnmappedMember()
    {
        var (store, plain, bad) = SqliteFixture();
        var error = Assert.Throws<InvalidDataException>(() => store.Get(bad));
        Assert.Equal("Run header identity/content mismatch.", error.Message);
        Assert.NotNull(store.Get(plain));
    }

    [Fact]
    public async Task HttpObserverRejectsARunWhoseDefinitionDoesNotMatchTheHeaderHashAndAcceptsTheUntouchedRun()
    {
        var (journal, plain, bad) = FileFixture();
        string Body(Guid id) => File.ReadAllText(Path.Combine(directory, $"{id:D}.snapshot.json"));
        using var http = new HttpClient(new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith(bad.ToString("D"), StringComparison.Ordinal) ? Body(bad) : Body(plain)))
        { BaseAddress = new Uri("http://localhost/observation/") };
        var observer = new HttpWorkflowRunObserver(http);
        Assert.Equal(plain, (await observer.GetRunAsync(plain))!.Header.RunId);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => observer.GetRunAsync(bad));
        Assert.Equal("Invalid run identity, definition hash or event sequence.", error.Message);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body(request), System.Text.Encoding.UTF8, "application/json") });
    }

    [Fact]
    public void CorruptRunFilesAreReportedAsUnreadableWithoutRawContent()
    {
        var journal = new FileRunJournal(directory);
        var plain = Seed(journal, "plain").Header.RunId;
        var broken = Guid.NewGuid();
        File.WriteAllText(Path.Combine(directory, $"{broken:D}.snapshot.json"), "{ not json secret-payload");
        var listing = journal.ListReadable();
        Assert.Equal(plain, Assert.Single(listing.Runs).Header.RunId);
        var skipped = Assert.Single(listing.Skipped);
        Assert.Equal(RunListingText.UnreadableReason, skipped.Reason);
        Assert.DoesNotContain("secret-payload", JsonSerializer.Serialize(listing.Skipped));
    }

    [Fact]
    public void StoresWithoutTheCapabilityKeepStrictSemanticsThroughTheDefault()
    {
        var journal = new FileRunJournal(directory);
        Seed(journal, "plain");
        var store = new StrictOnly(journal);
        var listing = store.ListReadable();
        Assert.Single(listing.Runs);
        Assert.Empty(listing.Skipped);
    }

    [Fact]
    public async Task ObserverAndRuntimeListingsCarryTheSkippedReport()
    {
        var (journal, plain, _) = FileFixture();
        var observed = await JournalRunObserver.FromStore(journal).ListReadableRunsAsync();
        Assert.Equal(plain, Assert.Single(observed.Runs).RunId);
        Assert.Single(observed.Skipped);
        await Assert.ThrowsAsync<InvalidDataException>(() => JournalRunObserver.FromStore(journal).ListRunsAsync());
    }

    [Fact]
    public async Task ObservationRouteReturnsReadableRunsAndSkippedWithoutPayloads()
    {
        var (journal, plain, bad) = FileFixture();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IWorkflowRunObserver>(JournalRunObserver.FromStore(journal));
        builder.Services.AddAuthentication().AddCookie();
        builder.Services.AddAuthorization(o => o.AddPolicy("open", p => p.RequireAssertion(_ => true)));
        await using var app = builder.Build();
        app.UseAuthentication(); app.UseAuthorization();
        app.MapWorkflowObservation("/observation", "open");
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/observation/") };
        using (var response = await http.GetAsync("runs/readable"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("written by a newer build", body);
        }
        var list = await new HttpWorkflowRunObserver(http).ListReadableRunsAsync();
        Assert.Equal(plain, Assert.Single(list.Runs).RunId);
        Assert.Equal(bad.ToString("D"), Assert.Single(list.Skipped).RunRef);
        await app.StopAsync();
    }

    [Fact]
    public async Task ObservationPanelShowsAPlainNoticeWithoutRunIdentifiers()
    {
        var (journal, plain, bad) = FileFixture();
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<WorkflowObservationPanel>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(WorkflowObservationPanel.Observer)] = JournalRunObserver.FromStore(journal) }));
            return root.ToHtmlString();
        });
        Assert.Contains("1 run could not be read by this build (it may have been written by a newer version).", html);
        Assert.DoesNotContain(bad.ToString("D"), html);
        Assert.DoesNotContain(bad.ToString("D")[..8], html);
        Assert.Contains(plain.ToString("D")[..8], html);
    }

    [Fact]
    public async Task StudioHistoryShowsThePluralNoticeFromTheClientCapability()
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var client = new ListingClient(new ReadableRunList([], [new("a", RunListingText.NewerFormatReason), new("b", RunListingText.UnreadableReason)]));
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<WorkflowStudio>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(WorkflowStudio.Client)] = client }));
            await root.QuiescenceTask;
            return root.ToHtmlString();
        });
        Assert.Contains("2 runs could not be read by this build (they may have been written by a newer version).", html);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public void StartupInterruptionOfFileJournalInterruptsReadableRunsAndLeavesTheUnreadableRunUntouched()
    {
        var (journal, plain, bad) = FileFixture();
        var badPath = Path.Combine(directory, $"{bad:D}.snapshot.json");
        var before = File.ReadAllText(badPath);
        var files = Directory.GetFiles(directory).Order().ToArray();
        journal.MarkUnfinishedAsInterrupted();
        Assert.Equal(ExecutionEventKinds.Interrupted, journal.Get(plain)!.Events.Single().Kind);
        Assert.Equal(before, File.ReadAllText(badPath));
        Assert.Equal(files.Where(f => !f.Contains(plain.ToString("D"))), Directory.GetFiles(directory).Order().Where(f => !f.Contains(plain.ToString("D"))));
        Assert.Throws<InvalidDataException>(() => journal.Get(bad));
    }

    [Fact]
    public void StartupInterruptionOfSqliteStoreInterruptsReadableRunsAndLeavesTheUnreadableRunUntouched()
    {
        var (store, plain, bad) = SqliteFixture();
        store.MarkUnfinishedAsInterrupted();
        Assert.Equal(ExecutionEventKinds.Interrupted, store.Get(plain)!.Events.Single().Kind);
        using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "runs.sqlite3")};Pooling=False");
        connection.Open();
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM run_events WHERE run_id=$id;";
        count.Parameters.AddWithValue("$id", bad.ToString());
        Assert.Equal(0L, (long)count.ExecuteScalar()!);
        Assert.Throws<InvalidDataException>(() => store.Get(bad));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeStartsAndStopsWithAnUnreadableRunAndWarnsWithoutIdentifiers(bool sqlite)
    {
        var (store, plain, bad) = sqlite ? SqliteFixtureAsStore() : FileFixtureAsStore();
        var logger = new CapturingLogger<LocalWorkflowRuntime>();
        using var runtime = new LocalWorkflowRuntime(store, logger);
        await runtime.StartAsync(CancellationToken.None);
        await runtime.StopAsync(CancellationToken.None);
        Assert.Equal(ExecutionEventKinds.Interrupted, store.Get(plain)!.Events.Single().Kind);
        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("could not be read")).ToArray();
        Assert.Equal(2, warnings.Length);
        var warning = warnings[0];
        Assert.DoesNotContain(bad.ToString("D"), warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidDataException>(() => store.Get(bad));
    }

    private (IWorkflowRunStore, Guid, Guid) FileFixtureAsStore() { var f = FileFixture(); return (f.Journal, f.Plain, f.Bad); }
    private (IWorkflowRunStore, Guid, Guid) SqliteFixtureAsStore() { var f = SqliteFixture(); return (f.Store, f.Plain, f.Bad); }

    [Fact]
    public async Task StudioRunListRoutesReturnReadableRunsWithTheSkippedCountInAHeader()
    {
        var (_, plain, _) = FileFixture();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddLocalWorkflowRuntime(directory);
        var catalog = new SqliteWorkflowCatalog(Path.Combine(directory, "workflows.db"), "test");
        builder.Services.AddSingleton<IWorkflowCatalog>(catalog);
        builder.Services.AddScoped<IPublishedWorkflowClient>(sp => new PublishedWorkflowClient(catalog, sp.GetRequiredService<LocalWorkflowRuntime>()));
        await using var app = builder.Build();
        app.MapWorkflowEndpoints("/api/projects/{projectId}");
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/api/") };
        using var response = await http.GetAsync("projects/p/runs");
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode} {response.RequestMessage!.RequestUri} {await response.Content.ReadAsStringAsync()}");
        Assert.Equal("1", Assert.Single(response.Headers.GetValues("X-Skipped-Runs")));
        var runs = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
        Assert.Equal(plain, Guid.Parse(Assert.Single(runs)!["runId"]!.GetValue<string>()));
        await app.StopAsync();
    }

    [Fact]
    public async Task LegacyObservationRunsRouteKeepsItsArrayShapeAndReportsSkippedInAHeader()
    {
        var (journal, plain, _) = FileFixture();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IWorkflowRunObserver>(JournalRunObserver.FromStore(journal));
        builder.Services.AddAuthentication().AddCookie();
        builder.Services.AddAuthorization(o => o.AddPolicy("open", p => p.RequireAssertion(_ => true)));
        await using var app = builder.Build();
        app.UseAuthentication(); app.UseAuthorization();
        app.MapWorkflowObservation("/observation", "open");
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/observation/") };
        using var response = await http.GetAsync("runs");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("1", Assert.Single(response.Headers.GetValues("X-Skipped-Runs")));
        var runs = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
        Assert.Equal(plain, Guid.Parse(Assert.Single(runs)!["runId"]!.GetValue<string>()));
        var strict = await new HttpWorkflowRunObserver(http).ListRunsAsync();
        Assert.Equal(plain, Assert.Single(strict).RunId);
        await app.StopAsync();
    }

    [Fact]
    public async Task StudioApiRunsHelperReturnsFullSnapshotsReadableOnlyAndStrictClientsKeepTheirContract()
    {
        var (journal, plain, _) = FileFixture();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        IWorkflowClient listing = new ListingClient(new ReadableRunList(journal.ListReadable().Runs, [new("x", RunListingText.UnreadableReason)]));
        IWorkflowClient strict = new StrictClient(journal.ListReadable().Runs);
        Func<HttpContext, Task<IResult>> listed = c => WorkflowRunListingHttp.OkAsync(listing, c.Response, r => r);
        Func<HttpContext, Task<IResult>> strictly = c => WorkflowRunListingHttp.OkAsync(strict, c.Response, r => r);
        app.MapGet("/api/runs", listed);
        app.MapGet("/strict", strictly);
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var response = await http.GetAsync("/api/runs");
        Assert.Equal("1", Assert.Single(response.Headers.GetValues("X-Skipped-Runs")));
        var runs = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
        Assert.Equal(plain, Guid.Parse(Assert.Single(runs)!["header"]!["runId"]!.GetValue<string>()));
        using var fallback = await http.GetAsync("/strict");
        Assert.False(fallback.Headers.Contains("X-Skipped-Runs"));
        Assert.Single(JsonNode.Parse(await fallback.Content.ReadAsStringAsync())!.AsArray());
        await app.StopAsync();
    }

    private sealed class StrictClient(IReadOnlyList<RunSnapshot> runs) : IWorkflowClient
    {
        public Task<RunSnapshot> StartRunAsync(WorkflowDefinition definition, string input) => throw new NotSupportedException();
        public Task<RunSnapshot?> GetRunAsync(Guid runId) => Task.FromResult<RunSnapshot?>(null);
        public Task<IReadOnlyList<RunSnapshot>> ListRunsAsync() => Task.FromResult(runs);
        public Task CancelRunAsync(Guid runId) => Task.CompletedTask;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(directory, true); } catch (IOException) { }
    }

    private sealed class StrictOnly(IWorkflowRunStore inner) : IWorkflowRunStore
    {
        public RunSnapshot Create(WorkflowRevision revision, string input) => inner.Create(revision, input);
        public RunSnapshot? Get(Guid runId) => inner.Get(runId);
        public IReadOnlyList<RunSnapshot> List() => inner.List();
        public RunSnapshot Append(Guid runId, long expectedSequence, IReadOnlyList<ExecutionEvent> events) => inner.Append(runId, expectedSequence, events);
    }

    private sealed class ListingClient(ReadableRunList listing) : IWorkflowClient, IWorkflowRunListingClient
    {
        public Task<RunSnapshot> StartRunAsync(WorkflowDefinition definition, string input) => throw new NotSupportedException();
        public Task<RunSnapshot?> GetRunAsync(Guid runId) => Task.FromResult<RunSnapshot?>(null);
        public Task<IReadOnlyList<RunSnapshot>> ListRunsAsync() => throw new InvalidDataException("strict list must not be used");
        public Task<ReadableRunList> ListReadableRunsAsync() => Task.FromResult(listing);
        public Task CancelRunAsync(Guid runId) => Task.CompletedTask;
    }
}
