param(
    [Parameter(Mandatory)]
    [string]$OutputDirectory,
    [Parameter(Mandatory)]
    [string]$NativeDirectory,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $output) {
    throw "The package destination must be a new directory: $output"
}

$targetDirectory = Join-Path $PSScriptRoot 'target'
$nativeRoot = (Resolve-Path -LiteralPath $NativeDirectory).ProviderPath
$nativeHashes = [ordered]@{
    'onnxruntime.dll' = 'B95EFB2113B603BBBF3F191061C5516A871ED546893C820E4F3B7B6C358DBF2A'
    'OpenCvSharpExtern.dll' = '41E6A418637B7992814A668272E3197306F75C01B151DDB24AC2DE183FB9C3F3'
    'opencv_videoio_ffmpeg4130_64.dll' = 'FCC614672159094A35815B7EA2819A648CBF86C30D90C57E8C6BA1432F594548'
}
foreach ($entry in $nativeHashes.GetEnumerator()) {
    $file = Join-Path $nativeRoot $entry.Key
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) {
        throw "Missing pinned native dependency: $file"
    }
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.Value) {
        throw "Unexpected SHA-256 for native dependency: $file"
    }
}

$modelRoot = Join-Path $PSScriptRoot '../models/detection'
$manifestSrc = Join-Path $modelRoot 'model_manifest.json'
$manifest = Get-Content -LiteralPath $manifestSrc -Raw | ConvertFrom-Json
foreach ($name in @($manifest.ClassesFile, $manifest.ModelFile)) {
    if ($name -cnotmatch '^[A-Za-z0-9][A-Za-z0-9_.-]*$') {
        throw "The model manifest must reference a plain file name: $name"
    }
    if (!(Test-Path -LiteralPath (Join-Path $modelRoot $name) -PathType Leaf)) {
        throw "Missing detection asset: $name"
    }
}
if ((Get-FileHash -LiteralPath (Join-Path $modelRoot $manifest.ModelFile) -Algorithm SHA256).Hash -ne $manifest.ModelSha256) {
    throw 'The detection model SHA-256 differs from its manifest.'
}
$profile = $Configuration.ToLowerInvariant()
$cargoArguments = @('build', '--locked', '--no-default-features', '--manifest-path', (Join-Path $PSScriptRoot 'Cargo.toml'),
    '--target-dir', $targetDirectory)
if ($Configuration -eq 'Release') {
    $cargoArguments += '--release'
}
& cargo @cargoArguments
if ($LASTEXITCODE -ne 0) { throw 'OpenIMG Rust build failed.' }

$profileDirectory = Join-Path $targetDirectory $profile
$executable = Join-Path $profileDirectory 'openimg-webview-probe.exe'
$loader = Get-ChildItem -Path (Join-Path $profileDirectory 'build/webview2-com-sys-*/out/x64/WebView2Loader.dll') |
    Select-Object -First 1

if (!$loader -or !(Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw 'The x64 executable or WebView2 loader is missing.'
}

New-Item -ItemType Directory -Path $output | Out-Null
Copy-Item -LiteralPath $executable -Destination (Join-Path $output 'OpenIMG.exe')
Copy-Item -LiteralPath $loader.FullName -Destination $output
foreach ($name in $nativeHashes.Keys) {
    Copy-Item -LiteralPath (Join-Path $nativeRoot $name) -Destination $output
}
$modelsDir = Join-Path $output 'models/detection'
New-Item -ItemType Directory -Path $modelsDir | Out-Null
Copy-Item -LiteralPath $manifestSrc -Destination $modelsDir
foreach ($name in @($manifest.ClassesFile, $manifest.ModelFile)) {
    Copy-Item -LiteralPath (Join-Path $modelRoot $name) -Destination $modelsDir
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../LICENSING.md') -Destination $output
Write-Output $output
