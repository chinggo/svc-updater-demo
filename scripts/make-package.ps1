# 組建新版服務並打包（開發機執行）
#   .\make-package.ps1 -Version 1.0.1
# 產出：<repo>\out\MyService-<Version>.zip，並列出 SHA256（交付更新源用）
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$OutDir = "$PSScriptRoot\..\out"
)
$ErrorActionPreference = "Stop"

$proj  = Join-Path $PSScriptRoot "..\src\MyService\MyService.csproj"
$stage = Join-Path $env:TEMP "svc-pkg-stage"

Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish $proj -c Release -o $stage --nologo

# 套件清單：Updater 靠它決定目錄名與主程式
@{ version = $Version; entry = "MyService.exe" } | ConvertTo-Json -Compress |
    Set-Content (Join-Path $stage "package.json") -Encoding UTF8

New-Item -ItemType Directory -Force $OutDir | Out-Null
$zip = Join-Path $OutDir "MyService-$Version.zip"
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip -Force

$hash = (Get-FileHash $zip -Algorithm SHA256).Hash
Write-Host "套件：$zip"
Write-Host "SHA256：$hash"
Write-Host "下一步：$InstallDir 的 Updater.exe `"$zip`" --root C:\MySvc --sha256 $hash"
