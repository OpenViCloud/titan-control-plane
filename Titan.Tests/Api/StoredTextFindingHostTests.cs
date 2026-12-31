using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Titan.Application.Commands.Admin.StoredText;
using Titan.Application.Queries.Admin.StoredText;
using Titan.Infrastructure.Persistence;
using Titan.Infrastructure.StoredText;

namespace Titan.Tests.Api;

/// What an operator sees of the stored text scan: the gauges an alert reads, the route that ends one, and the two
/// routes of the admin portal (titan-ops architecture/background-jobs.md#background-jobs).
// FullHost — its own CI process, for the reason CatalogContractTests gives.
[Trait("Category", "FullHost")]
[Collection("Http")]
public class StoredTextFindingHostTests : IAsyncLifetime
{
    private const string InternalToken = "test-token";
    private readonly int _port = FreePort();
    private Factory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _factory = new Factory(_port);
        await _factory.InitializeAsync();
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private async Task<Guid> AddAsync(string row, DateTimeOffset firstSeen)
    {
        var finding = new StoredTextFinding
        {
            Id = Guid.NewGuid(), TableName = "vms", ColumnName = "user_data", RowKey = row, Kind = "html",
            ValueSha256 = new string('a', 64), FirstSeenAt = firstSeen,
        };
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TitanDbContext>();
        db.StoredTextFindings.Add(finding);
        await db.SaveChangesAsync();
        return finding.Id;
    }

    private async Task<HttpStatusCode> AcceptAsync(string id, string? token = InternalToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/internal/stored-text-findings/{id}/accept");
        if (token != null)
        {
            request.Headers.Add("X-Internal-Token", token);
        }
        return (await _client.SendAsync(request)).StatusCode;
    }

    private async Task<List<string>> SeriesAsync(string prefix)
    {
        using var scraper = new HttpClient();
        string metrics = await scraper.GetStringAsync($"http://127.0.0.1:{_port}/metrics");
        return metrics.Split('\n').Where(line => line.StartsWith(prefix)).ToList();
    }

    [Fact]
    public async Task AnOpenFinding_IsASeries_UntilItIsAccepted()
    {
        Assert.Equal(["titan_stored_text_findings_open 0"], await SeriesAsync("titan_stored_text_findings_open"));
        Guid id = await AddAsync("row-1", DateTimeOffset.UtcNow);

        Assert.Equal(["titan_stored_text_findings_open 1"], await SeriesAsync("titan_stored_text_findings_open"));
        Assert.Equal(
            [$"titan_stored_text_finding{{finding=\"{id}\",table=\"vms\",column=\"user_data\",row=\"row-1\",kind=\"html\"}} 1"],
            await SeriesAsync("titan_stored_text_finding{"));

        Assert.Equal(HttpStatusCode.NoContent, await AcceptAsync(id.ToString()));

        Assert.Equal(["titan_stored_text_findings_open 0"], await SeriesAsync("titan_stored_text_findings_open"));
        Assert.Empty(await SeriesAsync("titan_stored_text_finding{"));
    }

    [Fact]
    public async Task AFlood_ShowsTheNewest_AndCountsAll()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        for (int i = 0; i <= StoredTextMetrics.MaxSeries; i++)
        {
            await AddAsync($"row-{i}", now.AddMinutes(i));
        }

        List<string> series = await SeriesAsync("titan_stored_text_finding{");

        Assert.Equal(StoredTextMetrics.MaxSeries, series.Count);
        Assert.DoesNotContain(series, line => line.Contains("row=\"row-0\""));
        Assert.Equal([$"titan_stored_text_findings_open {StoredTextMetrics.MaxSeries + 1}"], await SeriesAsync("titan_stored_text_findings_open"));
    }

    [Fact]
    public async Task Accepting_NeedsTheInternalToken_AndAKnownFinding()
    {
        Guid id = await AddAsync("row-1", DateTimeOffset.UtcNow);

        Assert.Equal(HttpStatusCode.Unauthorized, await AcceptAsync(id.ToString(), token: null));
        Assert.Equal(HttpStatusCode.Unauthorized, await AcceptAsync(id.ToString(), token: "wrong"));
        Assert.Equal(HttpStatusCode.NotFound, await AcceptAsync(Guid.NewGuid().ToString()));
        Assert.Equal(["titan_stored_text_findings_open 1"], await SeriesAsync("titan_stored_text_findings_open"));
    }

    [Fact]
    public async Task TheAdminRoutes_Exist_AskForALogin_AndTheirHandlersResolve()
    {
        const string route = "/v1/admin/stored-text-findings";
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PostAsync($"{route}/{Guid.NewGuid()}/accept", null)).StatusCode);

        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ListStoredTextFindingsQueryHandler>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AcceptStoredTextFindingCommandHandler>());
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class Factory(int metricsPort) : RealHostFactory(
        new Dictionary<string, string?> { ["Internal:Token"] = InternalToken },
        new Dictionary<string, string> { ["Metrics:Port"] = metricsPort.ToString() })
    {
    }
}
