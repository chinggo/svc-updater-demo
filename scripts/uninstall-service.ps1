param([string]$ServiceName = "DemoSvc")
schtasks /delete /tn "$ServiceName.Updater" /f 2>$null
sc.exe stop $ServiceName
sc.exe delete $ServiceName
Write-Host "$ServiceName 已卸載（檔案目錄請自行刪除）"
