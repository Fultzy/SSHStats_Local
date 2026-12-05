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
    [switch]$NoStartup
)
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

New-Item -ItemType Directory -Force -Path $Dir | Out-Null
$base = "https://raw.githubusercontent.com/$Repo/$Branch"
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
    try {
        Get-Process ServerPerfApp -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
        Write-Host 'Downloading ServerPerfApp.exe'
        Invoke-WebRequest -UseBasicParsing "https://github.com/$Repo/releases/download/$tag/ServerPerfApp.exe" -OutFile $exe
        Unblock-File $exe -ErrorAction SilentlyContinue
        $lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'ServerPerf.lnk'
        $sh = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk)
        $sh.TargetPath = $exe
        $sh.WorkingDirectory = $Dir
        $sh.Description = 'ServerPerf desktop app'
        $sh.Save()
        Write-Host 'Desktop app installed: search "ServerPerf" in the Start menu.'
        $run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
        if ($NoStartup) {
            Remove-ItemProperty -Path $run -Name 'ServerPerf' -ErrorAction SilentlyContinue
        } else {
            New-Item -Path $run -Force -ErrorAction SilentlyContinue | Out-Null
            Set-ItemProperty -Path $run -Name 'ServerPerf' -Value "`"$exe`" --minimized"
            Write-Host 'It starts with Windows, in the tray (turn that off in its Settings tab).'
        }
        Start-Process $exe
    } catch {
        Write-Host "Desktop app not installed: $($_.Exception.Message)" -ForegroundColor Yellow
        Write-Host "(Is there a build for '$Branch' yet? See the repository's Releases page.)" -ForegroundColor DarkGray
    }
}

Write-Host ''
Write-Host 'Done. Type  serverperf  to start the live view.' -ForegroundColor Green
Write-Host 'To update the server too, run (with your server):' -ForegroundColor DarkGray
Write-Host "  ssh -t $(if ($Server) { $Server } else { 'you@server' }) `"curl -fsSL https://raw.githubusercontent.com/$Repo/$Branch/server/install.sh | bash`"" -ForegroundColor DarkGray
