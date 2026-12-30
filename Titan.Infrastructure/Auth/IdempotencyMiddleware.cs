using System.Buffers;
using FastEndpoints;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Titan.Application.Services.Platform;
using Titan.Domain.Exceptions;
using Titan.Application.Exceptions;

namespace Titan.Infrastructure.Auth;

/// <summary>
/// A POST carrying an <c>Idempotency-Key</c> is deduplicated per (TenantId, Key): identical retries replay the
/// stored response. Must run after TenantResolutionMiddleware, which sets TenantId.
/// </summary>
public class IdempotencyMiddleware(IIdempotencyService idempotency, IOptions<IdempotencyHashOptions> hashOptions) : IMiddleware
{
    private const string HeaderName = "Idempotency-Key";

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        // A create without a key is refused before the endpoint runs (titan-ops architecture/http-contract.md#idempotency-key);
        // for every other request the key is optional.
        bool endpointRequiresKey = RequiresKey(context);
        bool keyIsMissing = string.IsNullOrWhiteSpace(context.Request.Headers[HeaderName]);
        if (endpointRequiresKey && keyIsMissing)
        {
            throw new BadRequestException("IDEMPOTENCY_KEY_REQUIRED",
                $"This request creates a resource and must carry an {HeaderName} header.");
        }

        if (!HttpMethods.IsPost(context.Request.Method)
            || !context.Request.Headers.TryGetValue(HeaderName, out var headerValues)
            || string.IsNullOrWhiteSpace(headerValues))
        {
            await next(context);
            return;
        }

        // Idempotency is scoped per tenant; requests without a tenant context are not supported.
        if (context.Items["TenantId"] is not Guid tenantId)
        {
            await next(context);
            return;
        }

        var key = headerValues.ToString();
        var requestHash = await ComputeRequestHashAsync(context.Request, hashOptions.Value.KeyBytes());

        // No store call takes the request's token: it is cancelled when the client leaves, and a key left InProgress then
        // refuses the client's own retry until the record expires (titan-ops architecture/http-contract.md#idempotency-key).
        var decision = await idempotency.BeginAsync(tenantId, key, requestHash, CancellationToken.None);

        switch (decision)
        {
            case IdempotencyDecision.KeyReused:
                throw new BusinessException("IDEMPOTENCY_KEY_REUSED",
                    "Idempotency-Key already used with a different request body.");

            case IdempotencyDecision.InProgress:
                throw new ConflictException("IDEMPOTENCY_IN_PROGRESS",
                    "A request with this Idempotency-Key is still being processed.");

            case IdempotencyDecision.Replay replay:
                context.Response.StatusCode = replay.StatusCode;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(replay.Body, context.RequestAborted);
                return;

            case IdempotencyDecision.Proceed:
                await CaptureAndStoreAsync(context, next, tenantId, key);
                return;

            default:
                throw new InvalidOperationException($"Unhandled idempotency decision: {decision.GetType().Name}");
        }
    }

    /// True when the matched endpoint class implements IRequiresIdempotencyKey (titan-ops architecture/http-contract.md#idempotency-key).
    private static bool RequiresKey(HttpContext context)
    {
        Endpoint? endpoint = context.GetEndpoint();
        if (endpoint == null)
        {
            return false; // no route matched — the request will 404 on its own
        }

        EndpointDefinition? definition = endpoint.Metadata.GetMetadata<EndpointDefinition>();
        if (definition == null)
        {
            return false; // not a FastEndpoints endpoint (health checks, OpenAPI document, ...)
        }

        return typeof(IRequiresIdempotencyKey).IsAssignableFrom(definition.EndpointType);
    }

    private async Task CaptureAndStoreAsync(HttpContext context, RequestDelegate next, Guid tenantId, string key)
    {
        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        // With a key held the endpoint runs to its end even when the client leaves: cancelled between its commit and its
        // answer it would throw, the key would be freed, and the client's retry would do the work a second time.
        CancellationToken clientLeft = context.RequestAborted;
        context.RequestAborted = CancellationToken.None;

        try
        {
            await next(context);
        }
        catch
        {
            // Endpoint threw (e.g. a domain exception). Restore the real stream so the
            // exception handler can write the error, and free the key for retry.
            context.Response.Body = originalBody;
            await idempotency.AbandonAsync(tenantId, key, CancellationToken.None);
            throw;
        }
        finally
        {
            context.RequestAborted = clientLeft;
        }

        context.Response.Body = originalBody;

        var statusCode = context.Response.StatusCode;
        buffer.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(buffer).ReadToEndAsync(CancellationToken.None);

        // 5xx is transient — free the key so the client can re-attempt. Deterministic
        // outcomes (2xx/4xx) are stored and replayed on retry.
        if (statusCode >= 500)
            await idempotency.AbandonAsync(tenantId, key, CancellationToken.None);
        else
            await idempotency.CompleteAsync(tenantId, key, statusCode, body, CancellationToken.None);

        buffer.Seek(0, SeekOrigin.Begin);
        await buffer.CopyToAsync(originalBody, context.RequestAborted);
    }

    // An HMAC under the server key, not a plain SHA-256 (IdempotencyHashOptions). Hashed as it streams: a function upload's
    // body is up to 51 MiB, and the buffered body spills to a temp file rather than to memory.
    internal static async Task<string> ComputeRequestHashAsync(HttpRequest request, byte[] key)
    {
        request.EnableBuffering();
        request.Body.Seek(0, SeekOrigin.Begin);

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int read;
            while ((read = await request.Body.ReadAsync(chunk.AsMemory(), request.HttpContext.RequestAborted)) > 0)
            {
                hmac.AppendData(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
        request.Body.Seek(0, SeekOrigin.Begin); // rewind so the endpoint can read the body

        return Convert.ToHexString(hmac.GetHashAndReset());
    }
}
