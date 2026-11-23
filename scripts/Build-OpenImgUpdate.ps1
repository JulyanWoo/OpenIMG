[CmdletBinding()]
param([string]$Version = '1.0.4', [switch]$RebuildPackage)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+(?:-[A-Za-z0-9.]+)?$') { throw 'Invalid version.' }
$repoRoot = Split-Path -Parent $PSScriptRoot
$outputRoot = Join-Path $repoRoot "artifacts/updates/$Version"
$packageRoot = Join-Path $outputRoot "OpenIMG-$Version-update-win-x64"
if ((Test-Path -LiteralPath $packageRoot) -and !$RebuildPackage) { throw 'This version already has a package. Choose a new version rather than overwriting it.' }
$payload = Join-Path $packageRoot 'app'
$numericVersion = ($Version -split '-')[0]
& dotnet publish (Join-Path $repoRoot 'src/OpenIMG.App/OpenIMG.App.csproj') -c Release -r win-x64 --self-contained true `
    --artifacts-path (Join-Path $outputRoot 'build') -o $payload `
    "-p:Version=$numericVersion" "-p:AssemblyVersion=$numericVersion.0" "-p:FileVersion=$numericVersion.0" `
    "-p:InformationalVersion=$Version" -p:IncludeSourceRevisionInInformationalVersion=false -p:DebugType=None -p:DebugSymbols=false -p:OpenIMGIncludeLocalModels=false
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
$assemblies = @('OpenIMG.App.dll', 'OpenIMG.Application.dll', 'OpenIMG.Infrastructure.dll', 'OpenIMG.Core.dll') | ForEach-Object {
    @{ name = $_; sha256 = (Get-FileHash -LiteralPath (Join-Path $payload $_) -Algorithm SHA256).Hash }
}
@{ version = $Version; assemblies = @($assemblies) } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $payload 'build-manifest.json') -Encoding UTF8
$files = @(Get-ChildItem -LiteralPath $payload -Recurse -File | ForEach-Object {
    @{ path = $_.FullName.Substring($payload.Length + 1); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
})
@{ version = $Version; files = $files } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $packageRoot 'update-manifest.json') -Encoding UTF8
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Apply-OpenImgUpdate.ps1') -Destination (Join-Path $packageRoot 'Actualizar-OpenIMG.ps1')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Actualizar-OpenIMG.cmd') -Destination (Join-Path $packageRoot 'Actualizar-OpenIMG.cmd')
Copy-Item -LiteralPath (Join-Path $repoRoot "docs/releases/$Version.md") -Destination (Join-Path $packageRoot 'LEEME.md')
foreach ($notice in @('LICENSE', 'LICENSING.md', 'THIRD_PARTY_NOTICES.md')) {
    Copy-Item -LiteralPath (Join-Path $repoRoot $notice) -Destination (Join-Path $packageRoot $notice)
}
$zip = Join-Path $outputRoot "OpenIMG-$Version-update-win-x64.zip"
Compress-Archive -Path (Join-Path $packageRoot '*') -DestinationPath $zip -Force:$RebuildPackage
Get-FileHash -LiteralPath $zip -Algorithm SHA256
Write-Output $zip
