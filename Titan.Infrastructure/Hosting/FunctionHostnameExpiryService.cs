using Titan.Application.Commands.Compute.Function;
using Titan.Application.Commands.Compute.Function.Contracts;

namespace Titan.Infrastructure.Hosting;

/// <summary>
/// ExpireFunctionHostnamesCommandHandler as a job: its CronJob calls it every hour, the schedule being the CronJob's
/// (titan-ops architecture/background-jobs.md#background-jobs).
/// </summary>
public class FunctionHostnameExpiryService(ExpireFunctionHostnamesCommandHandler handler) : IScheduledJob
{
    public string Name => ExpireFunctionHostnamesCommandHandler.Job;

    public Task RunAsync(CancellationToken ct) => handler.HandleAsync(new ExpireFunctionHostnamesCommand(), ct);
}
