using System.Text;
using Microsoft.AspNetCore.Http;
using Titan.Application.Exceptions;
using Titan.Infrastructure.Endpoints;

namespace Titan.Tests.Infrastructure;

/// Which parts of which requests the gate reads (titan-ops architecture/http-contract.md#input-gate).
public class InputGateMiddlewareTests
{
    private static DefaultHttpContext Request(string path, string? body = null, string contentType = "application/json",
        params object[] metadata)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = body == null ? "GET" : "POST";
        context.Request.Path = path;
        if (body != null)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = contentType;
        }
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(metadata), "test"));
        return context;
    }

    private static async Task<string?> BodySeenByTheEndpointAsync(HttpContext context)
    {
        string? seen = null;
        await new InputGateMiddleware(async c => seen = await new StreamReader(c.Request.Body).ReadToEndAsync()).InvokeAsync(context);
        return seen;
    }

    private static async Task AssertRefusedAsync(HttpContext context)
    {
        bool called = false;
        var gate = new InputGateMiddleware(_ => { called = true; return Task.CompletedTask; });

        BadRequestException refusal = await Assert.ThrowsAsync<BadRequestException>(() => gate.InvokeAsync(context));

        Assert.Equal("VALIDATION_ERROR", refusal.Code);
        Assert.False(called);
    }

    [Fact]
    public async Task ACleanBody_ReachesTheEndpointWhole()
    {
        const string body = """{"name":"web-01"}""";

        Assert.Equal(body, await BodySeenByTheEndpointAsync(Request("/v1/tenant/vms", body)));
    }

    [Theory]
    [InlineData("/v1/tenant/vms")]
    [InlineData("/V1/tenant/vms")] // routing ignores case
    [InlineData("/v1/admin/topups/grant")]
    public async Task ADangerousBody_IsRefused(string path)
    {
        await AssertRefusedAsync(Request(path, """{"name":"a;b"}"""));
    }

    // The type a client declares does not decide whether the body is read.
    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/vnd.x+json")]
    [InlineData("")]
    public async Task ADangerousJsonBody_IsRefused_WhateverItsDeclaredType(string contentType)
    {
        await AssertRefusedAsync(Request("/v1/tenant/vms", """{"name":"a;b"}""", contentType));
    }

    // What the gate cannot read it does not let through as JSON; another type is the endpoint's 415.
    [Fact]
    public async Task ABodyThatIsNotJson_IsRefusedWhenItSaysItIs()
    {
        await AssertRefusedAsync(Request("/v1/tenant/vms", "{\"name\":"));
        await AssertRefusedAsync(Request("/v1/tenant/vms", new string('[', 5000), "application/json; charset=utf-8"));

        Assert.Equal("<a/>", await BodySeenByTheEndpointAsync(Request("/v1/tenant/vms", "<a/>", "application/xml")));
    }

    // The binder decodes by the declared charset and the gate reads UTF-8: under another one they would see different text.
    [Theory]
    [InlineData("application/json; charset=iso-8859-1", false)]
    [InlineData("application/json; charset=utf-7", false)]
    [InlineData("application/json; charset=\"UTF-8\"", true)]
    public async Task AJsonBodyInAnotherCharset_IsRefused(string contentType, bool passes)
    {
        const string body = """{"name":"web-01"}""";
        DefaultHttpContext request = Request("/v1/tenant/vms", body, contentType);

        if (passes)
        {
            Assert.Equal(body, await BodySeenByTheEndpointAsync(request));
        }
        else
        {
            await AssertRefusedAsync(request);
        }
    }

    // The binder reads form fields into a request, and the gate reads only JSON.
    [Theory]
    [InlineData("multipart/form-data; boundary=x")]
    [InlineData("application/x-www-form-urlencoded")]
    public async Task AForm_IsRefused_UnlessTheEndpointGatesItItself(string contentType)
    {
        await AssertRefusedAsync(Request("/v1/templates", "clusterId=a%3Bb", contentType));

        Assert.Equal("clusterId=a%3Bb", await BodySeenByTheEndpointAsync(
            Request("/v1/x", "clusterId=a%3Bb", contentType, new GatesItsOwnForm())));
    }

    [Fact]
    public async Task AFreeTextFieldOfTheEndpoint_Passes()
    {
        const string body = """{"userData":"a;b"}""";

        Assert.Equal(body, await BodySeenByTheEndpointAsync(
            Request("/v1/tenant/vms", body, metadata: new FreeText("userData", "why"))));
    }

    [Fact]
    public async Task QueryAndRouteValues_AreChecked()
    {
        DefaultHttpContext query = Request("/v1/templates");
        query.Request.QueryString = new QueryString("?clusterId=ok&clusterId=a%3Bb");
        await AssertRefusedAsync(query);

        DefaultHttpContext route = Request("/v1/tenant/function-secrets/x");
        route.Request.RouteValues["name"] = "a\0b";
        await AssertRefusedAsync(route);

        DefaultHttpContext ticket = Request("/v1/tenant/vms/x/console", metadata: new FreeText("ticket", "why"));
        ticket.Request.QueryString = new QueryString("?ticket=a--b");
        Assert.Equal("", await BodySeenByTheEndpointAsync(ticket));
    }

    [Fact]
    public async Task AnIdempotencyKey_IsChecked_AndHoldsAtMost255Characters()
    {
        DefaultHttpContext longest = Request("/v1/tenant/vms", "{}");
        longest.Request.Headers["Idempotency-Key"] = new string('k', 255);
        Assert.Equal("{}", await BodySeenByTheEndpointAsync(longest));

        DefaultHttpContext tooLong = Request("/v1/tenant/vms", "{}");
        tooLong.Request.Headers["Idempotency-Key"] = new string('k', 256);
        await AssertRefusedAsync(tooLong);

        DefaultHttpContext dangerous = Request("/v1/tenant/vms", "{}");
        dangerous.Request.Headers["Idempotency-Key"] = "a' OR 1";
        await AssertRefusedAsync(dangerous);
    }

    // The payment webhook is under /internal: a transfer's text refused is a payment lost.
    [Fact]
    public async Task ARouteOutsideV1_IsNotRead()
    {
        const string body = """{"content":"TT; hoa don = 5 & 6"}""";

        Assert.Equal(body, await BodySeenByTheEndpointAsync(Request("/internal/payments/sepay/webhook", body)));
    }
}
