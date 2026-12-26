using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
namespace RuleGo.Components.External;

public interface ISqlValidator { void Validate(Config config, string opType, string sql); }

public sealed class DbClientNodeConfiguration
{
    [Field("Driver", "Database driver, e.g. mysql, postgres, sqlite3", Required = true, Ref = "shared")] public string DriverName { get; set; } = "";
    [Field("DSN", "Database connection string, e.g. user:password@tcp(host:port)/dbname", Required = true, Ref = "primary")] public string Dsn { get; set; } = "";
    [Field("Pool Size", "Database connection pool size", Ref = "shared")] public int PoolSize { get; set; }
    [Field("Op Type", "Operation type: SELECT, INSERT, UPDATE, DELETE. Empty or AUTO=auto-detect from SQL")] public string OpType { get; set; } = "";
    [Field("SQL", "SQL statement, supports ${metadata.key} and ${msg.key} substitution", Required = true)] public string Sql { get; set; } = "";
    [Field("Params", "SQL parameter list, supports ${metadata.key} substitution")] public List<object?>? Params { get; set; }
    [Field("Get One", "true=return only first record, false=return all records")] public bool GetOne { get; set; }
}

/// <summary>Opens connections for a driver. Accepts Go DSNs as well as native .NET connection strings.</summary>
public sealed partial class Database : IDisposable
{
    private readonly DbDataSource? _source;
    private readonly string _sqlite = "";
    public string Driver { get; }

    [GeneratedRegex(@"^(?:(?<user>[^:@/]*)(?::(?<pwd>.*))?@)?(?:(?<net>\w+)\((?<addr>[^)]*)\))?/(?<db>[^?]*)(?:\?(?<q>.*))?$")]
    private static partial Regex MySqlDsn { get; }

    private static readonly Dictionary<string, Func<string, int, DbDataSource>> Servers = new(StringComparer.Ordinal)
    {
        ["mysql"] = OpenMySql, ["postgres"] = OpenPostgres, ["postgresql"] = OpenPostgres, ["pgx"] = OpenPostgres,
    };

    private static readonly HashSet<string> SqliteDrivers = new(StringComparer.Ordinal) { "sqlite3", "sqlite" };

    public Database(string driver, string dsn, int poolSize)
    {
        Driver = driver;
        if (SqliteDrivers.Contains(driver)) _sqlite = SqliteConnectionString(dsn);
        else if (Servers.TryGetValue(driver, out var open)) _source = open(dsn, poolSize);
        else throw new RuleGoException($"sql: unknown driver \"{driver}\" (forgotten import?)");
    }

    private static MySqlDataSource OpenMySql(string dsn, int poolSize)
    {
        var my = new MySqlConnectionStringBuilder(ParseMySql(dsn));
        if (poolSize > 0) my.MaximumPoolSize = (uint)poolSize;
        return new MySqlDataSource(my.ConnectionString);
    }

    private static NpgsqlDataSource OpenPostgres(string dsn, int poolSize)
    {
        var pg = new NpgsqlConnectionStringBuilder(ParsePostgres(dsn));
        if (poolSize > 0) pg.MaxPoolSize = poolSize;
        return NpgsqlDataSource.Create(pg);
    }

    /// <summary>A native connection string as is; a path or "file:" URI (query dropped) as the data source.</summary>
    private static string SqliteConnectionString(string dsn)
    {
        var file = dsn.StartsWith("file:", StringComparison.Ordinal);
        if (dsn.Contains('=') && !file) return dsn;
        return new SqliteConnectionStringBuilder { DataSource = file ? dsn[5..].Split('?')[0] : dsn }.ConnectionString;
    }

    private static readonly Dictionary<string, MySqlSslMode> MySqlTls = new(StringComparer.Ordinal)
    {
        ["true"] = MySqlSslMode.VerifyFull, ["skip-verify"] = MySqlSslMode.Required, ["false"] = MySqlSslMode.None,
    };

    /// <summary>go-sql-driver's DSN, user:password@net(addr)/db?params, as a connection string; anything else as is.</summary>
    internal static string ParseMySql(string dsn)
    {
        if (MySqlDsn.Match(dsn) is not { Success: true } m) return dsn;
        var b = new MySqlConnectionStringBuilder { UserID = m.Groups["user"].Value, Password = m.Groups["pwd"].Value, Database = m.Groups["db"].Value, AllowUserVariables = true };
        SetMySqlServer(b, m.Groups["net"].Value, m.Groups["addr"].Value is { Length: > 0 } a ? a : "127.0.0.1:3306");
        foreach (var q in m.Groups["q"].Value.Split('&', StringSplitOptions.RemoveEmptyEntries))
            if (q.Split('=', 2) is ["tls", var tls]) b.SslMode = MySqlTls.GetValueOrDefault(tls, MySqlSslMode.Preferred);
        return b.ConnectionString;
    }

    private static void SetMySqlServer(MySqlConnectionStringBuilder b, string net, string addr)
    {
        if (net == "unix")
        {
            (b.Server, b.ConnectionProtocol) = (addr, MySqlConnectionProtocol.UnixSocket);
            return;
        }
        var i = addr.LastIndexOf(':');
        b.Server = i > 0 ? addr[..i] : addr;
        if (i > 0 && uint.TryParse(addr.AsSpan(i + 1), out var port)) b.Port = port;
    }

    private static readonly Dictionary<string, SslMode> PostgresSsl = new(StringComparer.Ordinal)
    {
        ["disable"] = SslMode.Disable, ["require"] = SslMode.Require, ["verify-ca"] = SslMode.VerifyCA, ["verify-full"] = SslMode.VerifyFull,
    };

    private static SslMode Ssl(string v) => PostgresSsl.GetValueOrDefault(v, SslMode.Prefer);

    private static readonly Dictionary<string, Action<NpgsqlConnectionStringBuilder, string>> PostgresKeywords = new(StringComparer.Ordinal)
    {
        ["host"] = (b, v) => b.Host = v,
        ["port"] = (b, v) => b.Port = int.Parse(v, CultureInfo.InvariantCulture),
        ["user"] = (b, v) => b.Username = v,
        ["password"] = (b, v) => b.Password = v,
        ["dbname"] = (b, v) => b.Database = v,
        ["sslmode"] = (b, v) => b.SslMode = Ssl(v),
    };

    /// <summary>lib/pq's DSN forms, a postgres:// URL or "key=value" words, as a connection string; one with ';' as is.</summary>
    internal static string ParsePostgres(string dsn)
    {
        if (Uri.TryCreate(dsn, UriKind.Absolute, out var u) && u.Scheme is "postgres" or "postgresql") return FromPostgresUrl(u);
        if (dsn.Contains(';')) return dsn;
        var kv = new NpgsqlConnectionStringBuilder();
        foreach (var p in dsn.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (p.Split('=', 2) is [var key, var v] && PostgresKeywords.TryGetValue(key, out var set)) set(kv, v);
        return kv.ConnectionString;
    }

    private static string FromPostgresUrl(Uri u)
    {
        var b = new NpgsqlConnectionStringBuilder { Host = u.Host, Port = u.Port > 0 ? u.Port : 5432, Database = u.AbsolutePath.TrimStart('/') };
        if (u.UserInfo.Split(':', 2) is [var user, .. var rest])
        {
            b.Username = Uri.UnescapeDataString(user);
            if (rest.Length > 0) b.Password = Uri.UnescapeDataString(rest[0]);
        }
        foreach (var q in u.Query.TrimStart('?').Split('&'))
            if (q.Split('=', 2) is ["sslmode", var v]) b.SslMode = Ssl(v);
        return b.ConnectionString;
    }

    public async Task<DbConnection> OpenAsync(CancellationToken ct = default)
    {
        if (_source is not null) return await _source.OpenConnectionAsync(ct).ConfigureAwait(false);
        var c = new SqliteConnection(_sqlite);
        try { await c.OpenAsync(ct).ConfigureAwait(false); return c; } catch { await c.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>Opens on the calling thread, so it finishes even when callers of the blocking GetInstance hold every pool thread.</summary>
    public DbConnection Open()
    {
        if (_source is not null) return _source.OpenConnection();
        var c = new SqliteConnection(_sqlite);
        try { c.Open(); return c; } catch { c.Dispose(); throw; }
    }

    public void Dispose() => _source?.Dispose();
}

public sealed class DbClientNode : NodeBase, ISharedNode, IDesc, IConnectionStatus, IBorrower
{
    private readonly SharedNode<Database> _shared = new();
    private Template? _sql;
    private List<Template> _params = [];
    private string _opType = "";
    private Config _rule = new();

    /// <summary>Applied to every statement; throw to reject it.</summary>
    public static ISqlValidator? GlobalValidator { get; set; }
    public ISqlValidator? Validator { get; set; }
    public DbClientNodeConfiguration Config { get; } = new() { Sql = "select * from test", DriverName = "mysql", Dsn = "root:root@tcp(127.0.0.1:3306)/test" };
    public override string Type => "dbClient";
    public override INode New() => new DbClientNode();
    public string Desc => "Database client for SQL databases (MySQL, PostgreSQL, etc.). opType auto-detected or manual. params support ${metadata.key} and ${msg.key}. IN clause expands slices. Routes to Success/Failure";
    public object? GetInstance() => _shared.Get();
    public async ValueTask<object?> GetInstanceAsync() => await _shared.GetAsync().ConfigureAwait(false);
    public StatusInfo ConnectionStatus() => _shared.ConnectionStatus();
    bool IBorrower.IsBorrower => _shared.IsBorrower;
    string IBorrower.RefTarget => Config.Dsn;

    private static readonly HashSet<string> OpTypes = new(StringComparer.Ordinal) { "", "SELECT", "INSERT", "UPDATE", "DELETE", "EXEC", "AUTO" };

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.DriverName.Length == 0) Config.DriverName = "mysql";
        _rule = ruleConfig;
        Validator ??= GlobalValidator;
        _opType = Config.OpType.Trim().ToUpperInvariant();
        if (!OpTypes.Contains(_opType)) throw new RuleGoException("unsupported opTypet: " + _opType);
        if (!NodeUtils.IsInitNetResource(configuration)) PrepareStatement(ruleConfig);
        _shared.Init(ruleConfig, Type, Config.Dsn, ruleConfig.NodeClientInitNow, Connect, d => d.Dispose());
        _shared.BindChain(configuration);
    }

    /// <summary>Templates for the SQL and its parameters; a fixed statement is typed and validated once, here.</summary>
    private void PrepareStatement(Config ruleConfig)
    {
        if (Config.Sql.Length == 0) throw new RuleGoException("sql can not empty");
        Config.Sql = Str.ConvertDollarPlaceholder(Config.Sql, Config.DriverName);
        _sql = Template.Create(Config.Sql);
        if (!_sql.HasVar)
        {
            _opType = OpTypeOf(Config.Sql);
            Validator?.Validate(ruleConfig, _opType, Config.Sql);
        }
        _params = (Config.Params ?? []).ConvertAll(p => Template.Create(p));
    }

    /// <summary>A database whose first connection opened; connection failures become RuleGoException.</summary>
    private Database Connect()
    {
        var db = new Database(Config.DriverName, Config.Dsn, Config.PoolSize);
        try
        {
            using var c = db.Open();
            return db;
        }
        catch (Exception e) when (e is DbException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            db.Dispose();
            throw new RuleGoException(e.Message, e);
        }
    }

    private string OpTypeOf(string sql) => _opType is not ("" or "AUTO") ? _opType : sql.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToUpperInvariant() ?? "";

    /// <summary>
    /// Rewrites '?' and '$n' placeholders to named parameters and expands list values (IN clauses).
    /// Quoted text is left alone, so a literal question mark is not taken for a placeholder.
    /// </summary>
    internal static (string Sql, List<object?> Params) Expand(string sql, List<object?> values) => new SqlExpander(sql, values).Run();

    private sealed class SqlExpander(string sql, List<object?> values)
    {
        private readonly StringBuilder _sb = new();
        private readonly List<object?> _result = [];
        private int _next;

        public (string, List<object?>) Run()
        {
            for (var i = 0; i < sql.Length; i++) i = Step(i);
            return (_sb.ToString(), _result);
        }

        /// <summary>Handles the text at <paramref name="i"/>; returns the index of its last character.</summary>
        private int Step(int i)
        {
            var c = sql[i];
            if (c is '\'' or '"' or '`') return Quoted(i, c);
            var (index, stop) = Placeholder(i);
            if (index < 0 || index >= values.Count) _sb.Append(sql, i, stop - i + 1);
            else Bind(values[index]);
            return stop;
        }

        private int Quoted(int i, char quote)
        {
            var end = sql.IndexOf(quote, i + 1);
            if (end < 0) end = sql.Length - 1;
            _sb.Append(sql, i, end - i + 1);
            return end;
        }

        /// <summary>The value index of a '?' (in order) or '$n' at <paramref name="i"/>, -1 for other text, and where it ends.</summary>
        private (int Index, int Stop) Placeholder(int i)
        {
            if (sql[i] == '?') return (_next++, i);
            if (sql[i] != '$' || i + 1 >= sql.Length || !char.IsAsciiDigit(sql[i + 1])) return (-1, i);
            var stop = i + 1;
            while (stop + 1 < sql.Length && char.IsAsciiDigit(sql[stop + 1])) stop++;
            return (int.Parse(sql.AsSpan(i + 1, stop - i), CultureInfo.InvariantCulture) - 1, stop);
        }

        /// <summary>A list becomes one parameter per element (NULL when empty); anything else one parameter.</summary>
        private void Bind(object? value)
        {
            if (value is not System.Collections.IList list || value is byte[])
            {
                _sb.Append(Add(value));
                return;
            }
            _sb.Append(list.Count == 0 ? "NULL" : string.Join(", ", list.Cast<object?>().Select(Add)));
        }

        private string Add(object? value)
        {
            _result.Add(value);
            return "@p" + _result.Count.ToString(CultureInfo.InvariantCulture);
        }
    }

    public override async ValueTask OnMsgAsync(IRuleContext ctx, RuleMsg msg)
    {
        try
        {
            var env = _sql!.HasVar || _params.Exists(p => p.HasVar) ? NodeUtils.GetEnvAndMetadata(ctx, msg) : null;
            var sql = _sql.ExecuteAsString(env);
            var op = OpTypeOf(sql);
            if (_sql.HasVar) Validator?.Validate(_rule, op, sql);
            var (text, values) = Expand(sql, _params.ConvertAll(p => p.Execute(env)));
            var db = await _shared.GetAsync().ConfigureAwait(false);
            await using var conn = await db.OpenAsync(ctx.Context.Token).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = text;
            for (var i = 0; i < values.Count; i++) cmd.Parameters.Add(Parameter(cmd, i, values[i]));
            await RunAsync(conn, cmd, op, msg, ctx.Context.Token).ConfigureAwait(false);
            _shared.SetStatus(NodeStatus.Connected);
        }
        catch (Exception e) when (IsStatementFailure(e))
        {
            if (e is DbException { IsTransient: true }) _shared.SetStatus(NodeStatus.Reconnecting, e.Message);
            await ctx.TellFailure(msg, Errors.From(e));
            return;
        }
        await ctx.TellSuccess(msg);
    }

    /// <summary>Failures that route the message to Failure: the database, the driver, the template, cancellation, the network.</summary>
    private static bool IsStatementFailure(Exception e) =>
        e is DbException or RuleGoException or InvalidOperationException or OperationCanceledException or System.Net.Sockets.SocketException or InvalidCastException;

    /// <summary>Parameter @p(i+1): null as DBNull, maps and lists as JSON text.</summary>
    private static DbParameter Parameter(DbCommand cmd, int i, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = "@p" + (i + 1).ToString(CultureInfo.InvariantCulture);
        p.Value = value switch { null => DBNull.Value, Dict or System.Collections.IList and not byte[] => GoJson.Serialize(value), _ => value };
        // Like Go's driver, send text and JSON numbers untyped so the server infers the column's type.
        if (p is NpgsqlParameter { Value: string or double } pg) (pg.Value, pg.NpgsqlDbType) = (Str.ToString(pg.Value), NpgsqlTypes.NpgsqlDbType.Unknown);
        return p;
    }

    /// <summary>SELECT sets the rows as data; other statements set rowsAffected, and INSERT also lastInsertId.</summary>
    private async Task RunAsync(DbConnection conn, DbCommand cmd, string op, RuleMsg msg, CancellationToken ct)
    {
        if (op == "SELECT")
        {
            msg.SetData(Str.ToString(await QueryAsync(cmd, ct).ConfigureAwait(false)));
            return;
        }
        var affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        msg.Metadata.PutValue("rowsAffected", Math.Max(0, affected).ToString(CultureInfo.InvariantCulture));
        if (op == "INSERT") msg.Metadata.PutValue("lastInsertId", (await LastInsertId(conn, cmd).ConfigureAwait(false)).ToString(CultureInfo.InvariantCulture));
    }

    private static async Task<long> LastInsertId(DbConnection conn, DbCommand cmd)
    {
        if (cmd is MySqlCommand my) return my.LastInsertedId;
        if (conn is not SqliteConnection) return 0;
        await using var c = conn.CreateCommand();
        c.CommandText = "select last_insert_rowid()";
        return (long)(await c.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    /// <summary>The rows as maps, or only the first (null when none) with getOne.</summary>
    private async Task<object?> QueryAsync(DbCommand cmd, CancellationToken ct)
    {
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<object?>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(Row(r));
            if (Config.GetOne) break;
        }
        return Config.GetOne ? rows.FirstOrDefault() : rows;
    }

    private static Dict Row(DbDataReader r)
    {
        var row = new Dict();
        for (var i = 0; i < r.FieldCount; i++) row[r.GetName(i)] = r.IsDBNull(i) ? null : Column(r.GetValue(i));
        return row;
    }

    /// <summary>Columns as Go's text protocol drivers give them: bytes as text, decimals and dates as strings.</summary>
    private static object Column(object v) => v switch
    {
        byte[] b => Encoding.UTF8.GetString(b),
        decimal d => d.ToString(CultureInfo.InvariantCulture),
        DateTime t => t.ToString(t.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
        _ => v,
    };

    public override void Destroy() => _shared.Close();
}
