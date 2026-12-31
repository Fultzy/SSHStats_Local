<#
.SYNOPSIS
  Install or update the ServerPerf viewer on this Windows PC.

.DESCRIPTION
  Downloads serverperf.ps1 and serverperf.cmd from GitHub into a folder
  (default $HOME\serverperf), optionally saves your server as the default,
  and adds a bin folder with a serverperf.cmd launcher to your user PATH so `serverperf` works from any
  PowerShell or Command Prompt window. Run it again any time to update.

  Paste this into PowerShell (no execution policy change needed):
    & ([scriptblock]::Create((irm https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/windows/install.ps1))) -Server you@server
#>
param(
    [string]$Server,
    [string]$Dir = (Join-Path $HOME 'serverperf'),
    [string]$Branch = 'main',
    [string]$Repo = 'Fultzy/SSHStats_Local',
    # Skip the desktop app (ServerPerfApp.exe) and only install the console view.
    [switch]$NoApp,
    # Don't start the desktop app at Windows login (it does by default, quietly in the tray).
    [switch]$NoStartup,
    # Don't put a ServerPerf icon on the Desktop.
    [switch]$NoDesktopIcon,
    # Used by the desktop app's Update button: the exact commit to install, the app's
    # process to wait for, start it again in the tray, and keep this window open on errors.
    [string]$Commit,
    [int]$WaitPid,
    [switch]$StartMinimized,
    [switch]$FromApp
)
$ErrorActionPreference = 'Stop'
# Started by the app's Update button: if anything fails, say why, start the old app again,
# and keep the window open so the message can be read.
trap {
    if (-not $FromApp) { break }
    Write-Host "Update failed: $($_.Exception.Message)" -ForegroundColor Red
    $old = Join-Path $Dir 'ServerPerfApp.exe'
    if ((Test-Path $old) -and -not (Get-Process ServerPerfApp -ErrorAction SilentlyContinue)) { Start-Process $old }
    Read-Host 'Press Enter to close this window'
    exit 1
}
if ($FromApp) { $Host.UI.RawUI.WindowTitle = 'Updating ServerPerf' }
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

New-Item -ItemType Directory -Force -Path $Dir | Out-Null
# Pin the downloads to one commit, so GitHub's raw cache (a few minutes behind
# right after a merge) can't hand out old copies, and remember it for the
# desktop app's update check.
if ($Commit -notmatch '^[0-9a-f]{40}$') {
    $Commit = $null
    try { $Commit = (Invoke-RestMethod -UseBasicParsing "https://api.github.com/repos/$Repo/branches/$Branch").commit.sha } catch { }
}
$ref = if ($Commit) { $Commit } else { $Branch }
if ($Commit) { Write-Host "Installing $Branch at commit $($Commit.Substring(0, 7))" }
$base = "https://raw.githubusercontent.com/$Repo/$ref"
foreach ($f in 'serverperf.ps1', 'serverperf.cmd') {
    Write-Host "Downloading $f"
    Invoke-WebRequest -UseBasicParsing "$base/windows/$f" -OutFile (Join-Path $Dir $f)
}
# Also keep a copy of the server collector, ready to scp to the server.
Invoke-WebRequest -UseBasicParsing "$base/server/serverstat.py" -OutFile (Join-Path $Dir 'serverstat.py')

if ($Server) {
    # Keep any other servers the desktop app added; this one goes first (the default).
    $sf = Join-Path $Dir 'server.txt'
    $others = @()
    if (Test-Path $sf) { $others = @(Get-Content $sf | ForEach-Object { $_.Trim() } | Where-Object { $_ -and $_ -ne $Server }) }
    Set-Content -Path $sf -Value (@($Server) + $others) -Encoding ASCII
    Write-Host "Default server: $Server"
}

# Put only a .cmd launcher on PATH, in its own bin folder. If the .ps1 were
# on PATH, PowerShell would run it directly and the default execution policy
# would block it; the .cmd runs it with -ExecutionPolicy Bypass instead.
$bin = Join-Path $Dir 'bin'
New-Item -ItemType Directory -Force -Path $bin | Out-Null
$cmd = "@echo off`r`npowershell -NoProfile -ExecutionPolicy Bypass -File `"%~dp0..\serverperf.ps1`" %*`r`n"
[IO.File]::WriteAllText((Join-Path $bin 'serverperf.cmd'), $cmd, [Text.Encoding]::ASCII)

$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
$parts = @($userPath -split ';' | Where-Object { $_ -and $_.TrimEnd('\') -ne $Dir.TrimEnd('\') })
if ($parts -notcontains $bin) { $parts += $bin; Write-Host "Added $bin to your PATH." }
[Environment]::SetEnvironmentVariable('Path', ($parts -join ';'), 'User')
$env:Path = ((@($env:Path -split ';' | Where-Object { $_ -and $_.TrimEnd('\') -ne $Dir.TrimEnd('\') -and $_ -ne $bin }) + $bin) -join ';')

# Desktop app: the .exe GitHub builds for this branch, plus a Start menu shortcut.
if (-not $NoApp) {
    $tag = 'app-' + ($Branch -replace '/', '-')
    $exe = Join-Path $Dir 'ServerPerfApp.exe'
    $appArgs = if ($StartMinimized) { @('--minimized') } else { @() }
    try {
        # Download first, so a failed download leaves the old app in place.
        Write-Host 'Downloading ServerPerfApp.exe'
        Invoke-WebRequest -UseBasicParsing "https://github.com/$Repo/releases/download/$tag/ServerPerfApp.exe" -OutFile "$exe.new"
        if ($WaitPid) {
            Write-Host 'Waiting for ServerPerf to close'
            Wait-Process -Id $WaitPid -Timeout 20 -ErrorAction SilentlyContinue
        }
        Get-Process ServerPerfApp -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
        Start-Sleep -Milliseconds 500
        Move-Item -Force "$exe.new" $exe
        Unblock-File $exe -ErrorAction SilentlyContinue
        $lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'ServerPerf.lnk'
        $sh = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk)
        $sh.TargetPath = $exe
        $sh.WorkingDirectory = $Dir
        $sh.Description = 'ServerPerf desktop app'
        $sh.IconLocation = "$exe,0"
        $sh.Save()
        Write-Host 'Desktop app installed: search "ServerPerf" in the Start menu.'
        # Desktop icon. The app's Update button leaves it alone if you deleted it.
        $desk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'ServerPerf.lnk'
        if ($NoDesktopIcon) {
            Remove-Item -Force $desk -ErrorAction SilentlyContinue
        } elseif (-not $FromApp -or (Test-Path $desk)) {
            $d = (New-Object -ComObject WScript.Shell).CreateShortcut($desk)
            $d.TargetPath = $exe
            $d.WorkingDirectory = $Dir
            $d.IconLocation = "$exe,0"
            $d.Description = 'ServerPerf desktop app'
            $d.Save()
            Write-Host 'Added a ServerPerf icon to your Desktop.'
        }
        $run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
        if ($NoStartup) {
            Remove-ItemProperty -Path $run -Name 'ServerPerf' -ErrorAction SilentlyContinue
        } else {
            New-Item -Path $run -Force -ErrorAction SilentlyContinue | Out-Null
            Set-ItemProperty -Path $run -Name 'ServerPerf' -Value "`"$exe`" --minimized"
            Write-Host 'It starts with Windows, in the tray (turn that off in its Settings tab).'
        }
        if ($appArgs) { Start-Process $exe -ArgumentList $appArgs } else { Start-Process $exe }
    } catch {
        Write-Host "Desktop app not installed: $($_.Exception.Message)" -ForegroundColor Yellow
        Write-Host "(Is there a build for '$Branch' yet? See the repository's Releases page.)" -ForegroundColor DarkGray
        Remove-Item -Force "$exe.new" -ErrorAction SilentlyContinue
        if ($FromApp) {
            # Bring the old copy back so the app isn't simply gone.
            if ((Test-Path $exe) -and -not (Get-Process ServerPerfApp -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })) {
                if ($appArgs) { Start-Process $exe -ArgumentList $appArgs } else { Start-Process $exe }
            }
            Read-Host 'Press Enter to close this window'
        }
    }
}

# What's installed, for the desktop app's update check.
$info = [ordered]@{ commit = $Commit; branch = $Branch; installed = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() }
[IO.File]::WriteAllText((Join-Path $Dir 'installed.json'), ($info | ConvertTo-Json -Compress), [Text.Encoding]::ASCII)

Write-Host ''
Write-Host 'Done. Type  serverperf  to start the live view.' -ForegroundColor Green
if ($FromApp) { Start-Sleep -Seconds 2; return }
Write-Host 'To update the server too, run (with your server):' -ForegroundColor DarkGray
Write-Host "  ssh -t $(if ($Server) { $Server } else { 'you@server' }) `"curl -fsSL https://raw.githubusercontent.com/$Repo/$Branch/server/install.sh | bash`"" -ForegroundColor DarkGray
