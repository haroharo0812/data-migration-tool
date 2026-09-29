using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DataMigration.Core.Export;
using DataMigration.Core.Import;
using DataMigration.Core.Mapping;
using DataMigration.Core.Samples;
using DataMigration.Core.Text;

namespace DataMigration.Tests;

public class PowerPlatformPlanTests
{
    private static MappingDefinition Def(params OutputField[] f)
    {
        var d = new MappingDefinition { Name = "t", Fields = [.. f] };
        return d;
    }

    [Fact]
    public void SharePointは255文字を超える項目を複数行テキストにする()
    {
        var d = Def(new() { Name = "名前" }, new() { Name = "備考" });
        var stats = FieldStats.Create(d);
        stats[0].Add("山田", "山田");
        stats[1].Add(new string('x', 300), null);
        var sp = PowerPlatformPlan.Build(d, stats, dataverse: false);
        Assert.True(sp[0].IsPrimary);
        Assert.Equal(PpColumnKind.MultiLineText, sp[1].Kind);
        var dv = PowerPlatformPlan.Build(d, stats, dataverse: true);
        Assert.Equal(PpColumnKind.Text, dv[1].Kind);
        Assert.Equal(300, dv[1].MaxLength);
    }

    [Fact]
    public void Dataverseは4000文字を超えると複数行テキスト()
    {
        var d = Def(new() { Name = "名前" }, new() { Name = "本文" });
        var stats = FieldStats.Create(d);
        stats[1].Add(new string('x', 5000), null);
        Assert.Equal(PpColumnKind.MultiLineText, PowerPlatformPlan.Build(d, stats, true)[1].Kind);
    }

    [Fact]
    public void 整数の範囲を超えるとDataverseでは小数列()
    {
        var d = Def(new() { Name = "名前" }, new() { Name = "大きい数", Type = FieldType.Integer });
        var stats = FieldStats.Create(d);
        stats[1].Add("9999999999", 9999999999L);
        var c = PowerPlatformPlan.Build(d, stats, true)[1];
        Assert.Equal(PpColumnKind.Decimal, c.Kind);
        Assert.NotEmpty(c.Warnings);
    }

    [Fact]
    public void 選択肢はコード変換表の順()
    {
        var d = Core.Samples.SampleMappings.Customers("stg.x", OutputFormat.Dataverse);
        var stats = FieldStats.Create(d);
        foreach (var v in new[] { "休眠", "一般", "代理店", "特約店" }) stats[6].Add(v, v);
        var c = PowerPlatformPlan.Build(d, stats, true)[6];
        Assert.Equal(PpColumnKind.Choice, c.Kind);
        Assert.Equal(["一般", "特約店", "代理店", "休眠"], c.Choices);
    }

    [Fact]
    public void 主列の指定()
    {
        var d = Core.Samples.SampleMappings.Customers("stg.x", OutputFormat.Dataverse);
        var plan = PowerPlatformPlan.Build(d, FieldStats.Create(d), true);
        Assert.Equal("顧客名", plan.Single(c => c.IsPrimary).DisplayName);
    }

    [Fact]
    public void 日付と真偽の列の種類()
    {
        var d = Def(new() { Name = "名前" }, new() { Name = "日", Type = FieldType.Date }, new() { Name = "時", Type = FieldType.DateTime }, new() { Name = "有効", Type = FieldType.Boolean });
        var p = PowerPlatformPlan.Build(d, FieldStats.Create(d), false);
        Assert.Equal([PpColumnKind.Text, PpColumnKind.DateOnly, PpColumnKind.DateTime, PpColumnKind.Boolean], p.Select(c => c.Kind));
    }

    [Theory]
    [InlineData("abc", "'abc'")]
    [InlineData("O'Brien", "'O''Brien'")]
    [InlineData("‘曲’", "'‘‘曲’’'")]
    [InlineData("$env:x `n", "'$env:x `n'")]
    public void PowerShellの文字列リテラル(string input, string expected) => Assert.Equal(expected, PowerPlatformScripts.Ps(input));

    [Fact]
    public void プレフィックスを整える()
    {
        Assert.Equal("new", PowerPlatformScripts.SanitizePrefix("new_"));
        Assert.Equal("cr123", PowerPlatformScripts.SanitizePrefix("CR123"));
        Assert.Equal("new", PowerPlatformScripts.SanitizePrefix("x"));
    }
}

/// <summary>
/// 生成した PowerShell スクリプトを実際に pwsh で動かして確かめる。
/// SharePoint は PnP.PowerShell の代わりに呼び出しを記録するだけのモジュールを、
/// Dataverse は Web API を真似るローカルの HTTP サーバーを相手にする（本物のテナントには接続しない）。
/// </summary>
public class PowerPlatformScriptRunTests
{
    static PowerPlatformScriptRunTests() => TextEncodings.EnsureRegistered();

    internal static string? FindPwsh()
    {
        foreach (var p in new[] { @"C:\Program Files\PowerShell\7\pwsh.exe", "/usr/bin/pwsh" })
            if (File.Exists(p)) return p;
        return null;
    }

    /// <summary>DB を使わずにサンプル顧客マスタ → 変換 → CSV＋スクリプト（ExportService と同じ部品で組む）。</summary>
    internal static (string Folder, long Rows, List<PowerPlatformScripts.GeneratedFile> Files) BuildOffline(TempDir t, OutputFormat format, int customers = 60)
    {
        var src = Path.Combine(t.Path, "src.csv");
        SampleDataGenerator.Customers(src, customers, new Random(1));
        var def = SampleMappings.Customers("stg.x", format);
        def.Output.SharePointSiteUrl = "https://contoso.sharepoint.com/sites/test";
        def.Output.SharePointClientId = "00000000-0000-0000-0000-000000000000";
        using var rs = RecordSource.Open(src, new SourceOptions());
        var conv = new RowConverter(def, rs.ColumnNames);
        var stats = FieldStats.Create(def);
        var folder = Path.Combine(t.Path, "out");
        Directory.CreateDirectory(folder);
        var csv = "data.csv";
        long rows = 0;
        using (var w = RowWriterFactory.Create(File.Create(Path.Combine(folder, csv)), def))
        {
            w.Begin();
            while (rs.Read())
            {
                if (!conv.Accept(rs.Current)) continue;
                var r = conv.Convert(rs.Current, rows + 1);
                if (r.HasError) continue;
                for (int i = 0; i < stats.Length; i++) stats[i].Add(r.Text[i], r.Typed[i]);
                w.Write(r);
                rows++;
            }
            w.End();
        }
        var plan = PowerPlatformPlan.Build(def, stats, format == OutputFormat.Dataverse);
        var files = format == OutputFormat.Dataverse
            ? PowerPlatformScripts.Dataverse(def, plan, csv, rows)
            : PowerPlatformScripts.SharePoint(def, plan, csv, rows);
        foreach (var f in files) File.WriteAllText(Path.Combine(folder, f.FileName), f.Content, new UTF8Encoding(true));
        return (folder, rows, files);
    }

    internal static (int Exit, string Out) RunPwsh(string pwsh, string args, Dictionary<string, string>? env = null, int timeoutMs = 120_000)
    {
        var psi = new ProcessStartInfo(pwsh, "-NoProfile -NonInteractive -ExecutionPolicy Bypass " + args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs)) { p.Kill(true); throw new TimeoutException("pwsh が終わりません"); }
        return (p.ExitCode, so.Result + se.Result);
    }

    [SkippableTheory]
    [InlineData(OutputFormat.SharePointList, "import-sharepoint.ps1")]
    [InlineData(OutputFormat.Dataverse, "import-dataverse.ps1")]
    public void 生成したスクリプトに構文エラーが無い(OutputFormat format, string file)
    {
        var pwsh = FindPwsh();
        Skip.If(pwsh == null, "pwsh がありません");
        using var t = new TempDir();
        var (folder, _, _) = BuildOffline(t, format);
        var path = Path.Combine(folder, file);
        var (exit, output) = RunPwsh(pwsh!, $"-Command \"$e=$null; [void][System.Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$e); if ($e.Count) {{ $e | ForEach-Object {{ $_.Message + ' @' + $_.Extent.StartLineNumber }}; exit 1 }} else {{ 'OK' }}\"");
        Assert.True(exit == 0, output);
    }

    private const string PnpStub = """
        $script:log = $env:PNP_STUB_LOG
        $script:lists = @{}
        $script:fields = @{}
        function Write-Log($cmd, $data) { ([ordered]@{ cmd = $cmd; data = $data } | ConvertTo-Json -Depth 6 -Compress) | Add-Content -LiteralPath $script:log -Encoding utf8 }
        function Connect-PnPOnline { param([string]$Url, [string]$ClientId, [switch]$Interactive, [switch]$DeviceLogin) Write-Log 'Connect' @{ Url = $Url; ClientId = $ClientId; Interactive = [bool]$Interactive } }
        function Get-PnPList { param([string]$Identity) if ($script:lists.ContainsKey($Identity)) { $script:lists[$Identity] } else { $null } }
        function New-PnPList { param([string]$Title, [string]$Template, [string]$Url) $script:lists[$Title] = [pscustomobject]@{ Title = $Title }; Write-Log 'NewList' @{ Title = $Title; Template = $Template; Url = $Url }; $script:lists[$Title] }
        function Set-PnPField { param([string]$List, [string]$Identity, [hashtable]$Values) Write-Log 'SetField' @{ List = $List; Identity = $Identity; Values = $Values } }
        function Get-PnPField { [CmdletBinding()] param([string]$List, [string]$Identity) if ($script:fields.ContainsKey($Identity)) { [pscustomobject]@{ InternalName = $Identity } } else { $null } }
        function Add-PnPFieldFromXml {
            param([string]$List, [string]$FieldXml)
            $x = [xml]$FieldXml
            $script:fields[$x.Field.Name] = $true
            Write-Log 'AddField' @{ List = $List; Xml = $FieldXml; Name = $x.Field.Name; Type = $x.Field.Type }
        }
        function Get-PnPView { param([string]$List) [pscustomobject]@{ Id = [guid]::NewGuid(); DefaultView = $true } }
        function Set-PnPView { param([string]$List, $Identity, [string[]]$Fields) Write-Log 'SetView' @{ Fields = $Fields } }
        function New-PnPBatch { [pscustomobject]@{ Items = [System.Collections.Generic.List[object]]::new() } }
        function Add-PnPListItem {
            param([string]$List, [hashtable]$Values, $Batch)
            $typed = [ordered]@{}
            foreach ($k in $Values.Keys) { $typed[$k] = @{ v = [string]$Values[$k]; t = $Values[$k].GetType().Name } }
            if ($Batch) { $Batch.Items.Add($typed) } else { Write-Log 'Item' $typed }
        }
        function Invoke-PnPBatch { param($Batch) foreach ($i in $Batch.Items) { Write-Log 'Item' $i }; Write-Log 'Invoke' @{ Count = $Batch.Items.Count } }
        """;

    [SkippableFact]
    public void SharePointスクリプトをPnPのスタブで実行する()
    {
        var pwsh = FindPwsh();
        Skip.If(pwsh == null, "pwsh がありません");
        using var t = new TempDir();
        var (folder, rows, _) = BuildOffline(t, OutputFormat.SharePointList, 250);
        var modDir = Path.Combine(t.Path, "modules", "PnP.PowerShell");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "PnP.PowerShell.psm1"), PnpStub, new UTF8Encoding(true));
        var log = Path.Combine(t.Path, "pnp.log");
        var env = new Dictionary<string, string>
        {
            ["PSModulePath"] = Path.Combine(t.Path, "modules") + Path.PathSeparator + Environment.GetEnvironmentVariable("PSModulePath"),
            ["PNP_STUB_LOG"] = log,
        };
        var (exit, output) = RunPwsh(pwsh!, $"-File \"{Path.Combine(folder, "import-sharepoint.ps1")}\" -BatchSize 100", env);
        Assert.True(exit == 0, output);
        Assert.Contains($"完了: 成功 {rows} 件", output);

        var calls = File.ReadAllLines(log).Select(l => JsonNode.Parse(l)!).ToList();
        Assert.Equal("https://contoso.sharepoint.com/sites/test", (string?)calls.First(c => (string?)c["cmd"] == "Connect")["data"]!["Url"]);
        Assert.Equal("顧客一覧", (string?)calls.Single(c => (string?)c["cmd"] == "NewList")["data"]!["Title"]);
        var fields = calls.Where(c => (string?)c["cmd"] == "AddField").Select(c => c["data"]!).ToList();
        Assert.Equal(11, fields.Count); // 12項目のうち顧客名は Title 列に入る
        Assert.Contains(fields, f => (string?)f["Name"] == "tradetype" && (string?)f["Type"] == "Choice" && ((string)f["Xml"]!).Contains("<CHOICE>特約店</CHOICE>"));
        Assert.Contains(fields, f => (string?)f["Name"] == "registeredon" && ((string)f["Xml"]!).Contains("Format=\"DateOnly\""));
        Assert.Contains(fields, f => (string?)f["Name"] == "note" && (string?)f["Type"] == "Note");
        // 列の表示名を日本語に付け替える
        Assert.Contains(calls, c => (string?)c["cmd"] == "SetField" && (string?)c["data"]!["Identity"] == "tradetype" && (string?)c["data"]!["Values"]!["Title"] == "取引区分");

        var items = calls.Where(c => (string?)c["cmd"] == "Item").Select(c => c["data"]!).ToList();
        Assert.Equal(rows, items.Count);
        Assert.Equal(3, calls.Count(c => (string?)c["cmd"] == "Invoke")); // 250件前後 ÷ 100
        var first = items[0];
        Assert.Equal("String", (string?)first["Title"]!["t"]);
        Assert.Equal("DateTime", (string?)first["registeredon"]!["t"]);
        Assert.Equal("000001", (string?)first["customercode"]!["v"]);
    }

    [SkippableFact]
    public void SharePointスクリプトの途中再開とNoBatch()
    {
        var pwsh = FindPwsh();
        Skip.If(pwsh == null, "pwsh がありません");
        using var t = new TempDir();
        var (folder, _, _) = BuildOffline(t, OutputFormat.SharePointList, 60);
        var modDir = Path.Combine(t.Path, "modules", "PnP.PowerShell");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "PnP.PowerShell.psm1"), PnpStub, new UTF8Encoding(true));
        var log = Path.Combine(t.Path, "pnp.log");
        var env = new Dictionary<string, string>
        {
            ["PSModulePath"] = Path.Combine(t.Path, "modules") + Path.PathSeparator + Environment.GetEnvironmentVariable("PSModulePath"),
            ["PNP_STUB_LOG"] = log,
        };
        var (exit, output) = RunPwsh(pwsh!, $"-File \"{Path.Combine(folder, "import-sharepoint.ps1")}\" -SkipSchema -NoBatch -StartRow 11 -EndRow 20", env);
        Assert.True(exit == 0, output);
        var calls = File.ReadAllLines(log).Select(l => JsonNode.Parse(l)!).ToList();
        Assert.DoesNotContain(calls, c => (string?)c["cmd"] == "AddField");
        Assert.Equal(10, calls.Count(c => (string?)c["cmd"] == "Item"));
        Assert.Contains("完了: 成功 10 件", output);
    }

    [SkippableFact]
    public void ClientId未指定なら分かるメッセージで止まる()
    {
        var pwsh = FindPwsh();
        Skip.If(pwsh == null, "pwsh がありません");
        using var t = new TempDir();
        var (folder, _, _) = BuildOffline(t, OutputFormat.SharePointList, 5);
        var modDir = Path.Combine(t.Path, "modules", "PnP.PowerShell");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "PnP.PowerShell.psm1"), PnpStub, new UTF8Encoding(true));
        var env = new Dictionary<string, string>
        {
            ["PSModulePath"] = Path.Combine(t.Path, "modules") + Path.PathSeparator + Environment.GetEnvironmentVariable("PSModulePath"),
            ["PNP_STUB_LOG"] = Path.Combine(t.Path, "pnp.log"),
            ["ENTRAID_APP_ID"] = "",
            ["ENTRAID_CLIENT_ID"] = "",
        };
        var (exit, output) = RunPwsh(pwsh!, $"-File \"{Path.Combine(folder, "import-sharepoint.ps1")}\" -ClientId \"\"", env);
        Assert.NotEqual(0, exit);
        Assert.Contains("Register-PnPEntraIDApp", output);
    }

    [SkippableFact]
    public void DataverseスクリプトをWebAPIの模擬サーバーで実行する()
    {
        var pwsh = FindPwsh();
        Skip.If(pwsh == null, "pwsh がありません");
        using var t = new TempDir();
        var (folder, rows, _) = BuildOffline(t, OutputFormat.Dataverse, 250);
        using var fake = new FakeDataverse(failCustomerCode: "000005", throttleFirstBatch: true);
        var (exit, output) = RunPwsh(pwsh!, $"-File \"{Path.Combine(folder, "import-dataverse.ps1")}\" -EnvironmentUrl {fake.BaseUrl} -AccessToken test-token -BatchSize 100");
        Assert.True(exit == 0, output);

        // テーブル：主列つきで作成・ラベルは日本語(1041)
        var entity = fake.Posted.Single(p => p.Path.EndsWith("/EntityDefinitions", StringComparison.Ordinal)).Body!;
        Assert.Equal("new_customer", (string?)entity["SchemaName"]);
        Assert.Equal("Microsoft.Dynamics.CRM.EntityMetadata", (string?)entity["@odata.type"]);
        var primary = entity["Attributes"]![0]!;
        Assert.True((bool)primary["IsPrimaryName"]!);
        Assert.Equal("new_customername", (string?)primary["SchemaName"]);
        Assert.Equal(1041, (int)entity["DisplayName"]!["LocalizedLabels"]![0]!["LanguageCode"]!);

        // 列：11列（主列以外）＋公開
        var attrs = fake.Posted.Where(p => p.Path.EndsWith("/Attributes", StringComparison.Ordinal)).Select(p => p.Body!).ToList();
        Assert.Equal(11, attrs.Count);
        var trade = attrs.Single(a => (string?)a["SchemaName"] == "new_tradetype");
        Assert.Equal("Microsoft.Dynamics.CRM.PicklistAttributeMetadata", (string?)trade["@odata.type"]);
        Assert.Equal(4, trade["OptionSet"]!["Options"]!.AsArray().Count);
        var reg = attrs.Single(a => (string?)a["SchemaName"] == "new_registeredon");
        Assert.Equal("DateOnly", (string?)reg["DateTimeBehavior"]!["Value"]);
        Assert.Contains(fake.Posted, p => p.Path.EndsWith("/PublishXml", StringComparison.Ordinal));
        Assert.All(fake.Requests, r => Assert.Equal("Bearer test-token", r.Auth));

        // データ：429 のあと再送され、失敗行はログに残る
        Assert.True(fake.ThrottleCount == 1);
        Assert.Equal(rows - 1, fake.Records.Count);
        var rec = fake.Records.First(r => (string?)r["new_customercode"] == "000001");
        // 選択肢の値 = 100000000 + 選択肢の並び（一般, 特約店, 代理店, 休眠）の位置
        var label = File.ReadLines(Path.Combine(folder, "data.csv")).Skip(1).First(l => l.StartsWith("\"000001\"", StringComparison.Ordinal)).Split(',')[6].Trim('"');
        Assert.Equal(100000000 + Array.IndexOf(new[] { "一般", "特約店", "代理店", "休眠" }, label), (int)rec["new_tradetype"]!);
        Assert.Equal("2023-08-30".Length, ((string)rec["new_registeredon"]!).Length);
        Assert.Equal(JsonValueKind.Number, rec["new_creditlimit"]!.GetValueKind());
        var failLog = Directory.GetFiles(folder, "failed_rows_*.csv").Single();
        var fail = File.ReadAllText(failLog);
        Assert.Contains("テスト用エラー", fail);
        Assert.Contains("\"400\"", fail);
        Assert.Contains($"失敗 1 件", output);
    }

    /// <summary>Dataverse Web API のうちスクリプトが使う部分だけを真似る HTTP サーバー。</summary>
    internal sealed class FakeDataverse : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly string? _failCode;
        private bool _throttle;
        private readonly HashSet<string> _entities = [];
        private readonly Dictionary<string, JsonNode> _attributes = [];
        public string BaseUrl { get; }
        public ConcurrentBag<(string Path, JsonNode? Body)> Posted { get; } = [];
        public List<JsonNode> Records { get; } = [];
        public ConcurrentBag<(string Method, string Path, string? Auth)> Requests { get; } = [];
        public int ThrottleCount { get; private set; }

        public FakeDataverse(string? failCustomerCode, bool throttleFirstBatch)
        {
            _failCode = failCustomerCode;
            _throttle = throttleFirstBatch;
            for (int port = 18700; ; port++)
            {
                try
                {
                    _listener.Prefixes.Clear();
                    _listener.Prefixes.Add($"http://localhost:{port}/");
                    _listener.Start();
                    BaseUrl = $"http://localhost:{port}/";
                    break;
                }
                catch (HttpListenerException) when (port < 18800) { }
            }
            _ = Task.Run(Loop);
        }

        private async Task Loop()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                try { Handle(ctx); }
                catch (Exception ex) { Respond(ctx, 500, "{\"error\":{\"message\":\"" + ex.Message.Replace("\"", "'") + "\"}}"); }
            }
        }

        private void Handle(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var path = Uri.UnescapeDataString(req.Url!.AbsolutePath);
            Requests.Add((req.HttpMethod, path, req.Headers["Authorization"]));
            string body;
            using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) body = sr.ReadToEnd();
            var api = "/api/data/v9.2/";
            if (!path.StartsWith(api, StringComparison.Ordinal)) { Respond(ctx, 404, ""); return; }
            var rel = path[api.Length..];

            if (req.HttpMethod == "POST" && rel == "$batch") { Batch(ctx, body); return; }
            if (req.HttpMethod == "POST")
            {
                var node = body.Length > 0 ? JsonNode.Parse(body) : null;
                Posted.Add((path, node));
                if (rel == "EntityDefinitions")
                {
                    var schema = (string)node!["SchemaName"]!;
                    _entities.Add(schema.ToLowerInvariant());
                    var p = node["Attributes"]![0]!;
                    _attributes[schema.ToLowerInvariant() + "|" + ((string)p["SchemaName"]!).ToLowerInvariant()] = p;
                }
                else if (rel.EndsWith("/Attributes", StringComparison.Ordinal))
                {
                    var ent = Between(rel, "LogicalName='", "'");
                    _attributes[ent + "|" + ((string)node!["SchemaName"]!).ToLowerInvariant()] = node;
                }
                Respond(ctx, 204, "");
                return;
            }
            // GET
            var entity = Between(rel, "EntityDefinitions(LogicalName='", "'");
            if (!_entities.Contains(entity)) { Respond(ctx, 404, "{\"error\":{\"message\":\"not found\"}}"); return; }
            if (rel.Contains("/Attributes(", StringComparison.Ordinal))
            {
                var attr = Between(rel, "Attributes(LogicalName='", "'");
                if (!_attributes.TryGetValue(entity + "|" + attr, out var a)) { Respond(ctx, 404, "{}"); return; }
                Respond(ctx, 200, new JsonObject { ["LogicalName"] = attr, ["OptionSet"] = a["OptionSet"]?.DeepClone() }.ToJsonString());
                return;
            }
            Respond(ctx, 200, new JsonObject { ["LogicalName"] = entity, ["EntitySetName"] = entity + "s" }.ToJsonString());
        }

        private void Batch(HttpListenerContext ctx, string body)
        {
            if (_throttle)
            {
                _throttle = false;
                ThrottleCount++;
                ctx.Response.Headers["Retry-After"] = "1";
                Respond(ctx, 429, "{\"error\":{\"message\":\"throttled\"}}");
                return;
            }
            var ct = ctx.Request.ContentType ?? "";
            var boundary = ct[(ct.IndexOf("boundary=", StringComparison.Ordinal) + 9)..].Trim('"');
            var parts = body.Split("--" + boundary).Select(p => p.Trim()).Where(p => p.Length > 0 && p != "--").ToList();
            var resp = new StringBuilder();
            var rb = "batchresponse_" + Guid.NewGuid().ToString("N");
            foreach (var part in parts)
            {
                if (!part.Contains("\r\n\r\n", StringComparison.Ordinal)) throw new InvalidDataException("CRLF で区切られていません");
                var json = part[part.IndexOf('{')..];
                var rec = JsonNode.Parse(json)!;
                resp.Append($"--{rb}\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\n\r\n");
                if ((string?)rec["new_customercode"] == _failCode)
                    resp.Append("HTTP/1.1 400 Bad Request\r\nContent-Type: application/json; odata.metadata=minimal\r\n\r\n{\"error\":{\"code\":\"0x0\",\"message\":\"テスト用エラー\"}}\r\n");
                else
                {
                    lock (Records) Records.Add(rec);
                    resp.Append("HTTP/1.1 204 No Content\r\nOData-EntityId: x\r\n\r\n\r\n");
                }
            }
            resp.Append($"--{rb}--\r\n");
            ctx.Response.ContentType = $"multipart/mixed; boundary={rb}";
            Respond(ctx, 200, resp.ToString(), keepContentType: true);
        }

        private static string Between(string s, string a, string b)
        {
            int i = s.IndexOf(a, StringComparison.Ordinal);
            if (i < 0) return "";
            i += a.Length;
            int j = s.IndexOf(b, i, StringComparison.Ordinal);
            return j < 0 ? "" : s[i..j];
        }

        private static void Respond(HttpListenerContext ctx, int status, string body, bool keepContentType = false)
        {
            ctx.Response.StatusCode = status;
            if (!keepContentType) ctx.Response.ContentType = "application/json; charset=utf-8";
            var b = Encoding.UTF8.GetBytes(body);
            ctx.Response.ContentLength64 = b.Length;
            ctx.Response.OutputStream.Write(b);
            ctx.Response.Close();
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
        }
    }
}
