# 註冊 Launcher 為 Windows 服務（需以系統管理員身分執行）
# 用法：
#   .\scripts\register-service.ps1
#   .\scripts\register-service.ps1 -ServiceName MyOrderSvc
param(
    [string]$ServiceName = ""
)

$ErrorActionPreference = "Stop"

# 1) 檢查系統管理員權限
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "請以「系統管理員身分」開啟 PowerShell 再執行此腳本。"
    exit 1
}

$rootDir = Split-Path -Parent $PSScriptRoot
$launcherExe = Join-Path $rootDir "Launcher.exe"
if (-not (Test-Path $launcherExe)) {
    Write-Error "找不到 $launcherExe，請確認 scripts 資料夾位於 Launcher.exe 旁邊。"
    exit 1
}

# 2) 解析服務名稱：參數 > appsettings.json 的 Launcher:ServiceName > 根目錄資料夾名 > DemoSvc
if ([string]::IsNullOrWhiteSpace($ServiceName)) {
    $appSettings = Join-Path $rootDir "appsettings.json"
    if (Test-Path $appSettings) {
        try {
            $cfg = Get-Content $appSettings -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($cfg.Launcher -and -not [string]::IsNullOrWhiteSpace($cfg.Launcher.ServiceName)) {
                $ServiceName = $cfg.Launcher.ServiceName.Trim()
            }
        }
        catch {
            Write-Error "讀取 $appSettings 失敗（JSON 格式可能有誤）：$_"
            exit 1
        }
    }
}
if ([string]::IsNullOrWhiteSpace($ServiceName)) {
    $folder = Split-Path -Leaf $rootDir
    $sanitized = ($folder -replace '[^A-Za-z0-9._-]+', '')
    if ($sanitized.Length -gt 80) { $sanitized = $sanitized.Substring(0, 80) }
    $ServiceName = if ([string]::IsNullOrEmpty($sanitized)) { "DemoSvc" } else { $sanitized }
}

if ($ServiceName -notmatch '^[A-Za-z0-9._-]{1,80}$') {
    Write-Error "服務名稱「$ServiceName」不合法，僅允許 1~80 字元的英數字、點(.)、底線(_)、連字號(-)。"
    exit 1
}

# 3) 檢查是否已註冊
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    Write-Error "Windows 服務「$ServiceName」已存在。若要重新註冊，請先執行 .\scripts\unregister-service.ps1"
    exit 1
}

# 4) 確保必要目錄存在
foreach ($sub in @("versions", "logs", "data")) {
    New-Item -ItemType Directory -Path (Join-Path $rootDir $sub) -Force | Out-Null
}

# 5) 註冊 Windows 服務＋失敗重啟＋60 秒逾時＋目錄權限
Write-Host "正在註冊 Windows 服務：$ServiceName"
Write-Host "  執行檔：$launcherExe"

& sc.exe create $ServiceName binPath= "`"$launcherExe`"" start= auto | Out-Host
if ($LASTEXITCODE -ne 0) { Write-Error "sc create 失敗（exit=$LASTEXITCODE）"; exit $LASTEXITCODE }

& sc.exe description $ServiceName "Chrome 式自更新服務（並存版本目錄＋常駐 Launcher）" | Out-Host
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Host
& sc.exe timeout $ServiceName servicespipe= 60000 | Out-Host
& icacls $rootDir /grant "NT SERVICE\${ServiceName}:(OI)(CI)M" /T /Q | Out-Host

if (-not (Test-Path (Join-Path $rootDir "current.json"))) {
    Write-Warning "尚未偵測到 $rootDir\current.json，啟動服務前請先建立 current.json 並將版本放進 versions\。"
}

Write-Host "註冊完成！請執行 .\scripts\start-service.ps1 啟動服務。" -ForegroundColor Green
