# Orbweaver's answer channel for Claude Code's PermissionRequest hook (CB-560),
# the PowerShell twin of OrbweaverAsk.sh. Windows PowerShell 5.1 is what Claude
# Code runs this under, so nothing here may need 6 or 7: no ??, no ?., no
# ternary, no -AsHashtable, no ConvertFrom-Json -Depth.
#
#   OrbweaverAsk.ps1 -Mode ask -Seconds <n> [-TempDir <dir>]    PermissionRequest
#   OrbweaverAsk.ps1 -Mode hello [-TempDir <dir>]               SessionStart / UserPromptSubmit
#
# The reasoning is the bash twin's header, in short: stdout on a
# PermissionRequest hook is a decision, so this prints exactly one line, and only
# when Orbweaver has answered exactly this request. No verdict, a malformed one,
# one for another request, a reparse point, a file somebody else owns, an app
# that is gone, a deadline that has passed: print nothing, exit 0, and Claude
# Code leaves the terminal form working. It must not outlive its question, its
# app or its deadline, and while it waits it sleeps. The contract is
# docs/cb-560-plan.md, section 1.
#
# No [ValidateSet] and no Mandatory on purpose: a parameter-binding error prints
# to stderr and exits non-zero, and this script's whole promise is that it never
# does either. A Mode it does not know is simply "do nothing".

param(
    [string]$Mode = '',
    [string]$Seconds = '',
    # Baked in by the installer, like OrbweaverHook.ps1's own -TempDir.
    [string]$TempDir = '',
    # The WSL snippet passes this: there the process that starts this script is
    # a short-lived interop shim, so its death says nothing about Claude Code.
    # The deadline, the app grace period and the app's own withdrawal still end it.
    [switch]$NoParentCheck
)

$ErrorActionPreference = 'SilentlyContinue'

$utf8 = New-Object System.Text.UTF8Encoding($false)

function Test-Reparse([string]$Path) {
    try {
        return (([System.IO.File]::GetAttributes($Path) -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)
    } catch { return $true }
}

# Owned by this user, or by Administrators when this process is elevated (an
# elevated process's files are owned by the group).
function Test-Owned([string]$Path, [bool]$IsDirectory) {
    try {
        # Directory/File.GetAccessControl exist only on .NET Framework (Windows
        # PowerShell 5.1); under pwsh 7 the call throws, which would read as "not
        # ours" for every path. Core has the same check as an extension method on
        # DirectoryInfo/FileInfo. Not Get-Acl: a 5.1 started from pwsh can inherit
        # pwsh's PSModulePath and fail to load the module.
        if ($PSVersionTable.PSEdition -eq 'Core') {
            if ($IsDirectory) { $acl = [System.IO.FileSystemAclExtensions]::GetAccessControl((New-Object System.IO.DirectoryInfo($Path))) }
            else { $acl = [System.IO.FileSystemAclExtensions]::GetAccessControl((New-Object System.IO.FileInfo($Path))) }
        } else {
            if ($IsDirectory) { $acl = [System.IO.Directory]::GetAccessControl($Path) }
            else { $acl = [System.IO.File]::GetAccessControl($Path) }
        }
        $owner = $acl.GetOwner([System.Security.Principal.SecurityIdentifier])
        $me = [System.Security.Principal.WindowsIdentity]::GetCurrent()
        if ($owner.Equals($me.User)) { return $true }
        if ($owner.Value -eq 'S-1-5-32-544') {
            $principal = New-Object System.Security.Principal.WindowsPrincipal($me)
            return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
        }
        return $false
    } catch { return $false }
}

function Test-SafeDir([string]$Path) {
    return ([System.IO.Directory]::Exists($Path) -and -not (Test-Reparse $Path) -and (Test-Owned $Path $true))
}

function Test-SafeFile([string]$Path) {
    return ([System.IO.File]::Exists($Path) -and -not (Test-Reparse $Path) -and (Test-Owned $Path $false))
}

function Test-Alive([string]$ProcessId) {
    if ($ProcessId -notmatch '^[0-9]+$') { return $false }
    try {
        $p = [System.Diagnostics.Process]::GetProcessById([int]$ProcessId)
        return (-not $p.HasExited)
    } catch { return $false }
}

# Stdin as UTF-8 bytes, not the console's code page, so a path or an answer with
# an accent in it survives. One line: Claude Code's JSON is compact, so the only
# line breaks are between tokens and dropping them changes nothing.
function Read-Payload {
    $reader = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), $utf8)
    $raw = $reader.ReadToEnd()
    return $raw.Replace("`r", '').Replace("`n", '')
}

# The app's pid out of {"v":1,"pid":123,"beat":4}, or '' when it cannot be read.
# Retried briefly: replacing a file on Windows can leave a moment with no file.
function Read-AppLine([string]$Dir) {
    $path = Join-Path $Dir '.app'
    for ($try = 0; $try -lt 3; $try++) {
        if (Test-SafeFile $path) {
            try {
                $text = [System.IO.File]::ReadAllText($path, $utf8)
                $first = ($text -split "`n")[0].Trim()
                if ($first -match '"pid"\s*:\s*([0-9]+)') { return $first }
            } catch {}
        }
        Start-Sleep -Milliseconds 100
    }
    return ''
}

function Get-ParentId {
    try {
        # Get-WmiObject does not exist in pwsh 7 (the lookup would fail and the parent
        # check be skipped without a word); Get-CimInstance is there. Windows
        # PowerShell 5.1 keeps WMI, which is the measured start-up cost.
        if ($PSVersionTable.PSEdition -eq 'Core') {
            $row = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$PID" | Select-Object -First 1
        } else {
            $row = Get-WmiObject -Class Win32_Process -Filter "ProcessId=$PID" | Select-Object -First 1
        }
        if ($row) { return [string]$row.ParentProcessId }
    } catch {}
    return ''
}

function Get-Timing([string]$Value, [int]$Default) {
    if ($Value -match '^[0-9]{1,4}$' -and [int]$Value -gt 0) { return [int]$Value }
    return $Default
}

function Write-Verdict([string]$Line) {
    $bytes = $utf8.GetBytes($Line + "`n")
    $out = [Console]::OpenStandardOutput()
    $out.Write($bytes, 0, $bytes.Length)
    $out.Flush()
}

# hello: an empty file named for the session in seen\ (the session has this
# helper), touched every time so its mtime says when.
function Invoke-Marker([string]$Ask, [string]$MarkerDir) {
    $payload = Read-Payload
    if ($payload -notmatch '"session_id"\s*:\s*"([A-Za-z0-9_-]{1,128})"') { return }
    $sid = $Matches[1]

    $status = Split-Path -Parent $Ask
    if (-not [System.IO.Directory]::Exists($status)) { [void][System.IO.Directory]::CreateDirectory($status) }
    if (-not (Test-SafeDir $status)) { return }
    if (-not [System.IO.Directory]::Exists($Ask)) { [void][System.IO.Directory]::CreateDirectory($Ask) }
    if (-not (Test-SafeDir $Ask)) { return }
    $seen = Join-Path $Ask $MarkerDir
    if (-not [System.IO.Directory]::Exists($seen)) { [void][System.IO.Directory]::CreateDirectory($seen) }
    if (-not (Test-SafeDir $seen)) { return }
    $file = Join-Path $seen $sid
    if ((Test-Path -LiteralPath $file) -and (Test-Reparse $file)) { return }
    [System.IO.File]::WriteAllBytes($file, (New-Object byte[] 0))
}

function Invoke-Ask([string]$Ask, [int]$Allowed) {
    $payload = Read-Payload
    if (-not ($payload.StartsWith('{') -and $payload.EndsWith('}'))) { return }
    if ($payload.Length -gt 900000) { return }

    $status = Split-Path -Parent $Ask
    if (-not (Test-SafeDir $status)) { return }
    if (-not (Test-SafeDir $Ask)) { return }

    $appLine = Read-AppLine $Ask
    if (-not $appLine) { return }
    $appPid = ([regex]::Match($appLine, '"pid"\s*:\s*([0-9]+)')).Groups[1].Value
    if (-not (Test-Alive $appPid)) { return }

    $bytes = New-Object byte[] 16
    $rng = New-Object System.Security.Cryptography.RNGCryptoServiceProvider
    $rng.GetBytes($bytes)
    $id = (($bytes | ForEach-Object { $_.ToString('x2') }) -join '')
    if ($id -notmatch '^[0-9a-f]{32}$') { return }

    $at = [int64][Math]::Floor(((Get-Date).ToUniversalTime() - [datetime]'1970-01-01').TotalSeconds)
    $deadline = $at + $Allowed

    $req = Join-Path $Ask "$id.req.json"
    $ans = Join-Path $Ask "$id.ans"
    $tmp = Join-Path $Ask ".$id.req.json.tmp"
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $parentId = Get-ParentId
    $lastApp = $appLine
    # How often to look at the app and the parent (10 s), how long a frozen
    # heartbeat is tolerated (30 s), how long to poll fast (60 s). Test seams: a
    # test cannot wait out 30 s per case. Anything but a small positive integer is
    # ignored.
    $graceFor = Get-Timing $env:ORBWEAVER_ASK_GRACE_SECONDS 600
    $graceStart = -1.0
    $checkEvery = Get-Timing $env:ORBWEAVER_ASK_CHECK_SECONDS 10
    $frozenAfter = Get-Timing $env:ORBWEAVER_ASK_FROZEN_SECONDS 30
    $fastFor = Get-Timing $env:ORBWEAVER_ASK_FAST_SECONDS 60
    $lastChange = 0.0
    $nextCheck = [double]$checkEvery
    $expected1 = '{"v":1,"id":"' + $id + '","kind":"answer"}'
    # A background subagent's request (CB-566): the helper never holds one, because while it is held
    # Claude Code shows no dialog for it. The request stays for the app to keep as a card, and the
    # app removes the file.
    $detached = $payload.Contains('"agent_id":"')
    $keep = $false

    try {
        $json = '{"v":1,"id":"' + $id + '","pid":' + $PID + ',"at":' + $at + ',"deadline":' + $deadline + ',' + $(if ($detached) { '"detached":true,' } else { '' }) + '"payload":' + $payload + '}' + "`n"
        [System.IO.File]::WriteAllText($tmp, $json, $utf8)
        [System.IO.File]::Move($tmp, $req)
        if ($detached) { $keep = $true; return }

        while ($true) {
            if (Test-Path -LiteralPath $ans) {
                # Judged once, then done: a verdict is exactly ours or nothing is printed.
                if (Test-SafeFile $ans) {
                    $lines = @([System.IO.File]::ReadAllText($ans, $utf8) -split "`n")
                    $l1 = if ($lines.Count -ge 1) { $lines[0].TrimEnd("`r") } else { '' }
                    $l2 = if ($lines.Count -ge 2) { $lines[1].TrimEnd("`r") } else { '' }
                    if ($l1 -ceq $expected1 -and $l2) {
                        $verdict = $null
                        try { $verdict = $l2 | ConvertFrom-Json } catch {}
                        if ($verdict -and
                            $verdict.hookSpecificOutput.hookEventName -ceq 'PermissionRequest' -and
                            ($verdict.hookSpecificOutput.decision.behavior -ceq 'allow' -or
                             $verdict.hookSpecificOutput.decision.behavior -ceq 'deny')) {
                            Write-Verdict $l2
                        }
                    }
                }
                return
            }

            $elapsed = $watch.Elapsed.TotalSeconds
            if ($elapsed -ge $Allowed) { return }

            if ($elapsed -ge $nextCheck) {
                $nextCheck = $elapsed + $checkEvery
                if (-not $NoParentCheck -and $parentId -and -not (Test-Alive $parentId)) { return }
                # A live app right now: its pid is alive AND its heartbeat changed
                # lately (an unchanged one with a live pid is a reused pid).
                # Missing, dead and frozen are the same here, and all three are
                # what an update or a relaunch looks like for a moment.
                $live = $false
                $now = Read-AppLine $Ask
                if ($now) {
                    $nowPid = ([regex]::Match($now, '"pid"\s*:\s*([0-9]+)')).Groups[1].Value
                    if (Test-Alive $nowPid) {
                        if ($now -cne $lastApp) {
                            $lastApp = $now
                            $lastChange = $elapsed
                            $live = $true
                        }
                        elseif (($elapsed - $lastChange) -lt $frozenAfter) { $live = $true }
                    }
                }
                if ($live) { $graceStart = -1.0 }
                elseif ($graceStart -lt 0) { $graceStart = $elapsed }
            }

            # One grace period per absence, cancelled by any live app. Only an
            # open request gets it: the first check above, before anything is
            # written, has none.
            if ($graceStart -ge 0 -and ($elapsed - $graceStart) -ge $graceFor) { return }

            if ($elapsed -lt $fastFor) { Start-Sleep -Milliseconds 250 } else { Start-Sleep -Seconds 1 }
        }
    }
    finally {
        if ($keep) { Remove-Item -LiteralPath $ans, $tmp -Force -ErrorAction SilentlyContinue }
        else { Remove-Item -LiteralPath $req, $ans, $tmp -Force -ErrorAction SilentlyContinue }
    }
}

try {
    # ORBWEAVER_STATUS_ROOT, then the baked -TempDir, then GetTempPath(): the
    # order OrbweaverHook.ps1 and the app use.
    $root = $env:ORBWEAVER_STATUS_ROOT
    if (-not $root) { $root = $TempDir }
    if (-not $root) { $root = [System.IO.Path]::GetTempPath() }
    $ask = Join-Path (Join-Path $root 'orbweaver') 'ask'

    if ($Mode -ceq 'hello') {
        Invoke-Marker $ask 'seen'
    }
    elseif ($Mode -ceq 'ask') {
        # 1 s to 2 days; the installer passes the hook's timeout less 30 s.
        if ($Seconds -match '^[0-9]{1,6}$') {
            $n = [int]$Seconds
            if ($n -ge 1 -and $n -le 172800) { Invoke-Ask $ask $n }
        }
    }
}
catch {}

exit 0
