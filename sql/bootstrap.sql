-- 由使用者在新建、專用 SQL Server 2022 Developer 容器內執行一次。
-- 不沿用既有同名資料庫，避免把外部資料誤標成可重設的 fixture。
-- 初始化入口亦會在 DB 不存在時載入；先檢查專用機器，拒絕對其他主機建庫。
IF ISNULL(CONVERT(nvarchar(128), SERVERPROPERTY('MachineName')), N'') <> N'airport-report-synthetic'
    THROW 51000, 'Unexpected SQL Server machine. Use the dedicated synthetic container.', 1;
-- 同名 DB 已存在就停止；不把未知所有權的既有資料自動接管。
IF DB_ID(N'AirportTransferReport_Synthetic') IS NOT NULL
    THROW 51000, 'Database already exists. Bootstrap will not adopt or modify it.', 1;
-- 建庫與寫 ownership 標記不是原子操作；兩步間若中斷，後續初始化會拒絕無標記 DB。
BEGIN TRY
    EXEC(N'CREATE DATABASE AirportTransferReport_Synthetic');
    EXEC(N'USE AirportTransferReport_Synthetic;
        EXEC sys.sp_addextendedproperty @name=N''FixtureOwner'', @value=N''airport-transfer-report/synthetic/v1'';');
END TRY
BEGIN CATCH
    -- 保留原始失敗，不自動刪庫或重試，以免破壞仍需人工確認的資料。
    THROW;
END CATCH;
