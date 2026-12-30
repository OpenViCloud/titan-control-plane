using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Http;
using Moq;
using Titan.Application.Services.Platform;
using Titan.Domain.Exceptions;
using Titan.Infrastructure.Auth;
using Titan.Application.Exceptions;

namespace Titan.Tests.Auth;

public class IdempotencyMiddlewareTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private const string Key = "k1";

    private readonly Mock<IIdempotencyService> _idem = new();

    private const string HashKey = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    private IdempotencyMiddleware CreateMiddleware() =>
        new(_idem.Object, Options.Create(new IdempotencyHashOptions { HashKey = HashKey }));

    // The stored hash is an HMAC under a server key, not a plain SHA-256: a body may carry a console password, and a
    // plain hash of a short body is guessed offline (titan-ops architecture/http-contract.md#idempotency-key).
    [Fact]
    public async Task TheRequestHash_IsAnHmacOfTheBody_UnderTheServerKey()
    {
        var ctx = BuildContext(method: "POST", key: Key, tenant: Tenant);
        string? seen = null;
        _idem.Setup(s => s.BeginAsync(Tenant, Key, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, string, CancellationToken>((_, _, hash, _) => seen = hash)
            .ReturnsAsync(new IdempotencyDecision.Proceed());

        await CreateMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        byte[] body = Encoding.UTF8.GetBytes("{\"name\":\"vm1\"}");
        Assert.Equal(Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(HashKey), body)), seen);
        Assert.NotEqual(Convert.ToHexString(SHA256.HashData(body)), seen);
    }

    // Hashed as it streams, the value is the HMAC of the whole body copied into memory, as before: keys stored before the
    // change still match their retries. Bodies around and over the read chunk, and over the 30 KB the buffering keeps in memory.
    [Theory]
    [InlineData(0)]
    [InlineData(81_920)]
    [InlineData(81_921)]
    [InlineData(300_000)]
    public async Task TheStreamedHash_EqualsTheHmacOfTheWholeBody_AndTheBodyIsReadableAfter(int size)
    {
        byte[] body = RandomNumberGenerator.GetBytes(size);
        byte[] key = Encoding.UTF8.GetBytes(HashKey);
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(body);

        string hash = await IdempotencyMiddleware.ComputeRequestHashAsync(ctx.Request, key);

        Assert.Equal(Convert.ToHexString(HMACSHA256.HashData(key, body)), hash);
        using var again = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(again);
        Assert.Equal(body, again.ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123456789abcdef0123456789abcde")]
    public void AMissingOrShortKey_StopsStartup(string key)
    {
        Assert.NotNull(IdempotencyHashOptions.ProblemWith(new IdempotencyHashOptions { HashKey = key }));
    }

    // Dev generates 64 hex characters, prd's Terraform 48 letters and digits: any 32 characters or more start.
    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef")]
    [InlineData("Zq8vT3kLmN0pR5sWAb7cD9eF1gH2iJ4kLm6nO8pQ0rS2tU4v")]
    public void AKeyOf32CharactersOrMore_Starts(string key)
    {
        Assert.Null(IdempotencyHashOptions.ProblemWith(new IdempotencyHashOptions { HashKey = key }));
    }

    [Fact]
    public async Task NoHeader_CallsNext_DoesNotTouchService()
    {
        var ctx = BuildContext(method: "POST", key: null, tenant: Tenant);
        var next = new Mock<RequestDelegate>();
        next.Setup(n => n(ctx)).Returns(Task.CompletedTask);

        await CreateMiddleware().InvokeAsync(ctx, next.Object);

        next.Verify(n => n(ctx), Times.Once);
        _idem.Verify(s => s.BeginAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetWithHeader_CallsNext_DoesNotTouchService()
    {
        var ctx = BuildContext(method: "GET", key: Key, tenant: Tenant);
        var next = new Mock<RequestDelegate>();
        next.Setup(n => n(ctx)).Returns(Task.CompletedTask);

        await CreateMiddleware().InvokeAsync(ctx, next.Object);

        next.Verify(n => n(ctx), Times.Once);
        _idem.Verify(s => s.BeginAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task NoTenantContext_CallsNext_DoesNotTouchService()
    {
        var ctx = BuildContext(method: "POST", key: Key, tenant: null);
        var next = new Mock<RequestDelegate>();
        next.Setup(n => n(ctx)).Returns(Task.CompletedTask);

        await CreateMiddleware().InvokeAsync(ctx, next.Object);

        next.Verify(n => n(ctx), Times.Once);
        _idem.Verify(s => s.BeginAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Proceed_RunsNext_CapturesResponse_CallsComplete()
    {
        _idem.Setup(s => s.BeginAsync(Tenant, Key, It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new IdempotencyDecision.Proceed());
        var ctx = BuildContext(method: "POST", key: Key, tenant: Tenant);
        RequestDelegate next = async c =>
        {
            c.Response.StatusCode = 202;
            await c.Response.WriteAsync("{\"vmId\":\"x\"}");
        };

        await CreateMiddleware().InvokeAsync(ctx, next);

        _idem.Verify(s => s.CompleteAsync(Tenant, Key, 202, "{\"vmId\":\"x\"}", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(202, ctx.Response.StatusCode);
        Assert.Equal("{\"vmId\":\"x\"}", ReadBody(ctx));
    }

    [Fact]
    public async Task Replay_DoesNotRunNext_ReturnsStoredResponse()
    {
        _idem.Setup(s => s.BeginAsync(Tenant, Key, It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new IdempotencyDecision.Replay(202, "{\"vmId\":\"original\"}"));
        var ctx = BuildContext(method: "POST", key: Key, tenant: Tenant);
        var nextCalled = false;
        RequestDelegate next = _ => { nextCalled = true; return Task.CompletedTask; };

        await CreateMiddleware().InvokeAsync(ctx, next);

        Assert.False(nextCalled);
        Assert.Equal(202, ctx.Response.StatusCode);
        Assert.Equal("{\"vmId\":\"original\"}", ReadBody(ctx));
    }

    [Fact]
    public async Task KeyReused_ThrowsBusinessException()
    {
        _idem.Setup(s => s.BeginAsync(Tenant, Key, It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new IdempotencyDecision.KeyReused());
        var ctx = BuildContext(method: "POST", key: Key, tenant: Tenant);

        var ex = await Assert.ThrowsAsync<BusinessException>(
            () => CreateMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask));
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", ex.Code);
    }

    [Fact]
    public async Task InProgress_ThrowsConflictException()
    {
        _idem.Setup(s => s.BeginAsync(Tenant, Key, It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new IdempotencyDecision.InProgress());
        var ctx = BuildContext(method: "POST", key: Key, tenant: Tenant);

        var ex = await Assert.ThrowsAsync<ConflictException>(
            () => CreateMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask));
        Assert.Equal("IDEMPOTENCY_IN_PROGRESS", ex.Code);
    }

    [Fact]
    public async Task ProceedThenNextThrows_AbandonsAndRethrows()
    {
        _idem.Setup(s => s.BeginAsync(Tenant, Key, It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new IdempotencyDecision.Proceed());
        var ctx = BuildContext(method: "POST", key: Key, tenant: Tenant);
        RequestDelegate next = _ => throw new InvalidOperationException("boom");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateMiddleware().InvokeAsync(ctx, next));

        _idem.Verify(s => s.AbandonAsync(Tenant, Key, It.IsAny<CancellationToken>()), Times.Once);
        _idem.Verify(s => s.CompleteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // A 5xx abandons the key so the client may retry.
    [Fact]
    public async Task ProceedThen500_Abandons_DoesNotComplete()
    {
        _idem.Setup(s => s.BeginAsync(Tenant, Key, It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new IdempotencyDecision.Proceed());
        var ctx = BuildContext(method: "POST", key: Key, tenant: Tenant);
        RequestDelegate next = async c =>
        {
            c.Response.StatusCode = 500;
            await c.Response.WriteAsync("oops");
        };

        await CreateMiddleware().InvokeAsync(ctx, next);

        _idem.Verify(s => s.AbandonAsync(Tenant, Key, It.IsAny<CancellationToken>()), Times.Once);
        _idem.Verify(s => s.CompleteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // A client that disconnects cancels the request's token; a store call made with it would leave the key InProgress, and
    // the client's retry would get IDEMPOTENCY_IN_PROGRESS until the record expires.
    [Theory]
    [InlineData(202)]
    [InlineData(500)]
    public async Task TheClientLeavesDuringTheRequest_TheKeyIsStillCompletedOrFreed(int statusCode)
    {
        _idem.Setup(s => s.BeginAsync(Tenant, Key, It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new IdempotencyDecision.Proceed());
        using var request = new CancellationTokenSource();
        var ctx = BuildContext(method: "POST", key: Key, tenant: Tenant);
        ctx.RequestAborted = request.Token;
        RequestDelegate next = async c =>
        {
            c.Response.StatusCode = statusCode;
            await c.Response.WriteAsync("{}");
            request.Cancel();
        };

        await Record.ExceptionAsync(() => CreateMiddleware().InvokeAsync(ctx, next));

        int completed = statusCode < 500 ? 1 : 0;
        _idem.Verify(s => s.CompleteAsync(Tenant, Key, statusCode, "{}", CancellationToken.None), Times.Exactly(completed));
        _idem.Verify(s => s.AbandonAsync(Tenant, Key, CancellationToken.None), Times.Exactly(1 - completed));
    }

    // An endpoint cancelled between its commit and its answer would throw, the key would be freed, and the client's retry
    // would do the work a second time.
    [Fact]
    public async Task TheClientLeavesAfterTheEndpointHasSaved_TheEndpointStillAnswers_AndTheKeyIsCompleted()
    {
        _idem.Setup(s => s.BeginAsync(Tenant, Key, It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new IdempotencyDecision.Proceed());
        using var request = new CancellationTokenSource();
        var ctx = BuildContext(method: "POST", key: Key, tenant: Tenant);
        ctx.RequestAborted = request.Token;

        await Record.ExceptionAsync(() => CreateMiddleware().InvokeAsync(ctx, async c =>
        {
            request.Cancel();
            c.Response.StatusCode = 201;
            await c.Response.WriteAsync("{}", c.RequestAborted);
            c.RequestAborted.ThrowIfCancellationRequested();
        }));

        _idem.Verify(s => s.CompleteAsync(Tenant, Key, 201, "{}", CancellationToken.None), Times.Once);
        _idem.Verify(s => s.AbandonAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(request.Token, ctx.RequestAborted);
    }

    // The insert of the key may commit although its call was cancelled: the key would then wait for nobody.
    [Fact]
    public async Task TheKeyIsTaken_WithoutTheRequestsToken()
    {
        _idem.Setup(s => s.BeginAsync(Tenant, Key, It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new IdempotencyDecision.Proceed());
        using var request = new CancellationTokenSource();
        var ctx = BuildContext(method: "POST", key: Key, tenant: Tenant);
        ctx.RequestAborted = request.Token;

        await CreateMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        _idem.Verify(s => s.BeginAsync(Tenant, Key, It.IsAny<string>(), CancellationToken.None), Times.Once);
    }

    // titan-ops architecture/http-contract.md#idempotency-key: a create must carry a key. The middleware reads the
    // marker from the routed endpoint's FastEndpoints definition; ApiIdempotencyKeyTests pins that the real
    // routing table carries it for exactly the creates it lists.

    [Fact]
    public async Task CreateEndpoint_WithoutAKey_Is400_AndNeverRuns()
    {
        var ctx = BuildContext("POST", key: null, tenant: Tenant);
        RouteTo<Titan.Infrastructure.Endpoints.Vm.CreateVmEndpoint>(ctx);
        var ran = false;

        var ex = await Assert.ThrowsAsync<BadRequestException>(
            () => CreateMiddleware().InvokeAsync(ctx, _ => { ran = true; return Task.CompletedTask; }));

        Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", ex.Code);
        Assert.False(ran);
        _idem.VerifyNoOtherCalls();
    }

    [Fact] // an action that creates nothing: the key stays optional
    public async Task NonCreateEndpoint_WithoutAKey_StillPassesThrough()
    {
        var ctx = BuildContext("POST", key: null, tenant: Tenant);
        RouteTo<Titan.Infrastructure.Endpoints.Vm.StopVmEndpoint>(ctx);
        var ran = false;

        await CreateMiddleware().InvokeAsync(ctx, _ => { ran = true; return Task.CompletedTask; });

        Assert.True(ran);
    }

    private static void RouteTo<TEndpoint>(HttpContext ctx) =>
        ctx.SetEndpoint(new Endpoint(_ => Task.CompletedTask,
            new EndpointMetadataCollection(new FastEndpoints.EndpointDefinition(typeof(TEndpoint), typeof(object), typeof(object))),
            typeof(TEndpoint).Name));

    // ── Helpers ───────────────────────────────────────────────────────────
    private static DefaultHttpContext BuildContext(string method, string? key, Guid? tenant)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"name\":\"vm1\"}"));
        ctx.Request.ContentLength = ctx.Request.Body.Length;
        ctx.Response.Body = new MemoryStream();

        if (key is not null)
            ctx.Request.Headers["Idempotency-Key"] = key;
        if (tenant is Guid t)
            ctx.Items["TenantId"] = t;

        return ctx;
    }

    private static string ReadBody(HttpContext ctx)
    {
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        return new StreamReader(ctx.Response.Body).ReadToEnd();
    }
}
