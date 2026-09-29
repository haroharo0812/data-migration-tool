using System.Globalization;
using System.Net;
using System.Text;
using DataMigration.Core.Mapping;

namespace DataMigration.Core.Export;

/// <summary>
/// SharePoint リスト / Dataverse テーブルへのインポートに必要なスクリプト一式を作る。
/// データ本体は CSV（UTF-8 BOM、ヘッダーは内部名）で渡し、スクリプトは実行時にそれを読む。
///   SharePoint: PnP.PowerShell（Connect-PnPOnline → リスト・列作成 → New-PnPBatch で一括登録）
///   Dataverse : Web API（EntityDefinitions でテーブル・列作成 → $batch で一括登録）
/// </summary>
public static class PowerPlatformScripts
{
    public sealed record GeneratedFile(string FileName, string Content, string Description);

    // ================================================================ SharePoint

    public static List<GeneratedFile> SharePoint(MappingDefinition def, IReadOnlyList<PpColumn> cols, string csvFileName, long rowCount)
    {
        var o = def.Output;
        var listTitle = string.IsNullOrWhiteSpace(o.TargetTable) ? def.Name : o.TargetTable;
        var listUrl = "Lists/" + UrlSafe(listTitle, def);
        var script = new StringBuilder();
        var nl = "\r\n";
        void L(string s = "") => script.Append(s).Append(nl);

        L("#Requires -Version 7.2");
        L("<#");
        L(".SYNOPSIS");
        L($"    SharePoint リスト「{listTitle}」を作成し、{csvFileName} のデータを登録します。");
        L(".DESCRIPTION");
        L("    データ移行ツールが変換定義から自動生成したスクリプトです。");
        L($"      変換定義 : {def.Name}");
        L($"      生成日時 : {DateTime.Now:yyyy/MM/dd HH:mm:ss}");
        L($"      データ件数: {rowCount:N0} 件（{csvFileName}）");
        L("    処理の流れ:");
        L("      1. PnP.PowerShell でサイトに接続（Entra ID に登録したアプリのクライアントIDが必要）");
        L("      2. リストが無ければ作成（ユーザー設定リスト）");
        L("      3. 列が無ければ作成（内部名は英数字、表示名は日本語）");
        L("      4. CSV を New-PnPBatch でまとめて登録（失敗したバッチは failed_rows_*.csv に記録）");
        L("    途中で止まったときは -StartRow で続きから再開できます。");
        L(".EXAMPLE");
        L("    ./import-sharepoint.ps1                    # 列を作ってから全件登録");
        L(".EXAMPLE");
        L("    ./import-sharepoint.ps1 -SchemaOnly        # リストと列だけ作る");
        L(".EXAMPLE");
        L("    ./import-sharepoint.ps1 -SkipSchema -StartRow 5001   # 5001件目から再開");
        L("#>");
        L("[CmdletBinding()]");
        L("param(");
        L($"    [string]$SiteUrl = {Ps(o.SharePointSiteUrl)},");
        L($"    [string]$ClientId = {Ps(o.SharePointClientId)},");
        L($"    [string]$ListTitle = {Ps(listTitle)},");
        L($"    [string]$ListUrl = {Ps(listUrl)},");
        L($"    [string]$CsvPath = (Join-Path $PSScriptRoot {Ps(csvFileName)}),");
        L("    [ValidateRange(1, 1000)][int]$BatchSize = 100,");
        L("    [long]$StartRow = 1,");
        L("    [long]$EndRow = 0,");
        L("    [switch]$SchemaOnly,");
        L("    [switch]$SkipSchema,");
        L("    [switch]$NoBatch,");
        L("    [switch]$DeviceLogin");
        L(")");
        L();
        L("Set-StrictMode -Version Latest");
        L("$ErrorActionPreference = 'Stop'");
        L("$inv = [Globalization.CultureInfo]::InvariantCulture");
        L();
        L("# 列の定義（Name=内部名 / Display=表示名 / Kind=種類）。ツールの変換定義から生成。必要なら手で直してかまいません。");
        L("$Columns = @(");
        foreach (var c in cols.Where(c => !c.IsPrimary))
        {
            L($"    [pscustomobject]@{{ Name = {Ps(c.ApiName)}; Display = {Ps(c.DisplayName)}; Kind = {Ps(c.Kind.ToString())}; MaxLength = {c.MaxLength}; Decimals = {c.Decimals}; Required = ${(c.Required ? "true" : "false")}; Choices = @({string.Join(", ", c.Choices.Select(Ps))}) }}");
        }
        L(")");
        var title = cols.First(c => c.IsPrimary);
        L($"# CSV の {title.ApiName}（{title.DisplayName}）を Title 列に入れます");
        L($"$TitleSource = {Ps(title.ApiName)}");
        L($"$TitleDisplay = {Ps(title.DisplayName)}");
        L();
        L(""""
            function ConvertTo-XmlText([string]$s) { [Security.SecurityElement]::Escape($s) }

            # 列を作る CAML。表示名をいったん内部名（英数字）にして作り、あとで日本語の表示名に変える。
            # （日本語の表示名で作ると内部名が _x30a2_ のような形式になり、スクリプトや Power Automate から扱いにくいため）
            function New-FieldXml($c) {
                $req = if ($c.Required) { 'TRUE' } else { 'FALSE' }
                $common = "Name=""$($c.Name)"" StaticName=""$($c.Name)"" DisplayName=""$($c.Name)"" Required=""$req"""
                switch ($c.Kind) {
                    'Text'          { "<Field Type=""Text"" $common MaxLength=""$($c.MaxLength)"" />" }
                    'MultiLineText' { "<Field Type=""Note"" $common NumLines=""6"" RichText=""FALSE"" />" }
                    'WholeNumber'   { "<Field Type=""Number"" $common Decimals=""0"" />" }
                    'Decimal'       { "<Field Type=""Number"" $common Decimals=""$($c.Decimals)"" />" }
                    'DateOnly'      { "<Field Type=""DateTime"" $common Format=""DateOnly"" />" }
                    'DateTime'      { "<Field Type=""DateTime"" $common Format=""DateTime"" />" }
                    'Boolean'       { "<Field Type=""Boolean"" $common><Default>0</Default></Field>" }
                    'Choice'        {
                        $opts = ($c.Choices | ForEach-Object { "<CHOICE>$(ConvertTo-XmlText $_)</CHOICE>" }) -join ''
                        "<Field Type=""Choice"" $common Format=""Dropdown"" FillInChoice=""FALSE""><CHOICES>$opts</CHOICES></Field>"
                    }
                    default { throw "未対応の列の種類です: $($c.Kind)" }
                }
            }

            # CSV の文字列を列の種類に合わせた値にする（空は $null）
            function ConvertTo-ItemValue($c, [string]$v) {
                if ([string]::IsNullOrEmpty($v)) { return $null }
                switch ($c.Kind) {
                    'WholeNumber' { return $v }   # 数値はサイトの地域設定の書式で渡す（日本語サイトは . が小数点）
                    'Decimal'     { return $v }
                    'DateOnly'    { return [datetime]::ParseExact($v, 'yyyy-MM-dd', $inv) }
                    'DateTime'    { return [datetime]::ParseExact($v, 'yyyy-MM-ddTHH:mm:ss', $inv) }
                    'Boolean'     { return ($v -eq 'true') }
                    default       { return $v }
                }
            }

            # ---------------------------------------------------------------- 1. 接続
            if (-not (Get-Module -ListAvailable -Name PnP.PowerShell)) {
                throw 'PnP.PowerShell がありません。Install-Module PnP.PowerShell -Scope CurrentUser を実行してください。'
            }
            Import-Module PnP.PowerShell
            if ([string]::IsNullOrWhiteSpace($SiteUrl)) { throw '-SiteUrl（例: https://contoso.sharepoint.com/sites/xxx）を指定してください。' }
            if ([string]::IsNullOrWhiteSpace($ClientId) -and -not $env:ENTRAID_APP_ID -and -not $env:ENTRAID_CLIENT_ID) {
                throw '-ClientId（Entra ID に登録した PnP 用アプリのクライアントID）を指定してください。Register-PnPEntraIDApp で作成できます。'
            }
            $connectArgs = @{ Url = $SiteUrl }
            if ($ClientId) { $connectArgs.ClientId = $ClientId }
            if ($DeviceLogin) { $connectArgs.DeviceLogin = $true } else { $connectArgs.Interactive = $true }
            Connect-PnPOnline @connectArgs
            Write-Host "接続しました: $SiteUrl"

            # ---------------------------------------------------------------- 2-3. リストと列
            if (-not $SkipSchema) {
                $list = Get-PnPList -Identity $ListTitle
                if (-not $list) {
                    Write-Host "リストを作成します: $ListTitle"
                    $list = New-PnPList -Title $ListTitle -Template GenericList -Url $ListUrl
                }
                # Title 列は必須を外し、表示名を移行元の項目名にする
                Set-PnPField -List $ListTitle -Identity 'Title' -Values @{ Required = $false; Title = $TitleDisplay } | Out-Null

                foreach ($c in $Columns) {
                    $existing = Get-PnPField -List $ListTitle -Identity $c.Name -ErrorAction SilentlyContinue
                    if ($existing) {
                        Write-Host "  列あり  : $($c.Display)（$($c.Name)）"
                        continue
                    }
                    Add-PnPFieldFromXml -List $ListTitle -FieldXml (New-FieldXml $c) | Out-Null
                    Set-PnPField -List $ListTitle -Identity $c.Name -Values @{ Title = $c.Display } | Out-Null
                    Write-Host "  列を作成: $($c.Display)（$($c.Name) / $($c.Kind)）"
                }

                # 既定のビューに全列を表示する
                $view = Get-PnPView -List $ListTitle | Where-Object { $_.DefaultView } | Select-Object -First 1
                if ($view) {
                    Set-PnPView -List $ListTitle -Identity $view.Id -Fields (@('LinkTitle') + @($Columns | ForEach-Object Name)) | Out-Null
                }
            }
            if ($SchemaOnly) { Write-Host 'リストと列を作成しました（-SchemaOnly のためデータは登録していません）。'; return }

            # ---------------------------------------------------------------- 4. データ登録
            if (-not (Test-Path -LiteralPath $CsvPath)) { throw "CSV が見つかりません: $CsvPath" }
            $rows = Import-Csv -LiteralPath $CsvPath -Encoding utf8
            $total = @($rows).Count
            $last = if ($EndRow -gt 0) { [Math]::Min($EndRow, $total) } else { $total }
            $failLog = Join-Path $PSScriptRoot ("failed_rows_{0:yyyyMMdd_HHmmss}.csv" -f (Get-Date))
            $failures = [System.Collections.Generic.List[object]]::new()
            $ok = 0
            Write-Host "登録します: $StartRow ～ $last 件目（全 $total 件）"

            function New-ItemValues($row) {
                $values = @{}
                $t = $row.$TitleSource
                if (-not [string]::IsNullOrEmpty($t)) { $values['Title'] = $t }
                foreach ($c in $Columns) {
                    $v = ConvertTo-ItemValue $c $row.($c.Name)
                    if ($null -ne $v) { $values[$c.Name] = $v }
                }
                return $values
            }

            for ($from = $StartRow; $from -le $last; $from += $BatchSize) {
                $to = [Math]::Min($from + $BatchSize - 1, $last)
                if ($NoBatch) {
                    for ($i = $from; $i -le $to; $i++) {
                        try {
                            Add-PnPListItem -List $ListTitle -Values (New-ItemValues $rows[$i - 1]) | Out-Null
                            $ok++
                        } catch {
                            $failures.Add([pscustomobject]@{ Row = $i; Message = $_.Exception.Message })
                        }
                    }
                } else {
                    $batch = New-PnPBatch
                    for ($i = $from; $i -le $to; $i++) {
                        Add-PnPListItem -List $ListTitle -Values (New-ItemValues $rows[$i - 1]) -Batch $batch
                    }
                    try {
                        Invoke-PnPBatch -Batch $batch
                        $ok += ($to - $from + 1)
                    } catch {
                        # バッチの一部は登録済みの場合がある。-NoBatch で範囲を再実行すると1件ずつ原因を確認できる
                        $failures.Add([pscustomobject]@{ Row = "$from-$to"; Message = $_.Exception.Message })
                    }
                }
                Write-Progress -Activity "SharePoint へ登録中: $ListTitle" -Status "$to / $last 件" -PercentComplete ([int](100 * $to / [Math]::Max(1, $last)))
            }
            Write-Progress -Activity "SharePoint へ登録中: $ListTitle" -Completed

            if ($failures.Count -gt 0) {
                $failures | Export-Csv -LiteralPath $failLog -Encoding utf8BOM -NoTypeInformation
                Write-Warning "失敗が $($failures.Count) 件（バッチ）ありました: $failLog"
            }
            Write-Host "完了: 成功 $ok 件 / 対象 $([Math]::Max(0, $last - $StartRow + 1)) 件"
            """");

        return
        [
            new("import-sharepoint.ps1", script.ToString(), "リスト・列の作成とデータ登録を行う PowerShell スクリプト（PnP.PowerShell）"),
            new("columns.csv", ColumnsCsv(cols, dataverse: false), "作成する列の一覧（確認用）"),
            new("取込手順.html", GuideHtml(def, cols, csvFileName, rowCount, dataverse: false), "実行手順書"),
        ];
    }

    // ================================================================ Dataverse

    public static List<GeneratedFile> Dataverse(MappingDefinition def, IReadOnlyList<PpColumn> cols, string csvFileName, long rowCount)
    {
        var o = def.Output;
        var prefix = SanitizePrefix(o.DataversePrefix);
        var display = string.IsNullOrWhiteSpace(o.TargetTable) ? def.Name : o.TargetTable;
        var tableApi = UrlSafe(display, def).ToLowerInvariant();
        var tableSchema = $"{prefix}_{tableApi}";
        var script = new StringBuilder();
        var nl = "\r\n";
        void L(string s = "") => script.Append(s).Append(nl);

        L("#Requires -Version 7.4");
        L("<#");
        L(".SYNOPSIS");
        L($"    Dataverse テーブル「{display}」（{tableSchema}）を作成し、{csvFileName} のデータを登録します。");
        L(".DESCRIPTION");
        L("    データ移行ツールが変換定義から自動生成したスクリプトです。");
        L($"      変換定義 : {def.Name}");
        L($"      生成日時 : {DateTime.Now:yyyy/MM/dd HH:mm:ss}");
        L($"      データ件数: {rowCount:N0} 件（{csvFileName}）");
        L("    処理の流れ:");
        L("      1. Az.Accounts（Get-AzAccessToken）で環境 URL 向けのトークンを取得（-AccessToken 指定時は省略）");
        L("      2. テーブルが無ければ EntityDefinitions に POST して作成（主列付き）");
        L("      3. 列が無ければ Attributes に POST して作成し、PublishXml で公開");
        L("      4. CSV を $batch（1回あたり -BatchSize 件、上限1000）で登録。失敗した行は failed_rows_*.csv に記録");
        L("    429（サービス保護の制限）が返ったときは Retry-After の秒数だけ待って再送します。");
        L(".EXAMPLE");
        L("    ./import-dataverse.ps1");
        L(".EXAMPLE");
        L("    ./import-dataverse.ps1 -SchemaOnly");
        L(".EXAMPLE");
        L("    ./import-dataverse.ps1 -SkipSchema -StartRow 20001");
        L("#>");
        L("[CmdletBinding()]");
        L("param(");
        L($"    [string]$EnvironmentUrl = {Ps(o.DataverseUrl)},");
        L($"    [string]$CsvPath = (Join-Path $PSScriptRoot {Ps(csvFileName)}),");
        L($"    [string]$SolutionUniqueName = {Ps(o.DataverseSolution)},");
        L($"    [int]$LanguageCode = {o.DataverseLanguageCode},");
        L($"    [ValidateRange(1, 1000)][int]$BatchSize = {Math.Clamp(o.DataverseBatchSize, 1, 1000)},");
        L("    [long]$StartRow = 1,");
        L("    [long]$EndRow = 0,");
        L("    [int]$ChoiceValueBase = 100000000,");
        L("    [switch]$SchemaOnly,");
        L("    [switch]$SkipSchema,");
        L("    [string]$AccessToken");
        L(")");
        L();
        L("Set-StrictMode -Version Latest");
        L("$ErrorActionPreference = 'Stop'");
        L();
        L($"$TableSchemaName = {Ps(tableSchema)}");
        L($"$TableLogicalName = {Ps(tableSchema.ToLowerInvariant())}");
        L($"$TableDisplayName = {Ps(display)}");
        var primary = cols.First(c => c.IsPrimary);
        L($"# 主列（プライマリ名）: CSV の {primary.ApiName}（{primary.DisplayName}）");
        L($"$Primary = [pscustomobject]@{{ Csv = {Ps(primary.ApiName)}; Schema = {Ps($"{prefix}_{primary.ApiName}")}; Display = {Ps(primary.DisplayName)}; MaxLength = {Math.Clamp(primary.MaxLength, 1, PowerPlatformPlan.DataverseTextMax)}; Required = ${(primary.Required ? "true" : "false")} }}");
        L("# 列の定義（Csv=CSVの列名 / Schema=スキーマ名 / Kind=種類）");
        L("$Columns = @(");
        foreach (var c in cols.Where(c => !c.IsPrimary))
        {
            L($"    [pscustomobject]@{{ Csv = {Ps(c.ApiName)}; Schema = {Ps($"{prefix}_{c.ApiName}")}; Display = {Ps(c.DisplayName)}; Kind = {Ps(c.Kind.ToString())}; MaxLength = {c.MaxLength}; Decimals = {c.Decimals}; Required = ${(c.Required ? "true" : "false")}; Choices = @({string.Join(", ", c.Choices.Select(Ps))}) }}");
        }
        L(")");
        L();
        L(DataverseBody);
        return
        [
            new("import-dataverse.ps1", script.ToString(), "テーブル・列の作成とデータ登録を行う PowerShell スクリプト（Dataverse Web API）"),
            new("columns.csv", ColumnsCsv(cols, dataverse: true, prefix), "作成する列の一覧（確認用）"),
            new("取込手順.html", GuideHtml(def, cols, csvFileName, rowCount, dataverse: true, prefix, tableSchema), "実行手順書"),
        ];
    }

    private const string DataverseBody = """
        if ([string]::IsNullOrWhiteSpace($EnvironmentUrl)) { throw '-EnvironmentUrl（例: https://contoso.crm7.dynamics.com/）を指定してください。' }
        if (-not $EnvironmentUrl.EndsWith('/')) { $EnvironmentUrl += '/' }
        $BaseUri = $EnvironmentUrl + 'api/data/v9.2/'
        $inv = [Globalization.CultureInfo]::InvariantCulture

        # ---------------------------------------------------------------- 1. トークン
        if (-not $AccessToken) {
            if (-not (Get-Module -ListAvailable -Name Az.Accounts)) {
                throw 'Az.Accounts がありません。Install-Module Az.Accounts -Scope CurrentUser を実行するか、-AccessToken を指定してください。'
            }
            Import-Module Az.Accounts
            if (-not (Get-AzContext)) { Connect-AzAccount | Out-Null }
            $secure = (Get-AzAccessToken -ResourceUrl $EnvironmentUrl -AsSecureString).Token
            $AccessToken = ConvertFrom-SecureString -SecureString $secure -AsPlainText
        }
        $Headers = @{
            'Authorization'    = "Bearer $AccessToken"
            'Accept'           = 'application/json'
            'OData-MaxVersion' = '4.0'
            'OData-Version'    = '4.0'
        }
        if ($SolutionUniqueName) { $Headers['MSCRM.SolutionUniqueName'] = $SolutionUniqueName }

        # 429（サービス保護の制限）は Retry-After だけ待って再送。それ以外の 4xx/5xx は例外にする
        function Invoke-Dv {
            param([string]$Method, [string]$Path, $Body, [string]$ContentType = 'application/json; charset=utf-8', [hashtable]$ExtraHeaders, [switch]$AllowNotFound)
            $uri = if ($Path -match '^https?://') { $Path } else { $BaseUri + $Path }
            $h = $Headers.Clone()
            if ($ExtraHeaders) { foreach ($k in $ExtraHeaders.Keys) { $h[$k] = $ExtraHeaders[$k] } }
            $bytes = $null
            if ($null -ne $Body) {
                $text = if ($Body -is [string]) { $Body } else { $Body | ConvertTo-Json -Depth 20 -Compress }
                $bytes = [Text.Encoding]::UTF8.GetBytes($text)
            }
            for ($attempt = 1; $attempt -le 8; $attempt++) {
                $req = @{ Method = $Method; Uri = $uri; Headers = $h; SkipHttpErrorCheck = $true }
                if ($null -ne $bytes) { $req.Body = $bytes; $req.ContentType = $ContentType }
                $r = Invoke-WebRequest @req
                $content = if ($r.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($r.Content) } else { [string]$r.Content }
                if ($r.StatusCode -eq 429 -or $r.StatusCode -eq 503) {
                    $wait = 5
                    if ($r.Headers['Retry-After']) { $wait = [int]([string]$r.Headers['Retry-After']) }
                    Write-Warning "制限に達したため $wait 秒待って再送します（$attempt 回目）"
                    Start-Sleep -Seconds $wait
                    continue
                }
                if ($AllowNotFound -and $r.StatusCode -eq 404) { return $null }
                if ($r.StatusCode -ge 400) { throw "Dataverse がエラーを返しました（$($r.StatusCode)）: $Method $uri`n$content" }
                return [pscustomobject]@{ StatusCode = $r.StatusCode; Content = $content; Headers = $r.Headers }
            }
            throw "再送の上限に達しました: $Method $uri"
        }

        function New-Label([string]$text) {
            [ordered]@{
                '@odata.type'     = 'Microsoft.Dynamics.CRM.Label'
                'LocalizedLabels' = @([ordered]@{ '@odata.type' = 'Microsoft.Dynamics.CRM.LocalizedLabel'; 'Label' = $text; 'LanguageCode' = $LanguageCode })
            }
        }

        function New-RequiredLevel([bool]$required) {
            [ordered]@{ 'Value' = $(if ($required) { 'ApplicationRequired' } else { 'None' }); 'CanBeChanged' = $true; 'ManagedPropertyLogicalName' = 'canmodifyrequirementlevelsettings' }
        }

        # 列の種類ごとの属性メタデータ
        function New-AttributeBody($c) {
            $b = [ordered]@{}
            switch ($c.Kind) {
                'Text' {
                    $b['@odata.type'] = 'Microsoft.Dynamics.CRM.StringAttributeMetadata'
                    $b['AttributeType'] = 'String'; $b['AttributeTypeName'] = @{ Value = 'StringType' }
                    $b['MaxLength'] = $c.MaxLength; $b['FormatName'] = @{ Value = 'Text' }
                }
                'MultiLineText' {
                    $b['@odata.type'] = 'Microsoft.Dynamics.CRM.MemoAttributeMetadata'
                    $b['AttributeType'] = 'Memo'; $b['AttributeTypeName'] = @{ Value = 'MemoType' }
                    $b['Format'] = 'TextArea'; $b['MaxLength'] = $c.MaxLength
                }
                'WholeNumber' {
                    $b['@odata.type'] = 'Microsoft.Dynamics.CRM.IntegerAttributeMetadata'
                    $b['AttributeType'] = 'Integer'; $b['AttributeTypeName'] = @{ Value = 'IntegerType' }
                    $b['Format'] = 'None'; $b['MinValue'] = -2147483648; $b['MaxValue'] = 2147483647
                }
                'Decimal' {
                    $b['@odata.type'] = 'Microsoft.Dynamics.CRM.DecimalAttributeMetadata'
                    $b['AttributeType'] = 'Decimal'; $b['AttributeTypeName'] = @{ Value = 'DecimalType' }
                    $b['Precision'] = $c.Decimals; $b['MinValue'] = -100000000000; $b['MaxValue'] = 100000000000
                }
                'DateOnly' {
                    $b['@odata.type'] = 'Microsoft.Dynamics.CRM.DateTimeAttributeMetadata'
                    $b['AttributeType'] = 'DateTime'; $b['AttributeTypeName'] = @{ Value = 'DateTimeType' }
                    $b['Format'] = 'DateOnly'; $b['DateTimeBehavior'] = @{ Value = 'DateOnly' }
                }
                'DateTime' {
                    # 移行データの時刻がタイムゾーンでずれないよう「タイムゾーンに依存しない」で作る（後から変更不可）
                    $b['@odata.type'] = 'Microsoft.Dynamics.CRM.DateTimeAttributeMetadata'
                    $b['AttributeType'] = 'DateTime'; $b['AttributeTypeName'] = @{ Value = 'DateTimeType' }
                    $b['Format'] = 'DateAndTime'; $b['DateTimeBehavior'] = @{ Value = 'TimeZoneIndependent' }
                }
                'Boolean' {
                    $b['@odata.type'] = 'Microsoft.Dynamics.CRM.BooleanAttributeMetadata'
                    $b['AttributeType'] = 'Boolean'; $b['AttributeTypeName'] = @{ Value = 'BooleanType' }
                    $b['DefaultValue'] = $false
                    $b['OptionSet'] = [ordered]@{
                        '@odata.type' = 'Microsoft.Dynamics.CRM.BooleanOptionSetMetadata'
                        'TrueOption'  = [ordered]@{ 'Value' = 1; 'Label' = (New-Label 'はい') }
                        'FalseOption' = [ordered]@{ 'Value' = 0; 'Label' = (New-Label 'いいえ') }
                        'OptionSetType' = 'Boolean'
                    }
                }
                'Choice' {
                    $b['@odata.type'] = 'Microsoft.Dynamics.CRM.PicklistAttributeMetadata'
                    $b['AttributeType'] = 'Picklist'; $b['AttributeTypeName'] = @{ Value = 'PicklistType' }
                    $opts = @()
                    for ($i = 0; $i -lt $c.Choices.Count; $i++) {
                        $opts += [ordered]@{ 'Value' = $ChoiceValueBase + $i; 'Label' = (New-Label $c.Choices[$i]) }
                    }
                    $b['OptionSet'] = [ordered]@{ '@odata.type' = 'Microsoft.Dynamics.CRM.OptionSetMetadata'; 'Options' = $opts; 'IsGlobal' = $false; 'OptionSetType' = 'Picklist' }
                }
                default { throw "未対応の列の種類です: $($c.Kind)" }
            }
            $b['SchemaName'] = $c.Schema
            $b['DisplayName'] = New-Label $c.Display
            $b['RequiredLevel'] = New-RequiredLevel $c.Required
            return $b
        }

        # ---------------------------------------------------------------- 2-3. テーブルと列
        if (-not $SkipSchema) {
            $existing = Invoke-Dv GET "EntityDefinitions(LogicalName='$TableLogicalName')?`$select=LogicalName" -AllowNotFound
            if (-not $existing) {
                Write-Host "テーブルを作成します: $TableDisplayName（$TableSchemaName）"
                $primaryAttr = [ordered]@{
                    '@odata.type' = 'Microsoft.Dynamics.CRM.StringAttributeMetadata'
                    'AttributeType' = 'String'; 'AttributeTypeName' = @{ Value = 'StringType' }
                    'SchemaName' = $Primary.Schema; 'IsPrimaryName' = $true
                    'MaxLength' = $Primary.MaxLength; 'FormatName' = @{ Value = 'Text' }
                    'RequiredLevel' = (New-RequiredLevel $Primary.Required)
                    'DisplayName' = (New-Label $Primary.Display)
                }
                $entity = [ordered]@{
                    '@odata.type' = 'Microsoft.Dynamics.CRM.EntityMetadata'
                    'SchemaName' = $TableSchemaName
                    'DisplayName' = (New-Label $TableDisplayName)
                    'DisplayCollectionName' = (New-Label $TableDisplayName)
                    'Description' = (New-Label 'データ移行ツールで作成')
                    'HasActivities' = $false; 'HasNotes' = $false; 'IsActivity' = $false
                    'OwnershipType' = 'UserOwned'
                    'Attributes' = @($primaryAttr)
                }
                Invoke-Dv POST 'EntityDefinitions' $entity | Out-Null
            } else {
                Write-Host "テーブルあり: $TableSchemaName"
            }

            foreach ($c in $Columns) {
                $logical = $c.Schema.ToLowerInvariant()
                $a = Invoke-Dv GET "EntityDefinitions(LogicalName='$TableLogicalName')/Attributes(LogicalName='$logical')?`$select=LogicalName" -AllowNotFound
                if ($a) { Write-Host "  列あり  : $($c.Display)（$logical）"; continue }
                Invoke-Dv POST "EntityDefinitions(LogicalName='$TableLogicalName')/Attributes" (New-AttributeBody $c) | Out-Null
                Write-Host "  列を作成: $($c.Display)（$logical / $($c.Kind)）"
            }

            $xml = "<importexportxml><entities><entity>$TableLogicalName</entity></entities></importexportxml>"
            Invoke-Dv POST 'PublishXml' @{ ParameterXml = $xml } | Out-Null
            Write-Host '公開しました（PublishXml）。'
        }
        if ($SchemaOnly) { Write-Host 'テーブルと列を作成しました（-SchemaOnly のためデータは登録していません）。'; return }

        # ---------------------------------------------------------------- 4. データ登録
        $meta = Invoke-Dv GET "EntityDefinitions(LogicalName='$TableLogicalName')?`$select=EntitySetName"
        $EntitySetName = ($meta.Content | ConvertFrom-Json).EntitySetName
        Write-Host "エンティティセット名: $EntitySetName"

        # 選択肢の表示名 → 値
        $ChoiceMaps = @{}
        foreach ($c in $Columns | Where-Object Kind -eq 'Choice') {
            $logical = $c.Schema.ToLowerInvariant()
            $r = Invoke-Dv GET "EntityDefinitions(LogicalName='$TableLogicalName')/Attributes(LogicalName='$logical')/Microsoft.Dynamics.CRM.PicklistAttributeMetadata?`$select=LogicalName&`$expand=OptionSet(`$select=Options)"
            $map = @{}
            foreach ($opt in ($r.Content | ConvertFrom-Json).OptionSet.Options) {
                foreach ($lbl in $opt.Label.LocalizedLabels) { $map[$lbl.Label] = [int]$opt.Value }
            }
            $ChoiceMaps[$c.Csv] = $map
        }

        function ConvertTo-Record($row) {
            $rec = [ordered]@{}
            $p = $row.($Primary.Csv)
            if (-not [string]::IsNullOrEmpty($p)) { $rec[$Primary.Schema.ToLowerInvariant()] = $p }
            foreach ($c in $Columns) {
                $v = $row.($c.Csv)
                if ([string]::IsNullOrEmpty($v)) { continue }
                $key = $c.Schema.ToLowerInvariant()
                switch ($c.Kind) {
                    'WholeNumber' { $rec[$key] = [long]::Parse($v, $inv) }
                    'Decimal'     { $rec[$key] = [decimal]::Parse($v, $inv) }
                    'DateOnly'    { $rec[$key] = $v }
                    'DateTime'    { $rec[$key] = $v + 'Z' }
                    'Boolean'     { $rec[$key] = ($v -eq 'true') }
                    'Choice'      {
                        if (-not $ChoiceMaps[$c.Csv].ContainsKey($v)) { throw "選択肢「$($c.Display)」に無い値です: $v" }
                        $rec[$key] = $ChoiceMaps[$c.Csv][$v]
                    }
                    default       { $rec[$key] = $v }
                }
            }
            return $rec
        }

        if (-not (Test-Path -LiteralPath $CsvPath)) { throw "CSV が見つかりません: $CsvPath" }
        $rows = Import-Csv -LiteralPath $CsvPath -Encoding utf8
        $total = @($rows).Count
        $last = if ($EndRow -gt 0) { [Math]::Min($EndRow, $total) } else { $total }
        $failLog = Join-Path $PSScriptRoot ("failed_rows_{0:yyyyMMdd_HHmmss}.csv" -f (Get-Date))
        $failures = [System.Collections.Generic.List[object]]::new()
        $ok = 0
        Write-Host "登録します: $StartRow ～ $last 件目（全 $total 件）"

        for ($from = $StartRow; $from -le $last; $from += $BatchSize) {
            $to = [Math]::Min($from + $BatchSize - 1, $last)
            $boundary = 'batch_' + [guid]::NewGuid().ToString('N')
            $sb = [Text.StringBuilder]::new()
            $sent = [System.Collections.Generic.List[long]]::new()
            for ($i = $from; $i -le $to; $i++) {
                try { $json = (ConvertTo-Record $rows[$i - 1]) | ConvertTo-Json -Depth 5 -Compress }
                catch { $failures.Add([pscustomobject]@{ Row = $i; Status = ''; Message = $_.Exception.Message }); continue }
                [void]$sb.Append("--$boundary`r`n")
                [void]$sb.Append("Content-Type: application/http`r`n")
                [void]$sb.Append("Content-Transfer-Encoding: binary`r`n`r`n")
                [void]$sb.Append("POST $BaseUri$EntitySetName HTTP/1.1`r`n")
                [void]$sb.Append("Content-Type: application/json; type=entry`r`n`r`n")
                [void]$sb.Append("$json`r`n")
                $sent.Add($i)
            }
            if ($sent.Count -gt 0) {
                [void]$sb.Append("--$boundary--`r`n")
                $r = Invoke-Dv POST '$batch' $sb.ToString() -ContentType "multipart/mixed; boundary=$boundary" -ExtraHeaders @{ 'Prefer' = 'odata.continue-on-error' }
                # 応答は要求と同じ順に並ぶ。ステータス行を順に拾って行番号と対応づける
                $statuses = [regex]::Matches($r.Content, 'HTTP/1\.1 (\d{3})[^\r\n]*')
                for ($k = 0; $k -lt $sent.Count; $k++) {
                    if ($k -ge $statuses.Count) { $failures.Add([pscustomobject]@{ Row = $sent[$k]; Status = ''; Message = '応答がありません' }); continue }
                    $code = [int]$statuses[$k].Groups[1].Value
                    if ($code -lt 300) { $ok++; continue }
                    $tail = $r.Content.Substring($statuses[$k].Index)
                    $msg = if ($tail -match '"message"\s*:\s*"((?:[^"\\]|\\.)*)"') { $Matches[1] } else { $statuses[$k].Value }
                    $failures.Add([pscustomobject]@{ Row = $sent[$k]; Status = $code; Message = $msg })
                }
            }
            Write-Progress -Activity "Dataverse へ登録中: $TableDisplayName" -Status "$to / $last 件（失敗 $($failures.Count)）" -PercentComplete ([int](100 * $to / [Math]::Max(1, $last)))
        }
        Write-Progress -Activity "Dataverse へ登録中: $TableDisplayName" -Completed

        if ($failures.Count -gt 0) {
            $failures | Export-Csv -LiteralPath $failLog -Encoding utf8BOM -NoTypeInformation
            Write-Warning "失敗が $($failures.Count) 件ありました: $failLog"
        }
        Write-Host "完了: 成功 $ok 件 / 失敗 $($failures.Count) 件 / 対象 $([Math]::Max(0, $last - $StartRow + 1)) 件"
        """;

    // ================================================================ 共通

    /// <summary>PowerShell の単一引用符文字列。' と ‘’‚‛（PowerShell が引用符とみなす文字）を二重にする。</summary>
    public static string Ps(string? s)
    {
        s ??= "";
        var sb = new StringBuilder("'");
        foreach (var c in s)
        {
            if (c is '\'' or '‘' or '’' or '‚' or '‛') sb.Append(c);
            sb.Append(c);
        }
        return sb.Append('\'').ToString();
    }

    internal static string SanitizePrefix(string p)
    {
        var s = new string((p ?? "").Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
        if (s.Length < 2) s = "new";
        if (char.IsAsciiDigit(s[0])) s = "p" + s;
        return s.Length > 8 ? s[..8] : s;
    }

    /// <summary>リスト URL・テーブル名に使う英数字の名前。日本語なら "migrated" + 定義名のハッシュ。</summary>
    internal static string UrlSafe(string name, MappingDefinition def)
    {
        var a = MappingFactory.ToAscii(def.Output.TargetApiName);
        if (a.Length == 0) a = MappingFactory.ToAscii(name);
        if (a.Length == 0) a = MappingFactory.ToAscii(def.Output.TargetTable);
        if (a.Length == 0) a = "migrated" + (uint)ColumnHash(def.Name) % 100000;
        return a.Replace("_", "");
    }

    private static int ColumnHash(string s)
    {
        unchecked
        {
            int h = 17;
            foreach (var c in s) h = h * 31 + c;
            return h & 0x7FFFFFFF;
        }
    }

    private static string ColumnsCsv(IReadOnlyList<PpColumn> cols, bool dataverse, string prefix = "")
    {
        var sb = new StringBuilder();
        sb.Append("\"表示名\",\"内部名\",\"CSVの列名\",\"種類\",\"最大長\",\"小数桁\",\"必須\",\"主列/タイトル\",\"選択肢\",\"注意\"\r\n");
        foreach (var c in cols)
        {
            var internalName = dataverse ? $"{prefix}_{c.ApiName}".ToLowerInvariant() : (c.IsPrimary ? "Title" : c.ApiName);
            var vals = new[]
            {
                c.DisplayName, internalName, c.ApiName, c.KindLabel, c.MaxLength > 0 ? c.MaxLength.ToString(CultureInfo.InvariantCulture) : "",
                c.Kind == PpColumnKind.Decimal ? c.Decimals.ToString(CultureInfo.InvariantCulture) : "", c.Required ? "○" : "", c.IsPrimary ? "○" : "",
                string.Join(" | ", c.Choices), string.Join(" / ", c.Warnings),
            };
            sb.Append(string.Join(",", vals.Select(v => "\"" + v.Replace("\"", "\"\"") + "\""))).Append("\r\n");
        }
        return sb.ToString();
    }

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

    private static string GuideHtml(MappingDefinition def, IReadOnlyList<PpColumn> cols, string csv, long rows, bool dataverse, string prefix = "", string tableSchema = "")
    {
        var o = def.Output;
        var target = string.IsNullOrWhiteSpace(o.TargetTable) ? def.Name : o.TargetTable;
        var sb = new StringBuilder();
        sb.Append($$"""
            <!DOCTYPE html>
            <html lang="ja"><head><meta charset="utf-8"><title>{{H(target)}} 取込手順</title>
            <style>
            body{font-family:"Yu Gothic UI","Meiryo",sans-serif;margin:24px auto;max-width:980px;line-height:1.7;color:#1f2328;padding:0 16px}
            h1{font-size:22px;border-bottom:3px solid #0f6cbd;padding-bottom:6px}h2{font-size:17px;margin-top:28px;border-left:5px solid #0f6cbd;padding-left:8px}
            table{border-collapse:collapse;width:100%;font-size:13px}th,td{border:1px solid #c8ccd0;padding:4px 8px;vertical-align:top}th{background:#eef3f8}
            code,pre{font-family:Consolas,monospace;background:#f3f5f7}pre{padding:10px;overflow-x:auto;border:1px solid #d0d7de}
            .warn{background:#fff8e1;border:1px solid #f0c36d;padding:8px 12px}.meta td:first-child{width:180px;background:#f6f8fa}
            </style></head><body>
            <h1>{{H(target)}} を {{(dataverse ? "Dataverse" : "SharePoint リスト")}} に取り込む手順</h1>
            <table class="meta">
            <tr><td>変換定義</td><td>{{H(def.Name)}}</td></tr>
            <tr><td>データファイル</td><td><code>{{H(csv)}}</code>（UTF-8 BOM 付き・{{rows:N0}} 件・1行目は内部名）</td></tr>
            <tr><td>スクリプト</td><td><code>{{(dataverse ? "import-dataverse.ps1" : "import-sharepoint.ps1")}}</code>（PowerShell 7 で実行）</td></tr>
            <tr><td>生成日時</td><td>{{DateTime.Now:yyyy/MM/dd HH:mm}}</td></tr>
            </table>
            """);
        if (dataverse)
        {
            sb.Append($$"""
                <h2>1. 事前準備</h2>
                <ol>
                <li>PowerShell 7.4 以降を用意します（<a href="https://learn.microsoft.com/ja-jp/powershell/scripting/install/installing-powershell-on-windows" target="_blank" rel="noopener">インストール方法</a>）。</li>
                <li>Az.Accounts モジュールを入れます：<pre>Install-Module Az.Accounts -Scope CurrentUser</pre></li>
                <li>実行するアカウントに、対象環境でテーブルを作成できるセキュリティロール（システム カスタマイザーなど）があることを確認します。</li>
                <li>環境 URL（例 <code>https://contoso.crm7.dynamics.com/</code>）を Power Platform 管理センターで確認します。</li>
                <li>テーブル・列は発行者プレフィックス <code>{{H(prefix)}}_</code> で作成されます（テーブル: <code>{{H(tableSchema)}}</code>）。ソリューションの発行者と合わせる場合は変換定義の設定を変えて作り直してください。</li>
                </ol>
                <h2>2. 実行</h2>
                <pre>cd "（このフォルダー）"
                pwsh ./import-dataverse.ps1 -EnvironmentUrl {{H(string.IsNullOrEmpty(o.DataverseUrl) ? "https://contoso.crm7.dynamics.com/" : o.DataverseUrl)}}{{(string.IsNullOrEmpty(o.DataverseSolution) ? "" : " -SolutionUniqueName " + H(o.DataverseSolution))}}</pre>
                <p>サインイン画面が出たら、対象環境の権限を持つアカウントでサインインします。スクリプトは次の順に処理します。</p>
                <ol>
                <li>テーブルが無ければ作成（主列: {{H(cols.First(c => c.IsPrimary).DisplayName)}}）。</li>
                <li>列が無ければ作成し、PublishXml で公開。すでにある列はそのまま使います。</li>
                <li>CSV を $batch（1回 {{Math.Clamp(o.DataverseBatchSize, 1, 1000)}} 件・上限 1,000 件）で登録。<code>Prefer: odata.continue-on-error</code> を付けているので、失敗した行があっても残りは登録されます。</li>
                </ol>
                <h2>3. よく使うオプション</h2>
                <table><tr><th>オプション</th><th>用途</th></tr>
                <tr><td><code>-SchemaOnly</code></td><td>テーブルと列だけ作る（先に画面でビューやフォームを整えたいとき）</td></tr>
                <tr><td><code>-SkipSchema</code></td><td>作成済みのテーブルにデータだけ登録する</td></tr>
                <tr><td><code>-StartRow n -EndRow m</code></td><td>n 件目から m 件目だけ登録する（途中で止まったときの再開、失敗行の再投入）</td></tr>
                <tr><td><code>-LanguageCode 1033</code></td><td>環境の基本言語が日本語でない場合（表示名のラベルを基本言語で作る）</td></tr>
                <tr><td><code>-AccessToken xxx</code></td><td>別の方法で取得したトークンを使う（Az.Accounts を使わない）</td></tr>
                </table>
                <h2>4. 結果の確認</h2>
                <ul>
                <li>失敗した行は <code>failed_rows_日時.csv</code>（行番号・HTTP ステータス・メッセージ）に出ます。原因を直して <code>-SkipSchema -StartRow n -EndRow n</code> で再投入してください。</li>
                <li>登録件数は Power Apps（make.powerapps.com）の テーブル → {{H(target)}} で確認できます。移行ツールの出力履歴に記録された件数（{{rows:N0}} 件）と照合してください。</li>
                <li>日時の列は「タイムゾーンに依存しない」で作成します（移行元の時刻をそのまま保持するため。作成後は変更できません）。</li>
                </ul>
                """);
        }
        else
        {
            sb.Append($$"""
                <h2>1. 事前準備</h2>
                <ol>
                <li>PowerShell 7.2 以降を用意します。</li>
                <li>PnP.PowerShell を入れます：<pre>Install-Module PnP.PowerShell -Scope CurrentUser</pre></li>
                <li>PnP.PowerShell は 2024年9月以降、自分のテナントに登録した Entra ID アプリのクライアントIDが必要です。未登録なら管理者が <code>Register-PnPEntraIDApp</code> で作成します（<a href="https://pnp.github.io/powershell/cmdlets/Connect-PnPOnline.html" target="_blank" rel="noopener">Connect-PnPOnline の説明</a>）。</li>
                <li>取込先サイトでリストを作成できる権限（サイトの所有者・編集者）があることを確認します。</li>
                </ol>
                <h2>2. 実行</h2>
                <pre>cd "（このフォルダー）"
                pwsh ./import-sharepoint.ps1 -SiteUrl {{H(string.IsNullOrEmpty(o.SharePointSiteUrl) ? "https://contoso.sharepoint.com/sites/xxx" : o.SharePointSiteUrl)}} -ClientId {{H(string.IsNullOrEmpty(o.SharePointClientId) ? "（アプリのクライアントID）" : o.SharePointClientId)}}</pre>
                <ol>
                <li>リスト「{{H(target)}}」が無ければ作成（ユーザー設定リスト）。</li>
                <li>Title 列の必須を外し、表示名を「{{H(cols.First(c => c.IsPrimary).DisplayName)}}」に変更。</li>
                <li>列が無ければ作成（内部名は英数字、表示名は日本語）。既定のビューに全列を表示。</li>
                <li>CSV を New-PnPBatch で {{100}} 件ずつ登録。</li>
                </ol>
                <h2>3. よく使うオプション</h2>
                <table><tr><th>オプション</th><th>用途</th></tr>
                <tr><td><code>-SchemaOnly</code></td><td>リストと列だけ作る</td></tr>
                <tr><td><code>-SkipSchema</code></td><td>作成済みのリストにデータだけ登録する</td></tr>
                <tr><td><code>-StartRow n -EndRow m</code></td><td>n 件目から m 件目だけ登録する（再開・再投入）</td></tr>
                <tr><td><code>-NoBatch</code></td><td>1件ずつ登録する（遅いが、失敗した行を1件単位で特定できる）</td></tr>
                <tr><td><code>-DeviceLogin</code></td><td>ブラウザーを開けない環境でデバイスコードでサインインする</td></tr>
                </table>
                <h2>4. 結果の確認と注意</h2>
                <ul>
                <li>失敗したバッチは <code>failed_rows_日時.csv</code> に範囲（例 <code>101-200</code>）で出ます。バッチの一部が登録済みのことがあるので、リストで件数を確かめてから <code>-SkipSchema -NoBatch -StartRow 101 -EndRow 200</code> で原因を確認してください。</li>
                <li>5,000 件を超えるリストはビューのしきい値（5,000）の影響を受けます。インデックス列の設定やビューのフィルターを検討してください（<a href="https://support.microsoft.com/ja-jp/office/manage-large-lists-and-libraries-b8588dae-9387-48c2-9248-c24122f07c59" target="_blank" rel="noopener">大きなリストとライブラリを管理する</a>）。</li>
                <li>1行テキストは 255 文字まで。それを超える項目は複数行テキストで作成しています。</li>
                <li>数値はサイトの地域設定の書式で渡します。小数点が「,」の地域のサイトでは小数の値を見直してください。</li>
                </ul>
                """);
        }

        sb.Append("<h2>作成する列</h2><table><tr><th>表示名</th><th>内部名</th><th>種類</th><th>最大長/小数桁</th><th>必須</th><th>選択肢・注意</th></tr>");
        foreach (var c in cols)
        {
            var internalName = dataverse ? $"{prefix}_{c.ApiName}".ToLowerInvariant() : (c.IsPrimary ? "Title" : c.ApiName);
            var size = c.Kind == PpColumnKind.Decimal ? $"小数{c.Decimals}桁" : c.MaxLength > 0 ? c.MaxLength.ToString("N0", CultureInfo.InvariantCulture) : "";
            var note = string.Join("<br>", new[] { c.IsPrimary ? (dataverse ? "主列" : "Title 列に登録") : "", c.Choices.Count > 0 ? "選択肢: " + H(string.Join(" / ", c.Choices.Take(30))) + (c.Choices.Count > 30 ? " …" : "") : "" }
                .Concat(c.Warnings.Select(H)).Where(s => s.Length > 0));
            sb.Append($"<tr><td>{H(c.DisplayName)}</td><td><code>{H(internalName)}</code></td><td>{H(c.KindLabel)}</td><td>{size}</td><td>{(c.Required ? "○" : "")}</td><td>{note}</td></tr>");
        }
        sb.Append("</table>");
        var warns = cols.SelectMany(c => c.Warnings.Select(w => $"{c.DisplayName}: {w}")).ToList();
        if (warns.Count > 0) sb.Append("<h2>確認が必要な点</h2><div class=\"warn\"><ul>").Append(string.Concat(warns.Select(w => $"<li>{H(w)}</li>"))).Append("</ul></div>");
        sb.Append("</body></html>");
        return sb.ToString();
    }
}
