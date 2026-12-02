using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

public sealed record DailyReport(DateOnly ServiceDate, long Valid, long Cancelled);

public sealed record ReportRange(DateOnly From, DateOnly To)
{
    public DateTime Start => From.ToDateTime(TimeOnly.MinValue);

    // 以當日最後一個 tick 包含上界，避免 9999-12-31 加一天溢位。
    public DateTime Through => To.ToDateTime(TimeOnly.MaxValue);

    public static bool TryParse(string? from, string? to, out ReportRange? range)
    {
        range = null;
        if (from?.Length != 10 || to?.Length != 10 ||
            !DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            start > end)
        {
            return false;
        }

        range = new ReportRange(start, end);
        return true;
    }
}

public interface IReportReader
{
    Task<IReadOnlyList<DailyReport>> ReadAsync(ReportRange range, CancellationToken cancellationToken);
}

public sealed class ReportUnavailableException : Exception
{
    public ReportUnavailableException() : base("Report database unavailable.") { }
}

public sealed class SqlReportReader(IConfiguration configuration) : IReportReader
{
    // API 與 SQL 驗證工具共用同一份內嵌查詢，避免量測另一份手寫替代品。
    public static string Query { get; } = LoadQuery();

    public async Task<IReadOnlyList<DailyReport>> ReadAsync(ReportRange range, CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("Reports");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ReportUnavailableException();
        }

        try
        {
            await using var connection = new SqlConnection();
            try
            {
                connection.ConnectionString = connectionString;
            }
            catch (ArgumentException)
            {
                // 設定可能含密碼，沿用固定錯誤且不附帶原始例外。
                throw new ReportUnavailableException();
            }

            await connection.OpenAsync(cancellationToken);
            await using var command = CreateCommand(connection, range);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var rows = new List<DailyReport>();
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new DailyReport(DateOnly.FromDateTime(reader.GetDateTime(0)), reader.GetInt64(1), reader.GetInt64(2)));
            }

            return rows;
        }
        catch (SqlException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 對外只回覆固定錯誤，不將連線細節或驅動程式訊息寫入日誌。
            throw new ReportUnavailableException();
        }
    }

    public static SqlCommand CreateCommand(SqlConnection connection, ReportRange range)
    {
        var command = connection.CreateCommand();
        command.CommandText = Query;
        command.Parameters.Add(new SqlParameter("@From", SqlDbType.DateTime2) { Scale = 7, Value = range.Start });
        command.Parameters.Add(new SqlParameter("@Through", SqlDbType.DateTime2) { Scale = 7, Value = range.Through });
        return command;
    }

    private static string LoadQuery()
    {
        using var stream = typeof(SqlReportReader).Assembly.GetManifestResourceStream("OptimizedReport.sql")
            ?? throw new InvalidOperationException("Embedded report query is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
