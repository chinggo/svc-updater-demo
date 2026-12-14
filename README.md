# svc-updater-demo — Chrome 式自更新 Windows 服務範例（.NET）

> 目標：**更新過程不需要先停服務**。讀檔、驗證、落盤全部在背景完成，
> 生效只剩「子程序重生的毫秒級空檔」，且隨時可一鍵回滾。
> 本機尚未跑過端到端驗證（見「已知問題」），程式碼與腳本以文件為準。

---

## 1. 設計哲學：為什麼這樣設計

Windows 的兩條硬規則決定了一切：

1. **執行中的 exe 不能原地覆蓋或刪除**（image section 鎖定）——所以「換檔」與「換程序」不可能在同一瞬間於原地完成。
2. **但執行中的 exe 可以改名**（同磁碟 rename 允許）——所以「把舊版挪開、新版就位」可行，只是「正在跑的記憶體」仍是舊碼。

Chrome 的答案是把**更新（update）與生效（activation）在時間上分離**：
背景把新版寫進一個「並存版本目錄」、翻轉指標；下次啟動瞬間讀指標即用新版。
本專案把同一招套到 Windows 服務上，差別只在於：服務的啟動者是 SCM（服務控制管理員），
它認死註冊路徑、不認指標。所以需要一個**身份不變的中間人（Launcher）**替 SCM 站崗。

```
SCM ──只管──▶ Launcher.exe（固定路徑，幾乎永不更新）
                 │ 讀 current.json 指標
                 └──拉起──▶ versions\<版本>\MyService.exe（真正的業務，常更新）
```

## 2. 安裝佈局（磁碟視圖）

```
C:\MySvc\                         ← 根目錄＝機器狀態（跨版本存活，更新永不碰）
├── Launcher.exe                  ← SCM 註冊對象；之後所有更新都不用再碰 SCM
├── current.json                  ← 版本指標（唯一事實來源，原子翻轉）
├── appsettings.json              ← ★ 機器配置＋Launcher 設定（"Launcher" 區段；跨版本存活）
├── scripts\                      ← 隨 Launcher 發布附帶的服務管理腳本（註冊/啟動/停止/刪除）
├── logs\                         ← 日誌（NLog/Serilog target 指這裡，見 §2.1）
├── data\                         ← SQLite/佇列檔/快取等運行資料
├── Updater\
│   └── Updater.exe               ← 更新器；放在 versions 外面，本身不隨版更新
└── versions\                     ← 版本內容＝唯讀出廠區（可整批刪除、可回滾）
    ├── 1.0.0\
    │   ├── MyService.exe         ← 業務主程式（entry 由 package.json 指定）
    │   ├── appsettings.json      ← （選填）出廠預設，更新時隨套件被覆蓋
    │   ├── package.json          ← 套件清單 {"version":"1.0.0","entry":"MyService.exe"}
    │   └── ...
    ├── 1.0.1\ ...                ← 新版本放進來，不覆蓋任何舊檔
    └── staging\                  ← 更新中的暫存區（永不直接寫正式目錄）
```

`current.json` 內容（`VersionStore.VersionState`）：

```json
{
  "version": "1.0.1",
  "previousVersion": "1.0.0",
  "nextVersion": "1.0.2",
  "effectiveAt": "2026-12-20T00:00:00+08:00",
  "updatedAt": "2026-12-12T15:30:00+08:00"
}
```

- `previousVersion` 是自動回滾的依據，由翻指標的當下自動記錄。
- `nextVersion` 與 `effectiveAt` 為選填（未排程時不輸出）：可提早將新版放進 `versions\<版本>\` 並預約生效日期／時間；當 `AutoReload=true`（預設）時，`Launcher` 透過 `FileSystemWatcher` 事件監看（平常 0 輪詢）與精準排程喚醒，時間一到（且目標主程式存在）即自動原子翻轉指標並熱切換，期間重開機仍維持原版；直接修改 `version` 也會即時熱切換。若設為 `AutoReload=false`，運行期間不主動換版，僅於下次服務重啟（例如 Windows 重啟排程）時套用新版或到期排程。

### 2.1 主體／配置／資料的放置規則

一句話：**版本目錄＝出廠唯讀區；機器狀態一律放安裝根目錄。**

| 東西 | 放哪 | 更新時會怎樣 |
|---|---|---|
| 主體程式（exe/dll/相依） | `versions\<ver>\`（每版各一份完整副本） | 新版＝新目錄整份落位，永不原地覆蓋 |
| `appsettings.json`（機器配置） | 安裝根目錄 | 完全不動 |
| `appsettings.json`（出廠預設） | `versions\<ver>\`（選填） | 隨新版套件被替換 |
| 日誌（NLog/Serilog 等） | 根目錄 `logs\` | 不動；**放版本目錄會被 Prune 掃除** |
| 運行資料（DB/佇列/快取） | 根目錄 `data\` 或 `ProgramData` | 不動 |
| 祕密（連線字串/金鑰） | 根目錄 `appsettings.Production.json`（NTFS ACL 鎖服務帳戶）或 Windows 憑證/DPAPI | 絕不進套件 |

子程序從環境變數拿到根目錄（Launcher 注入）：

| 環境變數 | 內容 |
|---|---|
| `DEMOSVC_ROOT` | 安裝根目錄（配置/日誌/資料的錨點） |
| `DEMOSVC_VERSION` | 目前執行的版本目錄名 |
| `DEMOSVC_PIPE` | 控制管道名 |

配置兩層式的載入（`src/MyService/Program.cs` 已實作）：`CreateApplicationBuilder`
預設讀「版本目錄」的 `appsettings.json`（＝出廠預設），再補一層「根目錄」的
`appsettings.json` 覆蓋之——後加的 configuration provider 勝出：

```csharp
var svcRoot = Environment.GetEnvironmentVariable("DEMOSVC_ROOT") ?? AppContext.BaseDirectory;
var builder = Host.CreateApplicationBuilder(args);
builder.Configuration
    .AddJsonFile(Path.Combine(svcRoot, "appsettings.json"), optional: true, reloadOnChange: true);
```

這樣升級後你的機器配置還在、新版新增的設定鍵也有出廠預設值可用；
`reloadOnChange: true` 讓改根目錄配置即時生效，不用重啟服務。

### 2.2 Launcher 本身設定（`appsettings.json` 的 `"Launcher"` 區段）

`Launcher.exe` 固定以自身所在目錄（`AppContext.BaseDirectory`）讀取旁邊的 `appsettings.json`，由 `"Launcher"` 區段決定服務身分與要拉起的主程式（預設見 `src/Launcher/appsettings.json`）：

```json
{
  "Launcher": {
    "ServiceName": "DemoSvc",
    "EntryExe": "MyService.exe",
    "AutoReload": true
  }
}
```

- `ServiceName`：Windows 服務名稱，同時決定外部控制管道 `<ServiceName>.ctl`；父子控制管道會自動帶入安裝路徑雜湊（`<ServiceName>.<hash>.child`），避免誤設同名時互相誤發 `STOP`。
- `EntryExe`：`versions\<版本>\` 底下要啟動的主程式檔名（只允許純檔名；漏寫 `.exe` 會自動補全並記錄警告）。
- `AutoReload`（預設 `true`）：`true` 時透過 `FileSystemWatcher` 監看 `current.json`（平常 0 輪詢）並於預約時間精準喚醒熱切換；設為 `false` 時運行期間完全不主動換版，只等下次服務重啟（例如既有的 Windows 重啟排程）或收到 `RESTART` 指令才切換。
- 留空或省略 `ServiceName` 時，自動取**安裝目錄最後一層資料夾名稱**（過濾非法字元後若為空再退回 `DemoSvc`）。
- 內建啟動防呆（非法字元、同目錄重複啟動 Mutex、跨目錄 `ServiceName` 撞管道、以及 `DevCli install` 核對 `--service` 與 `appsettings.json` 一致性）；任何啟動失敗都會**同時寫入 Console、`<根目錄>\logs\launcher-error.log` 與 Windows 事件檢視器**，不會靜默失敗。
- 由於只佔用 `"Launcher"` 區段，可與業務服務的機器配置（如 `ConnectionStrings`、`Logging`）安全共用同一個根目錄 `appsettings.json`。
- 同一台主機要裝多個不同服務時，各自設定不同的 `ServiceName` 即可避免具名管道衝突。

## 3. 元件職責

| 元件 | 專案 | 職責 | 更新頻率 |
|---|---|---|---|
| **Launcher** | `src/Launcher` | 對 SCM 註冊並站崗；讀指標拉起子程序；監看 `current.json`（含預約日期生效）；轉發控制指令；崩潰退避重試；連錯自動回滾 | 幾乎永不（見 §9） |
| **MyService** | `src/MyService` | 真正業務（範例為心跳 worker）；收 STOP 管道優雅退出；支援 `--selfcheck` | 每次發版 |
| **Updater** | `src/Updater` | 讀檔→驗證→staging→更名就位→selfcheck→翻指標→通知重生→掃除舊版 | 偶爾（自包含，獨立於版本） |

### Launcher 內的關鍵類別

- `LauncherOptions`：對應根目錄 `appsettings.json` 的 `"Launcher"` 區段（`ServiceName`、`EntryExe`，推導管道名稱與安裝路徑雜湊，含啟動防呆與三路錯誤提示）。
- `VersionStore`：`current.json` 的讀取、**原子翻轉**與預約日期生效升級（`nextVersion` + `effectiveAt`，見 §2、§5），並依 `EntryExe` 組出目標執行檔路徑。
- `ControlPipes`：兩條具名管道——
  - `<ServiceName>.<hash>.child`（Launcher→子程序，Out）：只有 `STOP` 一詞。斷線自動重建 server。
  - `<ServiceName>.ctl`（預設 `DemoSvc.ctl`，Updater→Launcher，In）：行協定 `RESTART <version>`。
- `ProcessRelauncher`：主迴圈。含 `FileSystemWatcher` 事件監看 `current.json`（平常 0 輪詢；受 `AutoReload` 控制，預約到期或手動改版即時熱切換）、重生策略、回滾策略、優雅停止（見 §6）。

## 4. 一次更新的完整時間軸

```
[排程任務/SYSTEM] Updater.exe MyService-1.0.1.zip --root C:\MySvc --sha256 <hex>
  1. 取得套件（一律檔案形式：本機或 UNC 路徑）
  2. SHA256 驗證（解壓前做，髒檔不進 staging）
  3. 解壓到 versions\staging（含 zip-slip 路徑守衛）
  4. 讀 staging\package.json → 版本號與主程式名
  5. Directory.Move(staging → versions\1.0.1)     ← 同磁碟 rename，原子
  6. 起 versions\1.0.1\MyService.exe --selfcheck  ← 30 秒內 exit 0 才算過
  7. 翻指標：先寫 current.json.tmp，File.Replace   ← 原子；此刻舊版仍在跑
  8. 連 DemoSvc.ctl 管道發 "RESTART 1.0.1"
  9. 掃除 versions\ 舊目錄（保留最近 3 套）

[ Launcher 收到 RESTART ]
 10. 記下目標版本 → 對子程序發 STOP
[ 舊子程序 ]
 11. 收 STOP → IHostApplicationLifetime.StopApplication → Worker drain → exit 0
[ Launcher ]
 12. 主迴圈偵測 exit 0 且非停止 → 依 RESTART 目標 spawn versions\1.0.1\ → 新版在跑
```

任何一步失敗，**指標都還指向舊版**（步驟 7 之前失敗＝完全無感；步驟 8 之後失敗＝
Launcher 的重生/回滾兜底接手）。整個空檔只有 11→12（通常數百毫秒）。

## 5. 一致性設計（為什麼每一步是原子的）

| 動作 | 原子性手段 | 崩潰在中間的後果 |
|---|---|---|
| 解壓新版 | 全部先進 `staging\`，完成後才 `Directory.Move` | 半途崩潰＝staging 殘骸，下次 Updater 開場先刪掉重解 |
| 目錄就位 | 同磁碟 `Directory.Move`＝kernel rename | 不存在「半個版本目錄」 |
| 翻指標 | 寫 `current.json.tmp` → `File.Replace` | 任何讀者讀到的都是完整舊值或完整新值 |
| 重生子程序 | exit 0 → 主迴圈依（指標或 RESTART 目標）重 spawn | Launcher 自己崩潰也有 `sc failure` 自動重啟兜底 |

**冪等性**：同一 zip 重跑 Updater＝覆蓋 staging 與目標目錄再翻一次指標，終端狀態相同；
RESTART 重複送也只是多重生一次。

## 6. 重生與回滾策略（ProcessRelauncher）

- 子程序 exit 0（正常）→ 隔 1 秒依 current.json 重生（防快速跳動的最小間隔）。
- 子程序 exit 42（保留碼 `ExitSelfRestart`）→ 視為自我重啟請求，不計崩潰。
- 子程序非零且「同一版本 60 秒內連錯 3 次」→ `_store.SwitchTo(previousVersion)` **自動回滾**，並重設計數。
- 其餘非零退出 → 指數退避（2^n 秒，上限 30 秒）。
- SCM 停止（`sc stop`）→ 控制管道轉發 `STOP` → 等子程序優雅退出（45 秒兜底硬殺）→ Launcher 才結束。
- 三層逾時由內到外，**外層必須大於內層**：
  子程序 drain（業務自己控制）< Launcher `ShutdownTimeout` 50s < SCM `sc timeout servicespipe` 60s。

## 7. 既有服務怎麼接進來（最重要的一節）

你的服務**不需要重寫**，只加這段（`src/MyService/Program.cs` 中的 ★ 標記）：

```csharp
// 收 Launcher 的 STOP → 優雅退出
static async Task ListenStopPipeAsync(IHostApplicationLifetime lifetime)
{
    var pipeName = Environment.GetEnvironmentVariable("DEMOSVC_PIPE") ?? "DemoSvc.child";
    while (!lifetime.ApplicationStopping.IsCancellationRequested)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In);
            await pipe.ConnectAsync(lifetime.ApplicationStopping);
            using var reader = new StreamReader(pipe);
            while (await reader.ReadLineAsync(lifetime.ApplicationStopping) is { } line)
                if (line.Trim().Equals("STOP", StringComparison.OrdinalIgnoreCase))
                { lifetime.StopApplication(); return; }
        }
        catch (OperationCanceledException) { break; }
        catch { await Task.Delay(500); }   // Launcher 還沒起來：重試
    }
}
```

配套檢查清單：

1. `Program.cs` 加上述管道監聽（或等價實作，如監聽 `SIGTERM`/事件）。
2. 配置與路徑全部錨定根目錄：用環境變數 `DEMOSVC_ROOT`（Launcher 注入）組裝
   配置載入（§2.1 程式碼）與日誌/資料路徑；NLog/Serilog 的 `target` 改指
   `<安裝根目錄>\logs`——放進版本目錄的日誌會隨舊版被掃除。
3. 所有 `BackgroundService` 務必響應 `CancellationToken`，把「停止接新工作」與
   「drain 在途工作」分開處理（見 `Worker.cs` 註解）。
4. 加 `--selfcheck` 指令：只驗證起得來（組態/相依可初始化），**不要綁正式端口**。
5. 每次發版走 `DevCli publish`（或單打包 `DevCli pack`）出 zip（內含 `package.json`），交更新來源託管。
6. 一次性安裝 `DevCli install`；**之後 SCM 永遠不用再動**。
7. 若你的服務目前用 `Hosting.WindowsServices` 直接註冊自己：改由 Launcher 註冊，
   原服務降為子程序（拿掉 `AddWindowsService`）。
8. 在 `<安裝根目錄>\appsettings.json` 的 `"Launcher"` 區段填入你的 `ServiceName` 與 `EntryExe`（見 §2.2），即可沿用同一支 `Launcher.exe`、不需改碼重編。

## 8. 安全模型

| 威脅 | 現況防護 | 生產建議補強 |
|---|---|---|
| 套件被替換 | SHA256 校驗（`--sha256`） | 改驗 Authenticode 簽名（發版憑證釘死），SHA256 只做完整性 |
| zip 路徑穿越 | Updater 內 zip-slip 守衛（解壓目標必須在 staging 下） | 已有，足夠 |
| 任意程式發 RESTART | 具名管道預設同機同權限群組可存取 | 給 `.ctl` 管道指定 PipeSecurity，只允許服務 SID 與 SYSTEM |
| 安裝目錄遭灌檔 | 服務目錄 ACL：`DevCli install` 只授 `NT SERVICE\<服務名>` 對 `versions\`、`current.json` 寫入 | 不要把 Launcher.exe 所在資料夾給一般用戶可寫 |
| 更新來源被替換（惡意換檔） | 更新來源一律檔案：分享 ACL 控管；手動推播可釘 `--sha256` | 來源端加發佈簽名清單（版本+雜湊簽章），updater 只信清單 |

權限分工建議：**Launcher/服務跑一般服務帳戶**（只有 §上表的寫入範圍），
**Updater 由 SYSTEM 排程任務執行**（需要安裝層級寫入時）。兩邊靠 `current.json` 協作，
不必讓業務程序拿到系統級權限。

## 9. 未實作／已知問題（誠實記帳）

1. **端到端已驗證（2026-12-12）**：本機已裝 .NET 10 正式版 runtime（10.0.16），
   console 模式完整跑過 `1.0.0 → 1.0.1 → 1.0.2` 熱換版：SHA256 驗證、selfcheck、
   指標原子翻轉、子程序優雅 STOP drain（exit code=0）後毫秒級重生、同版本冪等重跑略過、
   65 秒浸泡 pid 穩定。驗證過程中揪出並已修復兩個 bug（見 commit 歷史）：
   ①Launcher 把「停止後 45 秒硬殺兜底」誤寫成全局等待上限，會把正常跑了 45 秒的子程序誤殺；
   ②Updater 重推「正在運行的同版本」時會試圖刪除在用的版本目錄而崩潰，已加冪等護欄。
2. **Launcher 本身如何更新**：Launcher 設計成幾乎不變。真要改它時用
   「把執行中的 `Launcher.exe` 改名為 `.old` → 放入新檔 → SCM 重啟」；
   rename 進行中 SCM 仍管舊 image，重啟後即新碼。改動要保守、少動。
3. **無測試專案**：尚未依 ub-mode 紀律補 TDD/CRAP/突變門檻（使用者暫緩）。
   可直測的純邏輯已在結構上預留：`VersionStore`（temp dir 可測）、
   Updater 的 manifest/args 剖析、zip-slip 守衛、`RESTART <v>` 行協定。
4. `ExitSelfRestart(42)` 在子程序端尚無觸發範例（機制在 Launcher 端已實裝）。
5. 監聽型服務想要**零空檔**（非毫秒級）要另走 HttpSys 共用埠或本機反代藍綠，
   不在本範例範圍。

## 10. 快速命令

> **兩類機器、兩類命令。** **建置機**有 SDK 與原始碼，負責建置、發版打包、與產出 `DevCli.exe`；
> **主機（正式機）**只裝 .NET Runtime，一切用**發布出來的 exe**作業（`Launcher.exe`／`Updater.exe`／`MyService.exe`／`DevCli.exe`）。
> 正式主機不裝 SDK，所以不會執行 `dotnet run`／`dotnet build`——真實部署本來就是這樣。

### 建置機（有 SDK＋原始碼）

```powershell
# 建置
dotnet build svc-updater-demo.slnx -c Release

# 發版打包（出含版號的 zip＋SHA256；--share 可順帶推送更新來源）
dotnet run --project tools/DevCli -c Release -- pack --version 1.0.1

# 發布 DevCli.exe 給主機作業用（整個輸出目錄複製到主機或工具共用目錄）
dotnet publish tools/DevCli -c Release -o publish\DevCli
```

### 主機／正式機（只有 .NET Runtime，全用發布 exe）

```powershell
# 初次部署：預建安裝佈局（目錄＋current.json＋初版 package.json；VS 發布步驟見 §10.5）
DevCli.exe init --dir C:\MySvc --version 1.0.0

# 一次性安裝（系統管理員；先 init、再用 VS/發布放入各元件）
DevCli.exe install --dir C:\MySvc --service DemoSvc --zip \\fileserver\update\MyService-latest.zip

# 手動更新一台機器
C:\MySvc\Updater\Updater.exe MyService-1.0.1.zip --root C:\MySvc --sha256 <hex>
# 只看效果不重啟：--no-restart（指標先翻，下次服務啟動生效）

# 預約版本生效時間（提早放進 versions\1.0.2\，指定時間由 Launcher 自動熱切換）
DevCli.exe schedule --dir C:\MySvc --version 1.0.2 --at "2026-12-20 00:00"
# 取消預約
DevCli.exe schedule --dir C:\MySvc --cancel

# 回滾（預設回 previousVersion，或 --target 指定）
DevCli.exe rollback --dir C:\MySvc --service DemoSvc

# 卸載
DevCli.exe uninstall --service DemoSvc
```

若不想在主機額外放 `DevCli.exe`，也可直接使用隨 `Launcher` 一起發布在 `<安裝根目錄>\scripts\` 的 PowerShell 腳本（以系統管理員身分執行；會自動讀取旁邊 `appsettings.json` 的 `Launcher:ServiceName`，亦可加 `-ServiceName <名稱>` 覆寫）：

```powershell
# 在安裝根目錄（如 C:\MySvc）執行：
.\scripts\register-service.ps1    # 註冊服務＋失敗自動重啟＋60s 逾時＋目錄權限
.\scripts\start-service.ps1       # 啟動服務（失敗時自動印出 logs\launcher-error.log）
.\scripts\stop-service.ps1        # 優雅停止服務
.\scripts\unregister-service.ps1  # 停止並移除服務註冊（不刪檔案）
```

> `DevCli.exe` 來自建置機的 `dotnet publish tools/DevCli` 輸出（框架相依——主機只要 .NET 10 Runtime
> 就能跑，跟其他元件一樣）；把整個 `publish\DevCli\` 目錄放到主機（例如 `C:\Tools\DevCli\`），從中呼叫即可。

除錯視角：
- 誰在跑？`type C:\MySvc\current.json` ＋ `tasklist | findstr MyService`
- 為什麼一直重啟？看 Launcher 的 Windows 事件記錄（來源為服務名）：
  異常退出會記「連錯第 N 次」，第 3 次自動回滾並記帳。
- 更新沒生效？多半是 Updater 連線不到 `DemoSvc.ctl`（服務沒跑）→ 指標已翻，重啟服務即生效。

### 10.1 發版 Runbook（Release）

```
[Release 端]
1. 版號紀律：唯一且遞增（1.2.3 或 2026.12.12.1），不重用舊號——
   版本目錄名就是身份，Updater 與 Prune 都靠它判斷新舊
2. DevCli publish --version 1.2.3 [--share \\nas\update]
   → 打包（含 SHA256）；給 --share 就順帶推送「MyService-latest.zip」固定檔名
3. Staging 先導（強烈建議，正式機之前）：
   Updater.exe MyService-1.2.3.zip --root <安裝根> --sha256 <hex>
   看業務日誌與 current.json 都正常，再推正式
4. 正式機二選一：
   a. 自動：排程 Updater 每 N 分鐘讀更新來源的 MyService-latest.zip——內容版號與運行版不同才動作，
      相同則冪等略過（所以「沒新版時它自己晃來晃去但什麼都不做」）
   b. 手動：遠端 PowerShell 對各機跑 Updater.exe（zip 可以是 UNC 路徑，直接讀檔）
5. 觀察：Launcher 日誌應依序出現「RESTART → 收到 STOP → drain → code=0 → 重生」，
   current.json 的 version/previousVersion 正確
6. 記錄：版號＋SHA256 存進 release log——這是回滾目標與查帳依據
```

### 10.2 回滾

| 方式 | 觸發 | 動作 |
|---|---|---|
| 自動 | 同版本 60 秒內連錯 3 次 | Launcher 把指標切回 `previousVersion`（§6） |
| 手動 | 人工判斷有問題 | `DevCli rollback`（預設回 previousVersion，或 `--target` 指定） |

限制與注意：
- `versions\` 只保留最近 3 套（PruneOldVersions）——回滾窗口有限，要留更長就調那個參數；
  需要長期保留某版時，把它複製到 versions 外、指標直接指向該處也可行（Launcher 只認路徑）。
- 手動回滾後 `previousVersion` 語意會交換（指向「被回滾掉的那版」），連續回滾時用
  `-TargetVersion` 明確指定，別依賴 previousVersion 鏈。
- 回滾只換程式，**不動機器狀態**（根目錄配置/資料跨版本共用）——確認新版沒有寫入
  不相容的 schema；有的話回滾前要準備資料降版腳本。

### 10.3 更新來源與完整性驗證的選項

更新來源**一律檔案形式**（沒有 URL 下載）：Updater 的位置參數就是 zip 檔路徑，本機或 UNC 分享皆可；排程任務指向同一個檔案路徑，每隔 N 分鐘重讀一次——換版時檔案內容變了、指標自然會動。

| 更新來源 | Updater 用法 | 適用 |
|---|---|---|
| 本機檔案路徑 | 位置參數直接給 `D:\update\MyService-1.0.1.zip` | 單機、手動推播 |
| 檔案分享（UNC） | 位置參數直接給 `\\fileserver\update\MyService-latest.zip` | 多機；`DevCli publish --share` 負責覆蓋固定檔名推送新版 |

排程式自動輪詢：`DevCli install --zip \\fileserver\update\MyService-latest.zip`（排程任務就是定時對這個路徑跑 Updater）。

完整性驗證三級取捨（誠實記帳——排程＋固定雜湊有個真陷阱）：

| 模式 | 做法 | 取捨 |
|---|---|---|
| 最嚴 | 手動推播時 `--sha256` 釘死雜湊 | 零信任來源，但每台都要人肉對 hash |
| 排程＋釘雜湊 | 發版腳本連同「改寫排程任務參數」一起做：`schtasks /create /f /tn DemoSvc.Updater /tr "\"Updater.exe\" \"\\fileserver\update\MyService-latest.zip\" --root \"C:\MySvc\" --sha256 <新雜湊>\" /sc minute /mo 15 /ru SYSTEM` | 自動且嚴謹；**舊排程釘舊 hash 會被新檔拒絕**，所以發版必須連任務一起重寫 |
| 排程＋信分享 | 排程不傳 `--sha256`，完整性靠分享資料夾的存取控制（ACL）與內網信任 | 最省事；防禦力降為「分享權限控管」，內網可接受 |

### 10.4 多機部署順序（建議）

1. Staging 一台（手動推＋--sha256）→ 觀察至少一個業務週期
2. 正式機分批：先 1 台非關鍵 → 全量；排程模式天然分批（各機輪詢時點不同）
3. 每批之間看 Launcher 日誌與業務指標；有異狀就該批停推＋回滾

### 10.5 初次部署（第一台機器）：建置機產出 → 部署到主機

> 新手圖文版指南（含每個步驟的圖示與常見錯誤排除）：[`docs/vs-deploy-guide.html`](docs/vs-deploy-guide.html)

初次部署的關鍵是分清兩台機器：**建置機**（有原始碼、SDK、VS，負責**產出程式套件**）與**目標主機**（只裝 .NET Runtime，負責**收套件、跑服務**）。建置機連不到主機的檔案系統，「把程式直接發布進主機的 `C:\MySvc`」在正式環境不成立——artifacts 是靠**部署**（共用資料夾／複製）送上主機。依環境分兩種情境：

#### 情境 A：正式多機（建置機 ≠ 主機）——真實生產環境

1. **建置機產出 artifacts**：
   - MyService：`DevCli publish --version 1.0.0 --share \\fileserver\update` → 打包成 zip 並推送「MyService-latest.zip」到共用資料夾（之後每次改版都走這條管線，見 §10.1）。
   - Launcher／Updater：`dotnet publish src\Launcher`、`dotnet publish src\Updater`（或 VS 發布）→ 建置機本機輸出。這兩個是基礎設施元件、幾乎不更新，初次部署時一併送上主機。
2. **主機建立佈局**（系統管理員 PowerShell）：
   ```powershell
   DevCli.exe init --dir C:\MySvc --version 1.0.0
   ```
   預建目錄骨架＋`current.json`＋初版 `versions\1.0.0\package.json`。
3. **部署程式檔到主機**（共用資料夾／複製，由部署者或部署腳本執行；建置機不會、也不能直接寫入主機）：
   - `Launcher.exe` → 主機 `C:\MySvc\Launcher.exe`
   - Updater 發布輸出 → 主機 `C:\MySvc\Updater\`
   - 初版 MyService：把 `MyService-1.0.0.zip` 解壓（或複製建置輸出）→ 主機 `C:\MySvc\versions\1.0.0\`
     ※ 初版程式檔是「部署時放入」的：Updater 的冪等護欄會略過「current.json 已指向的版本」，所以初版不是由 Updater 解壓、而是部署時放入。
4. **主機註冊服務＋更新器排程**（系統管理員 PowerShell）：
   ```powershell
   DevCli.exe install --dir C:\MySvc --service DemoSvc --zip \\fileserver\update\MyService-latest.zip
   ```

#### 情境 B：單機開發／測試（建置機＝目標機）——便利做法，非正式部署方式

當開發機就是目標機時，可用 VS 的「發布」把編譯好的程式直接放進安裝目錄。三個專案已內建發布 profile（`Properties\PublishProfiles\FolderProfile.pubxml`），目標資料夾已設定好，按右鍵→發布→直接按發布即可：

| 專案 | 發布目標（profile 已設定） | 備註 |
|---|---|---|
| Launcher | `C:\MySvc\` | SCM 註冊對象，之後幾乎不更新 |
| Updater | `C:\MySvc\Updater\` | 不進 versions\——避免被 PruneOldVersions 掃除 |
| MyService | `C:\MySvc\versions\1.0.0\` | DeleteExistingFiles=False，保住 init 預建的 package.json |

順序：`DevCli.exe init --dir C:\MySvc --version 1.0.0` → VS 切到 Release、三專案按右鍵→發布 → `DevCli.exe install ...`（同情境 A 第 4 步）。

#### 共同注意事項

- VS 的「發布」本質是「編譯＋複製到資料夾」，只解決「把程式檔就位」這一段；服務註冊（sc create/schtasks）VS 做不了，交給 `DevCli install`。
- MyService 的 profile 目標寫死 `1.0.0`，只用於**初次播種**（單機情境）；之後改版一律走 §10.1（DevCli publish → zip → Updater 自動熱換），不要用 VS 直接覆蓋版本目錄——那繞過了 SHA256／冪等／selfcheck／回滾整條管線。
- 正式環境（建置機 ≠ 主機）**不要**用 VS 發布到 `C:\MySvc`——那目錄在主機上、建置機連不到；artifacts 走共用資料夾／複製部署（情境 A）。
- 套用到既有服務同理：Launcher／Updater 直接用本 repo 的，把 MyService 槽位換成你們的服務 exe（先加 §7 的 STOP 管道與 `--selfcheck`）。

## 11. 與 Chrome 機制的對照

| Chrome | 本範例 |
|---|---|
| `Application\<版本>\` 並存目錄 | `versions\<版本>\` |
| Google Update（獨立程序，Omaha） | `Updater.exe`（SYSTEM 排程） |
| 下次啟動生效（無感） | RESTART 指令即時生效（毫秒級空檔） |
| 復原：指標檔 `chrome_settings` | `current.json` + previousVersion 自動回滾 |
