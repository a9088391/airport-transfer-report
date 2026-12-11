using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

// 每列僅表達服務日與目前狀態的 64 位元計數，作為兩種 reader 共用的公開結果。
public sealed record DailyReport(DateOnly ServiceDate, long Valid, long Cancelled);

// 保留已驗證的首尾日期，集中推導 SQL 與範例共用的時間邊界。
public sealed record ReportRange(DateOnly From, DateOnly To)
{
    // 服務時間直接採本地值，以下界當日午夜比對，不額外轉換時區。
    public DateTime Start => From.ToDateTime(TimeOnly.MinValue);

    // 以當日最後一個 tick 包含上界，避免 9999-12-31 加一天溢位。
    public DateTime Through => To.ToDateTime(TimeOnly.MaxValue);

    // 僅接受固定日期格式與正向區間，讓 HTTP 與 reader 共用明確的含首尾範圍。
    public static bool TryParse(string? from, string? to, out ReportRange? range)
    {
        // 失敗時不留下可用範圍；長度、實際日期與順序均通過才建立結果。
        range = null;
        if (from?.Length != 10
            || to?.Length != 10
            || !DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            || !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            || start > end)
        {
            return false;
        }

        // 保留已驗證的日期值，由範圍屬性轉成資料來源使用的時間邊界。
        range = new ReportRange(start, end);
        return true;
    }
}

public interface IReportReader
{
    // 各來源依相同服務時間範圍讀取日報，並尊重請求取消，避免端點依賴特定儲存方式。
    Task<IReadOnlyList<DailyReport>> ReadAsync(ReportRange range, CancellationToken cancellationToken);
}

public sealed class ReportUnavailableException : Exception
{
    // 只攜帶固定訊息，避免資料來源的連線設定與原始例外流入 HTTP 或日誌。
    public ReportUnavailableException() : base("Report database unavailable.") { }
}

// 由 DI 提供連線設定，讓同一 reader 可用於正式 API、HTTP 測試及獨立 SQL 驗證。
public sealed class SqlReportReader(IConfiguration configuration) : IReportReader
{
    // API 與 SQL 驗證工具共用同一份內嵌查詢，避免量測另一份手寫替代品。
    public static string Query { get; } = LoadQuery();

    // 用參數化 SQL 讀取目前狀態計數，並將連線故障轉成不含機密的共用錯誤。
    public async Task<IReadOnlyList<DailyReport>> ReadAsync(ReportRange range, CancellationToken cancellationToken)
    {
        // 沒有連線設定時直接回覆不可用，不嘗試以其他資料來源掩蓋設定錯誤。
        var connectionString = configuration.GetConnectionString("Reports");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ReportUnavailableException();
        }

        try
        {
            // 將設定解析與連線分開處理，連格式錯誤也不附帶可能含密碼的原始例外。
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

            // 開啟、執行及逐列讀取都傳遞請求取消；資源由非同步釋放範圍管理。
            await connection.OpenAsync(cancellationToken);
            await using var command = CreateCommand(connection, range);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var rows = new List<DailyReport>();
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new DailyReport(DateOnly.FromDateTime(reader.GetDateTime(0)), reader.GetInt64(1), reader.GetInt64(2)));
            }

            // 讀完才交付完整結果，不對外暴露仍綁定 SQL 連線的 reader。
            return rows;
        }
        catch (SqlException)
        {
            // 驅動程式若以 SQL 例外表示取消，優先保留原請求的取消語意。
            cancellationToken.ThrowIfCancellationRequested();

            // 對外只回覆固定錯誤，不將連線細節或驅動程式訊息寫入日誌。
            throw new ReportUnavailableException();
        }
    }

    // API 與量測共用查詢及 datetime2(7) 參數，避免日期精度或測量 SQL 不一致。
    public static SqlCommand CreateCommand(SqlConnection connection, ReportRange range)
    {
        var command = connection.CreateCommand();
        command.CommandText = Query;
        command.Parameters.Add(new SqlParameter("@From", SqlDbType.DateTime2) { Scale = 7, Value = range.Start });
        command.Parameters.Add(new SqlParameter("@Through", SqlDbType.DateTime2) { Scale = 7, Value = range.Through });
        return command;
    }

    // 從組件載入唯一的查詢來源；資源缺失視為部署錯誤，不默默換用替代 SQL。
    private static string LoadQuery()
    {
        using var stream = typeof(SqlReportReader).Assembly.GetManifestResourceStream("OptimizedReport.sql")
            ?? throw new InvalidOperationException("Embedded report query is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
