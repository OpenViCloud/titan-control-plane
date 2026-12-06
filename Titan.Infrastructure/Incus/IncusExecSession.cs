using System.Net.WebSockets;
using Titan.Domain.Exceptions;
using Titan.Application.Options;
using Titan.Application.Exceptions;

namespace Titan.Infrastructure.Incus;

// The Incus half of an SSH or console session, both an exec run inside the guest by its agent. SSH
// (titan-ops features/vm/design.md#ssh-session): `nc -N 127.0.0.1 22` and the operation's four websockets; -N passes the
// customer's end of the stream on to sshd, a plain nc keeps running after a failed login until sshd's login grace time
// runs out. Console (titan-ops features/vm/design.md#vm-console): a login shell on a pty, and its two websockets.
public sealed class IncusShellConnector(ClusterOptions clusters, IncusClientFactory factory)
{
    public static readonly IReadOnlyList<string> SshCommand = ["nc", "-N", "127.0.0.1", "22"];

    // The user cloud-init makes in the template's guest (titan-ops features/vm/design.md#ssh-key).
    public const string ShellUser = "ubuntu";
    public static readonly IReadOnlyList<string> ShellUserCheck = ["id", ShellUser];
    public static readonly IReadOnlyList<string> ShellCommand = ["su", "-l", ShellUser];

    // The window the shell starts with, until the browser sends its own.
    private const int ShellColumns = 80;
    private const int ShellRows = 24;
    private const string ShellTerminal = "xterm-256color";

    // How long the check for the shell's user may take; a guest too busy to answer by then is still starting.
    public static readonly int ShellUserWaitSeconds = 10;

    // Opening is a request, its upgrades (four for SSH, two for a console) and, for a console, the check for its user
    // before; a cluster that stalls one of them must not hold the customer, nor a session place, for as long as the
    // connection stays up.
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public async Task<IncusExecSession> OpenSshAsync(string clusterId, string project, string instance, CancellationToken ct)
    {
        var cluster = clusters.ClusterOf(clusterId);
        IncusClient client = await factory.CreateAsync(cluster.Endpoint, cluster.ServerFingerprint, ct);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(ct);
        opening.CancelAfter(ConnectTimeout);
        try
        {
            return await OpenAsync(client, project, instance, opening.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new ServiceUnavailableException("CLUSTER_UNREACHABLE",
                $"Cluster '{clusterId}' did not open the session within {ConnectTimeout.TotalSeconds} s.");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// A VM's console (titan-ops features/vm/design.md#vm-console): a check that the guest runs its agent and has the
    /// shell's user, then that user's login shell on a pty, and the exec's "control" and "0" websockets.
    public async Task<IncusConsoleSession> OpenConsoleAsync(string clusterId, string project, string instance, CancellationToken ct)
    {
        var cluster = clusters.ClusterOf(clusterId);
        IncusClient client = await factory.CreateAsync(cluster.Endpoint, cluster.ServerFingerprint, ct);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(ct);
        opening.CancelAfter(ConnectTimeout);
        try
        {
            return await OpenConsoleAsync(client, project, instance, opening.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new ServiceUnavailableException("CLUSTER_UNREACHABLE",
                $"Cluster '{clusterId}' did not open the console within {ConnectTimeout.TotalSeconds} s.");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<IncusConsoleSession> OpenConsoleAsync(IncusClient client, string project, string instance, CancellationToken ct)
    {
        await EnsureShellUserAsync(client, project, instance, ct);
        IncusExecOperation operation = await client.StartTerminalExecAsync(
            project, instance, ShellCommand, ShellColumns, ShellRows, ShellTerminal, ct);
        var sockets = new Dictionary<string, WebSocket>();
        try
        {
            // control first: closing it is what ends the shell, so it is held before the shell can start.
            foreach (string fd in new[] { "control", "0" })
            {
                sockets[fd] = await ConnectAsync(client, operation, fd, ct);
            }
        }
        catch
        {
            foreach (WebSocket socket in sockets.Values)
            {
                socket.Dispose();
            }
            throw;
        }
        return new IncusConsoleSession(client, operation.Id, sockets["0"], sockets["control"]);
    }

    // su on a pty with no such user only prints so, and Incus reports nothing wrong, so the guest is asked first. Measured
    // on Incus 7.0.2: with no agent the operation fails with an error naming it, a user not made yet is exit 1, a busy
    // guest has not answered when the wait ends.
    private static async Task EnsureShellUserAsync(IncusClient client, string project, string instance, CancellationToken ct)
    {
        string operationId = await client.StartExecForExitCodeAsync(project, instance, ShellUserCheck, ct);
        IncusOperationState check = await client.GetOperationStateAsync(operationId, ShellUserWaitSeconds, ct);
        bool found = check.Status == "Success" && check.ExitCode == 0;
        if (found)
        {
            return;
        }
        bool agentDown = check.Error.Contains("agent", StringComparison.OrdinalIgnoreCase);
        bool unanswered = check.Status == "Running";
        bool noUserYet = check.Status == "Success" && check.ExitCode != null;
        if (agentDown || unanswered || noUserYet)
        {
            throw new BusinessException("VM_AGENT_NOT_READY", "The VM is still starting; try again in a minute.");
        }
        // The error is Incus's own words for the operator's log; the customer gets the code only.
        throw new ServiceUnavailableException("CLUSTER_ERROR",
            $"Incus could not check the shell user of {instance} (operation {operationId}, {check.Status}): {check.Error}");
    }

    private static async Task<IncusExecSession> OpenAsync(IncusClient client, string project, string instance, CancellationToken ct)
    {
        IncusExecOperation operation = await client.StartExecAsync(project, instance, SshCommand, ct);
        var sockets = new Dictionary<string, WebSocket>();
        try
        {
            // A non-interactive exec starts its command once 0, 1 and 2 are connected, without waiting for control: control
            // first, or a command that ends at once (nc with nothing on port 22) ends the operation before control is
            // connected, and Incus refuses it with a 500 ("Only running operations can be connected") while the operation carries
            // no error.
            foreach (string fd in new[] { "control", "0", "1", "2" })
            {
                sockets[fd] = await ConnectAsync(client, operation, fd, ct);
            }
        }
        catch
        {
            foreach (WebSocket socket in sockets.Values)
            {
                socket.Dispose();
            }
            throw;
        }
        return new IncusExecSession(client, operation.Id, sockets["0"], sockets["1"], sockets["2"], sockets["control"]);
    }

    // A VM whose agent has not started yet takes the exec, then refuses the websocket with a 500; the reason is only on
    // the operation.
    private static async Task<WebSocket> ConnectAsync(IncusClient client, IncusExecOperation operation, string fd, CancellationToken ct)
    {
        bool hasSecret = operation.Secrets.TryGetValue(fd, out string? secret);
        if (!hasSecret)
        {
            throw new ServiceUnavailableException("CLUSTER_ERROR", $"Incus exec {operation.Id} has no websocket '{fd}'.");
        }
        try
        {
            return await client.ConnectOperationAsync(operation.Id, secret!, ct);
        }
        catch (WebSocketException e)
        {
            string reason = await client.GetOperationErrorAsync(operation.Id, ct);
            bool agentDown = reason.Contains("agent", StringComparison.OrdinalIgnoreCase);
            if (agentDown)
            {
                throw new BusinessException("VM_AGENT_NOT_READY", "The VM is still starting; try again in a minute.");
            }
            throw new ServiceUnavailableException("CLUSTER_ERROR", $"Incus refused websocket '{fd}' of exec {operation.Id}: {e.Message} {reason}");
        }
    }
}

public sealed class IncusExecSession(
    IncusClient client, string operationId, WebSocket stdin, WebSocket stdout, WebSocket stderr, WebSocket control)
    : IAsyncDisposable
{
    public string OperationId { get; } = operationId;
    public WebSocket Stdin { get; } = stdin;
    public WebSocket Stdout { get; } = stdout;
    public WebSocket Stderr { get; } = stderr;
    public WebSocket Control { get; } = control;

    // How long the read of the exit code waits for Incus to finish the operation; after a signal or an idle ending the
    // command may still be running, and the code is then null.
    public static readonly int ExitCodeWaitSeconds = 2;

    // The command's exit code for the session's log line; null while it runs or when the cluster does not answer: a
    // session never fails for the sake of its log.
    public async Task<int?> ReadExitCodeAsync(CancellationToken ct)
    {
        try
        {
            return await client.GetExecExitCodeAsync(OperationId, ExitCodeWaitSeconds, ct);
        }
        catch (ServiceUnavailableException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        Stdin.Dispose();
        Stdout.Dispose();
        Stderr.Dispose();
        Control.Dispose();
        client.Dispose();
        return ValueTask.CompletedTask;
    }
}
