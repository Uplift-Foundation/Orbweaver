<#
.SYNOPSIS
    CB-438: keep one retry attempt's xunit and trx report under its own name.

.DESCRIPTION
    The UI suites' retry loops in ci.yml write ui-tests.xunit.xml and
    ui-tests.trx to the same path on every attempt, so when attempt 1 fails and
    attempt 2 passes, the failing attempt's report is gone and nobody can say
    which test failed (PR 346, run 45270285283). This copies both files, pass or
    fail, to <Destination>/<Suite>-attempt<N>.xunit.xml and .trx.

    A missing source prints a note and still exits 0: a host that died before
    writing a report is already reported by check-xunit-report.ps1, and this
    step must not turn a retry into a hard failure.

    <Destination> must not sit under TestResults/: tools/check-test-budget.py
    globs TestResults/**/*.trx recursively and would budget the copies twice.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ResultsDir,
    [Parameter(Mandatory = $true)][string]$XunitName,
    [Parameter(Mandatory = $true)][string]$TrxName,
    [Parameter(Mandatory = $true)][string]$Suite,
    [Parameter(Mandatory = $true)][int]$Attempt,
    [Parameter(Mandatory = $true)][string]$Destination
)

New-Item -ItemType Directory -Force -Path $Destination | Out-Null

$copies = @(
    @{ Source = $XunitName; Target = "$Suite-attempt$Attempt.xunit.xml" },
    @{ Source = $TrxName; Target = "$Suite-attempt$Attempt.trx" }
)
foreach ($copy in $copies) {
    $from = Join-Path $ResultsDir $copy.Source
    if (Test-Path -LiteralPath $from) {
        Copy-Item -LiteralPath $from -Destination (Join-Path $Destination $copy.Target) -Force
        Write-Host "Kept $($copy.Source) as $($copy.Target)"
    }
    else {
        Write-Host "No $($copy.Source) in $ResultsDir for $Suite attempt $Attempt -- nothing to keep"
    }
}
exit 0
