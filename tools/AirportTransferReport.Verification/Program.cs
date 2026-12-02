using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;

if (args is not ["sql"])
{
    Console.Error.WriteLine("Usage: dotnet run --project tools/AirportTransferReport.Verification --no-build -- sql");
    return 1;
}

var runTimestamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture);
var artifactDirectory = Path.GetFullPath(Path.Combine("artifacts", $"sql-{runTimestamp}"));
Directory.CreateDirectory(artifactDirectory);
try
{
    await VerifyAsync(artifactDirectory);
    Console.WriteLine($"SQL verification PASS. Evidence: {artifactDirectory}");
    return 0;
}
catch (Exception exception)
{
    var error = exception switch
    {
        VerificationException => exception.Message,
        SqlException sql => $"SQL Server error {sql.Number}; connection details suppressed.",
        _ => $"Verification stopped ({exception.GetType().Name}); no PASS recorded."
    };
    await File.WriteAllTextAsync(Path.Combine(artifactDirectory, "failure.txt"), error);
    Console.Error.WriteLine($"FAIL: {error} Evidence: {artifactDirectory}");
    return 1;
}

static async Task VerifyAsync(string artifactDirectory)
{
    Require(File.Exists("AirportTransferReport.slnx"), "Run from the airport-transfer-report project root.");
    Require(Environment.GetEnvironmentVariable("AIRPORT_ALLOW_SYNTHETIC_RESET") == "yes",
        "Set AIRPORT_ALLOW_SYNTHETIC_RESET=yes only for the owned disposable fixture.");
    var connectionString = Environment.GetEnvironmentVariable("AIRPORT_SQL_CONNECTION");
    Require(!string.IsNullOrWhiteSpace(connectionString), "AIRPORT_SQL_CONNECTION is required; no SQL suite was executed.");
    SqlConnectionStringBuilder settings;
    try
    {
        settings = new SqlConnectionStringBuilder(connectionString);
    }
    catch (ArgumentException)
    {
        throw new VerificationException("Invalid SQL connection string; value suppressed.");
    }

    Require(settings.InitialCatalog == "AirportTransferReport_Synthetic", "Refusing a database outside the fixed synthetic fixture.");
    Require(settings.DataSource is "localhost,14333" or "127.0.0.1,14333", "Fixture must use the dedicated loopback port 14333.");
    Require(!settings.IntegratedSecurity && string.IsNullOrEmpty(settings.AttachDBFilename), "Use SQL authentication without attached files.");
    settings.ConnectTimeout = 5;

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
        Driver = typeof(SqlConnection).Assembly.GetName().Version?.ToString(),
        FixtureSha256 = HashText(fixture),
        QuerySha256 = HashText(SqlReportReader.Query),
        ApiAssemblySha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(typeof(ReportApi).Assembly.Location))),
        SeedRows = 415008,
        Settings = "READ COMMITTED; US_ENGLISH; fixed statistics FULLSCAN; no cache reset or query hints"
    };
    await WriteJsonAsync(Path.Combine(artifactDirectory, "identity.json"), identity);

    await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync())
    {
        await using var seed = connection.CreateCommand();
        seed.Transaction = transaction;
        seed.CommandTimeout = 120;
        seed.CommandText = "SET XACT_ABORT ON;\n" + fixture;
        await seed.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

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

    Environment.SetEnvironmentVariable("ConnectionStrings__Reports", settings.ConnectionString);
    await using var app = ReportApi.Create(["--ReportSource=SqlServer"]);
    app.Urls.Clear();
    app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    try
    {
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(60) };
        var results = new List<object>();
        foreach (var test in cases)
        {
            var baseline = await MeasureAsync(connection, test, "legacy", artifactDirectory);
            var optimized = await MeasureAsync(connection, test, "optimized", artifactDirectory);
            Require(baseline.Rows.SequenceEqual(test.Expected), $"{test.Name}: legacy result differs from literal expected rows.");
            Require(optimized.Rows.SequenceEqual(test.Expected), $"{test.Name}: optimized result differs from literal expected rows.");
            var requestPath = FormattableString.Invariant($"/api/reports/daily?from={test.Range.From:yyyy-MM-dd}&to={test.Range.To:yyyy-MM-dd}");
            using var response = await client.GetAsync(requestPath);
            Require(response.StatusCode == HttpStatusCode.OK, $"{test.Name}: real API did not return 200.");
            var apiRows = await response.Content.ReadFromJsonAsync<DailyReport[]>();
            Require(apiRows is not null && apiRows.SequenceEqual(test.Expected), $"{test.Name}: real HTTP API rows differ from expected rows.");
            results.Add(new { test.Name, test.Range, Expected = test.Expected, baseline.LogicalReads, OptimizedLogicalReads = optimized.LogicalReads });
            if (test.Name == "representative-day")
            {
                Require(optimized.LogicalReads < baseline.LogicalReads, "Predeclared representative-day must reduce logical reads; no hints/cache resets permitted.");
            }
        }

        // 重複執行不重設資料，確認 API 讀取沒有改變 fixture。
        using var repeat = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-05");
        Require(repeat.IsSuccessStatusCode && (await repeat.Content.ReadFromJsonAsync<DailyReport[]>())?.SequenceEqual(cases[0].Expected) == true,
            "Repeated API read changed the result.");
        await WriteJsonAsync(Path.Combine(artifactDirectory, "results.json"), results);
    }
    finally
    {
        await app.StopAsync();
    }
}

static async Task<Measurement> MeasureAsync(SqlConnection connection, ReportCase test, string variant, string artifactDirectory)
{
    var messages = new List<string>();
    SqlInfoMessageEventHandler capture = (_, message) => messages.Add(message.Message);
    connection.InfoMessage += capture;
    try
    {
        await using var command = SqlReportReader.CreateCommand(connection, test.Range);
        command.CommandTimeout = 60;
        var statement = variant == "legacy" ? "EXEC dbo.LegacyDailyReport @From, @Through;" : command.CommandText;
        command.CommandText = "SET STATISTICS IO ON; SET STATISTICS XML ON;\n" + statement + "\nSET STATISTICS XML OFF; SET STATISTICS IO OFF;";
        var rows = new List<DailyReport>();
        var plans = new List<XDocument>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                if (reader.FieldCount == 3 && reader.GetName(0) == "ServiceDate")
                {
                    while (await reader.ReadAsync())
                    {
                        rows.Add(new(DateOnly.FromDateTime(reader.GetDateTime(0)), reader.GetInt64(1), reader.GetInt64(2)));
                    }
                }
                else
                {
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

        var prefix = Path.Combine(artifactDirectory, $"{test.Name}-{variant}");
        await File.WriteAllLinesAsync(prefix + ".io.txt", messages);
        for (var i = 0; i < plans.Count; i++)
        {
            await File.WriteAllTextAsync($"{prefix}-{i + 1}.sqlplan", plans[i].ToString());
        }

        XNamespace planNamespace = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        Require(plans.Any(plan => plan.Descendants(planNamespace + "RunTimeCountersPerThread").Any()), $"{test.Name}/{variant}: actual execution plan missing runtime counters.");
        var io = messages.Where(message => message.Contains("Table 'Reservations'", StringComparison.Ordinal)).ToArray();
        var matches = io.SelectMany(message => Regex.Matches(message, @"(?:^|,)\s*logical reads (\d+)(?=,|$)").Cast<Match>()).ToArray();
        Require(matches.Length > 0, $"{test.Name}/{variant}: native STATISTICS IO logical reads unavailable.");
        return new(rows, matches.Sum(match => long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)));
    }
    finally
    {
        connection.InfoMessage -= capture;
    }
}

static string HashText(string value) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
static Task WriteJsonAsync<T>(string path, T value) => File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
static void Require(bool condition, string message)
{
    if (!condition) throw new VerificationException(message);
}

internal sealed record ReportCase(string Name, ReportRange Range, DailyReport[] Expected);
internal sealed record Measurement(List<DailyReport> Rows, long LogicalReads);
internal sealed class VerificationException(string message) : Exception(message);
