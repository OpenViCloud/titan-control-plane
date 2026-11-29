using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using Titan.Application.Abstractions;
using Titan.Application.Options;
using Titan.Infrastructure.FunctionLogs;

namespace Titan.Tests.Infrastructure.FunctionLogs;

// The function cluster's VictoriaLogs read for one function of one tenant (titan-ops features/ovc-function/design.md#function-logs):
// the query names the function's stream by the two ids alone, the lines come back newest first, and a store that does
// not answer is a named failure whose message carries no credential.
public class VictoriaLogsFunctionLogStoreTests
{
    private static readonly Guid TenantId = Guid.Parse("0b6f4a7e-6c1d-4f2a-9e3b-2d5c8a1f7e90");
    private static readonly Guid FunctionId = Guid.Parse("5f0e6b2a-1c3d-4e5f-8a9b-0c1d2e3f4a5b");
    private static readonly Guid VersionId = Guid.Parse("a1b2c3d4-e5f6-4789-8abc-def012345678");
    private static readonly DateTimeOffset Since = new(2026, 11, 29, 1, 0, 0, TimeSpan.Zero);

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static VictoriaLogsFunctionLogStore Store(Stub stub) => new(new Factory(stub),
        Options.Create(new FunctionLogsOptions { Url = "http://host.lima.internal:9428", Username = "titan", Password = "pa55word" }));

    private static HttpResponseMessage Lines(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) };

    [Fact]
    public async Task Read_AsksForTheFunctionsStream_SinceTheTime_UpToTheLimit_WithBasicAuth()
    {
        var stub = new Stub(_ => Lines(""));

        await Store(stub).ReadAsync(TenantId, FunctionId, Since, 100);

        HttpRequestMessage sent = Assert.Single(stub.Seen);
        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.Equal("/select/logsql/query", sent.RequestUri!.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(sent.RequestUri.Query);
        Assert.Equal($"_stream:{{titan_tenant_id=\"{TenantId}\",titan_function_id=\"{FunctionId}\"}}", query["query"]);
        Assert.Equal("2026-11-29T01:00:00Z", query["start"]);
        Assert.Equal("100", query["limit"]);
        Assert.Equal("Basic", sent.Headers.Authorization!.Scheme);
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("titan:pa55word")), sent.Headers.Authorization.Parameter);
    }

    [Fact]
    public async Task Read_ReturnsTheLinesNewestFirst_WithTheirVersionAndStream()
    {
        var stub = new Stub(_ => Lines(
            $"{{\"_time\":\"2026-11-29T01:00:01.5Z\",\"_msg\":\"first\",\"stream\":\"stdout\",\"titan_version_id\":\"{VersionId}\"}}\n" +
            $"{{\"_time\":\"2026-11-29T01:00:03Z\",\"_msg\":\"Run stopped\",\"stream\":\"titan\",\"titan_version_id\":\"{VersionId}\"}}\n" +
            "{\"_time\":\"2026-11-29T01:00:02Z\",\"_msg\":\"no version\",\"stream\":\"stderr\"}\n"));

        IReadOnlyList<FunctionLogLine> lines = await Store(stub).ReadAsync(TenantId, FunctionId, Since, 100);

        Assert.Equal(["Run stopped", "no version", "first"], lines.Select(l => l.Message));
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 1, 0, 3, TimeSpan.Zero), lines[0].Time);
        Assert.Equal("titan", lines[0].Stream);
        Assert.Equal(VersionId, lines[0].VersionId);
        Assert.Null(lines[1].VersionId);
        Assert.Equal("stderr", lines[1].Stream);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Read_AStoreThatRefuses_IsANamedFailure_ThatNamesNoCredential(HttpStatusCode status)
    {
        var stub = new Stub(_ => new HttpResponseMessage(status) { Content = new StringContent("titan:pa55word denied") });

        var e = await Assert.ThrowsAsync<FunctionLogStoreException>(() => Store(stub).ReadAsync(TenantId, FunctionId, Since, 100));

        Assert.Contains(((int)status).ToString(), e.Message);
        Assert.DoesNotContain("pa55word", e.Message);
    }

    [Theory]
    [InlineData("<html>proxy error</html>")]
    [InlineData("{\"_msg\":\"no time\"}")]
    [InlineData("{\"_time\":null,\"_msg\":\"a null time\"}")]
    public async Task Read_AnAnswerThatIsNoListOfLines_IsANamedFailure(string body)
    {
        var stub = new Stub(_ => Lines(body));

        await Assert.ThrowsAsync<FunctionLogStoreException>(() => Store(stub).ReadAsync(TenantId, FunctionId, Since, 100));
    }

    [Fact]
    public async Task Read_AStoreThatCannotBeReached_IsANamedFailure()
    {
        var stub = new Stub(_ => throw new HttpRequestException("connection refused"));

        await Assert.ThrowsAsync<FunctionLogStoreException>(() => Store(stub).ReadAsync(TenantId, FunctionId, Since, 100));
    }
}
