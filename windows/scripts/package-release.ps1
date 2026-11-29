<#
.SYNOPSIS
  Builds the Windows download from the current source tree:

    dist\Baddel-<version>-windows-x64.zip
    dist\Baddel-<version>-windows-x64.zip.sha256

  The ZIP holds one folder with Baddel.exe (self-contained, no .NET install
  needed), the opt-in PowerShell integration (shell\baddel.ps1), LICENSE.txt,
  README.txt and SHA256SUMS.txt.

.PARAMETER Dotnet
  Path to dotnet.exe. Defaults to the one on PATH.

.PARAMETER CheckVersion
  For checks only: build a package that reports this version instead of the
  one in the VERSION file. Never publish such a package.

.PARAMETER TestUpdateKey
  For checks only, and only together with -CheckVersion: a disposable public key
  (base64 DER) that this TEST build also trusts for update manifests, so the
  in-app update can be exercised against a local test server. Never publish
  such a package.

.NOTES
  Signing is opt-in and uses only a certificate you already have. Set
  BADDEL_SIGN_THUMBPRINT to the thumbprint of a code-signing certificate in
  your certificate store (signtool.exe must be on PATH). Without it the
  executable is not signed, and README.txt in the ZIP says so.
#>
param([string]$Dotnet = "dotnet", [string]$CheckVersion = "", [string]$TestUpdateKey = "")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$version = (Get-Content (Join-Path $root "VERSION") -Raw).Trim()
# -CheckVersion builds a package that says it is another version. It exists for
# the update check in CI, which needs a "newer" package to update to; such a
# package is never published. (PowerShell variable names ignore case, so this
# parameter must not be called "Version".)
$versionArguments = @()
if ($CheckVersion) { $version = $CheckVersion; $versionArguments = @("-p:Version=$CheckVersion") }
if ($TestUpdateKey) {
  if (-not $CheckVersion) { throw "-TestUpdateKey is only for check packages built with -CheckVersion." }
  $versionArguments += "-p:BaddelTestUpdateKey=$TestUpdateKey"
}
$name = "Baddel-$version-windows-x64"
$dist = Join-Path $root "dist"
$stage = Join-Path $dist $name
$zip = Join-Path $dist "$name.zip"

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null
Remove-Item $zip, "$zip.sha256" -ErrorAction SilentlyContinue

& $Dotnet publish (Join-Path $root "windows\src\Baddel.App\Baddel.App.csproj") `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none `
  -o (Join-Path $dist "publish") --nologo -v q @versionArguments
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
Copy-Item (Join-Path $dist "publish\Baddel.exe") $stage
Remove-Item (Join-Path $dist "publish") -Recurse -Force
# Opt-in PowerShell integration; a user dot-sources it from $PROFILE (docs/TERMINAL.md).
New-Item -ItemType Directory -Force (Join-Path $stage "shell") | Out-Null
Copy-Item (Join-Path $root "shared\shell\baddel.ps1") (Join-Path $stage "shell\baddel.ps1")
Copy-Item (Join-Path $root "LICENSE") (Join-Path $stage "LICENSE.txt")

$signing = "not code-signed"
if ($env:BADDEL_SIGN_THUMBPRINT) {
  & signtool sign /sha1 $env:BADDEL_SIGN_THUMBPRINT /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 (Join-Path $stage "Baddel.exe")
  if ($LASTEXITCODE -ne 0) { throw "signtool failed" }
  $signing = "code-signed"
}

@"
Baddel $version for Windows
Copyright (c) 2026 Mahmood. Released under the MIT License (see LICENSE.txt).
https://github.com/Mahmood83367/baddel

Requirements: Windows 10 or 11, 64-bit (x64). Nothing else to install.

This build is $signing.

Install
  Baddel comes in two forms with the same program:
  - Baddel-$version-windows-x64-setup.exe installs it for your user only,
    without administrator rights, in %LOCALAPPDATA%\Programs\Baddel, with a
    Start menu entry. Remove it in Settings > Apps > Installed apps.
  - Baddel-$version-windows-x64.zip is portable: extract the whole folder
    somewhere you can keep it and run Baddel.exe. To remove it, exit Baddel
    and delete the folder.
  Both keep your settings in %APPDATA%\Baddel\settings.json, which installing,
  upgrading and uninstalling never remove. Moving from the ZIP to the
  installer: exit the portable Baddel, run the installer, then delete the
  portable folder; your settings are used as they are.
  Baddel appears as an icon in the notification area by the clock.
  If Windows SmartScreen shows a warning, that is Windows protecting you from
  software it cannot identify because this build is not code-signed. Only if
  you trust this download: choose "More info", then "Run anyway". Baddel never
  changes this protection for you.
  Start at sign-in: the installer offers it, and Settings has "Start Baddel
  when you sign in to Windows". Both use Windows' own list of startup apps
  (Settings > Apps > Startup), where you can also turn it off. If you once put
  a shortcut to Baddel in shell:startup yourself, delete it when you use this.

Use
  Shortcut (default Ctrl+Alt+Space):
    once   fixes the selected text, or the last word before the caret
    twice  fixes the whole focused field
  An Undo button appears next to the text for a few seconds.
  Right-click the icon for Settings and About.

In a terminal  (opt-in)
  PowerShell command line: add this line to your PowerShell profile (run
  "notepad `$PROFILE"), with the folder you extracted:
    . "C:\path\to\Baddel\shell\baddel.ps1"
  Ctrl+T once fixes the selected text or the last word before the cursor,
  twice quickly the whole command line. Ctrl+Z undoes. Nothing is run for you.
  (PowerShell cannot be given Ctrl+Alt+Space: it reads it as Space. Choose a
  shortcut such as Ctrl+Shift+Space in Settings and it is used here as well.)
  Claude Code composer: set the VISUAL environment variable for Claude Code to
    C:\path\to\Baddel\Baddel.exe --fix-draft
  and press Ctrl+G to fix the whole unsent draft; Ctrl+_ undoes. Nothing is
  sent for you.
  Baddel does not switch the keyboard layout in a terminal.

Limits
  Baddel does not run elevated, so it cannot edit windows of programs that
  run as administrator. Password fields are always skipped.

Verify this download
  In PowerShell, inside this folder:
    Get-FileHash Baddel.exe -Algorithm SHA256
  and compare with SHA256SUMS.txt.

Redistribution
  Copies and forks that redistribute Baddel must keep the copyright notice
  and the license notice in LICENSE.txt.
"@ | Set-Content (Join-Path $stage "README.txt") -Encoding utf8

# Hash files use LF line endings so `shasum -c` and `sha256sum -c` accept them.
function Write-Lf([string]$path, [string[]]$lines) {
  [IO.File]::WriteAllText($path, (($lines -join "`n") + "`n"), [Text.Encoding]::ASCII)
}

$sums = foreach ($file in "Baddel.exe", "shell/baddel.ps1", "LICENSE.txt", "README.txt") {
  "{0}  {1}" -f (Get-FileHash (Join-Path $stage $file) -Algorithm SHA256).Hash.ToLower(), $file
}
Write-Lf (Join-Path $stage "SHA256SUMS.txt") $sums

Compress-Archive -Path $stage -DestinationPath $zip -CompressionLevel Optimal
Remove-Item $stage -Recurse -Force
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
Write-Lf "$zip.sha256" @("$hash  $name.zip")
Write-Host "Created dist\$name.zip"
Write-Host "$hash  $name.zip"
