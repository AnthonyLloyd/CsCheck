# The spec and the run

Read this file before you write a spec by hand, for a hand-written mutant, a verdict, a planted bug or a check of one survivor.

## The spec

A spec is a JSON file in `<scratch>`, outside every project folder. The run keeps a copy of each mutated file beside the spec, and a project's `**/*.cs` would compile it. Write the spec with the tool that writes files, not through the shell, since the shell's quotes change find text. The JSON can have comments and trailing commas. An unknown field stops the run.

```json
{
  "testProject": "D:/repo/tests/MyLib.Tests",
  "filter": "FullyQualifiedName~DateRangeTests",
  "files": ["src/MyLib/DateRange.cs"],
  "mutants": [
    {
      "id": "end-included",
      "bug": "Contains(End) is true, so a range includes the end it excludes",
      "file": "src/MyLib/DateRange.cs",
      "find": "date >= Start && date < End",
      "replace": "date >= Start && date <= End"
    },
    { "id": "Clamp.boundary1", "hash": "4b7d02e9", "verdict": "equivalent" }
  ]
}
```

- `testProject` is the test project's folder or project file. Give its full path: then the root is the git root above it, and the run works from any folder. With a relative path, the root is the current folder. The other paths of the spec are relative to the root. Write paths with `/`, which works on every system.
- `files` names the source files whose code mutants run. The run lists their candidates with `candidates.cs` into `<spec name>.candidates.json` beside the spec. It lists them again on each run, so no find is stale. One spec covers every file in scope.
- `members`, optional, limits the code mutants to the members that it names, as `uncovered.cs` prints them, such as `Calc.Clamp`. A name alone, such as `Clamp`, takes the member of that name in each type. Without `members`, every member of the files runs.
- `mutants`, optional, holds the hand-written mutants and the verdicts, as the sections below show.
- `filter` selects the files' own tests, since a whole suite can take several times as long. The filtered tests must pass with no mutant. It takes the syntax of `dotnet test --filter` for every framework, and the run picks the tests itself, so it means the same for NUnit, xUnit, MSTest and TUnit:
  - a condition is a property, an operator and a value, such as `FullyQualifiedName~MyLib.Tests.ParserTests` or `Category!=Slow`. A value alone is `FullyQualifiedName~` that value;
  - the operators are `=`, `!=`, `~` (contains) and `!~`, without regard to case. With several values, `=` and `~` need one value to match, and `!=` and `!~` need none to match;
  - `FullyQualifiedName` is the class and method, such as `MyLib.Tests.CalcTests.Add`, or the test's full name with its data arguments. `Name` is the method, or the test's name less its class. `ClassName` is the class, and `DisplayName` the test's name with or without its class;
  - `Category` and `TestCategory` are the categories, and another property is the trait of that name, such as xUnit's `[Trait("Speed", "Slow")]`;
  - `&` joins conditions that must all hold, and binds before `|`, which joins conditions of which one must hold. Brackets group, and `\` takes the next character as it is.

  A filter that picks no test stops the run before its baseline, with the number of tests that the framework lists. The coverage run gives the filter to `dotnet test`. On Microsoft.Testing.Platform, only MSTest and NUnit take it there, so with xUnit v3 or TUnit, the coverage run gets a response file that names the filter's tests. When the run can't write one, every test runs for the coverage, and the run warns.
- `rerunFilter`, optional, filters the rerun of survivors (see "A run"), such as `Category!=Integration` to keep slow or external tests out of it. Without it, the rerun runs the whole test project. Give it the value of `filter` to skip the rerun.
- No run of the mutants runs a test that its framework marks explicit, such as NUnit's or TUnit's `[Explicit]` or xUnit v3's `Explicit = true`, even when the filter names it. But the coverage run gives the filter to `dotnet test`, which can run an explicit test that the filter names. So don't name one.
- `exclude`, optional, lists the tests that fail on purpose, such as a property that shows a bug, by method name. These tests don't run, in the filter or in the rerun. A name matches a test's name with or without its data arguments and class, and the name of its method, so it also matches a test with a display name of its own.
- `timing`, optional, lists the tests that time themselves, by method name, as `exclude` does. A kill only by such tests doesn't settle a mutant, since the load on the machine can fail them too. A test whose method name holds `Faster`, such as a CsCheck `Check.Faster` test, counts without this.
- `framework`, optional, names the target framework of a test project with several. Without it, the run takes the first that is .NET 8 or later. The run mutates a library with several frameworks in the build that the test project uses.
- `candidates`, optional, names a candidates file that `candidates.cs` wrote, relative to the spec, in place of `files`. A spec can't have both. Then only the candidates that `mutants` names by id run, or every candidate of `members`.

## A hand-written mutant

- It needs an `id`, a `bug`, a `file`, a `find` and a `replace`.
- The `id` is letters, digits, `.`, `-` and `_`, and starts and ends with a letter, a digit or `_`. It is unique without regard to case, since it names folders.
- The `bug` is the effect that a caller would see. The survivor's card gives it.
- `find` must occur exactly once in the file. If not, the run stops before the build and gives the lines where it occurs. A `\n` in it matches the file's line end there, CRLF or LF. An empty `replace` deletes the `find`.
- `"everySite": true` makes one mutant at each place where the `find` occurs, in file order, with the ids `<id>.1`, `<id>.2` and so on. Each has its own member, hash and card. So one idea costs one entry, such as `CultureInfo.InvariantCulture` made `CultureInfo.CurrentCulture` in each place.
- `expect`, optional, names the test that the mutant is for, by method name, as `exclude` does, or several with commas between them. A survivor then says which test let it through, and a kill by other tests says so. Don't name one for each mutant of a sweep: in one trial, the test named failed on 285 of the 288 mutants killed, so the names told nothing that the survivors didn't.
- An entry with the `id` of a code mutant and no `find` takes the candidate's file, find and replace. It can give a `bug` or an `expect` of its own, such as `{ "id": "Fact.cond1", "hash": "5c0e19a7", "expect": "Fact_Is_Positive" }`. Give the hash from the card too: the entry then stays on its mutant when `candidates.cs` numbers the member's candidates again.
- Keep each mutant inside a member's body. The run doesn't build the test project again, so a changed signature fails when the tests run, not at compile time. The run warns about a mutant outside a body, one in code that an `#if` leaves out of the build, and one that only changes white space or comments.
- C# compiles a public or internal `const`, an enum member's value and a default parameter value into each caller. So the tests and other libraries keep the old value, and the mutant survives falsely. The run warns about these, but not for a private one, whose uses are all in the library that it compiles.

## A verdict

Each survivor's card gives its hash. Give your verdict on it as an entry of `mutants`, with the id and the hash from the card:

```json
{ "id": "ToString.string1", "hash": "e05b7c3d", "verdict": "not worth a test" }
```

- The verdicts are "worth a test", "equivalent" and "not worth a test".
- A hand-written mutant takes the `hash` and the `verdict` in its own entry, beside its find and replace. One site of an `everySite` mutant takes an entry of its own, with the site's id, such as `culture.2`, its hash and the verdict.
- "equivalent" and "not worth a test" keep the mutant out of later runs while its hash stays the same, so they need the hash.
- "worth a test" shows on the card, and the mutant runs again, so a later run shows when a new test kills it.
- The hash holds the member's full name and its text, and the find and the replace. For a constructor, the member is the type's whole construction: its constructors and initialisers. For the top-level statements, it is all of them. So a change in the member runs the mutant again, and its card says which verdict it had.
- The hash finds the mutant, not the id, since `candidates.cs` can number a member's candidates again after the code changes. A `bug` or an `expect` in the entry goes to the mutant of the hash.
- A verdict whose hash matches no mutant of the run gives a warning that names it. Delete it, or judge the mutant again from its new card.
- One verdict for a group, such as the survivors of each row of a table, takes a script. This `jq` command writes a copy of the spec, with an entry for each survivor of one member that the spec doesn't have yet. jq can't read comments or trailing commas, so take them out of the spec first. If jq gives an error, the new file is empty, so keep the spec. When jq gives no error, put the new file in the spec's place:

  ```
  jq --slurpfile r <spec name>-run/results.json '(.mutants // []) as $old | .mutants = $old + [$r[0][] | select(.status == "SURVIVED" and .member == "Tables.ctor" and (.id as $id | all($old[]; .id != $id))) | {id, hash, verdict: "not worth a test"}]' <spec name>.json > <spec name>.new.json
  ```

## A planted bug

To check that a new test or property catches a bug, plant the bug as a mutant, not as an edit of the source. The run compiles the mutant from a copy, so the working tree and the build output stay clean:

```json
{
  "testProject": "D:/repo/tests/MyLib.Tests",
  "filter": "FullyQualifiedName~CalendarTests",
  "rerunFilter": "FullyQualifiedName~CalendarTests",
  "mutants": [
    {
      "id": "holidays-count",
      "bug": "a holiday counts as a business day",
      "file": "src/MyLib/Calendar.cs",
      "find": " && !IsHoliday(d)",
      "replace": "",
      "expect": "BusinessDays_Skip_Holidays"
    }
  ]
}
```

The `rerunFilter` with the value of `filter` skips the rerun against the whole project. KILLED by the `expect` shows that the test catches the bug. SURVIVED shows that the test is hollow.

To settle one survivor of a CsCheck property, run a spec such as this one with `CsCheck_Time` set in its environment, such as 10, which the tests get too. It names the survivor's id, the candidates file of the sweep, and the property as its filter:

```json
{
  "testProject": "D:/repo/tests/MyLib.Tests",
  "filter": "FullyQualifiedName~BusinessDays_Match_Oracle",
  "rerunFilter": "FullyQualifiedName~BusinessDays_Match_Oracle",
  "candidates": "calendar.candidates.json",
  "mutants": [{ "id": "BusinessDays.cond2" }]
}
```

## Other test projects

A spec has one test project. When other test projects test the same code, run the survivors against each of them with a second spec beside the first. Its `testProject` is the other project, its `filter` selects that project's tests of the code, and its `candidates` is the first spec's candidates file. Its `mutants` give each code survivor's id and hash, and a copy of each hand-written survivor's entry:

```json
{
  "testProject": "D:/repo/tests/MyLib.Integration.Tests",
  "filter": "FullyQualifiedName~DateRange",
  "candidates": "daterange.candidates.json",
  "mutants": [
    { "id": "Overlaps.operand2", "hash": "5c0e19a7" },
    { "id": "end-included", "bug": "Contains(End) is true, so a range includes the end it excludes", "file": "src/MyLib/DateRange.cs", "find": "date >= Start && date < End", "replace": "date >= Start && date <= End" }
  ]
}
```

A survivor that the second spec kills is a gap in the first project's tests, but the code has a test that sees it. Report the two kinds apart.

## A run

- The run builds the test project in Release, as the coverage run does. It compiles each library from its csc arguments, which MSBuild gives without a compile, and puts the mutants' DLLs into copies of the test output beside it, such as `bin/Release/net10.0.mutant1`. It never edits a source file, so neither the IDE nor `git status` shows a live mutant. Snapshot tests, such as Verify's, are the exception: a mutant that breaks one writes a `.received.` file next to the test, so delete those after the run.
- Each library compiles once, with all its mutants behind a switch. A worker in each copy loads the test framework once, in its own process, and runs each mutant against the tests that run its code, with only that mutant on. It runs NUnit and xUnit v3 through their own runners, MSTest and xUnit v2 through their VSTest adapters, and TUnit and other frameworks on Microsoft.Testing.Platform through the platform. The validation ran NUnit 3.12 to 5.0, MSTest 4.5, xUnit 2.9 and 4.0, and TUnit 1.92. A mutant whose code no test runs is NO_COVERAGE at once. The code that a test class's one-time set-up runs, such as an xUnit class fixture, NUnit's `OneTimeSetUp` or MSTest's `ClassInitialize`, counts as run by each test of the class. A survivor runs again in a new worker, since a value that an earlier mutant left in a cache can hide a kill. That run also runs the other tests of each covering test's class when the class can keep a value from one test to the next, in a field or in a value that its constructor gets. So a value that one test makes with the mutant on, and that a later test of the class reads, still gives the kill. A value that a test keeps in another class, such as a helper's static field, can still hide a kill. This run in a new worker takes most of a sweep's time: 1 to 30 s for each survivor. A mutant in a static initialiser or a static constructor also goes behind the switch, but that code runs only once in a process. So each of these mutants runs only in a new worker, with the mutant on before the framework loads, against all the tests of the filter. Each mutant of an initialiser adds a copy of its whole value. So past 1,000,000 characters of copies for one initialiser, its other mutants run cold, with the reason "its initialiser is too long for a copy for each of its mutants". In one trial, a table of about 12,600 characters had 1,048 mutants: 79 ran in new workers in about 14 s, and 962 ran cold in about 13 minutes.
- A mutant that can't go behind the switch runs cold, such as a change to a signature or to a const. The summary line counts the cold mutants by reason. A cold mutant compiles from a copy of its file in the run's folder, so `[CallerFilePath]` and path-scoped `.editorconfig` settings see that path, not the file's. Its tests run in a new worker, so each cold mutant takes about as long as a compile of its library and a run of the filter's tests. The memory that the baseline takes sets how many cold runs go at once, up to half the cores, from 4 to 8.
- Another framework on the testing platform, one that isn't NUnit, xUnit, MSTest or TUnit, gives the worker no current test. So each of its mutants runs against all the tests of the filter, which is slower but gives the same results.
- The runs get a heap limit, so a mutant that adds to a list without end fails with OutOfMemoryException, which is a kill, and doesn't take the machine's memory:
  - A cold run keeps the limit that its baseline passed with. A baseline in several copies gives each copy its share of the budget, and at least 1 GB. The budget is 75% of the memory, less the memory in use. A heap limit holds only the GC heap, so the rest gives room for each process's native memory. A baseline in one copy gets the share of one of the most copies, which is half the cores, from 4 to 8. Tests that run out of their share run again alone with all of the budget, and then with no limit. When they pass alone, the cold runs go as many at a time as the memory has room for at the size of the run alone. If those tests are no more than 1 in 20, and no other test failed, the warm workers keep every copy. Then the tests that ran out of their share run only in one worker's share of the coverage pass and in the cold runs, so a survivor whose code they run runs cold.
  - A worker: twice what a run of the baseline took, at least 2 GB, and at least a cold run's limit. When the workers leave out the tests that ran out of their share, a worker gets at least the share instead. A worker's heap holds what its earlier runs left, so a warm kill by OutOfMemoryException runs again in a new worker. The rerun's workers get no limit when the rerun's baseline ran once, alone.
  - No limit is more than 75% of the memory, which is what the runtime gives a process in a container.
  - A project that sets a heap limit of its own keeps it, and the runs get no other.

  The result of a cold run, or of a run in a new worker, says when its mutant ran out of memory at the limit.
- When the spec has a `filter`, the run reruns the survivors and the NO_COVERAGE mutants against the whole test project, or `rerunFilter`'s tests. A member that only another test class tests looks covered, but its mutants survive the filter. A result that the rerun changes says "outside the filter".
- Tests that clash when they run side by side, such as on a fixed port, a shared cache file or timing, fail the baseline in the copies. If they pass alone, the run drops to one copy. Tests that need more memory than their share fail there too, but then the run keeps the copies that the heap limits above give.
- Each mutant ends as one of these:
  - KILLED, with the first test that failed;
  - SURVIVED, with its `bug`;
  - NO_COVERAGE: no test of the filter, or of the rerun, runs its code;
  - TIMEOUT: the tests didn't finish in the time limit that the baselines set. Each TIMEOUT runs once more after the other mutants, with twice the time, so a busy machine seldom gives a false one. A cold run and a run in a new worker each get at least 30 s. So a test that waits with a time limit of its own, such as 10 s, fails at that limit and kills the mutant. But a run in a new worker that keeps a core busy stops sooner, at four times its tests' usual time and after at least 5 s, since a loop with no end does that, and a wait doesn't. A run also stops when one test that doesn't time itself is past its time in the coverage pass by much: 10 times that time and 2 s more in a warm worker, and 20 times and 5 s more in a new worker;
  - CRASHED: the mutant stopped the worker, which is usually a kill;
  - NO_COMPILE, with the compiler error. A code mutant that doesn't compile costs almost nothing, since the switched build takes it out before any test runs;
  - ERROR: the tests stopped with an error, but no test failed. See its log.
- A survivor whose tests use CsCheck runs once more with 10 times CsCheck's iterations, when that takes less than a minute. A kill there counts only when CsCheck's replay of its seed fails with the mutant on and passes with it off. A check that gives its own `iter:` or `time:` doesn't run longer, and nor does a run with `CsCheck_Time` set.
- The project's warnings-as-errors don't apply to mutants, so a mutant that drops a null check still compiles. An error severity set in a `.globalconfig` does apply, and makes such a mutant NO_COMPILE.
- A run of the same spec again runs each warm mutant again, and each survivor in a new worker again. A cold kill of the last run stays while nothing that it depends on changes. That is its mutant and its file, the spec's test project, filters and `exclude`, the `CsCheck_` variables and the script. Each test that it names must also still pass. A kill that doesn't name the mutant's `expect` runs again. So does a kill at the heap limit, since the limit comes from the memory that was free. The cold kills are in `kills.json` in the run's folder: delete it to run them all again.
- The logs, `results.json` and `kills.json` go to `<spec name>-run/` beside the spec. Each run replaces that folder, and a second run of the same spec stops while one goes on. A spec that the run rejects before the build, for bad JSON, a `find` that doesn't occur once or a missing file, leaves the last results alone. If a mutated project's source changes during the run, the run says so, since the results may not match the code then.
- `results.json` is an array with one object for each mutant that ran:
  - `id`, `status`, `detail`, `bug`, `expect`, `warning`, `failedTests` and `seconds`;
  - `mode`: where its last result came from, warm, fresh (in a new worker) or cold, and `why`, the reason for a fresh or a cold run. It is null for a mutant that ran in none, such as one that the switched build took out since it didn't compile. The summary line counts the same way;
  - `coveringTests`: the fastest of the tests that ran its code, with their times, and `coveringCount`: how many tests ran its code;
  - `reached`: whether its last run ran its code;
  - `member`, `line` and `hash`, as its card gives them;
  - `tier`: "rest" for a code mutant of the rest tier.

  The mutants that a verdict keeps out aren't in it. To list the survivors: `jq -r '.[] | select(.status == "SURVIVED") | "\(.id)  \(.bug)"' <spec name>-run/results.json`.
- A candidates file is `{ "mutants": [ ... ] }`. Each item has `id`, `bug`, `file`, `find`, `replace`, `type` and `member`, and `"tier": "rest"` for a code mutant of the rest tier. `type` is the full name of the member's type, such as `MyLib.Calc`, and `member` is the member's own name, such as `Clamp`. A card and `results.json` give the member as `Calc.Clamp`, with the type's own name.
- The run works with VSTest and Microsoft.Testing.Platform test projects on .NET 8 or later, built with the repo's SDK, which must be 8 or later. A test project that publishes with native AOT runs too: its runtimeconfig.json turns off dynamic code, which the worker needs, so each worker gets a copy that turns it on, and the run warns.
