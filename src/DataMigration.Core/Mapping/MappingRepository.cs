using System.Text.Json;
using DataMigration.Core.Data;

namespace DataMigration.Core.Mapping;

public sealed record MappingSummary(int Id, string Name, int CurrentVersion, DateTime UpdatedAt);

public sealed record MappingVersionInfo(long Id, int Version, DateTime SavedAt, string SavedBy, string? Comment);

/// <summary>変換定義の保存。保存のたびに新しい版を積み、過去版はいつでも読み戻せる。</summary>
public sealed class MappingRepository(SqlDb db)
{
    public Task<List<MappingSummary>> ListAsync(CancellationToken ct = default) =>
        db.QueryAsync("SELECT Id, Name, CurrentVersion, UpdatedAt FROM dm.MappingDefinition WHERE IsDeleted = 0 ORDER BY Name",
            r => new MappingSummary(r.GetInt32(0), r.GetString(1), r.GetInt32(2), r.GetDateTime(3)), null, ct);

    public Task<List<MappingVersionInfo>> VersionsAsync(string name, CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT v.Id, v.Version, v.SavedAt, v.SavedBy, v.Comment
            FROM dm.MappingVersion v JOIN dm.MappingDefinition d ON d.Id = v.DefinitionId
            WHERE d.Name = @name ORDER BY v.Version DESC
            """,
            r => new MappingVersionInfo(r.GetInt64(0), r.GetInt32(1), r.GetDateTime(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)),
            new { name }, ct);

    /// <summary>保存して新しい版番号と版IDを返す。</summary>
    public async Task<(int Version, long VersionId)> SaveAsync(MappingDefinition def, string? comment, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(def.Name)) throw new ArgumentException("定義名を入力してください。");
        var json = JsonSerializer.Serialize(def, JsonDefaults.Options);
        await using var cn = await db.OpenAsync(ct).ConfigureAwait(false);
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await cn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct).ConfigureAwait(false);
        await using var cmd = SqlDb.Command(cn, """
            DECLARE @id INT = (SELECT Id FROM dm.MappingDefinition WITH (UPDLOCK) WHERE Name = @name);
            IF @id IS NULL
            BEGIN
                INSERT dm.MappingDefinition (Name, CurrentVersion, UpdatedAt) VALUES (@name, 0, SYSDATETIME());
                SET @id = SCOPE_IDENTITY();
            END
            DECLARE @ver INT = (SELECT ISNULL(MAX(Version), 0) + 1 FROM dm.MappingVersion WHERE DefinitionId = @id);
            INSERT dm.MappingVersion (DefinitionId, Version, Json, Comment, SavedAt, SavedBy)
            VALUES (@id, @ver, @json, @comment, SYSDATETIME(), @user);
            DECLARE @vid BIGINT = SCOPE_IDENTITY();
            UPDATE dm.MappingDefinition SET CurrentVersion = @ver, UpdatedAt = SYSDATETIME(), IsDeleted = 0 WHERE Id = @id;
            SELECT @ver, @vid;
            """, new { name = def.Name, json, comment = string.IsNullOrWhiteSpace(comment) ? null : comment, user = Environment.UserName }, tx);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await r.ReadAsync(ct).ConfigureAwait(false);
        var result = (r.GetInt32(0), r.GetInt64(1));
        await r.CloseAsync().ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>名前で最新版（version 指定時はその版）を読む。</summary>
    public async Task<(MappingDefinition Definition, int Version, long VersionId)?> LoadAsync(string name, int? version = null, CancellationToken ct = default)
    {
        var rows = await db.QueryAsync("""
            SELECT TOP 1 v.Json, v.Version, v.Id
            FROM dm.MappingVersion v JOIN dm.MappingDefinition d ON d.Id = v.DefinitionId
            WHERE d.Name = @name AND (@ver IS NULL OR v.Version = @ver)
            ORDER BY v.Version DESC
            """, r => (r.GetString(0), r.GetInt32(1), r.GetInt64(2)), new { name, ver = version }, ct).ConfigureAwait(false);
        if (rows.Count == 0) return null;
        var def = JsonSerializer.Deserialize<MappingDefinition>(rows[0].Item1, JsonDefaults.Options)!;
        return (def, rows[0].Item2, rows[0].Item3);
    }

    public async Task<(MappingDefinition Definition, int Version, string Name)?> LoadVersionByIdAsync(long versionId, CancellationToken ct = default)
    {
        var rows = await db.QueryAsync("""
            SELECT v.Json, v.Version, d.Name FROM dm.MappingVersion v JOIN dm.MappingDefinition d ON d.Id = v.DefinitionId WHERE v.Id = @id
            """, r => (r.GetString(0), r.GetInt32(1), r.GetString(2)), new { id = versionId }, ct).ConfigureAwait(false);
        if (rows.Count == 0) return null;
        return (JsonSerializer.Deserialize<MappingDefinition>(rows[0].Item1, JsonDefaults.Options)!, rows[0].Item2, rows[0].Item3);
    }

    /// <summary>一覧から外す（版の履歴は出力履歴から参照されるので消さない）。</summary>
    public Task DeleteAsync(string name, CancellationToken ct = default) =>
        db.ExecuteAsync("UPDATE dm.MappingDefinition SET IsDeleted = 1, UpdatedAt = SYSDATETIME() WHERE Name = @name", new { name }, ct);

    public static string ToJson(MappingDefinition def) => JsonSerializer.Serialize(def, JsonDefaults.Options);

    public static MappingDefinition FromJson(string json) =>
        JsonSerializer.Deserialize<MappingDefinition>(json, JsonDefaults.Options) ?? throw new InvalidDataException("変換定義の JSON を読めません。");
}
