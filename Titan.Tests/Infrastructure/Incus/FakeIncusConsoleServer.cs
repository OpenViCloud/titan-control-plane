using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;

namespace Titan.Tests.Infrastructure.Incus;

// An in-process HTTPS server that answers a console session's two execs as Incus 7.0.2 did on dev, 2026-12-05
// (titan-ops features/vm/design.md#vm-console):
// - POST /1.0/instances/{name}/exec without websockets (the check for the shell user) answers an operation: no agent ⇒
//   Failure "VM agent isn't currently running"; the command ran ⇒ Success with its code as "return"; a busy guest ⇒
//   still Running when the wait ends. A stopped instance ⇒ 400 "Instance is not running".
// - POST exec, interactive and waiting for websockets (the shell), answers fds "0" and "control". The shell writes on
//   "0" once it is connected; bytes go both ways as binary messages.
// - Only a closed or dropped "control" ends the shell: closing "0" alone leaves it running.
// - A shell that exits sends an empty text message on "0".
// Here the shell echoes what it is sent, after a Prompt.
internal sealed class FakeIncusConsoleServer : IAsyncDisposable
{
    public enum Mode
    {
        Echo,            // writes Prompt, then echoes until control ends
        Swallows,        // writes Prompt, then reads without writing back
        ExitsAfterPrompt,// writes Prompt, then the shell exits
        AgentDown,       // the check fails: no agent in the guest
        NoShellUser,     // the check runs and exits 1: no such user yet
        CheckUnanswered, // the check is still running when the wait ends
        CheckFails,      // the check's operation fails for a reason that is not the agent
        NotRunning,      // POST exec answers 400 "Instance is not running"
    }

    public const string Prompt = "ubuntu@vm:~$ ";
    public const string AgentDownError = "VM agent isn't currently running";
    public const string OtherError = "Failed to retrieve PID of executing child process";

    private readonly WebApplication _app;
    public string Endpoint { get; }
    public string Fingerprint { get; }
    public Mode Behaviour { get; set; } = Mode.Echo;
    // The real server waits as long as asked for a check a busy guest does not answer; here only this long.
    public TimeSpan UnansweredWait { get; set; } = TimeSpan.FromMilliseconds(200);
    // Every POST exec, as path, query and body, in the order they arrived.
    public ConcurrentQueue<string> ExecRequests { get; } = new();
    public ConcurrentQueue<string> ControlMessages { get; } = new();
    public HashSet<string> TrustedClientFingerprints { get; }
    // Set when the shell ended because control closed or dropped.
    public TaskCompletionSource ShellKilled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public long BytesIn => Interlocked.Read(ref _bytesIn);
    private long _bytesIn;

    private readonly ConcurrentDictionary<string, Operation> _operations = new();

    private sealed class Operation
    {
        public required string Id { get; init; }
        public required Dictionary<string, string> Secrets { get; init; }
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Status { get; set; } = "Running";
        public string Err { get; set; } = "";
        public int? Return { get; set; }
    }

    private FakeIncusConsoleServer(WebApplication app, string endpoint, string fingerprint, HashSet<string> trusted)
    {
        _app = app;
        Endpoint = endpoint;
        Fingerprint = fingerprint;
        TrustedClientFingerprints = trusted;
    }

    public static async Task<FakeIncusConsoleServer> StartAsync(params string[] trustedClientFingerprints)
    {
        X509Certificate2 serverCert = TestTlsCertificates.Server();
        var trusted = new HashSet<string>(trustedClientFingerprints);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = serverCert,
                ClientCertificateMode = ClientCertificateMode.AllowCertificate,
                ClientCertificateValidation = (_, _, _) => true,
            })));
        WebApplication app = builder.Build();
        app.UseWebSockets();
        FakeIncusConsoleServer? server = null;
        app.Run(async context => await server!.AnswerAsync(context));
        await app.StartAsync();
        string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server = new FakeIncusConsoleServer(app, address, TestTlsCertificates.Fingerprint(serverCert), trusted);
        return server;
    }

    private async Task AnswerAsync(HttpContext context)
    {
        X509Certificate2? client = context.Connection.ClientCertificate;
        bool isTrusted = client != null && TrustedClientFingerprints.Contains(Convert.ToHexStringLower(SHA256.HashData(client.RawData)));
        if (!isTrusted)
        {
            await WriteAsync(context, 403, """{"type":"error","error_code":403,"error":"not authorized"}""");
            return;
        }
        string path = context.Request.Path.Value ?? "";
        bool isExec = HttpMethods.IsPost(context.Request.Method) && path.EndsWith("/exec");
        if (isExec)
        {
            await StartExecAsync(context);
            return;
        }
        bool isWebSocket = path.StartsWith("/1.0/operations/") && path.EndsWith("/websocket");
        if (isWebSocket)
        {
            await ConnectAsync(context, path["/1.0/operations/".Length..^"/websocket".Length]);
            return;
        }
        bool isWait = HttpMethods.IsGet(context.Request.Method) && path.StartsWith("/1.0/operations/") && path.EndsWith("/wait");
        if (isWait)
        {
            await WaitAsync(context, path["/1.0/operations/".Length..^"/wait".Length]);
            return;
        }
        await WriteAsync(context, 404, """{"type":"error","error_code":404,"error":"not found"}""");
    }

    private async Task WaitAsync(HttpContext context, string operationId)
    {
        bool known = _operations.TryGetValue(operationId, out Operation? operation);
        if (!known)
        {
            await WriteAsync(context, 404, """{"type":"error","error_code":404,"error":"Operation not found"}""");
            return;
        }
        TimeSpan wait = TimeSpan.FromSeconds(int.Parse(context.Request.Query["timeout"].ToString()));
        bool unanswered = Behaviour == Mode.CheckUnanswered;
        if (unanswered)
        {
            wait = UnansweredWait;
        }
        await Task.WhenAny(operation!.Done.Task, Task.Delay(wait, context.RequestAborted));
        var inner = new Dictionary<string, object>();
        if (operation.Return != null)
        {
            inner["return"] = operation.Return.Value;
        }
        string body = JsonSerializer.Serialize(new
        {
            type = "sync",
            status = "Success",
            status_code = 200,
            metadata = new { id = operationId, status = operation.Status, err = operation.Err, metadata = inner },
        });
        await WriteAsync(context, 200, body);
    }

    private async Task StartExecAsync(HttpContext context)
    {
        string body = await new StreamReader(context.Request.Body).ReadToEndAsync();
        ExecRequests.Enqueue(context.Request.Path + context.Request.QueryString + " " + body);
        if (Behaviour == Mode.NotRunning)
        {
            await WriteAsync(context, 400, """{"type":"error","status":"","status_code":0,"operation":"","error_code":400,"error":"Instance is not running","metadata":null}""");
            return;
        }
        bool wantsWebSockets = JsonDocument.Parse(body).RootElement.GetProperty("wait-for-websocket").GetBoolean();
        var secrets = new Dictionary<string, string>();
        if (wantsWebSockets)
        {
            secrets = new[] { "0", "control" }.ToDictionary(fd => fd, _ => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        }
        var operation = new Operation { Id = Guid.NewGuid().ToString(), Secrets = secrets };
        _operations[operation.Id] = operation;
        if (!wantsWebSockets)
        {
            RunCheck(operation);
        }
        object inner = new { };
        if (wantsWebSockets)
        {
            inner = new { fds = secrets };
        }
        string answer = JsonSerializer.Serialize(new
        {
            type = "async",
            status = "Operation created",
            status_code = 100,
            operation = "/1.0/operations/" + operation.Id,
            metadata = new { id = operation.Id, status = "Running", metadata = inner },
        });
        await WriteAsync(context, 202, answer);
    }

    private void RunCheck(Operation operation)
    {
        if (Behaviour == Mode.CheckUnanswered)
        {
            return;
        }
        if (Behaviour == Mode.AgentDown || Behaviour == Mode.CheckFails)
        {
            operation.Status = "Failure";
            operation.Err = Behaviour == Mode.AgentDown ? AgentDownError : OtherError;
        }
        else
        {
            operation.Status = "Success";
            operation.Return = Behaviour == Mode.NoShellUser ? 1 : 0;
        }
        operation.Done.TrySetResult();
    }

    private async Task ConnectAsync(HttpContext context, string operationId)
    {
        bool known = _operations.TryGetValue(operationId, out Operation? operation);
        string secret = context.Request.Query["secret"].ToString();
        string? fd = known ? operation!.Secrets.FirstOrDefault(pair => pair.Value == secret).Key : null;
        if (fd == null || !context.WebSockets.IsWebSocketRequest)
        {
            await WriteAsync(context, 403, """{"type":"error","error_code":403,"error":"bad secret"}""");
            return;
        }
        WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        if (fd == "control")
        {
            _ = Task.Run(() => ReadControlAsync(operation!, socket));
        }
        else
        {
            _ = Task.Run(() => RunShellAsync(operation!, socket));
        }
        await operation!.Done.Task;
    }

    private async Task ReadControlAsync(Operation operation, WebSocket control)
    {
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                WebSocketReceiveResult received = await control.ReceiveAsync(buffer, CancellationToken.None);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
                ControlMessages.Enqueue(Encoding.UTF8.GetString(buffer, 0, received.Count));
            }
        }
        catch (WebSocketException)
        {
        }
        ShellKilled.TrySetResult();
        End(operation);
    }

    private async Task RunShellAsync(Operation operation, WebSocket data)
    {
        await data.SendAsync(Encoding.ASCII.GetBytes(Prompt), WebSocketMessageType.Binary, true, CancellationToken.None);
        if (Behaviour == Mode.ExitsAfterPrompt)
        {
            await data.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, true, CancellationToken.None);
            End(operation);
            return;
        }
        var buffer = new byte[64 * 1024];
        try
        {
            while (!operation.Done.Task.IsCompleted)
            {
                WebSocketReceiveResult received = await data.ReceiveAsync(buffer, CancellationToken.None);
                if (received.MessageType != WebSocketMessageType.Binary)
                {
                    // Closing "0" alone ends nothing: the shell runs on until control ends.
                    return;
                }
                Interlocked.Add(ref _bytesIn, received.Count);
                if (Behaviour == Mode.Swallows)
                {
                    continue;
                }
                await data.SendAsync(buffer.AsMemory(0, received.Count), WebSocketMessageType.Binary, received.EndOfMessage, CancellationToken.None);
            }
        }
        catch (WebSocketException)
        {
        }
    }

    // The shell ends: its operation is done.
    private static void End(Operation operation)
    {
        if (operation.Status == "Running")
        {
            operation.Status = "Success";
        }
        operation.Done.TrySetResult();
    }

    private static async Task WriteAsync(HttpContext context, int status, string body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(body);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (Operation operation in _operations.Values)
        {
            operation.Done.TrySetResult();
        }
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
