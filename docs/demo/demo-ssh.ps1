<#
  Runs the console viewer on made-up readings, for screenshots. No server needed.
    powershell -ExecutionPolicy Bypass -File docs\demo\demo-ssh.ps1             (live view)
    powershell -ExecutionPolicy Bypass -File docs\demo\demo-ssh.ps1 -History    (history view)
  It stands in for ssh.exe with a function that replays demo-stream.jsonl
  (or prints demo-history.json), both written by make_console_demo.py.
  demo-history.json has 120 points, which fits a 171-column window.
#>
param([switch]$History)
$demo = $PSScriptRoot
$viewer = Join-Path $demo '..\..\windows\serverperf.ps1'

function ssh {
    if ("$args" -match '--history') { Get-Content (Join-Path $demo 'demo-history.json'); return }
    $lines = Get-Content (Join-Path $demo 'demo-stream.jsonl')
    while ($true) {
        foreach ($l in $lines) {
            $o = $l | ConvertFrom-Json
            $o.time = [int][double]::Parse((Get-Date -UFormat %s))
            $o | ConvertTo-Json -Depth 8 -Compress
            Start-Sleep -Seconds 1
        }
    }
}

if ($History) { & $viewer demo@homelab -History 24h -NoPopups; Read-Host 'Press Enter to close' | Out-Null }
else { & $viewer demo@homelab -NoPopups }
