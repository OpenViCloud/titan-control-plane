using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Titan.Domain.Aggregates.ApiToken;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Aggregates.Tenant;
using Titan.Infrastructure.Persistence;

namespace Titan.Tests.Api;

/// A function's hostnames through the host as Program.cs wires it, with the function domain configured
/// (titan-ops features/ovc-function/design.md#function-custom-domain): the list names what the customer points a CNAME at.
// FullHost — its own CI process, for the reason CatalogContractTests gives.
[Trait("Category", "FullHost")]
[Collection("Http")]
public class FunctionHostnamesHostTests(FunctionHostnamesHostTests.DomainHostFactory factory)
    : IClassFixture<FunctionHostnamesHostTests.DomainHostFactory>
{
    public sealed class DomainHostFactory() : RealHostFactory(new Dictionary<string, string?>(),
        new Dictionary<string, string> { ["FunctionUrl:Domain"] = "fn.test" });

    [Fact]
    public async Task TheList_NamesTheFallbackOriginOfTheFunctionDomain_AsTheCnameTarget()
    {
        Tenant tenant = Tenant.CreatePending("t-" + Guid.NewGuid().ToString("N")[..8], "kc-" + Guid.NewGuid());
        tenant.Approve();
        string secret = "ovc_" + Convert.ToBase64String(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray())
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        ApiToken token = ApiToken.Create(tenant.Id, tenant.Members.Single().KeycloakUserId, "ci", secret, 90, DateTimeOffset.UtcNow);
        Function function = TestFunctions.AFunction(tenant.Id);
        function.Running();
        function.AddHostname(Guid.NewGuid(), CustomHostname.Parse("api.example.com"));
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

        using JsonDocument list = JsonDocument.Parse(await client.GetStringAsync($"/v1/tenant/functions/{function.Id}/hostnames"));

        JsonElement row = Assert.Single(list.RootElement.EnumerateArray());
        Assert.Equal(("api.example.com", "domains.fn.test"),
            (row.GetProperty("hostname").GetString(), row.GetProperty("cnameTarget").GetString()));
    }
}
