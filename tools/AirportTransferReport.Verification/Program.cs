using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;

// 僅接受明確的 SQL 驗證命令，避免誤啟動會重建 synthetic fixture 的流程。
if (args is not ["sql"])
{
    Console.Error.WriteLine("Usage: dotnet run --project tools/AirportTransferReport.Verification --no-build -- sql");
    return 1;
}

// 每次使用獨立的 UTC 證據目錄，保留重跑與失敗輸出，不覆寫前一次結果。
var runTimestamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture);
var artifactDirectory = Path.GetFullPath(Path.Combine("artifacts", $"sql-{runTimestamp}"));
Directory.CreateDirectory(artifactDirectory);

// 只有完整驗證返回才記錄 PASS；非預期錯誤保留種類，不輸出可能含機密的內容。
try
{
    await VerifyAsync(artifactDirectory);
    Console.WriteLine($"SQL verification PASS. Evidence: {artifactDirectory}");
    return 0;
}
catch (Exception exception)
{
    // 自訂驗證訊息已由工具控制；SQL 只留下錯誤碼，其餘例外只留下型別。
    var error = exception switch
    {
        VerificationException => exception.Message,
        SqlException sql => $"SQL Server error {sql.Number}; connection details suppressed.",
        _ => $"Verification stopped ({exception.GetType().Name}); no PASS recorded."
    };

    // 失敗證據與非零結束碼同時保留，部分 artifact 不代表套件已通過。
    await File.WriteAllTextAsync(Path.Combine(artifactDirectory, "failure.txt"), error);
    Console.Error.WriteLine($"FAIL: {error} Evidence: {artifactDirectory}");
    return 1;
}

// 先確認專用目標才重建 fixture，再以同一資料比對舊查詢、新查詢與真實 HTTP。
static async Task VerifyAsync(string artifactDirectory)
{
    // 要求專案根目錄與明確重設同意，缺少設定就停止，不把未執行誤記為通過。
    Require(File.Exists("AirportTransferReport.slnx"), "Run from the airport-transfer-report project root.");
    Require(Environment.GetEnvironmentVariable("AIRPORT_ALLOW_SYNTHETIC_RESET") == "yes",
        "Set AIRPORT_ALLOW_SYNTHETIC_RESET=yes only for the owned disposable fixture.");
    var connectionString = Environment.GetEnvironmentVariable("AIRPORT_SQL_CONNECTION");
    Require(!string.IsNullOrWhiteSpace(connectionString), "AIRPORT_SQL_CONNECTION is required; no SQL suite was executed.");

    // 解析失敗時不保留原始例外，避免錯誤訊息帶出連線字串。
    SqlConnectionStringBuilder settings;
    try
    {
        settings = new SqlConnectionStringBuilder(connectionString);
    }
    catch (ArgumentException)
    {
        throw new VerificationException("Invalid SQL connection string; value suppressed.");
    }

    // 連線前先限制 DB、loopback port 與驗證方式，拒絕附加外部資料檔案。
    Require(settings.InitialCatalog == "AirportTransferReport_Synthetic", "Refusing a database outside the fixed synthetic fixture.");
    Require(settings.DataSource is "localhost,14333" or "127.0.0.1,14333", "Fixture must use the dedicated loopback port 14333.");
    Require(!settings.IntegratedSecurity && string.IsNullOrEmpty(settings.AttachDBFilename), "Use SQL authentication without attached files.");
    settings.ConnectTimeout = 5;

    // 寫入前再查實際 DB、機器、版本、平台與 ownership，不只相信連線字串。
    await using var connection = new SqlConnection(settings.ConnectionString);
    await connection.OpenAsync();
    await using var identityCommand = connection.CreateCommand();
    identityCommand.CommandText = """
        SELECT DB_NAME(), CONVERT(nvarchar(128), SERVERPROPERTY('MachineName')),
            CONVERT(nvarchar(128), SERVERPROPERTY('Edition')),
            CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')),
            CONVERT(nvarchar(128), (SELECT value FROM sys.extended_properties
                WHERE class = 0 AND name = N'FixtureOwner')),
            (SELECT host_platform FROM sys.dm_os_host_info);
        """;
    string version;
    await using (var reader = await identityCommand.ExecuteReaderAsync())
    {
        Require(await reader.ReadAsync(), "SQL target did not return its identity.");
        Require(!reader.IsDBNull(0) && reader.GetString(0) == "AirportTransferReport_Synthetic", "Unexpected database identity.");
        Require(!reader.IsDBNull(1) && reader.GetString(1) == "airport-report-synthetic", "Unexpected SQL Server machine identity.");
        Require(!reader.IsDBNull(2) && reader.GetString(2).Contains("Developer", StringComparison.Ordinal), "Fixture requires SQL Server Developer edition.");
        Require(!reader.IsDBNull(3) && reader.GetString(3).StartsWith("16.", StringComparison.Ordinal), "Fixture requires SQL Server 2022.");
        version = reader.GetString(3);
        Require(!reader.IsDBNull(4) && reader.GetString(4) == "airport-transfer-report/synthetic/v1", "Missing fixture ownership marker; no writes allowed.");
        Require(!reader.IsDBNull(5) && reader.GetString(5) == "Linux", "Fixture requires the dedicated Linux SQL Server.");
    }

    // 保存實際載入的 fixture、API 查詢及組件身分；證據不包含密碼。
    var fixture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "sql", "fixture.sql"));
    var identity = new
    {
        Server = settings.DataSource,
        Database = settings.InitialCatalog,
        Machine = "airport-report-synthetic",
        SqlServer = version,
        Runtime = RuntimeInformation.FrameworkDescription,
        Platform = RuntimeInformation.OSDescription,
        Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
        Driver = typeof(SqlConnection)
            .Assembly
            .GetName()
            .Version?.ToString(),
        FixtureSha256 = HashText(fixture),
        QuerySha256 = HashText(SqlReportReader.Query),
        ApiAssemblySha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(typeof(ReportApi).Assembly.Location))),
        SeedRows = 415008,
        Settings = "READ COMMITTED; US_ENGLISH; fixed statistics FULLSCAN; no cache reset or query hints"
    };
    await WriteJsonAsync(Path.Combine(artifactDirectory, "identity.json"), identity);

    // 重建限於此 fixture 的資料表與程序；失敗時由未提交交易回滾，不清全域快取。
    // 本工具未取得初始化程序的 applock，操作期間仍須遵守唯一 fixture 寫入者限制。
    await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync())
    {
        await using var seed = connection.CreateCommand();
        seed.Transaction = transaction;
        seed.CommandTimeout = 120;
        seed.CommandText = "SET XACT_ABORT ON;\n" + fixture;
        await seed.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    // 固定統計訊息語言與隔離層級，再確認重建後的完整筆數。
    await using (var session = connection.CreateCommand())
    {
        session.CommandText = "SET LANGUAGE us_english; SET TRANSACTION ISOLATION LEVEL READ COMMITTED; SELECT COUNT_BIG(*) FROM dbo.Reservations;";
        Require(Convert.ToInt64(await session.ExecuteScalarAsync()) == 415008, "Unexpected fixture row count.");
    }

    // 所有案例使用已提交的同一份資料；API 不提供新增或取消預約的操作。
    var cases = new[]
    {
        new ReportCase("scheduled-only", new(new(2026, 12, 5), new(2026, 12, 5)), [new(new(2026, 12, 5), 2, 1)]),
        new ReportCase("ordered-days", new(new(2026, 12, 4), new(2026, 12, 8)),
            [new(new(2026, 12, 4), 1, 0), new(new(2026, 12, 5), 2, 1), new(new(2026, 12, 6), 0, 1), new(new(2026, 12, 7), 1, 0)]),
        new ReportCase("creation-cancellation-days-empty", new(new(2026, 12, 1), new(2026, 12, 3)), []),
        new ReportCase("empty", new(new(2027, 1, 1), new(2027, 1, 31)), []),
        new ReportCase("minimum-date", new(DateOnly.MinValue, DateOnly.MinValue), [new(DateOnly.MinValue, 1, 0)]),
        new ReportCase("maximum-date", new(DateOnly.MaxValue, DateOnly.MaxValue), [new(DateOnly.MaxValue, 0, 1)]),
        new ReportCase("representative-day", new(new(2025, 7, 1), new(2025, 7, 1)), [new(new(2025, 7, 1), 800, 200)]),
        new ReportCase("peak-day", new(new(2025, 12, 24), new(2025, 12, 24)), [new(new(2025, 12, 24), 40800, 10200)]),
        new ReportCase("peak-week", new(new(2025, 12, 20), new(2025, 12, 26)),
            [new(new(2025, 12, 20), 800, 200), new(new(2025, 12, 21), 800, 200),
             new(new(2025, 12, 22), 800, 200), new(new(2025, 12, 23), 800, 200),
             new(new(2025, 12, 24), 40800, 10200), new(new(2025, 12, 25), 800, 200), new(new(2025, 12, 26), 800, 200)])
    };

    // 明確強制 SQL 來源，避免外部 Demo 設定讓 HTTP 驗證讀到另一份資料。
    // 臨時 Kestrel 只綁定 loopback 隨機埠，不占用正式範例服務。
    Environment.SetEnvironmentVariable("ConnectionStrings__Reports", settings.ConnectionString);
    await using var app = ReportApi.Create(["--ReportSource=SqlServer"]);
    app.Urls.Clear();
    app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    try
    {
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(60) };
        var results = new List<object>();

        // 各案例以同一連線先量測兩種 SQL，各自比對獨立字面預期，不以舊查詢當唯一標準。
        foreach (var test in cases)
        {
            var baseline = await MeasureAsync(connection, test, "legacy", artifactDirectory);
            var optimized = await MeasureAsync(connection, test, "optimized", artifactDirectory);
            Require(baseline.Rows.SequenceEqual(test.Expected), $"{test.Name}: legacy result differs from literal expected rows.");
            Require(optimized.Rows.SequenceEqual(test.Expected), $"{test.Name}: optimized result differs from literal expected rows.");

            // 真實 HTTP 也必須回相同列，連同路由、參數與序列化一起驗證。
            var requestPath = FormattableString.Invariant($"/api/reports/daily?from={test.Range.From:yyyy-MM-dd}&to={test.Range.To:yyyy-MM-dd}");
            using var response = await client.GetAsync(requestPath);
            Require(response.StatusCode == HttpStatusCode.OK, $"{test.Name}: real API did not return 200.");
            var apiRows = await response.Content.ReadFromJsonAsync<DailyReport[]>();
            Require(apiRows is not null && apiRows.SequenceEqual(test.Expected), $"{test.Name}: real HTTP API rows differ from expected rows.");
            results.Add(new { test.Name, test.Range, Expected = test.Expected, baseline.LogicalReads, OptimizedLogicalReads = optimized.LogicalReads });

            // 只對事先指定代表日套用 logical reads 門檻，不依執行結果挑選較好的案例。
            if (test.Name == "representative-day")
            {
                Require(optimized.LogicalReads < baseline.LogicalReads, "Predeclared representative-day must reduce logical reads; no hints/cache resets permitted.");
            }
        }

        // 重複執行不重設資料，確認 API 讀取沒有改變 fixture。
        using var repeat = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-05");
        Require(repeat.IsSuccessStatusCode && (await repeat.Content.ReadFromJsonAsync<DailyReport[]>())?.SequenceEqual(cases[0].Expected) == true,
            "Repeated API read changed the result.");

        // 所有比對與重讀成功後才寫完整結果，失敗時不產生此成功證據。
        await WriteJsonAsync(Path.Combine(artifactDirectory, "results.json"), results);
    }
    finally
    {
        // HTTP 驗證失敗也停止本次臨時主機，不影響其他既有服務。
        await app.StopAsync();
    }
}

// 同時收集查詢結果、原生 logical reads 與實際計畫，避免只量到另一份替代 SQL。
static async Task<Measurement> MeasureAsync(SqlConnection connection, ReportCase test, string variant, string artifactDirectory)
{
    // 事件回呼只收集本次量測訊息，結束時會解除，避免下一案例重複收集。
    var messages = new List<string>();
    SqlInfoMessageEventHandler capture = (_, message) => messages.Add(message.Message);
    connection.InfoMessage += capture;
    try
    {
        // 沿用 API 的參數型別；僅切換舊程序或同一份最佳化查詢並開啟原生統計。
        await using var command = SqlReportReader.CreateCommand(connection, test.Range);
        command.CommandTimeout = 60;
        var statement = variant == "legacy" ? "EXEC dbo.LegacyDailyReport @From, @Through;" : command.CommandText;
        command.CommandText = "SET STATISTICS IO ON; SET STATISTICS XML ON;\n" + statement + "\nSET STATISTICS XML OFF; SET STATISTICS IO OFF;";
        var rows = new List<DailyReport>();
        var plans = new List<XDocument>();

        // 逐一讀完多個結果集，將報表列與執行計畫分開，避免把計畫當成資料。
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                if (reader.FieldCount == 3 && reader.GetName(0) == "ServiceDate")
                {
                    // 保留回傳順序與 64 位元計數，後續直接和字面預期列比對。
                    while (await reader.ReadAsync())
                    {
                        rows.Add(new(DateOnly.FromDateTime(reader.GetDateTime(0)), reader.GetInt64(1), reader.GetInt64(2)));
                    }
                }
                else
                {
                    // 非報表結果只接受單欄非空的計畫，並驗證 ShowPlanXML 根元素。
                    while (await reader.ReadAsync())
                    {
                        if (reader.FieldCount == 1 && !reader.IsDBNull(0))
                        {
                            // 驅動程式可能以 xml 或 nvarchar(max) 傳回 STATISTICS XML。
                            var plan = XDocument.Parse(reader.GetString(0));
                            Require(plan.Root?.Name == XName.Get("ShowPlanXML", "http://schemas.microsoft.com/sqlserver/2004/07/showplan"),
                                $"{test.Name}/{variant}: unexpected plan result.");
                            plans.Add(plan);
                        }
                    }
                }
            } while (await reader.NextResultAsync());
        }

        // 先保存原始 IO 訊息與所有計畫，後續門檻失敗仍可回查原因。
        var prefix = Path.Combine(artifactDirectory, $"{test.Name}-{variant}");
        await File.WriteAllLinesAsync(prefix + ".io.txt", messages);
        for (var i = 0; i < plans.Count; i++)
        {
            await File.WriteAllTextAsync($"{prefix}-{i + 1}.sqlplan", plans[i].ToString());
        }

        // 計畫查詢回呼要求 runtime counters，不能只憑估計計畫宣稱完成實測。
        XNamespace planNamespace = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        Require(plans.Any(plan => plan.Descendants(planNamespace + "RunTimeCountersPerThread").Any()), $"{test.Name}/{variant}: actual execution plan missing runtime counters.");

        // 篩選與展開回呼僅擷取 Reservations 的原生 logical reads，不以其他表或缺漏值代替。
        var io = messages.Where(message => message.Contains("Table 'Reservations'", StringComparison.Ordinal)).ToArray();
        var matches = io.SelectMany(message => Regex.Matches(message, @"(?:^|,)\s*logical reads (\d+)(?=,|$)").Cast<Match>()).ToArray();
        Require(matches.Length > 0, $"{test.Name}/{variant}: native STATISTICS IO logical reads unavailable.");

        // 加總回呼使用固定文化解析所有匹配值，與完整報表列一起回傳。
        return new(rows, matches.Sum(match => long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)));
    }
    finally
    {
        // 成功或失敗都解除事件訂閱，避免跨量測累積訊息與參照。
        connection.InfoMessage -= capture;
    }
}

// 固定以 UTF-8 文字計算來源指紋，讓 fixture 與內嵌查詢身分可追溯。
static string HashText(string value) => Convert.ToHexString(SHA256.HashData(System
    .Text
    .Encoding
    .UTF8
    .GetBytes(value)));

// 證據以可閱讀的 JSON 寫入各次獨立目錄，供後續核對實際身分與結果。
static Task WriteJsonAsync<T>(string path, T value) => File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));

// 不符合驗證契約就立即中止，以自訂安全訊息保留明確失敗原因。
static void Require(bool condition, string message)
{
    if (!condition) throw new VerificationException(message);
}

// 案例自帶字面預期，避免將舊查詢結果誤當成唯一正確答案。
internal sealed record ReportCase(string Name, ReportRange Range, DailyReport[] Expected);

// 同時傳回結果與成本，供正確性及預先指定的效能門檻各自判斷。
internal sealed record Measurement(List<DailyReport> Rows, long LogicalReads);

// 僅由工具產生可公開的驗證訊息，與需遮蔽內容的外部例外分開處理。
internal sealed class VerificationException(string message) : Exception(message);
