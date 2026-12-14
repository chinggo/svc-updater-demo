# 啟動 Launcher Windows 服務（需以系統管理員身分執行）
# 用法：
#   .\scripts\start-service.ps1
#   .\scripts\start-service.ps1 -ServiceName MyOrderSvc
param(
    [string]$ServiceName = ""
)

$ErrorActionPreference = "Stop"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "請以「系統管理員身分」開啟 PowerShell 再執行此腳本。"
    exit 1
}

$rootDir = Split-Path -Parent $PSScriptRoot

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

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) {
    Write-Error "找不到 Windows 服務「$ServiceName」，請先執行 .\scripts\register-service.ps1"
    exit 1
}

if ($svc.Status -eq "Running") {
    Write-Host "服務「$ServiceName」已在執行中。" -ForegroundColor Yellow
    exit 0
}

Write-Host "正在啟動服務：$ServiceName ..."
try {
    Start-Service -Name $ServiceName
    $svc.Refresh()
    Write-Host "服務「$ServiceName」狀態：$($svc.Status)" -ForegroundColor Green
}
catch {
    Write-Error "啟動服務「$ServiceName」失敗：$_"
    $errLog = Join-Path $rootDir "logs\launcher-error.log"
    if (Test-Path $errLog) {
        Write-Host "`n--- 最近的錯誤紀錄（$errLog）---" -ForegroundColor Yellow
        Get-Content $errLog -Tail 10
    }
    exit 1
}
