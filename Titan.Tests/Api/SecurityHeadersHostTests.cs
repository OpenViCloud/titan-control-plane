using System.Net;

namespace Titan.Tests.Api;

/// The security headers of every kind of answer (titan-ops architecture/security-headers.md#security-headers).
// FullHost — WebApplicationFactory test; own CI process (see CatalogContractTests for why).
[Trait("Category", "FullHost")]
[Collection("Http")]
public class SecurityHeadersHostTests(SecurityHeadersHostTests.TokenFactory factory)
    : IClassFixture<SecurityHeadersHostTests.TokenFactory>
{
    private const string InternalToken = "test-token";
    private const string ApiPolicy = "default-src 'none'; frame-ancestors 'none'";

    [Theory]
    [InlineData("/v1/clusters", HttpStatusCode.OK, ApiPolicy)]
    [InlineData("/v1/tenant", HttpStatusCode.Unauthorized, ApiPolicy)]
    [InlineData("/no-such-route", HttpStatusCode.NotFound, ApiPolicy)]
    [InlineData("/swagger/index.html", HttpStatusCode.OK, "frame-ancestors 'none'")]
    public async Task EveryAnswer_CarriesTheSecurityHeaders(string path, HttpStatusCode expected, string policy)
    {
        HttpResponseMessage response = await factory.CreateClient().GetAsync(path);

        Assert.Equal(expected, response.StatusCode);
        AssertHeaders(response, policy);
    }

    // The exception handler clears the headers it finds before it writes the error.
    [Fact]
    public async Task AnAnswerOfTheExceptionHandler_CarriesThemToo()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/internal/provider-commands/leases/{Guid.NewGuid()}");
        request.Headers.Add("X-Internal-Token", InternalToken);

        HttpResponseMessage response = await factory.CreateClient().SendAsync(request);

        Assert.Contains("PROVIDER_COMMAND_LEASE_NOT_FOUND", await response.Content.ReadAsStringAsync());
        AssertHeaders(response, ApiPolicy);
    }

    private static void AssertHeaders(HttpResponseMessage response, string policy)
    {
        Assert.Equal(policy, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("max-age=31536000", Assert.Single(response.Headers.GetValues("Strict-Transport-Security")));
    }

    public sealed class TokenFactory() : RealHostFactory(
        new Dictionary<string, string?> { ["Internal:Token"] = InternalToken }, new Dictionary<string, string>());
}
