using System.Text.Json;

namespace DataMigration.Core.Data;

/// <summary>
/// 接続文字列などの設定。exe と同じ場所の appsettings.json を既定値とし、
/// 画面で変更した値は %LOCALAPPDATA%\DataMigrationTool\settings.json に保存する。
/// </summary>
public sealed class AppSettings
{
    public const string DefaultConnectionString =
        "Server=.\\SQLEXPRESS;Database=DataMigrationDb;Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False;Connect Timeout=60;Application Name=DataMigrationTool;";

    public string ConnectionString { get; set; } = DefaultConnectionString;
    public string LastImportFolder { get; set; } = "";
    public string LastExportFolder { get; set; } = "";
    public int BatchSize { get; set; } = 10000;

    public static string UserSettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DataMigrationTool", "settings.json");

    public static AppSettings Load(string? baseDir = null)
    {
        var s = new AppSettings();
        var appJson = Path.Combine(baseDir ?? AppContext.BaseDirectory, "appsettings.json");
        if (File.Exists(appJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(appJson));
                if (doc.RootElement.TryGetProperty("ConnectionStrings", out var cs) && cs.TryGetProperty("DataMigration", out var v))
                    s.ConnectionString = v.GetString() ?? s.ConnectionString;
                if (doc.RootElement.TryGetProperty("BatchSize", out var bs) && bs.TryGetInt32(out var n)) s.BatchSize = n;
            }
            catch (JsonException)
            {
            }
        }
        if (File.Exists(UserSettingsPath))
        {
            try
            {
                var u = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(UserSettingsPath));
                if (u != null)
                {
                    if (!string.IsNullOrWhiteSpace(u.ConnectionString)) s.ConnectionString = u.ConnectionString;
                    s.LastImportFolder = u.LastImportFolder;
                    s.LastExportFolder = u.LastExportFolder;
                    if (u.BatchSize > 0) s.BatchSize = u.BatchSize;
                }
            }
            catch (JsonException)
            {
            }
        }
        // 環境変数で上書き（CLI・テスト用）
        var env = Environment.GetEnvironmentVariable("DATAMIGRATION_CONNECTION");
        if (!string.IsNullOrWhiteSpace(env)) s.ConnectionString = env;
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UserSettingsPath)!);
        File.WriteAllText(UserSettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
