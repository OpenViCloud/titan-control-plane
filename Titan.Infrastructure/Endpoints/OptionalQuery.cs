using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Titan.Application.Exceptions;

namespace Titan.Infrastructure.Endpoints;

/// A query parameter the caller may leave out. One it sends and that is not of its type is refused: FastEndpoints'
/// Query(isRequired: false) reads it as absent, which turns a filter into no filter
/// (titan-ops architecture/http-contract.md#error-envelope).
public static class OptionalQuery
{
    public static T? Of<T>(HttpRequest request, string name) where T : struct, IParsable<T>
    {
        if (!request.Query.TryGetValue(name, out StringValues values))
        {
            return null;
        }
        if (!T.TryParse(values.ToString(), System.Globalization.CultureInfo.InvariantCulture, out T value))
        {
            throw new BadRequestException("VALIDATION_ERROR", WrongType.OfParameter(name));
        }
        return value;
    }
}
