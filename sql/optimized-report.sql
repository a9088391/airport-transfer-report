SELECT CAST(ScheduledAt AS date) AS ServiceDate,
       SUM(CASE WHEN State = 'Valid' THEN CAST(1 AS bigint) ELSE 0 END) AS Valid,
       SUM(CASE WHEN State = 'Cancelled' THEN CAST(1 AS bigint) ELSE 0 END) AS Cancelled
FROM dbo.Reservations
WHERE ScheduledAt >= @From AND ScheduledAt <= @Through
GROUP BY CAST(ScheduledAt AS date)
ORDER BY ServiceDate;
