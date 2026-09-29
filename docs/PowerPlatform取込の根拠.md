# SharePoint リスト／Dataverse 取込スクリプトの根拠

データ移行ツールの ④ 出力で「SharePoint リスト」または「Dataverse テーブル」を選ぶと、次の4つのファイルを作ります。

- データ CSV（UTF-8 BOM 付き・1行目は内部名）
- 取込用 PowerShell スクリプト
- 作成する列の一覧（columns.csv）
- 実行手順書（取込手順.html）

スクリプトの書き方は、2026-09-30 に公式ドキュメントの実ページを取得して確認した内容に合わせました。確認できなかった点は「未確認」と書き、スクリプトでは避けるか注意書きを付けています。

## SharePoint（PnP.PowerShell）

| 項目 | 確認した内容 | 出典 |
|---|---|---|
| 接続 | 2024年9月9日以降、`-Interactive` と `-DeviceLogin` には `-ClientId`（自テナントに登録した Entra ID アプリ）が必要。環境変数 `ENTRAID_APP_ID`／`ENTRAID_CLIENT_ID` があれば省略できる。アプリは `Register-PnPEntraIDApp` で作る | https://pnp.github.io/powershell/cmdlets/Connect-PnPOnline.html |
| リスト作成 | `New-PnPList -Title -Template GenericList -Url` | https://pnp.github.io/powershell/cmdlets/New-PnPList.html |
| リストの有無 | `Get-PnPList -Identity` は、リストが無いと例外ではなく何も返さない | https://pnp.github.io/powershell/cmdlets/Get-PnPList.html |
| 列作成 | `Add-PnPFieldFromXml -List -FieldXml`（CAML の `Name`/`StaticName` で内部名を指定） | https://pnp.github.io/powershell/cmdlets/Add-PnPFieldFromXml.html |
| 既定ビューの列 | `Set-PnPView -List -Identity -Fields`（指定すると既存の列は置き換わる） | https://pnp.github.io/powershell/cmdlets/Set-PnPView.html |
| 一括登録 | `New-PnPBatch` → `Add-PnPListItem -Batch` → `Invoke-PnPBatch`。バッチで数値を渡すときは、サイトの地域設定の小数点・桁区切りに合わせる | https://pnp.github.io/powershell/cmdlets/Add-PnPListItem.html ／ https://pnp.github.io/powershell/cmdlets/Invoke-PnPBatch.html |
| 日付のみの列 | `DateTimeFieldFormatType` は DateOnly=0 / DateTime=1 | https://learn.microsoft.com/en-us/dotnet/api/microsoft.sharepoint.client.datetimefieldformattype |
| 上限 | 1行テキストは255文字、複数行テキストは63,999文字。リストビューのしきい値は5,000件で変更できない | https://support.microsoft.com/en-us/office/list-and-library-column-types-and-options-0d8ddb7b-7dc7-414d-a283-ee9dca891df7 ／ https://support.microsoft.com/en-us/office/manage-large-lists-and-libraries-b8588dae-9387-48c2-9248-c24122f07c59 |

**スクリプトでの工夫**
- 列は表示名もいったん内部名（英数字）にして作り、作った後で `Set-PnPField -Values @{ Title = '日本語名' }` で表示名を変えます。日本語の表示名で作ると、内部名が `_x30a2_` のような形になるためです。
- Title 列は必須を外し、表示名を移行元の項目名に変えます。
- 失敗したバッチは範囲（例 `101-200`）を `failed_rows_*.csv` に記録します。`-NoBatch` を付けると1件ずつ登録し直せます。

**未確認の点**
- `Invoke-PnPBatch` の1バッチあたりの件数上限はドキュメントに記載がありませんでした。既定値は100件とし、`-BatchSize` で変えられます。

## Dataverse（Web API）

| 項目 | 確認した内容 | 出典 |
|---|---|---|
| トークン | `Get-AzAccessToken -ResourceUrl <環境URL>` の Token は SecureString。公式サンプルは `ConvertFrom-SecureString -AsPlainText` で文字列にしている。前提は PowerShell 7.4 以降・Az 11.1.0 以降 | https://learn.microsoft.com/en-us/powershell/module/az.accounts/get-azaccesstoken ／ https://learn.microsoft.com/en-us/power-apps/developer/data-platform/webapi/use-ps-and-vscode-web-api |
| テーブル作成 | `POST EntityDefinitions` に次を送る：`SchemaName`、`DisplayName`、`DisplayCollectionName`、`OwnershipType`、`IsActivity`、`HasActivities`、`HasNotes`、主列1つ（`StringAttributeMetadata` で `IsPrimaryName: true`）。ソリューションは `MSCRM.SolutionUniqueName` ヘッダーで指定する。スキーマ名には発行者のプレフィックス（既定 `new_`）を付ける | https://learn.microsoft.com/en-us/power-apps/developer/data-platform/webapi/create-update-entity-definitions-using-web-api |
| 列作成 | `POST EntityDefinitions(LogicalName='…')/Attributes`。種類ごとに `@odata.type` を変える（String・Memo・Integer・Decimal・DateTime・Boolean・Picklist） | https://learn.microsoft.com/en-us/power-apps/developer/data-platform/webapi/create-update-column-definitions-using-web-api |
| 日時の動作 | `DateTimeBehavior` は後から変更できない（DateOnly・TimeZoneIndependent） | https://learn.microsoft.com/en-us/power-apps/developer/data-platform/behavior-format-date-time-attribute |
| 登録先 | 登録には `EntitySetName` を使う（コレクション名と同じとは限らない）。選択肢の値は整数で渡す | https://learn.microsoft.com/en-us/power-apps/developer/data-platform/webapi/web-api-service-documents ／ https://learn.microsoft.com/en-us/power-apps/developer/data-platform/webapi/create-entity-web-api |
| $batch | 1回1,000件まで。本文は `multipart/mixed` で改行は CRLF。`Prefer: odata.continue-on-error` を付けると、途中で失敗しても残りを処理する | https://learn.microsoft.com/en-us/power-apps/developer/data-platform/webapi/execute-batch-operations-using-web-api |
| 上限 | 文字列は4,000文字、複数行テキストは1,048,576文字まで | https://learn.microsoft.com/en-us/power-apps/maker/data-platform/types-of-fields |

**スクリプトでの工夫**
- 日時の列は「タイムゾーンに依存しない」（TimeZoneIndependent）で作ります。移行元の時刻がずれないようにするためです。
- 429（サービス保護の制限）と 503 が返ったときは、`Retry-After` の秒数だけ待って再送します。
- 選択肢の値は `100000000 + 並び順` で作ります（`-ChoiceValueBase` で変更可）。登録時は、表示名から値への対応表を Dataverse から読み直して使います。
- 失敗した行は、行番号・HTTP ステータス・メッセージを `failed_rows_*.csv` に書き出します。

**未確認の点**
- テーブルや列を作成した直後に公開（PublishXml）が必須かどうかは、ドキュメントに明記がありませんでした。念のため、作成後に `PublishXml` を呼んでいます。

## ツール内での検証（実テナントには接続していない）

`tests/DataMigration.Tests/PowerPlatformTests.cs` で、生成したスクリプトを pwsh 7 で実際に実行して確かめています。

- **構文**：PowerShell のパーサーで両スクリプトに構文エラーが無いこと。
- **SharePoint**：PnP.PowerShell の代わりに、呼び出しを記録するだけのモジュールを使って実行しました。次の点を確認しています。
  - リスト・列（CAML）・表示名の付け替え・ビュー・バッチ登録件数
  - 値の型（日付は DateTime で渡る）
  - `-StartRow`／`-EndRow`／`-NoBatch` での再開
  - ClientId が無いときに分かるメッセージで止まること
- **Dataverse**：Web API を真似るローカル HTTP サーバーを相手に実行しました。次の点を確認しています。
  - テーブル・主列・11列（選択肢・日付のみを含む）・PublishXml
  - multipart の `$batch` 本文
  - 429 からの再送
  - 失敗行（400）が failed_rows に行番号付きで残ること
  - 選択肢の値が整数で送られること

本物の SharePoint Online／Dataverse 環境での実行は、この開発環境では確認していません。初回は `-SchemaOnly` で列の作成だけを行い、画面で確かめてからデータを登録することをお勧めします。
