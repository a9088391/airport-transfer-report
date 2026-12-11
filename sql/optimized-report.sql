-- 直接以 datetime2(7) 參數篩選含首尾的服務時間，保留可供時間索引使用的條件。
-- 只列有預約的服務日，依目前狀態用 bigint 計數，不依建立日或取消日歸屬。
SELECT CAST(ScheduledAt AS date) AS ServiceDate,
       SUM(CASE WHEN State = 'Valid' THEN CAST(1 AS bigint) ELSE 0 END) AS Valid,
       SUM(CASE WHEN State = 'Cancelled' THEN CAST(1 AS bigint) ELSE 0 END) AS Cancelled
FROM dbo.Reservations
WHERE ScheduledAt >= @From AND ScheduledAt <= @Through
GROUP BY CAST(ScheduledAt AS date)
ORDER BY ServiceDate;
