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
        var reader = new StubReader([]);
        await using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/reports/daily" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(0, reader.Calls);
    }

    [Theory]
    [InlineData("2026-12-05", "2026-12-05")]
    [InlineData("2024-02-29", "2024-03-01")]
    [InlineData("0001-01-01", "9999-12-31")]
    public async Task Valid_inclusive_range_reaches_reader_and_returns_empty_array(string from, string to)
    {
        var reader = new StubReader([]);
        await using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync($"/api/reports/daily?from={from}&to={to}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[]", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, reader.Calls);
        Assert.NotNull(reader.Range);
        Assert.Equal(from + "T00:00:00.0000000", reader.Range.Start.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
        Assert.Equal(to + "T23:59:59.9999999", reader.Range.Through.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
        Assert.Equal(DateTimeKind.Unspecified, reader.Range.Start.Kind);
        Assert.Equal(DateTimeKind.Unspecified, reader.Range.Through.Kind);
    }

    [Fact]
    public async Task Report_serializes_date_and_state_counts()
    {
        var reader = new StubReader([new(new(2026, 12, 5), 2, 1), new(new(2026, 12, 6), 0, 1)]);
        await using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-06");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[{\"serviceDate\":\"2026-12-05\",\"valid\":2,\"cancelled\":1},{\"serviceDate\":\"2026-12-06\",\"valid\":0,\"cancelled\":1}]",
            await response.Content.ReadAsStringAsync());
        Assert.Equal(reader.Rows, await response.Content.ReadFromJsonAsync<DailyReport[]>());
    }

    [Fact]
    public async Task Database_failure_returns_sanitized_503_and_next_request_can_recover()
    {
        var reader = new StubReader([]) { Unavailable = true };
        await using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();
        using var failed = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-05");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Contains("日報暫時無法讀取", await failed.Content.ReadAsStringAsync());
        reader.Unavailable = false;
        using var recovered = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-05");
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal("[]", await recovered.Content.ReadAsStringAsync());
        Assert.Equal(2, reader.Calls);
    }

    [Fact]
    public async Task Invalid_sql_configuration_returns_sanitized_503_without_logging_configured_values()
    {
        const string connectionString = "NotASqlClientOption=disposable";
        var logs = new CapturedLogs();
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ReportSource", "SqlServer")
                .UseSetting("ConnectionStrings:Reports", connectionString)
                .ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = factory.CreateClient();
        using var invalid = await client.GetAsync("/api/reports/daily?from=2026-12-06&to=2026-12-05");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var response = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-05");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        using var problem = JsonDocument.Parse(body);
        Assert.Equal("日報暫時無法讀取", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(503, problem.RootElement.GetProperty("status").GetInt32());
        Assert.DoesNotContain("NotASqlClientOption", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("disposable", body, StringComparison.OrdinalIgnoreCase);
        var logText = string.Join('\n', logs.Entries);
        Assert.Contains("Report database unavailable.", logText);
        Assert.DoesNotContain("NotASqlClientOption", logText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("disposable", logText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Endpoint_does_not_offer_booking_writes()
    {
        var reader = new StubReader([]);
        await using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();
        using var response = await client.PostAsync("/api/reports/daily?from=2026-12-05&to=2026-12-05", null);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(0, reader.Calls);
    }

    private static WebApplicationFactory<Program> CreateFactory(StubReader reader) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IReportReader>();
            services.AddSingleton<IReportReader>(reader);
        }));

    private sealed class CapturedLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var arguments = state is IEnumerable<KeyValuePair<string, object?>> values ? string.Join(' ', values) : state?.ToString();
            Entries.Enqueue($"{formatter(state, exception)} {exception} {arguments}");
        }
    }

    private sealed class StubReader(DailyReport[] rows) : IReportReader
    {
        public DailyReport[] Rows { get; } = rows;
        public int Calls { get; private set; }
        public ReportRange? Range { get; private set; }
        public bool Unavailable { get; set; }

        public Task<IReadOnlyList<DailyReport>> ReadAsync(ReportRange range, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Range = range;
            if (Unavailable) throw new ReportUnavailableException();
            return Task.FromResult<IReadOnlyList<DailyReport>>(Rows);
        }
    }
}
