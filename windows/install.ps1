<#
.SYNOPSIS
  Install or update the ServerPerf viewer on this Windows PC.

.DESCRIPTION
  Downloads serverperf.ps1 and serverperf.cmd from GitHub into a folder
  (default $HOME\serverperf), optionally saves your server as the default,
  and adds the folder to your user PATH so `serverperf` works from any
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

$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
$parts = @($userPath -split ';' | Where-Object { $_ })
if ($parts -notcontains $Dir) {
    [Environment]::SetEnvironmentVariable('Path', (($parts + $Dir) -join ';'), 'User')
    Write-Host "Added $Dir to your PATH."
}
if (($env:Path -split ';') -notcontains $Dir) { $env:Path = "$env:Path;$Dir" }

Write-Host ''
Write-Host 'Done. Type  serverperf  to start the live view.' -ForegroundColor Green
Write-Host "If serverstat.py changed, update the server with:  scp `"$Dir\serverstat.py`" <server>:~/serverperf/" -ForegroundColor DarkGray
