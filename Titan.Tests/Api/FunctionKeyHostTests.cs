using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Titan.Domain.Aggregates.ApiToken;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Aggregates.ProviderCommand;
using Titan.Domain.Aggregates.Tenant;
using Titan.Infrastructure.Persistence;

namespace Titan.Tests.Api;

/// The key that locks a function's URL through the host as Program.cs wires it
/// (titan-ops features/ovc-function/design.md#function-url): the route, the Idempotency-Key middleware, the body
/// validation, the row, the provider command, and what the read side shows. The bearer is an API token of the tenant.
// FullHost — its own CI process, for the reason CatalogContractTests gives.
[Trait("Category", "FullHost")]
[Collection("Http")]
public class FunctionKeyHostTests(FunctionUploadHostTests.FunctionHostFactory factory)
    : IClassFixture<FunctionUploadHostTests.FunctionHostFactory>
{
    private const string FunctionCluster = "fn-test";
    private static readonly string Key = "ovcf_" + new string('k', 43);

    private async Task<(HttpClient Client, Function Function)> ClientWithAFunctionAsync(bool running, bool runtimeChecksKey = true)
    {
        Tenant tenant = Tenant.CreatePending("t-" + Guid.NewGuid().ToString("N")[..8], "kc-" + Guid.NewGuid());
        tenant.Approve();
        string secret = "ovc_" + Convert.ToBase64String(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray())
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        ApiToken token = ApiToken.Create(tenant.Id, tenant.Members.Single().KeycloakUserId, "ci", secret, 90, DateTimeOffset.UtcNow);
        Function function = Function.Create(tenant.Id, FunctionCluster, "hello");
        if (running)
        {
            function.Running(runtimeChecksKey: runtimeChecksKey);
        }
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

    private static HttpRequestMessage SetKey(Guid functionId, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/tenant/functions/{functionId}/key") { Content = JsonContent.Create(new { key }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    private async Task<Function> ReloadAsync(Guid functionId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TitanDbContext>();
        return await db.Functions.AsNoTracking().Include(f => f.Versions).SingleAsync(f => f.Id == functionId);
    }

    [Fact]
    public async Task AKeyOnAFunctionNothingRuns_Is201WithItsGeneration_StoredAsItsHash_AndTheFunctionReadsAsKeyed()
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync(running: false);

        HttpResponseMessage response = await client.SendAsync(SetKey(function.Id, Key));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using JsonDocument created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(["version"], created.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(1, created.RootElement.GetProperty("version").GetInt32());
        Function stored = await ReloadAsync(function.Id);
        Assert.Equal(FunctionKeySecret.HashOf(Key), stored.KeySha256);
        using JsonDocument read = JsonDocument.Parse(await client.GetStringAsync($"/v1/tenant/functions/{function.Id}"));
        Assert.Equal(("key", 1), (read.RootElement.GetProperty("authMode").GetString(), read.RootElement.GetProperty("keyVersion").GetInt32()));
        Assert.DoesNotContain(FunctionKeySecret.HashOf(Key), read.RootElement.GetRawText());
    }

    [Fact]
    public async Task AFunctionThatNeverHadAKey_ReadsAsPublic()
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync(running: false);

        using JsonDocument read = JsonDocument.Parse(await client.GetStringAsync($"/v1/tenant/functions/{function.Id}"));

        Assert.Equal("public", read.RootElement.GetProperty("authMode").GetString());
        Assert.Equal(JsonValueKind.Null, read.RootElement.GetProperty("keyVersion").ValueKind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ovcf_short")]
    [InlineData("not a key")]
    public async Task AKeyThatIsNotOvcfAnd43Characters_Is400_AndNothingIsStored(string key)
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync(running: false);

        HttpResponseMessage response = await client.SendAsync(SetKey(function.Id, key));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION_ERROR", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
        Assert.Null((await ReloadAsync(function.Id)).KeySha256);
    }

    [Fact]
    public async Task AKeyOnARunningFunction_IsADeployOfTheRunningVersion_WhoseCommandCarriesTheHash_NotTheKey()
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync(running: true);

        HttpResponseMessage response = await client.SendAsync(SetKey(function.Id, Key));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Function stored = await ReloadAsync(function.Id);
        Assert.Equal(FunctionStatus.Deploying, stored.Status);
        Assert.Equal(function.RunningVersionId, stored.DeployingVersionId);
        Assert.False(stored.HasKey, "the key is the function's only when the deploy is done");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TitanDbContext>();
        ProviderCommand command = await db.ProviderCommands.AsNoTracking()
            .SingleAsync(c => c.Kind == ProviderCommandKinds.FunctionDeploy && c.ResourceId == function.Id);
        using JsonDocument payload = JsonDocument.Parse(command.Payload);
        Assert.Equal(FunctionKeySecret.HashOf(Key), payload.RootElement.GetProperty("key").GetProperty("sha256").GetString());
        Assert.DoesNotContain(Key, command.Payload);
    }

    [Fact]
    public async Task AKeyWhenTheRunningVersionsRuntimeDoesNotCheckOne_Is422_FunctionKeyUnsupported_AndNothingWaits()
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync(running: true, runtimeChecksKey: false);

        HttpResponseMessage response = await client.SendAsync(SetKey(function.Id, Key));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("FUNCTION_KEY_UNSUPPORTED", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
        Assert.Equal(FunctionStatus.Active, (await ReloadAsync(function.Id)).Status);
    }

    [Fact]
    public async Task RemovingAKey_Is202_AndWithoutOneNothingHappens()
    {
        (HttpClient client, Function function) = await ClientWithAFunctionAsync(running: false);

        Assert.Equal(HttpStatusCode.Accepted, (await client.DeleteAsync($"/v1/tenant/functions/{function.Id}/key")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(SetKey(function.Id, Key))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await client.DeleteAsync($"/v1/tenant/functions/{function.Id}/key")).StatusCode);

        Assert.Null((await ReloadAsync(function.Id)).KeySha256);
    }

    [Fact]
    public async Task AnotherTenantsFunction_Is404_AndWithoutACredential_Is401()
    {
        (_, Function function) = await ClientWithAFunctionAsync(running: false);
        (HttpClient other, _) = await ClientWithAFunctionAsync(running: false);

        Assert.Equal(HttpStatusCode.NotFound, (await other.SendAsync(SetKey(function.Id, Key))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/v1/tenant/functions/{function.Id}/key")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().SendAsync(SetKey(function.Id, Key))).StatusCode);
    }

    [Fact]
    public async Task TheSpec_HasTheKeyRoutes_AndTheFunctionsAuthModeAndKeyVersion()
    {
        (HttpClient client, _) = await ClientWithAFunctionAsync(running: false);

        using JsonDocument spec = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));

        JsonElement key = spec.RootElement.GetProperty("paths").GetProperty("/v1/tenant/functions/{functionId}/key");
        Assert.Equal(["delete", "post"], key.EnumerateObject().Select(p => p.Name).Order().ToArray());
        JsonElement function = spec.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("FunctionQueryResult").GetProperty("properties");
        Assert.True(function.TryGetProperty("authMode", out _) && function.TryGetProperty("keyVersion", out _));
        Assert.False(function.TryGetProperty("keySha256", out _));
    }
}
