#requires -Version 7
<#
.SYNOPSIS
    Scrape the abbreviated total download count from the CsCheck nuget.org page
    and, when it changes, append a point to the download-history gist and refresh
    the shields.io endpoint badge.

.DESCRIPTION
    The gist holds two files:
      * downloads.json - the time series used by the plot page
      * badge.json     - a shields.io endpoint payload used by the README badge

    The value stored is the *abbreviated* figure nuget.org shows (e.g. "2.7M"),
    so a new point is only appended when that visible number changes. This keeps
    the series small and makes it match exactly what a visitor sees on the page.

    Environment:
      GIST_ID    - id of the gist to update (required)
      GIST_TOKEN - a PAT with the 'gist' scope (required to write)
      PACKAGE_ID - nuget package id (default: CsCheck)
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$packageId = if ($env:PACKAGE_ID) { $env:PACKAGE_ID } else { 'CsCheck' }
$gistId    = $env:GIST_ID
$gistToken = $env:GIST_TOKEN
if (-not $gistId -or -not $gistToken) {
    throw 'GIST_ID and GIST_TOKEN must be set'
}

$pageUrl   = "https://www.nuget.org/packages/$packageId"
$gistApi   = "https://api.github.com/gists/$gistId"
$userAgent = 'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36'

# nuget.org renders the sidebar total via ToKiloFormat(), e.g.
#   <span class="download-info-header">Total</span>
#   <span class="download-info-content">2.7M</span>
$totalRegex = [regex]::new(
    'download-info-header"[^>]*>\s*Total\s*</span>\s*<span[^>]*download-info-content"[^>]*>\s*([0-9][0-9.,]*\s*[KMBT]?)\s*</span>',
    [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)

$suffix = @{ '' = 1L; 'K' = 1e3; 'M' = 1e6; 'B' = 1e9; 'T' = 1e12 }

function Get-Total([string]$html) {
    $m = $totalRegex.Match($html)
    if (-not $m.Success) {
        throw "Could not find the 'Total' downloads figure on $pageUrl; the page markup may have changed."
    }
    $text = ($m.Groups[1].Value -replace '\s', '').ToUpperInvariant()
    $pm = [regex]::Match($text, '^([0-9][0-9.,]*)([KMBT]?)$')
    if (-not $pm.Success) { throw "Unrecognised downloads value: '$text'" }
    $num = [double]($pm.Groups[1].Value -replace ',', '')
    [pscustomobject]@{
        Message = $text
        Value   = [long][math]::Round($num * $suffix[$pm.Groups[2].Value])
    }
}

$headers = @{
    Authorization = "token $gistToken"
    Accept        = 'application/vnd.github+json'
    'User-Agent'  = $userAgent
}

$html = (Invoke-WebRequest -Uri $pageUrl -Headers @{ 'User-Agent' = $userAgent } -UseBasicParsing).Content
$total = Get-Total $html
Write-Host "nuget.org shows: $($total.Message) ($($total.Value))"

$gist = Invoke-RestMethod -Uri $gistApi -Headers $headers
$downloads = $gist.files.'downloads.json'.content | ConvertFrom-Json
$badge = if ($gist.files.PSObject.Properties.Name -contains 'badge.json') {
    $gist.files.'badge.json'.content | ConvertFrom-Json
} else {
    [pscustomobject]@{ schemaVersion = 1; label = 'Downloads'; color = 'green' }
}

$points = [System.Collections.Generic.List[object]]::new()
if ($downloads.points) { $downloads.points | ForEach-Object { $points.Add($_) } }
$last = if ($points.Count) { $points[$points.Count - 1] } else { $null }

$badgeMessage = if ($badge.PSObject.Properties.Name -contains 'message') { $badge.message } else { $null }

if ($badgeMessage -eq $total.Message -and $last -and [long]$last.d -eq $total.Value) {
    Write-Host 'No change; gist left untouched.'
    exit 0
}
if ($last -and $total.Value -lt [long]$last.d) {
    Write-Host "Scraped $($total.Value) < last $($last.d); skipping to avoid recording a regression."
    exit 0
}

$now = [datetime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
if ($last -and [long]$last.d -eq $total.Value) {
    Write-Host 'Value unchanged; refreshing badge only.'
} else {
    $points.Add([ordered]@{ t = $now; d = $total.Value })
    Write-Host "Appended point $now -> $($total.Value)"
}

$downloadsOut = [ordered]@{
    package = if ($downloads.package) { $downloads.package } else { $packageId }
    label   = if ($downloads.label) { $downloads.label } else { 'Downloads' }
    updated = $now
    source  = if ($downloads.source) { $downloads.source } else { 'https://www.nuget.org/packages/' + $packageId }
    points  = @($points)
}
$badgeOut = [ordered]@{
    schemaVersion = 1
    label         = if ($badge.PSObject.Properties.Name -contains 'label') { $badge.label } else { $downloadsOut.label }
    message       = $total.Message
    color         = 'green'
}

$body = @{
    files = @{
        'downloads.json' = @{ content = ($downloadsOut | ConvertTo-Json -Depth 6) }
        'badge.json'     = @{ content = ($badgeOut | ConvertTo-Json -Compress) }
    }
} | ConvertTo-Json -Depth 8

Invoke-RestMethod -Uri $gistApi -Method Patch -Headers $headers -Body $body | Out-Null
Write-Host 'Gist updated.'
