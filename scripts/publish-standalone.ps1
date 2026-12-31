[CmdletBinding()]
param(
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/MOSMOS.Desktop/MOSMOS.Desktop.csproj'
$output = Join-Path $root 'artifacts/standalone'
$zip = Join-Path $root "artifacts/MOSMOS-$Runtime-standalone.zip"

if (Test-Path $output) {
    Remove-Item -Recurse -Force $output
}

dotnet publish $project -c $Configuration -r $Runtime --self-contained true -m:1 `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $output
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$exe = Join-Path $output 'MOSMOS.exe'
if (-not (Test-Path $exe)) {
    throw "Publish did not produce $exe"
}

$extraFiles = Get-ChildItem $output | Where-Object { $_.Name -ne 'MOSMOS.exe' }
if ($extraFiles) {
    throw "Standalone output contains unexpected extra files: $($extraFiles.Name -join ', ')"
}

if (Test-Path $zip) {
    Remove-Item -Force $zip
}
Compress-Archive -Path $exe -DestinationPath $zip

# Keep a runnable copy in the repository root so the app can be started without browsing the artifacts folder.
$rootExe = Join-Path $root 'MOSMOS.exe'
Copy-Item -LiteralPath $exe -Destination $rootExe -Force
if (-not (Test-Path $rootExe)) {
    throw "Publish did not copy $rootExe"
}

$sizeMb = [Math]::Round((Get-Item $exe).Length / 1MB, 1)
Write-Host "Standalone executable: $exe ($sizeMb MB)"
Write-Host "Root copy: $rootExe"
Write-Host "Archive: $zip"
