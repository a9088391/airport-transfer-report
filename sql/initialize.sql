-- 僅在固定的專用 SQL Server 上初始化；既有資料不會因啟動而重設。
-- SQL 錯誤須中止交易；寫入前先檢查機器、版本、版本類型與 Linux 平台。
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('MachineName')), N'') <> N'airport-report-synthetic'
    OR ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), N'') NOT LIKE N'%Developer%'
    OR ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')), N'') NOT LIKE N'16.%'
    OR NOT EXISTS (SELECT 1 FROM sys.dm_os_host_info WHERE host_platform = N'Linux')
    THROW 51000, 'Unexpected SQL Server identity. No initialization allowed.', 1;

-- 只在不存在時載入 bootstrap；GO 分批後切換到固定 DB，避免在 master 建 fixture。
IF DB_ID(N'AirportTransferReport_Synthetic') IS NULL
BEGIN
:r /fixture/bootstrap.sql
END;
GO
USE AirportTransferReport_Synthetic;
GO
SET XACT_ABORT ON;
-- ownership 不符就停止；新庫標記前曾中斷時也不自動接管。
IF ISNULL(CONVERT(nvarchar(128), (SELECT value FROM sys.extended_properties
    WHERE class = 0 AND name = N'FixtureOwner')), N'') <> N'airport-transfer-report/synthetic/v1'
    THROW 51000, 'Missing fixture ownership marker. No writes allowed.', 1;

-- 交易持有同名初始化互斥鎖，確保遵守此鎖的初始化程序不會同時建立資料。
-- 驗證工具未使用此鎖，整體 fixture 仍要求唯一資料寫入者。
BEGIN TRANSACTION;
DECLARE @LockResult int;
EXEC @LockResult = sys.sp_getapplock @Resource = N'airport-transfer-report/initialize',
    @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
IF @LockResult < 0
    THROW 51000, 'Another initializer is running. Retry after it finishes.', 1;

-- 已初始化時只驗證標記；不重新載入 fixture，以保留原有資料。
IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'FixtureInitialized')
BEGIN
    IF ISNULL(CONVERT(nvarchar(128), (SELECT value FROM sys.extended_properties
        WHERE class = 0 AND name = N'FixtureInitialized')), N'') <> N'airport-transfer-report/compose/v1'
        THROW 51000, 'Unexpected initialization marker. Existing data preserved.', 1;
END
ELSE
BEGIN
    -- 舊有非空 fixture 交由原驗證工具管理，避免啟動流程接管或重建資料。
    IF EXISTS (SELECT 1 FROM sys.objects WHERE is_ms_shipped = 0)
        THROW 51000, 'Uninitialized database contains objects. Existing data preserved.', 1;
:r /fixture/fixture.sql
    -- schema、資料及初始化標記隨外層交易一起提交，失敗時不留下半完成標記。
    EXEC sys.sp_addextendedproperty @name=N'FixtureInitialized', @value=N'airport-transfer-report/compose/v1';
END;

-- 首次建立與重跑都必須具備必要物件、索引及完整筆數，否則拒絕讓 API 就緒。
IF OBJECT_ID(N'dbo.Reservations', N'U') IS NULL OR OBJECT_ID(N'dbo.LegacyDailyReport', N'P') IS NULL
    THROW 51000, 'Initialized fixture objects are missing. Existing data preserved.', 1;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Reservations') AND name = N'IX_Reservations_ScheduledAt')
    THROW 51000, 'Initialized fixture index is missing. Existing data preserved.', 1;
IF (SELECT COUNT_BIG(*) FROM dbo.Reservations) <> 415008
    THROW 51000, 'Initialized fixture row count differs. Existing data preserved.', 1;
-- 僅在全部檢查通過後提交，並釋放交易所有的初始化鎖。
COMMIT TRANSACTION;

-- 提交後讀回實際身分、標記、筆數及範例日報，供啟動紀錄核對。
SELECT DB_NAME() AS DatabaseName,
    CONVERT(nvarchar(128), SERVERPROPERTY('MachineName')) AS MachineName,
    (SELECT value FROM sys.extended_properties WHERE class = 0 AND name = N'FixtureOwner') AS FixtureOwner,
    (SELECT value FROM sys.extended_properties WHERE class = 0 AND name = N'FixtureInitialized') AS FixtureInitialized,
    (SELECT COUNT_BIG(*) FROM dbo.Reservations) AS SeedRows;
DECLARE @From datetime2(7) = '2026-12-05T00:00:00', @Through datetime2(7) = '2026-12-06T23:59:59.9999999';
:r /fixture/optimized-report.sql
