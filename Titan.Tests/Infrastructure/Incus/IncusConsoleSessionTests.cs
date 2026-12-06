using System.Net.WebSockets;
using System.Text;
using Titan.Application.Exceptions;
using Titan.Application.Options;
using Titan.Domain.Exceptions;
using Titan.Infrastructure.Incus;

namespace Titan.Tests.Infrastructure.Incus;

// Opening a VM's console, a shell through the guest's agent (titan-ops features/vm/design.md#vm-console): the same client
// certificate and pinned server as every call, first a check that the shell's user is in the guest, then the interactive
// exec and its two websockets.
public class IncusConsoleSessionTests
{
    private static async Task<(IncusShellConnector Connector, ClusterOptions Configured, string TitanFingerprint)> Connector()
    {
        var store = IncusTestKit.IdentityStore();
        var titan = await store.GetCertificateAsync(CancellationToken.None);
        var configured = new ClusterOptions();
        return (new IncusShellConnector(configured, new IncusClientFactory(store)), configured, titan.Fingerprint);
    }

    private static async Task<string> ReadTextAsync(WebSocket socket, int length)
    {
        var buffer = new byte[length];
        int read = 0;
        while (read < length)
        {
            WebSocketReceiveResult received = await socket.ReceiveAsync(
                new ArraySegment<byte>(buffer, read, length - read), CancellationToken.None);
            read += received.Count;
        }
        return Encoding.ASCII.GetString(buffer);
    }

    private static async Task<FakeIncusConsoleServer> ServerAsync(ClusterOptions configured, string titan,
        FakeIncusConsoleServer.Mode mode)
    {
        FakeIncusConsoleServer server = await FakeIncusConsoleServer.StartAsync(titan);
        server.Behaviour = mode;
        configured.Clusters.Add(IncusTestKit.Cluster("local-mac", server.Endpoint, server.Fingerprint));
        return server;
    }

    [Fact]
    public async Task OpenConsole_ChecksForTheUser_ThenStartsItsLoginShell_AndConnectsItsTwoChannels()
    {
        var (connector, configured, titan) = await Connector();
        await using var server = await ServerAsync(configured, titan, FakeIncusConsoleServer.Mode.Echo);

        await using IncusConsoleSession session = await connector.OpenConsoleAsync("local-mac", "t-abc", "vmxyz", CancellationToken.None);

        string[] requests = server.ExecRequests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.StartsWith("/1.0/instances/vmxyz/exec?project=t-abc ", requests[0]);
        Assert.Contains("\"command\":[\"id\",\"ubuntu\"]", requests[0]);
        Assert.Contains("\"interactive\":false", requests[0]);
        Assert.Contains("\"wait-for-websocket\":false", requests[0]);
        Assert.StartsWith("/1.0/instances/vmxyz/exec?project=t-abc ", requests[1]);
        Assert.Contains("\"command\":[\"su\",\"-l\",\"ubuntu\"]", requests[1]);
        Assert.Contains("\"interactive\":true", requests[1]);
        Assert.Contains("\"wait-for-websocket\":true", requests[1]);
        Assert.Contains("\"width\":80", requests[1]);
        Assert.Contains("\"height\":24", requests[1]);
        Assert.Contains("\"TERM\":\"xterm-256color\"", requests[1]);
        Assert.Equal(FakeIncusConsoleServer.Prompt, await ReadTextAsync(session.Data, FakeIncusConsoleServer.Prompt.Length));
        Assert.Equal(WebSocketState.Open, session.Control.State);
    }

    // A guest that is still booting: no agent yet, an agent before cloud-init has made the user, or one too busy to
    // answer. None of them starts a shell.
    [Theory]
    [InlineData(nameof(FakeIncusConsoleServer.Mode.AgentDown))]
    [InlineData(nameof(FakeIncusConsoleServer.Mode.NoShellUser))]
    [InlineData(nameof(FakeIncusConsoleServer.Mode.CheckUnanswered))]
    public async Task AGuestNotReadyForAShell_IsVmAgentNotReady_AndStartsNone(string mode)
    {
        var (connector, configured, titan) = await Connector();
        await using var server = await ServerAsync(configured, titan, Enum.Parse<FakeIncusConsoleServer.Mode>(mode));

        var refused = await Assert.ThrowsAsync<BusinessException>(() =>
            connector.OpenConsoleAsync("local-mac", "t-abc", "vmxyz", CancellationToken.None));

        Assert.Equal("VM_AGENT_NOT_READY", refused.Code);
        Assert.Single(server.ExecRequests);
    }

    [Fact]
    public async Task ACheckThatFailsForAnotherReason_IsAClusterError()
    {
        var (connector, configured, titan) = await Connector();
        await using var server = await ServerAsync(configured, titan, FakeIncusConsoleServer.Mode.CheckFails);

        var refused = await Assert.ThrowsAsync<ServiceUnavailableException>(() =>
            connector.OpenConsoleAsync("local-mac", "t-abc", "vmxyz", CancellationToken.None));

        Assert.Equal("CLUSTER_ERROR", refused.Code);
        Assert.Single(server.ExecRequests);
    }

    [Fact]
    public async Task AnInstanceNotRunning_IsVmInvalidStatus()
    {
        var (connector, configured, titan) = await Connector();
        await using var server = await ServerAsync(configured, titan, FakeIncusConsoleServer.Mode.NotRunning);

        var refused = await Assert.ThrowsAsync<BusinessException>(() =>
            connector.OpenConsoleAsync("local-mac", "t-abc", "vmxyz", CancellationToken.None));

        Assert.Equal("VM_INVALID_STATUS", refused.Code);
    }

    // Only the end of control ends the shell in the guest.
    [Fact]
    public async Task DisposingTheSession_KillsTheShellInTheGuest()
    {
        var (connector, configured, titan) = await Connector();
        await using var server = await ServerAsync(configured, titan, FakeIncusConsoleServer.Mode.Echo);
        IncusConsoleSession session = await connector.OpenConsoleAsync("local-mac", "t-abc", "vmxyz", CancellationToken.None);

        await session.DisposeAsync();

        Task ended = await Task.WhenAny(server.ShellKilled.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(server.ShellKilled.Task, ended);
    }
}
