# Run inside a Windows VM (Admin PowerShell) to make copy and paste work in the
# server's VGA console viewer (virt-viewer / SPICE). Installs the virtio-win
# guest tools, which include the SPICE agent (clipboard, screen resizing),
# the QEMU guest agent and the virtio drivers. Remote Desktop doesn't need this.
$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'Please run this in PowerShell opened with "Run as administrator".' -ForegroundColor Red; return
}
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$url = 'https://fedorapeople.org/groups/virt/virtio-win/direct-downloads/stable-virtio/virtio-win-guest-tools.exe'
$exe = Join-Path $env:TEMP 'virtio-win-guest-tools.exe'
Write-Host "Downloading the guest tools ..."
$ProgressPreference = 'SilentlyContinue'
Invoke-WebRequest -UseBasicParsing $url -OutFile $exe
Write-Host "Installing (takes a minute; the screen may flicker while the display driver changes) ..."
$p = Start-Process $exe -ArgumentList '/install', '/quiet', '/norestart' -Wait -PassThru
$svc = Get-Service spice-agent, vdservice -ErrorAction SilentlyContinue | Select-Object -First 1
if ($svc) { Start-Service $svc.Name -ErrorAction SilentlyContinue; $svc = Get-Service $svc.Name }
if ($svc -and $svc.Status -eq 'Running') {
    Write-Host "Clipboard agent is running. Copy and paste in the console viewer should work now (reconnect the viewer if not)." -ForegroundColor Green
} else {
    Write-Host "Installer finished with code $($p.ExitCode) but the SPICE agent isn't running yet. Restart the VM, then try copy and paste." -ForegroundColor Yellow
}
