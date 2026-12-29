using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Titan.Domain.Aggregates.ProviderCommand;
using Titan.Domain.Exceptions;
using Titan.Application.Exceptions;

namespace Titan.Infrastructure.Endpoints;

/// The error body { status, title, code } for an exception that reached the host. Only an exception of Titan's own lends
/// its message to the title; the database's or the framework's stays in the log
/// (titan-ops architecture/http-contract.md#error-envelope).
public record ErrorStatus(int Status, string Code, string Title)
{
    public const string InternalErrorCode = "INTERNAL_ERROR";
    private const string InternalErrorTitle = "Something went wrong on our side.";

    /// The web server stopped reading a body at its own limit. A route with a RequestBodyLimit answers with its own code.
    public const string RequestTooLargeCode = "REQUEST_TOO_LARGE";
    private const string RequestTooLargeTitle = "The request body is too large.";

    /// Two identical requests at the same instant both enqueue the same provider command key; the second commit hits
    /// the unique index (titan-ops architecture/provider-and-worker.md#provider-command-key). The first request did the work.
    public const string RequestInProgressCode = "REQUEST_IN_PROGRESS";
    private const string RequestInProgressTitle = "The same request is already being processed.";
    public const string ProviderCommandKeyIndex = "IX_provider_commands_key";

    /// Two load balancer creates on one network picked the same free VIP at the same instant
    /// (titan-ops features/load-balancer/design.md#vip-in-network-64). Asking again picks another.
    public const string LoadBalancerVipConflictCode = "LOAD_BALANCER_VIP_CONFLICT";
    private const string LoadBalancerVipConflictTitle = "Another load balancer took the same address at the same moment. Try again.";

    /// Two adds of one custom hostname at the same instant, of two tenants, both pass the handler's read (one tenant's take
    /// turns on its lock); the unique index lets one commit (titan-ops features/ovc-function/design.md#function-custom-domain). The loser is answered as the
    /// handler answers a name already held.
    public const string FunctionHostnameTakenCode = "FUNCTION_HOSTNAME_TAKEN";
    private const string FunctionHostnameTakenTitle = "The hostname is already on a function.";

    public static ErrorStatus For(Exception? ex) => ex switch
    {
        NotFoundException e            => new ErrorStatus(404, e.Code, e.Message),
        ConflictException e            => new ErrorStatus(409, e.Code, e.Message),
        ConcurrencyConflictException e => new ErrorStatus(409, e.Code, e.Message),
        BusinessException e            => new ErrorStatus(422, e.Code, e.Message),
        ForbiddenException e           => new ErrorStatus(403, e.Code, e.Message),
        BadRequestException e          => new ErrorStatus(400, e.Code, e.Message),
        PayloadTooLargeException e     => new ErrorStatus(413, e.Code, e.Message),
        BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } => new ErrorStatus(413, RequestTooLargeCode, RequestTooLargeTitle),
        ServiceUnavailableException e  => new ErrorStatus(503, e.Code, e.Message),
        DbUpdateConcurrencyException e when TouchesAProviderCommand(e) => new ErrorStatus(409, RequestInProgressCode, RequestInProgressTitle),
        DbUpdateException e when IsProviderCommandKeyClash(e) => new ErrorStatus(409, RequestInProgressCode, RequestInProgressTitle),
        DbUpdateException e when IsUniqueViolationOf(e, Persistence.LoadBalancerConfiguration.VipIndexName) => new ErrorStatus(409, LoadBalancerVipConflictCode, LoadBalancerVipConflictTitle),
        DbUpdateException e when IsUniqueViolationOf(e, Persistence.FunctionHostnameConfiguration.HostnameIndexName) => new ErrorStatus(409, FunctionHostnameTakenCode, FunctionHostnameTakenTitle),
        _                              => new ErrorStatus(500, InternalErrorCode, InternalErrorTitle)
    };

    // Two identical repeats at once both reopen the same Failed row (a backup of the day): the version token lets one
    // commit.
    private static bool TouchesAProviderCommand(DbUpdateConcurrencyException ex) =>
        ex.Entries.Any(entry => entry.Entity is ProviderCommand);

    private static bool IsProviderCommandKeyClash(DbUpdateException ex) => IsUniqueViolationOf(ex, ProviderCommandKeyIndex);

    private static bool IsUniqueViolationOf(DbUpdateException ex, string indexName)
    {
        PostgresException? postgres = ex.InnerException as PostgresException;
        if (postgres == null)
        {
            return false;
        }
        return postgres.SqlState == PostgresErrorCodes.UniqueViolation && postgres.ConstraintName == indexName;
    }
}
