<#
.SYNOPSIS
  Install the built Freefall MSI, check what a user sees, then remove it.

.DESCRIPTION
  For a throwaway Windows machine (the msi CI job), run as administrator. It
  installs the MSI silently and checks:
  - Apps and features lists Freefall (an uninstall entry named Freefall, with
    its version and the uninstall command);
  - the Start menu entry "Freefall" launches the installed WPF app;
  - the installed Rust client talks to the installed Python with a fake model
    and fake OS backends on loopback (no real capture or input);
  - the installed files are there, and the installed brain imports, with the
    parts of pywin32 that mcp uses;
  - bin\ is on the machine PATH, and freefall-brain.cmd and freefall-windows.exe
    found by name there are the installed ones;
  - removing it takes away the entry, the Start menu entry, the folder and the
    PATH entry.
  Both msiexec logs are written next to the MSI.

.EXAMPLE
  pwsh clients/windows/packaging/check-msi.ps1 -Msi clients/windows/packaging/out/Freefall-0.2.0-x64.msi
#>
param(
  [Parameter(Mandatory = $true)] [string] $Msi,
  # Default: the version in the file name build-msi.ps1 gives it.
  [string] $Version = ""
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$Msi = (Resolve-Path -LiteralPath $Msi).Path
if (-not $Version) {
  if ((Split-Path -Leaf $Msi) -notmatch '^Freefall-(\d+\.\d+\.\d+)-x64\.msi$') { throw "pass -Version: no version in the file name $Msi" }
  $Version = $Matches[1]
}
$Logs = Split-Path -Parent $Msi
$InstallDir = Join-Path $env:ProgramFiles "Freefall"
$Shortcut = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\Freefall.lnk"
$UninstallKeys = @(
  "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*",
  "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*"
)

function Get-AppsEntry {
  @(Get-ItemProperty -Path $UninstallKeys -ErrorAction SilentlyContinue |
    Where-Object { $_.PSObject.Properties["DisplayName"] -and $_.DisplayName -ceq "Freefall" })
}

function Invoke-Msiexec([string[]] $Arguments) {
  $p = Start-Process -FilePath "msiexec.exe" -ArgumentList $Arguments -Wait -PassThru
  # 3010: done, a restart is needed to finish; 1641: done, a restart was started.
  if ($p.ExitCode -notin @(0, 3010, 1641)) { throw "msiexec $($Arguments -join ' ') exited with $($p.ExitCode)" }
}

function Get-MachinePathEntries {
  @(([Environment]::GetEnvironmentVariable("Path", "Machine") + "") -split ";" |
    Where-Object { $_ } | ForEach-Object { $_.TrimEnd("\") })
}
$BinDir = Join-Path $InstallDir "bin"

if (Get-AppsEntry) { throw "Freefall is already installed on this machine; this check needs a clean one" }

if ((Test-Path -LiteralPath $InstallDir) -or (Test-Path -LiteralPath $Shortcut)) {
  throw "Freefall files or shortcut already present; this check needs a clean machine"
}
Write-Host "install"
Invoke-Msiexec @("/i", "`"$Msi`"", "/qn", "/norestart", "/l*v", "`"$(Join-Path $Logs 'install.log')`"")

try {
  $Entry = @(Get-AppsEntry)
  if ($Entry.Count -ne 1) { throw "Apps and features: expected one Freefall entry, found $($Entry.Count)" }
  $Entry = $Entry[0]
  if ($Entry.DisplayVersion -ne $Version) { throw "Apps and features: version $($Entry.DisplayVersion), expected $Version" }
  if ($Entry.Publisher -ne "Freefall") { throw "Apps and features: publisher '$($Entry.Publisher)'" }
  if (-not ($Entry.UninstallString -match "MsiExec\.exe")) { throw "Apps and features: no uninstall command ($($Entry.UninstallString))" }
  Write-Host "Apps and features: $($Entry.DisplayName) $($Entry.DisplayVersion)"

  foreach ($f in @("freefall.cmd", "freefall-brain.cmd", "bin\freefall-brain.cmd", "bin\freefall-windows.exe",
      "desktop\Freefall.Desktop.exe", "desktop\defaults.toml", "desktop\coreclr.dll", "desktop\PresentationFramework.dll",
      "brain\python\python.exe", "brain\python\LICENSE.txt", "LICENSE.txt", "THIRD-PARTY-NOTICES.txt")) {
    if (-not (Test-Path -LiteralPath (Join-Path $InstallDir $f))) { throw "missing after install: $f" }
  }

  $Notices = [IO.File]::ReadAllText((Join-Path $InstallDir "THIRD-PARTY-NOTICES.txt"))
  foreach ($Section in @("===== Rust / ", "===== .NET / Microsoft.NETCore.App.Runtime.win-x64 ",
      "===== .NET / Microsoft.WindowsDesktop.App.Runtime.win-x64 ", "/ THIRD-PARTY-NOTICES.TXT =====")) {
    if (-not $Notices.Contains($Section, [StringComparison]::OrdinalIgnoreCase)) {
      throw "missing installed notices: $Section"
    }
  }
  $StagedNotices = Join-Path $Logs "stage\THIRD-PARTY-NOTICES.txt"
  if (Test-Path -LiteralPath $StagedNotices -PathType Leaf) {
    $Installed = Join-Path $InstallDir "THIRD-PARTY-NOTICES.txt"
    if ((Get-FileHash -LiteralPath $Installed).Hash -ne (Get-FileHash -LiteralPath $StagedNotices).Hash) {
      throw "installed third-party notices differ from the staged copy"
    }
  }
  $WheelMetadata = Join-Path $InstallDir "brain\python\Lib\site-packages"
  $WheelLicense = Get-ChildItem -LiteralPath $WheelMetadata -Directory -Filter "*.dist-info" |
    Get-ChildItem -File -Recurse -Filter "LICENSE*" | Select-Object -First 1
  if (-not $WheelLicense) { throw "no Python wheel licenses installed" }

  # What a user types in a new CMD window finds both commands on PATH (public
  # #1105: freefall-brain.cmd was only in the install folder, not on PATH). A new
  # terminal reads PATH from the registry; this process still has the old one.
  # The installer adds bin\ to the machine PATH (System="yes"), and the
  # uninstall takes it away again (public #1131).
  if ((Get-MachinePathEntries) -notcontains $BinDir) { throw "machine PATH is missing $BinDir" }
  # cmd.exe and where.exe look in the current folder before PATH: run from one
  # with no launcher in it, so only the installed copy can answer (public #1131).
  Push-Location -LiteralPath $env:TEMP
  $OldPath = $env:Path
  $env:Path = [Environment]::GetEnvironmentVariable("Path", "Machine") + ";" + [Environment]::GetEnvironmentVariable("Path", "User")
  try {
    foreach ($Name in @("freefall-brain.cmd", "freefall-windows.exe")) {
      $Found = @(& where.exe $Name 2>$null)
      if ($LASTEXITCODE -ne 0 -or -not $Found) { throw "$Name is not on PATH after install" }
      $Want = Join-Path $BinDir $Name
      if ($Found[0].Trim() -ne $Want) { throw "$Name resolves to '$($Found[0])', expected '$Want'" }
      Write-Host "on PATH: $Name -> $($Found[0])"
    }
    # By name, through the bin\ launcher, to the brain: it answers --help.
    $Help = & cmd.exe /d /c "freefall-brain.cmd --help" | Out-String
    if ($LASTEXITCODE -ne 0 -or $Help -notmatch "usage") { throw "freefall-brain.cmd --help by name failed: $Help" }
    Write-Host "freefall-brain.cmd by name: starts the brain"
  } finally {
    $env:Path = $OldPath
    Pop-Location
  }
  # The launchers keep CRLF line ends (cmd can miss a goto label in LF-only files).
  $Launcher = [IO.File]::ReadAllText((Join-Path $InstallDir "freefall.cmd"))
  if ($Launcher -match "[^\r]`n") { throw "freefall.cmd was installed with LF-only line ends" }

  if (-not (Test-Path -LiteralPath $Shortcut)) { throw "no Start menu entry at $Shortcut" }
  $Link = (New-Object -ComObject WScript.Shell).CreateShortcut($Shortcut)
  $Want = Join-Path $InstallDir "desktop\Freefall.Desktop.exe"
  if ($Link.TargetPath -ne $Want) { throw "the Start menu entry points at '$($Link.TargetPath)', expected '$Want'" }
  if ($Link.Arguments -or $Link.WorkingDirectory.TrimEnd("\") -ne $InstallDir) {
    throw "the Start menu entry has unexpected arguments or working directory"
  }
  Write-Host "Start menu: Freefall -> $($Link.TargetPath)"
  # Construct and render the installed UI without starting a session, asking for
  # credentials, or touching the desktop. A stuck dialog must fail the build.
  $App = Start-Process -FilePath $Link.TargetPath -WorkingDirectory $InstallDir -ArgumentList "--smoke-test" -PassThru
  if (-not $App.WaitForExit(45000)) {
    $App.Kill()
    $App.WaitForExit()
    throw "installed Freefall.Desktop smoke test timed out"
  }
  if ($App.ExitCode -ne 0) { throw "installed Freefall.Desktop smoke test failed ($($App.ExitCode))" }

  $Python = Join-Path $InstallDir "brain\python\python.exe"
  & $Python -I -B -c "import freefall.cli, pywintypes, win32api, win32con, win32job, mcp.os.win32.utilities; print('installed brain imports')"
  if ($LASTEXITCODE -ne 0) { throw "the installed brain does not import" }

  & $Python -I -B (Join-Path $PSScriptRoot "check-client.py") (Join-Path $InstallDir "bin\freefall-windows.exe")
  if ($LASTEXITCODE -ne 0) { throw "the installed client and brain could not complete a dry-run" }
  # The desktop has a separate, owner-authenticated channel. Reject a wrong
  # proof before testing a synthetic task through the installed executables.
  & $Python -I -B (Join-Path $PSScriptRoot "..\desktop-smoke.py") (Join-Path $InstallDir "bin\freefall-windows.exe") `
    --config (Join-Path $InstallDir "desktop\defaults.toml")
  if ($LASTEXITCODE -ne 0) { throw "the installed desktop bridge smoke test failed" }

  # Exercise the exact C# process launcher used by the WPF shell with the
  # installed Python and Rust binaries, including owner proof and Stop.
  $SessionTests = Join-Path $PSScriptRoot "..\session.tests\Freefall.Session.Tests.csproj"
  dotnet run --project $SessionTests -c Release -- $InstallDir
  if ($LASTEXITCODE -ne 0) { throw "desktop process and Stop checks failed" }
} finally {
  Write-Host "uninstall"
  Invoke-Msiexec @("/x", "`"$Msi`"", "/qn", "/norestart", "/l*v", "`"$(Join-Path $Logs 'uninstall.log')`"")
}
if (Get-AppsEntry) { throw "Apps and features still lists Freefall after uninstall" }
if (Test-Path -LiteralPath $Shortcut) { throw "the Start menu entry is still there after uninstall" }
if (Test-Path -LiteralPath $InstallDir) { throw "$InstallDir is still there after uninstall" }
if ((Get-MachinePathEntries) -contains $BinDir) { throw "machine PATH still has $BinDir after uninstall" }
Write-Host "install check: PASS"
