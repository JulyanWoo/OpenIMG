$logDir = "$env:LOCALAPPDATA\OpenIMG\Logs"
if (Test-Path $logDir) {
    $latestLog = Get-ChildItem -Path $logDir -Filter "*.log" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($latestLog) {
        Write-Host "=== Latest Log: $($latestLog.FullName) ==="
        Get-Content $latestLog.FullName -Tail 25
    }
} else {
    Write-Host "Log directory not found: $logDir"
}

Write-Host "=== Phase4F.1 Target Directory Status ==="
if (Test-Path "d:\IdeaProjects\PERSONAL\OpenIMG\calibration\phase4f1") {
    Get-ChildItem "d:\IdeaProjects\PERSONAL\OpenIMG\calibration\phase4f1" | ForEach-Object {
        Write-Host "Dir/File: $($_.Name)"
    }
}
