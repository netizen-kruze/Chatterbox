#Requires -Version 5.1
# Build the portable Chatterbox zip: self-contained win-x64 publish, zipped
# into releases\Chatterbox-<version>-win-x64.zip, checked, and signed:
# <zip>.manifest.json + <zip>.manifest.sig go beside it and are uploaded
# with it (the in-app updater installs nothing without them).
#
# The private signing key is never in this repository. Its path comes from
# -SigningKey, else $env:CHATTERBOX_SIGNING_KEY, else the default below.
[CmdletBinding()]
param(
  [string]$Configuration = 'Release',
  [string]$SigningKey = $(if ($env:CHATTERBOX_SIGNING_KEY) { $env:CHATTERBOX_SIGNING_KEY } else { Join-Path $env:USERPROFILE 'Claude\Keys\chatterbox-release-signing.pem' }),
  # A local build that will not be published may skip signing.
  [switch]$NoSign
)
$ErrorActionPreference = 'Stop'
$proj = Join-Path $PSScriptRoot 'src\Chatterbox\Chatterbox.csproj'
[xml]$x = Get-Content $proj
$ver = ($x.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if (-not $ver) { throw 'No <Version> in the csproj.' }
$out = Join-Path $PSScriptRoot 'publish'
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
Write-Host "==> Publishing Chatterbox $ver ($Configuration, win-x64, self-contained)" -ForegroundColor Cyan
dotnet publish $proj -c $Configuration -r win-x64 --self-contained -o $out -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
$releases = Join-Path $PSScriptRoot 'releases'
New-Item -ItemType Directory -Force $releases | Out-Null
$zip = Join-Path $releases "Chatterbox-$ver-win-x64.zip"
if (Test-Path $zip) { Remove-Item -Force $zip }
Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip

# The zip must be exactly what the updater and a first-time user expect: a
# single-file Chatterbox.exe at the top and nothing else (no PDB, no stray
# settings, no runtimes folder a publish change might add).
Add-Type -AssemblyName System.IO.Compression.FileSystem
$entries = [System.IO.Compression.ZipFile]::OpenRead($zip)
try { $names = @($entries.Entries | ForEach-Object { $_.FullName }) } finally { $entries.Dispose() }
if ($names.Count -ne 1 -or $names[0] -ne 'Chatterbox.exe') {
  throw "Unexpected zip layout: $($names -join ', ') (expected only Chatterbox.exe)"
}

foreach ($ext in '.manifest.json', '.manifest.sig') { if (Test-Path ($zip + $ext)) { Remove-Item -Force ($zip + $ext) } }
if ($NoSign) {
  Write-Host '==> NOT signed (-NoSign): the in-app updater will refuse this zip' -ForegroundColor Yellow
} else {
  if (-not (Test-Path $SigningKey)) { throw "Signing key not found: $SigningKey (pass -SigningKey, set CHATTERBOX_SIGNING_KEY, or -NoSign for a local build)" }
  $signer = Join-Path $PSScriptRoot 'tools\ReleaseSigner\ReleaseSigner.csproj'
  $shaLine = dotnet run --project $signer -c Release -- sign $zip $ver $SigningKey
  if ($LASTEXITCODE -ne 0) { throw 'signing failed' }
  # The check the app itself makes, with the key built into it.
  dotnet run --project $signer -c Release --no-build -- verify $zip -
  if ($LASTEXITCODE -ne 0) { throw 'the signed zip does not verify against the key built into the app' }
  Write-Host "==> Signed. Release-notes line (read by versions before 1.8): $shaLine" -ForegroundColor Cyan
}
$mb = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "==> Done: $zip ($mb MB)" -ForegroundColor Green
