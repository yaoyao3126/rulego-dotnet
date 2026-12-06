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

    public Database(string driver, string dsn, int poolSize)
    {
        Driver = driver;
        switch (driver)
        {
            case "mysql":
                var my = new MySqlConnectionStringBuilder(ParseMySql(dsn));
                if (poolSize > 0) my.MaximumPoolSize = (uint)poolSize;
                _source = new MySqlDataSource(my.ConnectionString);
                break;
            case "postgres" or "postgresql" or "pgx":
                var pg = new NpgsqlConnectionStringBuilder(ParsePostgres(dsn));
                if (poolSize > 0) pg.MaxPoolSize = poolSize;
                _source = NpgsqlDataSource.Create(pg);
                break;
            case "sqlite3" or "sqlite":
                _sqlite = dsn.Contains('=') && !dsn.StartsWith("file:", StringComparison.Ordinal) ? dsn : new SqliteConnectionStringBuilder { DataSource = dsn.StartsWith("file:", StringComparison.Ordinal) ? dsn[5..].Split('?')[0] : dsn }.ConnectionString;
                break;
            default: throw new RuleGoException($"sql: unknown driver \"{driver}\" (forgotten import?)");
        }
    }

    internal static string ParseMySql(string dsn)
    {
        if (MySqlDsn.Match(dsn) is not { Success: true } m) return dsn;
        var b = new MySqlConnectionStringBuilder { UserID = m.Groups["user"].Value, Password = m.Groups["pwd"].Value, Database = m.Groups["db"].Value, AllowUserVariables = true };
        var addr = m.Groups["addr"].Value is { Length: > 0 } a ? a : "127.0.0.1:3306";
        if (m.Groups["net"].Value == "unix") { b.Server = addr; b.ConnectionProtocol = MySqlConnectionProtocol.UnixSocket; }
        else
        {
            var i = addr.LastIndexOf(':');
            b.Server = i > 0 ? addr[..i] : addr;
            if (i > 0 && uint.TryParse(addr.AsSpan(i + 1), out var port)) b.Port = port;
        }
        foreach (var q in m.Groups["q"].Value.Split('&', StringSplitOptions.RemoveEmptyEntries))
            if (q.Split('=', 2) is ["tls", var tls]) b.SslMode = tls switch { "true" => MySqlSslMode.VerifyFull, "skip-verify" => MySqlSslMode.Required, "false" => MySqlSslMode.None, _ => MySqlSslMode.Preferred };
        return b.ConnectionString;
    }

    internal static string ParsePostgres(string dsn)
    {
        static SslMode Ssl(string v) => v switch { "disable" => SslMode.Disable, "require" => SslMode.Require, "verify-ca" => SslMode.VerifyCA, "verify-full" => SslMode.VerifyFull, _ => SslMode.Prefer };
        if (Uri.TryCreate(dsn, UriKind.Absolute, out var u) && u.Scheme is "postgres" or "postgresql")
        {
            var b = new NpgsqlConnectionStringBuilder { Host = u.Host, Port = u.Port > 0 ? u.Port : 5432, Database = u.AbsolutePath.TrimStart('/') };
            if (u.UserInfo.Split(':', 2) is [var user, .. var rest]) { b.Username = Uri.UnescapeDataString(user); if (rest.Length > 0) b.Password = Uri.UnescapeDataString(rest[0]); }
            foreach (var q in u.Query.TrimStart('?').Split('&')) if (q.Split('=', 2) is ["sslmode", var v]) b.SslMode = Ssl(v);
            return b.ConnectionString;
        }
        if (dsn.Contains(';')) return dsn;
        var kv = new NpgsqlConnectionStringBuilder();
        foreach (var p in dsn.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            switch (p.Split('=', 2))
            {
                case ["host", var v]: kv.Host = v; break;
                case ["port", var v]: kv.Port = int.Parse(v, CultureInfo.InvariantCulture); break;
                case ["user", var v]: kv.Username = v; break;
                case ["password", var v]: kv.Password = v; break;
                case ["dbname", var v]: kv.Database = v; break;
                case ["sslmode", var v]: kv.SslMode = Ssl(v); break;
            }
        return kv.ConnectionString;
    }

    public async Task<DbConnection> OpenAsync(CancellationToken ct = default)
    {
        if (_source is not null) return await _source.OpenConnectionAsync(ct).ConfigureAwait(false);
        var c = new SqliteConnection(_sqlite);
        try { await c.OpenAsync(ct).ConfigureAwait(false); return c; } catch { await c.DisposeAsync().ConfigureAwait(false); throw; }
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
    public StatusInfo ConnectionStatus() => _shared.ConnectionStatus();
    bool IBorrower.IsBorrower => _shared.IsBorrower;
    string IBorrower.RefTarget => Config.Dsn;

    public override void Init(Config ruleConfig, Configuration configuration)
    {
        Maps.Decode(configuration, Config);
        if (Config.DriverName.Length == 0) Config.DriverName = "mysql";
        _rule = ruleConfig;
        Validator ??= GlobalValidator;
        _opType = Config.OpType.Trim().ToUpperInvariant();
        if (_opType is not ("" or "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "EXEC" or "AUTO")) throw new RuleGoException("unsupported opTypet: " + _opType);
        if (!NodeUtils.IsInitNetResource(configuration))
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
        _shared.Init(ruleConfig, Type, Config.Dsn, ruleConfig.NodeClientInitNow, () =>
        {
            var db = new Database(Config.DriverName, Config.Dsn, Config.PoolSize);
            try { using var c = db.OpenAsync().GetAwaiter().GetResult(); return db; }
            catch (Exception e) when (e is DbException or System.Net.Sockets.SocketException or InvalidOperationException) { db.Dispose(); throw new RuleGoException(e.Message, e); }
        }, d => d.Dispose());
        _shared.BindChain(configuration);
    }

    private string OpTypeOf(string sql) => _opType is not ("" or "AUTO") ? _opType : sql.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToUpperInvariant() ?? "";

    /// <summary>
    /// Rewrites '?' and '$n' placeholders to named parameters and expands list values (IN clauses).
    /// Quoted text is left alone, so a literal question mark is not taken for a placeholder.
    /// </summary>
    internal static (string Sql, List<object?> Params) Expand(string sql, List<object?> values)
    {
        var sb = new StringBuilder();
        var result = new List<object?>();
        var next = 0;
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                var end = sql.IndexOf(c, i + 1);
                if (end < 0) end = sql.Length - 1;
                sb.Append(sql, i, end - i + 1);
                i = end;
                continue;
            }
            var index = -1;
            var stop = i;
            if (c == '?') index = next++;
            else if (c == '$' && i + 1 < sql.Length && char.IsAsciiDigit(sql[i + 1]))
            {
                while (stop + 1 < sql.Length && char.IsAsciiDigit(sql[stop + 1])) stop++;
                index = int.Parse(sql.AsSpan(i + 1, stop - i), CultureInfo.InvariantCulture) - 1;
            }
            if (index < 0 || index >= values.Count) { sb.Append(sql, i, stop - i + 1); i = stop; continue; }
            i = stop;
            if (values[index] is System.Collections.IList list and not byte[])
                sb.Append(list.Count == 0 ? "NULL" : string.Join(", ", list.Cast<object?>().Select(x => { result.Add(x); return "@p" + result.Count; })));
            else { result.Add(values[index]); sb.Append("@p").Append(result.Count); }
        }
        return (sb.ToString(), result);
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
            await using var conn = await _shared.Get().OpenAsync(ctx.Context.Token).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = text;
            for (var i = 0; i < values.Count; i++)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = "@p" + (i + 1);
                p.Value = values[i] switch { null => DBNull.Value, Dict or System.Collections.IList and not byte[] => GoJson.Serialize(values[i]), var v => v };
                // Like Go's driver, send text and JSON numbers untyped so the server infers the column's type.
                if (p is NpgsqlParameter { Value: string or double } pg)
                    (pg.Value, pg.NpgsqlDbType) = (Str.ToString(pg.Value), NpgsqlTypes.NpgsqlDbType.Unknown);
                cmd.Parameters.Add(p);
            }
            if (op == "SELECT") msg.SetData(Str.ToString(await QueryAsync(cmd, ctx.Context.Token).ConfigureAwait(false)));
            else
            {
                var affected = await cmd.ExecuteNonQueryAsync(ctx.Context.Token).ConfigureAwait(false);
                msg.Metadata.PutValue("rowsAffected", Math.Max(0, affected).ToString(CultureInfo.InvariantCulture));
                if (op == "INSERT") msg.Metadata.PutValue("lastInsertId", (await LastInsertId(conn, cmd).ConfigureAwait(false)).ToString(CultureInfo.InvariantCulture));
            }
            _shared.SetStatus(NodeStatus.Connected);
        }
        catch (Exception e) when (e is DbException or RuleGoException or InvalidOperationException or OperationCanceledException or System.Net.Sockets.SocketException or InvalidCastException)
        {
            if (e is DbException { IsTransient: true }) _shared.SetStatus(NodeStatus.Reconnecting, e.Message);
            await ctx.TellFailure(msg, e as RuleGoException ?? new RuleGoException(e.Message, e));
            return;
        }
        await ctx.TellSuccess(msg);
    }

    private static async Task<long> LastInsertId(DbConnection conn, DbCommand cmd)
    {
        if (cmd is MySqlCommand my) return my.LastInsertedId;
        if (conn is not SqliteConnection) return 0;
        await using var c = conn.CreateCommand();
        c.CommandText = "select last_insert_rowid()";
        return (long)(await c.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private async Task<object?> QueryAsync(DbCommand cmd, CancellationToken ct)
    {
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<object?>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new Dict();
            for (var i = 0; i < r.FieldCount; i++)
                row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i) switch
                {
                    byte[] b => Encoding.UTF8.GetString(b),
                    // Text protocols return decimals and dates as strings.
                    decimal d => d.ToString(CultureInfo.InvariantCulture),
                    DateTime t => t.ToString(t.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
                    var v => v,
                };
            rows.Add(row);
            if (Config.GetOne) break;
        }
        return Config.GetOne ? rows.FirstOrDefault() : rows;
    }

    public override void Destroy() => _shared.Close();
}
