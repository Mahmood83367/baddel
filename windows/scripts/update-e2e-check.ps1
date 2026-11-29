<#
.SYNOPSIS
  In-app updates of the Windows app, end to end, against a local test release:

    windows\scripts\update-e2e-check.ps1 -Work <folder> [-Out results.txt]

  <folder> must hold what the CI step prepared, all TEST builds trusting one
  disposable key:
    old\Baddel-97.0.0-windows-x64-setup.exe, old\Baddel-97.0.0-windows-x64.zip
    new\Baddel-98.0.0-windows-x64-setup.exe, new\Baddel-98.0.0-windows-x64.zip
    key.pkcs8   the disposable private key (never a real one; deleted with the runner)

  The check writes and signs the 98.0.0 update manifest with tools\update-manifest.py
  and that key, serves a GitHub-like release list and the files from 127.0.0.1, and
  then uses the app as a person does: "Check for updates" (asked through
  Baddel.exe --check-for-updates-now, the same code as the menu item), answering the
  app's own dialogs. First the refusals: a manifest changed by one byte, a manifest
  signed by another key, a package changed by one byte. Then real updates of an
  installed copy (through the new installer, which relaunches Baddel) and of a
  portable copy (its files replaced). Settings are throwaway; start at sign-in is
  restored at the end. Only synthetic data.
#>
param([Parameter(Mandatory)] [string]$Work, [string]$Out = "")
$ErrorActionPreference = "Stop"
$failures = 0
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$line) { $lines.Add($line); Write-Host $line; if ($Out) { [IO.File]::WriteAllLines($Out, $lines) } }
function Check([string]$name, [bool]$passed, [string]$detail = "") {
  if (-not $passed) { $script:failures++ }
  Say ("{0} {1}{2}" -f ($(if ($passed) { "PASS" } else { "FAIL" }), $name, $(if ($detail) { " [$detail]" } else { "" })))
}

Add-Type -TypeDefinition @"
using System; using System.Collections.Generic; using System.Runtime.InteropServices; using System.Text;
public static class Dialogs {
  delegate bool Enum(IntPtr w, IntPtr d);
  [DllImport("user32.dll")] static extern bool EnumWindows(Enum f, IntPtr d);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p, Enum f, IntPtr d);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowTextW(IntPtr w, StringBuilder t, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassNameW(IntPtr w, StringBuilder t, int n);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint p);
  [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr w, uint m, IntPtr a, IntPtr b);
  static string Text(IntPtr w) { var b = new StringBuilder(2048); GetWindowTextW(w, b, b.Capacity); return b.ToString(); }
  static string Class(IntPtr w) { var b = new StringBuilder(256); GetClassNameW(w, b, b.Capacity); return b.ToString(); }
  // A visible message box titled "Baddel" whose text contains the given words; returns its text.
  public static string Find(string contains) {
    string found = null;
    EnumWindows((w, d) => {
      if (!IsWindowVisible(w) || Class(w) != "#32770" || Text(w) != "Baddel") return true;
      var text = new StringBuilder();
      EnumChildWindows(w, (c, e) => { if (Class(c) == "Static") text.Append(Text(c)).Append(' '); return true; }, IntPtr.Zero);
      if (text.ToString().Contains(contains)) { found = text.ToString(); return false; }
      return true;
    }, IntPtr.Zero);
    return found;
  }
  // Presses a button of that message box by its label ("&Yes", "OK").
  public static bool Press(string contains, string button) {
    bool pressed = false;
    EnumWindows((w, d) => {
      if (!IsWindowVisible(w) || Class(w) != "#32770" || Text(w) != "Baddel") return true;
      var text = new StringBuilder(); IntPtr target = IntPtr.Zero;
      EnumChildWindows(w, (c, e) => { if (Class(c) == "Static") text.Append(Text(c)); if (Class(c) == "Button" && Text(c) == button) target = c; return true; }, IntPtr.Zero);
      if (text.ToString().Contains(contains) && target != IntPtr.Zero) { pressed = PostMessageW(target, 0x00F5, IntPtr.Zero, IntPtr.Zero); return false; }
      return true;
    }, IntPtr.Zero);
    return pressed;
  }
}
"@

function WaitFor([scriptblock]$condition, [int]$seconds = 30) {
  $deadline = (Get-Date).AddSeconds($seconds)
  while ((Get-Date) -lt $deadline) { $value = & $condition; if ($value) { return $value }; Start-Sleep -Milliseconds 250 }
  return (& $condition)
}
function Answer([string]$contains, [string]$button, [int]$seconds = 60) {
  $text = WaitFor { [Dialogs]::Find($contains) } $seconds
  if ($text) { [Dialogs]::Press($contains, $button) | Out-Null; Start-Sleep -Milliseconds 500 }
  return $text
}

$root = (Resolve-Path $Work).Path
$serve = Join-Path $root "serve"
$download = Join-Path $serve "download\v98.0.0"
New-Item -ItemType Directory -Force $download | Out-Null
foreach ($file in Get-ChildItem (Join-Path $root "new") -File) { Copy-Item $file.FullName $download }
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
& python (Join-Path $repo "tools\update-manifest.py") write stable 98.0.0 $download | Out-Null
$manifest = Join-Path $download "baddel-update-stable.json"
$key = [System.Security.Cryptography.ECDsa]::Create()
$key.ImportPkcs8PrivateKey([IO.File]::ReadAllBytes((Join-Path $root "key.pkcs8")), [ref]$null)
function Sign([System.Security.Cryptography.ECDsa]$with) {
  $bytes = [IO.File]::ReadAllBytes($manifest)
  [IO.File]::WriteAllBytes("$manifest.sig", $with.SignData($bytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence))
}
Sign $key
$goodManifest = [IO.File]::ReadAllBytes($manifest)
$goodSignature = [IO.File]::ReadAllBytes("$manifest.sig")
$assets = foreach ($file in Get-ChildItem $download -File) {
  @{ name = $file.Name; size = $file.Length; browser_download_url = "https://github.com/Mahmood83367/baddel/releases/download/v98.0.0/$($file.Name)"
     digest = "sha256:" + (Get-FileHash $file.FullName -Algorithm SHA256).Hash.ToLower() }
}
$release = @(@{ tag_name = "v98.0.0"; draft = $false; prerelease = $false; html_url = "https://github.com/Mahmood83367/baddel/releases/tag/v98.0.0"; assets = @($assets) })
[IO.File]::WriteAllText((Join-Path $serve "releases"), (ConvertTo-Json -InputObject $release -Depth 6))

$port = 18765
$server = Start-Process python -ArgumentList "-m", "http.server", "$port", "--bind", "127.0.0.1", "--directory", "`"$serve`"" -PassThru -WindowStyle Hidden
$env:BADDEL_UPDATE_TEST_ORIGIN = "http://127.0.0.1:$port"
$env:BADDEL_SETTINGS_DIR = Join-Path $root "settings"
New-Item -ItemType Directory -Force $env:BADDEL_SETTINGS_DIR | Out-Null
# Clipboard history on, with a shortcut of the user's own, in throwaway folders.
$env:BADDEL_CLIPBOARD_DIR = Join-Path $root "clipboard"
$settingsFile = Join-Path $env:BADDEL_SETTINGS_DIR "settings.json"
[IO.File]::WriteAllText($settingsFile, '{ "ClipboardHistory": true, "ClipboardShortcut": "Ctrl+Shift+H" }')
$historyFile = Join-Path $env:BADDEL_CLIPBOARD_DIR "history.json"
function Recorded([string]$text) { (Test-Path $historyFile) -and (Get-Content $historyFile -Raw -Encoding utf8).Contains($text) }
function Setting([string]$name) { (Get-Content $settingsFile -Raw | ConvertFrom-Json).$name }
$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$savedRun = (Get-ItemProperty $runKey -Name Baddel -ErrorAction SilentlyContinue).Baddel
$installDir = Join-Path $env:LOCALAPPDATA "Programs\Baddel"
$installedExe = Join-Path $installDir "Baddel.exe"
$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{6F2C8F3A-0B7E-4C55-9A1D-3E5B8C7D2A41}_is1"
if (Test-Path $uninstallKey) { throw "Baddel is already installed for this user." }

function Probe([string]$exe, [string]$version) { (Start-Process $exe -ArgumentList "--update-probe $version" -Wait -PassThru -WindowStyle Hidden).ExitCode -eq 0 }
function StartBaddel([string]$exe) { Start-Process $exe | Out-Null; Start-Sleep -Seconds 4 }
function Ask([string]$exe) { (Start-Process $exe -ArgumentList "--check-for-updates-now" -Wait -PassThru -WindowStyle Hidden).ExitCode }
function Running([string]$exe) { @(Get-Process Baddel -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }).Count -gt 0 }

try {
  Say "-- in-app updates of the Windows app, against a local test release (TEST builds, disposable key) --"
  Start-Process (Join-Path $root "old\Baddel-97.0.0-windows-x64-setup.exe") -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /TASKS=startatsignin" -Wait | Out-Null
  Check "the old TEST version is installed, starting at sign-in" ((Probe $installedExe "97.0.0") -and (Get-ItemProperty $runKey).Baddel -eq "`"$installedExe`"")
  $line = Join-Path $root "check.txt"
  Start-Process $installedExe -ArgumentList "--check-updates stable --out `"$line`"" -Wait -WindowStyle Hidden | Out-Null
  Check "it is a TEST build that can install, and is offered the installer" ((Get-Content $line -Raw) -match "testBuild=True" -and (Get-Content $line -Raw) -match "offer=Installable" -and (Get-Content $line -Raw) -match "install=possible updateWith=setup inPlace=no") (Get-Content $line -Raw).Trim()
  StartBaddel $installedExe
  Set-Clipboard -Value "baddel-update-check before the update"
  Check "clipboard history is on in 97.0.0 and records a synthetic copy" ([bool](WaitFor { Recorded "baddel-update-check before the update" } 15))

  # Refusals first: nothing may change.
  $cases = @(
    @{ name = "a manifest changed by one byte"; expect = "The update was refused"; prepare = { $bytes = [byte[]]$goodManifest.Clone(); $bytes[20] = $bytes[20] -bxor 1; [IO.File]::WriteAllBytes($manifest, $bytes); [IO.File]::WriteAllBytes("$manifest.sig", $goodSignature) } },
    @{ name = "a manifest signed by another key"; expect = "The update was refused"; prepare = { [IO.File]::WriteAllBytes($manifest, $goodManifest); Sign ([System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)) } },
    @{ name = "a package changed by one byte"; expect = "not the file this release describes"; prepare = {
        [IO.File]::WriteAllBytes($manifest, $goodManifest); [IO.File]::WriteAllBytes("$manifest.sig", $goodSignature)
        $setup = Join-Path $download "Baddel-98.0.0-windows-x64-setup.exe"; Copy-Item $setup "$setup.good"
        $bytes = [IO.File]::ReadAllBytes($setup); $bytes[$bytes.Length - 100] = $bytes[$bytes.Length - 100] -bxor 1; [IO.File]::WriteAllBytes($setup, $bytes) } }
  )
  foreach ($case in $cases) {
    & $case.prepare
    Ask $installedExe | Out-Null
    $offered = Answer "Download it now?" "&Yes"
    $message = Answer $case.expect "OK"
    Check "refused: $($case.name)" ($offered -and $message -and (Probe $installedExe "97.0.0")) "$message"
  }
  $setup = Join-Path $download "Baddel-98.0.0-windows-x64-setup.exe"
  Move-Item "$setup.good" $setup -Force

  # The installed copy: download, verify, hand over to the installer, relaunch.
  Ask $installedExe | Out-Null
  Check "Check for updates offers 98.0.0" ([bool](Answer "Download it now?" "&Yes"))
  Check "after the download it asks before installing, and says the installer does it" ([bool](Answer "the Baddel installer updates it" "&Yes" 120))
  Check "the installer updated the installed copy" ([bool](WaitFor { (Get-ItemProperty $uninstallKey -ErrorAction SilentlyContinue).DisplayVersion -eq "98.0.0" } 120))
  Check "and Baddel was opened again, as the new version" ([bool](WaitFor { (Running $installedExe) -and (Probe $installedExe "98.0.0") } 60))
  Check "start at sign-in is still on, once" ((Get-ItemProperty $runKey).Baddel -eq "`"$installedExe`"")
  Check "clipboard history is still on, with the user's own shortcut" ((Setting "ClipboardHistory") -eq $true -and (Setting "ClipboardShortcut") -eq "Ctrl+Shift+H") "$(Get-Content $settingsFile -Raw)"
  Check "the entry recorded before the update is still in the history" (Recorded "baddel-update-check before the update")
  # The relaunched Baddel may still be starting; a copy made before it listens is not seen,
  # so copy again (a new text each time) until one is recorded.
  $script:copies = 0
  Check "and 98.0.0 records new copies" ([bool](WaitFor { $script:copies++; Set-Clipboard -Value "baddel-update-check after the update $($script:copies)"; Start-Sleep -Milliseconds 700; Recorded "baddel-update-check after the update" } 30)) "copies=$($script:copies)"
  Check "the downloaded installer and the update record are removed after the new version started" ([bool](WaitFor { -not (Get-ChildItem (Join-Path $env:BADDEL_SETTINGS_DIR "Updates") -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -ne "work.json" }) } 20))
  Get-Process Baddel -ErrorAction SilentlyContinue | Stop-Process -Force
  Start-Process (Join-Path $installDir "unins000.exe") -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" -Wait | Out-Null
  WaitFor { -not (Test-Path $uninstallKey) } 60 | Out-Null

  # A portable copy: its files are replaced, the new version starts.
  $portable = Join-Path $root "portable"
  Expand-Archive (Join-Path $root "old\Baddel-97.0.0-windows-x64.zip") $portable
  $portableExe = (Get-ChildItem $portable -Recurse -Filter Baddel.exe | Select-Object -First 1).FullName
  [IO.File]::WriteAllText((Join-Path (Split-Path $portableExe) "my-notes.txt"), "mine")
  StartBaddel $portableExe
  Ask $portableExe | Out-Null
  Check "a portable copy is offered the ZIP" ([bool](Answer "Download it now?" "&Yes"))
  Check "it asks before replacing its files" ([bool](Answer "replaces its files in" "&Yes" 120))
  Check "the portable copy is the new version and running" ([bool](WaitFor { (Probe $portableExe "98.0.0") -and (Running $portableExe) } 90))
  Check "a file of the user's in that folder is untouched" ((Get-Content (Join-Path (Split-Path $portableExe) "my-notes.txt")) -eq "mine")
}
catch {
  $failures++
  Say "FAIL unexpected error [$($_.Exception.Message)]"
}
finally {
  Get-Process Baddel -ErrorAction SilentlyContinue | Stop-Process -Force
  if (Test-Path $uninstallKey) { Start-Process (Join-Path $installDir "unins000.exe") -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" -Wait | Out-Null }
  if ($server -and -not $server.HasExited) { $server.Kill() }
  if ($null -ne $savedRun) { Set-ItemProperty $runKey -Name Baddel -Value $savedRun } else { Remove-ItemProperty $runKey -Name Baddel -ErrorAction SilentlyContinue }
  Say $(if ($failures -eq 0) { "RESULT all checks passed" } else { "RESULT $failures check(s) failed" })
}
exit $failures
