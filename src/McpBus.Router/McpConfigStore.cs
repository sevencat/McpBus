using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace McpBus.Router;

/// <summary>
/// 启动时加载并校验 <c>&lt;DataDir&gt;/mcp/servers.json</c> 与 <c>rules.json</c>（设计 §9.2 / §9.6）。
/// 解析/校验失败直接抛 <see cref="ConfigValidationException"/> 拒绝启动；保存后不热更新，重启生效。
/// 有效配置是启动时的不可变快照，运行期的 PUT 只更新磁盘与 savedVersion。
/// </summary>
public sealed class McpConfigStore
{
    public static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        TypeInfoResolver = RouterJsonContext.Default
    };

    public static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        TypeInfoResolver = RouterJsonContext.Default
    };

    private readonly object _gate = new();
    private readonly string _serversPath;
    private readonly string _rulesPath;
    private string _savedVersion;

    private McpConfigStore(string dataDir, string serversPath, string rulesPath,
        ServersConfig servers, RulesConfig rules, string effectiveVersion, string effectiveAt)
    {
        DataDir = dataDir;
        _serversPath = serversPath;
        _rulesPath = rulesPath;
        Servers = servers;
        Rules = rules;
        EffectiveVersion = effectiveVersion;
        EffectiveAt = effectiveAt;
        _savedVersion = effectiveVersion;
    }

    public string DataDir { get; }
    public string ServersPath => _serversPath;
    public string RulesPath => _rulesPath;
    /// <summary>启动时生效的 servers.json 快照。</summary>
    public ServersConfig Servers { get; }
    /// <summary>启动时生效的 rules.json 快照。</summary>
    public RulesConfig Rules { get; }
    public string EffectiveVersion { get; }
    public string EffectiveAt { get; }

    public static McpConfigStore Load(string dataDir)
    {
        var root = Path.GetFullPath(dataDir);
        var mcpDir = Path.Combine(root, "mcp");
        var serversPath = Path.Combine(mcpDir, "servers.json");
        var rulesPath = Path.Combine(mcpDir, "rules.json");

        var serversRaw = ReadFile(serversPath, "servers.json");
        var rulesRaw = ReadFile(rulesPath, "rules.json");

        ServersConfig servers;
        RulesConfig rules;
        try
        {
            servers = string.IsNullOrWhiteSpace(serversRaw)
                ? new ServersConfig()
                : JsonSerializer.Deserialize<ServersConfig>(serversRaw, ReadOptions) ?? new ServersConfig();
        }
        catch (JsonException ex)
        {
            throw new ConfigValidationException($"servers.json 解析失败: {ex.Message}", [ex.Message]);
        }
        try
        {
            rules = string.IsNullOrWhiteSpace(rulesRaw)
                ? new RulesConfig()
                : JsonSerializer.Deserialize<RulesConfig>(rulesRaw, ReadOptions) ?? new RulesConfig();
        }
        catch (JsonException ex)
        {
            throw new ConfigValidationException($"rules.json 解析失败: {ex.Message}", [ex.Message]);
        }

        ConfigValidator.Validate(servers);
        ConfigValidator.Validate(rules, servers);
        var version = VersionOf(serversRaw, rulesRaw);
        return new McpConfigStore(root, serversPath, rulesPath, servers, rules, version,
            DateTimeOffset.UtcNow.ToString("O"));
    }

    /// <summary><c>GET /api/rules</c>：返回当前生效版本、生效时间与规则内容（不含上游密钥）。</summary>
    public RulesViewData View()
    {
        string saved;
        lock (_gate) saved = _savedVersion;
        return new RulesViewData
        {
            EffectiveVersion = EffectiveVersion,
            EffectiveAt = EffectiveAt,
            SavedVersion = saved,
            RestartRequired = !string.Equals(saved, EffectiveVersion, StringComparison.Ordinal),
            RuleSets = Rules.RuleSets,
            WorkspaceOverrides = Rules.WorkspaceOverrides,
            Default = Rules.Default,
            Fallback = Rules.Fallback
        };
    }

    /// <summary>解析并校验某个上游的占位符，供客户端池 / qa-mcp.json 生成复用。</summary>
    public ServerConfigDto ResolveServer(string name, PlaceholderContext ctx)
    {
        if (!Servers.AllServers().TryGetValue(name, out var source) || source is null)
            throw new ConfigValidationException($"上游不存在: {name}");
        var resolved = PlaceholderResolver.ResolveServer(source, ctx);
        ConfigValidator.ValidateResolved(resolved, name);
        return resolved;
    }

    /// <summary>保存指定 ruleSet 到 rules.json；校验失败抛异常且不写盘。</summary>
    public ConfigSaveResult SaveRuleSet(string name, RuleSetDto set)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ConfigValidationException("ruleSet 名称不能为空");
        lock (_gate)
        {
            var candidate = Clone(Rules);
            candidate.RuleSets[name] = set;
            ConfigValidator.Validate(candidate, Servers);
            var json = JsonSerializer.Serialize(candidate, WriteOptions);
            WriteAtomic(_rulesPath, json);
            _savedVersion = VersionOf(ReadFile(_serversPath, "servers.json"), json);
            return new ConfigSaveResult { Name = name, SavedVersion = _savedVersion };
        }
    }

    /// <summary>保存完整的 rules.json（PUT /api/rules/rules）。</summary>
    public ConfigSaveResult SaveRules(RulesConfig candidate)
    {
        lock (_gate)
        {
            ConfigValidator.Validate(candidate, Servers);
            var json = JsonSerializer.Serialize(candidate, WriteOptions);
            WriteAtomic(_rulesPath, json);
            _savedVersion = VersionOf(ReadFile(_serversPath, "servers.json"), json);
            return new ConfigSaveResult { Name = "rules", SavedVersion = _savedVersion };
        }
    }

    /// <summary>保存完整的 servers.json（PUT /api/rules/servers）。</summary>
    public ConfigSaveResult SaveServers(ServersConfig candidate)
    {
        lock (_gate)
        {
            ConfigValidator.Validate(candidate);
            ConfigValidator.Validate(Rules, candidate); // 规则引用的上游必须仍存在
            var json = JsonSerializer.Serialize(candidate, WriteOptions);
            WriteAtomic(_serversPath, json);
            _savedVersion = VersionOf(json, ReadFile(_rulesPath, "rules.json"));
            return new ConfigSaveResult { Name = "servers", SavedVersion = _savedVersion };
        }
    }

    private static RulesConfig Clone(RulesConfig source)
    {
        var json = JsonSerializer.Serialize(source, WriteOptions);
        return JsonSerializer.Deserialize<RulesConfig>(json, ReadOptions) ?? new RulesConfig();
    }

    private static string ReadFile(string path, string label)
    {
        if (!File.Exists(path)) return "";
        try { return File.ReadAllText(path, Encoding.UTF8); }
        catch (IOException ex) { throw new ConfigValidationException($"{label} 读取失败: {ex.Message}", [ex.Message]); }
    }

    private static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static string VersionOf(string serversRaw, string rulesRaw)
    {
        var bytes = Encoding.UTF8.GetBytes(serversRaw + "\n---\n" + rulesRaw);
        return Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant();
    }
}
