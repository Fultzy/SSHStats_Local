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
    [string]$Repo = 'Fultzy/SSHStats_Local'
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
    Set-Content -Path (Join-Path $Dir 'server.txt') -Value $Server -Encoding ASCII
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

Write-Host ''
Write-Host 'Done. Type  serverperf  to start the live view.' -ForegroundColor Green
Write-Host "If serverstat.py changed, update the server with:  scp `"$Dir\serverstat.py`" <server>:~/serverperf/" -ForegroundColor DarkGray
