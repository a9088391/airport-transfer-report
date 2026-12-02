-- 由使用者在新建、專用 SQL Server 2022 Developer 容器內執行一次。
-- 不沿用既有同名資料庫，避免把外部資料誤標成可重設的 fixture。
IF ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('MachineName')), N'') <> N'airport-report-synthetic'
    THROW 51000, 'Unexpected SQL Server machine. Use the dedicated synthetic container.', 1;
IF DB_ID(N'AirportTransferReport_Synthetic') IS NOT NULL
    THROW 51000, 'Database already exists. Bootstrap will not adopt or modify it.', 1;
BEGIN TRY
    EXEC(N'CREATE DATABASE AirportTransferReport_Synthetic');
    EXEC(N'USE AirportTransferReport_Synthetic;
        EXEC sys.sp_addextendedproperty @name=N''FixtureOwner'', @value=N''airport-transfer-report/synthetic/v1'';');
END TRY
BEGIN CATCH
    THROW;
END CATCH;
