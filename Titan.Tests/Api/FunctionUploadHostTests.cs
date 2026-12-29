using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Titan.Domain.Aggregates.ApiToken;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Aggregates.Tenant;
using Titan.Infrastructure.Persistence;

namespace Titan.Tests.Api;

/// An upload through the host as Program.cs wires it (titan-ops features/ovc-function/design.md#code-storage): the route's
/// own body limit, the multipart read, the real inspector, the Idempotency-Key middleware, and the version list. The
/// function is stored directly; the bearer is an API token of its tenant.
// FullHost — its own CI process, for the reason CatalogContractTests gives.
[Trait("Category", "FullHost")]
[Collection("Http")]
public class FunctionUploadHostTests(FunctionUploadHostTests.FunctionHostFactory factory)
    : IClassFixture<FunctionUploadHostTests.FunctionHostFactory>
{
    private const string FunctionCluster = "fn-test";

    public sealed class FunctionHostFactory() : RealHostFactory(new Dictionary<string, string?>(), Settings());

    // Read while Program.cs builds the host. A function cluster makes the bucket, the registry and the secrets' master key
    // required; the first two point at hosts no rejected upload reaches. A valid upload, which writes both, is measured on
    // dev. The key is 32 zero bytes: a test value, it encrypts nothing here.
    private static Dictionary<string, string> Settings() => new()
    {
        ["FunctionClusters:0:Id"] = FunctionCluster,
        ["FunctionCode:Endpoint"] = "https://s3.function.test",
        ["FunctionCode:Region"] = "auto",
        ["FunctionCode:Bucket"] = "titan-function-test",
        ["FunctionCode:AccessKeyId"] = "key-id",
        ["FunctionCode:SecretAccessKey"] = "secret",
        ["FunctionRegistry:PushUrl"] = "http://registry.function.test:5100",
        ["FunctionRegistry:PullHost"] = "localhost:5100",
        ["FunctionLogs:Url"] = "http://logs.function.test:9428",
        ["FunctionLogs:Username"] = "titan",
        ["FunctionLogs:Password"] = "logs-password",
        ["FunctionSecrets:ActiveKeyId"] = "test",
        ["FunctionSecrets:Keys:test"] = Convert.ToBase64String(new byte[32]),
    };

    private async Task<(HttpClient Client, Function Function)> ClientWithAFunctionAsync()
    {
        Tenant tenant = Tenant.CreatePending("t-" + Guid.NewGuid().ToString("N")[..8], "kc-" + Guid.NewGuid());
        tenant.Approve();
        string secret = "ovc_" + Convert.ToBase64String(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray())
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        ApiToken token = ApiToken.Create(tenant.Id, tenant.Members.Single().KeycloakUserId, "ci", secret, 90, DateTimeOffset.UtcNow);
        Function function = Function.Create(tenant.Id, FunctionCluster, "hello");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TitanDbContext>();
            db.Tenants.Add(tenant);
            db.ApiTokens.Add(token);
            db.Functions.Add(function);
            await db.SaveChangesAsync();
        }
        HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + secret);
        return (client, function);
    }

    private static HttpRequestMessage Upload(Guid functionId, byte[] code, string config = """{"runtime":"python3.15","handler":"main.handler"}""")
    {
        var form = new MultipartFormDataContent();
        var configPart = new StringContent(config);
        configPart.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        form.Add(configPart, "config");
        var codePart = new ByteArrayContent(code);
        codePart.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(codePart, "code", "code.zip");
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/tenant/functions/{functionId}/versions") { Content = form };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    private async Task<int> VersionRowsAsync(Guid functionId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TitanDbContext>();
        return await db.Set<FunctionVersion>().CountAsync(v => v.FunctionId == functionId);
    }

    private static async Task<string?> CodeOfAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString();

    [Fact]
    public async Task ACodePartOver50MiB_Is413_FunctionCodeTooLarge_AndNoVersion()
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync();

        HttpResponseMessage response = await client.SendAsync(Upload(function.Id, new byte[50 * 1024 * 1024 + 1]));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("FUNCTION_CODE_TOO_LARGE", await CodeOfAsync(response));
        Assert.Equal(0, await VersionRowsAsync(function.Id));
    }

    [Fact]
    public async Task ACodePartTheInspectorRefuses_Is422_FunctionCodeInvalid_AndNoVersion()
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync();

        HttpResponseMessage response = await client.SendAsync(Upload(function.Id, "not a zip"u8.ToArray()));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("FUNCTION_CODE_INVALID", await CodeOfAsync(response));
        Assert.Equal(0, await VersionRowsAsync(function.Id));
    }

    [Fact]
    public async Task AFormWithoutTheCodePart_Is400()
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync();
        var form = new MultipartFormDataContent { { new StringContent("""{"runtime":"go"}"""), "config" } };
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/tenant/functions/{function.Id}/versions") { Content = form };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await CodeOfAsync(response));
    }

    // The instances a version keeps running are below its ceiling (titan-ops features/ovc-function/design.md#function-limits).
    [Theory]
    [InlineData("""{"runtime":"python3.15","handler":"main.handler","minInstances":5,"maxInstances":5}""")]
    [InlineData("""{"runtime":"python3.15","handler":"main.handler","maxInstances":11}""")]
    [InlineData("""{"runtime":"python3.15","handler":"main.handler","minInstances":10}""")]
    public async Task AMinNotBelowTheMax_OrAMaxOutOfRange_Is400_AndNoVersion(string config)
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync();

        HttpResponseMessage response = await client.SendAsync(Upload(function.Id, "not read"u8.ToArray(), config));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await CodeOfAsync(response));
        Assert.Equal(0, await VersionRowsAsync(function.Id));
    }

    // FastEndpoints answers a JsonException of the handler as it does one of the request's body: a 400 nobody logs.
    [Fact]
    public async Task AStoredEnvThatCannotBeRead_Is500_NotTheCallersFault()
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TitanDbContext>();
            Function stored = await db.Functions.Include(f => f.Versions).SingleAsync(f => f.Id == function.Id);
            stored.WithVersion();
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE core.function_versions SET env = jsonb_build_object('A', 5) WHERE function_id = {function.Id}""");
        }

        HttpResponseMessage response = await client.GetAsync($"/v1/tenant/functions/{function.Id}/versions");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("INTERNAL_ERROR", await CodeOfAsync(response));
    }

    private static HttpRequestMessage UploadFrom(Guid functionId, string config)
    {
        var form = new MultipartFormDataContent { { new StringContent(config, System.Text.Encoding.UTF8, "application/json"), "config" } };
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/tenant/functions/{functionId}/versions") { Content = form };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    [Fact]
    public async Task AFormThatNamesAVersionTheFunctionHasNot_Is404_FunctionVersionNotFound_AndNoVersion()
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync();

        HttpResponseMessage response = await client.SendAsync(UploadFrom(function.Id, $$"""{"fromVersionId":"{{Guid.NewGuid()}}"}"""));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("FUNCTION_VERSION_NOT_FOUND", await CodeOfAsync(response));
        Assert.Equal(0, await VersionRowsAsync(function.Id));
    }

    [Fact]
    public async Task AFormWithTheCodePartAndAVersion_Is400()
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync();
        HttpRequestMessage request = Upload(function.Id, [1, 2, 3], $$"""{"runtime":"go","fromVersionId":"{{Guid.NewGuid()}}"}""");

        HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await CodeOfAsync(response));
        Assert.Equal(0, await VersionRowsAsync(function.Id));
    }

    // The spec the CLI and the provider are generated from must say what the form holds
    // (titan-ops features/ovc-function/design.md#function-surfaces): oapi-codegen has no body to give them otherwise.
    [Fact]
    public async Task TheSpec_DeclaresTheUploadAsAMultipartForm_OfAConfigThatHasASchema_AndABinaryCode()
    {
        (HttpClient client, _) = await ClientWithAFunctionAsync();

        using JsonDocument spec = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));

        JsonElement operation = spec.RootElement.GetProperty("paths").GetProperty("/v1/tenant/functions/{functionId}/versions").GetProperty("post");
        JsonElement form = operation.GetProperty("requestBody").GetProperty("content").GetProperty("multipart/form-data").GetProperty("schema");
        JsonElement properties = form.GetProperty("properties");
        Assert.Equal("#/components/schemas/UploadFunctionVersionConfig", properties.GetProperty("config").GetProperty("$ref").GetString());
        Assert.Equal(("string", "binary"), (properties.GetProperty("code").GetProperty("type").GetString(), properties.GetProperty("code").GetProperty("format").GetString()));
        // The code part is optional: a form names a version to take the code from instead.
        Assert.Equal(["config"], form.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).Order().ToArray());
        Assert.True(operation.GetProperty("requestBody").GetProperty("required").GetBoolean());
        JsonElement config = spec.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("UploadFunctionVersionConfig").GetProperty("properties");
        Assert.Equal(["cronTimeoutSeconds", "env", "fromVersionId", "handler", "maxInstances", "memoryMiB", "minInstances", "runtime", "schedule", "secrets", "timeoutSeconds"],
            config.EnumerateObject().Select(p => p.Name).Order().ToArray());
    }

    [Fact]
    public async Task TheCatalog_OfACustomer_NamesTheFunctionCluster_AndTheRuntimesANewVersionTakes()
    {
        (HttpClient client, _) = await ClientWithAFunctionAsync();

        using JsonDocument clusters = JsonDocument.Parse(await client.GetStringAsync("/v1/function-clusters"));
        using JsonDocument runtimes = JsonDocument.Parse(await client.GetStringAsync("/v1/function-runtimes"));

        Assert.Equal([FunctionCluster], clusters.RootElement.EnumerateArray().Select(c => c.GetProperty("id").GetString()!).ToArray());
        string[] names = runtimes.RootElement.EnumerateArray().Select(r => r.GetProperty("name").GetString()!).ToArray();
        Assert.Contains("python3.15", names);
        Assert.Contains("go", names);
    }

    [Fact]
    public async Task TheCatalog_WithoutACredential_Is401()
    {
        HttpClient anonymous = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/v1/function-clusters")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/v1/function-runtimes")).StatusCode);
    }
}
