# Install or update the ServerPerf collector on a Windows server (Windows Server 2016 or later,
# Windows 10/11), so the desktop app and the console viewer can watch it over SSH.
#
# The desktop app runs this for you (server menu > Install or update the collector). By hand, in
# PowerShell on the Windows server, as an administrator:
#
#   & ([scriptblock]::Create((irm https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/server/install-windows.ps1)))
#
# Or from your PC, over SSH:
#
#   ssh you@winserver "powershell -NoProfile -ExecutionPolicy Bypass -Command ""& ([scriptblock]::Create((irm https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/server/install-windows.ps1)))"""
#
# What it does:
#   - installs Python 3 from python.org if no Python 3.8+ is found (the collector itself is
#     serverstat.py, the same as on Linux, with serverstat_win.py for the Windows readings)
#   - puts serverstat.py, serverstat_win.py and serverstat.cmd in %USERPROFILE%\serverperf
#   - adds the "ServerPerf recorder" scheduled task (history, alerts, Discord), which runs at
#     startup as you, whether or not you are signed in (needs an administrator)
#
# Options: -Branch NAME  -Commit SHA  -NoRecorder  -Uninstall  -Json (progress as JSON lines, for the app)
param(
    [string]$Branch = 'main',
    [string]$Commit = '',
    [switch]$NoRecorder,
    [switch]$Uninstall,
    [switch]$Json
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$Repo = 'Fultzy/SSHStats_Local'
$Dir = Join-Path $HOME 'serverperf'
$TaskName = 'ServerPerf recorder'

function Say([string]$text, [string]$step = '') {
    if ($Json) {
        $o = [ordered]@{ line = $text }
        if ($step) { $o.step = $step }
        [Console]::Out.WriteLine((ConvertTo-Json -InputObject $o -Compress))
    } else {
        Write-Host $text
    }
}

function Finish([bool]$ok, [string]$message) {
    if ($Json) {
        [Console]::Out.WriteLine((ConvertTo-Json -Compress -InputObject ([ordered]@{ ok = $ok; os = 'windows'; message = $message })))
    } else {
        Write-Host $message -ForegroundColor $(if ($ok) { 'Green' } else { 'Red' })
    }
}

# Native programs: their stderr must not count as a PowerShell error (Windows PowerShell 5.1 does that
# under ErrorActionPreference Stop), so run them with Continue and check the output instead.
function Native([scriptblock]$sb) {
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $sb } finally { $ErrorActionPreference = $old }
}

$IsAdmin = (New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)

if ($Uninstall) {
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
        Say 'Removed the recorder task.'
    }
    foreach ($f in 'serverstat.py', 'serverstat_win.py', 'serverstat.cmd', 'version.json') {
        Remove-Item -LiteralPath (Join-Path $Dir $f) -Force -ErrorAction SilentlyContinue
    }
    Finish $true "ServerPerf removed. Your history and settings are still in $Dir."
    return
}

try {
    # ---- which commit: pin every file to one, so they match
    if ($Commit -notmatch '^[0-9a-f]{40}$') {
        $Commit = ''
        if ($Branch -match '^[0-9a-f]{40}$') { $Commit = $Branch }
        else {
            try {
                $c = Invoke-RestMethod -UseBasicParsing -Headers @{ 'User-Agent' = 'serverperf-installer' } "https://api.github.com/repos/$Repo/commits/$Branch"
                if ($c.sha -match '^[0-9a-f]{40}$') { $Commit = $c.sha }
            } catch { }
        }
    }
    $Ref = if ($Commit) { $Commit } else { $Branch }
    $short = if ($Commit) { ', commit ' + $Commit.Substring(0, 7) } else { '' }
    Say "Installing ServerPerf for Windows ($Branch$short) into $Dir" 'Starting'

    # ---- Python
    function Find-Python {
        $cands = New-Object System.Collections.Generic.List[string]
        foreach ($root in @($env:ProgramFiles, (Join-Path $env:LOCALAPPDATA 'Programs\Python'))) {
            if ($root -and (Test-Path $root)) {
                Get-ChildItem -Path $root -Directory -Filter 'Python3*' -ErrorAction SilentlyContinue |
                    Sort-Object Name -Descending | ForEach-Object { $cands.Add((Join-Path $_.FullName 'python.exe')) }
            }
        }
        $py = Get-Command py.exe -ErrorAction SilentlyContinue
        if ($py) {
            try { $p = Native { & $py.Source -3 -c 'import sys; print(sys.executable)' 2>$null } | Select-Object -Last 1; if ($p) { $cands.Add("$p".Trim()) } } catch { }
        }
        $pc = Get-Command python.exe -ErrorAction SilentlyContinue
        if ($pc -and $pc.Source -notlike '*\WindowsApps\*') { $cands.Add($pc.Source) }
        foreach ($c in $cands) {
            if (-not (Test-Path $c)) { continue }
            try {
                $ok = Native { & $c -c 'import sys, sqlite3; print(1 if sys.version_info >= (3, 8) else 0)' 2>$null } | Select-Object -Last 1
                if ("$ok".Trim() -eq '1') { return $c }
            } catch { }
        }
        return $null
    }

    $Python = Find-Python
    if ($Python) {
        Say "Python found: $Python" 'Python'
    } else {
        Say 'No Python 3 found; downloading it from python.org ...' 'Installing Python'
        $url = $null
        $versions = @()
        foreach ($m in 14, 13) { foreach ($p in 20..0) { $versions += "3.$m.$p" } }
        foreach ($v in $versions) {
            $u = "https://www.python.org/ftp/python/$v/python-$v-amd64.exe"
            try {
                $r = Invoke-WebRequest -UseBasicParsing -Method Head -Uri $u -TimeoutSec 15
                if ($r.StatusCode -eq 200) { $url = $u; break }
            } catch { }
        }
        if (-not $url) { throw 'Could not find a Python installer on python.org. Install Python 3 by hand, then run this again.' }
        $exe = Join-Path $env:TEMP ([IO.Path]::GetFileName($url))
        Say "Downloading $url"
        Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $exe
        $sig = Get-AuthenticodeSignature -FilePath $exe
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'Python Software Foundation') {
            Remove-Item $exe -Force -ErrorAction SilentlyContinue
            throw "The Python installer's signature didn't check out ($($sig.Status)); not running it."
        }
        $all = if ($IsAdmin) { 1 } else { 0 }
        Say ('Installing Python ' + $(if ($IsAdmin) { 'for all users' } else { 'for this user' }) + ' (takes a minute) ...')
        $p = Start-Process -FilePath $exe -ArgumentList "/quiet InstallAllUsers=$all PrependPath=1 Include_test=0 Include_doc=0 Include_tcltk=0 Shortcuts=0" -Wait -PassThru
        Remove-Item $exe -Force -ErrorAction SilentlyContinue
        if ($p.ExitCode -ne 0) { throw "The Python installer stopped with exit code $($p.ExitCode)." }
        $Python = Find-Python
        if (-not $Python) { throw 'Python was installed but could not be found afterwards.' }
        Say "Python installed: $Python"
    }
    # Time zones for the weekly report (Windows' Python has no zone database of its own). Optional.
    try { Native { & $Python -m pip install --quiet --disable-pip-version-check --upgrade tzdata 2>&1 } | Out-Null } catch { }

    # ---- the collector
    New-Item -ItemType Directory -Force -Path $Dir | Out-Null
    foreach ($f in 'serverstat.py', 'serverstat_win.py') {
        Say "Downloading $f" 'Downloading'
        $tmp = Join-Path $Dir "$f.new"
        Invoke-WebRequest -UseBasicParsing -Uri "https://raw.githubusercontent.com/$Repo/$Ref/server/$f" -OutFile $tmp
        Move-Item -LiteralPath $tmp -Destination (Join-Path $Dir $f) -Force
    }
    # What the app and the console run over SSH: serverperf\serverstat.cmd (works from cmd and PowerShell).
    $cmd = "@echo off`r`n""$Python"" ""%~dp0serverstat.py"" %*`r`n"
    [IO.File]::WriteAllText((Join-Path $Dir 'serverstat.cmd'), $cmd, (New-Object System.Text.ASCIIEncoding))

    Say 'Checking that it reads this server ...' 'Testing'
    $out = Native { & $Python (Join-Path $Dir 'serverstat.py') 2>$null } | Out-String
    try { $r = $out | ConvertFrom-Json } catch { throw "The collector did not answer with readings:`n$out" }
    Say ('  {0}: CPU {1}%, memory {2}% used, {3} drive(s)' -f $r.host, $r.cpu.usage_percent, $r.memory.used_percent, @($r.disks).Count)

    # ---- the recorder (history, alerts with the PC off, Discord)
    $recNote = ''
    if ($NoRecorder) {
        if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
            if ($IsAdmin) { Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false; Say 'Recorder task removed.' }
        }
    } elseif (-not $IsAdmin) {
        $recNote = ' The history recorder needs an administrator: run this again as one to add it.'
        Say 'Not an administrator, so the history recorder (a scheduled task) was not added.'
    } else {
        Say 'Setting up the history recorder (scheduled task) ...' 'Recorder'
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
        $act = New-ScheduledTaskAction -Execute $Python -Argument ('"' + (Join-Path $Dir 'serverstat.py') + '" --record') -WorkingDirectory $Dir
        $trg = New-ScheduledTaskTrigger -AtStartup
        $set = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) `
            -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew
        # S4U: runs as you without storing your password (it only needs local files).
        $pri = New-ScheduledTaskPrincipal -UserId $me -LogonType S4U -RunLevel Highest
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        Register-ScheduledTask -TaskName $TaskName -Action $act -Trigger $trg -Settings $set -Principal $pri `
            -Description 'ServerPerf: records readings for History, and sends alerts (github.com/Fultzy/SSHStats_Local)' -Force | Out-Null
        Start-ScheduledTask -TaskName $TaskName
        Say 'Recorder running.'
    }

    # ---- what's installed, for the app's update check
    $opts = @()
    if ($NoRecorder) { $opts += '--no-recorder' }
    $ver = [ordered]@{ commit = $(if ($Commit) { $Commit } else { $null }); branch = $Branch; os = 'windows'
        installed = [int64]((Get-Date).ToUniversalTime() - [datetime]'1970-01-01').TotalSeconds
        options = $opts }
    [IO.File]::WriteAllText((Join-Path $Dir 'version.json'), (ConvertTo-Json -InputObject $ver -Compress) + "`n")

    Finish $true ("ServerPerf is installed on $env:COMPUTERNAME$short." + $recNote)
} catch {
    Finish $false ('Install failed: ' + $_.Exception.Message)
}
