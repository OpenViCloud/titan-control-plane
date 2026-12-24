using Microsoft.AspNetCore.Http;

namespace Titan.Infrastructure.Endpoints;

/// The security headers of every answer (titan-ops architecture/security-headers.md#security-headers). Set as the answer
/// starts, because the exception handler clears the headers it finds.
public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    // The API answers JSON: nothing in an answer may load, run or be framed.
    private const string ApiPolicy = "default-src 'none'; frame-ancestors 'none'";
    // The Swagger page starts from inline scripts.
    private const string SwaggerPolicy = "frame-ancestors 'none'";

    public Task InvokeAsync(HttpContext context)
    {
        string policy = context.Request.Path.StartsWithSegments("/swagger") ? SwaggerPolicy : ApiPolicy;
        context.Response.OnStarting(() =>
        {
            IHeaderDictionary headers = context.Response.Headers;
            headers.ContentSecurityPolicy = policy;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            headers.StrictTransportSecurity = "max-age=31536000";
            return Task.CompletedTask;
        });
        return next(context);
    }
}
