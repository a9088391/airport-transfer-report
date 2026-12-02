var app = ReportApi.Create(args);
await app.RunAsync();

public static class ReportApi
{
    public static WebApplication Create(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        switch (builder.Configuration["ReportSource"])
        {
            case "Demo":
                builder.Services.AddScoped<IReportReader, DemoReportReader>();
                break;
            case null or "" or "SqlServer":
                builder.Services.AddScoped<IReportReader, SqlReportReader>();
                break;
            default:
                throw new InvalidOperationException("ReportSource must be Demo or SqlServer.");
        }
        var app = builder.Build();
        app.MapGet("/api/reports/daily", async (HttpRequest request, IReportReader reader, CancellationToken cancellationToken) =>
        {
            var from = request.Query["from"];
            var to = request.Query["to"];
            if (from.Count != 1 || to.Count != 1 || !ReportRange.TryParse(from[0], to[0], out var range) || range is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                    title: "日期範圍無效", detail: "from 與 to 必須各提供一個 yyyy-MM-dd 日期，且 from 不得晚於 to。");
            }

            try
            {
                return Results.Ok(await reader.ReadAsync(range, cancellationToken));
            }
            catch (ReportUnavailableException)
            {
                app.Logger.LogWarning("Report database unavailable.");
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "日報暫時無法讀取");
            }
        });
        return app;
    }
}

public partial class Program;
