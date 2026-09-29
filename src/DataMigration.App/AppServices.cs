using DataMigration.Core.Analysis;
using DataMigration.Core.Data;
using DataMigration.Core.Export;
using DataMigration.Core.Import;
using DataMigration.Core.Mapping;

namespace DataMigration.App;

/// <summary>画面どうしで共有するサービスと、画面をまたぐ通知。</summary>
internal sealed class AppServices
{
    public AppServices(AppSettings settings)
    {
        Settings = settings;
        Db = new SqlDb(settings.ConnectionString);
        Import = new ImportService(Db);
        Analysis = new AnalysisService(Db);
        Mappings = new MappingRepository(Db);
        Export = new ExportService(Db);
        History = new HistoryRepository(Db);
    }

    public AppSettings Settings { get; }
    public SqlDb Db { get; }
    public ImportService Import { get; }
    public AnalysisService Analysis { get; }
    public MappingRepository Mappings { get; }
    public ExportService Export { get; }
    public HistoryRepository History { get; }

    /// <summary>取込テーブルが増えた・消えた。</summary>
    public event Action? TablesChanged;
    /// <summary>変換定義が保存・削除された。</summary>
    public event Action? MappingsChanged;
    /// <summary>履歴が増えた。</summary>
    public event Action? HistoryChanged;
    /// <summary>ある画面から別の画面を開く依頼（タブ番号と引数）。</summary>
    public event Action<int, object?>? Navigate;

    public void RaiseTablesChanged() => TablesChanged?.Invoke();
    public void RaiseMappingsChanged() => MappingsChanged?.Invoke();
    public void RaiseHistoryChanged() => HistoryChanged?.Invoke();
    public void GoTo(int tab, object? arg = null) => Navigate?.Invoke(tab, arg);

    public const int TabImport = 0, TabAnalysis = 1, TabMapping = 2, TabExport = 3, TabHistory = 4;
}

/// <summary>解析画面から変換定義画面へ渡すもの。</summary>
internal sealed record NewMappingRequest(TableProfile Profile);

/// <summary>履歴から変換定義を開く依頼（版の定義そのもの）。</summary>
internal sealed record OpenMappingRequest(MappingDefinition Definition, string Note);
