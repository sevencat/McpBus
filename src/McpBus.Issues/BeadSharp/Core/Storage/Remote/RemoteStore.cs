using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BeadSharp.Core.Json;
using BeadSharp.Core.Model;
using BeadSharp.Core.Support;

namespace BeadSharp.Core.Storage.Remote;

/// <summary>
/// HTTP-backed store. Speaks the single RPC endpoint exposed by <c>bds-server</c>;
/// every method maps to one request so a dropped connection can never half-apply a call.
/// </summary>
public sealed class RemoteStore : IStore
{
    private readonly HttpClient _client;
    private readonly string _server;
    private readonly string _project;

    /// <param name="serverUrl">
    /// Base URL of the server. Credentials may be embedded the way Dolt remotes accept them
    /// (<c>https://user:password@host:8787</c>); explicit arguments win over the URL.
    /// </param>
    public RemoteStore(string serverUrl, string project, string? apiKey, string? userName = null, string? password = null)
    {
        var (baseUrl, urlUser, urlPassword) = SplitCredentials(serverUrl);
        _server = baseUrl;
        _project = string.IsNullOrWhiteSpace(project) ? "default" : project;

        var user = string.IsNullOrWhiteSpace(userName) ? urlUser : userName;
        var secret = string.IsNullOrWhiteSpace(password) ? urlPassword : password;

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) };
        if (!string.IsNullOrWhiteSpace(user))
        {
            var credential = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{secret}"));
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credential);
            UserName = user;
        }
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _client.DefaultRequestHeaders.Add("X-Api-Key", apiKey!.Trim());
        }
    }

    public string Backend => "server";

    public string Location => $"{_server}#{_project}";

    /// <summary>Account used for HTTP Basic auth, when one was supplied.</summary>
    public string? UserName { get; }

    /// <summary>Strips <c>user:password@</c> out of a server URL and decodes it.</summary>
    public static (string Url, string? User, string? Password) SplitCredentials(string serverUrl)
    {
        var raw = (serverUrl ?? "").Trim();
        if (raw.Length == 0) return (raw, null, null);

        var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return (raw.TrimEnd('/'), null, null);

        var authorityStart = schemeEnd + 3;
        var slash = raw.IndexOf('/', authorityStart);
        var authorityEnd = slash < 0 ? raw.Length : slash;
        var authority = raw[authorityStart..authorityEnd];
        var at = authority.LastIndexOf('@');
        if (at <= 0) return (raw.TrimEnd('/'), null, null);

        var userInfo = authority[..at];
        var host = authority[(at + 1)..];
        var colon = userInfo.IndexOf(':');
        var user = colon < 0 ? userInfo : userInfo[..colon];
        var password = colon < 0 ? null : userInfo[(colon + 1)..];

        var restored = raw[..authorityStart] + host + raw[authorityEnd..];
        return (restored.TrimEnd('/'), Unescape(user), password is null ? null : Unescape(password));
    }

    private static string? Unescape(string? value) =>
        value is null ? null : Uri.UnescapeDataString(value);

    private static JsonElement Args<T>(T value) => BeadJson.ToElement(value);

    private T? Call<T>(string operation, JsonElement args)
    {
        var request = new RpcRequest { Op = operation, Project = _project, Args = args };
        var body = BeadJson.Serialize(request);

        using var message = new HttpRequestMessage(HttpMethod.Post, _server + "/v1/rpc");
        message.Headers.Add("X-BeadSharp-Project", _project);
        message.Content = new StringContent(body, Encoding.UTF8, "application/json");

        string payload;
        try
        {
            using var response = _client.Send(message);
            using var reader = new StreamReader(response.Content.ReadAsStream(), Encoding.UTF8);
            payload = reader.ReadToEnd();
            if (!response.IsSuccessStatusCode && string.IsNullOrWhiteSpace(payload))
            {
                throw new BeadException($"server error {(int)response.StatusCode} for {operation}");
            }
        }
        catch (HttpRequestException ex)
        {
            throw new BeadException($"cannot reach BeadSharp server at {_server}: {ex.Message}");
        }
        catch (TaskCanceledException)
        {
            throw new BeadException($"request to {_server} timed out");
        }

        RpcResponse? rpc;
        try
        {
            rpc = BeadJson.Deserialize<RpcResponse>(payload);
        }
        catch (JsonException)
        {
            throw new BeadException($"unexpected response from {_server}: {Truncate(payload)}");
        }

        if (rpc is null) throw new BeadException($"empty response from {_server}");
        if (!rpc.Ok) throw new BeadException(rpc.Error ?? "server error", 1, rpc.Code ?? "server");
        if (rpc.Result is null) return default;
        return BeadJson.FromElement<T>(rpc.Result.Value);
    }

    private void CallNoResult(string operation, JsonElement args) => Call<bool?>(operation, args);

    private static string Truncate(string text) => text.Length <= 200 ? text : text[..200] + "...";

    public void EnsureSchema() => CallNoResult("store.ensure", Args(new EmptyArg()));

    public string? GetMeta(string key) => Call<string>("meta.get", Args(new IdArg { Id = key }));

    public void SetMeta(string key, string value) =>
        CallNoResult("meta.set", Args(new KeyValueArg { Key = key, Value = value }));

    public string? GetConfig(string key) => Call<string>("config.get", Args(new IdArg { Id = key }));

    public void SetConfig(string key, string value) =>
        CallNoResult("config.set", Args(new KeyValueArg { Key = key, Value = value }));

    public void RemoveConfig(string key) => CallNoResult("config.remove", Args(new IdArg { Id = key }));

    public Dictionary<string, string> AllConfig() =>
        Call<Dictionary<string, string>>("config.all", Args(new EmptyArg())) ?? new Dictionary<string, string>();

    public Issue? GetIssue(string id) => Call<Issue>("issue.get", Args(new IdArg { Id = id }));

    public List<Issue> QueryIssues(IssueQuery query) =>
        Call<List<Issue>>("issue.query", Args(query)) ?? new List<Issue>();

    public int CountIssues(IssueQuery query) => Call<int?>("issue.count", Args(query)) ?? 0;

    public void InsertIssue(Issue issue) => CallNoResult("issue.insert", Args(issue));

    public void UpdateIssue(Issue issue) => CallNoResult("issue.update", Args(issue));

    public void DeleteIssue(string id) => CallNoResult("issue.delete", Args(new IdArg { Id = id }));

    public bool IssueExists(string id) => Call<bool?>("issue.exists", Args(new IdArg { Id = id })) ?? false;

    public List<string> AllIssueIds() => Call<List<string>>("issue.ids", Args(new EmptyArg())) ?? new List<string>();

    public List<Dependency> QueryDependencies(string? issueId = null, string? dependsOnId = null, string? type = null) =>
        Call<List<Dependency>>("dep.query", Args(new DependencyQueryArg
        {
            IssueId = issueId,
            DependsOnId = dependsOnId,
            Type = type
        })) ?? new List<Dependency>();

    public void InsertDependency(Dependency dependency) => CallNoResult("dep.insert", Args(dependency));

    public int RemoveDependency(string issueId, string dependsOnId, string? type) =>
        Call<int?>("dep.remove", Args(new DependencyRemoveArg { IssueId = issueId, DependsOnId = dependsOnId, Type = type })) ?? 0;

    public List<string> GetLabels(string issueId) =>
        Call<List<string>>("label.get", Args(new IdArg { Id = issueId })) ?? new List<string>();

    public void AddLabel(string issueId, string label) =>
        CallNoResult("label.add", Args(new LabelArg { IssueId = issueId, Label = label }));

    public int RemoveLabel(string issueId, string label) =>
        Call<int?>("label.remove", Args(new LabelArg { IssueId = issueId, Label = label })) ?? 0;

    public void SetLabels(string issueId, List<string> labels) =>
        CallNoResult("label.set", Args(new LabelListArg { IssueId = issueId, Labels = labels }));

    public List<string> AllLabels() => Call<List<string>>("label.all", Args(new EmptyArg())) ?? new List<string>();

    public List<Comment> GetComments(string? issueId) =>
        Call<List<Comment>>("comment.get", Args(new IssueIdArg { IssueId = issueId })) ?? new List<Comment>();

    public void InsertComment(Comment comment) => CallNoResult("comment.add", Args(comment));

    public long AppendEvent(BeadEvent evt) => Call<long?>("event.append", Args(evt)) ?? 0;

    public List<BeadEvent> QueryEvents(long sinceSeq, int limit) =>
        Call<List<BeadEvent>>("event.query", Args(new EventsQueryArg { Since = sinceSeq, Limit = limit })) ?? new List<BeadEvent>();

    public long EventHead() => Call<long?>("event.head", Args(new EmptyArg())) ?? 1;

    public void AppendRevision(string issueId, string actor, string snapshotJson, string createdAt) =>
        CallNoResult("history.append", Args(new RevisionAppendArg
        {
            IssueId = issueId,
            Actor = actor,
            Snapshot = snapshotJson,
            CreatedAt = createdAt
        }));

    public List<IssueRevision> QueryRevisions(string issueId, int limit) =>
        Call<List<IssueRevision>>("history.query", Args(new RevisionQueryArg { IssueId = issueId, Limit = limit })) ?? new List<IssueRevision>();

    public void BeginTransaction()
    {
    }

    public void CommitTransaction()
    {
    }

    public void RollbackTransaction()
    {
    }

    public void Dispose() => _client.Dispose();
}
