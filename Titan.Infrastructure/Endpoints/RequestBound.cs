using System.Text.Json;
using FastEndpoints;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;

namespace Titan.Infrastructure.Endpoints;

/// Tells a JsonException of the caller's body from one the handler threw over text of our own. FastEndpoints catches
/// both around the endpoint and answers 400 without a log line; the second is a 500 that is logged
/// (titan-ops architecture/http-contract.md#error-envelope).
public sealed class RequestBound : IGlobalPreProcessor
{
    private static readonly object Key = new();

    /// Runs before the handler, and also when the body could not be read: that failure is then in the context.
    public Task PreProcessAsync(IPreProcessorContext context, CancellationToken ct)
    {
        if (!context.ValidationFailures.Any(f => f.CustomState is JsonException))
        {
            context.HttpContext.Items[Key] = true;
        }
        return Task.CompletedTask;
    }

    /// The failure FastEndpoints reports for a JsonException, which it carries along for ThrowIfOurs.
    public static ValidationFailure FailureOf(JsonException exception) =>
        new(exception.Path, WrongType.OfJson(exception.Path)) { CustomState = exception };

    /// Throws when one of the failures is a JsonException from after the binding.
    public static void ThrowIfOurs(HttpContext context, IEnumerable<ValidationFailure> failures)
    {
        if (!context.Items.ContainsKey(Key))
        {
            return;
        }
        var ours = failures.Select(f => f.CustomState).OfType<JsonException>().FirstOrDefault();
        if (ours != null)
        {
            throw new InvalidOperationException("The handler could not read JSON of our own.", ours);
        }
    }
}
