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

Test seams: ORBWEAVER_CLAUDE_BIN, ORBWEAVER_MOD_MARKETPLACE and
ORBWEAVER_SETTINGS_DIR, each falling back to its CLAUDE_BUDDY_ spelling.

.PARAMETER Uninstall
Remove the mod and its marketplace from every config directory it was added to.
#>
param(
    [switch]$Uninstall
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
    $override = Get-BrandEnv 'MOD_MARKETPLACE'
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
    $override = Get-BrandEnv 'CLAUDE_BIN'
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
    $tree = @{}
    if (-not (Test-Path -LiteralPath $root)) { return $tree }
    Get-ChildItem -LiteralPath $root -Recurse -File | ForEach-Object {
        $relative = $_.FullName.Substring($root.Length).TrimStart('\', '/')
        if ($relative -match '^(\.claude-plugin|hooks)[\\/]' -and $relative -notmatch '^\.claude-plugin[\\/]types[\\/]') {
            $tree[$relative] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
    }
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
    return Test-SameTree (Get-Tree (Join-Path $marketplace $PluginName)) (Get-Tree $cached)
}

function Test-HasOurs([string]$config) {
    $installed = Read-JsonFile (Join-Path $config 'plugins\installed_plugins.json')
    if ((Test-HasKey $installed 'plugins') -and (Test-HasKey $installed.plugins $PluginId)) { return $true }
    return Test-HasKey (Read-JsonFile (Join-Path $config 'plugins\known_marketplaces.json')) $MarketplaceName
}

# Runs claude against one config directory: the default one with
# CLAUDE_CONFIG_DIR removed (setting it, even to ~\.claude, moves Claude Code's
# global config file), any other with it set. Returns whether it exited 0.
function Invoke-ClaudeIn([string]$config, [string[]]$arguments) {
    $savedConfig = $env:CLAUDE_CONFIG_DIR
    $savedDirs = $env:CLAUDE_CODE_PLUGIN_DIRS
    try {
        Remove-Item Env:CLAUDE_CODE_PLUGIN_DIRS -ErrorAction SilentlyContinue
        if ($config -eq (Join-Path $UserHome '.claude')) {
            Remove-Item Env:CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue
        } else {
            $env:CLAUDE_CONFIG_DIR = $config
        }
        & $script:Claude @arguments *> $null
        return ($LASTEXITCODE -eq 0)
    } catch {
        return $false
    } finally {
        $env:CLAUDE_CONFIG_DIR = $savedConfig
        $env:CLAUDE_CODE_PLUGIN_DIRS = $savedDirs
    }
}

function Install-One([string]$config, [string]$label) {
    if (Test-UpToDate $config $script:Marketplace) {
        Write-Host "=== Desktop look mod: $label up to date"
        return
    }
    Invoke-ClaudeIn $config @('plugin', 'marketplace', 'remove', $MarketplaceName) | Out-Null
    if ((Invoke-ClaudeIn $config @('plugin', 'marketplace', 'add', $script:Marketplace)) -and
        (Invoke-ClaudeIn $config @('plugin', 'install', $PluginId, '--scope', 'user'))) {
        Write-Host "=== Desktop look mod: $label installed"
    } else {
        Write-Host "=== Desktop look mod: $label could not be installed, left as it was"
    }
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
if (-not $Uninstall) {
    $script:Marketplace = Find-Marketplace
    if (-not $script:Marketplace) {
        Write-Host "=== Desktop look mod: the mod's marketplace is not beside this script, skipped."
        exit 0
    }
}

$targets = @()
$default = Join-Path $UserHome '.claude'
if (Test-Path -LiteralPath $default -PathType Container) { $targets += , @($default, '~\.claude') }
foreach ($name in Get-ListedProfiles) {
    if ($name -match '[\\/]' -or $name -eq '.' -or $name -eq '..') { continue }
    $dir = Join-Path $UserHome $name
    if (Test-Path -LiteralPath $dir -PathType Container) { $targets += , @($dir, "~\$name") }
}

foreach ($target in $targets) {
    if ($Uninstall) { Uninstall-One $target[0] $target[1] } else { Install-One $target[0] $target[1] }
}
exit 0
