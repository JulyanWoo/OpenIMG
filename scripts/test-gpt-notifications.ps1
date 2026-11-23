[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$build = Join-Path $repoRoot 'artifacts/chatgpt-notifications/build'
& dotnet build (Join-Path $repoRoot 'eng/OpenIMG.AutomationCandidates') -c Release --artifacts-path $build -v quiet
if ($LASTEXITCODE -ne 0) { throw 'The production-client fixture runner failed to build.' }
$runner = Join-Path $build 'bin/OpenIMG.AutomationCandidates/release/OpenIMG.AutomationCandidates.dll'
foreach ($case in @('notification-unknown', 'notification-quota-text', 'notification-before-upload', 'notification-initial-quota', 'notification-nested', 'notification-busy', 'saved-error', 'rate-limit', 'warning', 'active-warning', 'network')) {
    & dotnet $runner webview (Join-Path $repoRoot "artifacts/chatgpt-notifications/final-$case.json") $case
    if ($LASTEXITCODE -ne 0) { throw "Failed: $case. No automatic repeat was performed." }
}
foreach ($case in @('notification-unknown-sequence', 'notification-before-upload-sequence')) {
    & dotnet $runner provider (Join-Path $repoRoot "artifacts/chatgpt-notifications/final-$case.json") $case
    if ($LASTEXITCODE -ne 0) { throw "Failed consecutive operations: $case." }
}
