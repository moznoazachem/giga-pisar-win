# Builds a portable (no-install) Windows archive: GigaPisar.exe, the .NET runtime,
# portable.flag and, optionally, the v4 speech model, all in one folder.
#
#   .\portable.ps1                    # small archive, downloads the model on first run
#   .\portable.ps1 -IncludeModel      # ready-to-use archive with the v4 model included
#
# portable.flag next to GigaPisar.exe makes the app keep settings.json, model\,
# brain\, pisar.log and last.wav in its own folder instead of the user profile.
# Self-update and "Start with Windows" are disabled in portable mode.
param(
    [switch]$IncludeModel,
    [string]$ModelDir = "$env:LOCALAPPDATA\GigaPisar\model",
    [string]$OutputDir = "dist"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $root
try {
    $out = Join-Path $root (Join-Path $OutputDir "portable")
    if (Test-Path $out) { Remove-Item -Recurse -Force $out }
    New-Item -ItemType Directory -Force $out | Out-Null

    dotnet publish "src\GigaPisar.csproj" -c Release -r win-x64 --self-contained true -o $out --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

    New-Item -ItemType File -Path (Join-Path $out "portable.flag") -Force | Out-Null

    if ($IncludeModel) {
        $yaml = Join-Path $ModelDir "v4_rnnt.yaml"
        if (-not (Test-Path $yaml)) {
            throw "The v4 model was not found in '$ModelDir'. Run install first or pass -ModelDir <folder with v4_rnnt.yaml>."
        }
        $modelOut = Join-Path $out "model"
        New-Item -ItemType Directory -Force $modelOut | Out-Null
        Copy-Item (Join-Path $ModelDir "v4_rnnt*") $modelOut -Force
    }

    $zip = Join-Path $root (Join-Path $OutputDir "GigaPisar-Portable-win-x64.zip")
    if (Test-Path $zip) { Remove-Item -Force $zip }
    Compress-Archive -Path (Join-Path $out "*") -DestinationPath $zip -CompressionLevel Optimal
    Write-Host "Portable archive: $zip"
}
finally {
    Pop-Location
}
