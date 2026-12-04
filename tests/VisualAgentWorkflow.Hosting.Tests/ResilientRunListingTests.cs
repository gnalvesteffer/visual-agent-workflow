using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components;
using VisualAgentWorkflow.Blazor;
using VisualAgentWorkflow.Blazor.Components;
using VisualAgentWorkflow.Core;
using VisualAgentWorkflow.Observation.Http;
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
