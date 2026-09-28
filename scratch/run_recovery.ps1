$exe = "d:\IdeaProjects\PERSONAL\OpenIMG\src\OpenIMG.App\bin\Debug\net10.0-windows\OpenIMG.App.exe"
$p = Start-Process -FilePath $exe -ArgumentList "--phase4f1-targeted-recovery" -PassThru
Write-Host "Started OpenIMG.App PID: $($p.Id)"
Start-Sleep -Seconds 5
if (Get-Process -Id $p.Id -ErrorAction SilentlyContinue) {
    Write-Host "Process is running (PID $($p.Id))"
} else {
    Write-Host "Process exited early with exit code: $($p.ExitCode)"
}
