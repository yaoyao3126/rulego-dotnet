using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
namespace RuleGo.Server;

[AttributeUsage(AttributeTargets.Property)]
public sealed class IniAttribute(string key, string env = "") : Attribute { public string Key { get; } = key; public string Env { get; } = env; }

public sealed class McpConfig
{
    [Ini("enable", "RULEGO_MCP_ENABLE")] public bool Enable { get; set; } = true;
    [Ini("load_components_as_tool", "RULEGO_MCP_LOAD_COMPONENTS_AS_TOOL")] public bool LoadComponentsAsTool { get; set; } = true;
    [Ini("load_chains_as_tool", "RULEGO_MCP_LOAD_CHAINS_AS_TOOL")] public bool LoadChainsAsTool { get; set; } = true;
    [Ini("load_apis_as_tool", "RULEGO_MCP_LOAD_APIS_AS_TOOL")] public bool LoadApisAsTool { get; set; } = true;
    [Ini("exclude_chains", "RULEGO_MCP_EXCLUDE_CHAINS")] public string ExcludeChains { get; set; } = "";
    [Ini("exclude_components", "RULEGO_MCP_EXCLUDE_COMPONENTS")] public string ExcludeComponents { get; set; } = "comment,iterator,delay,groupAction,ref,fork,join,for,*Filter";
}

/// <summary>Server settings: INI file, then RULEGO_* environment variables. File format is compatible with rulego-server.</summary>
public sealed class ServerConfig
{
    // Secrets shipped in public sample configurations; anyone can forge tokens with them.
    private static readonly HashSet<string> PublicSecrets = ["r6G7qZ8xk9P0y1Q2w3E4r5T6y7U8i9O0pL7z8x9CvBnM3k2l1", "2af255ea5618467d914c67a8beeca31d", "2af255ea5618467d914c67a8beeca51c", "2af255ea-5618-467d-914c-67a8beeca31d"];

    [Ini("data_dir", "RULEGO_DATA_DIR")] public string DataDir { get; set; } = "./data";
    [Ini("log_file", "RULEGO_LOG_FILE")] public string LogFile { get; set; } = "";
    [Ini("cmd_white_list", "RULEGO_CMD_WHITE_LIST")] public string CmdWhiteList { get; set; } = "cp,scp,mvn,npm,yarn,git,make,cmake,docker,kubectl,helm,ansible,puppet,pytest,python,python3,pip,go,java,dotnet,gcc,g++,ctest";
    [Ini("load_lua_libs", "RULEGO_LOAD_LUA_LIBS")] public string LoadLuaLibs { get; set; } = "true";
    [Ini("server", "RULEGO_SERVER")] public string Server { get; set; } = ":9090";
    [Ini("default_username", "RULEGO_DEFAULT_USERNAME")] public string DefaultUsername { get; set; } = "admin";
    [Ini("debug", "RULEGO_DEBUG")] public bool Debug { get; set; }
    [Ini("max_node_log_size", "RULEGO_MAX_NODE_LOG_SIZE")] public int MaxNodeLogSize { get; set; } = 40;
    [Ini("resource_mapping", "RULEGO_RESOURCE_MAPPING")] public string ResourceMapping { get; set; } = "/editor/*filepath=./editor,/ui/*filepath=./ui";
    [Ini("node_pool_file", "RULEGO_NODE_POOL_FILE")] public string NodePoolFile { get; set; } = "";
    [Ini("save_run_log", "RULEGO_SAVE_RUN_LOG")] public bool SaveRunLog { get; set; }
    [Ini("script_max_execution_time", "RULEGO_SCRIPT_MAX_EXECUTION_TIME")] public int ScriptMaxExecutionTime { get; set; }
    [Ini("endpoint_enabled", "RULEGO_ENDPOINT_ENABLED")] public bool EndpointEnabled { get; set; } = true;
    [Ini("secret_key", "RULEGO_SECRET_KEY")] public string SecretKey { get; set; } = "";
    [Ini("require_auth", "RULEGO_REQUIRE_AUTH")] public bool RequireAuth { get; set; }
    [Ini("cors_allow_origins", "RULEGO_CORS_ALLOW_ORIGINS")] public string CorsAllowOrigins { get; set; } = "";
    [Ini("jwt_secret_key", "RULEGO_JWT_SECRET_KEY")] public string JwtSecretKey { get; set; } = "";
    [Ini("jwt_expire_time", "RULEGO_JWT_EXPIRE_TIME")] public long JwtExpireTime { get; set; } = 43_200_000;
    [Ini("jwt_issuer", "RULEGO_JWT_ISSUER")] public string JwtIssuer { get; set; } = "rulego.cc";
    [Ini("marketplace_base_url", "RULEGO_MARKETPLACE_BASE_URL")] public string MarketplaceBaseUrl { get; set; } = "";
    [Ini("share_http_server", "RULEGO_SHARE_HTTP_SERVER")] public bool ShareHttpServer { get; set; } = true;
    public McpConfig Mcp { get; } = new();
    public Dictionary<string, string> Global { get; set; } = [];
    public Dictionary<string, (string Password, string ApiKey)> Users { get; } = [];

    public static ServerConfig Load(string? file, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var ini = string.IsNullOrEmpty(file) ? new IniFile() : IniFile.Load(file);
        var c = new ServerConfig();
        Bind(c, ini.Section(""), env);
        Bind(c.Mcp, ini.Section("mcp"), env);
        c.Global = new(ini.Section("global"));
        foreach (var (user, v) in ini.Section("users"))
            if (v.Split(',', 2, StringSplitOptions.TrimEntries) is [var pwd, .. var rest] && Names.IsValid(user)) c.Users[user] = (pwd, rest.FirstOrDefault() ?? "");
        return c;
    }

    private static void Bind(object target, IReadOnlyDictionary<string, string> section, Func<string, string?> env)
    {
        foreach (var p in target.GetType().GetProperties())
            if (p.GetCustomAttribute<IniAttribute>() is { } a && Raw(a, section, env) is { } raw) Set(target, p, raw);
    }

    /// <summary>A non-empty environment variable overrides the ini key.</summary>
    private static string? Raw(IniAttribute a, IReadOnlyDictionary<string, string> section, Func<string, string?> env) =>
        a.Env.Length > 0 && env(a.Env) is { Length: > 0 } e ? e : section.GetValueOrDefault(a.Key);

    /// <summary>Text into a bool, string or integer property; text that does not parse leaves the default.</summary>
    private static void Set(object target, PropertyInfo p, string raw)
    {
        if (p.PropertyType == typeof(bool)) { if (Cast.TryParseBool(raw, out var b)) p.SetValue(target, b); }
        else if (p.PropertyType == typeof(string)) p.SetValue(target, raw);
        else if (long.TryParse(raw, CultureInfo.InvariantCulture, out var n)) p.SetValue(target, Convert.ChangeType(n, p.PropertyType, CultureInfo.InvariantCulture));
    }

    private sealed class Secrets { public string JwtSecretKey { get; set; } = ""; public string AdminPassword { get; set; } = ""; public string AdminApiKey { get; set; } = ""; }

    /// <summary>Fills in missing or publicly known secrets with random ones that persist across restarts.</summary>
    public void EnsureSecrets(ILogger logger)
    {
        var path = Path.Combine(DataDir, "secrets.json");
        var s = ReadSecrets(path);
        var before = GoJson.Serialize(s);
        if (JwtSecretKey.Length < 32 || PublicSecrets.Contains(JwtSecretKey))
        {
            if (JwtSecretKey.Length > 0) logger.Warn("jwt_secret_key is too short or publicly known; using a generated key instead");
            JwtSecretKey = s.JwtSecretKey = Generated(s.JwtSecretKey);
        }
        if (Users.Count == 0)
        {
            Users[DefaultUsername] = (s.AdminPassword = Generated(s.AdminPassword), s.AdminApiKey = Generated(s.AdminApiKey));
            logger.Info($"no users configured; credentials for '{DefaultUsername}' are in {path}");
        }
        WarnAboutWeakUsers(logger);
        if (GoJson.Serialize(s) != before) WriteSecrets(path, s);
    }

    private static Secrets ReadSecrets(string path)
    {
        try { return GoJson.Deserialize<Secrets>(File.ReadAllBytes(path)); }
        catch (Exception e) when (e is IOException or RuleGoException) { return new(); }
    }

    /// <summary>The stored secret, or a new random one when none is stored yet.</summary>
    private static string Generated(string stored) => stored.Length > 0 ? stored : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    /// <summary>Publicly known API keys are disabled; a password equal to its username is only warned about.</summary>
    private void WarnAboutWeakUsers(ILogger logger)
    {
        foreach (var (u, (p, key)) in Users.ToArray())
        {
            if (PublicSecrets.Contains(key))
            {
                logger.Warn($"API key of '{u}' is publicly known and has been disabled");
                Users[u] = (p, "");
            }
            if (p == u) logger.Warn($"password of '{u}' equals the username; change it before exposing this server");
        }
    }

    /// <summary>Readable by the owner only.</summary>
    private void WriteSecrets(string path, Secrets s)
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(path, GoJson.Serialize(s, indent: true));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static bool FixedEquals(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    public bool CheckPassword(string username, string password) =>
        password.Length > 0 && Users.TryGetValue(username, out var u) && FixedEquals(u.Password, password);

    public string? GetUsernameByApiKey(string apiKey) =>
        apiKey.Length == 0 ? null : Users.Where(u => u.Value.ApiKey.Length > 0 && FixedEquals(u.Value.ApiKey, apiKey)).Select(u => u.Key).FirstOrDefault();
}

/// <summary>Identifiers become file names, so they must not be able to leave their directory.</summary>
public static class Names
{
    private static readonly System.Buffers.SearchValues<char> Reserved = System.Buffers.SearchValues.Create("/\\%:*?\"<>|");

    public static bool IsValid(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 200 && name is not ("." or "..") && name.AsSpan().IndexOfAny(Reserved) < 0 && !name.Any(char.IsControl);

    public static string Require(string? name, string what = "id") => IsValid(name) ? name! : throw new RuleGoException($"invalid {what}: '{name}'");
}

public sealed class IniFile
{
    private readonly Dictionary<string, Dictionary<string, string>> _sections = [];

    public static IniFile Load(string path) => Parse(File.ReadAllLines(path));

    public static IniFile Parse(IEnumerable<string> lines)
    {
        var ini = new IniFile();
        var current = ini.Section("");
        foreach (var raw in lines)
        {
            var line = raw.Trim().TrimStart((char)0xFEFF);
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[' && line[^1] == ']') { current = ini.Section(line[1..^1].Trim()); continue; }
            var eq = line.IndexOf('=');
            if (eq > 0) current[line[..eq].Trim()] = line[(eq + 1)..].Trim().Trim('`', '"');
        }
        return ini;
    }

    public Dictionary<string, string> Section(string name) => _sections.TryGetValue(name, out var s) ? s : _sections[name] = [];

    public void Save(string path)
    {
        var sb = new StringBuilder();
        foreach (var (name, values) in _sections)
        {
            if (name.Length > 0) sb.Append('[').Append(name).Append("]\n");
            foreach (var (k, v) in values) sb.Append(k).Append(" = ").Append(v).Append('\n');
        }
        File.WriteAllText(path, sb.ToString());
    }
}
