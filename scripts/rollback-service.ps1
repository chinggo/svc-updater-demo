# 手動回滾：把指標切回舊版並重啟服務（自動回滾是 Launcher 的連錯策略，見 README §6）
# 用法：.\rollback-service.ps1 [-InstallDir C:\MySvc] [-ServiceName DemoSvc] [-TargetVersion 1.0.1]
param(
    [string]$InstallDir  = "C:\MySvc",
    [string]$ServiceName = "DemoSvc",
    [string]$TargetVersion = ""   # 不指定＝回滾到 current.json 的 previousVersion
)
$ErrorActionPreference = "Stop"

$curPath = Join-Path $InstallDir "current.json"
$cur = Get-Content $curPath -Raw -Encoding UTF8 | ConvertFrom-Json
$new = if ($TargetVersion) { $TargetVersion } else { $cur.previousVersion }
if (-not $new) { throw "current.json 沒有 previousVersion，請用 -TargetVersion 指定要回到的版本" }
if (-not (Test-Path (Join-Path $InstallDir "versions\$new"))) {
    throw "versions\$new 不存在（可能被 PruneOldVersions 掃除，只保留最近 3 套）"
}

Write-Host "指標 $($cur.version) → $new，重啟服務生效"

# 1) 先停服務（舊版子程序優雅退出）
sc.exe stop $ServiceName | Out-Null

# 2) 原子翻指標（與 Updater 同邏輯：tmp + 換檔）
$obj  = [pscustomobject]@{ version = $new; previousVersion = $cur.version; updatedAt = (Get-Date).ToString("o") }
$json = $obj | ConvertTo-Json -Compress
Set-Content -Path "$curPath.tmp" -Value $json -Encoding UTF8 -NoNewline
Move-Item -Force "$curPath.tmp" $curPath

# 3) 起服務：Launcher 依新指標重生舊版
sc.exe start $ServiceName
Write-Host "回滾完成：服務將以 v$new 運行"
