using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FastEndpoints;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Titan.Domain.Aggregates.ApiToken;
using Titan.Domain.Aggregates.Tenant;
using Titan.Infrastructure.Endpoints;
using Titan.Infrastructure.Persistence;

namespace Titan.Tests.Api;

/// The gate in front of /v1 through the host as Program.cs wires it (titan-ops architecture/http-contract.md#input-gate).
// FullHost — its own CI process, for the reason CatalogContractTests gives.
[Trait("Category", "FullHost")]
[Collection("Http")]
public class InputGateHostTests(FunctionUploadHostTests.FunctionHostFactory factory)
    : IClassFixture<FunctionUploadHostTests.FunctionHostFactory>
{
    // Every field that takes free text. A new one is a decision: add it here with the endpoint's reason.
    private static readonly string[] FreeTextFields =
    [
        "GET v1/tenant/vms/{vmId:guid}/console ticket",
        "POST v1/tenant/api-tokens token",
        "POST v1/tenant/function-secrets value",
        "POST v1/tenant/function-secrets/{name}/versions value",
        "POST v1/tenant/functions/{functionId:guid}/key key",
        "POST v1/tenant/functions/{functionId:guid}/versions env",
        "POST v1/tenant/ssh-keys publicKey",
        "POST v1/tenant/vms consolePassword",
        "POST v1/tenant/vms userData",
        "POST v1/tenant/vms/{vmId:guid}/console-tickets ticket",
    ];

    private List<(string Route, RouteEndpoint Endpoint)> V1Routes()
    {
        factory.CreateClient(); // starts the host so the routing table exists
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<EndpointDefinition>() != null)
            .Where(e => e.RoutePattern.RawText!.TrimStart('/').StartsWith("v1/", StringComparison.OrdinalIgnoreCase))
            .SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods
                .Select(m => ($"{m} {e.RoutePattern.RawText!.TrimStart('/')}", e)))
            .ToList();
        Assert.True(routes.Count > 60, $"only {routes.Count} /v1 routes seen: the scan is blind");
        return routes;
    }

    [Fact]
    public void OnlyTheListedFields_TakeFreeText_EachWithItsReason()
    {
        var declared = V1Routes()
            .SelectMany(r => r.Endpoint.Metadata.GetOrderedMetadata<FreeText>().Select(f => (r.Route, Field: f)))
            .ToList();

        Assert.Equal(FreeTextFields, declared.Select(d => $"{d.Route} {d.Field.Field}").Order(StringComparer.Ordinal));
        Assert.All(declared, d => Assert.False(string.IsNullOrWhiteSpace(d.Field.Why)));
    }

    // The middleware reads JSON. A form is read by its endpoint, which must call InputGate itself.
    [Fact]
    public void OnlyTheFunctionUpload_TakesAForm()
    {
        string endpoints = Path.Combine(RepoRoot.ControlPlane, "Titan.Infrastructure", "Endpoints");
        var forms = Directory.EnumerateFiles(endpoints, "*Endpoint.cs", SearchOption.AllDirectories)
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bAllow(FileUploads|FormData)\("))
            .Select(f => Path.GetFileName(f));

        Assert.Equal(["UploadFunctionVersionEndpoint.cs"], forms);
        Assert.Equal(["POST v1/tenant/functions/{functionId:guid}/versions"],
            V1Routes().Where(r => r.Endpoint.Metadata.GetMetadata<GatesItsOwnForm>() != null).Select(r => r.Route));
    }

    private async Task<HttpClient> TenantClientAsync()
    {
        Tenant tenant = Tenant.CreatePending("t-" + Guid.NewGuid().ToString("N")[..8], "kc-" + Guid.NewGuid());
        tenant.Approve();
        string secret = "ovc_" + new string('a', 11) + Guid.NewGuid().ToString("N");
        ApiToken token = ApiToken.Create(tenant.Id, tenant.Members.Single().KeycloakUserId, "ci", secret, 90, DateTimeOffset.UtcNow);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TitanDbContext>();
            db.Tenants.Add(tenant);
            db.ApiTokens.Add(token);
            await db.SaveChangesAsync();
        }
        HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + secret);
        return client;
    }

    private static HttpRequestMessage Post(string path, object body) => new(HttpMethod.Post, path)
    {
        Content = JsonContent.Create(body),
        Headers = { { "Idempotency-Key", Guid.NewGuid().ToString() } },
    };

    private static object TokenNamed(string name) => new { name, token = "ovc_" + new string('b', 11) + Guid.NewGuid().ToString("N") };

    private static async Task AssertRefusedAsync(HttpResponseMessage response, string value)
    {
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode}: {body}");
        using JsonDocument envelope = JsonDocument.Parse(body);
        Assert.Equal("VALIDATION_ERROR", envelope.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain(value, envelope.RootElement.GetProperty("title").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("rg-x'); DROP TABLE core.vms;--")]
    [InlineData("rg-<script>alert(1)</script>")]
    [InlineData("update server")]
    [InlineData("a\0b")]
    public async Task ADangerousName_IsRefused_AndNotStored(string name)
    {
        HttpClient client = await TenantClientAsync();

        HttpResponseMessage response = await client.SendAsync(Post("/v1/tenant/api-tokens", TokenNamed(name)));

        await AssertRefusedAsync(response, name);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TitanDbContext>();
        List<string> names = await db.ApiTokens.Select(t => t.Name).ToListAsync();
        Assert.DoesNotContain(name, names);
    }

    // A NUL reached PostgreSQL before the gate and came back as a 500.
    [Fact]
    public async Task ANul_InAPlainOrAFreeTextField_Is400()
    {
        HttpClient client = await TenantClientAsync();
        var volume = new { name = "data", volumeOfferingId = "ssd\0", clusterId = "c", sizeGb = 1 };

        await AssertRefusedAsync(await client.SendAsync(Post("/v1/tenant/volumes", volume)), "\0");
        await AssertRefusedAsync(await client.SendAsync(Post("/v1/tenant/ssh-keys", new { name = "k", publicKey = "ssh-ed25519 A\0" })), "\0");
    }

    // The JSON reader's own sentence names .NET types and positions.
    [Fact]
    public async Task AValueOfTheWrongType_NamesTheField_AndNoInternalType()
    {
        HttpClient client = await TenantClientAsync();

        HttpResponseMessage response = await client.SendAsync(Post("/v1/tenant/api-tokens", new { name = 5 }));

        await AssertRefusedAsync(response, "System.");
        string answer = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("LineNumber", answer, StringComparison.Ordinal);
        Assert.Contains("name", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEmptyJsonBody_IsNamedAsSuch()
    {
        HttpClient client = await TenantClientAsync();
        HttpRequestMessage request = Post("/v1/tenant/api-tokens", new { });
        request.Content = new StringContent("", Encoding.UTF8, "application/json");

        HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("body", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AQueryValueOfTheWrongType_NamesTheParameter_NotTheValueOrTheInternalType()
    {
        HttpClient client = await TenantClientAsync();

        HttpResponseMessage response = await client.GetAsync($"/v1/tenant/functions/{Guid.NewGuid()}/logs?since=zzz");

        await AssertRefusedAsync(response, "zzz");
        string answer = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("DateTime", answer, StringComparison.Ordinal);
        Assert.Contains("since", answer, StringComparison.OrdinalIgnoreCase);
    }

    // A NUL in a path is the web server's own 400, before any of this code.
    [Theory]
    [InlineData("DELETE", "/v1/tenant/function-secrets/a%3Bb")]
    [InlineData("GET", "/v1/templates?clusterId=a%3Bb")]
    public async Task ADangerousRouteOrQueryValue_Is400(string method, string path)
    {
        HttpClient client = await TenantClientAsync();

        await AssertRefusedAsync(await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)), "a;b");
    }

    [Fact]
    public async Task AVietnameseName_AndARandomTokenWithTwoHyphens_AreAccepted()
    {
        HttpClient client = await TenantClientAsync();
        var body = new { name = "Máy chủ kế toán", token = "ovc_--" + new string('c', 9) + Guid.NewGuid().ToString("N") };

        HttpResponseMessage response = await client.SendAsync(Post("/v1/tenant/api-tokens", body));

        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AnIdempotencyKeyOver255Characters_Is400()
    {
        HttpClient client = await TenantClientAsync();
        HttpRequestMessage request = Post("/v1/tenant/api-tokens", TokenNamed("ci"));
        request.Headers.Remove("Idempotency-Key");
        request.Headers.Add("Idempotency-Key", new string('k', 256));

        await AssertRefusedAsync(await client.SendAsync(request), "kkkk");
    }

    [Theory]
    [InlineData("application/x-www-form-urlencoded", HttpStatusCode.BadRequest)] // the gate's: the framework lets a form through
    [InlineData("application/xml", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("text/plain", HttpStatusCode.UnsupportedMediaType)]
    public async Task ABodyOfAnotherType_IsNotRead(string contentType, HttpStatusCode expected)
    {
        HttpClient client = await TenantClientAsync();
        HttpRequestMessage create = Post("/v1/tenant/api-tokens", new { });
        create.Content = new StringContent("name=a%3Bb", Encoding.UTF8, contentType);
        var list = new HttpRequestMessage(HttpMethod.Get, "/v1/templates") { Content = new StringContent("clusterId=a%3Bb", Encoding.UTF8, contentType) };

        HttpResponseMessage created = await client.SendAsync(create);
        HttpResponseMessage listed = await client.SendAsync(list);

        Assert.Equal(expected, created.StatusCode);
        string answer = await listed.Content.ReadAsStringAsync();
        Assert.DoesNotContain("a;b", answer, StringComparison.Ordinal);
    }

    // Before the gate says anything about a body, the caller is known.
    [Fact]
    public async Task ACallerWithoutAToken_Is401_NotTheGates400()
    {
        HttpResponseMessage response = await factory.CreateClient().SendAsync(Post("/v1/tenant/api-tokens", TokenNamed("a;b")));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("""{"runtime":"python3.15","handler":"main.handler","schedule":"a;b"}""", "'schedule' ")]
    [InlineData("""{"runtime":"python3.15","handler":"main.handler","env":{"A;B":"x"}}""", "A field name ")]
    public async Task TheUploadsConfigPart_GoesThroughTheGate(string config, string expected)
    {
        HttpClient client = await TenantClientAsync();
        var form = new MultipartFormDataContent
        {
            { new StringContent(config, Encoding.UTF8, new MediaTypeHeaderValue("application/json")), "config" },
            { new ByteArrayContent([1]), "code", "code.zip" },
        };
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/tenant/functions/{Guid.NewGuid()}/versions") { Content = form };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        HttpResponseMessage response = await client.SendAsync(request);

        await AssertRefusedAsync(response, "A;B");
        using JsonDocument envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.StartsWith(expected, envelope.RootElement.GetProperty("title").GetString());
    }

    // The web server keeps %2F in a route value, so the gate reads it as the slash it stands for.
    [Fact]
    public async Task ACommentOpener_WhoseSlashIsEscapedInThePath_Is400()
    {
        HttpClient client = await TenantClientAsync();

        await AssertRefusedAsync(await client.DeleteAsync("/v1/tenant/function-secrets/a%2F*b"), "a/*b");
    }

    [Fact]
    public async Task ALimitThatIsNotANumber_Is400_AndNoLimitIsNot()
    {
        HttpClient client = await TenantClientAsync();

        await AssertRefusedAsync(await client.GetAsync("/v1/tenant/activity?limit=zzz"), "zzz");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/tenant/activity?limit=5")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/tenant/activity")).StatusCode);
    }

    [Theory]
    [InlineData("""{"runtime":"python3.15","memoryMiB":"big"}""", "memoryMiB")]
    [InlineData("""{"runtime":"python3.15","env":{"A":5}}""", "env")]
    [InlineData("[1]", "not a JSON object")]
    [InlineData("{", "not valid JSON")]
    public async Task TheUploadsConfigPart_SaysWhatIsWrongWithIt(string config, string expected)
    {
        HttpClient client = await TenantClientAsync();
        var form = new MultipartFormDataContent { { new StringContent(config, Encoding.UTF8, "application/json"), "config" } };
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/tenant/functions/{Guid.NewGuid()}/versions") { Content = form };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        HttpResponseMessage response = await client.SendAsync(request);

        await AssertRefusedAsync(response, "System.");
        using JsonDocument envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains(expected, envelope.RootElement.GetProperty("title").GetString());
    }
}
