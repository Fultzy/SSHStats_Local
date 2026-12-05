<#
.SYNOPSIS
  Live console dashboard for a Linux server, streamed over SSH.

.DESCRIPTION
  Runs serverstat.py --stream on the server through the built-in Windows
  OpenSSH client and redraws the screen every time a new sample arrives.
  Reconnects on its own if the connection drops. Press Ctrl+C to quit.

.EXAMPLE
  .\serverperf.ps1                 (uses the server saved in server.txt)
  .\serverperf.ps1 me@myserver
  .\serverperf.ps1 me@192.168.1.50 -Interval 1
  .\serverperf.ps1 myserver -Port 2222 -RemoteScript /opt/serverperf/serverstat.py
#>
param(
    [Parameter(Position = 0)]
    [string]$Server,
    [double]$Interval = 2,
    [int]$Port = 22,
    [string]$RemoteScript = '~/serverperf/serverstat.py',
    [string]$Python = 'python3'
)

$ErrorActionPreference = 'Stop'

# No server given: use the one saved by install.ps1 next to this script.
if (-not $Server) {
    $saved = Join-Path $PSScriptRoot 'server.txt'
    if (Test-Path $saved) { $Server = (Get-Content $saved -TotalCount 1).Trim() }
}
if (-not $Server) {
    Write-Host 'Usage: serverperf user@server   (or save a default in server.txt next to this script)' -ForegroundColor Yellow
    exit 1
}
$Full  = [string][char]0x2588   # solid block
$Light = [string][char]0x2591   # light shade

function Fmt-Bytes([object]$n) {
    if ($null -eq $n) { return '?' }
    $n = [double]$n
    foreach ($u in 'B', 'K', 'M', 'G', 'T') {
        if ([math]::Abs($n) -lt 1024 -or $u -eq 'T') {
            if ($u -eq 'B') { return ('{0:0}B' -f $n) }
            return ('{0:0.0}{1}' -f $n, $u)
        }
        $n = $n / 1024
    }
}

function Fmt-Rate([object]$n) { return (Fmt-Bytes $n) + '/s' }

function Pct-Color([object]$p) {
    if ($null -eq $p) { return 'DarkGray' }
    if ($p -ge 90) { return 'Red' }
    if ($p -ge 70) { return 'Yellow' }
    return 'Green'
}

function Temp-Color([object]$c, [object]$high) {
    if ($null -eq $c) { return 'DarkGray' }
    $warn = 75; $hot = 88
    if ($high -and $high -gt 40) { $hot = $high; $warn = $high - 12 }
    if ($c -ge $hot) { return 'Red' }
    if ($c -ge $warn) { return 'Yellow' }
    return 'Green'
}

# A frame is a list of lines; a line is a list of @(text, color) segments.
$script:frame = New-Object System.Collections.ArrayList
$script:line  = $null
function NL { $script:line = New-Object System.Collections.ArrayList; [void]$script:frame.Add($script:line) }
function W([string]$text, [string]$color = 'Gray') { [void]$script:line.Add(@($text, $color)) }

function Bar([object]$pct, [int]$width) {
    if ($null -eq $pct) { W ('-' * $width) 'DarkGray'; return }
    $p = [math]::Max(0, [math]::Min(100, [double]$pct))
    $fill = [int][math]::Round($p / 100 * $width)
    W ($Full * $fill) (Pct-Color $p)
    W ($Light * ($width - $fill)) 'DarkGray'
}

function Build-Frame($d, [int]$width) {
    $script:frame.Clear()
    $barW = [math]::Max(10, [math]::Min(40, $width - 48))

    $up = [timespan]::FromSeconds([double]$d.uptime_seconds)
    $ts = [DateTimeOffset]::FromUnixTimeSeconds([long]$d.time).ToLocalTime().ToString('HH:mm:ss')
    NL; W " $($d.host)" 'Cyan'
    W ("  up {0}d {1:00}h{2:00}m   updated {3}   Ctrl+C to quit" -f $up.Days, $up.Hours, $up.Minutes, $ts) 'DarkGray'
    NL

    # CPU
    $c = $d.cpu
    NL; W ' CPU   ' 'Cyan'; Bar $c.usage_percent $barW
    W (' {0,5:0.0}%' -f $c.usage_percent) (Pct-Color $c.usage_percent)
    if ($null -ne $d.temps.cpu_celsius) { W ('  {0:0}' -f $d.temps.cpu_celsius) (Temp-Color $d.temps.cpu_celsius $null); W "$([char]0xB0)C" 'Gray' }
    if ($c.freq_mhz) { W ("  {0} MHz" -f $c.freq_mhz) 'Gray' }
    if ($c.load_avg) { W ("  load {0}" -f ($c.load_avg -join ' ')) 'Gray' }
    if ($c.model) { NL; W ("       {0}, {1} threads" -f $c.model, $c.count) 'DarkGray' }

    # Per-core: compact mini bars, as many per row as fit
    $cores = @($c.per_core_percent)
    $cell = 17
    $perRow = [math]::Max(1, [math]::Floor(($width - 7) / $cell))
    for ($i = 0; $i -lt $cores.Count; $i++) {
        if ($i % $perRow -eq 0) { NL; W '       ' }
        W ('{0,3} ' -f $i) 'DarkGray'
        Bar $cores[$i] 6
        W (' {0,3:0}%  ' -f $cores[$i]) (Pct-Color $cores[$i])
    }

    # Memory
    $m = $d.memory
    NL; NL; W ' MEM   ' 'Cyan'; Bar $m.used_percent $barW
    W (' {0,5:0.0}%' -f $m.used_percent) (Pct-Color $m.used_percent)
    W ('  {0} / {1}  (cache {2})' -f (Fmt-Bytes $m.used_bytes), (Fmt-Bytes $m.total_bytes), (Fmt-Bytes $m.cached_bytes)) 'Gray'
    NL; W ' SWAP  ' 'Cyan'
    if ($m.swap_total_bytes -gt 0) {
        Bar $m.swap_used_percent $barW
        W (' {0,5:0.0}%' -f $m.swap_used_percent) (Pct-Color $m.swap_used_percent)
        W ('  {0} / {1}' -f (Fmt-Bytes $m.swap_used_bytes), (Fmt-Bytes $m.swap_total_bytes)) 'Gray'
    } else { W 'none' 'DarkGray' }

    # GPUs
    foreach ($g in @($d.gpus)) {
        if ($null -eq $g) { continue }
        NL; NL; W (' GPU{0}  ' -f $g.index) 'Cyan'; Bar $g.usage_percent $barW
        W (' {0,5:0.0}%' -f $g.usage_percent) (Pct-Color $g.usage_percent)
        if ($null -ne $g.celsius) { W ('  {0:0}' -f $g.celsius) (Temp-Color $g.celsius $null); W "$([char]0xB0)C" 'Gray' }
        if ($null -ne $g.power_watts) { W ('  {0:0}W' -f $g.power_watts) 'Gray' }
        if ($null -ne $g.fan_percent) { W ('  fan {0:0}%' -f $g.fan_percent) 'Gray' }
        NL; W ('       {0}' -f $g.name) 'DarkGray'
        if ($g.mem_total_bytes) {
            $vp = 100.0 * $g.mem_used_bytes / $g.mem_total_bytes
            NL; W ' VRAM  ' 'Cyan'; Bar $vp $barW
            W (' {0,5:0.0}%' -f $vp) (Pct-Color $vp)
            W ('  {0} / {1}' -f (Fmt-Bytes $g.mem_used_bytes), (Fmt-Bytes $g.mem_total_bytes)) 'Gray'
        }
    }
    if (@($d.gpus).Count -eq 0) { NL; NL; W ' GPU   ' 'Cyan'; W 'none detected' 'DarkGray' }

    # Disks
    NL; NL; W ' DISKS' 'Cyan'
    $mw = 18
    foreach ($k in @($d.disks)) {
        if ($null -eq $k) { continue }
        $mnt = [string]$k.mount
        if ($mnt.Length -gt $mw) { $mnt = '...' + $mnt.Substring($mnt.Length - $mw + 3) }
        NL; W ('  {0,-18} ' -f $mnt) 'Gray'; Bar $k.used_percent ([math]::Max(10, $barW - 12))
        W (' {0,5:0.0}%' -f $k.used_percent) (Pct-Color $k.used_percent)
        W ('  {0,7} / {1,-7} {2,7} free  {3}' -f (Fmt-Bytes $k.used_bytes), (Fmt-Bytes $k.total_bytes), (Fmt-Bytes $k.free_bytes), $k.fs) 'Gray'
    }
    $io = @($d.disk_io | Where-Object { $_ -and ($_.read_bps -gt 0 -or $_.write_bps -gt 0) })
    if ($io.Count -gt 0) {
        NL; W '  I/O  ' 'DarkGray'
        foreach ($x in $io) { W ('{0} r {1} w {2}   ' -f $x.name, (Fmt-Rate $x.read_bps), (Fmt-Rate $x.write_bps)) 'Gray' }
    }

    # Network
    $net = @($d.network | Where-Object { $_ })
    if ($net.Count -gt 0) {
        NL; NL; W ' NET   ' 'Cyan'
        foreach ($x in $net) { W ('{0} ' -f $x.name) 'Gray'; W ('down {0} ' -f (Fmt-Rate $x.rx_bps)) 'Green'; W ('up {0}   ' -f (Fmt-Rate $x.tx_bps)) 'Yellow' }
    }

    # Temperature sensors
    $sensors = @($d.temps.sensors | Where-Object { $_ })
    if ($sensors.Count -gt 0) {
        NL; NL; W ' TEMPS' 'Cyan'
        $perRow = [math]::Max(1, [math]::Floor(($width - 2) / 34))
        for ($i = 0; $i -lt $sensors.Count; $i++) {
            $s = $sensors[$i]
            if ($i % $perRow -eq 0) { NL; W '  ' }
            $name = ('{0}/{1}' -f $s.chip, $s.label)
            if ($name.Length -gt 24) { $name = $name.Substring(0, 24) }
            W ('{0,-24} ' -f $name) 'Gray'
            W ('{0,5:0.0}' -f $s.celsius) (Temp-Color $s.celsius $s.high)
            W "$([char]0xB0)C  " 'Gray'
        }
    }
}

$script:prevLines = 0
function Draw-Frame([int]$width, [int]$height) {
    [Console]::SetCursorPosition(0, 0)
    $n = 0
    foreach ($ln in $script:frame) {
        if ($n -ge $height - 1) { break }
        $used = 0
        foreach ($seg in $ln) {
            $t = [string]$seg[0]
            $room = $width - 1 - $used
            if ($room -le 0) { break }
            if ($t.Length -gt $room) { $t = $t.Substring(0, $room) }
            Write-Host $t -NoNewline -ForegroundColor $seg[1]
            $used += $t.Length
        }
        Write-Host (' ' * [math]::Max(0, $width - 1 - $used))
        $n++
    }
    # Blank out rows left over from a taller previous frame.
    for ($i = $n; $i -lt [math]::Min($script:prevLines, $height - 1); $i++) { Write-Host (' ' * ($width - 1)) }
    $script:prevLines = $n
}

function Show-Status([string]$msg, [string]$color = 'Yellow') {
    Clear-Host; $script:prevLines = 0
    Write-Host $msg -ForegroundColor $color
}

$remoteCmd = "$Python $RemoteScript --stream -i $Interval"
$sshArgs = @('-T', '-p', $Port, '-o', 'ServerAliveInterval=10', '-o', 'ServerAliveCountMax=3', $Server, $remoteCmd)

$oldCursor = $true
try { $oldCursor = [Console]::CursorVisible } catch { }
try {
    while ($true) {
        Show-Status "Connecting to $Server ..." 'Cyan'
        $first = $true
        $lastW = 0; $lastH = 0
        & ssh @sshArgs | ForEach-Object {
            $raw = $_
            if (-not $raw -or $raw[0] -ne '{') { return }   # ignore MOTD or stray lines
            try { $data = $raw | ConvertFrom-Json } catch { return }
            $w = [Console]::WindowWidth; $h = [Console]::WindowHeight
            if ($first -or $w -ne $lastW -or $h -ne $lastH) {
                Clear-Host; $script:prevLines = 0; $first = $false
                try { [Console]::CursorVisible = $false } catch { }
            }
            $lastW = $w; $lastH = $h
            Build-Frame $data $w
            Draw-Frame $w $h
        }
        $code = $LASTEXITCODE
        try { [Console]::CursorVisible = $true } catch { }
        Write-Host ''
        Write-Host ("Connection ended (ssh exit code {0}). Reconnecting in 5 s, Ctrl+C to quit." -f $code) -ForegroundColor Yellow
        Start-Sleep -Seconds 5
    }
}
finally {
    try { [Console]::CursorVisible = $oldCursor } catch { }
}
