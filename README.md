# データ移行ツール（data-migration-tool）

他システムから出力された大容量の CSV・固定長データを SQL Server に一括で取り込み、移行を前提に構造を解析して、移行先がインポートできる形式に変換・出力する Windows フォームアプリです。取込から出力までの作業はすべて履歴に残ります。

| # | 機能 | 内容 |
|---|---|---|
| ① | 一括インポート | CSV・TSV・任意区切り・固定長（バイト位置）のファイルを SQL Server の `stg` スキーマへ SqlBulkCopy で流し込む。文字コード（Shift_JIS／UTF-8／EUC-JP／UTF-16）は自動判定。列数の過不足がある行は履歴に残して取り込む。中止・失敗時は途中まで入れた行を取り消す |
| ② | 構造解析 | 全件（または先頭N件）を見て、列ごとに推定型・SQL型・空の率・ユニーク数・文字数・バイト数（SJIS/UTF-8）・日付書式（和暦を含む）・キー候補・コード値候補を出す。移行で問題になる文字（機種依存文字・Shift_JIS に無い文字・半角カナ・全角英数・前後の空白・改行・先頭ゼロ・桁区切り）も数える。移行先テーブル案（DDL）も作る |
| ③ | 変換定義（GUI） | 出力項目ごとに元の列／固定値／ひな形／連番を選び、26種類の変換を順に組み立てる（トリム・全角半角・カナ・置換・正規表現・部分文字列・桁埋め・日付書式・和暦→西暦・数値書式・コード変換表など）。あわせて型・書式・桁・必須・抽出条件・並び順・重複除外を決める。プレビューではエラーのセルを赤く表示する。保存するたびに新しい版として残る |
| ④ | 出力 | 区切りテキスト／固定長（バイト数で埋める）／JSON／JSON Lines／XML／SQL INSERT 文／SQL Server テーブル（型付き）／**SharePoint リスト**／**Dataverse テーブル** に出力する。「元の件数＝出力＋除外＋エラー」の件数照合と、出力ファイルの SHA-256 を記録する |
| ⑤ | 履歴 | 取込・解析・定義保存・出力を1つの一覧で検索できる。詳細・問題行の明細の確認、同じ設定での再取込、過去の版の読込、CSV への書き出し、古い履歴の削除ができる |

### SharePoint リスト／Dataverse への取込スクリプトの生成

出力形式に SharePoint リストまたは Dataverse を選ぶと、次の4つを1つのフォルダーに作ります。

- **データ CSV**（UTF-8 BOM 付き・1行目は内部名・日付や数値は ISO 形式）
- **取込用 PowerShell スクリプト**
  - `import-sharepoint.ps1`（PnP.PowerShell）：リストを作成し、列（内部名は英数字、表示名は日本語）を作り、New-PnPBatch で一括登録する
  - `import-dataverse.ps1`（Web API）：EntityDefinitions でテーブル・主列・列（選択肢・日付のみ・はい/いいえを含む）を作り、PublishXml で公開し、`$batch` で一括登録する。429 のときは待って再送する
  - どちらも `-SchemaOnly`・`-SkipSchema`・`-StartRow`/`-EndRow` で再開でき、失敗した行は `failed_rows_*.csv` に残る
- **columns.csv**（作成する列の一覧。事前レビュー用）
- **取込手順.html**（事前準備・実行コマンド・オプション・注意点）

列の種類と長さは、出力した実データの最大長・値の種類・数値の範囲から決めます。たとえば SharePoint では255文字を超える項目を、Dataverse では4,000文字を超える項目を、複数行テキストにします。スクリプトの書き方の根拠は [docs/PowerPlatform取込の根拠.md](docs/PowerPlatform取込の根拠.md) にまとめました。③ の「スクリプトだけ先に作る」を使うと、データを出す前に列定義だけを確認できます。

## 画面

| ① 取込 | ② 構造解析 |
|---|---|
| ![](docs/screens/01_取込.png) | ![](docs/screens/03_構造解析.png) |
| **③ 変換定義（プレビュー）** | **③ 変換定義（出力形式：Dataverse）** |
| ![](docs/screens/04_変換定義_プレビュー.png) | ![](docs/screens/05_変換定義_出力形式.png) |
| **④ 出力（件数照合・ハッシュ）** | **⑤ 履歴** |
| ![](docs/screens/07_出力.png) | ![](docs/screens/08_履歴.png) |

## 動かし方

前提として .NET 10 SDK と SQL Server（既定の接続先は `.\SQLEXPRESS`・Windows 認証）が必要です。

```
dotnet build DataMigrationTool.slnx -c Release
src\DataMigration.App\bin\Release\net10.0-windows\DataMigrationTool.exe
```

- 初回起動時に、管理DB `DataMigrationDb`（復旧モデル SIMPLE）と、スキーマ `dm`（管理）・`stg`（取込）・`out`（出力）を自動で作ります。
- 接続先は「ファイル → 接続設定」で変えられます（保存先は `%LOCALAPPDATA%\DataMigrationTool\settings.json`）。
- 「① 取込 → サンプルを作成…」で、旧販売管理システムの出力を模したファイルを作れます。
  - 顧客マスタ：Shift_JIS・CSV
  - 受注明細：UTF-8・TSV
  - 商品マスタ：Shift_JIS・固定長
  - 先頭ゼロのコード・桁区切りの金額・半角カナ・機種依存文字・囲み内の改行・和暦・列数不足の行をわざと混ぜています。
- `samples/` には、サンプル顧客マスタ用の変換定義 JSON（SharePoint・Dataverse・固定長・CSV）と、商品マスタの固定長定義があります。

### コマンドライン（画面なしで①～⑤を実行）

```
dotnet tools\DataMigration.Cli\bin\Release\net10.0\dmtool.dll help
dmtool gen-sample work\samples --customers 2000 --orders 1000000
dmtool import work\samples\旧販売_受注明細.tsv --table 受注明細
dmtool analyze 受注明細 --csv 解析結果.csv
dmtool mapping-new 受注明細 受注_移行
dmtool export 顧客_Dataverse --out work\out
dmtool scripts 顧客_SharePoint --out work\scripts
dmtool history --kind 出力
```

## 構成

```
src/DataMigration.Core     取込・解析・変換・出力・履歴の本体（画面に依存しない）
  Text/      文字コード判定・全角半角・和暦・列名
  Import/    RFC 4180 の逐次パーサー・固定長・SqlBulkCopy 取込
  Analysis/  列の解析（メモリ一定：ユニーク数は64bitハッシュ、頻出値は上限付き）
  Mapping/   変換定義・変換エンジン（定義を関数に組み立てて1行ずつ変換）・版管理
  Export/    各形式の書き出し・SQL テーブル出力・SharePoint/Dataverse スクリプト生成
  Data/      接続・スキーマ（db/schema.sql を埋め込み）・履歴
src/DataMigration.App      Windows フォーム（①～⑤のタブ）。--shots <フォルダー> で全画面を自動撮影
tools/DataMigration.Cli    コマンドライン版 dmtool
tests/DataMigration.Tests  xUnit 195件
db/schema.sql              管理テーブル7つ＋履歴ビュー
```

## 検証結果（2026-09-30・この PC の SQL Server 2022 Express）

- **テスト 195件がすべて合格**：単体テスト、SQL Server 結合テスト（テスト専用DB）、生成スクリプトの pwsh 実行テスト。
- **取込速度**：100万行×10列の TSV（63MB）を 10.2 秒（約9.8万行/秒）で取り込み。
  - 先に全件の最大長を測って列幅を決めています。すべて NVARCHAR(MAX) で入れた場合の 54 秒から約5倍速くなりました。
  - 読み取りだけなら約80万行/秒です。
- **構造解析**：100万行×10列を 14.6 秒で解析。
- **サンプル顧客マスタ 2,000行 → 4形式の出力で件数照合が一致**：出力 1,895 ＋ 削除フラグで除外 105。
- **結合テストで見つけて直した不具合**：追記取込が列の不一致で止まったときに、既存の行まで消していました。現在は、行を入れ始めた後の失敗だけを取り消します。
