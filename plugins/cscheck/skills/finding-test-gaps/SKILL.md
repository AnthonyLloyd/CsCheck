---
name: finding-test-gaps
description: >-
  Measures what C# unit tests don't check, with any test framework, CsCheck or not:
  code coverage for code no test runs, and a sweep of mutants, compiled and run with
  no edit to the repo, for code the tests run but don't check. Use when asked how good
  the tests are or what they miss, e.g. "how good are the tests for LruCache", "is it
  tested enough", "do we need more tests", "what's untested in this project",
  "mutation test this method", "what do the tests on my branch miss", "do these tests
  actually check anything", or to check that a new test fails on a planted bug. Use it,
  or offer it, before you say that code needs no more tests. It takes a test project,
  a source file, types or members, or a branch to compare with. To hunt for the bugs
  themselves, use closing-test-gaps, and to write the tests, writing-cscheck-tests.
license: Apache-2.0
compatibility: Needs the .NET 10 SDK or later, since the tools are C# file-based apps, NuGet access on their first run, and git to compare with a branch and for the use counts and callers. For SDK-style C# test projects on .NET 8 or later, on VSTest or Microsoft.Testing.Platform, with NUnit, xUnit, MSTest or TUnit. The mutants run in warm workers, in milliseconds for each mutant that dies.
---

# Measure what the tests don't check

Two measures, each for a different kind of gap:

1. **Coverage**: the code that no test runs.
2. **Mutants**: the code that the tests run but don't check. A mutant is a small bug in a copy of the code, such as a dropped condition or swapped arguments. A mutant that no test fails on is a bug that the tests would miss.

They show how good the tests are, where new tests should go, and whether a new test checks anything. They don't find bugs by themselves. Bugs come from a close read of the code and from properties, as closing-test-gaps describes, though the code that you read for the sweep shows candidates too.

Both need tests that give the same result on each run and are fast, since a sweep runs them once for each mutant. Code with I/O or time suits them when its tests use fakes, such as a fake clock, server or client. Functional and regression tests, and tests that call a real database or service, don't suit them. When a test waits for a real timeout, each mutant that stops the signal costs that wait.

The tools are C# file-based apps in this skill's `scripts` folder, which this file calls `<skill>/scripts/`. `mutants.cs` runs a spec of mutants, and it runs `candidates.cs`, `uncovered.cs` and `worker.cs` itself. `uncovered.cs` also reads a coverage report alone. Run each tool with `dotnet run --file`. Without `--file`, `dotnet run` builds or runs a project file in the current folder. The first run of each tool compiles it in a few seconds and restores Roslyn from NuGet.

`dotnet` takes its SDK from the `global.json` above the folder that it runs in, and a repo's `global.json` can pin SDK 8 or 9. So run the tools from a scratch folder outside the repo, which this file calls `<scratch>`. Give each spec's `testProject` as a full path, so that the run builds the repo with the repo's own SDK. Keep reports, plans and logs in `<scratch>`, and send long output to a log file there.

## 0. Scope and cost

- Settle what was asked. A question such as "how good are the tests" wants a report: measure, report the gaps, and offer the tests that they need, with what those would take. Write tests only when the request asks for them, or the user agrees.
- Settle the scope: files, types or members, or the files that a branch changed. The inputs in scope are everything that the code must support, by its types, docs and validation. For general-purpose code, that is more than its callers pass today.
- For a branch, `git diff --name-only --merge-base <ref>` and `git ls-files --others --exclude-standard` list the files that it changed. Take the source files, not the tests. After the first run, `uncovered.cs --since` gives the changed members (step 2).
- The mutants run warm. In the validation sweeps, the mutants of one file, from 37 to 371 of them, took 13 s to 5 minutes. Most of that time went to new workers: for the survivors, for code behind a cache, and for static initialisers, which run once in a process. A mutant that can't go behind the switch, such as a change to a signature or a const, runs cold, at about one compile and one test run, up to 8 at once. The run gives the time that each phase should take.
- Run the whole scope, and don't ask first. If the cold runs of the first run are long (step 1), split the scope. First name the members with the most logic and callers in the spec's `members`. Then delete `members` and run the spec again: the cold kills of the first run stay, so only the rest run.
- A long table in an initialiser runs mostly cold, since each of its mutants copies the whole table (spec.md). So leave its member out of the first run, and judge its survivors as a group (step 4).
- In a long session, or for a request only to measure, run the steps in a subagent. Give it the scope, the test project, the scratch folder and the path of this file, not the skill's name, since an installed copy of the skill can be another version. Tell it to give its report as its reply, and keep only that. The sweep file (step 1) holds the plan, so after a compaction, read it again, not the cards.
- For code that other test projects test too, the mutants that this project's tests miss need a second spec with each other project (spec.md).

## 1. The first run

Write a spec in `<scratch>` with the test project, the filter of the files' own tests, and the files. One spec covers every file in scope:

```json
{
  "testProject": "D:/repo/tests/MyLib.Tests",
  "filter": "FullyQualifiedName~CalendarTests|FullyQualifiedName~HolidayTests",
  "files": ["src/MyLib/Calendar.cs", "src/MyLib/Holidays.cs"]
}
```

[spec.md](references/spec.md) gives each field of a spec. Write the spec with the tool that writes files, and run it:

```
dotnet run --file <skill>/scripts/mutants.cs -- <scratch>/<name>.json
```

The run:
1. lists the code mutants of each member of the files, with `candidates.cs`;
2. builds the test project, and runs each code mutant and each mutant of the spec against the tests that run its code;
3. when there is no sweep file, `<name>.sweep.md`, beside the spec, collects coverage into `<name>.coverage` and starts the sweep table in the sweep file, with a row for each member. `<name>.uncovered.txt` beside it gives each member's lines that no test runs and its callers, with the arguments that each passes;
4. fills in each member's band and code mutants in the sweep file, and gives a card for each survivor and the members by band.

If your agent tells you when a background command finishes, run it in the background with its output sent to `<scratch>/<name>.log`, and read the code and its tests while it runs. Otherwise, run it in the foreground with the longest timeout that your agent allows, since a sweep can take 15 minutes. In a background run, read the log once, a few minutes in, for its line "Testing N mutants cold", which gives the count and the time of the cold runs. That line comes after the warm runs, and only when some mutants run cold. If it isn't there yet, read the log once more when the time on its last line is up. If the cold runs are long, stop the run and split it (step 0). Don't read the log at other times or poll it until the run finishes, since each look costs a turn. Don't edit the library or its tests until it finishes, since the results would be for code that has changed since.

The console gives, in this order:
- a line for each phase, such as the warm workers, the new workers and the cold runs, with the number of mutants that it starts with and the time that it should take. A survivor of the warm workers runs again in a new worker, so it is in both counts;
- the results that ask for a fix: an ERROR, a hand-written mutant that doesn't compile, and a kill by other tests than the mutant's `expect`;
- NO_COVERAGE, by member: the code that no test runs;
- a card for each survivor, by member, and one line for each survivor of the rest tier (step 4);
- the results that don't settle their mutants (step 4);
- the members by band (step 3), and the summary line, with the counts and what the run chose. It counts each mutant that compiled once, by where its last result came from: warm, in a new worker, or cold.

`results.json` in `<name>-run/` beside the spec has every result, and spec.md gives its fields.

## 2. Lines that no test runs

- The code that no test runs needs a test before a mutant can say anything about it. Its mutants are NO_COVERAGE, and its member's band is "no test runs it". The lines that no test runs inside a member that runs need a test too, such as a branch for a holiday. Say what the code does and whether a caller depends on it, and test what matters.
- Make the first test an oracle or a property, not one example that runs every line. In one planted case, a test that ran every line of the method still passed with the bug. Only an input of three or more consecutive dates showed it.
- Give each block of lines that no test runs one of these reasons, in its row's "Not run, and why" cell. That today's callers don't pass an input that reaches it isn't one (step 0).
  - No input that the code must support reaches it. Say whether it's a guard for a state that can't occur, which can stay; dead code, to offer to delete; or a bug, where a wrong condition or caller keeps out the input that should reach it, which goes with the bug candidates.
  - No test can reach it without a change to the production code, such as a method that takes a concrete class that connects to a cache on first use. Name the change that would let a test reach it, such as an interface or a delegate in the class's place.
  - It isn't worth a test: it only logs, traces or records metrics, or nothing that a caller sees depends on it. A metric that is the only output of a decision, such as a check's outcome, is worth a test.
  - It needs a test, but the request was only to measure. Name the test.
- A branch partly taken is a cheap lead: it has an outcome that no test has seen. Its row's "Not run, and why" cell gives its line, and `<name>.uncovered.txt` the share of its branches that ran.
- For a branch, run `uncovered.cs` on the run's coverage with `--since`, as below. It gives the changed lines that no test ran, the changed lines that aren't code, and the members that the changes are in. Work on those members' rows, and read the changed lines that aren't code, since a changed const or signature can change members that it doesn't name.

  ```
  dotnet run --file <skill>/scripts/uncovered.cs -- <scratch>/<name>.coverage --since <ref>
  ```

- If coverage was the question, stop here and report. For a question about a whole project, such as "what's untested in this project", collect coverage alone, into a new folder, since `uncovered.cs` merges each report in the folder. With no file names, `uncovered.cs` ranks the files by their lines not run. [coverage.md](references/coverage.md) gives the command for Microsoft.Testing.Platform, what the output means, and its blind spots.

  ```
  dotnet test -c Release <test project> --collect "Code Coverage;Format=cobertura" --results-directory <scratch>/coverage
  dotnet run --file <skill>/scripts/uncovered.cs -- <scratch>/coverage
  ```

## 3. The bands

Each member's band comes from its hand-written mutants and from one tier of its code mutants: the first tier, or the rest tier when no code mutant of the first tier has a result, such as when none compiled. The first rule that holds gives the band:

| Band | Rule | What to do |
|---|---|---|
| no code mutants | No code mutant of the member compiled, or it has none, and no hand-written mutant of it has a result. | Write its mutants by hand. |
| no test runs it | No test ran the code of its mutants, in either tier or by hand. | Write a test (step 2). Don't write mutants. |
| some survive | A mutant of the tier or by hand survived, or only tests that time themselves killed it, or no test ran it in a member that a test runs. Or none of the tier was killed or judged, such as when each one timed out. | Judge the survivors, and the results that don't settle their mutants (step 4). Write their tests first (step 5), then the hand-written mutants, and run the spec again. For a request only to measure, write the hand-written mutants now. |
| all die | Each mutant of the tier and each hand-written mutant that settled was killed or judged. | Write the hand-written mutants now, if it has none: here, only they can still find a gap. |

The console lists the members by band, most work first. The "Mutants" cell gives how each tier and the hand-written mutants ended, such as "9 of 12 killed, 2 survived, 1 not reached; rest tier 30 of 41 killed, 11 survived; by hand 1 of 2 killed, 1 survived". "not reached" counts the mutants that no test ran, "unsettled" those with a result that doesn't settle them (step 4), and "judged" those that a verdict kept out. "none compile" says that no code mutant of the member compiled, and "none" says that it has none.

### Read the tests and the callers

- Read a member's tests before you write its mutants or tests, to see what the tests pin down and what they don't. Mutants written with the tests in view are far more often real faults that the tests miss.
- `<name>.uncovered.txt` gives, under each member, up to 4 of its uses in tests, one for each file. A test class there that the filter leaves out runs only in the rerun of the survivors, which is slower. Add it to the filter before the next run.
- Compare the tests' arguments with the production callers', which `<name>.uncovered.txt` lists. A value that each caller passes and no test does is a common gap, such as a null id, the production tolerance or a flag that all callers set. But the callers are the least that the tests should cover, not the most (step 0). Uses go by name, and leave out the member's own file. So check these with find-references: a private member, a common name, a member of a type whose name another project also uses, and a 0.
- A member that nothing calls is dead code: offer to delete it, and write no mutants for it. But check a 0 with find-references first, since reflection, serialisers and DI call members by name, and a collection's lookups call `Equals` and `GetHashCode` without their names. In a library, such as a shared project or a NuGet package, each public member is in scope, whether its callers are in the repo or not yet anywhere: in one trial, the public members that nothing called yet held 17 survivors worth a test.
- Take code with puzzled comments early (`WHY?`, `???`, a TODO), since nobody has pinned down what it does.

### Hand-written mutants

[mutants.md](references/mutants.md) lists the kinds that the code makes, and the kinds that only you can write, since the code can't see what a value means. In the blind trials, hand-written mutants were nearly a third of the survivors worth a test.
- Write one for each kind on that list that the member has a site for, and for the kinds that the repo's bug history shows. A member with logic gets 1 to 4, and a getter or a forwarder gets none.
- Add them to the spec's `mutants`, as spec.md shows. A mutant with `"everySite": true` runs at each place where its find occurs, so one idea costs one entry.
- Note them in the row's "By hand" cell, or why the member has none.
- Mutants only change code that's there, so they can't show a missing case: a key that no map has, or an enum member that one path handles and a parallel path doesn't. Note these under "Missing cases" in the sweep file, and give them a test over every enum member or key, or one that compares the parallel paths.
- Note what a property could check, such as a model, a round trip or an invariant, in the "Property" cell, and anything that looks like a bug under "Bug candidates". Hunt the bug candidates in step 4, where the survivors can point at more.
- Change the sweep file with small edits, and don't write it again whole: output was the largest cost of a session in the trials.
- Write each `|` in a cell as `\|`. The run doesn't fill in a row that has more or fewer cells than its header, and it names that row.

## 4. Judge the survivors

A survivor shows that the tests can't tell two versions apart. It doesn't show which version is right. Before you name the bug that it stands for, check the docs, the contract that the tests state, and the callers. If the mutant agrees with them and the code doesn't, report the code as a bug candidate.

Each card gives the mutant's id, line and hash, its bug, the change, and the tests that run its code, with their lines:

```
  SURVIVED Overlaps.operand2 at line 41, hash 5c0e19a7: Overlaps: `other.Start < End && Start < other.End` without `Start < other.End`
    - public bool Overlaps(DateRange other) => other.Start < End && Start < other.End;
    + public bool Overlaps(DateRange other) => other.Start < End;
    covering tests (2): in tests/MyLib.Tests/DateRangeTests.cs: Overlaps_SameRange:58, Overlaps_Adjacent:66
```

This mutant stands for a range that overlaps each range that ends before it starts. Neither test calls `Overlaps` on the later of two ranges, so neither can see it.

Read those tests' lines, not whole files. Say what bug the mutant stands for and why the tests miss it. Name a test that runs its line, and what its check misses. An example is an equality check on a `DateTimeOffset`, which ignores the offset. It's a gap if the bug is plausible for an input that the code must support.

Then check the callers, which set its rank, not whether it counts. Of the 37 bug candidates in the trials, today's callers had at most a 5% chance to hit 33. Yet 20 of those 33 were at least 80% likely to be real. Then do one of these:
- give it a test (step 5);
- call it equivalent, and say why: it behaves the same for every input, such as `<` to `<=` in a clamp, where both branches give the same value at equality;
- offer to delete or simplify the code, when a group of survivors shows that a member, a branch or a field changes nothing that a caller can see. Say which callers you checked;
- leave it and say why, such as a tie-break in a private helper whose only caller can't produce a tie. First ask whether the caller is wrong: in one run, an exact-match branch that no caller could reach was a bug in the callers' lookup key.

Put each verdict in the spec, with the id and the hash from the card, as spec.md shows. A hand-written mutant takes its hash and verdict in its own entry. For one verdict on a large group, such as each row of a table, spec.md gives a script. A group that one test would kill needs no entries: name the group and its test in the sweep file. "equivalent" and "not worth a test" keep the mutant out of later runs until its member changes.

Survivors cluster around bugs, and around code that adds nothing. Six on one path sat on two real bugs, and 15 on two members showed that the members added nothing. So read a cluster of survivors as a bug candidate, or as code to delete. Hunt the bug candidates with those noted while you read, as closing-test-gaps describes, before you write tests.

A survivor can show a rule that other code must also apply. When its test would pin a rule, check that the member's other paths and its siblings apply it. Also read the code at the other end of the data, such as the writer of what the member reads. In one planted case, two survivors on the path with no checkpoint showed that a count starts again at each full snapshot. The path with a checkpoint broke that rule, which was the bug. Only the sweep that read the writer found it.

Group the survivors that need a test by what would expose them: usually an input that the tests lack, sometimes a check that they make too loosely. One test that covers it usually kills the whole group. In one run, three survivors hid behind three gaps. The only test date was 2023-01-01, which reads the same with day and month swapped. The tests used only a winter date, when their time zone matched UTC. And a check of a fraction allowed a microsecond of error.

A round trip over random dates and a property that compares exact ticks killed all three. A test of time zone code should set its zone, and not use the machine's. A mutant that uses local time dies only where the zone is off UTC on the dates tested, and a UTC build server never is.

A survivor of the rest tier has one line, not a card: its id, line, hash and bug, and its verdict. `<name>.candidates.json` beside the spec gives its find and replace. Judge it only where it changes the member's own logic, as mutants.md says.

The results that don't settle their mutants come after the cards: a TIMEOUT, a CRASHED, or a kill only by tests that time themselves.
- Each TIMEOUT already ran again with twice the time, and with at least 30 s. A run in a new worker that kept a core busy stopped sooner, after at least 5 s. It is usually a kill, where the mutant makes a loop endless or stops a signal that a test waits for. Its detail names the test that didn't finish. A test that failed before the stop already made the mutant a kill.
- A CRASHED is usually a kill too, but the tests stopped before an assertion, so they may not check what this code does.
- A kill by a test that times itself, such as a `Faster` test, can come from the load on the machine, so judge the mutant as a survivor.

## 5. Tests and the next run

If the request was only to measure, write no tests. Run the spec again for the hand-written mutants and the verdicts, and judge the new survivors as step 4 says. Then report the groups (step 6), with the test that each needs.

Otherwise, write one test for each group, preferably a CsCheck property, written as writing-cscheck-tests says. Take its expected values from the docs, an oracle or a hand calculation, not from what the code returns now: where only the code can say, the survivor is a bug candidate. Where the input is one known value, such as an expression from a production config, an example test is simpler.

Then run the same spec again. Each warm mutant runs again in milliseconds, and each survivor runs again in a new worker, which takes most of the time. A cold kill of the last run stays while its mutant and its file don't change, so only the other cold mutants run.
- A survivor that the new test should kill, but that still survives, shows that the test is hollow. Give the mutant the test's name as its `expect`, to see which test kills it.
- Coverage doesn't move for a property in code that already runs, so the next run is its measure.
- A mutant that only a CsCheck property kills can survive one run and die the next, since every run draws new inputs. So the run gives each survivor one more run with 10 times CsCheck's iterations. spec.md shows how to settle one survivor with `CsCheck_Time`.
- Now write the hand-written mutants of the members that had survivors, while the member and its new test are in context, and run the spec again.
- To show what the new tests add, such as for a pull request, run a copy of the spec that lists the new tests in `exclude`. A mutant that they killed and that survives there is a gap that no other test closes.

## 6. Report

Report the few gaps that matter most, ranked, not every survivor. Write the report once at the end, from the sweep file:
- the scope, the lines run, the branches partly taken and why the rest don't run, the mutants killed, survived, not compiled and kept out by a verdict, from the summary line, and the unsettled ones, from their list after the cards;
- for each gap: the member, its evidence (the lines not run, or the mutants that survived and the bug that each stands for), the input or check that would expose it, and the test that now covers it, or the test that it needs;
- the code to delete or simplify, with the callers that you checked;
- separately, the bug candidates found on the way, ranked by how likely each is to be real and to be live, before you fix any.
