<#
.SYNOPSIS
  Builds the Windows installer from the portable ZIP that package-release.ps1 made:

    dist\Baddel-<version>-windows-x64-setup.exe
    dist\Baddel-<version>-windows-x64-setup.exe.sha256

  The installer contains exactly the files of the ZIP (the same Baddel.exe), and
  installs them for the current user only, without administrator rights. See
  windows\installer\Baddel.iss for what it does.

.PARAMETER Version
  The version of the ZIP to wrap. Defaults to the VERSION file.

.PARAMETER Iscc
  Path to Inno Setup 6's ISCC.exe. Defaults to the one on PATH, or the standard
  install location.

.NOTES
  Like the ZIP, the installer is not code-signed unless BADDEL_SIGN_THUMBPRINT
  names a code-signing certificate (signtool.exe on PATH); SmartScreen may then
  warn before it runs. Signing is separate from the update manifest: see
  docs/UPDATES.md.
#>
param([string]$Version = "", [string]$Iscc = "")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $Version) { $Version = (Get-Content (Join-Path $root "VERSION") -Raw).Trim() }
$dist = Join-Path $root "dist"
$name = "Baddel-$Version-windows-x64"
$zip = Join-Path $dist "$name.zip"
if (-not (Test-Path $zip)) { throw "Run windows\scripts\package-release.ps1 first: $zip is missing." }

if (-not $Iscc) {
  $onPath = Get-Command ISCC.exe -ErrorAction SilentlyContinue
  $Iscc = if ($onPath) { $onPath.Source } else { Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe" }
}
if (-not (Test-Path $Iscc)) { throw "Inno Setup 6 (ISCC.exe) was not found. Install it, for example: choco install innosetup" }

$work = Join-Path ([IO.Path]::GetTempPath()) ("baddel-installer-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force $work | Out-Null
try {
  Expand-Archive -Path $zip -DestinationPath $work
  $source = Join-Path $work $name
  # The ZIP's own checksums must hold before its files are wrapped again.
  foreach ($line in Get-Content (Join-Path $source "SHA256SUMS.txt")) {
    $hash, $file = $line -split "  ", 2
    if ((Get-FileHash (Join-Path $source $file) -Algorithm SHA256).Hash.ToLower() -ne $hash) { throw "the ZIP's checksum for $file does not hold" }
  }
  $setup = Join-Path $dist "$name-setup.exe"
  Remove-Item $setup, "$setup.sha256" -ErrorAction SilentlyContinue
  & $Iscc /Q "/DAppVersion=$Version" "/DSourceDir=$source" "/DIconFile=$(Join-Path $root 'windows\src\Baddel.App\Baddel.ico')" "/DOutputDir=$dist" (Join-Path $root "windows\installer\Baddel.iss")
  if ($LASTEXITCODE -ne 0) { throw "ISCC failed" }
  if ($env:BADDEL_SIGN_THUMBPRINT) {
    & signtool sign /sha1 $env:BADDEL_SIGN_THUMBPRINT /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 $setup
    if ($LASTEXITCODE -ne 0) { throw "signtool failed" }
  }
  $hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLower()
  [IO.File]::WriteAllText("$setup.sha256", "$hash  $name-setup.exe`n", [Text.Encoding]::ASCII)
  Write-Host "Created dist\$name-setup.exe"
  Write-Host "$hash  $name-setup.exe"
}
finally {
  Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
