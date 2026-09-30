#requires -Version 7.4
param([switch]$Samples)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location (Split-Path $PSScriptRoot)
try {
    dotnet build src -c Release
    dotnet test tests/Test -c Release --results-directory artifacts --logger 'trx;LogFileName=tests.trx'
    $results = [xml](Get-Content artifacts/tests.trx -Raw)
    $passed = [int]$results.TestRun.ResultSummary.Counters.passed
    if (!$passed) { throw 'No NUnit tests passed.' }

    $cli = 'src/bin/Release/net10.0/cs2r.dll'
    dotnet $cli tests/Test artifacts/test -c Release
    $summary = (Get-Content artifacts/test/report.json -Raw | ConvertFrom-Json).summary
    if ($summary.testsConverted -ne $passed -or $summary.testsSkipped -or
        $summary.sourceFilesWithGaps -or $summary.internalFailures -or $summary.analysisFailed -or
        $summary.compileErrors) {
        throw "Expected $passed translated tests and no gaps. See artifacts/test/report.md"
    }
    cargo test --quiet --manifest-path artifacts/test/Cargo.toml | Tee-Object -Variable log
    if (!($log -match "^test result: ok\. $passed passed; 0 failed; 0 ignored;")) {
        throw "Expected Cargo to run all $passed translated tests."
    }
    if ($IsWindows) { python -m unittest discover -s tests }
    else { python3 -m unittest discover -s tests }

    if ($Samples) {
        & "$PSScriptRoot/download-samples.ps1"
        foreach ($sample in (Get-Content "$PSScriptRoot/samples.json" -Raw | ConvertFrom-Json)) {
            $inputs = $sample.inputs | ForEach-Object { "samples/$($sample.name)/$_" }
            dotnet $cli @inputs -o "artifacts/samples/$($sample.name)" -c Release
            $sampleSummary = (Get-Content "artifacts/samples/$($sample.name)/report.json" -Raw |
                ConvertFrom-Json).summary
            if ($sampleSummary.analysisFailed -or $sampleSummary.internalFailures -or
                $sampleSummary.compileErrors) {
                throw "Sample $($sample.name) failed semantic validation; see its report.md"
            }
        }
    }
}
finally {
    Pop-Location
}
