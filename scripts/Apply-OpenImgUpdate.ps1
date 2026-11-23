[CmdletBinding()]
param(
    [string]$InstallDirectory,
    [string]$RuntimeDirectory = (Join-Path $env:LOCALAPPDATA 'OpenIMG'),
    [string]$PayloadDirectory
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($PayloadDirectory)) { $PayloadDirectory = Join-Path $PSScriptRoot 'app' }
if ([string]::IsNullOrWhiteSpace($InstallDirectory)) {
    Add-Type -AssemblyName System.Windows.Forms
    $picker = New-Object System.Windows.Forms.FolderBrowserDialog
    $picker.Description = 'Selecciona la carpeta actual de OpenIMG que contiene OpenIMG.App.dll'
    $picker.ShowNewFolderButton = $false
    $usualInstall = Join-Path $env:LOCALAPPDATA 'Programs\OpenIMG'
    if (Test-Path -LiteralPath (Join-Path $usualInstall 'OpenIMG.App.dll')) { $picker.SelectedPath = $usualInstall }
    if ($picker.ShowDialog() -ne [System.Windows.Forms.DialogResult]::OK) { throw 'Actualizacion cancelada antes de modificar archivos.' }
    $InstallDirectory = $picker.SelectedPath
    $picker.Dispose()
}
$installRoot = [IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\', '/')
$runtimeRoot = [IO.Path]::GetFullPath($RuntimeDirectory)
$payloadRoot = [IO.Path]::GetFullPath($PayloadDirectory)
if (!(Test-Path -LiteralPath (Join-Path $installRoot 'OpenIMG.App.dll') -PathType Leaf)) {
    throw 'Selecciona la carpeta que contiene OpenIMG.App.dll de tu instalacion actual.'
}
if (@(Get-Process | Where-Object { $_.ProcessName -like 'OpenIMG*' }).Count -gt 0) {
    throw 'Cierra todas las ventanas de OpenIMG antes de actualizar. No se modifico la instalacion.'
}

function Resolve-ChildFile([string]$Root, [string]$Relative) {
    if ([IO.Path]::IsPathRooted($Relative)) { throw 'Ruta absoluta en el paquete.' }
    $resolved = [IO.Path]::GetFullPath((Join-Path $Root $Relative))
    if (!$resolved.StartsWith($Root.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Una ruta del paquete intenta salir de su carpeta.'
    }
    $parent = Split-Path -Parent $resolved
    while ($parent.Length -ge $Root.Length) {
        if ((Test-Path -LiteralPath $parent) -and ((Get-Item -LiteralPath $parent).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'No se actualizan archivos a traves de enlaces de directorio.'
        }
        if ($parent -eq $Root) { break }
        $parent = Split-Path -Parent $parent
    }
    if ((Test-Path -LiteralPath $resolved) -and ((Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'No se actualizan enlaces de archivo.'
    }
    return $resolved
}

function Get-Sha256([string]$Path) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($Path)
    try { return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-', '') }
    finally { $stream.Dispose(); $algorithm.Dispose() }
}

$manifest = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'update-manifest.json') | ConvertFrom-Json
$files = @($manifest.files)
if ($files.Count -eq 0) { throw 'El paquete no contiene archivos verificados.' }
$unique = @{}
foreach ($entry in $files) {
    $relative = [string]$entry.path
    if ($relative -match '(^|[\\/])(models|WebView2|logs|Backups)([\\/]|$)|(^|[\\/])settings(?:\.[^\\/]*)?\.json$|\.(?:db|sqlite|sqlite3)(?:-wal|-shm)?$') {
        throw 'El paquete contiene una ruta de datos personales o modelos.'
    }
    $source = Resolve-ChildFile $payloadRoot $relative
    $null = Resolve-ChildFile $installRoot $relative
    if ($unique.ContainsKey($relative)) { throw 'Archivo duplicado en el manifiesto.' }
    $unique[$relative] = $true
    if (!(Test-Path -LiteralPath $source -PathType Leaf) -or (Get-Sha256 $source) -ne $entry.sha256) {
        throw "El paquete esta incompleto o alterado: $relative"
    }
}
foreach ($required in @('OpenIMG.App.exe', 'OpenIMG.App.dll', 'OpenIMG.Application.dll', 'OpenIMG.Infrastructure.dll', 'OpenIMG.Core.dll', 'build-manifest.json')) {
    if (!$unique.ContainsKey($required)) { throw "Falta un archivo obligatorio: $required" }
}

$backupRoot = Join-Path $runtimeRoot ('Backups\Update-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$null = New-Item -ItemType Directory -Path $backupRoot
$settingsPath = Join-Path $runtimeRoot 'settings.json'
$databasePath = Join-Path $runtimeRoot 'openimg.db'
if (Test-Path -LiteralPath $settingsPath -PathType Leaf) {
    Copy-Item -LiteralPath $settingsPath -Destination (Join-Path $backupRoot 'settings.json')
    $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if ($settings.databasePath) {
        if ([string]$settings.databasePath -notmatch '^(?:[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+[\\/])') { throw 'La ruta de la base de datos configurada no es absoluta.' }
        $databasePath = [IO.Path]::GetFullPath([string]$settings.databasePath)
    }
}
$databaseBackup = Join-Path $backupRoot 'database'
$null = New-Item -ItemType Directory -Path $databaseBackup
foreach ($databaseFile in @($databasePath, ($databasePath + '-wal'), ($databasePath + '-shm'))) {
    if (Test-Path -LiteralPath $databaseFile -PathType Leaf) {
        Copy-Item -LiteralPath $databaseFile -Destination (Join-Path $databaseBackup ([IO.Path]::GetFileName($databaseFile)))
    }
}
$databasePath | Set-Content -LiteralPath (Join-Path $backupRoot 'database-original-path.txt') -Encoding UTF8

$applicationBackup = Join-Path $backupRoot 'application'
$null = New-Item -ItemType Directory -Path $applicationBackup
$backedUp = @()
foreach ($entry in $files) {
    $target = Resolve-ChildFile $installRoot $entry.path
    if (Test-Path -LiteralPath $target -PathType Leaf) {
        $backup = Resolve-ChildFile $applicationBackup $entry.path
        $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $backup)
        Copy-Item -LiteralPath $target -Destination $backup
        $backedUp += [string]$entry.path
    }
}
# Preserve shortcuts that point to a renamed OpenIMG apphost from V1.2.
$aliases = @(Get-ChildItem -LiteralPath $installRoot -File -Filter '*.exe' | Where-Object {
    $_.Name -ne 'OpenIMG.App.exe' -and $_.VersionInfo.ProductName -eq 'OpenIMG.App' -and
        $_.VersionInfo.OriginalFilename -in @('OpenIMG.App.exe', 'OpenIMG.App.dll')
})
foreach ($alias in $aliases) {
    Copy-Item -LiteralPath $alias.FullName -Destination (Join-Path $applicationBackup $alias.Name)
    $backedUp += $alias.Name
}
try {
    foreach ($entry in $files) {
        $target = Resolve-ChildFile $installRoot $entry.path
        $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target)
        Copy-Item -LiteralPath (Resolve-ChildFile $payloadRoot $entry.path) -Destination $target -Force
        if ((Get-Sha256 $target) -ne $entry.sha256) { throw "No se pudo verificar $($entry.path)" }
    }
    foreach ($alias in $aliases) { Copy-Item -LiteralPath (Join-Path $payloadRoot 'OpenIMG.App.exe') -Destination $alias.FullName -Force }
}
catch {
    foreach ($relative in $backedUp) {
        Copy-Item -LiteralPath (Resolve-ChildFile $applicationBackup $relative) -Destination (Resolve-ChildFile $installRoot $relative) -Force
    }
    throw "No se completo la actualizacion; los archivos anteriores se restauraron. Respaldo: $backupRoot. $($_.Exception.Message)"
}
Write-Output "Actualizado a $($manifest.version). Respaldo: $backupRoot"
Write-Output 'La base de datos, ajustes, modelos, sesion GPT, originales y resultados existentes se conservaron.'
Write-Output "Abre $(Join-Path $installRoot 'OpenIMG.App.exe') y usa Continuar cola."
