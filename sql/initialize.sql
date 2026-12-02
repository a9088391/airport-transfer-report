-- 僅在固定的專用 SQL Server 上初始化；既有資料不會因啟動而重設。
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('MachineName')), N'') <> N'airport-report-synthetic'
    OR ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), N'') NOT LIKE N'%Developer%'
    OR ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')), N'') NOT LIKE N'16.%'
    OR NOT EXISTS (SELECT 1 FROM sys.dm_os_host_info WHERE host_platform = N'Linux')
    THROW 51000, 'Unexpected SQL Server identity. No initialization allowed.', 1;

IF DB_ID(N'AirportTransferReport_Synthetic') IS NULL
BEGIN
:r /fixture/bootstrap.sql
END;
GO
USE AirportTransferReport_Synthetic;
GO
SET XACT_ABORT ON;
IF ISNULL(CONVERT(nvarchar(128), (SELECT value FROM sys.extended_properties
    WHERE class = 0 AND name = N'FixtureOwner')), N'') <> N'airport-transfer-report/synthetic/v1'
    THROW 51000, 'Missing fixture ownership marker. No writes allowed.', 1;

BEGIN TRANSACTION;
DECLARE @LockResult int;
EXEC @LockResult = sys.sp_getapplock @Resource = N'airport-transfer-report/initialize',
    @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
IF @LockResult < 0
    THROW 51000, 'Another initializer is running. Retry after it finishes.', 1;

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
    EXEC sys.sp_addextendedproperty @name=N'FixtureInitialized', @value=N'airport-transfer-report/compose/v1';
END;

IF OBJECT_ID(N'dbo.Reservations', N'U') IS NULL OR OBJECT_ID(N'dbo.LegacyDailyReport', N'P') IS NULL
    THROW 51000, 'Initialized fixture objects are missing. Existing data preserved.', 1;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Reservations') AND name = N'IX_Reservations_ScheduledAt')
    THROW 51000, 'Initialized fixture index is missing. Existing data preserved.', 1;
IF (SELECT COUNT_BIG(*) FROM dbo.Reservations) <> 415008
    THROW 51000, 'Initialized fixture row count differs. Existing data preserved.', 1;
COMMIT TRANSACTION;

SELECT DB_NAME() AS DatabaseName,
    CONVERT(nvarchar(128), SERVERPROPERTY('MachineName')) AS MachineName,
    (SELECT value FROM sys.extended_properties WHERE class = 0 AND name = N'FixtureOwner') AS FixtureOwner,
    (SELECT value FROM sys.extended_properties WHERE class = 0 AND name = N'FixtureInitialized') AS FixtureInitialized,
    (SELECT COUNT_BIG(*) FROM dbo.Reservations) AS SeedRows;
DECLARE @From datetime2(7) = '2026-12-05T00:00:00', @Through datetime2(7) = '2026-12-06T23:59:59.9999999';
:r /fixture/optimized-report.sql
