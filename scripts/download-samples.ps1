#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Join-Path $PSScriptRoot '..' 'samples'
foreach ($sample in (Get-Content "$PSScriptRoot/samples.json" -Raw | ConvertFrom-Json)) {
    $path = Join-Path $root $sample.name
    if (!(Test-Path -LiteralPath $path)) {
        git init -q $path
        git -C $path config core.longpaths true
        git -C $path remote add origin "https://github.com/$($sample.repo).git"
        git -C $path fetch --depth=1 origin $sample.commit
        git -C $path checkout -q --detach $sample.commit
    }
    if (!(Test-Path "$path/.git") -or (git -C $path rev-parse HEAD) -ne $sample.commit -or
        (git -C $path status --porcelain)) {
        throw "Expected a clean checkout of $($sample.commit) at $path. Move the existing folder aside to retry."
    }
    Write-Host "$($sample.name) $($sample.commit)"
}
