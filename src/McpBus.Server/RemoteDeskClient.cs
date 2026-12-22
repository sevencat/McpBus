using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using McpBus.Issues;
using McpBus.Shared;

namespace McpBus.Server;

/// <summary>
/// Desktop <c>--attach &lt;url&gt;</c> 的远程 Server 客户端（设计 §4.2 / §8.6 / §10.1）：
/// 用 token 认证访问远程 McpBus.Server 的 /api/*，不启动本地内置宿主。
/// </summary>
public sealed class RemoteDeskClient : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly string? _token;
    private readonly bool _ownsHttp;

    /// <summary>连接目标地址，如 https://10.0.0.5:5188。</summary>
    public string Url { get; }

    public bool Attached { get; private set; }

    public RemoteDeskClient(string url, string? token = null, HttpClient? http = null, bool? ownsHttp = null)
    {
        if (!Uri.TryCreate(url.TrimEnd('/'), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"无效的 --attach 地址: {url}（需要 http:// 或 https://）", nameof(url));

        Url = uri.ToString().TrimEnd('/');
        _token = token;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _ownsHttp = ownsHttp ?? http is null;
    }

    /// <summary>连接校验：GET /api/status，失败直接给出可读原因（含 401 token 提示）。</summary>
    public async Task VerifyAsync(CancellationToken ct = default)
    {
        using var doc = await GetAsync("/api/status", ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            throw new InvalidOperationException($"远程 Server {Url} 未返回有效状态");
        Attached = true;
    }

    public Task<JsonDocument> GetAsync(string path, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, path, null, ct);

    public Task<JsonDocument> PostAsync(string path, object? body = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, path, body, ct);

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, Url + path);
        if (!string.IsNullOrWhiteSpace(_token))
        {
            request.Headers.TryAddWithoutValidation(ServerToken.HeaderName, _token);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            throw new InvalidOperationException($"[McpBus连接失败] 无法连接远程 Server {Url}，请确认服务已启动且 --token 正确。错误: {ex.Message}", ex);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                throw new InvalidOperationException($"远程 Server {Url} 拒绝访问（401）：请通过 --token 或 MCPBUS_TOKEN 提供正确 token");
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"远程 Server {Url} 返回 HTTP {(int)response.StatusCode}: {text}");
            try
            {
                return JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                throw new InvalidOperationException($"远程 Server {Url} 返回了非 JSON 响应: {text}");
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        Attached = false;
        if (_ownsHttp) _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
