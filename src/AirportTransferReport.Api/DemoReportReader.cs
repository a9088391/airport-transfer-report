internal sealed class DemoReportReader : IReportReader
{
    // 對齊 SQL fixture 的八筆邊界預約；範例模式只展示服務日與目前狀態。
    private static readonly (DateTime ScheduledAt, bool Cancelled)[] Reservations =
    [
        (new DateTime(2026, 12, 4).AddDays(1).AddTicks(-1), false),
        (new DateTime(2026, 12, 5), false),
        (new DateTime(2026, 12, 5, 10, 0, 0), true),
        (new DateTime(2026, 12, 5).AddDays(1).AddTicks(-1), false),
        (new DateTime(2026, 12, 6), true),
        (new DateTime(2026, 12, 7, 12, 0, 0), false),
        (DateTime.MinValue, false),
        (DateTime.MaxValue, true)
    ];

    // 以固定記憶體資料呈現和 SQL 相同的服務日與目前狀態，讓範例不依賴資料庫。
    public Task<IReadOnlyList<DailyReport>> ReadAsync(ReportRange range, CancellationToken cancellationToken)
    {
        // 即使沒有外部 I/O，已取消的請求也不繼續彙總。
        cancellationToken.ThrowIfCancellationRequested();

        // 先含首尾篩選服務時間，再依服務日排序；各短查詢分別取得日期與目前狀態筆數。
        IReadOnlyList<DailyReport> rows = Reservations
            .Where(reservation => reservation.ScheduledAt >= range.Start && reservation.ScheduledAt <= range.Through)
            .GroupBy(reservation => DateOnly.FromDateTime(reservation.ScheduledAt))
            .OrderBy(day => day.Key)
            .Select(day => new DailyReport(day.Key, day.LongCount(reservation => !reservation.Cancelled), day.LongCount(reservation => reservation.Cancelled)))
            .ToArray();

        // 保持與 SQL reader 共用的非同步介面，回傳已完成的唯讀結果。
        return Task.FromResult(rows);
    }
}
