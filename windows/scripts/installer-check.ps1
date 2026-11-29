<#
.SYNOPSIS
  Checks the Windows installer on a real Windows account, end to end:

    windows\scripts\installer-check.ps1 -Setup <setup.exe> -NewerSetup <newer setup.exe> -PortableZip <zip> [-Out results.txt]

  A portable copy (from the ZIP) with start at sign-in on; a silent install over it
  that takes over the startup entry and keeps the settings; one Baddel process at a
  time; the start-at-sign-in switch and Windows' own "turned off" mark; an upgrade to a
  newer installer; and an uninstall that removes what the installer wrote and nothing
  else.

  Settings go to a throwaway folder (BADDEL_SETTINGS_DIR). The account's own startup
  entry for Baddel, if any, is recorded first and put back at the end. It refuses to
  run where Baddel is already installed for this user. Synthetic settings only.
#>
param(
  [Parameter(Mandatory)] [string]$Setup,
  [Parameter(Mandatory)] [string]$NewerSetup,
  [Parameter(Mandatory)] [string]$PortableZip,
  [string]$Out = ""
)
$ErrorActionPreference = "Stop"
$failures = 0
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$line) { $lines.Add($line); Write-Host $line; if ($Out) { [IO.File]::WriteAllLines($Out, $lines) } }
function Check([string]$name, [bool]$passed, [string]$detail = "") {
  if (-not $passed) { $script:failures++ }
  Say ("{0} {1}{2}" -f ($(if ($passed) { "PASS" } else { "FAIL" }), $name, $(if ($detail) { " [$detail]" } else { "" })))
}

$appId = "{6F2C8F3A-0B7E-4C55-9A1D-3E5B8C7D2A41}_is1"
$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$appId"
$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$approvedKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"
$installDir = Join-Path $env:LOCALAPPDATA "Programs\Baddel"
$installedExe = Join-Path $installDir "Baddel.exe"
$startMenu = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Baddel.lnk"

if (Test-Path $uninstallKey) { throw "Baddel is already installed for this user; this check needs an account without it." }
if (Test-Path $installDir) { throw "$installDir exists; this check needs an account without it." }

function RunValue { (Get-ItemProperty $runKey -Name Baddel -ErrorAction SilentlyContinue).Baddel }
function RunValueCount { @((Get-Item $runKey).GetValueNames() | Where-Object { $_ -like "*Baddel*" }).Count }
$savedRun = RunValue
$savedApproved = (Get-ItemProperty $approvedKey -Name Baddel -ErrorAction SilentlyContinue).Baddel

$work = Join-Path ([IO.Path]::GetTempPath()) ("baddel-installer-check-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force $work | Out-Null
$env:BADDEL_SETTINGS_DIR = Join-Path $work "settings"
New-Item -ItemType Directory -Force $env:BADDEL_SETTINGS_DIR | Out-Null
$settingsFile = Join-Path $env:BADDEL_SETTINGS_DIR "settings.json"
[IO.File]::WriteAllText($settingsFile, '{"HotKey":"Ctrl+Shift+F9","SwitchLayout":false}')
$settingsHash = (Get-FileHash $settingsFile).Hash

function Install([string]$installer, [string]$extra = "") {
  $log = Join-Path $work ("setup-" + [Guid]::NewGuid().ToString("N").Substring(0, 6) + ".log")
  $arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /LOG=`"$log`" $extra"
  $process = Start-Process $installer -ArgumentList $arguments -Wait -PassThru
  return $process.ExitCode
}
function Uninstall {
  $uninstaller = Join-Path $installDir "unins000.exe"
  Start-Process $uninstaller -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" -Wait | Out-Null
  # The uninstaller hands over to a copy of itself in the temporary folder and returns.
  $deadline = (Get-Date).AddSeconds(90)
  while ((Test-Path $uninstallKey) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
  Start-Sleep -Seconds 2
}
function Status([string]$exe) { (& $exe --start-at-sign-in status | Out-String).Trim() }
function BaddelProcesses { @(Get-Process Baddel -ErrorAction SilentlyContinue) }

try {
  Say "-- the installer on this account: user $env:USERNAME, Windows $([Environment]::OSVersion.Version) --"

  # 1. A portable 0.3.0-style copy, set to start at sign-in.
  $portableRoot = Join-Path $work "portable"
  Expand-Archive -Path $PortableZip -DestinationPath $portableRoot
  $portableExe = (Get-ChildItem $portableRoot -Recurse -Filter Baddel.exe | Select-Object -First 1).FullName
  & $portableExe --start-at-sign-in on | Out-Null
  Check "a portable copy can be set to start at sign-in" ((RunValue) -eq "`"$portableExe`"") "$(RunValue)"
  Check "it reports itself as portable" ((Status $portableExe) -like "*copy=portable*") (Status $portableExe)
  Start-Process $portableExe -ArgumentList "--check-updates stable --out `"$(Join-Path $work 'portable-check.txt')`"" -Wait -WindowStyle Hidden | Out-Null
  $portableUpdate = "$(Get-Content (Join-Path $work 'portable-check.txt') -Raw -ErrorAction SilentlyContinue)"
  Check "a portable copy is updated with the ZIP, which replaces its own files" ($portableUpdate -like "*updateWith=zip*" -and $portableUpdate -like "*inPlace=yes*") $portableUpdate.Trim()

  # 2. A clean install over it, silently, for this user only.
  $code = Install $Setup
  Check "the installer finishes without administrator rights" ($code -eq 0) "exit=$code"
  Check "Baddel is installed in the user's own programs folder" (Test-Path $installedExe)
  Check "with its uninstaller" ((Test-Path (Join-Path $installDir "unins000.exe")) -and (Test-Path (Join-Path $installDir "unins000.dat")))
  Check "it has a Start menu entry" (Test-Path $startMenu)
  $entry = Get-ItemProperty $uninstallKey -ErrorAction SilentlyContinue
  Check "it is listed under Installed apps, for this user (HKCU)" ($entry -and $entry.DisplayName -eq "Baddel" -and $entry.DisplayVersion) "version=$($entry.DisplayVersion)"
  Check "nothing was written for all users (HKLM)" (-not (Test-Path "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$appId"))
  Check "the existing start-at-sign-in entry now starts the installed copy, and there is one" ((RunValue) -eq "`"$installedExe`"" -and (RunValueCount) -eq 1) "$(RunValue)"
  Check "the portable copy's settings are kept, unchanged" ((Get-FileHash $settingsFile).Hash -eq $settingsHash)
  Check "the installed copy reports itself as installed" ((Status $installedExe) -like "*copy=installed*") (Status $installedExe)
  Start-Process $installedExe -ArgumentList "--check-updates stable --out `"$(Join-Path $work 'check.txt')`"" -Wait -WindowStyle Hidden | Out-Null
  $version = "$(Get-Content (Join-Path $work 'check.txt') -Raw -ErrorAction SilentlyContinue)"
  Check "an installed copy is updated with its installer and does not replace its own files in place" ($version -like "*updateWith=setup*" -and $version -like "*inPlace=no*") $version.Trim()

  # 3. One Baddel at a time, whichever copy is started.
  Get-Process Baddel -ErrorAction SilentlyContinue | Stop-Process -Force
  $first = Start-Process $installedExe -PassThru
  Start-Sleep -Seconds 4
  $second = Start-Process $portableExe -PassThru
  Start-Sleep -Seconds 4
  Check "a second copy started while one runs ends by itself: one Baddel process" ((BaddelProcesses).Count -eq 1 -and $second.HasExited) "processes=$((BaddelProcesses).Count)"
  Get-Process Baddel -ErrorAction SilentlyContinue | Stop-Process -Force

  # 4. The switch, as Settings and the installer use it.
  & $installedExe --start-at-sign-in off | Out-Null
  Check "off removes the entry" ($null -eq (RunValue))
  & $installedExe --start-at-sign-in on | Out-Null
  & $installedExe --start-at-sign-in on | Out-Null
  Check "on twice: still exactly one entry" ((RunValueCount) -eq 1 -and (RunValue) -eq "`"$installedExe`"")
  New-Item -Path $approvedKey -Force | Out-Null
  Set-ItemProperty $approvedKey -Name Baddel -Value ([byte[]](3,0,0,0,0,0,0,0,0,0,0,0)) -Type Binary
  Check "turned off in Windows' Startup apps: reported as such" ((Status $installedExe) -like "*turned off in Windows*") (Status $installedExe)
  & $installedExe --start-at-sign-in on | Out-Null
  Check "turning it on again clears Windows' mark" ($null -eq (Get-ItemProperty $approvedKey -Name Baddel -ErrorAction SilentlyContinue) -and (Status $installedExe) -like "startAtSignIn=on *")

  # 5. Upgrade, with the option on: it stays on, once.
  $code = Install $NewerSetup
  $newVersion = (Get-ItemProperty $uninstallKey).DisplayVersion
  Check "an upgrade by the newer installer succeeds" ($code -eq 0 -and $newVersion -ne $entry.DisplayVersion) "exit=$code version=$newVersion"
  $probe = (Start-Process $installedExe -ArgumentList "--update-probe $newVersion" -Wait -PassThru -WindowStyle Hidden).ExitCode
  Check "the installed program is the new version" ($probe -eq 0) "probe=$probe"
  Check "start at sign-in is still on, with one entry" ((RunValueCount) -eq 1 -and (RunValue) -eq "`"$installedExe`"")
  Check "settings are still unchanged" ((Get-FileHash $settingsFile).Hash -eq $settingsHash)

  # 6. Upgrade again with the option unticked: it is turned off.
  $code = Install $NewerSetup "/TASKS=`"`""
  Check "reinstalling with the option unticked turns start at sign-in off" ($code -eq 0 -and $null -eq (RunValue)) "exit=$code"
  $code = Install $NewerSetup
  Check "a silent upgrade with it off keeps it off (as an in-app update runs Setup)" ($code -eq 0 -and $null -eq (RunValue)) "exit=$code $(RunValue)"
  $code = Install $NewerSetup "/TASKS=startatsignin"
  Check "and with it ticked turns it on" ($code -eq 0 -and (RunValue) -eq "`"$installedExe`"")
  $code = Install $NewerSetup
  Check "a silent upgrade with it on keeps it on, once" ($code -eq 0 -and (RunValueCount) -eq 1 -and (RunValue) -eq "`"$installedExe`"") "exit=$code"

  # 6b. The entry itself, run as Windows runs it at sign-in: it starts the installed app.
  Get-Process Baddel -ErrorAction SilentlyContinue | Stop-Process -Force
  Start-Sleep -Seconds 1
  Start-Process cmd.exe -ArgumentList "/c start `"`" $(RunValue)" -WindowStyle Hidden | Out-Null
  Start-Sleep -Seconds 5
  $started = @(Get-Process Baddel -ErrorAction SilentlyContinue | ForEach-Object { $_.Path })
  Check "the configured entry starts the installed Baddel, one process" ($started.Count -eq 1 -and $started[0] -eq $installedExe) "$($started -join ', ')"
  Get-Process Baddel -ErrorAction SilentlyContinue | Stop-Process -Force

  # 7. Uninstall: what the installer wrote goes; the user's things stay.
  [IO.File]::WriteAllText((Join-Path $installDir "my-notes.txt"), "mine")
  Uninstall
  Check "uninstalling removes the entry under Installed apps" (-not (Test-Path $uninstallKey))
  Check "and the program and Start menu entry" ((-not (Test-Path $installedExe)) -and (-not (Test-Path $startMenu)))
  Check "and the start-at-sign-in entry that started it" ($null -eq (RunValue))
  Check "a file of the user's in that folder is left alone" ((Get-Content (Join-Path $installDir "my-notes.txt") -ErrorAction SilentlyContinue) -eq "mine")
  Check "settings are kept" ((Get-FileHash $settingsFile).Hash -eq $settingsHash)
  & $portableExe --start-at-sign-in on | Out-Null
  $code = Install $Setup "/TASKS=`"`""
  Check "an installed copy with the option unticked leaves a portable copy's entry alone" ($code -eq 0 -and (RunValue) -eq "`"$portableExe`"") "$(RunValue)"
  Uninstall
  Check "and so does uninstalling it" ((RunValue) -eq "`"$portableExe`"")
}
catch {
  $failures++
  Say "FAIL unexpected error [$($_.Exception.GetType().Name)]"
}
finally {
  Get-Process Baddel -ErrorAction SilentlyContinue | Stop-Process -Force
  if (Test-Path $uninstallKey) { Uninstall }
  Remove-Item (Join-Path $installDir "my-notes.txt") -ErrorAction SilentlyContinue
  if ((Test-Path $installDir) -and -not (Get-ChildItem $installDir -Force)) { Remove-Item $installDir -Force }
  # The account's own entry, as it was before the check.
  if ($null -ne $savedRun) { Set-ItemProperty $runKey -Name Baddel -Value $savedRun } else { Remove-ItemProperty $runKey -Name Baddel -ErrorAction SilentlyContinue }
  if ($null -ne $savedApproved) { Set-ItemProperty $approvedKey -Name Baddel -Value $savedApproved -Type Binary } else { Remove-ItemProperty $approvedKey -Name Baddel -ErrorAction SilentlyContinue }
  Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
  Say $(if ($failures -eq 0) { "RESULT all checks passed" } else { "RESULT $failures check(s) failed" })
}
exit $failures
