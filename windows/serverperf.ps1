# Update test: this comment only exists to give the updater something new to install.
<#
.SYNOPSIS
  Live console dashboard for a Linux server, streamed over SSH.

.DESCRIPTION
  Runs serverstat.py --stream on the server through the built-in Windows
  OpenSSH client and redraws the screen every time a new sample arrives.
  Reconnects on its own if the connection drops. Press Ctrl+C to quit.

.EXAMPLE
  .\serverperf.ps1                 (uses the server saved in server.txt)
  .\serverperf.ps1 -History 24h    (recorded history instead of the live view)
  .\serverperf.ps1 -Network        (live list of connections, programs and interfaces)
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
    [string]$Python = 'python3',
    # Mounts to leave out of the DISKS list (EFI boot partitions by default).
    [string[]]$HideMounts = @('/boot/efi', '/efi', '/boot/firmware'),
    # Show recorded history instead of the live view, e.g. 1h, 24h, 7d, 30d.
    # Needs the recorder service on the server (see README).
    [string]$History,
    # Show who the server is talking to (connections, programs, interfaces) instead of the live view.
    [switch]$Network,
    # Don't show Windows notifications for alerts (the banner still shows).
    [switch]$NoPopups,
    # Size units: windows (1024, KB/MB/GB), binary (1024, KiB/MiB/GiB) or decimal (1000, KB/MB/GB).
    # Default: what the desktop app's Settings page saved, else windows.
    [ValidateSet('', 'windows', 'binary', 'decimal')]
    [string]$Units = '',
    # Clock: 12 (2:05 PM) or 24 (14:05). Default: the desktop app's setting, else 24.
    [ValidateSet('', '12', '24')]
    [string]$Clock = ''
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
# Linux or Windows server? Remembered in server-os.txt (shared with the desktop app), else asked once over SSH.
# A Windows server runs serverperf\serverstat.cmd (from install-windows.ps1) in place of python3 serverstat.py.
if (-not $PSBoundParameters.ContainsKey('RemoteScript') -and -not $PSBoundParameters.ContainsKey('Python')) {
    $osFile = Join-Path $PSScriptRoot 'server-os.txt'
    $os = $null
    if (Test-Path $osFile) {
        foreach ($l in Get-Content $osFile) { $i = $l.LastIndexOf('='); if ($i -gt 0 -and $l.Substring(0, $i).Trim() -eq $Server) { $os = $l.Substring($i + 1).Trim() } }
    }
    if (-not $os) {
        $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        $u = (& ssh -T -o BatchMode=yes -o ConnectTimeout=10 -p $Port $Server 'uname -s' 2>$null) -join ' '
        if ($u -match 'Linux|Darwin|BSD') { $os = 'linux' }
        else {
            # Plain ver for cmd (Windows' default SSH shell); cmd /c ver for a PowerShell SSH shell.
            foreach ($probe in 'ver', 'cmd /c ver') {
                $v = (& ssh -T -o BatchMode=yes -o ConnectTimeout=10 -p $Port $Server $probe 2>$null) -join ' '
                if ($v -match 'Windows') { $os = 'windows'; break }
            }
        }
        $ErrorActionPreference = $old
        if ($os) { try { Add-Content -Path $osFile -Value "$Server=$os" } catch { } }
    }
    if ($os -eq 'windows') { $Python = ''; $RemoteScript = 'serverperf\serverstat.cmd' }
}

$Full  = [string][char]0x2588   # solid block
$Light = [string][char]0x2591   # light shade

# Units and clock: the -Units / -Clock switches, else the desktop app's app-settings.json, else defaults.
$appSettings = $null
try {
    $sf = Join-Path $PSScriptRoot 'app-settings.json'
    if (-not (Test-Path $sf)) { $sf = Join-Path $HOME 'serverperf\app-settings.json' }
    if (Test-Path $sf) { $appSettings = Get-Content $sf -Raw | ConvertFrom-Json }
} catch { }
if (-not $Units) { $Units = $(if ($appSettings -and @('windows', 'binary', 'decimal') -contains $appSettings.Units) { $appSettings.Units } else { 'windows' }) }
if (-not $Clock) { $Clock = $(if ($appSettings -and @('12', '24') -contains [string]$appSettings.Clock) { [string]$appSettings.Clock } else { '24' }) }
$UnitStep   = $(if ($Units -eq 'decimal') { 1000.0 } else { 1024.0 })
$UnitLabels = $(if ($Units -eq 'binary') { 'B', 'KiB', 'MiB', 'GiB', 'TiB' } else { 'B', 'KB', 'MB', 'GB', 'TB' })
$BW = $(if ($Units -eq 'binary') { 10 } else { 9 })   # widest size, e.g. "1023.9 MiB"
$RW = $BW + 2                                          # widest rate, e.g. "1023.9 MiB/s"
$TimeF  = $(if ($Clock -eq '12') { 'h:mm tt' } else { 'HH:mm' })
$TimeFS = $(if ($Clock -eq '12') { 'h:mm:ss tt' } else { 'HH:mm:ss' })

function Fmt-Bytes([object]$n) {
    if ($null -eq $n) { return '?' }
    $n = [double]$n
    foreach ($u in $UnitLabels) {
        if ([math]::Abs($n) -lt $UnitStep -or $u -eq $UnitLabels[-1]) {
            if ($u -eq 'B') { return ('{0:0} B' -f $n) }
            return ('{0:0.0} {1}' -f $n, $u)
        }
        $n = $n / $UnitStep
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
    $p = [math]::Max(0.0, [math]::Min(100.0, [double]$pct))
    $fill = [int][math]::Round($p / 100 * $width)
    W ($Full * $fill) (Pct-Color $p)
    W ($Light * ($width - $fill)) 'DarkGray'
}

function Fit([string]$s, [int]$n) {
    # Shorten s to n characters, keeping the end (the useful part of a path).
    if ($s.Length -le $n) { return $s }
    if ($n -le 3) { return $s.Substring($s.Length - $n) }
    return '...' + $s.Substring($s.Length - $n + 3)
}

# ---- history: recent samples kept on this PC, drawn as sparklines
$script:hist = @{}
$HistMax = 1000
$Spark = @(1..8 | ForEach-Object { [string][char](0x2580 + $_) })   # lower 1/8 .. full block

function Add-Hist([string]$key, [object]$val) {
    if (-not $script:hist.ContainsKey($key)) { $script:hist[$key] = New-Object System.Collections.Generic.List[double] }
    $q = $script:hist[$key]
    $q.Add($(if ($null -eq $val) { [double]::NaN } else { [double]$val }))
    if ($q.Count -gt $HistMax) { $q.RemoveAt(0) }
}

function Recent([string]$key, [int]$n) {
    # The last n samples, padded on the left with NaN so the graph fills from the right.
    $q = $script:hist[$key]
    $out = New-Object double[] $n
    for ($i = 0; $i -lt $n; $i++) { $out[$i] = [double]::NaN }
    if ($null -eq $q) { return ,$out }
    $take = [math]::Min($n, $q.Count)
    for ($i = 0; $i -lt $take; $i++) { $out[$n - $take + $i] = $q[$q.Count - $take + $i] }
    return ,$out
}

function Sparkline([double[]]$vals, [double]$scale, [string]$color) {
    # One character per sample; scale is the value drawn as a full block.
    $sb = New-Object System.Text.StringBuilder
    foreach ($v in $vals) {
        if ([double]::IsNaN($v)) { [void]$sb.Append(' '); continue }
        if ($scale -le 0) { [void]$sb.Append($Spark[0]); continue }
        $lvl = [int][math]::Ceiling([math]::Min(1.0, [math]::Max(0.0, $v / $scale)) * 8) - 1
        [void]$sb.Append($Spark[[math]::Max(0, $lvl)])
    }
    W $sb.ToString() $color
}

function Peak([double[]]$vals) {
    $p = [double]::NaN
    foreach ($v in $vals) { if (-not [double]::IsNaN($v) -and ([double]::IsNaN($p) -or $v -gt $p)) { $p = $v } }
    return $p
}

function Fmt-Span([double]$sec) {
    if ($sec -lt 120) { return ('{0:0}s' -f $sec) }
    if ($sec -lt 7200) { return ('{0:0}m' -f ($sec / 60)) }
    if ($sec -ge 172800) { return ('{0:0.#}d' -f ($sec / 86400)) }
    return ('{0:0.0}h' -f ($sec / 3600))
}

function Hist-Row([string]$label, [string]$key, [int]$w, [bool]$isRate) {
    $vals = Recent $key $w
    $now = $vals[$w - 1]
    $pk = Peak $vals
    NL; W $label 'Cyan'
    if ($isRate) {
        $scale = $(if ([double]::IsNaN($pk)) { 0 } else { $pk })
        Sparkline $vals $scale 'DarkCyan'
        W (("  now {0,$RW}  peak {1,$RW}") -f (Fmt-Rate $(if ([double]::IsNaN($now)) { $null } else { $now })), (Fmt-Rate $(if ([double]::IsNaN($pk)) { $null } else { $pk }))) 'Gray'
    } else {
        $c = $(if ([double]::IsNaN($now)) { 'DarkGray' } else { Pct-Color $now })
        Sparkline $vals 100 $c
        W ('  now {0,5:0.0}%   peak {1,5:0.0}%' -f $now, $pk) 'Gray'
    }
}

function Record-History($d) {
    Add-Hist 'cpu' $d.cpu.usage_percent
    Add-Hist 'mem' $d.memory.used_percent
    $rx = 0; $tx = 0
    # Physical cards only: VM traffic also crosses the bridge and tap, so adding those counts it twice.
    foreach ($x in @($d.network | Where-Object { $_ -and $_.counted -ne $false })) { $rx += $x.rx_bps; $tx += $x.tx_bps }
    Add-Hist 'rx' $rx; Add-Hist 'tx' $tx
    $r = 0; $wr = 0
    foreach ($x in @($d.disk_io | Where-Object { $_ })) { $r += $x.read_bps; $wr += $x.write_bps }
    Add-Hist 'dr' $r; Add-Hist 'dw' $wr
    foreach ($g in @($d.gpus | Where-Object { $_ })) { Add-Hist ('gpu' + $g.index) $g.usage_percent }
}

function Build-Frame($d, [int]$width, [int]$height = 1000) {
    $script:frame.Clear()

    # Layout: every row ends at the same right edge, and every big bar's
    # percentage sits in the same column.
    #   | label (7) | bar ............................ | right text (RightW) |
    $avail  = $width - 1
    $label  = 7
    $rightW = 3 * $BW + 25
    $barW   = [math]::Max(10, [math]::Min(120, $avail - $label - $rightW))
    $pctCol = $label + $barW          # column where the percentage starts

    $up = [timespan]::FromSeconds([double]$d.uptime_seconds)
    $ts = [DateTimeOffset]::FromUnixTimeSeconds([long]$d.time).ToLocalTime().ToString($TimeFS)
    NL; W " $($d.host)" 'Cyan'
    W ("  up {0}d {1:00}h{2:00}m   updated {3}   Ctrl+C to quit" -f $up.Days, $up.Hours, $up.Minutes, $ts) 'DarkGray'

    # Alerts: one line each, or a single quiet line when all is well.
    $alerts = @($d.alerts | Where-Object { $_ })
    NL; W ' ALERTS' 'Cyan'
    if ($null -eq $d.alerts) { W '  (update serverstat.py on the server to get alerts)' 'DarkGray' }
    elseif ($alerts.Count -eq 0) { W '  none' 'DarkGray' }
    for ($i = 0; $i -lt $alerts.Count; $i++) {
        $a = $alerts[$i]
        if ($i -gt 0) { NL; W '       ' }
        $since = [DateTimeOffset]::FromUnixTimeSeconds([long]$a.since).ToLocalTime().ToString($TimeF)
        if ($a.level -eq 'crit') { W '  CRITICAL ' 'Red' } else { W '  WARNING  ' 'Yellow' }
        W $a.message $(if ($a.level -eq 'crit') { 'Red' } else { 'Yellow' })
        W "  since $since" 'DarkGray'
    }
    NL

    # CPU
    $c = $d.cpu
    NL; W ' CPU   ' 'Cyan'; Bar $c.usage_percent $barW
    W (' {0,5:0.0}%' -f $c.usage_percent) (Pct-Color $c.usage_percent)
    if ($null -ne $d.temps.cpu_celsius) { W ('  {0:0}' -f $d.temps.cpu_celsius) (Temp-Color $d.temps.cpu_celsius $null); W "$([char]0xB0)C" 'Gray' }
    if ($c.freq_mhz) { W ("  {0} MHz" -f $c.freq_mhz) 'Gray' }
    if ($c.load_avg) { W ("  load {0}" -f ((@($c.load_avg) | ForEach-Object { '{0:0.00}' -f $_ }) -join ' ')) 'Gray' }
    if ($c.model) { NL; W ("       {0}, {1} threads" -f $c.model, $c.count) 'DarkGray' }

    # Per-core: an aligned grid spanning the same width as the bars above,
    # with rows as even as possible (8 threads -> 2 rows of 4).
    $cores = @($c.per_core_percent)
    if ($cores.Count -gt 0) {
        $area = $barW + 7                              # bar + its percentage
        $numW = ([string]($cores.Count - 1)).Length
        $gap  = 3
        $minCell = $numW + 1 + 4 + 5 + $gap
        $cols = [math]::Max(1, [math]::Min($cores.Count, [int][math]::Floor(($area + $gap) / $minCell)))
        $rows = [int][math]::Ceiling($cores.Count / $cols)
        $cols = [int][math]::Ceiling($cores.Count / $rows)
        $cell = [int][math]::Floor(($area + $gap) / $cols)
        $cb   = [math]::Max(4, $cell - $numW - 1 - 5 - $gap)
        for ($i = 0; $i -lt $cores.Count; $i++) {
            if ($i % $cols -eq 0) { NL; W '       ' }
            W (("{0,$numW} ") -f $i) 'DarkGray'
            Bar $cores[$i] $cb
            W (' {0,3:0}%' -f $cores[$i]) (Pct-Color $cores[$i])
            if (($i + 1) % $cols -ne 0) { W (' ' * $gap) }
        }
    }

    # Memory
    $m = $d.memory
    NL; NL; W ' MEM   ' 'Cyan'; Bar $m.used_percent $barW
    W (' {0,5:0.0}%' -f $m.used_percent) (Pct-Color $m.used_percent)
    W (("  {0,$BW} / {1,-$BW}  cache {2}") -f (Fmt-Bytes $m.used_bytes), (Fmt-Bytes $m.total_bytes), (Fmt-Bytes $m.cached_bytes)) 'Gray'
    NL; W ' SWAP  ' 'Cyan'
    if ($m.swap_total_bytes -gt 0) {
        Bar $m.swap_used_percent $barW
        W (' {0,5:0.0}%' -f $m.swap_used_percent) (Pct-Color $m.swap_used_percent)
        W (("  {0,$BW} / {1,-$BW}") -f (Fmt-Bytes $m.swap_used_bytes), (Fmt-Bytes $m.swap_total_bytes)) 'Gray'
    } else { W 'none' 'DarkGray' }

    $histAt = $script:frame.Count   # history goes here, sized to the room left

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
            W (("  {0,$BW} / {1,-$BW}") -f (Fmt-Bytes $g.mem_used_bytes), (Fmt-Bytes $g.mem_total_bytes)) 'Gray'
        }
    }
    if (@($d.gpus).Count -eq 0) { NL; NL; W ' GPU   ' 'Cyan'; W 'none detected' 'DarkGray' }

    # Disks: mount names in a column sized to the longest one, bars ending
    # in the same column as the bars above.
    # Incus storage pools sit under the filesystem they live on (or on their own), and
    # each pool's containers and VMs under the pool, with tree lines.
    $pools = @($d.storage_pools | Where-Object { $_ })
    $disks = @($d.disks | Where-Object { $_ -and ($HideMounts -notcontains [string]$_.mount) -and -not ($pools.Count -gt 0 -and $_.pool) })
    NL; NL; W ' DISKS' 'Cyan'
    # One list of rows: label (with its tree prefix), numbers, and a note.
    $rows = New-Object System.Collections.ArrayList
    $addPool = {
        param($p, $pre, $kidPre)
        [void]$rows.Add(@{ label = $pre + [string]$p.name; pct = $p.used_percent; used = $p.used_bytes; total = $p.total_bytes; free = $p.free_bytes; note = 'pool ' + $p.driver })
        $kids = @($p.instances | Where-Object { $_ -and -not ($_.mount -and $HideMounts -contains [string]$_.mount) })
        for ($j = 0; $j -lt $kids.Count; $j++) {
            $i = $kids[$j]
            $branch = if ($j -eq $kids.Count - 1) { [string][char]0x2514 + [char]0x2500 + ' ' } else { [string][char]0x251C + [char]0x2500 + ' ' }
            $free = if ($i.total_bytes) { $i.total_bytes - $i.used_bytes } else { $null }
            [void]$rows.Add(@{ label = $kidPre + $branch + [string]$i.name; pct = $i.used_percent; used = $i.used_bytes; total = $i.total_bytes; free = $free
                note = $(if ($i.type -eq 'vm') { 'VM' } else { 'container' }) + $(if ($i.status -ne 'running') { ', ' + $i.status } else { '' }) + $(if ($i.snapshots) { ', ' + $i.snapshots + ' snap' } else { '' }); off = ($i.status -ne 'running') })
        }
    }
    $mounts = @($disks | ForEach-Object { [string]$_.mount })
    $backups = @($d.backup_sets | Where-Object { $_ })
    $nowUnix = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    foreach ($k in $disks) {
        [void]$rows.Add(@{ label = [string]$k.mount; pct = $k.used_percent; used = $k.used_bytes; total = $k.total_bytes; free = $k.free_bytes; note = $k.fs })
        $inside = @($pools | Where-Object { $_.parent_mount -eq $k.mount })
        $here = @($backups | Where-Object { $_.mount -eq $k.mount })
        $nKids = $inside.Count + $here.Count
        for ($j = 0; $j -lt $inside.Count; $j++) {
            $last = $j -eq $nKids - 1
            & $addPool $inside[$j] ('  ' + $(if ($last) { [string][char]0x2514 } else { [string][char]0x251C }) + [char]0x2500 + ' ') ('  ' + $(if ($last) { ' ' } else { [string][char]0x2502 }) + '    ')
        }
        for ($j = 0; $j -lt $here.Count; $j++) {
            # A backup folder: its bar is its share of this filesystem.
            $b = $here[$j]
            $last = $inside.Count + $j -eq $nKids - 1
            $share = if ($null -ne $b.size_bytes -and $k.total_bytes) { 100.0 * $b.size_bytes / $k.total_bytes } else { $null }
            $size = if ($null -eq $b.size_bytes) { 'size ?' } else { $(if ($b.size_partial) { '>=' } else { '' }) + (Fmt-Bytes $b.size_bytes) }
            $when = if ($b.newest) { 'newest ' + (Fmt-Span ($nowUnix - [double]$b.newest)) + ' ago' } else { 'no copy yet' }
            [void]$rows.Add(@{ label = '  ' + $(if ($last) { [string][char]0x2514 } else { [string][char]0x251C }) + [char]0x2500 + ' ' + [string]$b.name; pct = $share
                text = ('backup  {0}, {1}' -f $size, $when) + $(if ($b.instance) { ', ' + $b.instance } else { '' }) })
        }
    }
    foreach ($p in @($pools | Where-Object { -not $_.parent_mount -or ($mounts -notcontains [string]$_.parent_mount) })) { & $addPool $p '' '  ' }
    if ($rows.Count -gt 0) {
        $mw = ($rows | ForEach-Object { $_.label.Length } | Measure-Object -Maximum).Maximum
        $mw = [int][math]::Max(6, [math]::Min([math]::Min($mw, 30), $pctCol - 3 - 10))
        $db = [math]::Max(10, $pctCol - 3 - $mw)
        foreach ($k in $rows) {
            NL; W ('  {0} ' -f (Fit $k.label $mw).PadRight($mw)) $(if ($k.off) { 'DarkGray' } else { 'Gray' }); Bar $k.pct $db
            if ($null -ne $k.pct) { W (' {0,5:0.0}%' -f $k.pct) (Pct-Color $k.pct) } else { W '     - ' 'DarkGray' }
            if ($k.text) {
                W ('  ' + $k.text) 'Gray'
            } elseif ($k.total) {
                W (("  {0,$BW} / {1,-$BW} {2,$BW} free  {3}") -f (Fmt-Bytes $k.used), (Fmt-Bytes $k.total), (Fmt-Bytes $k.free), $k.note) 'Gray'
            } else {
                W (("  {0,$BW} used{1}  {2}") -f (Fmt-Bytes $k.used), (' ' * ($BW + 3)), $k.note) 'Gray'
            }
        }
    }
    # Every physical disk is always listed, idle or not, so rows below never jump.
    $io = @($d.disk_io | Where-Object { $_ })
    if ($io.Count -gt 0) {
        $nmW  = ($io | ForEach-Object { ([string]$_.name).Length } | Measure-Object -Maximum).Maximum
        $cellW = $nmW + 2 * $RW + 11
        $perRow = [math]::Max(1, [int][math]::Floor(($avail - 7) / $cellW))
        for ($j = 0; $j -lt $io.Count; $j++) {
            $x = $io[$j]
            if ($j % $perRow -eq 0) { NL; W $(if ($j -eq 0) { '  I/O  ' } else { '       ' }) 'DarkGray' }
            W (([string]$x.name).PadRight($nmW)) 'Gray'
            W (("  r {0,$RW}") -f (Fmt-Rate $x.read_bps)) 'Green'
            W (("  w {0,$RW}   ") -f (Fmt-Rate $x.write_bps)) 'Yellow'
        }
    }

    # Disk and RAID health (once the server's health timer is set up).
    $hl = $d.disk_health
    if ($hl) {
        NL; NL; W ' HEALTH' 'Cyan'
        $sev = { param($o) if ($o -ge 2) { 'Red' } elseif ($o -ge 1) { 'Yellow' } else { 'Green' } }
        foreach ($c in @($hl.controllers | Where-Object { $_ })) {
            W (' {0} ' -f $c.model) 'Gray'; W $c.status (& $sev $c.ok)
            if ($c.battery) { W '  battery ' 'DarkGray'; W $c.battery.state (& $sev $c.battery.ok) }
        }
        foreach ($v in @($hl.volumes | Where-Object { $_ })) {
            W '   ' ; W ('{0} {1} ' -f $(if ($v.name) { $v.name } else { $v.id }), $v.raid) 'Gray'; W $v.state (& $sev $v.ok)
        }
        if ($hl.age_seconds -gt 1800) { W ('   checked {0} min ago' -f [int]($hl.age_seconds / 60)) 'Yellow' }
        $drv = @($hl.drives | Where-Object { $_ })
        if ($drv.Count -gt 0) {
            $cellW = 38
            $perRow = [math]::Max(1, [int][math]::Floor(($avail - 7) / $cellW))
            for ($j = 0; $j -lt $drv.Count; $j++) {
                $x = $drv[$j]
                if ($j % $perRow -eq 0) { NL; W '       ' }
                W ([string][char]0x25CF + ' ') (& $sev $x.ok)
                W ((Fit ([string]$x.slot) 8).PadRight(9)) 'Gray'
                $st = [string]$x.state
                if ($x.problems -and @($x.problems).Count -gt 0 -and $x.ok -lt 2) { $st = @($x.problems)[0] }
                W ((Fit $st 16).PadRight(17)) (& $sev $x.ok)
                W ($(if ($null -ne $x.temp_c) { '{0,3}{1}C' -f $x.temp_c, [char]0xB0 } else { '     ' }) + '   ') (Temp-Color $x.temp_c 55)
            }
        }
        foreach ($e in @($hl.errors | Where-Object { $_ })) { NL; W ('       ' + $e) 'DarkGray' }
    }

    # Fans and power from the BMC (iDRAC).
    $ip = $d.ipmi
    if ($ip) {
        NL; NL; W ' POWER ' 'Cyan'
        if ($null -ne $ip.power_watts) { W ('{0,4:0} W ' -f $ip.power_watts) 'Yellow' }
        W '  fans ' 'DarkGray'
        foreach ($f in @($ip.fans | Where-Object { $_ })) {
            W ('{0} ' -f $f.name) 'Gray'
            W ('{0} ' -f $f.rpm) $(if ($f.ok -ge 2) { 'Red' } elseif ($f.ok -ge 1) { 'Yellow' } else { 'Green' })
        }
        foreach ($t in @($ip.temps | Where-Object { $_ })) { W ('  {0} ' -f $t.name) 'DarkGray'; W ('{0:0}{1}C' -f $t.celsius, [char]0xB0) (Temp-Color $t.celsius $null) }
        foreach ($psu in @($ip.psus | Where-Object { $_ })) {
            W ('  {0} ' -f $psu.name) 'DarkGray'
            W $(if ($psu.ac_lost) { 'no power' } elseif ($psu.ok -ge 1) { $psu.text } else { 'ok' }) $(if ($psu.ok -ge 2) { 'Red' } elseif ($psu.ok -ge 1) { 'Yellow' } else { 'Green' })
        }
    }

    # UPS (through NUT on the server).
    $upsd = $d.ups
    if ($upsd) {
        NL; NL; W ' UPS   ' 'Cyan'
        $units = @($upsd.units | Where-Object { $_ })
        if ($units.Count -eq 0) { W 'none found (plug its USB cable into the server, then Settings > UPS in the app)' 'DarkGray' }
        foreach ($u in $units) {
            if ($u.lost) { W ('{0}: no contact ({1})  ' -f $u.name, $u.error) 'Yellow'; continue }
            $state = if ($u.low_battery) { 'BATTERY LOW' } elseif ($u.on_battery) { 'ON BATTERY' } else { 'on mains' }
            W ('{0} ' -f $state) $(if ($u.low_battery) { 'Red' } elseif ($u.on_battery) { 'Yellow' } else { 'Green' })
            if ($null -ne $u.charge_percent) { W ('  battery {0:0}%' -f $u.charge_percent) 'Gray' }
            if ($null -ne $u.runtime_seconds) { W ('  {0:0} min left' -f ($u.runtime_seconds / 60)) 'Gray' }
            if ($null -ne $u.load_percent) { W ('  load {0:0}%' -f $u.load_percent) 'DarkGray' }
            if ($u.replace_battery) { W '  replace battery' 'Yellow' }
        }
    }

    # SSH logins (kept by the server's recorder): one line, so the screen doesn't jump.
    $lg = $d.logins
    if ($lg) {
        NL; NL; W ' LOGINS' 'Cyan'
        if ($lg.error) { W (' cannot read the log: {0}' -f $lg.error) 'Yellow' }
        else {
            $newl = @($lg.new | Where-Object { $_ })
            if ($newl.Count -gt 0) { W (' NEW: {0}  ' -f (($newl | ForEach-Object { '{0} from {1}' -f $_.user, $_.ip }) -join ', ')) 'Yellow' }
            $src = @($lg.sources | Where-Object { $_ })
            if ($src.Count -gt 0) {
                $s0 = $src[0]
                $mins = [math]::Max(0, [int](([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() - $s0.last) / 60))
                W (' {0}@{1} last {2} min ago' -f $s0.user, $s0.ip, $mins) 'Gray'
                if ($src.Count -gt 1) { W (' (+{0} more)' -f ($src.Count - 1)) 'DarkGray' }
            } else { W ' no logins in 7 days' 'DarkGray' }
            W ('   failed {0} in 10 min' -f $lg.failed_recent) $(if ($lg.failed_recent -ge 20) { 'Red' } elseif ($lg.failed_recent -gt 0) { 'Yellow' } else { 'DarkGray' })
            W (', {0} in 24 h' -f $lg.failed_24h) 'DarkGray'
        }
    }

    # Failed services and pending updates.
    $sy = $d.system
    if ($sy) {
        $fu = @($sy.failed_units | Where-Object { $_ })
        NL; NL; W ' SYSTEM' 'Cyan'
        if ($fu.Count -gt 0) { W (' {0} failed: ' -f $fu.Count) 'Red'; W ((($fu | ForEach-Object { $_.unit }) -join ', ')) 'Red' }
        else { W ' services ok' 'Green' }
        if ($null -ne $sy.updates) {
            W '   updates ' 'DarkGray'
            W ('{0}' -f $sy.updates) $(if ($sy.security_updates -gt 0) { 'Yellow' } else { 'Gray' })
            if ($sy.security_updates -gt 0) { W (' ({0} security)' -f $sy.security_updates) 'Yellow' }
        }
        if ($sy.reboot_required) { W '   restart needed' 'Yellow' }
    }

    # Network
    $net = @($d.network | Where-Object { $_ })
    if ($net.Count -gt 0) {
        NL; NL; W ' NET   ' 'Cyan'
        foreach ($x in $net) {
            if ($x.counted -eq $false) { continue }
            W ('{0} ' -f $x.name) 'Gray'; W (("down {0,$RW}") -f (Fmt-Rate $x.rx_bps)) 'Green'; W (("  up {0,$RW}    ") -f (Fmt-Rate $x.tx_bps)) 'Yellow'
        }
        $virt = @($net | Where-Object { $_.counted -eq $false })
        if ($virt.Count -gt 0) {
            NL; W '       ' 'Gray'
            W ('not in total (bridges, VM taps): ' + (($virt | ForEach-Object { '{0} {1}/{2}' -f $_.name, (Fmt-Rate $_.rx_bps), (Fmt-Rate $_.tx_bps) }) -join ', ')) 'DarkGray'
        }
    }

    # VMs and containers (only when the server reports them).
    $inst = @($d.instances | Where-Object { $_ })
    $instErr = @($d.instance_errors | Where-Object { $_ })
    if ($inst.Count -gt 0 -or $instErr.Count -gt 0) {
        NL; NL; W ' INST  ' 'Cyan'
        $run = @($inst | Where-Object { $_.status -eq 'running' }).Count
        W ('{0} running, {1} stopped' -f $run, ($inst.Count - $run)) 'Gray'
        if ($inst.Count -gt 0) {
            $nmW = [math]::Min(24, [math]::Max(6, ($inst | ForEach-Object { ([string]$_.name).Length } | Measure-Object -Maximum).Maximum))
            $barW = [math]::Max(6, [math]::Min(20, $avail - $nmW - 62))
            foreach ($x in $inst) {
                NL; W '  '
                $kind = switch ($x.type) { 'vm' { 'VM ' } 'docker' { 'DKR' } default { 'CT ' } }
                $on = $x.status -eq 'running'
                W ([string][char]0x25CF + ' ') $(if ($on) { 'Green' } else { 'DarkGray' })
                W ($kind + ' ') 'DarkCyan'
                W ((Fit ([string]$x.name) $nmW).PadRight($nmW) + ' ') $(if ($on) { 'White' } else { 'DarkGray' })
                if (-not $on) { W ([string]$x.status) 'DarkGray'; continue }
                Bar $x.cpu_percent $barW
                W (' {0,5:0.0}%' -f [double]$x.cpu_percent) (Pct-Color $x.cpu_percent)
                $mem = Fmt-Bytes $x.mem_used_bytes
                if ($x.mem_limit_bytes) { $mem = '{0}/{1}' -f $mem, (Fmt-Bytes $x.mem_limit_bytes) }
                W (("  mem {0,-$(2 * $BW + 1)}") -f $mem) 'Gray'
                W ((" down {0,$RW}") -f (Fmt-Rate $x.rx_bps)) 'Green'
                W (("  up {0,$RW}") -f (Fmt-Rate $x.tx_bps)) 'Yellow'
                if ($x.ipv4) { W ('  ' + $x.ipv4) 'DarkGray' }
            }
        }
        foreach ($e in $instErr) { NL; W ('  ' + $e) 'Yellow' }
    }

    # Temperature sensors: a grid of evenly stretched columns.
    $sensors = @($d.temps.sensors | Where-Object { $_ })
    if ($sensors.Count -gt 0) {
        NL; NL; W ' TEMPS' 'Cyan'
        $area = $avail - 2
        $cols = [math]::Max(1, [math]::Min($sensors.Count, [int][math]::Floor($area / 32)))
        $rows = [int][math]::Ceiling($sensors.Count / $cols)
        $cols = [int][math]::Ceiling($sensors.Count / $rows)
        $cell = [int][math]::Floor($area / $cols)
        $nw = [math]::Max(4, $cell - 11)
        for ($i = 0; $i -lt $sensors.Count; $i++) {
            $s = $sensors[$i]
            if ($i % $cols -eq 0) { NL; W '  ' }
            $name = ('{0}/{1}' -f $s.chip, $s.label)
            if ($name.Length -gt $nw) { $name = $name.Substring(0, $nw) }
            W ($name.PadRight($nw)) 'Gray'
            W ('{0,6:0.0}' -f $s.celsius) (Temp-Color $s.celsius $s.high)
            W "$([char]0xB0)C   " 'Gray'
        }
    }
    # History: sparklines, one character per sample, newest on the right,
    # lined up with the bars above. Rows are added in order of importance
    # while they fit the window height, so the rest of the screen never
    # gets pushed off the bottom.
    $rowsList = @(@(' CPU   ', 'cpu', $false), @(' MEM   ', 'mem', $false))
    foreach ($g in @($d.gpus | Where-Object { $_ })) { $rowsList += ,@((' GPU{0}  ' -f $g.index), ('gpu' + $g.index), $false) }
    $rowsList += ,@(' NET dn', 'rx', $true)
    $rowsList += ,@(' NET up', 'tx', $true)
    $rowsList += ,@(' DSK rd', 'dr', $true)
    $rowsList += ,@(' DSK wr', 'dw', $true)
    $room = ($height - 1) - $script:frame.Count - 2       # blank line + header
    if ($room -ge 1) {
        $main = $script:frame
        $script:frame = New-Object System.Collections.ArrayList
        NL; NL; W ' HISTORY' 'Cyan'
        W ('  last {0} of this session, one column = {1} s   (serverperf -History 24h for longer)' -f (Fmt-Span ($barW * $Interval)), $Interval) 'DarkGray'
        $n = [math]::Min($room, $rowsList.Count)
        for ($r = 0; $r -lt $n; $r++) { Hist-Row $rowsList[$r][0] $rowsList[$r][1] $barW $rowsList[$r][2] }
        $hl = $script:frame
        $script:frame = $main
        $script:frame.InsertRange($histAt, $hl)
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

# ---- -History: one page of charts from the recorder's database on the server
function Hist-Spark([object[]]$vals, [double]$lo, [double]$hi, [string]$kind) {
    # One character per point. kind: pct, temp or rate (sets the colors).
    foreach ($v in $vals) {
        if ($null -eq $v) { W ' '; continue }
        $f = $(if ($hi -gt $lo) { ([double]$v - $lo) / ($hi - $lo) } else { 0 })
        $lvl = [math]::Max(0, [int][math]::Ceiling([math]::Min(1.0, [math]::Max(0.0, $f)) * 8) - 1)
        $col = switch ($kind) { 'pct' { Pct-Color $v } 'temp' { Temp-Color $v $null } default { 'DarkCyan' } }
        W $Spark[$lvl] $col
    }
}

function Show-History([string]$span) {
    $width = [Console]::WindowWidth
    $labelW = 18
    $CW = $RW + 1                     # one min / avg / max column
    $rightW = 3 * $CW + 2
    $points = [math]::Max(20, [math]::Min(500, $width - 1 - $labelW - $rightW))
    Write-Host "Fetching $span of history from $Server ..." -ForegroundColor Cyan
    $cmd = "$Python $RemoteScript --history $span --points $points"
    $out = & ssh -T -p $Port $Server $cmd
    $line = @($out | Where-Object { $_ -and $_[0] -eq '{' } | Select-Object -Last 1)
    if (-not $line) { Write-Host "No answer from the server (ssh exit code $LASTEXITCODE)." -ForegroundColor Red; exit 1 }
    $h = $line[0] | ConvertFrom-Json
    if ($h.error) {
        Write-Host $h.error -ForegroundColor Yellow
        Write-Host 'Install the recorder on the server first, see "History" in the README.' -ForegroundColor DarkGray
        exit 1
    }
    $series = @{}; foreach ($p in $h.series.PSObject.Properties) { $series[$p.Name] = @($p.Value) }
    $stats  = @{}; foreach ($p in $h.stats.PSObject.Properties) { $stats[$p.Name] = $p.Value }

    # [label, key, kind, lo, hi] in display order; keys that were never recorded are skipped.
    $rows = New-Object System.Collections.ArrayList
    function Add-Row($label, $key, $kind, $lo, $hi) { if ($series.ContainsKey($key)) { [void]$rows.Add(@($label, $key, $kind, $lo, $hi)) } }
    Add-Row 'CPU' 'cpu' 'pct' 0 100
    Add-Row 'CPU temp' 'cpu_temp' 'temp' 20 100
    Add-Row 'Load (1 min)' 'load' 'rate' 0 0
    Add-Row 'Memory' 'mem' 'pct' 0 100
    Add-Row 'Swap' 'swap' 'pct' 0 100
    foreach ($k in ($series.Keys | Where-Object { $_ -match '^gpu\d+$' } | Sort-Object)) {
        Add-Row ($k.ToUpper()) $k 'pct' 0 100
        Add-Row ($k.ToUpper() + ' temp') ($k + '_temp') 'temp' 20 100
        Add-Row ($k.ToUpper() + ' VRAM') ($k + '_vram') 'pct' 0 100
    }
    foreach ($k in ($series.Keys | Where-Object { $_ -like 'disk:*' } | Sort-Object)) {
        $m = $k.Substring(5)
        if ($HideMounts -notcontains $m) { Add-Row ('Disk ' + $m) $k 'pct' 0 100 }
    }
    Add-Row 'Disk read' 'io_read' 'rate' 0 0
    Add-Row 'Disk write' 'io_write' 'rate' 0 0
    Add-Row 'Net down' 'net_rx' 'rate' 0 0
    Add-Row 'Net up' 'net_tx' 'rate' 0 0
    foreach ($k in ($series.Keys | Where-Object { $_ -like 'temp:*' -and $_ -notlike 'temp:coretemp/Core*' } | Sort-Object)) {
        Add-Row ($k.Substring(5)) $k 'temp' 20 100
    }

    $script:frame.Clear()
    $from = [DateTimeOffset]::FromUnixTimeSeconds([long]$h.from).ToLocalTime()
    $to   = [DateTimeOffset]::FromUnixTimeSeconds([long]$h.to).ToLocalTime()
    $fmt  = $(if ($h.to - $h.from -gt 86400) { "ddd MMM d $TimeF" } else { $TimeF })
    NL; W " $($h.host)" 'Cyan'; W ("  history, last $span   one column = {0}" -f (Fmt-Span $h.step)) 'DarkGray'
    if ($h.recording_since) {
        $since = [DateTimeOffset]::FromUnixTimeSeconds([long]$h.recording_since).ToLocalTime()
        if ($h.recording_since -gt $h.from) { W ('   recording since {0}' -f $since.ToString("ddd MMM d $TimeF")) 'Yellow' }
    }
    NL; W (' ' * ($labelW + $points)); W (("{0,$CW}{1,$CW}{2,$CW}") -f 'min', 'avg', 'max') 'DarkGray'
    foreach ($r in $rows) {
        $label, $key, $kind, $lo, $hi = $r
        $vals = $series[$key]; $st = $stats[$key]
        if ($kind -eq 'rate') { $hi = [double]$st.max }
        NL; W (' ' + (Fit $label ($labelW - 2)).PadRight($labelW - 1)) 'Cyan'
        Hist-Spark $vals $lo $hi $kind
        $f = switch ($kind) {
            'pct'  { { param($v) '{0:0.0}%' -f $v } }
            'temp' { { param($v) ('{0:0}' -f $v) + [char]0xB0 + 'C' } }
            default { if ($key -eq 'load') { { param($v) '{0:0.00}' -f $v } } else { { param($v) Fmt-Rate $v } } }
        }
        W (("{0,$CW}{1,$CW}{2,$CW}") -f (& $f $st.min), (& $f $st.avg), (& $f $st.max)) 'Gray'
    }
    # Time axis under the charts.
    $a = $from.ToString($fmt); $b = $to.ToString($fmt)
    NL; W (' ' * $labelW); W ($a + (' ' * [math]::Max(1, $points - $a.Length - $b.Length)) + $b) 'DarkGray'
    if ($rows.Count -eq 0) { NL; W ' Nothing recorded in this period yet.' 'Yellow' }

    # Alerts the recorder logged in this period, newest last.
    $al = @($h.alerts | Where-Object { $_ })
    NL; NL; W ' ALERTS' 'Cyan'
    if ($null -eq $h.alerts) { W '  (update serverstat.py on the server to log alerts)' 'DarkGray' }
    elseif ($al.Count -eq 0) { W "  none in the last $span" 'DarkGray' }
    else { W ("  {0} in the last {1}" -f $al.Count, $span) 'DarkGray' }
    $tf = "ddd MMM d $TimeF"
    foreach ($a in ($al | Select-Object -Last 30)) {
        $st = [DateTimeOffset]::FromUnixTimeSeconds([long]$a.started).ToLocalTime()
        $end = $(if ($null -eq $a.ended) { 'still active' } else {
            $e = [DateTimeOffset]::FromUnixTimeSeconds([long]$a.ended).ToLocalTime()
            'to ' + $e.ToString($TimeF) + ' (' + (Fmt-Span ([double]$a.ended - [double]$a.started)) + ')' })
        NL; W ('  ' + $st.ToString($tf) + '  ') 'Gray'
        if ($a.level -eq 'crit') { W 'CRITICAL ' 'Red' } else { W 'WARNING  ' 'Yellow' }
        W ([string]$a.message) $(if ($a.level -eq 'crit') { 'Red' } else { 'Yellow' })
        W ('  ' + $end) $(if ($null -eq $a.ended) { 'Red' } else { 'DarkGray' })
    }
    if ($al.Count -gt 30) { NL; W ('  ... {0} older alerts not shown' -f ($al.Count - 30)) 'DarkGray' }

    Clear-Host
    foreach ($ln in $script:frame) {
        $used = 0
        foreach ($seg in $ln) {
            $t = [string]$seg[0]; $room = $width - 1 - $used
            if ($room -le 0) { break }
            if ($t.Length -gt $room) { $t = $t.Substring(0, $room) }
            Write-Host $t -NoNewline -ForegroundColor $seg[1]; $used += $t.Length
        }
        Write-Host ''
    }
}

# ---- alerts: Windows notifications when an alert starts, gets worse or clears
$script:known = @{}        # alert key -> last alert object seen
$script:balloon = $null

function Show-Popup([string]$title, [string]$text, [bool]$crit) {
    if ($NoPopups) { return }
    try {
        # Windows 10/11 toast, through Windows PowerShell's own app id.
        [void][Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
        [void][Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime]
        $esc = { param($x) [Security.SecurityElement]::Escape($x) }
        $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
        $audio = $(if ($crit) { "<audio src='ms-winsoundevent:Notification.Reminder'/>" } else { '' })
        $xml.LoadXml("<toast><visual><binding template='ToastGeneric'><text>$(& $esc $title)</text><text>$(& $esc $text)</text></binding></visual>$audio</toast>")
        $appId = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId).Show([Windows.UI.Notifications.ToastNotification]::new($xml))
        return
    } catch { }
    try {
        # Fallback (PowerShell 7, older Windows): a tray balloon.
        if (-not $script:balloon) {
            Add-Type -AssemblyName System.Windows.Forms, System.Drawing
            $script:balloon = New-Object System.Windows.Forms.NotifyIcon
            $script:balloon.Icon = [System.Drawing.SystemIcons]::Warning
            $script:balloon.Text = 'ServerPerf'
            $script:balloon.Visible = $true
        }
        $script:balloon.ShowBalloonTip(10000, $title, $text, $(if ($crit) { 'Error' } else { 'Warning' }))
    } catch { [Console]::Beep(880, 300) }
}

function Check-Alerts($d) {
    if ($null -eq $d.alerts) { return }       # old serverstat.py without alerts
    $now = @{}
    foreach ($a in @($d.alerts | Where-Object { $_ })) {
        $now[[string]$a.key] = $a
        $old = $script:known[[string]$a.key]
        if ($null -eq $old) {
            Show-Popup ('{0}: {1}' -f $d.host, $(if ($a.level -eq 'crit') { 'CRITICAL' } else { 'Warning' })) $a.message ($a.level -eq 'crit')
        } elseif ($old.level -ne 'crit' -and $a.level -eq 'crit') {
            Show-Popup ('{0}: CRITICAL' -f $d.host) $a.message $true
        }
    }
    foreach ($k in @($script:known.Keys)) {
        if (-not $now.ContainsKey($k)) { Show-Popup ('{0}: back to normal' -f $d.host) ('Cleared: ' + $script:known[$k].message) $false }
    }
    $script:known = $now
    try {
        $n = $now.Count
        $Host.UI.RawUI.WindowTitle = $(if ($n) { "($n alert$(if ($n -gt 1) { 's' })) ServerPerf $($d.host)" } else { "ServerPerf $($d.host)" })
    } catch { }
}

if ($History) { Show-History $History; exit 0 }

# ---- -Network: who the server is talking to
function Col([string]$s, [int]$n) { return ('{0,-' + $n + '}') -f (Fit $s $n) }
function Build-NetFrame($d, [int]$width, [int]$height) {
    $script:frame = New-Object System.Collections.ArrayList
    NL; W (' {0}  network   ' -f $d.host) 'White'; W ([DateTimeOffset]::FromUnixTimeSeconds([long]$d.time).LocalDateTime.ToString($TimeFS) + '   Ctrl+C to quit') 'DarkGray'
    $notes = @{ no_helper = 'Only your own programs are named until server controls are set up (run the server update).';
                helper_denied = 'The ServerPerf helper is not allowed yet, so only your own programs are named. Run the server update.';
                helper_old = 'The server helper is older than this script. Run the server update.';
                no_conntrack_tool = 'VM/container connections need conntrack on the server: sudo apt install conntrack' }
    foreach ($k in @($d.notes | Where-Object { $_ })) { if ($notes[$k]) { NL; W (' ' + $notes[$k]) 'Yellow' } }
    if ($d.conntrack -eq 'acct_off') { NL; W ' VM/container speeds need byte counting: sudo sysctl net.netfilter.nf_conntrack_acct=1' 'Yellow' }
    NL; NL; W ' INTERFACES' 'Cyan'
    foreach ($i in @($d.interfaces | Where-Object { $_ })) {
        NL; $c = $(if ($i.counted) { 'Gray' } else { 'DarkGray' })
        W ('  {0} {1} {2} ' -f (Col $i.name 14), (Col ($i.kind + $(if ($i.counted) { ' (total)' } else { '' })) 17), (Col ((@($i.addresses) -join ' ')) 26)) $c
        W ('down {0,10}' -f (Fmt-Rate $i.rx_bps)) $(if ($i.counted) { 'Green' } else { 'DarkGray' })
        W ('   up {0,10}' -f (Fmt-Rate $i.tx_bps)) $(if ($i.counted) { 'Yellow' } else { 'DarkGray' })
    }
    NL; NL; W ' BY PROGRAM' 'Cyan'
    foreach ($g in @($d.programs | Where-Object { $_ } | Select-Object -First 8)) {
        NL; W ('  {0} {1,4} conn ' -f (Col $(if ($g.process -eq '?') { 'unknown (other user)' } else { $g.process }) 32), $g.connections) 'Gray'
        W ('down {0,10}' -f (Fmt-Rate $g.rx_bps)) 'Green'; W ('   up {0,10}' -f (Fmt-Rate $g.tx_bps)) 'Yellow'
    }
    NL; NL; W (' CONNECTIONS  {0} open' -f $d.connections_total) 'Cyan'
    if ($d.time_wait) { W ('  {0} closing' -f $d.time_wait) 'DarkGray' }
    $nameW = [math]::Max(20, $width - 70)
    $all = @($d.connections | Where-Object { $_ }) + @($d.forwarded | Where-Object { $_ } | ForEach-Object { $_ | Add-Member -NotePropertyName process -NotePropertyValue ('vm:' + $(if ($_.instance) { $_.instance } else { $_.inside })) -Force -PassThru })
    $all = @($all | Sort-Object { -(([double]$_.rx_bps) + ([double]$_.tx_bps)) })
    $room = [math]::Max(3, $height - $script:frame.Count - 2)
    foreach ($x in @($all | Select-Object -First $room)) {
        $who = $(if ($x.instance -and -not $x.inside) { $x.instance } elseif ($x.name) { '{0} ({1})' -f $x.name, $x.remote } else { [string]$x.remote })
        if ($x.note) { $who += ' [' + $x.note + ']' }
        $port = $(if ($x.direction -eq 'in' -and $x.lport) { $x.lport } else { $x.rport })
        $wc = $(switch ($x.where) { 'internet' { 'White' } 'lan' { 'Gray' } default { 'DarkGray' } })
        NL; W ('  {0} ' -f $(if ($x.direction -eq 'in') { 'in ' } else { 'out' })) 'DarkGray'
        W (Col $who $nameW) $wc
        W (' {0,5} {1} ' -f $port, (Col ([string]$x.process) 16)) 'Gray'
        W ('down {0,10}' -f (Fmt-Rate $x.rx_bps)) 'Green'; W ('   up {0,10}' -f (Fmt-Rate $x.tx_bps)) 'Yellow'
    }
}

$remoteCmd = "$Python $RemoteScript --stream -i $Interval"
if ($Network) { $remoteCmd = "$Python $RemoteScript --network --stream -i $([math]::Max(2, [math]::Round($Interval)))" }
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
            if ($Network) {
                Build-NetFrame $data $w $h
            } else {
                Record-History $data
                Check-Alerts $data
                Build-Frame $data $w $h
            }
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
    if ($script:balloon) { $script:balloon.Dispose() }
}
