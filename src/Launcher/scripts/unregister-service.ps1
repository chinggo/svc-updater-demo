# 移除 Launcher Windows 服務註冊（需以系統管理員身分執行；不刪除磁碟檔案）
# 用法：
#   .\scripts\unregister-service.ps1
#   .\scripts\unregister-service.ps1 -ServiceName MyOrderSvc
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
    Write-Host "Windows 服務「$ServiceName」不存在，無需移除。" -ForegroundColor Yellow
    exit 0
}

if ($svc.Status -ne "Stopped") {
    Write-Host "先停止服務：$ServiceName ..."
    Stop-Service -Name $ServiceName
}

Write-Host "正在移除服務註冊：$ServiceName ..."
& sc.exe delete $ServiceName | Out-Host
if ($LASTEXITCODE -ne 0) { Write-Error "sc delete 失敗（exit=$LASTEXITCODE）"; exit $LASTEXITCODE }

Write-Host "已移除服務「$ServiceName」（安裝目錄檔案未刪除）。" -ForegroundColor Green
