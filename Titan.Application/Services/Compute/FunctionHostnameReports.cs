using Titan.Application.Exceptions;
using Titan.Domain.Aggregates.Function;

namespace Titan.Application.Services.Compute;

/// The worker's words for a hostname (titan-ops features/ovc-function/design.md#function-custom-domain).
public static class FunctionHostnameReports
{
    /// One of the three states the worker reads, word for word; any other is the worker's bug, 400.
    public static FunctionHostnameStatus ParseState(string? state)
    {
        foreach (FunctionHostnameStatus known in Enum.GetValues<FunctionHostnameStatus>())
        {
            if (FunctionHostname.IsWorkerStatus(known) && known.ToString() == state)
            {
                return known;
            }
        }
        throw new BadRequestException("INVALID_STATUS", $"Unknown hostname state: '{state}'");
    }
}
