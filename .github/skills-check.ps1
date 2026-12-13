# Checks that the finding-test-gaps scripts work on this OS, on CsCheck's PCG and its round-trip tests: coverage from the TUnit test app,
# uncovered.cs and candidates.cs on it, and mutants.cs on the candidates in the members those tests pin, with the survivors rerun against
# the SeedString tests, which kill some of them. Then mutants.cs on the NUnit project in skills-fixture, which runs warm: each
# hand-written mutant there must end with its status and its mode, warm, fresh or cold. Run it from the repo root.
# The filters leave out PCGTests' timing tests, which four copies run at once would make flaky.
param([string]$Framework = 'net10.0')
$ErrorActionPreference = 'Stop'
$scripts = 'plugins/cscheck/skills/finding-test-gaps/scripts'
# The TUnit app takes a tree filter, and mutants.cs takes the same tests in dotnet test's syntax.
$treeFilter = '/*/*/PCGTests/*Round*'
$filter = 'FullyQualifiedName~Tests.PCGTests.&Name~Round'
$rerunFilter = 'FullyQualifiedName~Tests.PCGTests.SeedString'
$members = 'PCG.ToString,Index,SeedString.Parse'
$out = Join-Path ($env:RUNNER_TEMP ?? [IO.Path]::GetTempPath()) 'skills-check'
if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
New-Item -ItemType Directory -Path $out | Out-Null

function Invoke-Native([string]$Name, [scriptblock]$Command) {
    Write-Host "--- $Name"
    $text = (& $Command 2>&1 | ForEach-Object { Write-Host $_; "$_" }) -join "`n"
    $code = $LASTEXITCODE
    if ($code -ne 0) { throw "$Name exited with $code" }
    $text
}
function Assert-That([bool]$Ok, [string]$What) { if (-not $Ok) { throw "check failed: $What" } }

Invoke-Native 'coverage of the round-trip tests' { dotnet run -c Release --project Tests -f $Framework -- --coverage --coverage-output-format cobertura --results-directory "$out/coverage-1" --treenode-filter $treeFilter } | Out-Null

$uncovered = Invoke-Native 'uncovered.cs' { dotnet run --file "$scripts/uncovered.cs" -- "$out/coverage-1" PCG.cs --sweep "$out/sweep.md" }
Assert-That ($uncovered -match 'PCG\.cs: \d+ of \d+ lines run') 'uncovered.cs found PCG.cs in the coverage'
Assert-That (Test-Path -LiteralPath "$out/sweep.md") 'uncovered.cs --sweep wrote the table'

$listing = Invoke-Native 'candidates.cs' { dotnet run --file "$scripts/candidates.cs" -- CsCheck/PCG.cs --members $members --coverage "$out/coverage-1" --out "$out/pcg.candidates.json" }
Assert-That ($listing -notmatch "isn't in the coverage") 'candidates.cs matched PCG.cs in the coverage'
$ids = @([regex]::Matches($listing, '(?m)^  (\S+) +\d+  ') | ForEach-Object { $_.Groups[1].Value })
Assert-That ($ids.Count -ge 4) "candidates.cs lists at least 4 candidates in $members, not $($ids.Count)"

$spec = [ordered]@{ testProject = 'Tests'; framework = $Framework; filter = $filter; rerunFilter = $rerunFilter; candidates = 'pcg.candidates.json'; mutants = @($ids | ForEach-Object { @{ id = $_ } }) }
$spec | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$out/pcg.json"
Invoke-Native 'mutants.cs' { dotnet run --file "$scripts/mutants.cs" -- "$out/pcg.json" } | Out-Null
$results = @(Get-Content -LiteralPath "$out/pcg-run/results.json" -Raw | ConvertFrom-Json)
Assert-That ($results.Count -eq $ids.Count) "a result for each of the $($ids.Count) mutants, not $($results.Count)"
$errors = @($results | Where-Object status -eq 'ERROR')
Assert-That ($errors.Count -eq 0) "no mutant ends in ERROR, but $($errors.id -join ', ') did"
Assert-That (@($results | Where-Object status -in 'KILLED', 'CRASHED').Count -gt 0) 'at least one mutant is killed'
Assert-That (@($results | Where-Object detail -like '*outside the filter').Count -gt 0) 'the rerun catches at least one survivor, outside the filter'
Assert-That (@($results | Where-Object status -eq 'SURVIVED').Count -gt 0) 'at least one mutant survives'
Write-Host "--- passed: $(($results | Group-Object status | ForEach-Object { "$($_.Count) $($_.Name)" }) -join ', ')"

# A new worker is a fresh run, and a cold run compiles the mutant alone and runs it in a test host of its own.
$numbers = '.github/skills-fixture/Fixture/Numbers.cs'
$cases = @(
    @{ Id = 'clamp-low'; Find = 'value < low ? low'; Replace = 'value > low ? low'; Status = 'KILLED'; Mode = 'warm' }
    # A warm survivor runs again in a new worker, since a value that an earlier run cached can hide a kill.
    @{ Id = 'clamp-equal'; Find = 'value < low ?'; Replace = 'value <= low ?'; Status = 'SURVIVED'; Mode = 'fresh' }
    @{ Id = 'square-plus'; Find = 'n * n'; Replace = 'n + n'; Status = 'KILLED'; Mode = 'fresh' }
    @{ Id = 'limit-once'; Find = '_limit = 100'; Replace = '_limit = 101'; Status = 'KILLED'; Mode = 'fresh' }
    @{ Id = 'step-const'; Find = 'Step = 1'; Replace = 'Step = 2'; Status = 'KILLED'; Mode = 'cold' }
    @{ Id = 'step-runaway'; Find = 'Step = 1'; Replace = 'Step = 0'; Status = 'KILLED'; Mode = 'cold'; Detail = '*out of memory at the heap limit*' }
    @{ Id = 'sum-endless'; Find = 'i <= n; i++'; Replace = 'i <= n; i--'; Status = 'TIMEOUT'; Mode = 'fresh'; Detail = '*from *Sum_Of_One_To_Four_Is_Ten*' }
    # A test with a time limit of its own fails at that limit, which a run in a new worker gives it time to reach, as a cold run does.
    @{ Id = 'ready-never'; Find = 'Task.CompletedTask'; Replace = 'new TaskCompletionSource().Task'; Status = 'KILLED'; Mode = 'fresh' }
    @{ Id = 'next-uncovered'; Find = 'n + 1'; Replace = 'n + 2'; Status = 'NO_COVERAGE'; Mode = 'warm' }
    @{ Id = 'square-nocompile'; Find = 'return square;'; Replace = 'return "square";'; Status = 'NO_COMPILE'; Mode = $null }
)
$fixture = [ordered]@{
    testProject = (Resolve-Path -LiteralPath '.github/skills-fixture/Fixture.Tests').Path -replace '\\', '/'
    files = @($numbers)
    members = @('Clamp')
    mutants = @($cases | ForEach-Object { [ordered]@{ id = $_.Id; bug = "the fixture's $($_.Id) mutant"; file = $numbers; find = $_.Find; replace = $_.Replace } })
}
$fixture | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$out/fixture.json"
Invoke-Native 'mutants.cs on the fixture' { dotnet run --file "$scripts/mutants.cs" -- "$out/fixture.json" } | Out-Null
$fixtureResults = @(Get-Content -LiteralPath "$out/fixture-run/results.json" -Raw | ConvertFrom-Json)
foreach ($case in $cases) {
    $result = $fixtureResults | Where-Object id -eq $case.Id
    Assert-That ($null -ne $result) "a result for $($case.Id)"
    Assert-That ($result.status -eq $case.Status -and $result.mode -eq $case.Mode) "$($case.Id) is $($case.Status) $($case.Mode ?? 'with no mode'), not $($result.status) $($result.mode ?? 'with no mode'): $($result.detail)"
    if ($case.Detail) { Assert-That ($result.detail -like $case.Detail) "the detail of $($case.Id) is like '$($case.Detail)', not '$($result.detail)'" }
}
$codeMutants = @($fixtureResults | Where-Object id -notin $cases.Id)
Assert-That ($codeMutants.Count -gt 0) 'the code mutants of Clamp run'
$failed = @($codeMutants | Where-Object status -in 'ERROR', 'CRASHED')
Assert-That ($failed.Count -eq 0) "no code mutant of Clamp ends in ERROR or CRASHED, but $($failed.id -join ', ') did"
Write-Host "--- passed: $(($fixtureResults | Group-Object status, mode | ForEach-Object { "$($_.Count) $($_.Name)" }) -join ', ')"
