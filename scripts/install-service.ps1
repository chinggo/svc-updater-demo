# 一次性安裝（以系統管理員 PowerShell 執行）
#   .\install-service.ps1 -InstallDir C:\MySvc -ServiceName DemoSvc
param(
    [string]$InstallDir  = "C:\MySvc",
    [string]$ServiceName = "DemoSvc"
)
$ErrorActionPreference = "Stop"

# 安裝前請先把佈局放到 $InstallDir：
#   $InstallDir\Launcher.exe            （SCM 註冊對象，之後換版不用再動它）
#   $InstallDir\Updater\Updater.exe     （更新器，放 versions 外面）
#   $InstallDir\appsettings.json        （機器配置，跨版本存活；版本目錄裡那份只是出廠預設）
#   $InstallDir\versions\<初號版>\MyService.exe + package.json
#   $InstallDir\current.json            （{"version":"...","previousVersion":null,...}）
if (-not (Test-Path "$InstallDir\current.json")) {
    throw "缺少 $InstallDir\current.json，請先完成安裝佈局（見 README.md）。"
}

# 機器狀態目錄（日誌/資料絕不能放進版本目錄——舊版會被 Prune 掃除）
foreach ($d in "versions", "logs", "data") {
    New-Item -ItemType Directory -Force (Join-Path $InstallDir $d) | Out-Null
}

# 1) 註冊服務：binPath 永遠是 Launcher.exe —— 之後所有更新都不需要再碰 SCM
sc.exe create $ServiceName binPath= "`"$InstallDir\Launcher.exe`"" start= auto
sc.exe description $ServiceName "Chrome 式自更新服務（並存版本目錄 + 常駐 Launcher）"
# 崩潰自動重啟：5 秒 / 10 秒 / 30 秒
sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000
# 停服務時給子程序優雅 drain 的時間（預設 30 秒太短的話）
sc.exe timeout $ServiceName servicespipe= 60000

# 2) 授權服務寫 versions\ 與 current.json（自更新需要；服務以本機服務 SID 執行）
icacls $InstallDir /grant "NT SERVICE\$ServiceName":(OI)(CI)M /T

# 3) 更新器排程：每 15 分鐘由 SYSTEM 執行（換成你們的更新來源 URL；
#    若更新器由 Launcher 內建背景執行緒跑，這步可省略）
schtasks /create /f /tn "$ServiceName.Updater" `
    /tr "`"$InstallDir\Updater\Updater.exe`" --url https://update.example.com/MyService-latest.zip --root $InstallDir" `
    /sc minute /mo 15 /ru SYSTEM

sc.exe start $ServiceName
Write-Host "已安裝並啟動 $ServiceName。手動更新：`"$InstallDir\Updater\Updater.exe`" <zip> --root $InstallDir"
