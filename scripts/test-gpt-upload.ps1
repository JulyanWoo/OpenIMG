[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$build = Join-Path $repoRoot 'artifacts/gpt-upload-reliability/build'
& dotnet build (Join-Path $repoRoot 'eng/OpenIMG.AutomationCandidates') -c Release --artifacts-path $build -v quiet
if ($LASTEXITCODE -ne 0) { throw 'Production-client fixture build failed.' }
$runner = Join-Path $build 'bin/OpenIMG.AutomationCandidates/release/OpenIMG.AutomationCandidates.dll'
foreach ($case in @('attachment-delayed-menu', 'attachment-already-open-menu', 'attachment-remounted-plus', 'normal', 'attachment-no-chooser', 'attachment-generic-input', 'attachment-duplicate-input', 'attachment-ambiguous', 'attachment-directory', 'notification-before-upload', 'three-options-preference', 'viewer-thumbnail', 'wrong-conversation')) {
    & dotnet $runner webview (Join-Path $repoRoot "artifacts/gpt-upload-reliability/final-$case.json") $case
    if ($LASTEXITCODE -ne 0) { throw "Failed: $case. No automatic repeat was performed." }
}
foreach ($case in @('attachment-delayed-menu-sequence', 'attachment-already-open-menu-sequence')) {
    & dotnet $runner provider (Join-Path $repoRoot "artifacts/gpt-upload-reliability/final-$case.json") $case
    if ($LASTEXITCODE -ne 0) { throw "Failed consecutive operations: $case." }
}
