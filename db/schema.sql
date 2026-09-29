-- データ移行ツール 管理用スキーマ（何度流しても同じ結果になるように書く）
SET QUOTED_IDENTIFIER ON;
GO
IF SCHEMA_ID(N'dm') IS NULL EXEC(N'CREATE SCHEMA dm');
GO
IF SCHEMA_ID(N'stg') IS NULL EXEC(N'CREATE SCHEMA stg');
GO
IF SCHEMA_ID(N'out') IS NULL EXEC(N'CREATE SCHEMA [out]');
GO

-- ① 取込履歴
IF OBJECT_ID(N'dm.ImportJob') IS NULL
CREATE TABLE dm.ImportJob (
    Id            BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ImportJob PRIMARY KEY,
    StartedAt     DATETIME2(3)  NOT NULL,
    FinishedAt    DATETIME2(3)  NULL,
    Status        NVARCHAR(20)  NOT NULL,           -- 実行中/成功/警告あり/失敗/中止
    SourcePath    NVARCHAR(1000) NOT NULL,
    FileSize      BIGINT        NULL,
    FileSha256    CHAR(64)      NULL,
    EncodingName  NVARCHAR(40)  NULL,
    OptionsJson   NVARCHAR(MAX) NULL,
    TargetTable   NVARCHAR(260) NOT NULL,
    LoadMode      NVARCHAR(20)  NOT NULL,           -- 作り直す/追記
    ColumnCount   INT           NULL,
    TotalRows      BIGINT        NULL,
    IssueCount    BIGINT        NULL,
    ElapsedMs     BIGINT        NULL,
    Message       NVARCHAR(MAX) NULL,
    UserName      NVARCHAR(128) NOT NULL,
    MachineName   NVARCHAR(128) NOT NULL
);
GO
IF OBJECT_ID(N'dm.ImportIssue') IS NULL
CREATE TABLE dm.ImportIssue (
    Id        BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ImportIssue PRIMARY KEY,
    JobId     BIGINT NOT NULL CONSTRAINT FK_ImportIssue_Job REFERENCES dm.ImportJob(Id) ON DELETE CASCADE,
    LineNumber    BIGINT NOT NULL,
    Reason    NVARCHAR(400) NOT NULL,
    RawText   NVARCHAR(1100) NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ImportIssue_Job')
CREATE INDEX IX_ImportIssue_Job ON dm.ImportIssue(JobId, LineNumber);
GO

-- ② 構造解析の結果
IF OBJECT_ID(N'dm.AnalysisRun') IS NULL
CREATE TABLE dm.AnalysisRun (
    Id          BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AnalysisRun PRIMARY KEY,
    RunAt       DATETIME2(3)  NOT NULL,
    TableName   NVARCHAR(260) NOT NULL,
    TotalRows    BIGINT        NOT NULL,
    ColumnCount INT           NOT NULL,
    SampleLimit BIGINT        NULL,
    ElapsedMs   BIGINT        NOT NULL,
    ResultJson  NVARCHAR(MAX) NOT NULL,
    UserName    NVARCHAR(128) NOT NULL
);
GO

-- ③ 変換定義（版管理：保存のたびに新しい版を積む）
IF OBJECT_ID(N'dm.MappingDefinition') IS NULL
CREATE TABLE dm.MappingDefinition (
    Id             INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MappingDefinition PRIMARY KEY,
    Name           NVARCHAR(200) NOT NULL CONSTRAINT UQ_MappingDefinition_Name UNIQUE,
    CurrentVersion INT           NOT NULL,
    IsDeleted      BIT           NOT NULL CONSTRAINT DF_MappingDefinition_IsDeleted DEFAULT (0),
    UpdatedAt      DATETIME2(3)  NOT NULL
);
GO
IF OBJECT_ID(N'dm.MappingVersion') IS NULL
CREATE TABLE dm.MappingVersion (
    Id           BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MappingVersion PRIMARY KEY,
    DefinitionId INT          NOT NULL CONSTRAINT FK_MappingVersion_Def REFERENCES dm.MappingDefinition(Id),
    Version      INT          NOT NULL,
    Json         NVARCHAR(MAX) NOT NULL,
    Comment      NVARCHAR(400) NULL,
    SavedAt      DATETIME2(3) NOT NULL,
    SavedBy      NVARCHAR(128) NOT NULL,
    CONSTRAINT UQ_MappingVersion UNIQUE (DefinitionId, Version)
);
GO

-- ④ 出力履歴
IF OBJECT_ID(N'dm.ExportJob') IS NULL
CREATE TABLE dm.ExportJob (
    Id               BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ExportJob PRIMARY KEY,
    StartedAt        DATETIME2(3)  NOT NULL,
    FinishedAt       DATETIME2(3)  NULL,
    Status           NVARCHAR(20)  NOT NULL,
    MappingVersionId BIGINT        NULL CONSTRAINT FK_ExportJob_Version REFERENCES dm.MappingVersion(Id),
    MappingName      NVARCHAR(200) NOT NULL,
    MappingVersion   INT           NULL,
    SourceTable      NVARCHAR(260) NOT NULL,
    OutputFormat     NVARCHAR(40)  NOT NULL,
    OutputTarget     NVARCHAR(1000) NULL,
    OutputFilesJson  NVARCHAR(MAX) NULL,           -- [{Path,Size,Sha256,Rows}]
    SourceRows       BIGINT        NULL,
    OutputRows       BIGINT        NULL,
    FilteredRows     BIGINT        NULL,
    ErrorRows        BIGINT        NULL,
    ElapsedMs        BIGINT        NULL,
    DefinitionJson   NVARCHAR(MAX) NULL,           -- 実行時点の定義（版が消えても再現できるように）
    Message          NVARCHAR(MAX) NULL,
    UserName         NVARCHAR(128) NOT NULL,
    MachineName      NVARCHAR(128) NOT NULL
);
GO
IF OBJECT_ID(N'dm.ExportError') IS NULL
CREATE TABLE dm.ExportError (
    Id       BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ExportError PRIMARY KEY,
    JobId    BIGINT NOT NULL CONSTRAINT FK_ExportError_Job REFERENCES dm.ExportJob(Id) ON DELETE CASCADE,
    RowNo    BIGINT NOT NULL,
    Field    NVARCHAR(200) NULL,
    Reason   NVARCHAR(400) NOT NULL,
    Value    NVARCHAR(1100) NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ExportError_Job')
CREATE INDEX IX_ExportError_Job ON dm.ExportError(JobId, RowNo);
GO

-- ⑤ 履歴一覧（取込・解析・定義保存・出力を時系列で1本に並べる）
CREATE OR ALTER VIEW dm.vHistory AS
SELECT N'取込' AS Kind, Id, StartedAt AS At, Status, TargetTable AS Target,
       SourcePath AS Detail, TotalRows AS RowTotal, IssueCount AS Problems, ElapsedMs, UserName
FROM dm.ImportJob
UNION ALL
SELECT N'解析', Id, RunAt, N'成功', TableName,
       CONCAT(ColumnCount, N'列', CASE WHEN SampleLimit IS NULL THEN N'（全件）' ELSE CONCAT(N'（先頭', SampleLimit, N'件）') END),
       TotalRows, NULL, ElapsedMs, UserName
FROM dm.AnalysisRun
UNION ALL
SELECT N'定義保存', v.Id, v.SavedAt, N'成功', d.Name,
       CONCAT(N'第', v.Version, N'版', CASE WHEN v.Comment IS NULL OR v.Comment = N'' THEN N'' ELSE CONCAT(N'：', v.Comment) END),
       NULL, NULL, NULL, v.SavedBy
FROM dm.MappingVersion v JOIN dm.MappingDefinition d ON d.Id = v.DefinitionId
UNION ALL
SELECT N'出力', Id, StartedAt, Status, CONCAT(MappingName, N' 第', MappingVersion, N'版'),
       CONCAT(OutputFormat, N' → ', OutputTarget), OutputRows, ErrorRows, ElapsedMs, UserName
FROM dm.ExportJob;
GO
