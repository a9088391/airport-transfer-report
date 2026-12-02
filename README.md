# 機場接送預約日報

給營運人員依**預約服務日期**查詢的唯讀 .NET 10 Minimal API，使用合成資料展示本機日報查詢。

`GET /api/reports/daily?from=2026-12-05&to=2026-12-06`

```json
[
  { "serviceDate": "2026-12-05", "valid": 2, "cancelled": 1 },
  { "serviceDate": "2026-12-06", "valid": 0, "cancelled": 1 }
]
```

- `from`、`to` 各接受一個 `yyyy-MM-dd` 日期，含首尾兩天，範圍 `0001-01-01` 至 `9999-12-31`。
- 缺少、空白、格式錯誤、不存在的日期、重複參數或反向區間回 `400 application/problem+json`，有效但無資料回 `200 []`。
- 只列有預約的日期，依日期遞增，`valid`／`cancelled` 是查詢時目前狀態的筆數，採 64 位元整數。
- 12/1 建立、12/3 取消、12/5 搭車的預約，只在 12/5 的 `cancelled` 計數。
- SQL 無法讀取時回 `503`，回應與應用程式日誌不包含連線字串或 SQL 原始錯誤。

合成資料直接儲存台灣本地服務時間 `datetime2(7)`。日期上界以當日 `23:59:59.9999999` 比對，避免最大日期加一天溢位。API 使用參數化查詢與 request cancellation token。

## 一行啟動

先安裝並啟動支援 Compose v2 的 Docker。Intel x64 與 Apple Silicon ARM64 都使用相同指令，從此資料夾執行即可。

```sh
docker compose up --build --wait
```

開啟[兩天的範例日報](http://127.0.0.1:5088/api/reports/daily?from=2026-12-05&to=2026-12-06)，會得到上方的 JSON。這條路徑由 Docker 建置 .NET 應用程式，使用 `ReportSource=Demo` 與八筆記憶體合成預約。讀取會依服務時間篩選，再彙總目前狀態。範例涵蓋 2026/12/4 至 12/7、最小日期與最大日期，重新啟動會載入相同內容。

API 只發布在 `127.0.0.1:5088`。若其他專案正在使用 5088，可先停止該專案，或指定另一個本機 port，並在網址使用同一個值。

```sh
AIRPORT_API_PORT=5089 docker compose up --build --wait
```

停止與重新啟動會保留同一個 Compose 專案，移除容器則使用 `down`。

```sh
docker compose stop
docker compose start --wait
docker compose down
```

若啟動失敗，先用 `docker compose ps --all` 與 `docker compose logs api` 查看狀態，修正原因後重跑啟動指令。Docker 的 healthcheck 會讀取實際日報網址，完成等待後即可查詢。範例模式展示 API 契約，SQL 聚合與效能的驗證使用下方原生 x64 流程。

## 建置與 HTTP 測試

本機開發需要 .NET SDK `10.0.403` 相容修補版本。從此資料夾執行。

```sh
dotnet restore AirportTransferReport.slnx
dotnet build AirportTransferReport.slnx --no-restore --disable-build-servers -m:1
dotnet test tests/AirportTransferReport.Tests --no-build --no-restore --disable-build-servers \
  --logger 'trx;LogFileName=http.trx' --results-directory artifacts
dotnet format AirportTransferReport.slnx --no-restore --verify-no-changes
```

若本機 NuGet cache 已具備全部相依套件，可使用 `dotnet restore AirportTransferReport.slnx --source "$HOME/.nuget/packages"` 離線還原。此專案使用 `Microsoft.Data.SqlClient 7.1.2`。

HTTP 測試透過 ASP.NET Core `WebApplicationFactory` 執行實際路由、驗證、序列化與錯誤回覆，並直接驗證範例的日期篩選與計數。SQL reader 的連線失敗、後續恢復與路由錯誤透過既有 DI 邊界驗證。SQL 聚合、索引、效能與 loopback Kestrel 由獨立驗證工具執行。

一般 `dotnet run` 的預設來源是 `SqlServer`。設定 `ReportSource=Demo` 可明確啟用範例模式，其他未知值會中止啟動。SQL 連線未設定或無法讀取時回 `503`。

## 原生 x64 SQL Server 流程

需要原生 **x64 Linux** Docker 主機及 SQL Server 2022 Developer 的執行資源。先用 `docker info --format '{{.Architecture}}'` 確認主機為 `x86_64`，並確認 Docker context 屬於自己的專用環境、5088 與 14333 可用。SQL Server ARM 模擬執行仍待獨立驗證。

`compose.sql.yaml` 沿用官方 `mcr.microsoft.com/mssql/server:2022-latest`，SQL 只發布在 `127.0.0.1:14333`。在 Bash 互動輸入符合 SQL Server 強度要求的密碼後，單一 Compose 命令會依序等待 SQL、初始化 synthetic DB、啟動 API。密碼只供這個本機 disposable fixture 使用，請選擇英文字母、數字與 `!`、`_` 等連線字串安全字元。

```bash
read -s -p 'SQL fixture password ' AIRPORT_SQL_PASSWORD
export AIRPORT_SQL_PASSWORD
docker compose -f compose.yaml -f compose.sql.yaml up --build --detach --wait --wait-timeout 180
```

開啟[相同的範例日報](http://127.0.0.1:5088/api/reports/daily?from=2026-12-05&to=2026-12-06)確認 `2/1` 與 `0/1` 計數。也可讀取啟動紀錄，確認資料庫、機器、所有權、初始化標記、415,008 筆總數與兩天報表。

```sh
docker compose -f compose.yaml -f compose.sql.yaml logs sql-init
```

初始化重用 `sql/bootstrap.sql` 與 `sql/fixture.sql`。新資料庫固定為 `AirportTransferReport_Synthetic`，機器名稱固定為 `airport-report-synthetic`，並檢查 SQL Server 2022、Developer 與 Linux 身分。資料庫必須具有 `FixtureOwner=airport-transfer-report/synthetic/v1`。首次建立 schema、寫入資料與 `FixtureInitialized=airport-transfer-report/compose/v1` 在同一個交易完成，並以交易鎖防止兩個初始化程序同時寫入。

再次執行啟動指令會保留已初始化的資料，檢查初始化標記、資料表、程序、索引與總筆數，再讓 API 就緒。既有無所有權標記、初始化標記不符、缺少必要物件或總數不同的資料庫會拒絕啟動。舊流程建立的非空資料庫若缺少初始化標記，也會保留資料並拒絕自動接管。

初始化失敗時先查看 `sql-init` 與 `sql` 日誌。交易中斷會回滾 schema、資料與初始化標記，原因排除後重跑同一條 `up` 指令。若資料庫建立後、所有權標記寫入前中斷，後續啟動會拒絕該資料庫。請先確認容器與資料完全屬於這個可丟棄的專案，再以以下指令移除容器並重新建立。此專案的 SQL 容器使用容器內資料，`down` 會刪除其中的 synthetic DB。

```sh
docker compose -f compose.yaml -f compose.sql.yaml down
docker compose -f compose.yaml -f compose.sql.yaml up --build --detach --wait --wait-timeout 180
```

一般暫停與恢復使用以下指令，SQL 資料保留於原容器。切換回範例模式前，先停止並移除 SQL 流程的容器，再使用第一節的指令。

```sh
docker compose -f compose.yaml -f compose.sql.yaml stop
docker compose -f compose.yaml -f compose.sql.yaml up --detach --wait --wait-timeout 180
```

此 fixture 僅供單一使用者循序操作。執行期間請維持唯一資料寫入者，讓其他程序只透過唯讀 API 查詢。`sa` 與 `TrustServerCertificate=True` 適用於這個本機 disposable container。

## SQL 正確性與效能驗證

啟動上方 SQL 流程後，在同一個 Bash shell 設定工具連線。以互動輸入整條連線字串，避免 shell history 保存密碼。

```bash
# 格式 Server=127.0.0.1,14333;Database=AirportTransferReport_Synthetic;User ID=sa;Password=<你的密碼>;Encrypt=True;TrustServerCertificate=True
read -s -p 'SQL fixture connection string ' AIRPORT_SQL_CONNECTION
export AIRPORT_SQL_CONNECTION
export AIRPORT_ALLOW_SYNTHETIC_RESET=yes
dotnet run --project tools/AirportTransferReport.Verification --no-build --no-restore -- sql
dotnet run --project tools/AirportTransferReport.Verification --no-build --no-restore -- sql
```

工具在任何 fixture 寫入前，檢查固定 loopback port、資料庫、機器、SQL Server 2022 Developer/Linux 與 ownership 標記。缺少設定、服務或身分檢查失敗均以非零結束。通過檢查的專用資料庫會在交易內重建 `dbo.Reservations` 與 `dbo.LegacyDailyReport`，失敗時回滾，保留資料庫本身與全域快取。連續兩次執行會保留兩份驗證輸出。

`sql/fixture.sql` 每次產生相同的 415,008 筆合成資料，含 8 筆明確邊界資料、2025 年每天 1,000 筆與 12/24 額外 50,000 筆。涵蓋服務午夜前後、建立與取消日期不同、空區間與最小最大日期。索引 `IX_Reservations_ScheduledAt` 以 `ScheduledAt` 為 key，涵蓋 `State`，並用 `FULLSCAN` 更新統計資訊。

工具依序執行舊程序與 API **同一份內嵌 SQL**，使用相同連線、資料與 `datetime2(7)` 參數，逐列與獨立的字面預期值比對，另啟動臨時 loopback Kestrel 驗證真實 HTTP 回應。案例包含單日、跨日順序、空結果、建立與取消日、日期兩端與旺季日週。預先指定 `2025-07-01` 單日的最佳化查詢 logical reads 必須低於舊程序，否則整個工具失敗。舊程序使用 `DATEDIFF` predicate，最佳化版本使用直接時間範圍，保留 SQL Server 預設查詢計畫選擇。

每次輸出到 `artifacts/sql-<UTC>/`。

- `identity.json` 保存 SQL 版本、driver/runtime、fixture 與實際 API query/assembly SHA-256，密碼會排除。
- `*.io.txt` 保存 SQL Server 原生 `STATISTICS IO` 訊息。
- `*.sqlplan` 保存 `STATISTICS XML` 實際執行計畫，必須含 runtime counters。
- `results.json` 在全部案例成功後寫入，含預期列與兩種查詢的 logical reads。
- `failure.txt` 保存失敗原因，程序 exit code 為 1，部分 artifact 仍代表未完成。

SQL Server 實際版本會寫入 artifact，`2022-latest` 是可更新標籤，跨版本結果需分開比較。驗證結束後可用上一節的 `down` 指令移除這個專案的容器與 synthetic DB。

使用本機 SDK 直接啟動 SQL API 的方式如下，按 Ctrl+C 正常停止。重新啟動 API 會保留 SQL 資料。

```sh
export ConnectionStrings__Reports="$AIRPORT_SQL_CONNECTION"
dotnet run --project src/AirportTransferReport.Api --no-build --no-restore -- --urls http://127.0.0.1:5088
```

## GitHub Actions

`.github/workflows/verify.yaml` 供此資料夾作為 repository root 時使用。Workflow 在原生 x64 Ubuntu runner 上執行 build、HTTP 測試與 format，產生當次專用的隨機 SQL 密碼，沿用同一組 SQL Compose 指令，重跑初始化與兩次驗證工具，以 workflow artifact 保留兩份 SQL 證據，最後停止該 fixture。

[本次 x64 CI](https://github.com/a9088391/airport-transfer-report/actions/runs/46827574207) 已成功完成。此次使用修正後尚未提交的來源快照，透過 SHA-256 manifest 核對來源，執行同一組 Compose 與驗證工具，另驗證 SQL 請求取消及後續恢復。上述 workflow 採一般 checkout 流程，提交後仍需由實際提交觸發確認。

## 驗證範圍

2026/12/2 已在 ARM macOS 的乾淨來源副本，以原生 ARM64 Docker 建置並啟動範例。實際 HTTP 已確認兩天計數 `2/1` 與 `0/1`、空結果 `[]`、反向區間 `400`，並完成重複啟動與容器清理。修正後本機 HTTP 測試 40 項通過，build 為零警告與零錯誤，format 檢查通過。

原生 x64 CI 使用 SQL Server 2022 `16.0.4325.4`，首次啟動、初始化重跑與容器清理均成功，HTTP 測試 40 項全數通過。兩次 SQL 驗證各通過 9 個案例，涵蓋舊程序、最佳化查詢與實際 HTTP 結果比對，並保留原生 `STATISTICS IO` 與含 runtime counters 的實際執行計畫。

回歸測試已確認錯誤連線設定回覆固定 `503`，回應與日誌保留安全錯誤內容。x64 CI 在外部環境設定 `ReportSource=Demo` 時，驗證工具仍使用 SQL Server。獨立取消探測先確認查詢受到 SQL 鎖阻擋，再取消請求並確認取消訊號，解除鎖後的下一次日報仍回覆 `valid=2`、`cancelled=1`。

以下 logical reads 是本次 415,008 筆合成資料、指定 SQL 版本與查詢區間的量測。

| 案例 | 舊程序 | 最佳化第一次 | 最佳化第二次 |
| --- | --- | --- | --- |
| 代表日 `2025-07-01` | 1643 | 8 | 8 |
| 旺季日 `2025-12-24` | 1643 | 206 | 206 |
| 旺季週 `2025-12-20` 至 `2025-12-26` | 1643 | 229 | 230 |

範例模式與 SQL Server 的驗證證據分開保存。各次實際命令、結果與來源身分以交付紀錄及 CI artifact 為準。
