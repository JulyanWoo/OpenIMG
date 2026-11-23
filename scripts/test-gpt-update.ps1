[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$build = Join-Path $repoRoot 'artifacts/chatgpt-november/build'
& dotnet build (Join-Path $repoRoot 'eng/OpenIMG.AutomationCandidates') -c Release --artifacts-path $build -v quiet
if ($LASTEXITCODE -ne 0) { throw 'The production-client fixture runner failed to build.' }
$runner = Join-Path $build 'bin/OpenIMG.AutomationCandidates/release/OpenIMG.AutomationCandidates.dll'
foreach ($case in @('saved-toast', 'saved-error', 'active-warning', 'attachment-generic-input', 'attachment-duplicate-input', 'attachment-ambiguous', 'attachment-directory', 'three-options', 'three-options-preference', 'viewer-thumbnail')) {
    & dotnet $runner webview (Join-Path $repoRoot "artifacts/chatgpt-november/final-$case.json") $case
    if ($LASTEXITCODE -ne 0) { throw "Failed: $case. No automatic repeat was performed." }
}
foreach ($case in @('saved-toast-sequence', 'three-options-preference-sequence')) {
    & dotnet $runner provider (Join-Path $repoRoot "artifacts/chatgpt-november/final-$case.json") $case
    if ($LASTEXITCODE -ne 0) { throw "Failed consecutive operations: $case." }
}
