<#
.SYNOPSIS
    Checks the published app against size-budget.json; CI runs it on every pull request.
.DESCRIPTION
    dotnet publish src/Norn.App -c Release -o out/app
    ./tools/check-size.ps1

    Counts what the installer ships (everything but .pdb files). The limits leave about 5% of
    room. If something goes over, find out what grew; if it's worth it, raise the limit in the
    same pull request and say why. After a big saving, lower it, so the saving stays.
#>
param([string] $Path = "$PSScriptRoot/../out/app")

$ErrorActionPreference = 'Stop'
$budget = Get-Content "$PSScriptRoot/size-budget.json" -Raw | ConvertFrom-Json
$exe = Get-Item (Join-Path $Path 'Norn.exe') # also fails if nothing was published there
$files = Get-ChildItem $Path -Recurse -File | Where-Object Extension -ne '.pdb'

$checks = @(
    [pscustomobject]@{ Name = 'Installed size'; MB = ($files | Measure-Object Length -Sum).Sum / 1MB; Limit = $budget.installedMB }
    [pscustomobject]@{ Name = 'Norn.exe'; MB = $exe.Length / 1MB; Limit = $budget.nornExeMB }
)
# A missing or misspelled limit would otherwise read as 0, or pass unnoticed.
foreach ($check in $checks) { if (-not ($check.Limit -gt 0)) { throw "size-budget.json has no limit for $($check.Name)." } }

$report = @('### App size', '', '| | Size | Limit |', '| --- | --- | --- |')
$report += $checks | ForEach-Object { '| {0} | {1:N1} MB | {2:N1} MB |' -f $_.Name, $_.MB, $_.Limit }
$report += '', 'Largest files:', ''
$report += $files | Sort-Object Length -Descending | Select-Object -First 8 | ForEach-Object { '- {0}: {1:N1} MB' -f $_.Name, ($_.Length / 1MB) }
$report
if ($env:GITHUB_STEP_SUMMARY) { $report | Add-Content $env:GITHUB_STEP_SUMMARY }

$over = $checks | Where-Object { $_.MB -gt $_.Limit }
if ($over) { throw "Over the size budget: $($over.Name -join ', '). Find what grew, or raise tools/size-budget.json and say why." }
