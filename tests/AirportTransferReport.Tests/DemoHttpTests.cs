using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AirportTransferReport.Tests;

public sealed class DemoHttpTests
{
    // 經實際路由確認明確指定的範例來源，確實依服務日回傳目前狀態計數。
    [Fact]
    public async Task Explicit_demo_reports_scheduled_dates_and_current_state_counts()
    {
        // 用主機設定回呼選取 Demo，不需資料庫也能驗證公開 HTTP 契約。
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ReportSource", "Demo"));
        using var client = factory.CreateClient();

        // 以固定兩天的完整 JSON 驗證日期、欄位名稱、順序與計數。
        using var response = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-06");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[{\"serviceDate\":\"2026-12-05\",\"valid\":2,\"cancelled\":1},{\"serviceDate\":\"2026-12-06\",\"valid\":0,\"cancelled\":1}]",
            await response.Content.ReadAsStringAsync());
    }

    // 含首尾、跨日排序、空結果及極值日期都重讀兩次，避免範例讀取改變資料。
    [Theory]
    [InlineData("2026-12-05", "2026-12-05", "[{\"serviceDate\":\"2026-12-05\",\"valid\":2,\"cancelled\":1}]")]
    [InlineData("2026-12-04", "2026-12-07", "[{\"serviceDate\":\"2026-12-04\",\"valid\":1,\"cancelled\":0},{\"serviceDate\":\"2026-12-05\",\"valid\":2,\"cancelled\":1},{\"serviceDate\":\"2026-12-06\",\"valid\":0,\"cancelled\":1},{\"serviceDate\":\"2026-12-07\",\"valid\":1,\"cancelled\":0}]")]
    [InlineData("2026-12-01", "2026-12-03", "[]")]
    [InlineData("2027-01-01", "2027-01-31", "[]")]
    [InlineData("0001-01-01", "0001-01-01", "[{\"serviceDate\":\"0001-01-01\",\"valid\":1,\"cancelled\":0}]")]
    [InlineData("9999-12-31", "9999-12-31", "[{\"serviceDate\":\"9999-12-31\",\"valid\":0,\"cancelled\":1}]")]
    public async Task Demo_filters_inclusive_service_dates_and_preserves_order_on_repeated_reads(string from, string to, string expected)
    {
        // 每組日期獨立建立 Demo 主機，設定回呼只切換資料來源。
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ReportSource", "Demo"));
        using var client = factory.CreateClient();

        // 對同一份範例資料重複送出請求，兩次都必須符合字面預期。
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await client.GetAsync($"/api/reports/daily?from={from}&to={to}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(expected, await response.Content.ReadAsStringAsync());
        }
    }

    // 範例也必須經過共用的日期檢查，避免切換來源後接受原本無效的輸入。
    [Theory]
    [InlineData("")]
    [InlineData("?from=2026-12-05&to=2026-02-30")]
    [InlineData("?from=2026-12-06&to=2026-12-05")]
    [InlineData("?from=2026-12-05&from=2026-12-05&to=2026-12-06")]
    [InlineData("?from=2026-12-05&to=2026-12-06&to=2026-12-06")]
    public async Task Demo_uses_the_same_date_validation(string query)
    {
        // 用設定回呼選取 Demo，讓錯誤回應與資料庫是否存在無關。
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ReportSource", "Demo"));
        using var client = factory.CreateClient();

        // 缺少、無效、反向與重複參數都須回相同的 Problem Details 格式。
        using var response = await client.GetAsync("/api/reports/daily" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    // 預設及明確的 SQL 模式都不得在缺少資料庫時退回範例，避免掩蓋設定問題。
    [Theory]
    [InlineData("")]
    [InlineData("SqlServer")]
    public async Task Sql_default_and_explicit_selection_require_a_database(string source)
    {
        // 設定回呼固定清空連線，讓測試不受開發機上的外部設定影響。
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ReportSource", source).UseSetting("ConnectionStrings:Reports", ""));
        using var client = factory.CreateClient();

        // 合法日期應走到 SQL reader，並以服務不可用回應缺少設定。
        using var response = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-06");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    // 未知來源應在建立主機時失敗，避免拼錯設定卻啟動到其他資料來源。
    [Fact]
    public async Task Unknown_source_stops_startup()
    {
        // 設定回呼提供不支援的來源，建立 client 時才會觸發實際啟動。
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ReportSource", "Unknown"));

        // 以啟動回呼捕捉固定設定錯誤，確認沒有靜默套用預設值。
        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Equal("ReportSource must be Demo or SqlServer.", exception.Message);
    }
}
