# 發版打包＋推送更新來源（staging 先導流程見 README §10.1）
# 用法：.\publish-release.ps1 -Version 1.2.3 [-ShareDir \\nas\update 或 HTTP 根目錄]
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$OutDir   = "$PSScriptRoot\..\out",
    [string]$ShareDir = ""   # 更新來源目錄；留空＝只打包不推送
)
$ErrorActionPreference = "Stop"
$pkg = Join-Path $OutDir "MyService-$Version.zip"

# 打包（沿用 make-package；其輸出含套件與 SHA256）
& (Join-Path $PSScriptRoot "make-package.ps1") -Version $Version -OutDir $OutDir
if (-not (Test-Path $pkg)) { throw "打包未完成：$pkg" }

$hash = (Get-FileHash $pkg -Algorithm SHA256).Hash

if ($ShareDir) {
    New-Item -ItemType Directory -Force $ShareDir | Out-Null
    Copy-Item $pkg (Join-Path $ShareDir "MyService-$Version.zip") -Force
    # 排程任務用固定檔名指向最新版：內容換掉＋內部版號換掉，指標自然會動
    Copy-Item $pkg (Join-Path $ShareDir "MyService-latest.zip") -Force
    Write-Host "已推送更新來源：$ShareDir\MyService-latest.zip"
}

Write-Host ""
Write-Host "SHA256：$hash"
Write-Host "建議流程：先 staging 先導一台 → 驗證業務與日誌正常 → 再推正式機"
Write-Host "手動推播：Updater.exe <zip路徑或UNC> --root <安裝根> --sha256 $hash"
Write-Host "注意：versions 目錄只保留最近 3 套，回滾窗口有限（README §10.2）"
