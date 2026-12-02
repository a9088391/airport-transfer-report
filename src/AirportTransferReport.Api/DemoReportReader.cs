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

    public Task<IReadOnlyList<DailyReport>> ReadAsync(ReportRange range, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<DailyReport> rows = Reservations
            .Where(reservation => reservation.ScheduledAt >= range.Start && reservation.ScheduledAt <= range.Through)
            .GroupBy(reservation => DateOnly.FromDateTime(reservation.ScheduledAt))
            .OrderBy(day => day.Key)
            .Select(day => new DailyReport(day.Key, day.LongCount(reservation => !reservation.Cancelled), day.LongCount(reservation => reservation.Cancelled)))
            .ToArray();
        return Task.FromResult(rows);
    }
}
