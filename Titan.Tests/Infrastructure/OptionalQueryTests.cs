using Microsoft.AspNetCore.Http;
using Titan.Application.Exceptions;
using Titan.Infrastructure.Endpoints;

namespace Titan.Tests.Infrastructure;

public class OptionalQueryTests
{
    private static HttpRequest Request(string query)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(query);
        return context.Request;
    }

    [Fact]
    public void AParameterLeftOut_IsNull_AndOneOfItsTypeIsRead()
    {
        Guid id = Guid.NewGuid();

        Assert.Null(OptionalQuery.Of<Guid>(Request(""), "tenantId"));
        Assert.Equal(id, OptionalQuery.Of<Guid>(Request($"?tenantId={id}"), "tenantId"));
        Assert.Equal(-1, OptionalQuery.Of<int>(Request("?limit=-1"), "limit"));
    }

    // Read as absent, it would widen a list to every tenant.
    [Theory]
    [InlineData("?tenantId=abc")]
    [InlineData("?tenantId=")]
    [InlineData("?tenantId=6f3f0a52-1d6c-4c1e-9d0e-3a4f0f2b7c11&tenantId=6f3f0a52-1d6c-4c1e-9d0e-3a4f0f2b7c12")]
    public void AnythingElse_IsRefused_AndNotRepeated(string query)
    {
        BadRequestException refusal = Assert.Throws<BadRequestException>(() => OptionalQuery.Of<Guid>(Request(query), "tenantId"));

        Assert.Equal("VALIDATION_ERROR", refusal.Code);
        Assert.Equal("The value of 'tenantId' is not of the type this parameter takes.", refusal.Message);
    }
}
