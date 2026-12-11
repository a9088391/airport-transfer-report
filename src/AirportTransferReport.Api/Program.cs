// 共用可供測試與驗證工具建立的 API，再由正式入口持續處理請求。
var app = ReportApi.Create(args);
await app.RunAsync();

public static class ReportApi
{
    // 集中建立路由與資料來源，讓正式啟動、HTTP 測試及 SQL 驗證沿用同一份契約。
    public static WebApplication Create(string[] args)
    {
        // 預設使用 SQL；範例來源必須明確指定，未知設定直接阻止啟動。
        var builder = WebApplication.CreateBuilder(args);
        switch (builder.Configuration["ReportSource"])
        {
            case "Demo":
                builder.Services.AddScoped<IReportReader, DemoReportReader>();
                break;
            case null
                or ""
                or "SqlServer":
                builder.Services.AddScoped<IReportReader, SqlReportReader>();
                break;
            default:
                throw new InvalidOperationException("ReportSource must be Demo or SqlServer.");
        }

        // 日報僅提供讀取；在同一路由先驗證日期，再將查詢與取消訊號交給所選 reader。
        var app = builder.Build();
        app.MapGet("/api/reports/daily", async (HttpRequest request, IReportReader reader, CancellationToken cancellationToken) =>
        {
            // 重複參數也屬無效輸入，避免被框架合併後以不明確的日期存取資料庫。
            var from = request.Query["from"];
            var to = request.Query["to"];
            if (from.Count != 1
                || to.Count != 1
                || !ReportRange.TryParse(from[0], to[0], out var range)
                || range is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                    title: "日期範圍無效", detail: "from 與 to 必須各提供一個 yyyy-MM-dd 日期，且 from 不得晚於 to。");
            }

            // 只有合法範圍才讀取；正常取消仍由 reader 傳回，不轉成資料庫無法使用。
            try
            {
                return Results.Ok(await reader.ReadAsync(range, cancellationToken));
            }
            catch (ReportUnavailableException)
            {
                // 日誌與回應都使用固定內容，不暴露連線設定或 SQL 原始錯誤。
                app.Logger.LogWarning("Report database unavailable.");
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "日報暫時無法讀取");
            }
        });

        // 呼叫端自行決定啟動時機與連接埠，測試不必啟動正式服務。
        return app;
    }
}

public partial class Program;
