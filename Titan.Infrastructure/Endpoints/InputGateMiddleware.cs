using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using Titan.Application.Exceptions;

namespace Titan.Infrastructure.Endpoints;

/// Runs InputGate over the text of a /v1 request: route values, query, Idempotency-Key and JSON body, before the
/// endpoint or IdempotencyMiddleware reads any of it (titan-ops architecture/http-contract.md#input-gate). It reads the raw
/// body, so a field added to a request is checked without anyone naming it; an endpoint names its exceptions with FreeText.
/// /internal is outside: the payment webhook's text comes from a bank, and refusing it loses a payment.
public sealed class InputGateMiddleware(RequestDelegate next)
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";
    private const int MaxIdempotencyKeyLength = 255; // the column of core.idempotency_keys

    public async Task InvokeAsync(HttpContext context)
    {
        Endpoint? endpoint = context.GetEndpoint();
        if (endpoint == null || !context.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        List<string> freeText = endpoint.Metadata.GetOrderedMetadata<FreeText>().Select(f => f.Field).ToList();
        string? refusal = RefusalOfTheAddress(context.Request, freeText)
            ?? RefusalOfTheIdempotencyKey(context.Request)
            ?? (context.Request.HasFormContentType
                ? RefusalOfAForm(endpoint)
                : await RefusalOfTheBodyAsync(context.Request, freeText, context.RequestAborted));
        if (refusal != null)
        {
            throw new BadRequestException("VALIDATION_ERROR", refusal);
        }

        await next(context);
    }

    private static string? RefusalOfTheAddress(HttpRequest request, List<string> freeText)
    {
        foreach (var (name, value) in request.RouteValues)
        {
            // The web server leaves an escaped slash of the path as it was sent.
            string text = (value?.ToString() ?? "").Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);
            string? refusal = InputGate.RefusalOf(name, text);
            if (refusal != null)
            {
                return refusal;
            }
        }

        foreach (var (name, values) in request.Query)
        {
            // The caller chose the name of a query parameter, so a refused one is not repeated.
            if (InputGate.RefusalOf("", name) != null)
            {
                return "A query parameter's name holds characters or words this API refuses.";
            }
            bool isFreeText = freeText.Contains(name, StringComparer.OrdinalIgnoreCase);
            foreach (string? value in values)
            {
                string text = value ?? "";
                string? refusal = isFreeText ? InputGate.RefusalOfFreeText(name, text) : InputGate.RefusalOf(name, text);
                if (refusal != null)
                {
                    return refusal;
                }
            }
        }
        return null;
    }

    private static string? RefusalOfTheIdempotencyKey(HttpRequest request)
    {
        string key = request.Headers[IdempotencyKeyHeader].ToString();
        if (key.Length > MaxIdempotencyKeyLength)
        {
            return $"'{IdempotencyKeyHeader}' must be at most {MaxIdempotencyKeyLength} characters.";
        }
        return InputGate.RefusalOf(IdempotencyKeyHeader, key);
    }

    // The one form of /v1, a function upload, is up to 51 MiB of zip, so its endpoint reads it once and gates its text.
    private static string? RefusalOfAForm(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<GatesItsOwnForm>() == null ? "This route takes no form." : null;

    private static async Task<string?> RefusalOfTheBodyAsync(HttpRequest request, List<string> freeText, CancellationToken ct)
    {
        if (request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false)
        {
            return null;
        }
        // The binder decodes by the declared charset and the gate reads UTF-8, so another one would show them different text.
        if (request.HasJsonContentType() && !IsUtf8(request.ContentType))
        {
            return "The body must be UTF-8.";
        }
        request.EnableBuffering();
        try
        {
            using JsonDocument body = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
            return InputGate.RefusalOf(body.RootElement, freeText);
        }
        catch (JsonException)
        {
            // An empty body is the endpoint's to judge, and so is one of another type: it answers 415.
            bool isEmpty = request.Body.Length == 0;
            return !isEmpty && request.HasJsonContentType() ? "The body is not valid JSON." : null;
        }
        finally
        {
            request.Body.Seek(0, SeekOrigin.Begin);
        }
    }

    private static bool IsUtf8(string? contentType)
    {
        string charset = MediaTypeHeaderValue.Parse(contentType).Charset.ToString().Trim('"');
        return charset.Length == 0 || charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase);
    }
}
