using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AirportTransferReport.Tests;

public sealed class ReportHttpTests
{
    // 由實際 HTTP 驗證所有無效日期先被拒絕，避免錯誤輸入觸發資料來源。
    [Theory]
    [InlineData("")]
    [InlineData("?from=2026-12-05")]
    [InlineData("?to=2026-12-05")]
    [InlineData("?from=&to=2026-12-05")]
    [InlineData("?from=2026-12-05&to=")]
    [InlineData("?from=2026-02-30&to=2026-12-05")]
    [InlineData("?from=2026-12-05&to=2026-02-30")]
    [InlineData("?from=2026-12-06&to=2026-12-05")]
    [InlineData("?from=2026-1-1&to=2026-12-05")]
    [InlineData("?from=2026-12-05&to=2026-1-1")]
    [InlineData("?from=2026-12-05T00:00:00&to=2026-12-05")]
    [InlineData("?from=2026-12-05&to=2026-12-05T00:00:00")]
    [InlineData("?from=%202026-12-05&to=2026-12-05")]
    [InlineData("?from=2026-12-05&to=2026-12-05%20")]
    [InlineData("?from=2026-12-05&from=2026-12-05&to=2026-12-05")]
    [InlineData("?from=2026-12-05&to=2026-12-05&to=2026-12-05")]
    [InlineData("?from=0000-01-01&to=2026-12-05")]
    [InlineData("?from=2026-12-05&to=10000-01-01")]
    public async Task Invalid_dates_are_bad_request_without_database_access(string query)
    {
        // 注入可觀察呼叫次數的 reader，隔離日期驗證與資料庫連線。
        var reader = new StubReader([]);
        await using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();

        // 除了錯誤狀態與格式，也確認 reader 完全未被呼叫。
        using var response = await client.GetAsync("/api/reports/daily" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(0, reader.Calls);
    }

    // 確認合法日期含首尾且保持本地時間精度，最大日期不需再加一天。
    [Theory]
    [InlineData("2026-12-05", "2026-12-05")]
    [InlineData("2024-02-29", "2024-03-01")]
    [InlineData("0001-01-01", "9999-12-31")]
    public async Task Valid_inclusive_range_reaches_reader_and_returns_empty_array(string from, string to)
    {
        // 用空 reader 同時觀察傳入範圍與無資料時的公開結果。
        var reader = new StubReader([]);
        await using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();

        // 路由須回空陣列且只查一次，不能把合法空結果當成錯誤。
        using var response = await client.GetAsync($"/api/reports/daily?from={from}&to={to}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[]", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, reader.Calls);

        // 檢查完整七位小數與 Unspecified，避免遺漏當日最後一個 tick 或額外轉換時區。
        Assert.NotNull(reader.Range);
        Assert.Equal(from + "T00:00:00.0000000", reader
            .Range
            .Start
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
        Assert.Equal(to + "T23:59:59.9999999", reader
            .Range
            .Through
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
        Assert.Equal(DateTimeKind.Unspecified, reader.Range.Start.Kind);
        Assert.Equal(DateTimeKind.Unspecified, reader.Range.Through.Kind);
    }

    // 以字面 JSON 及 DTO 讀回雙重檢查日期與狀態欄位，避免序列化契約漂移。
    [Fact]
    public async Task Report_serializes_date_and_state_counts()
    {
        // reader 固定提供兩天結果，讓斷言只關注 HTTP 序列化。
        var reader = new StubReader([new(new(2026, 12, 5), 2, 1), new(new(2026, 12, 6), 0, 1)]);
        await using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();

        // 同時比對公開文字與可反序列化的列，保留欄位名稱及數值語意。
        using var response = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-06");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[{\"serviceDate\":\"2026-12-05\",\"valid\":2,\"cancelled\":1},{\"serviceDate\":\"2026-12-06\",\"valid\":0,\"cancelled\":1}]",
            await response.Content.ReadAsStringAsync());
        Assert.Equal(reader.Rows, await response.Content.ReadFromJsonAsync<DailyReport[]>());
    }

    // 讀取失敗只影響當次請求；恢復後同一主機必須能正常回應下一次查詢。
    [Fact]
    public async Task Database_failure_returns_sanitized_503_and_next_request_can_recover()
    {
        // 透過既有 reader 邊界模擬不可用，無須實際中斷外部資料庫。
        var reader = new StubReader([]) { Unavailable = true };
        await using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();

        // 失敗回應只提供固定訊息，保留服務不可用的公開契約。
        using var failed = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-05");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Contains("日報暫時無法讀取", await failed.Content.ReadAsStringAsync());

        // 原 reader 恢復後重送讀取，確認沒有永久快取失敗狀態。
        reader.Unavailable = false;
        using var recovered = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-05");
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal("[]", await recovered.Content.ReadAsStringAsync());
        Assert.Equal(2, reader.Calls);
    }

    // 讓真實 SQL reader 解析錯誤設定，確認回應及日誌都不洩漏設定值。
    [Fact]
    public async Task Invalid_sql_configuration_returns_sanitized_503_without_logging_configured_values()
    {
        // host 回呼固定 SQL 來源與無效設定；logging 回呼收集日誌供安全斷言。
        const string connectionString = "NotASqlClientOption=disposable";
        var logs = new CapturedLogs();
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder
                .UseSetting("ReportSource", "SqlServer")
                .UseSetting("ConnectionStrings:Reports", connectionString)
                .ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = factory.CreateClient();

        // 同一設定下先確認輸入驗證仍優先，再以合法日期觸發設定解析失敗。
        using var invalid = await client.GetAsync("/api/reports/daily?from=2026-12-06&to=2026-12-05");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var response = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-05");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        // 固定 Problem Details 只能包含安全錯誤，不得回傳選項名稱或設定值。
        var body = await response.Content.ReadAsStringAsync();
        using var problem = JsonDocument.Parse(body);
        Assert.Equal("日報暫時無法讀取", problem
            .RootElement
            .GetProperty("title")
            .GetString());
        Assert.Equal(503, problem
            .RootElement
            .GetProperty("status")
            .GetInt32());
        Assert.DoesNotContain("NotASqlClientOption", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("disposable", body, StringComparison.OrdinalIgnoreCase);

        // 同樣檢查 logger 輸出，避免只隱藏 HTTP 回應卻從日誌外洩。
        var logText = string.Join('\n', logs.Entries);
        Assert.Contains("Report database unavailable.", logText);
        Assert.DoesNotContain("NotASqlClientOption", logText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("disposable", logText, StringComparison.OrdinalIgnoreCase);
    }

    // 此報表只允許讀取，拒絕寫入方法時也不能觸發 reader。
    [Fact]
    public async Task Endpoint_does_not_offer_booking_writes()
    {
        // 保留可觀察的 reader，確認 HTTP 方法限制在資料來源之前生效。
        var reader = new StubReader([]);
        await using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();

        // 對既有路徑送 POST，確認框架回覆方法不允許且未查資料。
        using var response = await client.PostAsync("/api/reports/daily?from=2026-12-05&to=2026-12-05", null);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(0, reader.Calls);
    }

    // 在 host 與服務設定回呼中替換 reader，讓路由測試可觀察呼叫且不依賴 SQL。
    private static WebApplicationFactory<Program> CreateFactory(StubReader reader) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            // 移除正式註冊後才加入固定實例，避免測試誤用另一個資料來源。
            services.RemoveAll<IReportReader>();
            services.AddSingleton<IReportReader>(reader);
        }));

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        // 所有類別共用此收集器，才能一次核對框架與 API 的日誌是否包含設定值。
        public ILogger CreateLogger(string categoryName) => this;

        // 此測試只收集輸出文字，不需額外配置 scope 資源。
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        // 保留所有等級，避免敏感內容因測試篩選而漏查。
        public bool IsEnabled(LogLevel logLevel) => true;

        // 收集器沒有外部資源，釋放時不需額外動作。
        public void Dispose() { }

        // 同時保留格式化訊息、例外及結構化參數，讓洩漏檢查涵蓋不同記錄方式。
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // 結構化 state 可能藏有未出現在格式化訊息中的值，必須一起收集。
            var arguments = state is IEnumerable<KeyValuePair<string, object?>> values ? string.Join(' ', values) : state?.ToString();
            Entries.Enqueue($"{formatter(state, exception)} {exception} {arguments}");
        }
    }

    // 建構時固定回傳列，並保留可切換的故障狀態，讓各 HTTP 測試控制前提。
    private sealed class StubReader(DailyReport[] rows) : IReportReader
    {
        public DailyReport[] Rows { get; } = rows;
        public int Calls { get; private set; }
        public ReportRange? Range { get; private set; }
        public bool Unavailable { get; set; }

        // 記錄路由傳入值並可切換故障，供無效輸入、序列化及恢復測試共用。
        public Task<IReadOnlyList<DailyReport>> ReadAsync(ReportRange range, CancellationToken cancellationToken)
        {
            // 取消優先於計數，讓 stub 也遵守正式 reader 的取消契約。
            cancellationToken.ThrowIfCancellationRequested();

            // 保留每次實際呼叫的範圍，再依測試指定狀態回覆固定資料或安全錯誤。
            Calls++;
            Range = range;
            if (Unavailable) throw new ReportUnavailableException();
            return Task.FromResult<IReadOnlyList<DailyReport>>(Rows);
        }
    }
}
