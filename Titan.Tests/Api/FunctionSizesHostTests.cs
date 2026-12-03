using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Titan.Domain.Aggregates.ApiToken;
using Titan.Domain.Aggregates.Tenant;
using Titan.Infrastructure.Persistence;

namespace Titan.Tests.Api;

/// The sizes of a function through the host as Program.cs wires it (titan-ops features/ovc-function/design.md#function-billing):
/// the migration's five rows, the CPU that goes with each, and the bearer the route asks for.
// FullHost — its own CI process, for the reason CatalogContractTests gives.
[Trait("Category", "FullHost")]
[Collection("Http")]
public class FunctionSizesHostTests(FunctionUploadHostTests.FunctionHostFactory factory)
    : IClassFixture<FunctionUploadHostTests.FunctionHostFactory>
{
    [Fact]
    public async Task TheSizes_WithoutAToken_Are401()
    {
        HttpResponseMessage response = await factory.CreateClient().GetAsync("/v1/function-sizes");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TheSizes_AreTheFiveOfTheMigration_SmallestFirst_WithTheCpuAndThePriceAnHour()
    {
        Tenant tenant = Tenant.CreatePending("t-" + Guid.NewGuid().ToString("N")[..8], "kc-" + Guid.NewGuid());
        tenant.Approve();
        string secret = "ovc_" + Convert.ToBase64String(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray())
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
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

        using JsonDocument sizes = JsonDocument.Parse(await client.GetStringAsync("/v1/function-sizes"));

        var rows = sizes.RootElement.EnumerateArray()
            .Select(s => (s.GetProperty("memoryMiB").GetInt32(), s.GetProperty("cpuMillicores").GetInt32(), s.GetProperty("pricePerHour").GetDecimal()))
            .ToArray();
        Assert.Equal([(128, 125, 21m), (256, 250, 43m), (512, 500, 85m), (1024, 1000, 170m), (2048, 2000, 340m)], rows);
    }
}
