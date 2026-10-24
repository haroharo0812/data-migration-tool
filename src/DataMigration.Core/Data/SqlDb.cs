using System.Data;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace DataMigration.Core.Data;

/// <summary>SQL Server への接続と、管理用スキーマの作成。</summary>
public sealed partial class SqlDb
{
    public SqlDb(string connectionString)
    {
        var b = new SqlConnectionStringBuilder(connectionString);
        // SQL Server Express はログイン応答が既定の15秒を超えることがある
        if (b.ConnectTimeout < 60) b.ConnectTimeout = 60;
        if (string.IsNullOrEmpty(b.ApplicationName) || b.ApplicationName.StartsWith("Core Microsoft", StringComparison.Ordinal))
            b.ApplicationName = "DataMigrationTool";
        ConnectionString = b.ConnectionString;
        DatabaseName = b.InitialCatalog;
    }

    public string ConnectionString { get; }
    public string DatabaseName { get; }

    public async Task<SqlConnection> OpenAsync(CancellationToken ct = default)
    {
        var cn = new SqlConnection(ConnectionString);
        await cn.OpenAsync(ct).ConfigureAwait(false);
        return cn;
    }

    public SqlConnection Open()
    {
        var cn = new SqlConnection(ConnectionString);
        cn.Open();
        return cn;
    }

    /// <summary>データベースが無ければ作り（復旧モデル SIMPLE）、管理用スキーマを流す。</summary>
    public async Task EnsureDatabaseAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(DatabaseName)) throw new InvalidOperationException("接続文字列に Database（Initial Catalog）がありません。");

        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        await using (var cn = new SqlConnection(master.ConnectionString))
        {
            await cn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = cn.CreateCommand();
            cmd.CommandText = """
                IF DB_ID(@name) IS NULL
                BEGIN
                    DECLARE @sql NVARCHAR(MAX) = N'CREATE DATABASE ' + QUOTENAME(@name);
                    EXEC (@sql);
                    SET @sql = N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET RECOVERY SIMPLE';
                    EXEC (@sql);
                END

                -- SQL Server Express は新しい DB を AUTO_CLOSE ON で作る。使っていない間に DB が閉じ、
                -- 起動のたびに開き直して数秒遅れるので OFF にする（既にある DB にも効く）
                IF EXISTS (SELECT 1 FROM sys.databases WHERE name = @name AND is_auto_close_on = 1)
                BEGIN
                    DECLARE @off NVARCHAR(MAX) = N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET AUTO_CLOSE OFF';
                    EXEC (@off);
                END
                """;
            cmd.Parameters.AddWithValue("@name", DatabaseName);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var db = await OpenAsync(ct).ConfigureAwait(false);
        foreach (var batch in SplitBatches(LoadSchemaScript()))
        {
            await using var cmd = db.CreateCommand();
            cmd.CommandText = batch;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    internal static string LoadSchemaScript()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("DataMigration.Core.schema.sql")
            ?? throw new InvalidOperationException("schema.sql が埋め込まれていません。");
        using var sr = new StreamReader(s);
        return sr.ReadToEnd();
    }

    [GeneratedRegex(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex GoLine();

    public static IEnumerable<string> SplitBatches(string script) =>
        GoLine().Split(script).Select(b => b.Trim()).Where(b => b.Length > 0);

    public async Task<int> ExecuteAsync(string sql, object? args = null, CancellationToken ct = default, int timeoutSeconds = 0)
    {
        await using var cn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = Command(cn, sql, args);
        cmd.CommandTimeout = timeoutSeconds;
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<T?> ScalarAsync<T>(string sql, object? args = null, CancellationToken ct = default)
    {
        await using var cn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = Command(cn, sql, args);
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return ConvertValue<T>(v);
    }

    public async Task<List<T>> QueryAsync<T>(string sql, Func<SqlDataReader, T> map, object? args = null, CancellationToken ct = default)
    {
        await using var cn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = Command(cn, sql, args);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<T>();
        while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add(map(r));
        return list;
    }

    public async Task<DataTable> QueryTableAsync(string sql, object? args = null, CancellationToken ct = default)
    {
        await using var cn = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = Command(cn, sql, args);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var dt = new DataTable();
        dt.Load(r);
        return dt;
    }

    public static SqlCommand Command(SqlConnection cn, string sql, object? args, SqlTransaction? tx = null)
    {
        var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        cmd.CommandTimeout = 0;
        if (args != null)
        {
            foreach (var p in args.GetType().GetProperties())
            {
                var v = p.GetValue(args);
                var prm = cmd.Parameters.AddWithValue("@" + p.Name, v ?? DBNull.Value);
                if (v is string s && s.Length > 4000) prm.Size = -1;
            }
        }
        return cmd;
    }

    public static T? ConvertValue<T>(object? v)
    {
        if (v == null || v is DBNull) return default;
        var t = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(v, t, System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string? GetStringOrNull(SqlDataReader r, string name)
    {
        int i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? null : r.GetValue(i).ToString();
    }

    public static long? GetInt64OrNull(SqlDataReader r, string name)
    {
        int i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static DateTime? GetDateOrNull(SqlDataReader r, string name)
    {
        int i = r.GetOrdinal(name);
        return r.IsDBNull(i) ? null : r.GetDateTime(i);
    }

    /// <summary>接続できるか確かめ、サーバー版数を返す。</summary>
    public async Task<string> TestAsync(CancellationToken ct = default)
    {
        await using var cn = await OpenAsync(ct).ConfigureAwait(false);
        return $"{cn.DataSource} / SQL Server {cn.ServerVersion} / {cn.Database}";
    }
}
