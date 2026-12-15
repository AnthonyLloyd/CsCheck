#requires -Version 7
<#
.SYNOPSIS
    Back-populate the download-history gist with the weekly history from
    NuGet Trends (https://nugettrends.com).

.DESCRIPTION
    Safe to re-run: existing points are kept and only missing dates are added,
    so the live points collected from nuget.org are never disturbed.

    Environment:
      GIST_ID    - id of the gist to update (required)
      GIST_TOKEN - a PAT with the 'gist' scope (required to write)
      PACKAGE_ID - nuget package id (default: CsCheck)
      MONTHS     - how far back to pull from NuGet Trends (default: 72)
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$packageId = if ($env:PACKAGE_ID) { $env:PACKAGE_ID } else { 'CsCheck' }
$gistId    = $env:GIST_ID
$gistToken = $env:GIST_TOKEN
$months    = if ($env:MONTHS) { [int]$env:MONTHS } else { 72 }
if (-not $gistId -or -not $gistToken) {
    throw 'GIST_ID and GIST_TOKEN must be set'
}

$gistApi   = "https://api.github.com/gists/$gistId"
$trendsUrl = "https://nugettrends.com/api/package/history/$packageId`?months=$months&groupby=week"

$headers = @{
    Authorization = "token $gistToken"
    Accept        = 'application/vnd.github+json'
    'User-Agent'  = 'CsCheck-downloads-backfill'
}

$trends = Invoke-RestMethod -Uri $trendsUrl
$gist = Invoke-RestMethod -Uri $gistApi -Headers $headers
$downloads = $gist.files.'downloads.json'.content | ConvertFrom-Json

$points = [System.Collections.Generic.List[object]]::new()
if ($downloads.points) { $downloads.points | ForEach-Object { $points.Add($_) } }
$have = [System.Collections.Generic.HashSet[string]]::new()
foreach ($p in $points) { [void]$have.Add(([string]$p.t).Substring(0, 10)) }

$added = 0
foreach ($p in $trends.downloads) {
    $day = ([datetime]$p.week).ToString('yyyy-MM-dd')
    if ($have.Add($day)) {
        $points.Add([ordered]@{ t = $day; d = [long]$p.count })
        $added++
    }
}

$sorted = $points | Sort-Object { [datetime]$_.t }

$downloadsOut = [ordered]@{
    package = if ($downloads.package) { $downloads.package } else { $packageId }
    label   = if ($downloads.label) { $downloads.label } else { 'Downloads' }
    updated = [datetime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
    source  = if ($downloads.source) { $downloads.source } else { 'https://nugettrends.com + nuget.org' }
    points  = @($sorted)
}

$body = @{ files = @{ 'downloads.json' = @{ content = ($downloadsOut | ConvertTo-Json -Depth 6) } } } | ConvertTo-Json -Depth 8
Invoke-RestMethod -Uri $gistApi -Method Patch -Headers $headers -Body $body | Out-Null

Write-Host "Backfill complete: added $added point(s); total $($sorted.Count)."
