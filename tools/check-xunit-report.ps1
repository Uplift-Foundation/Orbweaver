<#
.SYNOPSIS
    CB-119: surface a short xUnit v3 (Microsoft.Testing.Platform) run that
    otherwise exits 0.

.DESCRIPTION
    tests/UiTests -c Release has reported 1009 once and 1010 on surrounding
    runs, with the process itself exiting 0 both times. Root cause: an
    [AvaloniaFact] in [Collection("Settings")] runs and passes, then its
    *cleanup* throws InvalidOperationException inside
    Avalonia.Headless.HeadlessUnitTestSession.EnsureIsolatedApplication().
    xUnit v3 files that as an assembly error rather than a test failure, and
    it REPLACES the test's own result -- so the assembly's XML carries
    errors="1" and the total test count drops by one, but "Failed" stays 0
    and the process exit code stays 0. That is unsurfaced, not invisible:
    the runner writes it to the report; nothing prints it to the console.

    This script is that surfacing. It reads the plain xUnit XML report
    (`--report-xunit`, not `--report-xunit-trx` -- the assembly-level
    `errors`/`total` attributes and the `<error type=... name=...>` elements
    are direct, undocumented-schema-free reads off that format; the TRX
    schema buries the same information behind a `Counters` node with no
    per-error name at all) and fails loudly on two independent conditions:

    CB-84 reproduced the same symptom (a short, exit-0 run) from a second,
    distinct cause: an exception thrown while EnsureIsolatedApplication
    builds the NEXT test's Compositor, rather than while the PREVIOUS test's
    cleanup runs -- a Dispatcher.VerifyAccess ownership mismatch inside
    Avalonia.Rendering.DefaultRenderLoop.Add. xUnit v3 files this the same
    way as the case above (an assembly error, not a test failure), so it
    needed no change here -- see ci.yml's UI tests step comment for the full
    diagnosis, including why an Avalonia patch bump did not fix it.

      1. `errors != "0"` on any <assembly> -- the primary check. A direct
         read of a signal the runner already emits, no upkeep required.
      2. total tests below -MinimumExpectedTests -- the secondary belt.
         Deliberately set BELOW the real current total by whoever calls
         this script (see the callers in ci.yml for the current numbers and
         why they're not pinned exactly), so it catches a large accidental
         regression without needing a bump every time a suite grows by one.

    ci.yml wraps the UI suites in a 3-attempt retry loop, and critically,
    `dotnet test`'s own exit code is 0 for the exact failure this guards
    against -- so the retry loop's existing `$LASTEXITCODE -eq 0` check
    cannot be the thing that decides whether to retry. This script's exit
    code is what the loop must check instead: 0 only when the report is
    clean AND at/above the floor. On every attempt (not just the last) it
    prints a `::warning::`/`::error::` GitHub Actions annotation naming the
    specific offending test, because "a count was wrong" without a name is
    the problem this ticket exists to fix.

    CB-438: it also names every <test result="Fail"> (suite, test, first line
    of its message; at most 20, then a count of the rest), on every attempt,
    so a failed attempt that a later one papers over still leaves names in the
    log. That changes no exit code: failures with errors=0 and a full count
    still exit 0, and dotnet's own exit code fails the attempt.

.PARAMETER ReportPath
    Path to the plain xUnit XML report (from --report-xunit).

.PARAMETER SuiteName
    Short label used in printed messages, e.g. "UiTests" or "UiScreenshots".

.PARAMETER MinimumExpectedTests
    Floor for the total test count. Intentionally set below the real total
    by the caller.

.PARAMETER Attempt
    1-based index of the current attempt, for wording ("retrying" vs the
    final failure).

.PARAMETER MaxAttempts
    Total attempts the caller's retry loop allows.

.OUTPUTS
    Exit code 0 when the report is healthy (errors="0" and total >=
    MinimumExpectedTests); exit code 1 otherwise. Never throws for a
    well-formed report -- a missing or unparsable report is itself reported
    as unhealthy rather than crashing the build with a stack trace.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ReportPath,

    [Parameter(Mandatory = $true)]
    [string]$SuiteName,

    [Parameter(Mandatory = $true)]
    [int]$MinimumExpectedTests,

    [Parameter(Mandatory = $true)]
    [int]$Attempt,

    [Parameter(Mandatory = $true)]
    [int]$MaxAttempts
)

$isFinal = $Attempt -ge $MaxAttempts
$levelPrefix = if ($isFinal) { '::error::' } else { '::warning::' }
$fateSuffix = if ($isFinal) { ' -- failing the step' } else { ' -- retrying' }

function Write-Problem {
    param([string]$Message)
    Write-Host "$levelPrefix$SuiteName $Message (attempt $Attempt of $MaxAttempts)$fateSuffix"
}

# A test name or message is data inside a workflow command: a raw newline
# would start a second command line, so escape the way GitHub documents.
function ConvertTo-AnnotationData {
    param([string]$Text)
    return $Text.Replace('%', '%25').Replace("`r", '%0D').Replace("`n", '%0A')
}

if (-not (Test-Path -LiteralPath $ReportPath)) {
    Write-Problem "produced no xUnit report at $ReportPath -- treating as a short run"
    exit 1
}

try {
    [xml]$report = Get-Content -LiteralPath $ReportPath -Raw
}
catch {
    Write-Problem "xUnit report at $ReportPath could not be parsed: $($_.Exception.Message)"
    exit 1
}

# SelectNodes, not $report.assemblies.assembly: PowerShell's XML adapter
# turns both attributes AND child elements into dot-properties, and this
# schema has both an `errors` ATTRIBUTE on <assembly> (the count) and an
# `errors` CHILD ELEMENT on <assembly> (the container for <error> details) --
# the same collision exists for the assemblies/assembly relationship in
# principle, so every read below goes through XmlElement's own
# GetAttribute()/SelectNodes() rather than a dot-property, which silently
# resolves to whichever of the two `errors` a first pass picked and made
# this exact check report "healthy" against a report with errors="1" in it.
$assemblies = @($report.SelectNodes('//assemblies/assembly'))
if ($assemblies.Count -eq 0) {
    Write-Problem "xUnit report at $ReportPath has no <assembly> element"
    exit 1
}

$totalErrors = 0
$totalTests = 0
$maxFailureLines = 20
$failedTests = @()
$problems = @()

foreach ($assembly in $assemblies) {
    $assemblyErrors = [int]$assembly.GetAttribute('errors')
    $assemblyTotal = [int]$assembly.GetAttribute('total')
    $totalErrors += $assemblyErrors
    $totalTests += $assemblyTotal

    foreach ($failed in @($assembly.SelectNodes('collection/test[@result="Fail"]'))) {
        $message = ''
        $messageNode = $failed.SelectSingleNode('failure/message')
        if ($messageNode) { $message = (($messageNode.InnerText -split "`r?`n")[0]).Trim() }
        $failedTests += (ConvertTo-AnnotationData "$($failed.GetAttribute('name')) -- $message")
    }

    if ($assemblyErrors -gt 0) {
        $errorNodes = @($assembly.SelectNodes('errors/error'))
        if ($errorNodes.Count -eq 0) {
            # errors="N" with no <error> children would itself be a report
            # shape we've never seen -- name that rather than saying nothing.
            $problems += "reported errors=$assemblyErrors with no <error> element naming them"
        }
        else {
            foreach ($errorNode in $errorNodes) {
                $type = if ($errorNode.GetAttribute('type')) { $errorNode.GetAttribute('type') } else { '(no type)' }
                $name = if ($errorNode.GetAttribute('name')) { $errorNode.GetAttribute('name') } else { '(no name)' }
                $problems += "reported errors=$assemblyErrors ($type`: $name)"
            }
        }
    }
}

if ($totalTests -lt $MinimumExpectedTests) {
    $problems += "ran $totalTests tests, below the expected floor of $MinimumExpectedTests"
}

# Failed tests are named whether or not the report is otherwise healthy.
$shown = 0
foreach ($failedTest in $failedTests) {
    if ($shown -ge $maxFailureLines) { break }
    Write-Host "$levelPrefix$SuiteName failed test: $failedTest (attempt $Attempt of $MaxAttempts)"
    $shown++
}
if ($failedTests.Count -gt $maxFailureLines) {
    Write-Host "$levelPrefix$SuiteName +$($failedTests.Count - $maxFailureLines) more failed test(s) in $ReportPath (attempt $Attempt of $MaxAttempts)"
}

if ($problems.Count -eq 0) {
    Write-Host "$SuiteName report healthy -- total=$totalTests, errors=$totalErrors (attempt $Attempt of $MaxAttempts)"
    exit 0
}

foreach ($problem in $problems) {
    Write-Problem $problem
}
exit 1
