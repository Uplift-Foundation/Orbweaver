<#
.SYNOPSIS
Installs Orbweaver's account-look mod at user scope in every Claude Code config
directory Orbweaver manages, or takes it out again (CB-597).

.DESCRIPTION
The Windows twin of tools/install-desktop-look.sh; its header has the reasons
in full. In short: a Claude Desktop Orbweaver launches is handed the mod in its
launch environment (CB-594), one started any other way is not, and the mod at
user scope finds its own profile through Orbweaver's index.json.

It installs from the local marketplace that ships beside this script
({app}\mods), with Claude Code's own plugin commands, into %USERPROFILE%\.claude
when it exists and each bare directory name under %USERPROFILE% listed in
Orbweaver's settings as claudeCodeProfileDirs. Nothing is discovered. A config
directory already holding this exact copy from this marketplace folder is left
alone without starting claude. No claude binary means one line and a skip, and
this script never exits non-zero for the mod's sake.

Test seams: CB_CLAUDE_BIN, CB_MOD_MARKETPLACE and CB_CLAUDE_CALL_SECONDS (how
long one claude call may take, 30 by default), test-only knobs with no legacy
spelling; and ORBWEAVER_SETTINGS_DIR, which falls back to its CLAUDE_BUDDY_
spelling like every app variable.

.PARAMETER Uninstall
Remove the mod and its marketplace from every config directory it was added to.

.PARAMETER CheckEnabled
Only re-enable the mod where it is installed and its enabledPlugins entry is
missing; never refresh. What the app runs at every start.
#>
param(
    [switch]$Uninstall,
    # What the app runs at every start (CB-597): only re-enable a mod that is
    # installed with its enabledPlugins entry missing. Never refreshes: no
    # marketplace call, no file comparison, nothing written by this script
    # itself; an explicit false and a directory without the mod are left
    # alone, silently. A refresh at every start would itself be the
    # remove-add-install that can race a live session's write-back.
    [switch]$CheckEnabled
)

$ErrorActionPreference = 'Continue'

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$MarketplaceName = 'orbweaver'
$PluginName = 'orbweaver-account-look'
$PluginId = "$PluginName@$MarketplaceName"
$UserHome = $env:USERPROFILE

function Get-BrandEnv([string]$name) {
    $value = [Environment]::GetEnvironmentVariable("ORBWEAVER_$name")
    if ($value) { return $value }
    return [Environment]::GetEnvironmentVariable("CLAUDE_BUDDY_$name")
}

function Find-Marketplace {
    $override = $env:CB_MOD_MARKETPLACE
    if ($override) {
        if (Test-Path -LiteralPath (Join-Path $override '.claude-plugin\marketplace.json')) { return $override }
        return $null
    }
    foreach ($candidate in @((Join-Path $here 'mods'), (Join-Path (Split-Path -Parent $here) 'mods'))) {
        if (Test-Path -LiteralPath (Join-Path $candidate '.claude-plugin\marketplace.json')) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    return $null
}

function Find-Claude {
    $override = $env:CB_CLAUDE_BIN
    if ($override) {
        if (Test-Path -LiteralPath $override) { return $override }
        return $null
    }
    $command = Get-Command claude -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }
    $candidates = @((Join-Path $UserHome '.local\bin\claude.exe'), (Join-Path $UserHome '.claude\local\claude.exe'))
    if ($env:APPDATA) { $candidates += (Join-Path $env:APPDATA 'npm\claude.cmd') }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    return $null
}

# The listed profile directories, read as install-windows-hooks.ps1 reads them.
function Get-ListedProfiles {
    $override = Get-BrandEnv 'SETTINGS_DIR'
    if ($override) {
        $path = Join-Path $override 'settings.json'
    } elseif ($env:APPDATA) {
        $path = Join-Path $env:APPDATA 'Orbweaver\settings.json'
        if (-not (Test-Path -LiteralPath $path)) { $path = Join-Path $env:APPDATA 'ClaudeBuddy\settings.json' }
    } else {
        return @()
    }
    if (-not (Test-Path -LiteralPath $path)) { return @() }
    try {
        $json = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
        return @($json.claudeCodeProfileDirs | Where-Object { $_ -is [string] -and $_ })
    } catch {
        return @()
    }
}

function Get-ShippedVersion([string]$marketplace) {
    $manifest = Join-Path $marketplace "$PluginName\.claude-plugin\plugin.json"
    return (Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json).version
}

# Every file of the plugin that loads (its .claude-plugin and hooks folders)
# under `root`, as relative path -> SHA-256, leaving out the engine's generated
# types folder. A marketplace in a checkout also holds the mod's tests, which
# the install copies too and which say nothing about what loads.
function Get-Tree([string]$root) {
    # .NET rather than Get-ChildItem and Get-FileHash: Windows PowerShell 5.1
    # started from a PowerShell 7 environment can fail to load the module
    # Get-FileHash lives in, and that error inside a pipeline left this table
    # empty for both trees, which then compared equal ("up to date") however
    # the shipped files had changed. CI's 5.1 leg showed exactly that.
    $tree = @{}
    if (-not [System.IO.Directory]::Exists($root)) { return $tree }
    $full = [System.IO.Path]::GetFullPath($root).TrimEnd('\', '/')
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        foreach ($file in [System.IO.Directory]::GetFiles($full, '*', [System.IO.SearchOption]::AllDirectories)) {
            $relative = $file.Substring($full.Length).TrimStart('\', '/')
            if ($relative -match '^(\.claude-plugin|hooks)[\\/]' -and $relative -notmatch '^\.claude-plugin[\\/]types[\\/]') {
                $bytes = [System.IO.File]::ReadAllBytes($file)
                $tree[$relative] = [System.BitConverter]::ToString($sha.ComputeHash($bytes))
            }
        }
    }
    finally { $sha.Dispose() }
    return $tree
}

function Test-SameTree([hashtable]$a, [hashtable]$b) {
    if ($a.Count -ne $b.Count) { return $false }
    foreach ($key in $a.Keys) { if ($b[$key] -ne $a[$key]) { return $false } }
    return $true
}

function Test-HasKey($object, [string]$key) {
    return [bool]($object -and ($object.PSObject.Properties.Name -contains $key))
}

function Read-JsonFile([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    try { return Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json } catch { return $null }
}

function Test-UpToDate([string]$config, [string]$marketplace) {
    $known = Read-JsonFile (Join-Path $config 'plugins\known_marketplaces.json')
    if (-not (Test-HasKey $known $MarketplaceName)) { return $false }
    if ($known.$MarketplaceName.installLocation -ne $marketplace) { return $false }
    $installed = Read-JsonFile (Join-Path $config 'plugins\installed_plugins.json')
    if (-not (Test-HasKey $installed 'plugins') -or -not (Test-HasKey $installed.plugins $PluginId)) { return $false }
    $version = Get-ShippedVersion $marketplace
    $cached = Join-Path $config "plugins\cache\$MarketplaceName\$PluginName\$version"
    # A shipped tree that reads as empty is never evidence of being up to date:
    # whatever made it empty, refreshing is the safe answer.
    $shipped = Get-Tree (Join-Path $marketplace $PluginName)
    if ($shipped.Count -eq 0) { return $false }
    return Test-SameTree $shipped (Get-Tree $cached)
}

function Test-HasOurs([string]$config) {
    $installed = Read-JsonFile (Join-Path $config 'plugins\installed_plugins.json')
    if ((Test-HasKey $installed 'plugins') -and (Test-HasKey $installed.plugins $PluginId)) { return $true }
    return Test-HasKey (Read-JsonFile (Join-Path $config 'plugins\known_marketplaces.json')) $MarketplaceName
}

# How long one claude call may take, in seconds. A claude that waits (an auth
# prompt, a stalled network) must never hold the installer or the app's silent
# update, which runs this from Inno's [Run]: a call past this is killed and the
# directory skipped, said so in one line.
$CallLimit = 30
$limitText = $env:CB_CLAUDE_CALL_SECONDS
if ($limitText -match '^[0-9]+$' -and [int]$limitText -gt 0) { $CallLimit = [int]$limitText }

function Format-Argument([string]$value) {
    if ($value -match '[\s"]') { return '"' + ($value -replace '"', '\"') + '"' }
    return $value
}

# Runs claude against one config directory, for at most $CallLimit seconds:
# the default one with CLAUDE_CONFIG_DIR removed (setting it, even to
# ~\.claude, moves Claude Code's global config file), any other with it set.
# Returns 'ok', 'failed' or 'timeout'. A .ps1 claude (a test's stand-in) runs
# under this same PowerShell.
function Invoke-ClaudeIn([string]$config, [string[]]$arguments) {
    $savedConfig = $env:CLAUDE_CONFIG_DIR
    $savedDirs = $env:CLAUDE_CODE_PLUGIN_DIRS
    $process = $null
    try {
        Remove-Item Env:CLAUDE_CODE_PLUGIN_DIRS -ErrorAction SilentlyContinue
        if ($config -eq (Join-Path $UserHome '.claude')) {
            Remove-Item Env:CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue
        } else {
            $env:CLAUDE_CONFIG_DIR = $config
        }
        $file = $script:Claude
        $all = @($arguments)
        if ($file -match '\.ps1$') {
            $all = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $file) + $all
            $file = (Get-Process -Id $PID).Path
        }
        $info = New-Object System.Diagnostics.ProcessStartInfo
        $info.FileName = $file
        $info.Arguments = ($all | ForEach-Object { Format-Argument $_ }) -join ' '
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $process = [System.Diagnostics.Process]::Start($info)
        # Drain both pipes so a chatty claude cannot fill one and stall.
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($CallLimit * 1000)) {
            # The whole tree: an npm claude.cmd leaves node running if only the
            # shim is killed, and PowerShell 5.1's .NET has no Kill(true).
            if ($env:OS -eq 'Windows_NT') { & taskkill.exe /T /F /PID $process.Id *> $null }
            try { if (-not $process.HasExited) { $process.Kill() } } catch { }
            return 'timeout'
        }
        $process.WaitForExit()
        if ($process.ExitCode -eq 0) { return 'ok' }
        return 'failed'
    } catch {
        return 'failed'
    } finally {
        if ($process) { $process.Dispose() }
        $env:CLAUDE_CONFIG_DIR = $savedConfig
        $env:CLAUDE_CODE_PLUGIN_DIRS = $savedDirs
    }
}

# Where `config` has our marketplace recorded now, or $null.
function Get-RecordedLocation([string]$config) {
    $known = Read-JsonFile (Join-Path $config 'plugins\known_marketplaces.json')
    if (-not (Test-HasKey $known $MarketplaceName)) { return $null }
    return $known.$MarketplaceName.installLocation
}

# Adds the marketplace at `from` and installs the plugin from it. Returns $null
# when it did, or why not.
function Add-AndInstall([string]$config, [string]$from) {
    $result = Invoke-ClaudeIn $config @('plugin', 'marketplace', 'add', $from)
    if ($result -eq 'ok') { $result = Invoke-ClaudeIn $config @('plugin', 'install', $PluginId, '--scope', 'user') }
    if ($result -eq 'ok') { return $null }
    if ($result -eq 'timeout') { return "claude did not answer within ${CallLimit}s" }
    return 'claude refused it'
}

# Whether the plugin is enabled in `config`, read from that directory's user
# settings (settings.json, enabledPlugins), which is where `claude plugin
# enable` and `disable` write it at user scope: 'true', 'false' when it was
# turned off with `claude plugin disable`, or 'missing' when there is no entry
# at all. `claude plugin list` reports a missing entry as disabled too, and a
# missing entry after an install is the CB-597 defect: a refresh writes true,
# so a missing one means something wrote that file back over it afterwards.
function Get-EnabledState([string]$config) {
    $settings = Read-JsonFile (Join-Path $config 'settings.json')
    if (-not (Test-HasKey $settings 'enabledPlugins') -or -not (Test-HasKey $settings.enabledPlugins $PluginId)) { return 'missing' }
    $value = $settings.enabledPlugins.$PluginId
    if ($value -is [bool]) { if ($value) { return 'true' } else { return 'false' } }
    return 'missing'
}

# After an install, a refresh, a put-back or an up-to-date check: a plugin
# that is installed but has no enabled entry is enabled, and one line says so.
# An explicit false is the person's own `claude plugin disable` and is left as
# it is, also said in one line. A failed enable is reported and never fails
# the run; the next install tries again.
function Confirm-Enabled([string]$config, [string]$label) {
    $state = Get-EnabledState $config
    if ($state -eq 'true') { return }
    if ($state -eq 'false') {
        Write-Host "=== Desktop look mod: $label has the mod turned off in its plugins (claude plugin disable), left off"
        return
    }
    $result = Invoke-ClaudeIn $config @('plugin', 'enable', $PluginId, '--scope', 'user')
    if ($result -eq 'ok') {
        Write-Host "=== Desktop look mod: $label had the mod installed but not enabled; enabled it"
    } elseif ($result -eq 'timeout') {
        Write-Host "=== Desktop look mod: $label has the mod installed but not enabled, and claude did not answer within ${CallLimit}s to enable it; the next install tries again"
    } else {
        Write-Host "=== Desktop look mod: $label has the mod installed but not enabled, and claude refused to enable it; the next install tries again"
    }
}

# After a refresh or a put-back: removing the marketplace drops the entry and
# installing writes true (measured against the real CLI), so a deliberate
# false would come back on. `was` is the state read before the remove; an
# explicit false is put back with `claude plugin disable`, which is what
# writes false at user scope, and anything else goes to Confirm-Enabled.
function Set-EnabledAfterRefresh([string]$config, [string]$label, [string]$was) {
    if ($was -ne 'false') { Confirm-Enabled $config $label; return }
    if ((Get-EnabledState $config) -ne 'false') {
        $result = Invoke-ClaudeIn $config @('plugin', 'disable', $PluginId, '--scope', 'user')
        if ($result -ne 'ok') {
            $why = if ($result -eq 'timeout') { "claude did not answer within ${CallLimit}s" } else { 'claude refused it' }
            Write-Host "=== Desktop look mod: $label had the mod turned off, and turning it off again after the refresh failed ($why); it is on there now"
            return
        }
    }
    Write-Host "=== Desktop look mod: $label has the mod turned off in its plugins (claude plugin disable), left off"
}

# Refreshing never leaves a person worse off than before: removing the
# marketplace uninstalls the plugin with it, so if adding or installing the new
# copy then fails, the copy that was there is put back from where it was, and
# the line printed says which of those actually happened.
function Install-One([string]$config, [string]$label) {
    if (Test-UpToDate $config $script:Marketplace) {
        Write-Host "=== Desktop look mod: $label up to date"
        Confirm-Enabled $config $label
        return
    }
    $previous = Get-RecordedLocation $config
    $was = Get-EnabledState $config
    Invoke-ClaudeIn $config @('plugin', 'marketplace', 'remove', $MarketplaceName) | Out-Null
    $why = Add-AndInstall $config $script:Marketplace
    if (-not $why) {
        Write-Host "=== Desktop look mod: $label installed"
        Set-EnabledAfterRefresh $config $label $was
        return
    }
    # Take out whatever half of the new copy went in, so a put-back starts clean.
    Invoke-ClaudeIn $config @('plugin', 'marketplace', 'remove', $MarketplaceName) | Out-Null
    if (-not $previous) {
        Write-Host "=== Desktop look mod: $label could not be installed ($why); nothing else was changed"
    } elseif (-not (Add-AndInstall $config $previous)) {
        Write-Host "=== Desktop look mod: $label could not be refreshed ($why); the copy it had was put back"
        Set-EnabledAfterRefresh $config $label $was
    } else {
        Write-Host "=== Desktop look mod: $label could not be refreshed ($why), and the copy it had could not be put back: the mod is not installed there now; the next install tries again"
    }
}

# -CheckEnabled for one directory: only a mod installed here with no
# enabledPlugins entry is touched, through Confirm-Enabled.
function Test-CheckEnabledOne([string]$config, [string]$label) {
    $installed = Read-JsonFile (Join-Path $config 'plugins\installed_plugins.json')
    if (-not (Test-HasKey $installed 'plugins') -or -not (Test-HasKey $installed.plugins $PluginId)) { return }
    if ((Get-EnabledState $config) -ne 'missing') { return }
    Confirm-Enabled $config $label
}

function Uninstall-One([string]$config, [string]$label) {
    if (-not (Test-HasOurs $config)) { return }
    Invoke-ClaudeIn $config @('plugin', 'uninstall', $PluginId, '--scope', 'user') | Out-Null
    Invoke-ClaudeIn $config @('plugin', 'marketplace', 'remove', $MarketplaceName) | Out-Null
    Write-Host "=== Desktop look mod: $label removed"
}

$script:Claude = Find-Claude
if (-not $script:Claude) {
    Write-Host '=== Desktop look mod: no claude binary found, skipped (launched profiles still get their look).'
    exit 0
}
$script:Marketplace = $null
if (-not $Uninstall -and -not $CheckEnabled) {
    $script:Marketplace = Find-Marketplace
    if (-not $script:Marketplace) {
        Write-Host "=== Desktop look mod: the mod's marketplace is not beside this script, skipped."
        exit 0
    }
}

# A directory's real path: a link (symlink or junction) is followed, so a
# listed link to ~\.claude counts as ~\.claude. Compared case-insensitively by
# -eq, as Windows paths are.
function Resolve-ConfigPath([string]$dir) {
    $item = Get-Item -LiteralPath $dir -Force
    $target = @($item.Target) | Where-Object { $_ } | Select-Object -First 1
    if ($target) {
        if (-not [System.IO.Path]::IsPathRooted($target)) { $target = Join-Path (Split-Path -Parent $item.FullName) $target }
        return [System.IO.Path]::GetFullPath($target).TrimEnd('\', '/')
    }
    return [System.IO.Path]::GetFullPath($item.FullName).TrimEnd('\', '/')
}

$targets = @()
$default = Join-Path $UserHome '.claude'
if (Test-Path -LiteralPath $default -PathType Container) { $targets += , @($default, '~\.claude', (Resolve-ConfigPath $default)) }
foreach ($name in Get-ListedProfiles) {
    if ($name -match '[\\/]' -or $name -eq '.' -or $name -eq '..') { continue }
    $dir = Join-Path $UserHome $name
    if (-not (Test-Path -LiteralPath $dir -PathType Container)) { continue }
    # Each directory once, compared by resolved path: ~\.claude is already
    # first when it exists, and Orbweaver's settings can list it as well (it is
    # the default account's directory), or a link to it. Nothing de-duplicated,
    # so it was visited twice, the second time printing "up to date" (CB-597).
    $resolved = Resolve-ConfigPath $dir
    if (@($targets | Where-Object { $_[2] -eq $resolved }).Count -gt 0) { continue }
    $targets += , @($dir, "~\$name", $resolved)
}

foreach ($target in $targets) {
    if ($CheckEnabled) { Test-CheckEnabledOne $target[0] $target[1] }
    elseif ($Uninstall) { Uninstall-One $target[0] $target[1] }
    else { Install-One $target[0] $target[1] }
}
exit 0
