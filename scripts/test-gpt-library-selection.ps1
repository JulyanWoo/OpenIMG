[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$build = Join-Path $repoRoot 'artifacts/gpt-library-selection/build'
& dotnet build (Join-Path $repoRoot 'eng/OpenIMG.AutomationCandidates') -c Release --artifacts-path $build -v quiet
if ($LASTEXITCODE -ne 0) { throw 'Production-client fixture build failed.' }
$runner = Join-Path $build 'bin/OpenIMG.AutomationCandidates/release/OpenIMG.AutomationCandidates.dll'
foreach ($case in @('attachment-library-choice', 'attachment-shifting-menu', 'attachment-native-menu', 'attachment-library-only', 'attachment-delayed-menu', 'attachment-already-open-menu', 'attachment-remounted-plus', 'attachment-ambiguous', 'notification-before-upload', 'three-options-preference', 'wrong-conversation')) {
    & dotnet $runner webview (Join-Path $repoRoot "artifacts/gpt-library-selection/final-$case.json") $case
    if ($LASTEXITCODE -ne 0) { throw "Failed: $case. No automatic repeat was performed." }
}
foreach ($case in @('attachment-library-choice-sequence', 'attachment-shifting-menu-sequence')) {
    & dotnet $runner provider (Join-Path $repoRoot "artifacts/gpt-library-selection/final-$case.json") $case
    if ($LASTEXITCODE -ne 0) { throw "Failed consecutive operations: $case." }
}
