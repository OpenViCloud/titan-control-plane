using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Titan.Application.Abstractions;
using Titan.Application.Options;

namespace Titan.Infrastructure.FunctionLogs;

/// Reads the function cluster's VictoriaLogs (titan-ops features/ovc-function/design.md#function-logs). A function's lines
/// are one stream, keyed by its tenant and its id, the fields the cluster's Vector and the function worker write; the
/// query is made of those two ids alone, formatted here, never of text a caller sent.
public class VictoriaLogsFunctionLogStore(IHttpClientFactory clients, IOptions<FunctionLogsOptions> options) : IFunctionLogStore
{
    public const string Client = "function-logs";

    public async Task<IReadOnlyList<FunctionLogLine>> ReadAsync(Guid tenantId, Guid functionId, DateTimeOffset since, int limit,
        CancellationToken ct = default)
    {
        FunctionLogsOptions store = options.Value;
        string query = $"_stream:{{titan_tenant_id=\"{tenantId:D}\",titan_function_id=\"{functionId:D}\"}}";
        string start = since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        string url = store.Url.TrimEnd('/') + "/select/logsql/query?query=" + Uri.EscapeDataString(query)
            + "&start=" + Uri.EscapeDataString(start) + "&limit=" + limit.ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{store.Username}:{store.Password}")));

        string body;
        try
        {
            using HttpResponseMessage response = await clients.CreateClient(Client).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new FunctionLogStoreException($"GET /select/logsql/query: HTTP {(int)response.StatusCode}");
            }
            body = await response.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException e)
        {
            throw new FunctionLogStoreException($"GET /select/logsql/query: {e.HttpRequestError}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new FunctionLogStoreException("GET /select/logsql/query: no answer in time");
        }
        try
        {
            return Parse(body);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or ArgumentNullException)
        {
            throw new FunctionLogStoreException("GET /select/logsql/query: an answer that is no list of log lines");
        }
    }

    // One JSON object a line, in no order: the newest come first here.
    private static List<FunctionLogLine> Parse(string body)
    {
        var lines = new List<FunctionLogLine>();
        foreach (string raw in body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using JsonDocument line = JsonDocument.Parse(raw);
            JsonElement root = line.RootElement;
            Guid? versionId = null;
            if (root.TryGetProperty("titan_version_id", out JsonElement version) && Guid.TryParse(version.GetString(), out Guid parsed))
            {
                versionId = parsed;
            }
            lines.Add(new FunctionLogLine(
                DateTimeOffset.Parse(root.GetProperty("_time").GetString()!, CultureInfo.InvariantCulture),
                versionId,
                TextOf(root, "stream"),
                TextOf(root, "_msg")));
        }
        return lines.OrderByDescending(l => l.Time).ToList();
    }

    private static string TextOf(JsonElement root, string field)
    {
        if (root.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString()!;
        }
        return "";
    }
}
