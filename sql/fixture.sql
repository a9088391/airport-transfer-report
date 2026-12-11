-- 由通過身分檢查的初始化入口或驗證工具載入；身分檢查與交易由呼叫端負責。
-- 初始化只在空庫首次載入；驗證工具則重建既有 fixture，限此處的資料表、索引與程序。
IF OBJECT_ID(N'dbo.Reservations', N'U') IS NOT NULL
    DROP TABLE dbo.Reservations;

-- 以目前狀態與取消時間的一致性約束保存合成預約，服務時間保留 datetime2(7) 精度。
CREATE TABLE dbo.Reservations
(
    ReservationId bigint NOT NULL CONSTRAINT PK_Reservations PRIMARY KEY,
    ScheduledAt datetime2(7) NOT NULL,
    State varchar(9) NOT NULL CONSTRAINT CK_Reservations_State CHECK (State IN ('Valid', 'Cancelled')),
    CreatedAt datetime2(7) NOT NULL,
    CancelledAt datetime2(7) NULL,
    CONSTRAINT CK_Reservations_Cancellation CHECK
        ((State = 'Valid'
            AND CancelledAt IS NULL)
            OR (State = 'Cancelled'
                AND CancelledAt IS NOT NULL))
);

-- 八筆明確邊界分開建立日、取消日與服務日，另涵蓋午夜兩側及最小最大日期。
INSERT dbo.Reservations (ReservationId, ScheduledAt, State, CreatedAt, CancelledAt)
VALUES
 (1, '2026-12-04T23:59:59.9999999', 'Valid', '2026-12-01', NULL),
 (2, '2026-12-05T00:00:00', 'Valid', '2026-12-01', NULL),
 (3, '2026-12-05T10:00:00', 'Cancelled', '2026-12-01', '2026-12-03'),
 (4, '2026-12-05T23:59:59.9999999', 'Valid', '2026-12-02', NULL),
 (5, '2026-12-06T00:00:00', 'Cancelled', '2026-12-02', '2026-12-03'),
 (6, '2026-12-07T12:00:00', 'Valid', '2026-12-01', NULL),
 (7, '0001-01-01T00:00:00', 'Valid', '0001-01-01', NULL),
 (8, '9999-12-31T23:59:59.9999999', 'Cancelled', '9999-12-01', '9999-12-02');

-- 固定 365 天，每天 1000 筆；另在 12/24 增加 50000 筆旺季資料。
WITH Digits AS (SELECT n FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) d(n)),
Numbers AS
(
    SELECT a.n + 10*b.n + 100*c.n + 1000*d.n + 10000*e.n + 100000*f.n AS n
    FROM Digits a CROSS JOIN Digits b CROSS JOIN Digits c
    CROSS JOIN Digits d CROSS JOIN Digits e CROSS JOIN Digits f
)
INSERT dbo.Reservations (ReservationId, ScheduledAt, State, CreatedAt, CancelledAt)
SELECT 100 + n,
       DATEADD(second, (n % 1000)*60, DATEADD(day, n/1000, CAST('2025-01-01' AS datetime2(7)))),
       CASE WHEN n % 5 = 0 THEN 'Cancelled' ELSE 'Valid' END,
       '2024-12-01',
       CASE WHEN n % 5 = 0 THEN CAST('2024-12-02' AS datetime2(7)) END
FROM Numbers WHERE n < 365000;

-- 旺季額外列使用不重複的識別範圍，保留同一取消比例供單日與整週量測。
WITH Digits AS (SELECT n FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) d(n)),
Numbers AS
(
    SELECT a.n + 10*b.n + 100*c.n + 1000*d.n + 10000*e.n AS n
    FROM Digits a CROSS JOIN Digits b CROSS JOIN Digits c CROSS JOIN Digits d CROSS JOIN Digits e
)
INSERT dbo.Reservations (ReservationId, ScheduledAt, State, CreatedAt, CancelledAt)
SELECT 400000 + n, DATEADD(second, n, CAST('2025-12-24' AS datetime2(7))),
       CASE WHEN n % 5 = 0 THEN 'Cancelled' ELSE 'Valid' END,
       '2025-12-01', CASE WHEN n % 5 = 0 THEN CAST('2025-12-02' AS datetime2(7)) END
FROM Numbers WHERE n < 50000;

-- 時間索引涵蓋狀態計數；固定 FULLSCAN 統計，使兩種查詢在同一資料基礎比較。
CREATE INDEX IX_Reservations_ScheduledAt ON dbo.Reservations (ScheduledAt) INCLUDE (State);
UPDATE STATISTICS dbo.Reservations WITH FULLSCAN;

-- 保留以 DATEDIFF 篩選的舊程序作量測基準；動態 SQL 內容與原查詢契約保持一致。
EXEC(N'CREATE OR ALTER PROCEDURE dbo.LegacyDailyReport
    @From datetime2(7), @Through datetime2(7)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CAST(ScheduledAt AS date) AS ServiceDate,
           SUM(CASE WHEN State = ''Valid'' THEN CAST(1 AS bigint) ELSE 0 END) AS Valid,
           SUM(CASE WHEN State = ''Cancelled'' THEN CAST(1 AS bigint) ELSE 0 END) AS Cancelled
    FROM dbo.Reservations
    WHERE DATEDIFF(day, @From, ScheduledAt) >= 0
      AND DATEDIFF(day, ScheduledAt, @Through) >= 0
    GROUP BY CAST(ScheduledAt AS date)
    ORDER BY ServiceDate;
END');
