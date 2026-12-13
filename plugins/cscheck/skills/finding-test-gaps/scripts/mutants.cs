#!/usr/bin/env dotnet
#:package Microsoft.CodeAnalysis.CSharp@5.0.0
#:property PublishAot=false
#:property Optimize=true
#:property TieredCompilation=false
#:property ManagePackageVersionsCentrally=false
#:property TreatWarningsAsErrors=false
#:property RunAnalyzers=false
#:property LangVersion=latest

// Runs the mutants of a spec against a test project and reports which ones its tests kill. spec.md gives the contract.
// The #:property lines stop a repo's Directory.Build.props from changing how this builds, when the skill is copied into a repo.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

const string Usage = "usage: dotnet run --file mutants.cs -- <mutants.json>";
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (SdkRoslyn.Enter(args) is { } exitCode) return exitCode;
if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine(Usage);
    return args.Length == 0 ? 2 : 0;
}
if (args.Length > 1 || args[0].StartsWith('-'))
{
    Console.Error.WriteLine($"error: mutants.cs takes only the spec's path, not {(args[0].StartsWith('-') ? args[0] : args[1])}");
    Console.Error.WriteLine(Usage);
    return 2;
}
try
{
    return await new MutantRun(Path.GetFullPath(args[0])).RunAsync();
}
// Parallel.ForEach wraps what a copy throws.
catch (Exception e) when ((e is AggregateException aggregate ? aggregate.Flatten().InnerException : e) is (RunException or IOException or UnauthorizedAccessException or JsonException or System.Xml.XmlException) and var cause)
{
    Console.Error.WriteLine($"error: {cause.Message}");
    return 1;
}

sealed class RunException(string message) : Exception(message);

sealed record Spec(string TestProject, MutantEntry[]? Mutants = null, string? Framework = null, string? Filter = null, string? RerunFilter = null, string[]? Exclude = null, string? Candidates = null, string[]? Members = null, string[]? Timing = null, string[]? Files = null);

sealed record MutantEntry(string Id, string? Bug = null, string? File = null, string? Find = null, string? Replace = null, string? Expect = null, string? Verdict = null, string? Hash = null, bool EverySite = false);

sealed record CandidateEntry(string Id, string Bug, string File, string Find, string Replace, string? Type = null, string? Member = null, string? Tier = null);

sealed record CandidateFile(CandidateEntry?[] Mutants);

sealed record MutantSpec(string Id, string Bug, string File, string Find, string Replace, string? Expect = null, string? Verdict = null, string? Hash = null, bool Listed = false, bool Rest = false, bool EverySite = false, string? SiteOf = null);

sealed record Judged(string Id, string? Verdict, string? Hash, bool IsMutant, string? Bug = null, string? Expect = null);

// Type has no type parameter counts, since candidates.cs and the sweep table give the type's full name without them.
sealed record Place(string Member, int Line, string Hash, string Type = "");

sealed record ToolRun(int? ExitCode, string StandardOutput, string Text, string Log);

// A Messages item has Test -1 for a failure outside every test.
sealed record TestOutcome(string Status, string[] Failed, int Total, double Seconds, string Log, TestsFile? List = null, CoverFile? Cover = null, (int Test, string Message)[]? Messages = null, string? Hung = null);

// No Roslyn type goes in a record that MutantRun uses: see SdkRoslyn.
sealed record Library(string Project, string Directory, string Compiler, string AssemblyFileName, string[] Arguments, Dictionary<string, int> SourceIndexes);

sealed record Edit(MutantSpec Spec, string File, string Project, string Text, string Replacement, int Index, int Length, Encoding Encoding);

// Number is 0 for a mutant that runs cold.
sealed record Mutant(MutantSpec Spec, Library Library, int SourceIndex, string Source, string? Warning, int Number = 0);

sealed record Result(string Status, string Detail, string[] FailedTests, double Seconds, bool? Reached = null);

sealed record ReportEntry(string Id, string Status, string Detail, string Bug, string? Expect, string? Warning, string[] FailedTests, double Seconds, string? Mode, string? Why, CoveringTest[]? CoveringTests, int? CoveringCount, bool? Reached, string Member, int Line, string Hash, string? Tier);

sealed record CoveringTest(string Name, double Seconds, [property: JsonIgnore] string Class = "", [property: JsonIgnore] string Method = "");

sealed partial class MutantRun(string specPath)
{
    static readonly int MostSlots = Math.Clamp(Environment.ProcessorCount / 2, 4, 8);
    static readonly JsonSerializerOptions _specOptions = new(JsonSerializerDefaults.Web) { RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, AllowDuplicateProperties = false };
    static readonly JsonSerializerOptions _reportOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    // macOS file systems ignore case by default, as Windows does.
    static readonly StringComparer _pathComparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    // The dotnet that runs this script, so its children start even where dotnet isn't on the PATH.
    static readonly string _dotnet = DotnetHost();
    readonly ConcurrentDictionary<string, Result> _results = new();
    readonly ConcurrentDictionary<string, string> _cold = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> _originals = new(_pathComparer);
    readonly Dictionary<string, ((string Text, Encoding Encoding) Source, string Project)> _files = new(_pathComparer);
    string _root = "";
    string _rootWhy = "";
    string _out = "";
    string[] _exclude = [];
    string[] _slots = [];
    string _testAssembly = "";
    string? _runSettings;
    bool _mtp;
    string? _worker;
    string _runner = "";
    double _compileSeconds;
    bool _keepSwitched;
    int _workers;
    string _choices = "";

    public async Task<int> RunAsync()
    {
        var wall = Environment.TickCount64;
        var spec = ReadJson<Spec>(specPath);
        if (Array.FindIndex(spec.Mutants ?? [], m => m is null) is >= 0 and var empty) throw new RunException($"{specPath}: mutant {empty + 1} is null");
        if (Array.FindIndex(spec.Exclude ?? [], e => e is null) is >= 0 and var nullTest) throw new RunException($"{specPath}: test {nullTest + 1} in exclude is null");
        if (Array.FindIndex(spec.Members ?? [], m => m is null) is >= 0 and var nullMember) throw new RunException($"{specPath}: member {nullMember + 1} in members is null");
        if (Array.FindIndex(spec.Timing ?? [], t => t is null) is >= 0 and var nullTiming) throw new RunException($"{specPath}: test {nullTiming + 1} in timing is null");
        if (Array.FindIndex(spec.Files ?? [], f => f is null) is >= 0 and var nullFile) throw new RunException($"{specPath}: file {nullFile + 1} in files is null");
        (_root, _rootWhy) = RootOf(spec.TestProject);
        _out = Path.Combine(Path.GetDirectoryName(specPath)!, Path.GetFileNameWithoutExtension(specPath) + "-run");
        using var specLock = OpenLock(_out + ".lock", $"another run of {Path.GetFileName(specPath)} is going");
        string[] files = [];
        ToolRun? listing = null;
        if (spec.Files is { } named) (spec, files, listing) = await ListCandidatesAsync(spec, named);
        var all = Resolve(spec);
        if (all.Length == 0) throw new RunException($"{specPath} has no mutants{(spec.Files is not null ? ", and its files have no candidates" : spec.Members is { Length: > 0 } ? ", and its members have no candidates" : "")}");
        _exclude = spec.Exclude ?? [];
        _timing = spec.Timing ?? [];
        var filter = spec.Filter;
        var rerunFilter = spec.RerunFilter;
        var rerunScope = filter is not null && filter != rerunFilter;
        foreach (var picks in new[] { filter, rerunFilter })
        {
            if (picks is not null) TestFilter.Parse(picks);
        }

        // The spec is checked before the last run's results are deleted, so a typo doesn't cost them.
        var testProject = ResolveProject(Path.GetFullPath(Path.Combine(_root, Portable(spec.TestProject))));
        var edits = all.SelectMany(m => Prepare(m, testProject)).ToArray();
        // Ids name folders, which ignore case on Windows and macOS.
        var duplicates = edits.CountBy(e => e.Spec.Id, StringComparer.OrdinalIgnoreCase).Where(c => c.Value > 1).Select(c => c.Key).ToArray();
        if (duplicates.Length > 0) throw new RunException($"duplicate mutant ids, ignoring case: {string.Join(", ", duplicates)}");
        var fingerprints = Fingerprints(spec, testProject, edits);
        _lastKills = LastKills(edits, fingerprints);
        if (Directory.Exists(_out)) Directory.Delete(_out, recursive: true);
        Directory.CreateDirectory(_out);
        if (listing is not null) File.WriteAllText(listing.Log, listing.Text);
        var workerBuild = BuildWorkerAsync();

        // A test project with one target framework, or one the spec names, gives its output folder in the same query.
        var evaluated = await PropertiesAsync("test.output", testProject, spec.Framework, "TargetFramework", "TargetFrameworks", "TargetDir");
        var frameworks = Frameworks(evaluated);
        if (frameworks.Length == 0) throw new RunException($"couldn't read the target framework of {testProject}");
        var framework = spec.Framework ?? Array.Find(frameworks, IsNet8) ?? frameworks[0];
        if (!IsNet8(framework)) throw new RunException($"the tests target {string.Join(" and ", spec.Framework is null ? frameworks : [framework])}, and the runs need .NET 8 or later");
        var targetDir = evaluated["TargetFramework"] == framework ? evaluated["TargetDir"] : (await PropertiesAsync($"test.output.{framework}", testProject, framework, "TargetDir"))["TargetDir"];
        var testDirectory = Path.TrimEndingDirectorySeparator(targetDir);
        if (testDirectory.Length == 0) throw new RunException($"couldn't read the output folder of {testProject}");
        // Locked before the build, so two runs for this test output don't build it at once, but runs for another framework or test project can.
        Directory.CreateDirectory(Path.GetDirectoryName(testDirectory)!);
        using var outputLock = OpenLock(testDirectory + ".mutants.lock", $"another run is using {testDirectory}");
        Console.WriteLine($"Building {Path.GetFileName(testProject)} for {framework}.");
        var build = await RunToolAsync("baseline+build", _dotnet, ["build", testProject, "-c", "Release", "-f", framework, "-v:q", "-nologo", "-tl:off"], _root, 1800);
        if (build.ExitCode != 0) throw new RunException($"the test project doesn't build: {FirstError(build.Text) ?? $"see {build.Log}"}");
        var propertiesQuery = PropertiesAsync("test", testProject, framework, "TargetFileName", "RunSettingsFilePath", "IsTestingPlatformApplication");
        var libraryQueries = edits.Select(e => e.Project).ToHashSet(_pathComparer).Select(project => LibraryAsync(project, framework, testDirectory)).ToArray();
        var properties = await propertiesQuery;
        if (properties["TargetFileName"].Length == 0) throw new RunException($"couldn't read the assembly name of {testProject}");
        _testAssembly = properties["TargetFileName"];
        _runSettings = properties["RunSettingsFilePath"] is { Length: > 0 } runSettings ? Path.GetFullPath(runSettings, Path.GetDirectoryName(testProject)!) : null;
        _mtp = properties["IsTestingPlatformApplication"].Equals("true", StringComparison.OrdinalIgnoreCase);
        (_worker, var workerError) = await workerBuild;
        if (_worker is null) throw new RunException(workerError!);

        var libraries = (await Task.WhenAll(libraryQueries)).ToDictionary(l => l.Project, _pathComparer);
        var sources = libraries.Values.SelectMany(l => l.SourceIndexes.Keys).ToHashSet(_pathComparer).ToDictionary(s => s, File.GetLastWriteTimeUtc, _pathComparer);
        // Roslyn loads from the compiler that builds the libraries, so that it reads each language version as csc does.
        SdkRoslyn.UseCompiler(libraries[edits[0].Project].Compiler);
        var given = edits.Length;
        (edits, fingerprints, _places, _verdictNotes) = Unjudged(edits, fingerprints, Analysis.Places(edits, Array.ConvertAll(edits, e => libraries[e.Project]), _pathComparer));
        if (edits.Length == 0)
        {
            File.WriteAllText(Path.Combine(_out, "results.json"), "[]");
            Console.WriteLine($"{(given == 1 ? "The mutant has a verdict that keeps it" : $"All {given} mutants have verdicts that keep them")} out of the run while {(given == 1 ? "it and its member stay" : "they and their members stay")} the same, so none ran.");
            return 0;
        }
        var mutants = new Mutant[edits.Length];

        DeleteSlots(testDirectory);
        _slots = new string[Math.Min(MostSlots, mutants.Length)];
        TestOutcome baseline;
        Task<WarmPlan>? switching = null;
        try
        {
            // The copies are written in the try, so that the finally deletes them when a mutant fails.
            var libraryOf = Array.ConvertAll(edits, e => libraries[e.Project]);
            var mutatedTexts = Array.ConvertAll(edits, e => string.Concat(e.Text.AsSpan(0, e.Index), e.Replacement, e.Text.AsSpan(e.Index + e.Length)));
            var warnings = Analysis.Risks(edits, mutatedTexts, libraryOf, _pathComparer);
            for (var k = 0; k < edits.Length; k++)
            {
                var edit = edits[k];
                var library = libraryOf[k];
                if (!library.SourceIndexes.TryGetValue(edit.File, out var index)) throw new RunException($"mutant {edit.Spec.Id}: {Path.GetRelativePath(_root, edit.File)} isn't compiled into {Path.GetFileName(edit.Project)}");
                var source = Path.Combine(_out, "mutants", edit.Spec.Id, Path.GetFileName(edit.File));
                Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                File.WriteAllText(source, mutatedTexts[k], edit.Encoding);
                mutants[k] = new Mutant(edit.Spec, library, index, source, warnings[k]);
                if (warnings[k] is { } warning) Console.WriteLine($"warning: mutant {edit.Spec.Id} {warning}");
            }

            for (var k = 0; k < _slots.Length; k++) _slots[k] = $"{testDirectory}.mutant{k + 1}";
            Parallel.ForEach(_slots, slot => CopyDirectory(testDirectory, slot));
            ReadRunSettings(testDirectory);
            _noHeapLimit = NoHeapLimit(testDirectory);
            _dynamicCode = DynamicCodeConfig(testDirectory);
            // The baseline runs with the libraries compiled the way the mutants will be. The switched build reads the source generators'
            // output from this build, so that no generator runs in this process.
            foreach (var library in libraries.Values)
            {
                var start = Environment.TickCount64;
                var name = Path.GetFileNameWithoutExtension(library.Project);
                var (assembly, error) = await CompileAsync($"original+{name}", library, [], ["/generatedfilesout:" + Quote(Directory.CreateDirectory(Path.Combine(_out, "generated", name)).FullName)]);
                _compileSeconds = Math.Max(_compileSeconds, SecondsSince(start));
                if (assembly is null) throw new RunException($"{Path.GetFileName(library.Project)} doesn't compile unchanged from its csc arguments: {error}");
                _originals.Add(library.Project, assembly);
                foreach (var slot in _slots) CopyAssembly(assembly, slot);
            }
            switching = Task.Run(() => SwitchAsync(edits, mutants));
            await ListTestsAsync(filter, rerunScope ? rerunFilter : null);
            var (baselines, failed) = await BaselineAsync("baseline", filter, "mutants");
            var first = failed ?? baselines[0];
            if (first.Status == "TIMEOUT") throw new RunException($"the tests didn't finish in 30 minutes{(first.Hung is { } hung ? $": {hung} didn't end" : "")}, see {first.Log}");
            if (RanNoTests(first)) throw new RunException($"the baseline ran no tests{(filter is null ? "" : " with the filter")}, see {first.Log}");
            if (failed is not null)
            {
                // In a copy, so that the worker doesn't go in the project's own output.
                var copy = testDirectory + ".mutant-own";
                CopyDirectory(testDirectory, copy);
                var own = await TestsAsync("baseline+own-output", copy, filter, 1800);
                TryDeleteDirectory(copy);
                throw new RunException(own.Status == "PASSED"
                    ? $"the tests pass in the test project's own output but not with the libraries compiled from their csc arguments ({failed.Status}{Names(failed.Failed, ": ")}), see {failed.Log}"
                    : $"the tests don't pass without a mutant ({own.Status}{Names(own.Failed, ": ")}), see {own.Log}. List a test that fails on purpose in exclude.");
            }
            baseline = baselines[0];
            // The rerun's baseline runs beside the filter's mutants only when the filter's tests passed side by side.
            if (rerunScope && _slots.Length > 1) _scopeOnce = new(() => Task.Run(() => ScopeOnceAsync(testDirectory, rerunFilter)));
            var timeout = TimeoutFor(baselines);
            var plan = await switching;
            switching = null;
            foreach (var warning in plan.Warnings) Console.WriteLine($"warning: {warning}");
            var warm = new List<Mutant>();
            for (var k = 0; k < mutants.Length; k++)
            {
                var id = mutants[k].Spec.Id;
                if (plan.NoCompile[k] is { } error) _results[id] = new Result("NO_COMPILE", error, [], 0);
                else if (plan.Numbers[k] > 0)
                {
                    warm.Add(mutants[k] = mutants[k] with { Number = plan.Numbers[k] });
                    if (plan.Once[k] is { } once) _once.Add(plan.Numbers[k], once);
                }
                else _cold[id] = plan.Cold[k]!;
            }
            if (warm.Count > 0) await WarmAsync([.. warm], plan, baseline, null, filter is null ? "the test project" : "the filter", timeout);
            var cold = KeepLastKills(Array.FindAll(mutants, m => !_results.ContainsKey(m.Spec.Id)), baseline);
            if (cold.Length > 0)
            {
                // Each mutant also compiles, about as long as the unchanged library did, and copies its assembly in and out.
                // The line says "cold" also when each mutant is cold, since the skill tells the agent to look for it.
                Console.WriteLine($"Testing {Plural(cold.Length, "mutant")} cold, {AtATime(cold.Length)}, against {Plural(baseline.Total, "test")} that passed in {baseline.Seconds:0.0} s: {About(cold.Length, baseline.Seconds + _compileSeconds + 0.5, ColdAtOnce(cold.Length))}.");
                await TestMutantsAsync(cold, "", filter, timeout);
            }

            var survivors = Array.FindAll(mutants, m => _results.TryGetValue(m.Spec.Id, out var r) && r.Status is "SURVIVED" or "NO_COVERAGE");
            if (rerunScope && survivors.Length > 0)
            {
                var warmSurvivors = Array.FindAll(survivors, m => m.Number > 0 && !_cold.ContainsKey(m.Spec.Id));
                const string otherwise = "the survivors weren't rerun";
                TestOutcome[]? scope;
                var once = warmSurvivors.Length > 0 && _scopeOnce is not null ? await _scopeOnce.Value : null;
                if (once is not null && (once.Status is "PASSED" or "TIMEOUT" || RanNoTests(once))) scope = Usable([once], once.Status == "PASSED" ? null : once, rerunFilter, otherwise);
                else
                {
                    // The one run can fail from a clash with the filter's mutants beside it, so the baseline runs again in every slot at once.
                    // A warm survivor that went cold can have started the one run, which then only shares the machine.
                    await StopScopeOnceAsync();
                    KeepSlots(Math.Min(survivors.Length, _slots.Length));
                    scope = await ScopeBaselineAsync(rerunFilter, "survivors", otherwise);
                    _scopeInSlots = true;
                    if (once is { Status: not "ERROR" } && scope is not null)
                        Console.WriteLine($"warning: {(once.Failed.Length > 0 ? Names(once.Failed, "") : $"the rerun's tests ({once.Status})")} failed in the rerun's baseline beside the filter's mutants, but passed when it ran again (see {once.Log}). A test outside the filter can clash with the filter's tests, such as on a fixed port, so a kill of the filter can be false.");
                }
                if (scope is not null)
                {
                    var tests = ScopeTests(rerunFilter, scope);
                    if (warmSurvivors.Length > 0)
                    {
                        Console.WriteLine($"Rerunning {Plural(survivors.Length, "survivor")} against {tests}.");
                        await WarmAsync(warmSurvivors, plan, baseline, scope, rerunFilter is null ? "the test project" : "the rerun filter", timeout);
                    }
                    // The cold survivors, and the warm ones that the warm rerun couldn't settle.
                    var coldSurvivors = Array.FindAll(survivors, m => _cold.ContainsKey(m.Spec.Id));
                    if (coldSurvivors.Length > 0)
                    {
                        KeepSlots(Math.Min(coldSurvivors.Length, _slots.Length));
                        // The cold runs share the machine, so their baseline runs in every slot at once, which shows tests that clash.
                        if (!_scopeInSlots) scope = await ScopeBaselineAsync(rerunFilter, "cold survivors", "the cold survivors weren't rerun");
                        if (scope is not null)
                        {
                            Console.WriteLine($"{(warmSurvivors.Length > 0 ? $"Testing {Plural(coldSurvivors.Length, "survivor")} cold" : $"Rerunning {Plural(coldSurvivors.Length, "survivor")}")} against {tests}, {AtATime(coldSurvivors.Length)}: {About(coldSurvivors.Length, scope[0].Seconds + 0.5, ColdAtOnce(coldSurvivors.Length))}.");
                            await TestMutantsAsync(coldSurvivors, "+all", rerunFilter, TimeoutFor(scope));
                            foreach (var survivor in coldSurvivors)
                            {
                                var result = _results[survivor.Spec.Id];
                                if (result.Status != "SURVIVED") _results[survivor.Spec.Id] = result with { Detail = result.Detail + ", outside the filter" };
                            }
                        }
                    }
                    var killed = survivors.Count(m => _results[m.Spec.Id].Status is "KILLED" or "CRASHED");
                    _choices += $" {Plural(survivors.Length, "survivor")} rerun against {tests}: {killed} killed there.";
                }
            }

            // The filter's tests run longer, not the rerun's, so that a property elsewhere that fails with more iterations can't stop the rule.
            var coldLeft = Array.FindAll(mutants, m => _cold.ContainsKey(m.Spec.Id) && _results.TryGetValue(m.Spec.Id, out var r) && r.Status == "SURVIVED");
            await LongerColdAsync(coldLeft, filter, baselines);
        }
        finally
        {
            // A baseline that fails leaves the switched builds running, and a rerun that no survivor needed leaves its baseline running.
            if (switching is not null) await Settle(switching);
            await StopScopeOnceAsync();
            DeleteSlots(testDirectory);
            TryDeleteDirectory(Path.Combine(_out, "compiled"));
            TryDeleteDirectory(Path.Combine(_out, "mutants"));
            TryDeleteDirectory(Path.Combine(_out, "generated"));
            // The switched sources of a library whose switched build failed stay, to show what the rewrite made.
            if (!_keepSwitched) TryDeleteDirectory(Path.Combine(_out, "switched"));
        }

        var changed = sources.Where(s => File.GetLastWriteTimeUtc(s.Key) != s.Value).Select(s => Path.GetRelativePath(_root, s.Key)).ToArray();
        if (changed.Length > 0) Console.WriteLine($"warning: {string.Join(", ", changed)} changed during the run, so the results may not match the code now");
        var results = Array.ConvertAll(mutants, m => (Mutant: m, Result: Expected(m.Spec, Reported(m.Spec.Id))));
        var report = new ReportEntry[results.Length];
        for (var k = 0; k < results.Length; k++)
        {
            var (mutant, result) = results[k];
            var id = mutant.Spec.Id;
            var covered = _coveringTests.TryGetValue(id, out var covering);
            report[k] = new ReportEntry(id, result.Status, result.Detail, mutant.Spec.Bug, mutant.Spec.Expect, mutant.Warning, result.FailedTests, Math.Round(result.Seconds, 1),
                Mode(id, result.Status), _cold.GetValueOrDefault(id) ?? _fresh.GetValueOrDefault(id), covered ? covering.Tests : null, covered ? covering.Count : null, result.Reached,
                _places[k].Member, _places[k].Line, _places[k].Hash, mutant.Spec.Rest ? "rest" : null);
        }
        File.WriteAllText(Path.Combine(_out, "results.json"), JsonSerializer.Serialize(report, _reportOptions));
        WriteKills(mutants, fingerprints);
        var tallies = Tallies(results, edits, byHand: spec.Candidates is not null);
        // Each spec has a sweep file of its own, so that a spec that settles a survivor doesn't write over the sweep's counts.
        var sweep = Path.ChangeExtension(specPath, ".sweep.md");
        if (spec.Files is not null && !File.Exists(sweep))
        {
            // With a rerun, the coverage takes the rerun's tests, since the bands count them: each survivor and NO_COVERAGE mutant runs against them.
            var coverageFilter = rerunScope ? rerunFilter : filter;
            Console.WriteLine($"Collecting coverage of {(coverageFilter is null ? "the test project" : coverageFilter == filter ? "the filter's tests" : "the rerun filter's tests")} for the sweep table.");
            if (await StartSweepAsync(sweep, files, testProject, framework, testDirectory, coverageFilter) is { } why) Console.WriteLine($"warning: there's no sweep table, since {why}");
            else _choices += $" The sweep table is in {sweep}, and each member's lines not run and callers in {Path.GetFileName(Path.ChangeExtension(specPath, ".uncovered.txt"))} beside it.";
        }
        string[] noCandidates = [], noRow = [], misaligned = [];
        if (File.Exists(sweep)) (noCandidates, noRow, misaligned) = FillSweepFile(sweep, tallies, spec.Files is not null && spec.Members is not { Length: > 0 } ? files : null);
        PrintFindings(results, edits, testDirectory);
        PrintBands(tallies, noCandidates, noRow, misaligned, Path.GetFileName(sweep));
        var counts = string.Join(", ", results.CountBy(r => r.Result.Status).Select(c => $"{c.Key} {c.Value}"));
        var excluded = _exclude.Length > 0 ? $" ({string.Join(", ", _exclude)} left out)" : "";
        var settings = string.Concat(Array.ConvertAll(CsCheckVariables(), v => ", " + v));
        Console.WriteLine($"Baseline: {Plural(baseline.Total, "test")} passed in {baseline.Seconds:0.0} s{excluded}. {counts}.{_choices} {Plural(mutants.Length, "mutant")} in {SecondsSince(wall):0} s, {Modes(mutants)}, {_runner}{settings}. Logs: {_out}");
        return 0;
    }

    // There can be cold mutants but no "at a time", when each cold kill came from the last run.
    string Modes(Mutant[] mutants)
    {
        var cold = Array.FindAll(mutants, m => _cold.ContainsKey(m.Spec.Id));
        var switched = Array.FindAll(mutants, m => _results.TryGetValue(m.Spec.Id, out var r) && Mode(m.Spec.Id, r.Status) is "warm" or "fresh");
        var fresh = switched.Count(m => _fresh.ContainsKey(m.Spec.Id));
        var atATime = _atOnce == 0 ? null : $"{_atOnce} at a time{(_atOnceForMemory ? ", as many as the memory had room for" : "")}";
        if (switched.Length == 0 && cold.Length == 0) return "none ran";
        var reasons = string.Join(", ", cold.CountBy(m => Short(_cold[m.Spec.Id])).OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Value} {c.Key}"));
        if (switched.Length == 0) return Joined(atATime, $"all cold ({reasons})");
        var warmPart = Joined(switched.Length > fresh ? $"{switched.Length - fresh} warm in {Plural(_workers, "worker")}" : null, fresh > 0 ? $"{fresh} in a new worker each" : null);
        return cold.Length == 0 ? warmPart : Joined($"{warmPart}, {cold.Length} cold ({reasons})", atATime);

        static string Joined(params string?[] parts) => string.Join(", ", parts.OfType<string>());
        static string Short(string reason) => reason.IndexOf(": ", StringComparison.Ordinal) is > 0 and var colon ? reason[..colon] : reason;
    }

    string? Mode(string id, string status) =>
        _cold.ContainsKey(id) ? "cold" : status == "NO_COMPILE" ? null : _fresh.ContainsKey(id) ? "fresh" : "warm";

    [GeneratedRegex(@" \| LineNumber: \d+ \| BytePositionInLine: \d+\.$")]
    static partial Regex JsonPosition { get; }

    static T ReadJson<T>(string path) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), _specOptions) ?? throw new RunException($"{path} is empty"); }
        catch (JsonException e) { throw new RunException($"{path}{(e.LineNumber is { } line ? $" line {line + 1}" : "")}: {JsonPosition.Replace(e.Message, ".")}"); }
    }

    internal MutantSpec[] Resolve(Spec spec)
    {
        var candidates = new Dictionary<string, CandidateEntry>(StringComparer.OrdinalIgnoreCase);
        CandidateEntry[] listed = [];
        if (spec.Candidates is { } name)
        {
            var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(specPath)!, Portable(name)));
            if (!File.Exists(path)) throw new RunException($"{Path.GetFileName(specPath)} names a candidates file that isn't there: {path}");
            listed = Array.FindAll(ReadJson<CandidateFile>(path).Mutants, c => c is not null)!;
            foreach (var candidate in listed)
            {
                if (!candidates.TryAdd(candidate.Id, candidate)) throw new RunException($"{path} gives the mutant id {candidate.Id} twice, ignoring case: write the file again with candidates.cs");
            }
        }
        else if (spec.Members is { Length: > 0 }) throw new RunException($"{Path.GetFileName(specPath)} names members but no files, whose candidates they run: name the files that hold them in files");
        var entries = spec.Mutants ?? [];
        var given = new List<MutantSpec>(entries.Length);
        var judged = new List<Judged>();
        var byHash = new Dictionary<string, Judged>(StringComparer.Ordinal);
        foreach (var m in entries)
        {
            var verdict = m.Verdict is null ? null : Array.Find(_verdicts, v => v.Equals(m.Verdict.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new RunException($"mutant {m.Id}: its verdict \"{m.Verdict}\" isn't \"worth a test\", \"equivalent\" or \"not worth a test\"");
            var hash = m.Hash?.Trim().ToLowerInvariant();
            if (hash is not null && !(hash.Length == 8 && hash.All(char.IsAsciiHexDigit))) throw new RunException($"mutant {m.Id}: its hash \"{m.Hash}\" isn't the 8 hex digits that its card gives");
            if (KeepsOut(verdict) && hash is null) throw new RunException($"mutant {m.Id}: its verdict \"{verdict}\" needs the hash from its card, so that the verdict holds only while the mutant and its member stay the same");
            var written = m.File is not null || m.Find is not null || m.Replace is not null;
            var candidate = written ? null : candidates.GetValueOrDefault(m.Id);
            if (verdict is not null || hash is not null)
            {
                var judgement = new Judged(m.Id, verdict, hash, IsMutant: written || candidate is not null, m.Bug, m.Expect);
                judged.Add(judgement);
                if (hash is not null && !byHash.TryAdd(hash, judgement) && byHash[hash].Verdict != verdict)
                    throw new RunException($"mutants {byHash[hash].Id} and {m.Id} have the same hash, {hash}, so they are the same mutant, but their verdicts differ: keep the one that holds");
            }
            if (!written && candidate is null)
            {
                if (verdict is not null || hash is not null) continue;
                throw new RunException(spec.Candidates is null ? $"mutant {m.Id} needs a bug, a file, a find and a replace"
                    : $"mutant {m.Id} isn't in {spec.Candidates}, whose ids change when candidates.cs lists the files again: give the hash from its card, or a bug, a file, a find and a replace");
            }
            var (file, find, replace) = candidate is null ? (m.File, m.Find, m.Replace) : (candidate.File, candidate.Find, candidate.Replace);
            if ((m.Bug ?? candidate?.Bug) is not { } bug || file is null || find is null || replace is null) throw new RunException($"mutant {m.Id} needs a bug, a file, a find and a replace");
            if (m.EverySite && !written) throw new RunException($"mutant {m.Id}: everySite is for a mutant the spec writes out, since a candidate's find occurs once");
            // Unjudged gives the entry's bug and expect to the mutant of its hash, since the ids can change.
            var byCard = candidate is not null && hash is not null;
            given.Add(new MutantSpec(m.Id, byCard ? candidate!.Bug : bug, file, find, replace, byCard ? null : m.Expect, verdict, hash, Listed: candidate is not null, Rest: candidate is not null && IsRest(candidate), EverySite: m.EverySite));
        }
        _judged = [.. judged];
        var members = spec.Members is { Length: > 0 } named ? named : null;
        if (members is null && spec.Files is null) return [.. given];
        if (members is not null)
        {
            if (Array.Find(listed, c => c.Type is null || c.Member is null) is { } old)
                throw new RunException($"{spec.Candidates} doesn't give the member of each candidate, such as {old.Id}, which the spec's members need: write it again with candidates.cs");
            foreach (var member in members)
            {
                if (!Array.Exists(listed, c => NamesMember(member, c.Type!, c.Member!))) Console.WriteLine($"warning: no candidate of {spec.Candidates} is in a member named {member}, so it adds no mutants");
            }
        }
        var inSpec = given.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = Array.FindAll(listed, c => !inSpec.Contains(c.Id) && (members is null || Array.Exists(members, member => NamesMember(member, c.Type!, c.Member!))));
        return [.. given, .. Array.ConvertAll(added, c => new MutantSpec(c.Id, c.Bug, c.File, c.Find, c.Replace, Listed: true, Rest: IsRest(c)))];
    }

    static bool IsRest(CandidateEntry candidate) => candidate.Tier switch
    {
        null => false,
        "rest" => true,
        var tier => throw new RunException($"candidate {candidate.Id} has the tier \"{tier}\", where only \"rest\" or none is a tier: write the candidates file again with candidates.cs"),
    };

    // Coverlet writes a '/' before a nested type's name, and reflection writes a '+'.
    internal static bool NamesMember(string name, string fullType, string member)
    {
        name = name.Trim().Replace('/', '.').Replace('+', '.');
        var dot = name.LastIndexOf('.');
        if (!name.AsSpan(dot + 1).Equals(member, StringComparison.OrdinalIgnoreCase)) return false;
        if (dot < 0) return true;
        var type = name.AsSpan(0, dot);
        return fullType.AsSpan().EndsWith(type, StringComparison.OrdinalIgnoreCase) && (fullType.Length == type.Length || fullType[^(type.Length + 1)] == '.');
    }

    Result Expected(MutantSpec mutant, Result result) => mutant.Expect is not { } expect ? result : result.Status switch
    {
        "SURVIVED" or "NO_COVERAGE" => result with { Detail = $"{result.Detail} (expected {expect} to kill it)" },
        "KILLED" when !NamesExpected(mutant, result.FailedTests) => result with { Detail = $"{result.Detail}, not {expect} as expected" },
        _ => result,
    };

    bool NamesExpected(MutantSpec mutant, string[] failedTests) => mutant.Expect is not { } expect || Array.Exists(failedTests, test => Named(test, SplitNames(expect)));

    static string About(int count, double secondsEach, int atATime)
    {
        var seconds = Math.Ceiling(count / (double)atATime) * secondsEach;
        return seconds < 90 ? $"about {seconds:0} s" : $"about {seconds / 60:0} min";
    }

    // Ids name files and folders, so none can be '..' or end in a dot, which Windows drops, or have the '+' the run's own names have.
    [GeneratedRegex(@"^\w([\w.-]*\w)?\z")]
    static partial Regex ValidId { get; }

    Edit[] Prepare(MutantSpec mutant, string testProject)
    {
        var id = mutant.Id;
        if (!ValidId.IsMatch(id)) throw new RunException($"mutant id '{id}' must be letters, digits, '.', '-' or '_', and start and end with a letter, digit or '_'");
        var file = Path.GetFullPath(Path.Combine(_root, Portable(mutant.File)));
        if (!File.Exists(file)) throw new RunException($"mutant {id}: there's no {mutant.File}{(Path.IsPathFullyQualified(Portable(mutant.File)) ? "" : $" in {_root}, {_rootWhy}")}");
        if (!_files.TryGetValue(file, out var read)) _files.Add(file, read = (ReadSource(file), FindProject(file)));
        var ((text, encoding), project) = read;
        if (mutant.Find.Length == 0) throw new RunException($"mutant {id} has an empty find");
        if (encoding.CodePage == Encoding.Latin1.CodePage && !Ascii.IsValid(mutant.Find + mutant.Replace)) throw new RunException($"mutant {id}: {mutant.File} isn't UTF-8, so its find and replace must be ASCII");
        if (_pathComparer.Equals(project, testProject)) throw new RunException($"mutant {id} is in the test project; mutate a library it references");
        var found = Sites(text, mutant.Find);
        if (mutant.EverySite)
        {
            if (found.Length == 0) throw new RunException($"mutant {id}: the find text occurs 0 times in {mutant.File}");
            var edits = new Edit[found.Length];
            for (var n = 0; n < edits.Length; n++) edits[n] = At(mutant with { Id = $"{id}.{n + 1}", EverySite = false, SiteOf = id }, found[n]);
            return edits;
        }
        if (found.Length != 1 && mutant.Listed)
            throw new RunException($"mutant {id}: the find text of the candidate occurs {found.Length} times in {mutant.File}, so the file changed after candidates.cs listed it: write the candidates file again");
        if (found.Length != 1)
            throw new RunException($"mutant {id}: the find text occurs {found.Length} times in {mutant.File}" + (found.Length > 1 ? $", on lines {string.Join(", ", found.Select(m => text.AsSpan(0, m.Index).Count('\n') + 1).ToHashSet())}: add surrounding text to make it unique, or give the mutant \"everySite\": true" : ""));
        return [At(mutant, found[0])];

        Edit At(MutantSpec site, (int Index, int Length) match)
        {
            var find = text.Substring(match.Index, match.Length);
            var newline = find.Contains("\r\n", StringComparison.Ordinal) || !find.Contains('\n') && text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var replace = site.Replace.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal);
            if (find == replace) throw new RunException($"mutant {site.Id}: find and replace are the same");
            // The risk check looks at what the edit changes, not the context around it that makes the find unique.
            var prefix = find.AsSpan().CommonPrefixLength(replace);
            var suffix = 0;
            while (suffix < find.Length - prefix && suffix < replace.Length - prefix && find[^(suffix + 1)] == replace[^(suffix + 1)]) suffix++;
            return new Edit(site, file, project, text, replace[prefix..^suffix], match.Index + prefix, find.Length - prefix - suffix, encoding);
        }
    }

    // A \n that starts the find mustn't also match at a CRLF's \n, which would count it twice.
    internal static (int Index, int Length)[] Sites(string text, string find)
    {
        var parts = find.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var pattern = new Regex((parts[0].Length == 0 ? @"(?<!\r)" : "") + string.Join(@"\r?\n", parts.Select(Regex.Escape)));
        var found = new List<(int, int)>();
        for (var match = pattern.Match(text); match.Success; match = pattern.Match(text, match.Index + 1)) found.Add((match.Index, match.Length));
        return [.. found];
    }

    // A file that isn't UTF-8 is read and written back byte for byte as Latin-1, so the copy compiles in the same code page as the original.
    internal static (string Text, Encoding Encoding) ReadSource(string file)
    {
        using var reader = new StreamReader(file, new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
        try { return (reader.ReadToEnd(), reader.CurrentEncoding); }
        catch (DecoderFallbackException) { return (Encoding.Latin1.GetString(File.ReadAllBytes(file)), Encoding.Latin1); }
    }

    static string? WorkerSource() => Beside("worker.cs");

    // The worker targets .NET 8, the oldest .NET that it runs on.
    [GeneratedRegex(@"^net(\d+)\.\d")]
    static partial Regex NetVersion { get; }

    static bool IsNet8(string framework) => NetVersion.Match(framework) is { Success: true } net && int.Parse(net.Groups[1].ValueSpan, CultureInfo.InvariantCulture) >= 8;

    static string[] Frameworks(Dictionary<string, string> properties) =>
        properties["TargetFramework"] is { Length: > 0 } framework ? [framework] : properties["TargetFrameworks"].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [GeneratedRegex(@"^/(out|pdb|refout|doc|errorlog|generatedfilesout):|^/warnaserror\+?(:|$)")]
    static partial Regex DroppedArgument { get; }

    async Task<Library> LibraryAsync(string project, string testFramework, string testDirectory)
    {
        var name = Path.GetFileNameWithoutExtension(project);
        var frameworks = Frameworks(await PropertiesAsync($"{name}.frameworks", project, null, "TargetFramework", "TargetFrameworks"));
        var framework = frameworks.Length == 1 ? frameworks[0]
            : Array.Exists(frameworks, f => f == testFramework) ? testFramework
            : await FrameworkCopiedAsync(name, project, frameworks, testDirectory)
                ?? throw new RunException($"couldn't tell which of {name}'s target frameworks ({string.Join(", ", frameworks)}) the test project uses: none of their builds matches the copy in its output");
        var json = await MSBuildAsync($"{name}.csc", project, framework, ["-t:Compile", "-p:BuildProjectReferences=false", "-p:SkipCompilerExecution=true", "-p:ProvideCommandLineArgs=true", "-p:NonExistentFile=__NonExistentFile__", "-getItem:CscCommandLineArgs", "-getProperty:TargetPath", "-getProperty:RoslynTargetsPath"]);
        var targetPath = json["Properties"]?["TargetPath"]?.GetValue<string>() ?? "";
        if (!File.Exists(Path.Combine(testDirectory, Path.GetFileName(targetPath)))) throw new RunException($"the test project doesn't reference {name}");
        var compiler = Path.GetFullPath(Path.Combine(json["Properties"]?["RoslynTargetsPath"]?.GetValue<string>() ?? "", "bincore", "csc.dll"));
        if (!File.Exists(compiler)) throw new RunException($"there's no compiler at {compiler}");
        if (json["Items"]?["CscCommandLineArgs"] is not JsonArray items || items.Count == 0) throw new RunException($"MSBuild gave no csc arguments for {name}");

        var directory = Path.GetDirectoryName(project)!;
        var kept = new List<string>(items.Count + 1);
        var sourceIndexes = new Dictionary<string, int>(_pathComparer);
        foreach (var item in items)
        {
            var argument = item?["Identity"]?.GetValue<string>() ?? "";
            // Outputs other than the assembly would land in the user's obj folder, and warnings as errors would stop a mutant that drops a null check.
            if (argument.Length == 0 || argument == "/noconfig" || DroppedArgument.IsMatch(argument)) continue;
            // csc compiles a file that its arguments give twice only once (CS2002), so the arguments keep the file's first place only.
            if (IsSource(argument) && !sourceIndexes.TryAdd(Path.GetFullPath(Path.Combine(directory, argument.Trim('"'))), kept.Count)) continue;
            kept.Add(argument);
        }
        kept.Add("/skipanalyzers+");
        return new Library(project, directory, compiler, Path.GetFileName(targetPath), [.. kept], sourceIndexes);
    }

    // csc's switches start with '/' or '-', but on Linux and macOS so does an absolute path, such as a linked or generated file.
    static bool IsSource(string argument) => argument[0] is not ('/' or '-' or '@')
        || (argument[0] == '/' && !OperatingSystem.IsWindows() && argument.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && File.Exists(argument));

    // The test project gets the library's build nearest its own framework, so the build that matches the copy in the test output is that one.
    async Task<string?> FrameworkCopiedAsync(string name, string project, string[] frameworks, string testDirectory)
    {
        foreach (var framework in frameworks)
        {
            var targetPath = (await PropertiesAsync($"{name}.{framework}", project, framework, "TargetPath"))["TargetPath"];
            var copy = Path.Combine(testDirectory, Path.GetFileName(targetPath));
            if (File.Exists(targetPath) && File.Exists(copy) && File.ReadAllBytes(targetPath).AsSpan().SequenceEqual(File.ReadAllBytes(copy))) return framework;
        }
        return null;
    }

    async Task<(string? Assembly, string? Error)> CompileAsync(string name, Library library, (int Index, string Path)[] replaced, string[] extra)
    {
        var directory = Path.Combine(_out, "compiled", name);
        Directory.CreateDirectory(directory);
        var assembly = Path.Combine(directory, library.AssemblyFileName);
        string[] lines = [.. library.Arguments, .. extra, "/out:" + Quote(assembly)];
        foreach (var (index, path) in replaced) lines[index] = Quote(path);
        var responseFile = Path.Combine(directory, "csc.rsp");
        await File.WriteAllLinesAsync(responseFile, lines);
        var run = await RunToolAsync($"{name}.build", _dotnet, ["exec", library.Compiler, "/noconfig", "/shared", "/nologo", "@" + responseFile], library.Directory, 600);
        if (run.ExitCode == 0) return (assembly, null);
        return (null, run.ExitCode is null ? "the compiler took over 600 s" : FirstError(run.Text) ?? $"see {run.Log}");
    }

    // The retries run side by side, since an endless loop gives most TIMEOUTs, and one at a time each costs twice the time limit.
    async Task TestMutantsAsync(Mutant[] batch, string suffix, string? filter, int timeout)
    {
        var progress = new Progress(batch.Length);
        await InSlotsAsync(batch, (mutant, slot) => TestColdAsync(mutant, suffix, slot, filter, timeout, progress));
        var timedOut = Array.FindAll(batch, m => _results[m.Spec.Id].Status == "TIMEOUT");
        if (timedOut.Length == 0) return;
        Console.WriteLine($"Testing {Plural(timedOut.Length, "TIMEOUT")} again, {AtATime(timedOut.Length)}, with {2 * timeout} s each.");
        var retries = new Progress(timedOut.Length);
        await InSlotsAsync(timedOut, (mutant, slot) => TestColdAsync(mutant, suffix + "+again", slot, filter, 2 * timeout, retries));
        foreach (var mutant in timedOut)
        {
            if (_results[mutant.Spec.Id] is { Status: "TIMEOUT" } again) _results[mutant.Spec.Id] = again with { Detail = $"no result in {timeout} s, nor in {2 * timeout} s when it ran again" };
        }
        _choices += $" {Plural(timedOut.Length, "TIMEOUT")} ran again with {2 * timeout} s: {timedOut.Count(m => _results[m.Spec.Id].Status == "TIMEOUT")} timed out again.";
    }

    // The compiled assembly of a survivor or a TIMEOUT stays for its rerun or its retry.
    async Task TestColdAsync(Mutant mutant, string suffix, string slot, string? filter, int timeout, Progress progress)
    {
        var start = Environment.TickCount64;
        var limit = _heapLimit;
        Result result;
        try
        {
            (result, var outcome) = await TestMutantAsync(mutant, suffix, slot, filter, timeout, HeapLimited());
            // Usually a mutant that allocates without end, but a test can also need more than the limit.
            if (limit > 0 && result.Status is "KILLED" or "CRASHED" && outcome is not null && OutOfHeap(outcome))
                result = result with { Detail = $"{result.Detail}{OutOfHeapNote}{limit >> 20} MB" };
        }
        catch (Exception e) { result = new Result("ERROR", e.Message, [], 0); }
        if (result.Status is not ("SURVIVED" or "TIMEOUT")) TryDeleteDirectory(Path.Combine(_out, "compiled", mutant.Spec.Id));
        var earlier = _results.TryGetValue(mutant.Spec.Id, out var previous) ? previous.Seconds : 0;
        _results[mutant.Spec.Id] = result with { Seconds = earlier + SecondsSince(start) };
        progress.Add(result.Status);
    }

    async Task<(Result Result, TestOutcome? Outcome)> TestMutantAsync(Mutant mutant, string suffix, string slot, string? filter, int timeout, Dictionary<string, string>? environment = null)
    {
        var compiled = Path.Combine(_out, "compiled", mutant.Spec.Id, mutant.Library.AssemblyFileName);
        var (assembly, error) = suffix.Length > 0 && File.Exists(compiled) ? (compiled, null) : await CompileAsync(mutant.Spec.Id, mutant.Library, [(mutant.SourceIndex, mutant.Source)], []);
        if (assembly is null) return (new("NO_COMPILE", error!, [], 0), null);
        CopyAssembly(assembly, slot);
        try
        {
            var outcome = await TestsAsync(mutant.Spec.Id + suffix, slot, filter, timeout, environment: environment);
            return (outcome.Status switch
            {
                "PASSED" => new("SURVIVED", mutant.Spec.Bug, [], 0),
                "KILLED" => new("KILLED", "by " + (outcome.Failed.Length > 0 ? Names(outcome.Failed, "") : OutsideTests(Array.Find(outcome.Messages ?? [], m => m.Test < 0).Message ?? "")), outcome.Failed, 0),
                // A test that failed before the stop is a kill, as in a warm run, which stops at the first failure.
                "TIMEOUT" when outcome.Failed.Length > 0 => new("KILLED", "by " + Names(outcome.Failed, ""), outcome.Failed, 0),
                "TIMEOUT" => new("TIMEOUT", $"no result in {timeout} s{(outcome.Hung is { } hung ? " from " + hung : "")}", [], 0),
                "CRASHED" => new("CRASHED", "the test host crashed", [], 0),
                _ => new("ERROR", $"see {outcome.Log}", [], 0),
            }, outcome);
        }
        finally
        {
            CopyAssembly(_originals[mutant.Library.Project], slot);
        }
    }

    // The baseline runs in every copy at once, so that tests that clash side by side fail here, not at a mutant.
    // In a warm run, the switched build compiles at the same time, so its memory counts too, which can only make the cold runs fewer.
    // The cold runs keep the limit that the baseline passed with, so that the limit can't fail a test that passed in it.
    async Task<(TestOutcome[] Baselines, TestOutcome? Failed)> BaselineAsync(string prefix, string? filter, string what)
    {
        _workerLimit = 0;
        // One copy gets the share of one of the most copies, so that a mutant that adds to a list without end takes no more than that.
        if (_slots.Length == 1)
        {
            var (one, room, each) = await AloneAsync(prefix + "+1", filter, what, MostSlots);
            (_coldRoom, _coldEach) = (room, each);
            return ([one], one.Status == "PASSED" ? null : one);
        }
        var runs = new Task<TestOutcome>[_slots.Length];
        using var memory = new MemorySampler();
        var shared = _heapLimit = _noHeapLimit ? 0 : HeapLimit(memory.Budget, runs.Length, _machineMemory);
        for (var k = 0; k < runs.Length; k++) runs[k] = TestsAsync($"{prefix}+{k + 1}", _slots[k], filter, 1800, environment: HeapLimited());
        var baselines = await Task.WhenAll(runs);
        (_coldRoom, _coldEach) = await memory.RoomAsync(runs.Length);
        var shareEach = _coldEach;
        var failed = Array.Find(baselines, b => b.Status != "PASSED");
        if (failed is null || failed.Status == "TIMEOUT") return (baselines, failed);
        // A run can fail when the others leave it no memory, and then no test needs to be left out.
        var outOfHeap = shared > 0 && Array.Exists(baselines, b => b.Status != "PASSED" && OutOfHeap(b));
        var clashed = baselines.SelectMany(b => Unexplained(b, shared > 0)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var keep = clashed.Length == 0 ? $". Each run had a heap limit of {shared >> 20} MB, its share of the memory, and ran out of it"
            : _coldRoom < runs.Length ? $". Each run took {_coldEach >> 20} MB, and the memory had room for {Plural(_coldRoom, "run")}, which can be why"
            : clashed.Length == 1 ? $". To keep {_slots.Length} at a time, list that test in the spec's exclude, unless it tests the mutated code" : $". To keep {_slots.Length} at a time, list those tests in the spec's exclude, unless they test the mutated code";
        // A run alone keeps the share, unless the share ran out of memory beside the others.
        var (alone, aloneRoom, aloneEach) = await AloneAsync(prefix + "+alone", filter, what, outOfHeap ? 1 : runs.Length);
        if (alone.Status != "PASSED") return (baselines, alone);
        _coldEach = aloneEach;
        // Never as many copies as ran out of memory.
        var copies = clashed.Length == 0 ? Math.Clamp(aloneRoom, 1, _slots.Length - 1) : 1;
        if (clashed.Length == 0 && Heavy(baselines) is { } heavy && heavy.Length * 20 <= alone.Total)
        {
            _heavyTests = [.. _heavyTests.Union(heavy).Order()];
            _coldRoom = copies;
            _workerLimit = WorkerLimit(shared, shareEach, _machineMemory);
            if (_heapLimit > 0) _heapLimit = HeapLimit(_heapLimit, copies, _machineMemory);
            var names = baselines.SelectMany(b => b.Failed).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            Console.WriteLine($"{Names(names, "")} ran out of memory at a heap limit of {shared >> 20} MB, the share of each of {_slots.Length} runs side by side, but passed alone, where the run took {aloneEach >> 20} MB. So the warm runs and the runs in a new worker leave {(heavy.Length == 1 ? "it" : "them")} out, a survivor whose code {(heavy.Length == 1 ? "it runs" : "they run")} runs cold, and the cold runs go {copies} at a time{(_heapLimit > 0 ? $", each with a heap limit of {_heapLimit >> 20} MB" : "")}.");
            return ([alone], null);
        }
        if (copies > 1)
        {
            _coldRoom = aloneRoom;
            if (_heapLimit > 0) _heapLimit = HeapLimit(_heapLimit, copies, _machineMemory);
            Console.WriteLine($"{(failed.Failed.Length > 0 ? Names(failed.Failed, "") : "The tests")} ran out of memory at a heap limit of {shared >> 20} MB, the share of each of {_slots.Length} runs side by side, but passed alone, where the run took {aloneEach >> 20} MB. So the {what} run {copies} at a time{(_heapLimit > 0 ? $", each with a heap limit of {_heapLimit >> 20} MB" : "")}.");
            KeepSlots(copies);
            return ([alone], null);
        }
        var which = clashed.Length > 0 ? Names(clashed, "") : failed.Failed.Length > 0 ? Names(failed.Failed, "") : $"the tests ({failed.Status})";
        var log = Array.Find(baselines, b => Unexplained(b, shared > 0).Any())?.Log ?? failed.Log;
        Console.WriteLine($"warning: {which} failed when {_slots.Length} runs shared the machine but passed alone (see {log}), so the {what} run one at a time{keep}");
        KeepSlots(1);
        return ([alone], null);
    }

    static IEnumerable<string> Unexplained(TestOutcome run, bool limited)
    {
        if (run.Status == "PASSED") return [];
        if (run is { Status: "KILLED", Messages: { } messages, List: { } list })
            return messages.Where(m => !limited || !OutOfHeap(m.Message)).Select(m => m.Test >= 0 ? list.Short[m.Test] : OutsideTests(m.Message));
        return limited && OutOfHeap(run) ? [] : [$"the tests ({run.Status})"];
    }

    // Unexplained found that each failure ran out of the heap, so these tests need more than a share of the memory.
    static int[]? Heavy(TestOutcome[] baselines)
    {
        var heavy = new SortedSet<int>();
        foreach (var run in baselines)
        {
            if (run.Status == "PASSED") continue;
            if (run is not { Status: "KILLED", Messages: { } messages } || Array.Exists(messages, m => m.Test < 0)) return null;
            foreach (var (test, _) in messages) heavy.Add(test);
        }
        return heavy.Count == 0 ? null : [.. heavy];
    }

    // The last try has no heap limit, as the tests have outside this tool. It leaves _heapLimit at the limit that the run passed with, or 0.
    async Task<(TestOutcome Run, int Room, long Each)> AloneAsync(string name, string? filter, string what, int shares)
    {
        var run = await RunAsync(name, shares);
        if (shares > 1 && OutOfLimit(run.Run)) run = await RunAsync(name + "+all", 1);
        if (!OutOfLimit(run.Run)) return run;
        var limit = _heapLimit;
        var unlimited = await RunAsync(name + "+no-limit", 0);
        if (unlimited.Run.Status == "PASSED")
            Console.WriteLine($"warning: the tests ran out of memory at a heap limit of {limit >> 20} MB, the largest that the free memory allowed, but passed with no limit (see {run.Run.Log}), so the {what} run with no heap limit");
        return unlimited;

        bool OutOfLimit(TestOutcome outcome) => _heapLimit > 0 && outcome.Status is not ("PASSED" or "TIMEOUT") && OutOfHeap(outcome);

        async Task<(TestOutcome Run, int Room, long Each)> RunAsync(string runName, int among)
        {
            using var memory = new MemorySampler();
            _heapLimit = _noHeapLimit || among == 0 ? 0 : HeapLimit(memory.Budget, among, _machineMemory);
            var outcome = await TestsAsync(runName, _slots[0], filter, 1800, environment: HeapLimited());
            var (room, each) = await memory.RoomAsync(1);
            return (outcome, room, each);
        }
    }

    // The runtime's text when the heap is full. An OutOfMemoryException that code makes has another text.
    const string OutOfHeapText = "Exception of type 'System.OutOfMemoryException' was thrown.";

    static bool OutOfHeap(string text) => text.Contains(OutOfHeapText, StringComparison.Ordinal);

    // Only some frameworks write a failure to the log, and a run that the runtime stopped has only its log.
    static bool OutOfHeap(TestOutcome run) => run.Messages is { } messages && Array.Exists(messages, m => OutOfHeap(m.Message)) || File.Exists(run.Log) && OutOfHeap(File.ReadAllText(run.Log));

    // The next run tests a kill with this note again, since the limit comes from the memory that was free.
    const string OutOfHeapNote = ", out of memory at the heap limit of ";

    async Task<TestOutcome[]?> ScopeBaselineAsync(string? rerunFilter, string what, string otherwise)
    {
        var (whole, failedWhole) = await BaselineAsync("baseline+all", rerunFilter, what);
        return Usable(whole, failedWhole, rerunFilter, otherwise);
    }

    static TestOutcome[]? Usable(TestOutcome[] whole, TestOutcome? failedWhole, string? rerunFilter, string otherwise)
    {
        var firstWhole = failedWhole ?? whole[0];
        if (RanNoTests(firstWhole))
            Console.WriteLine($"warning: the rerun's baseline ran no tests{(rerunFilter is null ? "" : " with the rerun filter")}, see {firstWhole.Log}, so {otherwise}.");
        else if (failedWhole is { Status: "TIMEOUT" })
            Console.WriteLine($"warning: the rerun's baseline didn't finish in 30 minutes, see {failedWhole.Log}, so {otherwise}. Narrow the rerun with rerunFilter, or make it the same as the filter to skip the rerun.");
        else if (failedWhole is not null)
            Console.WriteLine($"warning: {(rerunFilter is null ? "the whole test project" : "the rerun filter's tests")} failed without a mutant ({failedWhole.Status}{Names(failedWhole.Failed, ": ")}, see {failedWhole.Log}), so {otherwise}. List a test that fails on purpose in exclude.");
        else return whole;
        return null;
    }

    // In a copy, so that it can run while the filter's mutants go on in the slots.
    // Its tests run once, so the rerun's workers run their tests side by side first (SideBySideAsync), to show tests that clash.
    async Task<TestOutcome> ScopeOnceAsync(string testDirectory, string? rerunFilter)
    {
        var copy = testDirectory + ".mutant-scope";
        try
        {
            CopyDirectory(testDirectory, copy);
            foreach (var assembly in _originals.Values) CopyAssembly(assembly, copy);
            return await TestsAsync("baseline+scope", copy, rerunFilter, 1800, _scopeCancel.Token);
        }
        // A fault here stops only the rerun, as a baseline that fails does.
        catch (Exception e)
        {
            var log = Path.Combine(_out, "baseline+scope.log");
            File.WriteAllText(log, e.ToString());
            return new TestOutcome("ERROR", [], 0, 0, log);
        }
    }

    // Starts the rerun's baseline early, so that it runs while the filter's mutants go on.
    void MaySurvive()
    {
        if (!_rerun) _ = _scopeOnce?.Value;
    }

    async Task StopScopeOnceAsync()
    {
        if (_scopeOnce is not { IsValueCreated: true } scopeOnce) return;
        _scopeCancel.Cancel();
        await Settle(scopeOnce.Value);
    }

    static string ScopeTests(string? rerunFilter, TestOutcome[] scope) => $"{(rerunFilter is null ? "all" : "the rerun filter's")} {Plural(scope[0].Total, "test")}";

    void KeepSlots(int n)
    {
        foreach (var slot in _slots.AsSpan(n)) TryDeleteDirectory(slot);
        _slots = _slots[..n];
    }

    // A run that ran no test passes, such as one whose tests were all skipped.
    static bool RanNoTests(TestOutcome baseline) => baseline.Total == 0 && baseline.Status is not ("CRASHED" or "TIMEOUT");

    const int ShortestLimit = 30, BusyLimit = 5;

    static int TimeoutFor(TestOutcome[] baselines) => Math.Max(ShortestLimit, (int)Math.Ceiling(5 * baselines.Max(b => b.Seconds)));

    static double SecondsSince(long start) => (Environment.TickCount64 - start) / 1000.0;

    async Task<TestOutcome> TestsAsync(string name, string directory, string? filter, int timeout, CancellationToken cancel = default, Dictionary<string, string>? environment = null)
    {
        var start = Environment.TickCount64;
        // The suffix keeps a mutant's files apart from the warm workers' and the list's, whatever its id.
        var log = Path.Combine(_out, name + ".test.log");
        var data = PrepareWorker(directory, Path.Combine(_out, "workers", name + ".test"));
        var variables = new Dictionary<string, string>(_workerEnvironment);
        foreach (var (key, value) in environment ?? []) variables[key] = value;
        var deadline = start + timeout * 1000L;
        string? error = null;
        TestOutcome outcome;
        var worker = Worker.Start(_dotnet, directory, data, _testAssembly, 0, [], log, variables);
        try
        {
            var ready = await worker.ReadAsync(Left()).WaitAsync(cancel);
            if (ready is null || !ready.StartsWith("READY ", StringComparison.Ordinal))
            {
                error = ready is not null && ready.StartsWith("FAIL ", StringComparison.Ordinal) ? ready[5..] : null;
                outcome = new(error is not null ? "ERROR" : await worker.ExitedAsync(2000) ? "CRASHED" : "TIMEOUT", [], 0, SecondsSince(start), log);
            }
            else
            {
                var list = TestsFile.Read(Path.Combine(data, "tests.txt"));
                var selected = Selected(list, filter);
                outcome = selected.Length == 0 ? new("PASSED", [], 0, SecondsSince(start), log, list, CoverFile.Empty, [])
                    : await CoverAsync(worker, list, selected);
            }
        }
        finally
        {
            await worker.DisposeAsync();
        }
        // The error goes after the worker's own lines, which say why it failed.
        if (error is not null) File.AppendAllText(log, $"error: {error}{Environment.NewLine}");
        TryDeleteDirectory(data);
        return outcome;

        TimeSpan Left() => TimeSpan.FromMilliseconds(Math.Max(1, deadline - Environment.TickCount64));

        async Task<TestOutcome> CoverAsync(Worker worker, TestsFile list, int[] selected)
        {
            var left = Left();
            // The worker replies TIMEOUT within a second of the time left when a test hangs, and the wait covers that too.
            var reply = await worker.SendAsync($"COVER {(long)left.TotalMilliseconds} {Ranges(selected)}", left + TimeSpan.FromSeconds(10)).WaitAsync(cancel);
            var seconds = SecondsSince(start);
            if (reply is null) return new(await worker.ExitedAsync(2000) ? "CRASHED" : "TIMEOUT", [], 0, seconds, log, list);
            if (reply.StartsWith("TIMEOUT", StringComparison.Ordinal))
            {
                // TIMEOUT <the test that didn't end, or -1> [<a test that failed before>]...
                var tests = Array.ConvertAll(reply.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1..], part => int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var test) && (uint)test < (uint)list.Short.Length ? test : -1);
                var before = tests.Skip(1).Where(t => t >= 0).Select(t => list.Short[t]).Order(StringComparer.Ordinal).ToArray();
                return new("TIMEOUT", before, 0, seconds, log, list, Hung: tests is [>= 0 and var hung, ..] ? list.Short[hung] : null);
            }
            if (!reply.StartsWith("COVERED ", StringComparison.Ordinal))
            {
                error = reply.StartsWith("ERROR ", StringComparison.Ordinal) ? reply[6..] : reply;
                return new("ERROR", [], 0, seconds, log, list);
            }
            var cover = CoverFile.Read(Path.Combine(data, "coverage.bin"));
            var messages = File.ReadLines(Path.Combine(data, "failures.txt")).Select(line => (int.Parse(line.AsSpan(0, line.IndexOf('\t')), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture), TestsFile.Unescape(line[(line.IndexOf('\t') + 1)..]))).ToArray();
            // Sorted, since Names shows only the first three.
            var failed = cover.Tests.Where(t => t.Value.Outcome == 'F').Select(t => list.Short[t.Key]).Order(StringComparer.Ordinal).ToArray();
            var ran = cover.Tests.Count(t => t.Value.Outcome != 'S');
            var status = failed.Length > 0 || Array.Exists(messages, m => m.Item1 < 0) ? "KILLED" : "PASSED";
            return new(status, failed, ran, seconds, log, list, cover, messages);
        }
    }

    // Each later worker's list must have this one's shape.
    // A testing platform too old for a list in JSON gives its tests only in a run of them all (see worker.cs).
    async Task ListTestsAsync(string? filter, string? rerunFilter)
    {
        var log = Path.Combine(_out, "list.log");
        var data = PrepareWorker(_slots[0], Path.Combine(_out, "workers", "list"));
        string? ready;
        var worker = Worker.Start(_dotnet, _slots[0], data, _testAssembly, 0, [], log, _workerEnvironment);
        try { ready = await worker.ReadAsync(TimeSpan.FromMinutes(30)); }
        finally { await worker.DisposeAsync(); }
        if (ready is null || !ready.StartsWith("READY ", StringComparison.Ordinal))
            throw new RunException($"the worker couldn't list the tests: {(ready is not null && ready.StartsWith("FAIL ", StringComparison.Ordinal) ? ready[5..] : "it gave no reply in 30 minutes")}, see {log}");
        _runner = ready["READY ".Length..];
        var list = _list = TestsFile.Read(Path.Combine(data, "tests.txt"));
        _testsHash = list.Shape();
        _methodNames = list.MethodNames();
        TryDeleteDirectory(data);
        foreach (var (name, picked) in new[] { ("filter", filter), ("rerun filter", rerunFilter) })
        {
            if (picked is not null && Selected(list, picked).Length == 0)
                throw new RunException($"the {name} picks none of the {list.Names.Length} tests that {_runner} lists{(_exclude.Length > 0 ? ", less those in exclude" : "")}. It takes dotnet test's syntax for every framework, such as FullyQualifiedName~MyLib.Tests.ParserTests or Category!=Slow.");
        }
    }

    // The worker binds the frameworks by name, through proxies that need dynamic code.
    string? _dynamicCode;

    string? DynamicCodeConfig(string testDirectory)
    {
        const string Switch = "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported";
        var path = Path.Combine(testDirectory, Path.ChangeExtension(_testAssembly, ".runtimeconfig.json"));
        if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is not JsonObject config
            || config["runtimeOptions"]?["configProperties"] is not JsonObject properties || properties[Switch]?.GetValueKind() != JsonValueKind.False) return null;
        properties[Switch] = true;
        Console.WriteLine($"warning: {Path.GetFileName(path)} turns dynamic code off, as PublishAot does, but the worker needs it, so the tests run with it on, and code that checks RuntimeFeature.IsDynamicCodeSupported takes its other branch");
        return config.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    string PrepareWorker(string directory, string data)
    {
        if (!File.Exists(Path.Combine(directory, WorkerAssembly + ".dll"))) CopyAssembly(_worker!, directory);
        if (_dynamicCode is not null) File.WriteAllText(Path.Combine(directory, Path.ChangeExtension(_testAssembly, ".runtimeconfig.json")), _dynamicCode);
        TryDeleteDirectory(data);
        Directory.CreateDirectory(data);
        File.WriteAllLines(Path.Combine(data, "parameters.txt"), _workerParameters);
        File.WriteAllLines(Path.Combine(data, "settings.txt"), _workerSettings);
        if (_runSettings is not null && !_mtp && File.Exists(_runSettings)) File.Copy(_runSettings, Path.Combine(data, "runsettings.xml"));
        return data;
    }

    int[] Selected(TestsFile list, string? filter)
    {
        var picks = filter is null ? null : TestFilter.Parse(filter);
        var selected = new List<int>();
        for (var i = 0; i < list.Names.Length; i++)
        {
            if ((picks is null || picks.Matches(list, i)) && !list.Named(i, _exclude)) selected.Add(i);
        }
        return [.. selected];
    }

    static string[] SplitNames(string names) => names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static bool Matches(string test, string[] names)
    {
        var paren = test.IndexOf('(');
        var method = paren < 0 ? test.AsSpan() : test.AsSpan(0, paren).TrimEnd();
        foreach (var name in names)
        {
            if (method.Equals(name, StringComparison.Ordinal) || method.Length > name.Length && method[^(name.Length + 1)] == '.' && method.EndsWith(name, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    // _methodNames lets a test with a display name of its own, such as a theory row, match a method name that the spec gives.
    TestsFile? _list;
    Dictionary<string, (string Class, string Method)> _methodNames = new(StringComparer.Ordinal);

    bool Named(string test, string[] names) => Matches(test, names) || _methodNames.TryGetValue(test, out var method) && Matches(method.Class + "." + method.Method, names);

    async Task<Dictionary<string, string>> PropertiesAsync(string name, string project, string? framework, params string[] names)
    {
        var json = await MSBuildAsync(name, project, framework, Array.ConvertAll(names, n => "-getProperty:" + n));
        return names.ToDictionary(n => n, n => json["Properties"]?[n]?.GetValue<string>() ?? "");
    }

    // MSBuild prints JSON when asked for more than one property, so MSBuildProjectFullPath is always asked for too.
    async Task<JsonObject> MSBuildAsync(string name, string project, string? framework, string[] options)
    {
        string[] arguments = ["msbuild", project, "-nologo", "-p:Configuration=Release", .. (framework is null ? Array.Empty<string>() : [$"-p:TargetFramework={framework}"]), "-getProperty:MSBuildProjectFullPath", .. options];
        var run = await RunToolAsync($"msbuild+{name}", _dotnet, arguments, _root, 600);
        var output = run.StandardOutput;
        // The JSON starts on a line of its own, and a warning can come before it.
        var start = output.StartsWith('{') ? 0 : output.IndexOf("\n{", StringComparison.Ordinal) is >= 0 and var at ? at + 1 : -1;
        var end = output.LastIndexOf('}');
        if (run.ExitCode != 0 || start < 0 || end < start) throw new RunException($"MSBuild couldn't read {Path.GetFileName(project)}: {FirstError(run.Text) ?? $"see {run.Log}"}");
        return JsonNode.Parse(output[start..(end + 1)]) as JsonObject ?? throw new RunException($"MSBuild gave no JSON for {Path.GetFileName(project)}, see {run.Log}");
    }

    public static void SetEnvironment(ProcessStartInfo startInfo)
    {
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        // English output, so a build's errors are recognised, and no diff tool opens when a snapshot test fails.
        startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        startInfo.Environment["VSLANG"] = "1033";
        startInfo.Environment["DiffEngine_Disabled"] = "true";
    }

    async Task<ToolRun> RunToolAsync(string name, string file, string[] arguments, string directory, int timeoutSeconds)
    {
        var log = Path.Combine(_out, name + ".log");
        var startInfo = new ProcessStartInfo(file, arguments) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        SetEnvironment(startInfo);
        var standardOutput = new StringBuilder();
        var text = new StringBuilder();
        using var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null) lock (text) { standardOutput.AppendLine(e.Data); text.AppendLine(e.Data); }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) lock (text) text.AppendLine(e.Data);
        };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception e) { throw new RunException($"couldn't start {file}: {e.Message}"); }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        // WaitForExit with a timeout doesn't wait for the output to close, which a compiler server or build node that outlives the
        // process can hold open, so the output gets a few seconds' grace after the process exits.
        var exited = await Task.Run(() => process.WaitForExit(timeoutSeconds * 1000));
        if (!exited)
        {
            Kill(process);
            process.WaitForExit(30_000);
        }
        // WaitForExitAsync also waits for both outputs to close.
        using var grace = new CancellationTokenSource(5000);
        try { await process.WaitForExitAsync(grace.Token); }
        catch (OperationCanceledException) { }
        string all, stdout;
        lock (text)
        {
            all = StripAnsi(text.ToString());
            stdout = StripAnsi(standardOutput.ToString());
        }
        await File.WriteAllTextAsync(log, all);
        return new ToolRun(exited ? process.ExitCode : null, stdout, all, log);

        static void Kill(Process process)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or AggregateException or System.ComponentModel.Win32Exception) { }
        }
    }

    string FindProject(string file)
    {
        for (var directory = Path.GetDirectoryName(file); directory is not null && directory.Length >= _root.Length; directory = Path.GetDirectoryName(directory))
        {
            var projects = Directory.GetFiles(directory, "*.csproj");
            if (projects.Length > 1) throw new RunException($"there's more than one .csproj in {directory}");
            if (projects.Length == 1) return projects[0];
        }
        throw new RunException($"there's no .csproj above {file}");
    }

    static string ResolveProject(string path)
    {
        if (File.Exists(path) && path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return path;
        var projects = Directory.Exists(path) ? Directory.GetFiles(path, "*.csproj") : [];
        return projects.Length == 1 ? projects[0] : throw new RunException($"expected one .csproj in {path}, found {projects.Length}");
    }

    static FileStream OpenLock(string path, string busy)
    {
        try { return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException e) when (e is not DirectoryNotFoundException) { throw new RunException(busy); }
    }

    static void DeleteSlots(string testDirectory)
    {
        foreach (var slot in Directory.GetDirectories(Path.GetDirectoryName(testDirectory)!, Path.GetFileName(testDirectory) + ".mutant*")) TryDeleteDirectory(slot);
    }

    static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var directory in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
        Parallel.ForEach(Directory.GetFiles(from, "*", SearchOption.AllDirectories), file =>
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            File.Copy(file, target, overwrite: true);
            // A read-only file, such as one from a Perforce workspace, would stop the copy being deleted on Windows.
            File.SetAttributes(target, FileAttributes.Normal);
        });
    }

    static void CopyAssembly(string assembly, string directory)
    {
        if (!File.Exists(assembly)) throw new RunException($"{assembly} is gone, so {directory} can't be given it");
        string[] files = [assembly, Path.ChangeExtension(assembly, ".pdb")];
        foreach (var file in files)
        {
            if (!File.Exists(file)) continue;
            var target = Path.Combine(directory, Path.GetFileName(file));
            // The test host can hold the old copy open for a moment after its run exits.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Copy(file, target, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 300) { Thread.Sleep(200); }
            }
        }
    }

    static void TryDeleteDirectory(string directory)
    {
        for (var attempt = 1; attempt <= 25 && Directory.Exists(directory); attempt++)
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }

    static string DotnetHost()
    {
        var host = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        return File.Exists(host) ? host : "dotnet";
    }

    static string Names(string[] tests, string prefix) =>
        tests.Length == 0 ? "" : prefix + string.Join(", ", tests.Take(3)) + (tests.Length > 3 ? $" and {tests.Length - 3} more" : "");

    [GeneratedRegex(@"(?m)([^\\/\r\n]+\(\d+,\d+\): error \w+: [^\r\n]*?)(?: \[[^\]\r\n]*\])?\r?$")]
    static partial Regex LocatedError { get; }

    [GeneratedRegex(@"(?m)^[^\r\n]*\berror [A-Z]+\d+: [^\r\n]*")]
    static partial Regex PlainError { get; }

    static string? FirstError(string text)
    {
        var located = LocatedError.Match(text);
        if (located.Success) return located.Groups[1].Value;
        var plain = PlainError.Match(text);
        return plain.Success ? plain.Value.Trim() : null;
    }

    static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    // A spec written on Windows can use backslashes, which Linux and macOS take as part of a file name.
    static string Portable(string path) => OperatingSystem.IsWindows() ? path : path.Replace('\\', '/');

    static string Quote(string path) => '"' + path + '"';

    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    static partial Regex Ansi { get; }

    static string StripAnsi(string text) => Ansi.Replace(text, "");
}

sealed record WarmPlan(Dictionary<string, string> Switched, int[] Numbers, string?[] NoCompile, string?[] Cold, string?[] Once, string[] Warnings);

sealed record TestSet(int[] Tests, string Ranges)
{
    public static readonly TestSet Empty = new([], "");
}

// The groups in Ran ran in this worker's process, so their tests run at their warm times there.
sealed class WorkerSlot(string directory, string data, int number, string name)
{
    public string Directory { get; } = directory;
    public string Data { get; } = data;
    public int Number { get; } = number;
    public string Name { get; } = name;
    public Worker? Worker { get; set; }
    public bool Dead { get; set; }
    public int Starts { get; set; }
    public long StartupMs { get; set; }
    public long WorkingSet { get; set; }
    public HashSet<int> Ran { get; } = [];
}

// State is 1 when the run reached the mutant's code, plus 2 when a guard stopped it, plus 4 when the stack guard did.
readonly record struct RunReply(string Status, int State, double Ms, int Killer, long WorkingSet, string Message)
{
    public static RunReply? Parse(string reply)
    {
        var parts = reply.Split(' ', 8);
        if (parts.Length < 7 || parts[0] != "RES" || parts[2] is not ("KILLED" or "SURVIVED" or "TIMEOUT")) return null;
        _ = int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var state);
        _ = double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms);
        if (!int.TryParse(parts[5], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var killer)) killer = -1;
        _ = long.TryParse(parts[6], NumberStyles.None, CultureInfo.InvariantCulture, out var workingSet);
        return new(parts[2], state, ms, killer, workingSet, parts.Length > 7 ? parts[7] : "");
    }
}

sealed record LastKill(string Id, string Fingerprint, string Status, string Detail, string[]? FailedTests, double Seconds, bool? Reached);

// The rules that take the place of options.
sealed partial class MutantRun
{
    const string KillsFile = "kills.json";
    Dictionary<string, LastKill> _lastKills = [];
    readonly HashSet<string> _keptKills = new(StringComparer.OrdinalIgnoreCase);
    int _coldRoom = int.MaxValue;
    long _coldEach;
    long _heapLimit;
    bool _noHeapLimit;
    int[] _heavyTests = [];
    long _workerLimit;
    int _atOnce;
    bool _atOnceForMemory;

    int ColdAtOnce(int runs) => Math.Clamp(Math.Min(_coldRoom, runs), 1, _slots.Length);

    bool ForMemory(int runs) => ColdAtOnce(runs) < Math.Min(runs, _slots.Length);

    string AtATime(int runs) => $"{ColdAtOnce(runs)} at a time{(ForMemory(runs) ? $" (each run took {_coldEach >> 20} MB, and the memory has room for {ColdAtOnce(runs)})" : "")}";

    // No more than the 75% of the memory that the runtime gives a process in a container.
    public static long HeapLimit(long budget, int runs, long memory) => Math.Min(memory / 4 * 3, Math.Max(1L << 30, budget / Math.Max(1, runs)));

    // A worker runs many mutants in one process, and a sample every half second can miss a short peak, so it gets more room than the
    // baseline had.
    public static long WorkerLimit(long limit, long each, long memory) => Math.Max(limit, Math.Min(memory / 4 * 3, Math.Max(2L << 30, 2 * each)));

    // Without a limit, a mutant that adds to a list without end can take about 12 GB before its time limit. The GC reads the limit in hex.
    Dictionary<string, string>? HeapLimited() => _heapLimit > 0 ? new() { { "DOTNET_GCHeapHardLimit", HeapLimitVariable(_heapLimit) } } : null;

    public static string HeapLimitVariable(long limit) => "0x" + limit.ToString("X", CultureInfo.InvariantCulture);

    // A run in a new worker, and a TIMEOUT's retry, can take a minute or more, in which a mutant that adds to a list without end takes
    // about 12 GB. The rerun's one baseline ran alone, with no sample of its memory, so its workers get no limit.
    long WorkerHeapLimit(bool heavy = false) => _rerun && !_scopeInSlots ? 0 : !heavy && _workerLimit > 0 ? _workerLimit : _heapLimit <= 0 ? 0 : WorkerLimit(_heapLimit, _coldEach, _machineMemory);

    IReadOnlyDictionary<string, string> WorkerEnvironment(bool heavy) => WorkerHeapLimit(heavy) is > 0 and var limit
        ? new Dictionary<string, string>(_workerEnvironment) { { "DOTNET_GCHeapHardLimit", HeapLimitVariable(limit) } }
        : _workerEnvironment;

    bool NoHeapLimit(string testDirectory)
    {
        static bool IsLimit(string name) => name.Contains("HeapHardLimit", StringComparison.OrdinalIgnoreCase);
        if (_workerEnvironment.Keys.Any(IsLimit) || Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(IsLimit)) return true;
        var config = Path.Combine(testDirectory, Path.ChangeExtension(_testAssembly, ".runtimeconfig.json"));
        return !File.Exists(config) || IsLimit(File.ReadAllText(config));
    }

    async Task InSlotsAsync(Mutant[] batch, Func<Mutant, string, Task> test)
    {
        var slots = ColdAtOnce(batch.Length);
        if (slots > _atOnce) (_atOnce, _atOnceForMemory) = (slots, ForMemory(batch.Length));
        else if (slots == _atOnce) _atOnceForMemory |= ForMemory(batch.Length);
        var queue = new ConcurrentQueue<Mutant>(batch);
        await Task.WhenAll(Array.ConvertAll(_slots[..slots], slot => Task.Run(async () =>
        {
            while (queue.TryDequeue(out var mutant)) await test(mutant, slot);
        })));
    }

    // The git root, so that the run can start outside a repo whose global.json pins an SDK older than 10.
    static (string Root, string Why) RootOf(string testProject)
    {
        var path = Portable(testProject);
        var current = Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
        if (!Path.IsPathFullyQualified(path)) return (current, "the current folder");
        var full = Path.GetFullPath(path);
        for (var directory = Directory.Exists(full) ? full : Path.GetDirectoryName(full); directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (Path.Exists(Path.Combine(directory, ".git"))) return (Path.TrimEndingDirectorySeparator(directory), "the git root above the test project");
        }
        return (current, "the current folder, since no folder above the test project has a .git");
    }

    // A TIMEOUT counts, since it timed out again with twice the time, as an endless loop does.
    static bool Settled(string status) => status is "KILLED" or "CRASHED" or "TIMEOUT";

    // The script's build is in it, since a fix of the script can judge a mutant otherwise. The tests aren't, since a new test can't undo
    // a kill, and KeepLastKills checks that the killers are still there.
    static string[] Fingerprints(Spec spec, string testProject, Edit[] edits)
    {
        var run = string.Join('\n', [typeof(MutantRun).Assembly.ManifestModule.ModuleVersionId.ToString(), .. CsCheckVariables()]);
        var texts = new Dictionary<string, string>(_pathComparer);
        return Array.ConvertAll(edits, edit =>
        {
            if (!texts.TryGetValue(edit.File, out var text)) texts.Add(edit.File, text = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(edit.Text))));
            string[] parts = [run, testProject, spec.Framework ?? "", spec.Filter ?? "", spec.RerunFilter ?? "", string.Join('\n', spec.Exclude ?? []), edit.File, text, edit.Spec.Find, edit.Spec.Replace];
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts))));
        });
    }

    static string[] CsCheckVariables() => Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("CsCheck_", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).Select(k => $"{k}={Environment.GetEnvironmentVariable(k)}").ToArray();

    Dictionary<string, LastKill> LastKills(Edit[] edits, string[] fingerprints)
    {
        var kept = new Dictionary<string, LastKill>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(_out, KillsFile);
        LastKill?[]? last;
        try { last = File.Exists(path) ? JsonSerializer.Deserialize<LastKill?[]>(File.ReadAllText(path), _reportOptions) : null; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return kept; }
        var now = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var k = 0; k < edits.Length; k++) now.Add(edits[k].Spec.Id, fingerprints[k]);
        foreach (var kill in last ?? [])
        {
            if (kill is { Id: { } id, Status: { } status, Detail: not null } && Settled(status) && now.GetValueOrDefault(id) == kill.Fingerprint) kept.TryAdd(id, kill);
        }
        return kept;
    }

    // Each test that a kill names must pass in this baseline, so that none was deleted or renamed since. So a kill outside the filter
    // runs again. A kill must also name the expected killer, which can be a new test.
    Mutant[] KeepLastKills(Mutant[] cold, TestOutcome baseline)
    {
        if (_lastKills.Count == 0) return cold;
        var passed = Passed(baseline);
        foreach (var mutant in cold)
        {
            if (!_lastKills.TryGetValue(mutant.Spec.Id, out var kill)) continue;
            var failed = kill.FailedTests ?? [];
            if (!Array.TrueForAll(failed, passed.Contains) || kill.Status == "KILLED" && !NamesExpected(mutant.Spec, failed)) continue;
            _results[mutant.Spec.Id] = new Result(kill.Status, kill.Detail, failed, kill.Seconds, kill.Reached);
            _keptKills.Add(mutant.Spec.Id);
        }
        var kept = _keptKills.Count;
        if (kept > 0)
        {
            Console.WriteLine($"{Plural(kept, "cold kill")} of the last run {(kept == 1 ? "stays, since its mutant and its file are" : "stay, since their mutants and files are")} the same. To run {(kept == 1 ? "it" : "them")} again, delete {Path.Combine(_out, KillsFile)}.");
            _choices += $" {Plural(kept, "cold kill")} came from the last run.";
        }
        return Array.FindAll(cold, m => !_keptKills.Contains(m.Spec.Id));
    }

    static HashSet<string> Passed(TestOutcome run) => run is { Cover: { } cover, List: { } list }
        ? cover.Tests.Where(t => t.Value.Outcome == 'P').Select(t => list.Short[t.Key]).ToHashSet(StringComparer.Ordinal)
        : [];

    Result Reported(string id) => _results.GetValueOrDefault(id) switch
    {
        null => new Result("ERROR", "no result", [], 0),
        var result when _keptKills.Contains(id) => result with { Detail = result.Detail + ", in the last run" },
        var result => result,
    };

    // Only the cold kills, since a warm mutant runs again in seconds.
    void WriteKills(Mutant[] mutants, string[] fingerprints)
    {
        var kills = new List<LastKill>();
        for (var k = 0; k < mutants.Length; k++)
        {
            if (_cold.ContainsKey(mutants[k].Spec.Id) && _results.TryGetValue(mutants[k].Spec.Id, out var result) && Settled(result.Status) && !result.Detail.Contains(OutOfHeapNote, StringComparison.Ordinal))
                kills.Add(new LastKill(mutants[k].Spec.Id, fingerprints[k], result.Status, result.Detail, result.FailedTests, Math.Round(result.Seconds, 1), result.Reached));
        }
        File.WriteAllText(Path.Combine(_out, KillsFile), JsonSerializer.Serialize(kills, _reportOptions));
    }

    // A property can fail only in a longer run. The run with no mutant gets a minute more than the baseline took, which is all the time
    // that the rule gives.
    async Task LongerColdAsync(Mutant[] survivors, string? filter, TestOutcome[] baselines)
    {
        if (survivors.Length == 0 || !File.Exists(Path.Combine(_slots[0], "CsCheck.dll")) || CsCheckIterations() is not { } iterations) return;
        var longer = new Dictionary<string, string> { { "CsCheck_Iter", (10 * iterations).ToString(CultureInfo.InvariantCulture) } };
        var slowest = baselines.Max(b => b.Seconds);
        var limit = (int)Math.Ceiling(slowest) + 60;
        var original = await TestsAsync("baseline+longer", _slots[0], filter, limit, environment: longer);
        if (original.Status != "PASSED")
        {
            var timedOut = original.Status == "TIMEOUT";
            var skipped = $"The cold survivors didn't run with 10 times CsCheck's iterations, since their tests then {(timedOut ? $"took over {limit} s, against {slowest:0} s" : "failed with no mutant on")}.";
            Console.WriteLine(timedOut ? skipped : $"warning: {(original.Failed.Length > 0 ? Names(original.Failed, "") : $"the tests ({original.Status})")} failed with no mutant on when CsCheck ran 10 times its iterations (see {original.Log}), so the code or a test has a fault, and the cold survivors didn't run longer.");
            _choices += " " + skipped;
            return;
        }
        Console.WriteLine($"Testing {Plural(survivors.Length, "cold survivor")} with 10 times CsCheck's iterations, {AtATime(survivors.Length)}: {About(survivors.Length, original.Seconds + 0.5, ColdAtOnce(survivors.Length))}.");
        var timeout = TimeoutFor([original]);
        var replayTimeout = TimeoutFor(baselines);
        var progress = new Progress(survivors.Length);
        await InSlotsAsync(survivors, async (mutant, slot) =>
        {
            var start = Environment.TickCount64;
            var id = mutant.Spec.Id;
            Result? kill;
            try { kill = await LongerKillAsync(mutant, slot, filter, timeout, replayTimeout, longer); }
            catch (Exception e)
            {
                Console.WriteLine($"warning: the longer run of {id} failed with {e.GetType().Name}: {e.Message}");
                kill = null;
            }
            var survived = _results[id];
            _results[id] = (kill ?? survived) with { Seconds = survived.Seconds + SecondsSince(start) };
            progress.Add(_results[id].Status);
        });
        _choices += $" {Plural(survivors.Length, "cold survivor")} ran with 10 times CsCheck's iterations: {survivors.Count(m => _results[m.Spec.Id].Status == "KILLED")} killed there.";
    }

    async Task<Result?> LongerKillAsync(Mutant mutant, string slot, string? filter, int timeout, int replayTimeout, Dictionary<string, string> longer)
    {
        var (_, run) = await TestMutantAsync(mutant, "+longer", slot, filter, timeout, longer);
        if (run is not { Status: "KILLED" } || SeededFailure(run) is not (var killer, var seed)) return null;
        var replay = new Dictionary<string, string> { { "CsCheck_Iter", "1" }, { "CsCheck_Seed", seed } };
        var (_, again) = await TestMutantAsync(mutant, "+seed", slot, filter, replayTimeout, replay);
        if (again is not { Status: "KILLED" } || !again.Failed.Contains(killer)) return null;
        var clean = await TestsAsync($"{mutant.Spec.Id}+clean", slot, filter, replayTimeout, environment: replay);
        if (clean.Status is "PASSED" or "KILLED" && !clean.Failed.Contains(killer)) return new Result("KILLED", $"by {killer}, with 10 times CsCheck's iterations", [killer], 0);
        if (clean.Failed.Contains(killer)) WarnSeed(killer, seed);
        return null;
    }

    readonly ConcurrentDictionary<string, bool> _seedWarned = new(StringComparer.Ordinal);

    void WarnSeed(string test, string seed)
    {
        if (_seedWarned.TryAdd(test, true)) Console.WriteLine($"warning: {test} fails with no mutant on when CsCheck replays seed {seed}, which a run with 10 times its iterations found, so the code or the test has a fault there");
    }

    static (string Test, string Seed)? SeededFailure(TestOutcome run)
    {
        foreach (var (test, message) in run.Messages ?? [])
        {
            if (test >= 0 && run.List is { } list && CsCheckSeed(message) is { } seed) return (list.Short[test], seed);
        }
        return null;
    }

    // 100 is CsCheck's default. Null when 10 times as many can't change a run: the runsettings set the iterations, which a variable of
    // this process can't change, or CsCheck runs for a time.
    long? CsCheckIterations()
    {
        if (_workerEnvironment.Keys.Any(k => k.Equals("CsCheck_Iter", StringComparison.OrdinalIgnoreCase) || k.Equals("CsCheck_Time", StringComparison.OrdinalIgnoreCase))) return null;
        if (Environment.GetEnvironmentVariable("CsCheck_Time") is { Length: > 0 }) return null;
        if (!long.TryParse(Environment.GetEnvironmentVariable("CsCheck_Iter"), NumberStyles.None, CultureInfo.InvariantCulture, out var iterations)) return 100;
        return iterations <= long.MaxValue / 10 ? iterations : null;
    }

    // GetGCMemoryInfo gives the memory load at the last collection, so each sample forces a gen0 one. On Windows the load is whole percents.
    sealed class MemorySampler : IDisposable
    {
        readonly CancellationTokenSource _stop = new();
        readonly long _budget = MemoryBudget();
        readonly long _before = InUse();
        readonly Task<long> _peak;

        public MemorySampler() => _peak = SampleAsync(_stop.Token);

        public long Budget => _budget;

        async Task<long> SampleAsync(CancellationToken stop)
        {
            var peak = _before;
            try
            {
                while (true)
                {
                    await Task.Delay(500, stop);
                    peak = Math.Max(peak, InUse());
                }
            }
            catch (OperationCanceledException) { return peak; }
        }

        // Room for 1.5 times each run's size, as a warm worker gets.
        public async Task<(int Room, long Each)> RoomAsync(int runs)
        {
            _stop.Cancel();
            var each = (await _peak - _before) / runs;
            return (each <= 0 ? int.MaxValue : (int)Math.Clamp(_budget / (1.5 * each), 1, int.MaxValue), each);
        }

        static long InUse()
        {
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            return GC.GetGCMemoryInfo().MemoryLoadBytes - Environment.WorkingSet;
        }

        public void Dispose() => _stop.Cancel();
    }
}

// What the agent gets after a run, in place of a line for each mutant.
sealed partial class MutantRun
{
    static readonly string[] _verdicts = ["worth a test", "equivalent", "not worth a test"];
    string[] _timing = [];
    Judged[] _judged = [];
    Place[] _places = [];
    string?[] _verdictNotes = [];
    // These count as judged in their members' bands.
    (Edit Edit, Place Place, string Verdict)[] _keptOut = [];
    (string Class, string Method)[] _testMethods = [];
    bool[] _timesItself = [];

    static bool KeepsOut(string? verdict) => verdict is "equivalent" or "not worth a test";

    internal (Edit[] Edits, string[] Fingerprints, Place[] Places, string?[] Notes) Unjudged(Edit[] edits, string[] fingerprints, Place[] places)
    {
        var byHash = new Dictionary<string, Judged>(StringComparer.Ordinal);
        foreach (var judged in _judged)
        {
            if (judged.Hash is { } hash) byHash.TryAdd(hash, judged);
        }
        var hashes = places.Select(p => p.Hash).ToHashSet(StringComparer.Ordinal);
        var run = new List<int>(edits.Length);
        var runEdits = new List<Edit>(edits.Length);
        var notes = new List<string?>(edits.Length);
        var keptOut = new List<(Edit, Place, string)>();
        for (var k = 0; k < edits.Length; k++)
        {
            var spec = edits[k].Spec;
            var current = byHash.GetValueOrDefault(places[k].Hash);
            var verdict = current?.Verdict ?? (spec.Hash is null ? spec.Verdict : null);
            if (KeepsOut(verdict))
            {
                keptOut.Add((edits[k], places[k], verdict!));
                continue;
            }
            var stale = spec is { Hash: { } given } && !hashes.Contains(given);
            var entry = current ?? (stale ? Array.Find(_judged, j => j.Hash == spec.Hash && j.Id.Equals(spec.Id, StringComparison.OrdinalIgnoreCase)) : null);
            run.Add(k);
            runEdits.Add(entry is null ? edits[k] : edits[k] with { Spec = spec with { Bug = entry.Bug ?? spec.Bug, Expect = entry.Expect ?? spec.Expect } });
            notes.Add(verdict is not null ? $"verdict: \"{verdict}\""
                : stale && spec.Verdict is not null ? $"verdict: \"{spec.Verdict}\", for hash {spec.Hash}, so the mutant or its member changed since{(KeepsOut(spec.Verdict) ? ", and it ran again" : "")}"
                : null);
        }
        var staleIds = Array.ConvertAll(Array.FindAll(_judged, j => j.Hash is { } hash ? !hashes.Contains(hash) : !j.IsMutant), j => j.Id);
        if (staleIds.Length > 0)
            Console.WriteLine($"warning: {(staleIds.Length == 1 ? "1 entry of the spec with a verdict or a hash matches no mutant of the run, since its mutant or member changed, or the spec no longer holds the mutant" : $"{staleIds.Length} entries of the spec with a verdict or a hash match no mutant of the run, since their mutants or members changed, or the spec no longer holds the mutants")}: {Names(staleIds, "")}");
        var kept = run.ToArray();
        _keptOut = [.. keptOut];
        if (_keptOut.Length > 0)
            _choices += $" {Plural(_keptOut.Length, "mutant")} didn't run, since {(_keptOut.Length == 1 ? "its verdict holds" : "their verdicts hold")}: {string.Join(", ", _keptOut.CountBy(k => k.Verdict).OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Value} {c.Key}"))}.";
        return ([.. runEdits], Array.ConvertAll(kept, k => fingerprints[k]), Array.ConvertAll(kept, k => places[k]), [.. notes]);
    }

    void PrintFindings((Mutant Mutant, Result Result)[] results, Edit[] edits, string testDirectory)
    {
        // A file's path is as its first mutant spells it, since paths can ignore case.
        var order = new int[results.Length];
        for (var k = 0; k < order.Length; k++) order[k] = k;
        Array.Sort(order, (a, b) => _pathComparer.Compare(edits[a].File, edits[b].File) is not 0 and var byFile ? byFile : _places[a].Line != _places[b].Line ? _places[a].Line.CompareTo(_places[b].Line) : a.CompareTo(b));
        var files = new Dictionary<string, string>(_pathComparer);
        (string File, string Member) MemberOf(int k) => (CollectionsMarshal.GetValueRefOrAddDefault(files, edits[k].File, out _) ??= edits[k].File, _places[k].Member);
        string At(int k) => $"{Path.GetRelativePath(_root, edits[k].File)}:{_places[k].Line}";
        string Named((string File, string Member) key) => key.Member.Length > 0 ? $"{key.Member} ({Path.GetRelativePath(_root, key.File)})" : Path.GetRelativePath(_root, key.File);

        // Each of these asks for a fix of the spec or a test.
        foreach (var k in order)
        {
            var (mutant, result) = results[k];
            if (result.Status is "ERROR" || result.Status is "KILLED" && !NamesExpected(mutant.Spec, result.FailedTests) || result.Status is "NO_COMPILE" && !mutant.Spec.Listed)
                Console.WriteLine($"{result.Status} {mutant.Spec.Id} at {At(k)}: {result.Detail}");
        }
        // The gap where no test runs a member's code is a test of those lines, not a judgement of each mutant.
        foreach (var member in Array.FindAll(order, k => results[k].Result.Status == "NO_COVERAGE").GroupBy(MemberOf))
        {
            var lines = member.Select(k => _places[k].Line).Distinct().ToArray();
            Console.WriteLine($"NO_COVERAGE {Named(member.Key)}: {Plural(member.Count(), "mutant")} at line{(lines.Length > 1 ? "s" : "")} {string.Join(", ", lines)}: {string.Join("; ", member.Select(k => results[k].Result.Detail).Distinct())}");
        }
        var survivors = Array.FindAll(order, k => results[k].Result.Status == "SURVIVED");
        if (survivors.Length > 0) Console.WriteLine($"{(survivors.Length == 1 ? "The survivor, in its member" : $"The {survivors.Length} survivors, by member")}:");
        TestSources? sources = null;
        foreach (var member in survivors.GroupBy(MemberOf))
        {
            Console.WriteLine(Named(member.Key));
            (string Id, (CoveringTest[] Tests, int Count) Covering)? previous = null;
            foreach (var k in member.Where(k => !results[k].Mutant.Spec.Rest))
            {
                var (mutant, result) = results[k];
                var id = mutant.Spec.Id;
                Console.WriteLine($"  SURVIVED {id} at line {_places[k].Line}, hash {_places[k].Hash}: {result.Detail}");
                foreach (var line in Diff(edits[k])) Console.WriteLine("    " + line);
                if (mutant.Warning is { } warning) Console.WriteLine($"    warning: it {warning}");
                if (_verdictNotes[k] is { } note) Console.WriteLine("    " + note);
                if (_cold.TryGetValue(id, out var cold)) Console.WriteLine($"    ran cold, so no covering tests: {cold}");
                else if (_coveringTests.TryGetValue(id, out var covering))
                {
                    if (previous is { } listed && listed.Covering.Count == covering.Count && listed.Covering.Tests.AsSpan().SequenceEqual(covering.Tests)) Console.WriteLine($"    covering tests: the same as {listed.Id}");
                    else
                    {
                        Console.WriteLine($"    covering tests ({covering.Count}): {Tests(covering, sources ??= TestSources.Read(Path.Combine(testDirectory, _testAssembly)))}");
                        previous = (id, covering);
                    }
                }
            }
            // The rest tier's kinds found little in the trials, or no trial has measured them, so their survivors get a line each.
            foreach (var k in member.Where(k => results[k].Mutant.Spec.Rest))
                Console.WriteLine($"  SURVIVED {results[k].Mutant.Spec.Id} at line {_places[k].Line}, hash {_places[k].Hash}, of the rest tier: {results[k].Result.Detail}{(_verdictNotes[k] is { } note ? $" ({note})" : "")}");
        }
        var untrusted = Array.FindAll(order, k => Untrusted(results[k].Result));
        if (untrusted.Length > 0) Console.WriteLine($"{(untrusted.Length == 1 ? "The result that doesn't settle its mutant" : $"The {untrusted.Length} results that don't settle their mutants")}:");
        foreach (var k in untrusted)
        {
            var (mutant, result) = results[k];
            var why = result.Status switch
            {
                "TIMEOUT" => "an endless loop, or code too slow for the limit, stopped the tests before an assertion failed",
                "CRASHED" => "the crash stopped the tests before an assertion failed, so they may not check what this code does",
                _ => $"{(result.FailedTests.Length == 1 ? "that test times itself" : "those tests time themselves")}, so the load on the machine can fail {(result.FailedTests.Length == 1 ? "it" : "them")} too",
            };
            Console.WriteLine($"  {result.Status} {mutant.Spec.Id} at {At(k)} ({mutant.Spec.Bug}): {result.Detail}: {why}");
        }
    }

    bool TimesItself(string test) => (_methodNames.TryGetValue(test, out var method) ? method.Method : test).Contains("Faster", StringComparison.OrdinalIgnoreCase) || Named(test, _timing);

    bool Untrusted(Result result) => result is { Status: "TIMEOUT" or "CRASHED" } || result is { Status: "KILLED", FailedTests.Length: > 0 } && Array.TrueForAll(result.FailedTests, TimesItself);

    string Tests((CoveringTest[] Tests, int Count) covering, TestSources sources)
    {
        var methods = new List<(string Key, string Name, string File, string Lines, int Cases)>();
        foreach (var test in covering.Tests)
        {
            var key = $"{test.Class}\n{test.Method}";
            if (methods.FindIndex(m => m.Key == key) is >= 0 and var seen) methods[seen] = methods[seen] with { Cases = methods[seen].Cases + 1 };
            else if (methods.Count < 5)
                methods.Add(sources.Find(test.Class, test.Method) is { } at
                    ? (key, test.Method, Path.GetRelativePath(_root, at.File), $":{at.First}{(at.Last > at.First ? $"-{at.Last}" : "")}", 1)
                    : (key, test.Name.Length <= 80 ? test.Name : test.Name[..77] + "...", "", "", 1));
        }
        var shown = methods.Sum(m => m.Cases);
        var files = methods.GroupBy(m => m.File).Select(file =>
            (file.Key.Length > 0 ? $"in {file.Key}: " : "") + string.Join(", ", file.Select(m => $"{m.Name}{m.Lines}{(m.Cases > 1 ? $" ({m.Cases} cases)" : "")}")));
        return string.Join("; ", files) + (covering.Count > shown ? $"; and {covering.Count - shown} more" : "");
    }

    // A "..." goes where lines that the mutant leaves the same come between, so that a line that moves shows where it was and where it goes.
    internal static string[] Diff(Edit edit)
    {
        var (_, before, after) = ChangedLines(edit.Text, edit.Index, edit.Length, edit.Replacement);
        var diff = DiffLines(Array.ConvertAll(before, l => l.TrimEnd('\r')), Array.ConvertAll(after, l => l.TrimEnd('\r')));
        var indent = int.MaxValue;
        var total = new int[2];
        foreach (var (sign, line) in diff)
        {
            if (sign == ' ') continue;
            total[sign == '-' ? 0 : 1]++;
            if (!line.AsSpan().IsWhiteSpace()) indent = Math.Min(indent, line.Length - line.AsSpan().TrimStart().Length);
        }
        var lines = new List<string>();
        var shown = new int[2];
        var gap = false;
        foreach (var (sign, line) in diff)
        {
            var side = sign == '-' ? 0 : 1;
            var most = total[side] <= 3 ? total[side] : 2;
            if (sign == ' ') gap = lines.Count > 0;
            else if (shown[side]++ <= most)
            {
                if (gap) lines.Add("  ...");
                gap = false;
                lines.Add(shown[side] > most ? $"{sign} ... and {total[side] - most} more lines" : line.Length > indent ? $"{sign} {line[indent..]}" : sign.ToString());
            }
        }
        return [.. lines];
    }

    // Lists too long for the table keep only the lines that match at the start of what is left of both.
    internal static (char Sign, string Line)[] DiffLines(string[] before, string[] after)
    {
        var n = before.Length;
        var m = after.Length;
        // kept[i, j] is the most lines that before[i..] and after[j..] can keep.
        var kept = (long)n * m <= 1_000_000 ? new int[n + 1, m + 1] : null;
        if (kept is not null)
        {
            for (var i = n - 1; i >= 0; i--)
            {
                for (var j = m - 1; j >= 0; j--) kept[i, j] = before[i] == after[j] ? kept[i + 1, j + 1] + 1 : Math.Max(kept[i + 1, j], kept[i, j + 1]);
            }
        }
        var diff = new List<(char, string)>(n + m);
        var removed = new List<string>();
        var added = new List<string>();
        var b = 0;
        var a = 0;
        while (b < n || a < m)
        {
            if (b < n && a < m && before[b] == after[a])
            {
                Flush();
                diff.Add((' ', before[b++]));
                a++;
            }
            else if (a == m || b < n && (kept is null || kept[b + 1, a] >= kept[b, a + 1])) removed.Add(before[b++]);
            else added.Add(after[a++]);
        }
        Flush();
        return [.. diff];

        void Flush()
        {
            foreach (var line in removed) diff.Add(('-', line));
            foreach (var line in added) diff.Add(('+', line));
            removed.Clear();
            added.Clear();
        }
    }

    // First counts from 0, and each line keeps its \r. The lines go on to the end of the line after the change, so that a change that
    // ends with a line break shows the line that it joins.
    internal static (int First, string[] Removed, string[] Added) ChangedLines(string text, int index, int length, string replacement)
    {
        var end = index + length;
        var start = index == 0 ? 0 : text.LastIndexOf('\n', index - 1) + 1;
        var stop = text.IndexOf('\n', end) is >= 0 and var newline ? newline : text.Length;
        var before = text[start..stop].Split('\n');
        var after = string.Concat(text.AsSpan(start, index - start), replacement, text.AsSpan(end, stop - end)).Split('\n');
        var first = 0;
        while (first < before.Length && first < after.Length && before[first] == after[first]) first++;
        var last = 0;
        while (last < before.Length - first && last < after.Length - first && before[^(last + 1)] == after[^(last + 1)]) last++;
        return (text.AsSpan(0, start).Count('\n') + first, before[first..^last], after[first..^last]);
    }
}

// Timed counts the unsettled kills only by tests that time themselves, which the band takes as survivors, as the agent does.
readonly record struct Tally(int Ran, int Killed, int Survived, int NotReached, int Unsettled, int Judged, int NoCompile, int Timed = 0)
{
    public Tally Add(string? status, bool untrusted) => status switch
    {
        null => this with { Judged = Judged + 1 },
        "NO_COMPILE" => this with { NoCompile = NoCompile + 1 },
        "KILLED" when !untrusted => this with { Ran = Ran + 1, Killed = Killed + 1 },
        "KILLED" => this with { Ran = Ran + 1, Unsettled = Unsettled + 1, Timed = Timed + 1 },
        "SURVIVED" => this with { Ran = Ran + 1, Survived = Survived + 1 },
        "NO_COVERAGE" => this with { Ran = Ran + 1, NotReached = NotReached + 1 },
        _ => this with { Ran = Ran + 1, Unsettled = Unsettled + 1 },
    };

    public static Tally operator +(Tally a, Tally b) =>
        new(a.Ran + b.Ran, a.Killed + b.Killed, a.Survived + b.Survived, a.NotReached + b.NotReached, a.Unsettled + b.Unsettled, a.Judged + b.Judged, a.NoCompile + b.NoCompile, a.Timed + b.Timed);
}

sealed class MemberTally(string file, string type, string name, string shown, int line)
{
    public string File { get; } = file;
    public string Type { get; } = type;
    public string Name { get; } = name;
    public string Shown { get; } = shown;
    public int Line { get; set; } = line;
    public Tally First { get; set; }
    public Tally Rest { get; set; }
    public Tally Hand { get; set; }
}

// The step-1 run: the candidates of the spec's files, and the sweep table with each member's band.
sealed partial class MutantRun
{
    // Most work first, so that the agent knows where to start.
    static readonly string[] _bands = ["some survive", "no test runs it", "no code mutants", "all die"];

    // The SDK sets EntryPointFileDirectoryPath when it runs a file-based app.
    static string? Beside(string script) =>
        AppContext.GetData("EntryPointFileDirectoryPath") is string directory && Path.Combine(directory, script) is var path && File.Exists(path) ? path : null;

    async Task<(Spec Spec, string[] Files, ToolRun Listing)> ListCandidatesAsync(Spec spec, string[] files)
    {
        var name = Path.GetFileName(specPath);
        if (spec.Candidates is not null) throw new RunException($"{name} names both files and a candidates file: name only the files, whose candidates the run lists");
        if (files.Length == 0) throw new RunException($"{name} names no files in files");
        var paths = new string[files.Length];
        for (var k = 0; k < files.Length; k++)
        {
            paths[k] = Path.GetFullPath(Path.Combine(_root, Portable(files[k])));
            if (!File.Exists(paths[k])) throw new RunException($"{name}: there's no {files[k]}{(Path.IsPathFullyQualified(Portable(files[k])) ? "" : $" in {_root}, {_rootWhy}")}");
        }
        var script = Beside("candidates.cs") ?? throw new RunException("there's no candidates.cs beside mutants.cs, which lists the files' candidates");
        var candidates = Path.GetFileNameWithoutExtension(specPath) + ".candidates.json";
        Directory.CreateDirectory(_out);
        // From this script's folder, since the root's global.json can pin an SDK that runs no file-based app.
        // Full paths give full paths in the file.
        var run = await RunToolAsync("candidates", _dotnet, ["run", "--file", script, "--", .. paths, "--out", Path.Combine(Path.GetDirectoryName(specPath)!, candidates)], Environment.CurrentDirectory, 600);
        if (run.ExitCode != 0) throw new RunException($"candidates.cs couldn't list the files' candidates: {FirstError(run.Text) ?? $"see {run.Log}"}");
        foreach (var line in run.StandardOutput.Split('\n'))
        {
            if (line.StartsWith("warning: ", StringComparison.Ordinal)) Console.WriteLine(line.TrimEnd());
        }
        return (spec with { Candidates = candidates }, paths, run);
    }

    // The coverage run goes after the mutants, so that it shares the machine with no baseline or mutant.
    async Task<string?> StartSweepAsync(string sweep, string[] files, string testProject, string framework, string testDirectory, string? filter)
    {
        if (Beside("uncovered.cs") is not { } script) return "there's no uncovered.cs beside mutants.cs";
        var coverage = Path.ChangeExtension(specPath, ".coverage");
        TryDeleteDirectory(coverage);
        string[] arguments;
        if (_mtp)
        {
            if (!File.Exists(Path.Combine(testDirectory, "Microsoft.Testing.Extensions.CodeCoverage.dll"))) return "the test project doesn't reference Microsoft.Testing.Extensions.CodeCoverage, which Microsoft.Testing.Platform needs for coverage";
            arguments = ["exec", Path.Combine(testDirectory, _testAssembly), "--coverage", "--coverage-output-format", "cobertura", "--results-directory", coverage];
        }
        // On a test assembly, VSTest doesn't find the collector that Microsoft.NET.Test.Sdk brings, but on its project it does.
        else arguments = ["test", testProject, "--no-build", "-c", "Release", "-f", framework, "--nologo", "--collect", "Code Coverage;Format=cobertura", "--results-directory", coverage];
        // On the testing platform, only MSTest and NUnit take the filter.
        if (filter is not null && (!_mtp || File.Exists(Path.Combine(testDirectory, "MSTest.TestAdapter.dll")) || File.Exists(Path.Combine(testDirectory, "NUnit3.TestAdapter.dll")))) arguments = [.. arguments, "--filter", filter];
        else if (filter is not null && FilterFile(filter, testDirectory) is { } picks) arguments = [.. arguments, "@" + picks];
        else if (filter is not null) Console.WriteLine($"warning: the coverage run for the sweep table runs every test, since {_runner} takes no filter in dotnet test's syntax, so a line that only tests outside the filter run counts as covered there");
        var run = await RunToolAsync("coverage", _dotnet, arguments, _mtp ? testDirectory : _root, 1800);
        if (run.ExitCode is null) return $"the coverage run didn't finish in 30 minutes, see {run.Log}";
        if (run.Text.Contains("unknown option: --coverage", StringComparison.Ordinal))
            return "xUnit's own console runner takes no --coverage, so set UseMicrosoftTestingPlatformRunner to true in the test project for a sweep table";
        if (!Directory.Exists(coverage) || Directory.GetFiles(coverage, "*.cobertura.xml", SearchOption.AllDirectories).Length == 0)
            return $"the coverage run wrote no cobertura report ({FirstError(run.Text) ?? $"see {run.Log}"})";
        var table = await RunToolAsync("sweep", _dotnet, ["run", "--file", script, "--", coverage, .. files, "--sweep", sweep], Environment.CurrentDirectory, 600);
        File.WriteAllText(Path.ChangeExtension(specPath, ".uncovered.txt"), table.StandardOutput);
        return table.ExitCode == 0 && File.Exists(sweep) ? null : $"uncovered.cs couldn't start it ({FirstError(table.Text) ?? $"see {table.Log}"})";
    }

    // A response file, since the names can be too long for a command line. The uids come from the platform's first worker (MtpRunner in
    // worker.cs). xUnit v3 can filter by method instead, which takes in each data row of the method.
    string? FilterFile(string filter, string testDirectory)
    {
        if (_list is not { } list) return null;
        var tests = Selected(list, filter);
        var shared = Path.Combine(_out, "workers", "platform-tests.txt");
        var rows = File.Exists(shared) ? File.ReadAllLines(shared) : [];
        string option;
        string[] names;
        if (rows.Length == list.Names.Length) (option, names) = ("--filter-uid", Array.ConvertAll(tests, t => TestsFile.Unescape(rows[t].Split('\t')[0])));
        else if (File.Exists(Path.Combine(testDirectory, "xunit.v3.core.dll"))) (option, names) = ("--filter-method", tests.Select(list.MethodName).Distinct(StringComparer.Ordinal).ToArray());
        else return null;
        if (names.Length == 0 || Array.Exists(names, n => n.AsSpan().ContainsAny('"', '\n', '\r'))) return null;
        var file = Path.Combine(_out, "coverage.rsp");
        File.WriteAllLines(file, [option, .. Array.ConvertAll(names, Quote)]);
        return file;
    }

    // byHand is for a spec with code mutants, so that a spec of hand-written mutants alone, such as a planted bug, gives no bands.
    MemberTally[] Tallies((Mutant Mutant, Result Result)[] results, Edit[] edits, bool byHand)
    {
        var spelled = new Dictionary<string, string>(_pathComparer);
        var byKey = new Dictionary<(string, string, string), MemberTally>();
        for (var k = 0; k < results.Length; k++) Add(edits[k], _places[k], results[k].Result.Status, Untrusted(results[k].Result));
        foreach (var (edit, place, _) in _keptOut) Add(edit, place, null, false);
        var members = byKey.Values.ToArray();
        Array.Sort(members, (a, b) => _pathComparer.Compare(a.File, b.File) is not 0 and var byFile ? byFile : a.Line.CompareTo(b.Line));
        return members;

        void Add(Edit edit, Place place, string? status, bool untrusted)
        {
            var dot = place.Member.LastIndexOf('.');
            if (!edit.Spec.Listed && !byHand || dot < 0) return;
            var file = CollectionsMarshal.GetValueRefOrAddDefault(spelled, edit.File, out _) ??= edit.File;
            var key = (file, place.Type, place.Member[(dot + 1)..]);
            if (!byKey.TryGetValue(key, out var member)) byKey.Add(key, member = new MemberTally(file, place.Type, key.Item3, place.Member, place.Line));
            member.Line = Math.Min(member.Line, place.Line);
            if (!edit.Spec.Listed) member.Hand = member.Hand.Add(status, untrusted);
            else if (edit.Spec.Rest) member.Rest = member.Rest.Add(status, untrusted);
            else member.First = member.First.Add(status, untrusted);
        }
    }

    // The first rule of SKILL.md's step 3 that holds gives the band. A mutant that a verdict kept out was judged, so a test ran it once.
    // A TIMEOUT or a crash is neither a kill nor a survivor, so "all die" needs a kill or a verdict in the tier.
    internal static string Band(Tally first, Tally rest, Tally hand)
    {
        var tier = Results(first) > 0 ? first : Results(rest) > 0 ? rest : hand;
        if (Results(tier) == 0) return "no code mutants";
        if (Reached(first) + Reached(rest) + Reached(hand) == 0) return "no test runs it";
        return Open(tier) || tier.Killed + tier.Judged == 0 || Open(hand) ? "some survive" : "all die";

        static int Results(Tally t) => t.Ran + t.Judged;
        static int Reached(Tally t) => t.Ran - t.NotReached + t.Judged;
        static bool Open(Tally t) => t.Survived + t.Timed + t.NotReached > 0;
    }

    internal static string Counts(Tally first, Tally rest, Tally hand)
    {
        var parts = new List<string>(3);
        if (first.Ran + first.Judged > 0) parts.Add(Part(first));
        if (rest.Ran + rest.Judged > 0) parts.Add("rest tier " + Part(rest));
        if (parts.Count == 0) parts.Add(first.NoCompile + rest.NoCompile > 0 ? "none compile" : "none");
        if (hand.Ran + hand.Judged > 0) parts.Add("by hand " + Part(hand));
        return string.Join("; ", parts);

        static string Part(Tally t)
        {
            var said = new List<string>(5);
            if (t.Ran > 0) said.Add($"{t.Killed} of {t.Ran} killed");
            if (t.Survived > 0) said.Add($"{t.Survived} survived");
            if (t.NotReached > 0) said.Add($"{t.NotReached} not reached");
            if (t.Unsettled > 0) said.Add($"{t.Unsettled} unsettled");
            if (t.Judged > 0) said.Add($"{t.Judged} judged");
            return string.Join(", ", said);
        }
    }

    // A row with no mutant means no code mutants only in everyMember's files, whose every member ran.
    internal static (string[] NoCandidates, string[] NoRow, string[] Misaligned) FillSweepFile(string sweep, MemberTally[] tallies, string[]? everyMember)
    {
        var folder = Path.GetDirectoryName(sweep)!;
        var bytes = File.ReadAllBytes(sweep);
        var bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var text = Encoding.UTF8.GetString(bom ? bytes[3..] : bytes);
        var noCandidates = new List<string>();
        var misaligned = new List<string>();
        var inRow = new bool[tallies.Length];
        var filled = FillSweep(text, (heading, row, aligned) =>
        {
            if (!aligned) misaligned.Add(row);
            var (first, rest, hand, found) = (default(Tally), default(Tally), default(Tally), false);
            for (var k = 0; k < tallies.Length; k++)
            {
                var member = tallies[k];
                if (!IsFile(member.File, heading, folder) || !NamesMember(row, member.Type, member.Name)) continue;
                (first, rest, hand, found, inRow[k]) = (first + member.First, rest + member.Rest, hand + member.Hand, true, true);
            }
            if (found) return (Band(first, rest, hand), Counts(first, rest, hand));
            if (everyMember is null || !Array.Exists(everyMember, f => IsFile(f, heading, folder))) return null;
            noCandidates.Add(row);
            return ("no code mutants", "none");
        });
        if (filled != text)
        {
            var output = Encoding.UTF8.GetBytes(filled);
            File.WriteAllBytes(sweep, bom ? [.. Encoding.UTF8.Preamble, .. output] : output);
        }
        var noRow = new List<string>();
        for (var k = 0; k < tallies.Length; k++)
        {
            if (!inRow[k]) noRow.Add(tallies[k].Shown);
        }
        return ([.. noCandidates.Distinct()], [.. noRow.Distinct()], [.. misaligned.Distinct()]);
    }

    // Every other cell stays as it was, so that the agent's notes stay. A row with more or fewer cells than its header, as a | that no \
    // escapes in a note gives, stays as it is, since its cells can't be told apart.
    internal static string FillSweep(string markdown, Func<string, string, bool, (string Band, string Counts)?> cell)
    {
        var lines = markdown.Split('\n');
        var heading = "";
        (int Member, int Band, int Counts, int Cells)? columns = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (!line.StartsWith('|'))
            {
                columns = null;
                if (line.StartsWith("## ", StringComparison.Ordinal)) heading = line[3..].Trim();
                continue;
            }
            var cells = Cells(line);
            if (columns is null)
            {
                var names = Array.ConvertAll(cells, c => c.Trim());
                columns = (Array.IndexOf(names, "Member"), Array.IndexOf(names, "Band"), Array.IndexOf(names, "Mutants"), cells.Length);
                continue;
            }
            var (member, band, counts, count) = columns.Value;
            if (member < 0 || band < 0 || counts < 0 || cells.Length <= member || cells[member].Trim() is not ['`', .. var name, '`']) continue;
            var aligned = cells.Length == count;
            if (cell(heading, name, aligned) is not { } fill || !aligned) continue;
            cells[band] = $" {fill.Band} ";
            cells[counts] = $" {fill.Counts} ";
            lines[i] = string.Join('|', cells) + (lines[i].EndsWith('\r') ? "\r" : "");
        }
        return string.Join('\n', lines);
    }

    internal static string[] Cells(string line)
    {
        var cells = new List<string>();
        var start = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\') i++;
            else if (line[i] == '|')
            {
                cells.Add(line[start..i]);
                start = i + 1;
            }
        }
        cells.Add(line[start..]);
        return [.. cells];
    }

    // uncovered.cs gives each file's path relative to the sweep file's folder, with /.
    internal static bool IsFile(string path, string heading, string folder) =>
        _pathComparer.Equals(Path.GetRelativePath(folder, path).Replace('\\', '/'), heading.Replace('\\', '/'));

    static void PrintBands(MemberTally[] tallies, string[] noCandidates, string[] noRow, string[] misaligned, string sweep)
    {
        if (tallies.Length + noCandidates.Length == 0) return;
        Console.WriteLine("The members by band:");
        foreach (var band in _bands)
        {
            var names = tallies.Where(m => Band(m.First, m.Rest, m.Hand) == band).Select(m => m.Shown).Distinct().ToArray();
            var none = band == "no code mutants" ? noCandidates : [];
            if (names.Length + none.Length == 0) continue;
            var list = none.Length == 0 ? string.Join(", ", names) : $"{string.Join(", ", names)}{(names.Length > 0 ? "; " : "")}with no candidates: {string.Join(", ", none)}";
            Console.WriteLine($"  {band} ({names.Length + none.Length}): {list}");
        }
        if (noRow.Length > 0) Console.WriteLine($"  {sweep} has no row of {string.Join(", ", noRow)}, so only this list gives {(noRow.Length == 1 ? "its band" : "their bands")}.");
        if (misaligned.Length > 0) Console.WriteLine($"  {sweep} has more or fewer cells than its header in the {(misaligned.Length == 1 ? "row" : "rows")} of {string.Join(", ", misaligned)}, so the run didn't fill {(misaligned.Length == 1 ? "it" : "them")} in: write each | in a cell as \\|.");
    }
}

// A line at most once in 30 s, so that a long phase shows that it goes on, but no line for each mutant, which the agent pays for.
sealed class Progress(int total)
{
    const long Every = 30_000;
    readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);
    long _nextLine = Environment.TickCount64 + Every;
    int _done;

    public void Add(string status)
    {
        _counts.AddOrUpdate(status, 1, (_, count) => count + 1);
        var done = Interlocked.Increment(ref _done);
        var now = Environment.TickCount64;
        var next = Interlocked.Read(ref _nextLine);
        if (done == total || now < next || Interlocked.CompareExchange(ref _nextLine, now + Every, next) != next) return;
        Console.WriteLine($"  {done} of {total} done: {string.Join(", ", _counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key} {c.Value}"))}");
    }
}

// An async method's lines are its state machine's, and an inherited method's are its base class's.
sealed class TestSources
{
    readonly Dictionary<(string Class, string Method), (string File, int First, int Last)> _methods = [];
    readonly Dictionary<string, string> _bases = [];

    public static TestSources Read(string assembly)
    {
        var sources = new TestSources();
        try { sources.Load(assembly); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException) { }
        return sources;
    }

    void Load(string assembly)
    {
        using var pe = new PEReader(File.OpenRead(assembly));
        if (!pe.TryOpenAssociatedPortablePdb(assembly, path => File.Exists(path) ? File.OpenRead(path) : null, out var provider, out _) || provider is null) return;
        using (provider)
        {
            var metadata = pe.GetMetadataReader();
            var pdb = provider.GetMetadataReader();
            var lines = new Dictionary<MethodDefinitionHandle, (DocumentHandle Document, int First, int Last)>();
            foreach (var handle in pdb.MethodDebugInformation)
            {
                var information = pdb.GetMethodDebugInformation(handle);
                if (information.SequencePointsBlob.IsNil) continue;
                var kickoff = information.GetStateMachineKickoffMethod();
                var method = kickoff.IsNil ? handle.ToDefinitionHandle() : kickoff;
                foreach (var point in information.GetSequencePoints())
                {
                    if (point.IsHidden) continue;
                    if (!lines.TryGetValue(method, out var range)) lines.Add(method, (point.Document, point.StartLine, point.EndLine));
                    else if (range.Document == point.Document) lines[method] = (range.Document, Math.Min(range.First, point.StartLine), Math.Max(range.Last, point.EndLine));
                }
            }
            foreach (var typeHandle in metadata.TypeDefinitions)
            {
                var type = metadata.GetTypeDefinition(typeHandle);
                var name = FullName(metadata, type);
                if (BaseDefinition(metadata, type.BaseType) is { } baseType) _bases.TryAdd(name, FullName(metadata, metadata.GetTypeDefinition(baseType)));
                foreach (var methodHandle in type.GetMethods())
                {
                    if (lines.TryGetValue(methodHandle, out var range))
                        _methods.TryAdd((name, metadata.GetString(metadata.GetMethodDefinition(methodHandle).Name)), (pdb.GetString(pdb.GetDocument(range.Document).Name), range.First, range.Last));
                }
            }
        }
    }

    // The <Module> type and interfaces have a nil base, whose kind is TypeDefinition, so IsNil comes first.
    static TypeDefinitionHandle? BaseDefinition(MetadataReader metadata, EntityHandle handle)
    {
        if (handle.IsNil) return null;
        if (handle.Kind == HandleKind.TypeDefinition) return (TypeDefinitionHandle)handle;
        if (handle.Kind != HandleKind.TypeSpecification) return null;
        var blob = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
        if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return null;
        blob.ReadSignatureTypeCode();
        return blob.ReadTypeHandle() is { Kind: HandleKind.TypeDefinition } generic ? (TypeDefinitionHandle)generic : null;
    }

    // As reflection names a type, such as Ns.Outer+Inner or Fixture`1.
    static string FullName(MetadataReader metadata, TypeDefinition type)
    {
        var name = metadata.GetString(type.Name);
        if (type.GetDeclaringType() is { IsNil: false } declaring) return FullName(metadata, metadata.GetTypeDefinition(declaring)) + "+" + name;
        return metadata.GetString(type.Namespace) is { Length: > 0 } space ? $"{space}.{name}" : name;
    }

    // NUnit names a generic fixture's class with its type arguments in brackets. The bases are at most as many as the classes.
    public (string File, int First, int Last)? Find(string className, string method)
    {
        string? type = className.IndexOf('[') is > 0 and var bracket ? className[..bracket] : className;
        for (var depth = 0; type is not null && depth <= _bases.Count; depth++)
        {
            if (_methods.TryGetValue((type, method), out var found)) return found;
            type = _bases.GetValueOrDefault(type);
        }
        return null;
    }
}

// The warm phase: the switched builds and the workers.
sealed partial class MutantRun
{
    public const string WorkerAssembly = "CsCheckMutants.Worker";
    readonly object _warmLog = new();
    string[] _switchedNames = [];
    Dictionary<string, string> _workerEnvironment = [];
    string[] _workerParameters = [];
    string[] _workerSettings = [];
    // A run in a new worker takes the tests that gave their cold outcome in the coverage pass. The warm runs also leave out each test
    // that fails when it runs again in one process with no mutant on.
    string[] _testNames = [];
    char[] _coldOutcomes = [];
    int[] _fixtureOf = [];
    bool[] _stateless = [];
    bool[] _inFilter = [];
    TestSet _freshTests = TestSet.Empty;
    TestSet _warmTests = TestSet.Empty;
    // The warm times come from the second coverage pass, where each test or fixture ran before in its process. One that the second
    // pass left out keeps its first time there.
    readonly Dictionary<int, int[]> _covering = [];
    readonly Dictionary<int, int[]> _hitOwners = [];
    readonly HashSet<int> _openers = [];
    readonly HashSet<int> _partial = [];
    readonly HashSet<int> _unstable = [];
    long[] _testMicros = [];
    long[] _setupMicros = [];
    long _outsideMicros;
    long[] _warmTestMicros = [];
    long[] _warmSetupMicros = [];
    long _warmOutsideMicros;
    long[] _beforeMicros = [];
    bool _rerun;
    Lazy<Task<TestOutcome>>? _scopeOnce;
    readonly CancellationTokenSource _scopeCancel = new();
    // A rerun's baseline in every slot at once shows the tests that clash, so the rerun then needs no side-by-side check.
    bool _scopeInSlots;
    readonly ConcurrentDictionary<int, bool> _replayChecked = new();
    readonly Dictionary<string, (CoveringTest[] Tests, int Count)> _coveringTests = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<int> _loadedMutants = [];
    readonly Dictionary<int, string> _once = [];
    readonly ConcurrentDictionary<string, string> _fresh = new(StringComparer.OrdinalIgnoreCase);
    string? _testsHash;
    long _ceiling = long.MaxValue;
    long _warmStart;
    double _coverSeconds;
    long _startupMs;
    StreamWriter? _warmWriter;

    // Each library's numbers follow the last one's, so that a mutant's number is the same in every library.
    async Task<WarmPlan> SwitchAsync(Edit[] edits, Mutant[] mutants)
    {
        var numbers = new int[edits.Length];
        var noCompile = new string?[edits.Length];
        var cold = new string?[edits.Length];
        var once = new string?[edits.Length];
        var switched = new Dictionary<string, string>(_pathComparer);
        var warnings = new List<string>();
        var offset = 0;
        foreach (var library in mutants.Select(m => m.Library).Distinct().OrderBy(l => l.Project, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(library.Project);
            var indexes = new List<int>();
            for (var k = 0; k < edits.Length; k++)
            {
                if (ReferenceEquals(mutants[k].Library, library)) indexes.Add(k);
            }
            SwitchOutcome outcome;
            string? failure;
            // A fault here sends only this library's mutants cold.
            try
            {
                var generated = Directory.GetFiles(Path.Combine(_out, "generated", name), "*.cs", SearchOption.AllDirectories);
                Array.Sort(generated, StringComparer.Ordinal);
                var request = new SwitchRequest(library, generated, Path.Combine(_out, "switched", name), offset,
                    indexes.Select(k => new MutantEdit(edits[k].File, edits[k].Index, edits[k].Length, edits[k].Replacement, mutants[k].Source)).ToArray(), ReadForSwitch, _pathComparer);
                outcome = Analysis.Switch(request);
                failure = outcome.Problem;
                if (failure is null && outcome.Replaced.Length > 0)
                {
                    var (assembly, error) = await CompileAsync($"switched+{name}", library, outcome.Replaced, [Quote(outcome.SwitchClass), "/features:run-nullable-analysis=never"]);
                    if (assembly is not null) switched.Add(library.Project, assembly);
                    else
                    {
                        failure = $"the switched build failed: {error}";
                        _keepSwitched = true;
                    }
                }
            }
            catch (Exception e)
            {
                var log = Path.Combine(_out, $"switch+{name}.log");
                File.WriteAllText(log, e.ToString());
                failure = $"the switched build failed with {e.GetType().Name}: {e.Message}, see {log}";
                outcome = SwitchOutcome.Failed(indexes.Count, failure);
            }
            if (failure is not null) warnings.Add($"{name}'s mutants run cold, since {failure}");
            for (var j = 0; j < indexes.Count; j++)
            {
                var k = indexes[j];
                // When the switched build failed, csc gives each mutant its verdict, also the prune's NO_COMPILE ones.
                if (failure is not null) cold[k] = failure;
                else if (outcome.Verdicts[j] is not { } verdict)
                {
                    numbers[k] = offset + outcome.Numbers[j];
                    once[k] = outcome.Once[j];
                }
                else if (verdict.StartsWith("NO_COMPILE: ", StringComparison.Ordinal)) noCompile[k] = verdict["NO_COMPILE: ".Length..];
                else cold[k] = ColdText(verdict);
            }
            offset += outcome.Count;
        }
        return new WarmPlan(switched, numbers, noCompile, cold, once, [.. warnings]);
    }

    // The text that the edits read, so that their places hold when the file changes during the run.
    (string Text, Encoding Encoding) ReadForSwitch(string path) => _files.TryGetValue(Path.GetFullPath(path), out var file) ? file.Source : ReadSource(path);

    static string ColdText(string verdict) =>
        verdict.StartsWith("cold: ", StringComparison.Ordinal) ? verdict["cold: ".Length..]
        : verdict.StartsWith("cold (whole check): ", StringComparison.Ordinal) ? "the whole check: " + verdict["cold (whole check): ".Length..]
        : verdict;

    async Task<(string? Dll, string? Error)> BuildWorkerAsync()
    {
        var source = WorkerSource();
        if (source is null) return (null, "there's no worker.cs beside mutants.cs");
        var cache = Path.Combine(Path.GetTempPath(), "cscheck", "worker", Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source)), 0, 8));
        var dll = Path.Combine(cache, WorkerAssembly + ".dll");
        if (File.Exists(dll)) return (dll, null);
        var building = $"{cache}.{Environment.ProcessId}";
        TryDeleteDirectory(building);
        ToolRun run;
        // From the temp folder, so that a global.json that pins an SDK older than file-based apps doesn't apply.
        try { run = await RunToolAsync("worker+build", _dotnet, ["build", source, "-c", "Release", "-o", building, "-nologo", "-v:q", "-tl:off"], Path.GetTempPath(), 600); }
        catch (RunException e) { return (null, $"worker.cs doesn't build: {e.Message}"); }
        if (run.ExitCode != 0 || !File.Exists(Path.Combine(building, WorkerAssembly + ".dll")))
        {
            TryDeleteDirectory(building);
            return (null, $"worker.cs doesn't build: {(run.ExitCode is null ? "the build took over 600 s" : FirstError(run.Text) ?? $"see {run.Log}")}");
        }
        if (Directory.Exists(cache) && !File.Exists(dll)) TryDeleteDirectory(cache);
        // Another run can move its build there first.
        try { Directory.Move(building, cache); }
        catch (IOException) { TryDeleteDirectory(building); }
        return File.Exists(dll) ? (dll, null) : (null, $"the worker's build couldn't go in {cache}");
    }

    // A fault here sends the mutants that it didn't settle cold, since the cold runs can still settle them.
    async Task WarmAsync(Mutant[] warm, WarmPlan plan, TestOutcome baseline, TestOutcome[]? scope, string scopeName, int timeout)
    {
        _warmStart = Environment.TickCount64;
        _rerun = scope is not null;
        var memory = MemoryBudget();
        _switchedNames = [.. plan.Switched.Values.Select(a => Path.GetFileNameWithoutExtension(a)).Order(StringComparer.Ordinal)];
        // Each slot's worker runs a share of the coverage pass, also when there are fewer mutants than slots.
        var name = _rerun ? "rerun" : "worker";
        var slots = new WorkerSlot[_slots.Length];
        // Every worker's data folder is in one folder, where the first worker of a testing platform leaves its list of the tests.
        for (var k = 0; k < slots.Length; k++) slots[k] = new WorkerSlot(_slots[k], Path.Combine(_out, "workers", name + (k + 1).ToString(CultureInfo.InvariantCulture)), k + 1, name);
        var settled = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var slot in slots)
            {
                foreach (var assembly in plan.Switched.Values) CopyAssembly(assembly, slot.Directory);
                PrepareWorker(slot.Directory, slot.Data);
            }
            // The scope's tests can take longer than the filter's.
            var coverTimeout = scope is null ? timeout : Math.Max(timeout, TimeoutFor(scope));
            var numbers = warm.Select(m => m.Number).ToHashSet();
            var (reason, keep, each) = await StartWorkersAsync(slots, baseline, scope?[0], (int)Math.Min(int.MaxValue, coverTimeout * 1000L), memory, numbers);
            if (reason is not null)
            {
                foreach (var mutant in warm) _cold[mutant.Spec.Id] = reason;
                return;
            }
            var queue = new ConcurrentQueue<Mutant>();
            var again = new ConcurrentQueue<(Mutant Mutant, double Seconds, int Test)>();
            var uncovered = 0;
            foreach (var mutant in warm)
            {
                var id = mutant.Spec.Id;
                var covering = Covering(mutant.Number, _freshTests);
                _coveringTests[id] = (Fastest(covering, 20), covering.Length);
                // A value that such code makes reaches each test that reads it, so all the tests run.
                if (_once.TryGetValue(mutant.Number, out var once) && (covering.Length > 0 || _unstable.Contains(mutant.Number)))
                {
                    _fresh[id] = once;
                    again.Enqueue((mutant, 0, -1));
                }
                // The tests that ran an unstable mutant's code changed when they ran again, such as with random inputs. So a warm kill can
                // settle it, but neither a warm survivor nor a coverage pass in which no test ran its code can, and those run all the tests.
                else if (_unstable.Contains(mutant.Number))
                {
                    if (Runs(mutant.Number, _warmTests).Length > 0) queue.Enqueue(mutant);
                    else
                    {
                        _fresh[id] = "the tests that ran its code changed when they ran again";
                        again.Enqueue((mutant, 0, -1));
                    }
                }
                else if (covering.Length == 0)
                {
                    settled[id] = true;
                    if (_partial.Contains(mutant.Number)) _cold[id] = "the tests that run its code were left out warm";
                    // No test can kill a mutant whose code no test ran, neither in the coverage pass nor while the framework loaded the tests.
                    // Each worker's coverage pass started in a new process, as a cold run does, so this is final.
                    else if (!_rerun || _results[id].Status == "NO_COVERAGE")
                    {
                        _results[id] = new Result("NO_COVERAGE", $"no test of {scopeName} runs its code", [], 0, Reached: false);
                        uncovered++;
                    }
                }
                // A survivor of the filter whose code no test outside it runs keeps its result.
                else if (Runs(mutant.Number, _freshTests).Length == 0)
                {
                    settled[id] = true;
                    if (_partial.Contains(mutant.Number)) _cold[id] = "the tests that run its code were left out warm";
                }
                else if (Runs(mutant.Number, _warmTests).Length == 0)
                {
                    _fresh[id] = "the warm runs left its tests out";
                    again.Enqueue((mutant, 0, -1));
                }
                else queue.Enqueue(mutant);
            }
            if (uncovered > 0)
            {
                Console.WriteLine($"{Plural(uncovered, "mutant")} of {warm.Length} {(uncovered == 1 ? "has" : "have")} no test of {scopeName} that runs {(uncovered == 1 ? "its" : "their")} code: NO_COVERAGE.");
                MaySurvive();
            }
            var room = keep < slots.Length ? $" (each takes {each >> 20} MB, and the memory has room for {keep})" : "";
            // The rerun's baseline ran its tests once, but the workers run them side by side, so each worker runs them all at once first.
            if (_rerun && !_scopeInSlots && keep > 1 && RerunTests(queue, again) is { Length: > 0 } rerunTests && !await SideBySideAsync(slots[..keep], rerunTests))
            {
                foreach (var slot in slots[1..keep]) await StopAsync(slot);
                keep = 1;
                room = "";
            }
            var runners = Math.Clamp(queue.Count, 1, keep);
            var count = queue.Count;
            if (count > 0)
            {
                var (shared, mean) = WarmRunners(queue, slots[..runners]);
                runners = shared;
                Console.WriteLine($"Testing {Plural(count, "mutant")} warm in {Plural(runners, "worker")}{room}, each against the tests{(_rerun ? " outside the filter" : "")} that run its code, of {Plural(_warmTests.Tests.Length, "test")} that passed warm in {_coverSeconds:0.0} s: {About(count, mean / 1e6 + 0.002, runners)}.");
            }
            _workers = Math.Max(_workers, runners);
            foreach (var slot in slots[runners..]) await StopAsync(slot);
            var progress = new Progress(count);
            await Task.WhenAll(Array.ConvertAll(slots[..runners], slot => Task.Run(async () =>
            {
                while (!slot.Dead && queue.TryDequeue(out var mutant))
                {
                    var start = Environment.TickCount64;
                    var id = mutant.Spec.Id;
                    (Result? Result, string? Fresh, string? Cold, int Test) outcome;
                    try { outcome = await RunWarmAsync(slot, mutant); }
                    catch (Exception e)
                    {
                        outcome = (null, null, $"the warm run failed with {e.GetType().Name}: {e.Message}", -1);
                        await StopAsync(slot);
                    }
                    if (outcome.Result is { } result)
                    {
                        _results[id] = result with { Seconds = Earlier(id) + SecondsSince(start) };
                        // The filter's run of a survivor of the rerun could end in a new worker, but this result is warm.
                        _fresh.TryRemove(id, out _);
                        settled[id] = true;
                    }
                    else if (outcome.Fresh is { } why)
                    {
                        _fresh[id] = why;
                        again.Enqueue((mutant, SecondsSince(start), outcome.Test));
                    }
                    else
                    {
                        _cold[id] = outcome.Cold!;
                        settled[id] = true;
                    }
                    progress.Add(outcome.Result?.Status ?? (outcome.Fresh is null ? "COLD" : "AGAIN"));
                    if (slot.Worker is not null && slot.WorkingSet > _ceiling) await StopAsync(slot);
                }
            })));
            while (queue.TryDequeue(out var left))
            {
                _cold[left.Spec.Id] = "no worker could start again";
                settled[left.Spec.Id] = true;
            }
            await Task.WhenAll(Array.ConvertAll(slots, StopAsync));
            if (!again.IsEmpty) await AgainAsync(slots[..keep], again, settled);
        }
        catch (Exception e)
        {
            var reason = $"the warm phase failed with {e.GetType().Name}: {e.Message}";
            Console.WriteLine($"warning: {reason}, so each mutant that it didn't settle runs cold");
            foreach (var mutant in warm)
            {
                if (!settled.ContainsKey(mutant.Spec.Id)) _cold.TryAdd(mutant.Spec.Id, reason);
            }
        }
        finally
        {
            await Task.WhenAll(Array.ConvertAll(slots, StopAsync));
            // The cold runs need the original libraries back. A process that a test started can still hold a switched library open, and
            // then the cold runs leave that slot out, unless no other is left.
            var stuck = new List<string>();
            foreach (var slot in slots)
            {
                try
                {
                    foreach (var project in plan.Switched.Keys) CopyAssembly(_originals[project], slot.Directory);
                }
                catch (Exception e)
                {
                    stuck.Add(slot.Directory);
                    Console.WriteLine($"warning: the original libraries couldn't go back in {slot.Directory}: {e.Message}");
                }
            }
            if (stuck.Count > 0 && stuck.Count < _slots.Length) _slots = Array.FindAll(_slots, s => !stuck.Contains(s));
            lock (_warmLog)
            {
                _warmWriter?.Dispose();
                _warmWriter = null;
            }
        }
    }

    // The filter's baseline ran its own tests side by side, but not these. Those that fail when they run again in one process run only in
    // new workers.
    int[] RerunTests(IEnumerable<Mutant> queue, IEnumerable<(Mutant Mutant, double Seconds, int Test)> again)
    {
        var tests = new HashSet<int>();
        foreach (var mutant in queue.Concat(again.Select(a => a.Mutant))) tests.UnionWith(FreshTests(mutant.Number));
        return Array.FindAll(_warmTests.Tests, t => !_inFilter[t] && tests.Contains(t));
    }

    // Tests that clash when they run side by side, such as on a fixed port, can kill mutants.
    async Task<bool> SideBySideAsync(WorkerSlot[] slots, int[] tests)
    {
        var ranges = Ranges(tests);
        var replies = await Task.WhenAll(Array.ConvertAll(slots, async slot =>
        {
            var reply = await CleanAsync(slot);
            // A test of the coverage pass that NUnit left running past its [Timeout] stops the worker before it runs anything.
            if (reply is not null && reply.StartsWith("RESTART ", StringComparison.Ordinal))
            {
                await StopAsync(slot);
                reply = await StartAsync(slot) is null ? await CleanAsync(slot) : null;
            }
            if (reply is not null && reply.StartsWith("CLEAN PASSED", StringComparison.Ordinal)) MarkRan(slot, tests);
            else await StopAsync(slot);
            return reply;
        }));
        if (Array.TrueForAll(replies, r => r is not null && r.StartsWith("CLEAN PASSED", StringComparison.Ordinal))) return true;
        var failed = replies.Select(r => Failed(r) is { } test && int.TryParse(test, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < _testNames.Length ? _testNames[index] : null)
            .OfType<string>().Distinct().Order(StringComparer.Ordinal).ToArray();
        var which = failed.Length > 0 ? Names(failed, "") : "a test outside the filter";
        Console.WriteLine($"warning: {which} failed when {slots.Length} workers ran the rerun's tests side by side with no mutant on, so the survivors rerun one at a time");
        return false;

        // The budget is for each event, so it is the most that one test of the list may take.
        async Task<string?> CleanAsync(WorkerSlot slot)
        {
            var budget = 0;
            foreach (var test in tests) budget = Math.Max(budget, BudgetFor([test], slot.Ran));
            return await SendAsync(slot, $"CLEAN {budget} {ranges}", TimeSpan.FromMilliseconds(Math.Max(30 * 60_000.0, 4 * Predicted(tests, slot.Ran) / 1000.0) + 60_000));
        }

        static string? Failed(string? reply) => reply?.Split(' ') switch
        {
            ["CLEAN", "FAILED", _, var test] => test,
            ["TIMEOUT", var test] => test,
            _ => null,
        };
    }

    // The slots that ran a share of the coverage pass come first (Shares). A slot with no share pays the first-run cost on its first
    // mutant, so such slots join only when the others' warm runs would take longer than that cost.
    (int Runners, double Mean) WarmRunners(IReadOnlyCollection<Mutant> queue, WorkerSlot[] slots)
    {
        var warm = 0;
        while (warm < slots.Length && slots[warm].Ran.Count > 0) warm++;
        var warmMicros = 0L;
        var firstCost = 0L;
        foreach (var mutant in queue)
        {
            var tests = Runs(mutant.Number, _warmTests);
            var best = long.MaxValue;
            foreach (var slot in slots.AsSpan(0, Math.Max(warm, 1))) best = Math.Min(best, Predicted(tests, slot.Ran));
            warmMicros += best;
            firstCost += Math.Max(0, Predicted(tests, _newProcess) - best);
        }
        var runners = warm > 0 && warm < slots.Length && warmMicros / warm <= firstCost / queue.Count ? warm : slots.Length;
        return (runners, warmMicros / (double)queue.Count);
    }

    // The runs that name a test go first, so that a whole run that one of them still needs starts early. Then the longest runs go, so
    // that the workers end together.
    async Task AgainAsync(WorkerSlot[] slots, ConcurrentQueue<(Mutant Mutant, double Seconds, int Test)> again, ConcurrentDictionary<string, bool> settled)
    {
        long Micros((Mutant Mutant, double Seconds, int Test) item) => Predicted(item.Test >= 0 ? FixtureTests(item.Test) : FreshTests(item.Mutant.Number), _newProcess);
        var queue = new ConcurrentQueue<(Mutant Mutant, double Seconds, int Test)>(again.OrderBy(a => a.Test < 0).ThenByDescending(Micros));
        var count = queue.Count;
        var named = queue.Count(a => a.Test >= 0);
        var mean = queue.Average(Micros) / 1e6;
        Console.WriteLine($"Testing {Plural(count, "mutant")}, each in a new worker, since what an earlier run left in a worker, such as a cached value or a static initialiser that ran, can change a result{(named > 0 ? $", {named} of them first with only the fixture of the test that killed {(named == 1 ? "it" : "them")} or didn't finish warm" : "")}: {About(count, _startupMs / 1000.0 + mean, slots.Length)}.");
        var progress = new Progress(count);
        await Task.WhenAll(Array.ConvertAll(slots, slot => Task.Run(async () =>
        {
            while (queue.TryDequeue(out var item))
            {
                var start = Environment.TickCount64;
                var id = item.Mutant.Spec.Id;
                (Result? Result, string? Cold) outcome;
                try { outcome = await RunFreshAsync(slot, item.Mutant, first: item.Test); }
                catch (Exception e) { outcome = (null, $"the run in a new worker failed with {e.GetType().Name}: {e.Message}"); }
                finally { await StopAsync(slot); }
                if (outcome.Result is { } result) _results[id] = result with { Seconds = Earlier(id) + item.Seconds + SecondsSince(start) };
                else _cold[id] = outcome.Cold!;
                settled[id] = true;
                progress.Add(outcome.Result?.Status ?? "COLD");
            }
        })));
    }

    async Task<(string? Reason, int Keep, long Each)> StartWorkersAsync(WorkerSlot[] slots, TestOutcome baseline, TestOutcome? scope, int budget, long memory, HashSet<int> numbers)
    {
        // The first worker runs the heavy tests' share of the coverage pass, and its later starts get the others' limit.
        var heavy = _heavyTests.Length > 0 ? slots[0] : null;
        var started = await Task.WhenAll(Array.ConvertAll(slots, slot => StartAsync(slot, heavy: slot == heavy)));
        if (Array.Find(started, s => s is not null) is { } failure) return ($"the worker didn't start: {failure}", 0, 0);
        _startupMs = slots.Max(s => s.StartupMs);
        foreach (var slot in slots)
        {
            var loaded = Path.Combine(slot.Data, "loaded.txt");
            if (File.Exists(loaded)) _loadedMutants.UnionWith(Array.ConvertAll(File.ReadAllLines(loaded), n => int.Parse(n, NumberStyles.None, CultureInfo.InvariantCulture)));
        }
        var list = TestsFile.Read(Path.Combine(slots[0].Data, "tests.txt"));
        // The cold baselines ran in new workers too, so their tests go by number, when their lists have the same shape.
        TestOutcome[] runs = scope is null ? [baseline] : [scope, baseline];
        if (Array.Exists(runs, r => r.List?.Shape() != _testsHash)) return ("the worker listed the tests differently in the baseline and in the warm workers", 0, 0);
        var count = list.Names.Length;
        var outcomes = new char[count];
        var seconds = new double[count];
        foreach (var run in runs)
        {
            foreach (var (test, (outcome, micros)) in run.Cover!.Tests)
            {
                if (outcomes[test] is '\0' or 'S' || outcome == 'F') outcomes[test] = outcome;
                seconds[test] = Math.Max(seconds[test], micros / 1e6);
            }
        }
        var names = list.Short;
        _testNames = names;
        _testMethods = list.Methods;
        _timesItself = Array.ConvertAll(names, TimesItself);
        _coldOutcomes = outcomes;
        _fixtureOf = list.Fixtures;
        _stateless = list.Stateless;
        _inFilter = new bool[count];
        foreach (var test in baseline.Cover!.Tests.Keys) _inFilter[test] = true;
        var kept = new List<int>();
        for (var i = 0; i < count; i++)
        {
            if (outcomes[i] != '\0') kept.Add(i);
        }
        int[] tests = [.. kept];
        var shares = Shares(tests, list.Fixtures, seconds, slots.Length, _heavyTests);
        var covered = await Task.WhenAll(Array.ConvertAll(slots, slot => CoverTwiceAsync(slot, budget, shares[slot.Number - 1], numbers)));
        if (Array.Find(covered, c => c.Error is not null)?.Error is { } error) return ($"the warm baseline failed: {error}", 0, 0);
        // The time that one worker takes to run the scope.
        _coverSeconds = covered.Sum(c => c.First.Seconds);
        var differ = covered.SelectMany(c => c.Differ).Order().ToArray();
        if (differ.Length > 0)
        {
            var which = Names(Array.ConvertAll(differ, t => names[t]), "");
            if (differ.Length * 20 > tests.Length) return ($"{Plural(differ.Length, "test")} of {tests.Length} gave another result in a worker than in the baseline, such as {which}", 0, 0);
            Console.WriteLine($"warning: {which} gave another result in a worker than in the baseline, so the warm runs leave {(differ.Length == 1 ? "it" : "them")} out, and a survivor whose code {(differ.Length == 1 ? "it runs" : "they run")} runs cold");
        }
        // A test that fails only when it runs again in one process stays in the runs in a new worker, where each test runs once.
        var again = covered.SelectMany(c => c.Again).Order().ToArray();
        if (again.Length > 0)
            Console.WriteLine($"warning: {Names(Array.ConvertAll(again, t => names[t]), "")} {(again.Length == 1 ? "fails when it runs" : "fail when they run")} again in one process, with no mutant on, so the warm runs leave {(again.Length == 1 ? "it" : "them")} out, and a new worker runs each mutant that survives them");
        var leftOut = heavy is null ? differ : differ.Union(Array.FindAll(_heavyTests, t => outcomes[t] != '\0')).Order().ToArray();
        var fresh = leftOut.Length == 0 ? tests : tests.Except(leftOut).ToArray();
        _freshTests = new TestSet(fresh, Ranges(fresh));
        var warm = again.Length == 0 ? fresh : fresh.Except(again).ToArray();
        _warmTests = again.Length == 0 ? _freshTests : new TestSet(warm, Ranges(warm));
        Cover(covered, fresh, leftOut, list.FixtureNames.Length);
        WriteTestTimes(slots);
        // Room for half as much again as after COVER, since a restart pays the first-run cost again. The heavy tests' worker doesn't
        // count, since it starts again past that share. The rerun's baseline can run beside the filter's workers, and takes about as much
        // as one, or as a cold run when it runs the heavy tests.
        var each = slots.Max(s => s == heavy ? 0 : s.WorkingSet);
        var room = each + each / 2;
        var reserve = _rerun || _scopeOnce is null ? 0 : heavy is null ? room : Math.Max(room, _coldEach + _coldEach / 2);
        var keep = (int)Math.Clamp((memory - reserve) / Math.Max(1, room), 1, slots.Length);
        _ceiling = Math.Max(Math.Max(memory / keep, room), 256L << 20);
        foreach (var slot in slots[keep..]) await StopAsync(slot);
        return (null, keep, each);
    }

    // The second pass finds the tests that fail when they run again, and the mutants whose owners change then, such as code whose value a
    // static cache keeps. A test that ran no mutant's code can't change those owners, so it runs once, which saves most of the second pass.
    async Task<Covered> CoverTwiceAsync(WorkerSlot slot, int budget, int[] tests, HashSet<int> numbers)
    {
        var first = await CoverOnceAsync(slot, budget, tests);
        // The first pass is the worker's first command, so no test of an earlier one can be left running.
        if (first.Restart) first.Error = $"worker {slot.Number} stopped at its first COVER, see {Path.Combine(_out, "warm.log")}";
        var retest = first.Error is null ? TestsToCoverAgain(first.File, tests, numbers) : [];
        if (retest.Length == 0) return new(first.Differ, [], (first.File, first.Seconds), (CoverFile.Empty, 0), [], first.Error);
        var second = await CoverOnceAsync(slot, budget, retest);
        if (second.Restart)
        {
            // A test of the first pass ran past its [Timeout], and NUnit left it running, so the worker stopped and ran nothing. With no
            // second pass, a change of the owners can't show, so each mutant whose code the share ran is unstable.
            await StopAsync(slot);
            if (await StartAsync(slot) is { } failure) return new([], [], (first.File, first.Seconds), (CoverFile.Empty, 0), [], $"worker {slot.Number} didn't start again: {failure}");
            return new(first.Differ, [], (first.File, first.Seconds), (CoverFile.Empty, 0), Unstable(first.File, CoverFile.Empty, numbers), null);
        }
        if (second.Error is not null) return new([], [], (first.File, first.Seconds), (CoverFile.Empty, 0), [], second.Error);
        var again = Array.FindAll(second.Differ, t => Array.BinarySearch(first.Differ, t) < 0);
        return new(first.Differ, again, (first.File, first.Seconds), (second.File, second.Seconds), Unstable(first.File, second.File, numbers), null);
    }

    // Code outside the fixtures runs in each pass, so it needs no test of its own.
    int[] TestsToCoverAgain(CoverFile file, int[] tests, HashSet<int> numbers)
    {
        var owners = new HashSet<int>();
        foreach (var (owner, mutant) in file.Hits)
        {
            if (numbers.Contains(mutant)) owners.Add(owner);
        }
        return Array.FindAll(tests, t => owners.Contains(t) || _fixtureOf[t] >= 0 && owners.Contains(-2 - _fixtureOf[t]));
    }

    async Task<(int[] Differ, CoverFile File, double Seconds, bool Restart, string? Error)> CoverOnceAsync(WorkerSlot slot, int budget, int[] tests)
    {
        if (tests.Length == 0) return ([], CoverFile.Empty, 0, false, null);
        var reply = await SendAsync(slot, $"COVER {budget} {Ranges(tests)}", TimeSpan.FromMinutes(30));
        if (reply is not null && reply.StartsWith("RESTART ", StringComparison.Ordinal)) return ([], CoverFile.Empty, 0, true, null);
        if (reply is null || !reply.StartsWith("COVERED ", StringComparison.Ordinal)) return ([], CoverFile.Empty, 0, false, $"worker {slot.Number} replied {reply ?? "nothing"}, see {Path.Combine(_out, "warm.log")}");
        var parts = reply.Split(' ');
        if (parts.Length == 3 && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var workingSet)) slot.WorkingSet = workingSet;
        var seconds = parts.Length == 3 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ? ms / 1000 : 0;
        var file = CoverFile.Read(Path.Combine(slot.Data, "coverage.bin"));
        MarkRan(slot, tests);
        return (Array.FindAll(tests, t => (file.Tests.TryGetValue(t, out var run) ? run.Outcome : 'S') != _coldOutcomes[t]), file, seconds, false, null);
    }

    // The same groups as Shares makes.
    int Group(int test) => _fixtureOf[test] >= 0 ? _fixtureOf[test] : -1 - test;

    void MarkRan(WorkerSlot slot, int[] tests)
    {
        foreach (var test in tests) slot.Ran.Add(Group(test));
    }

    // Each fixture's tests go in one share, so that its one-time set-up runs once. A tie goes to the first share, so the shares with tests
    // come first. The groups with a heavy test go to the first share, whose worker has the heap limit for them.
    static int[][] Shares(int[] tests, int[] fixtureOf, double[] seconds, int count, int[] heavy)
    {
        var totals = new double[count];
        var shares = new List<int>[count];
        for (var k = 0; k < count; k++) shares[k] = [];
        // A test costs at least a millisecond, so that the fixtures of fast tests spread out too.
        var groups = tests.GroupBy(t => fixtureOf[t] >= 0 ? fixtureOf[t] : -1 - t)
            .Select(g => (Tests: g.ToArray(), Seconds: g.Sum(t => Math.Max(seconds[t], 0.001)), Heavy: g.Any(t => Array.BinarySearch(heavy, t) >= 0)));
        foreach (var (groupTests, groupSeconds, isHeavy) in groups.OrderByDescending(g => g.Heavy).ThenByDescending(g => g.Seconds).ThenBy(g => g.Tests[0]))
        {
            var least = 0;
            for (var k = 1; k < count && !isHeavy; k++)
            {
                if (totals[k] < totals[least]) least = k;
            }
            shares[least].AddRange(groupTests);
            totals[least] += groupSeconds;
        }
        return Array.ConvertAll(shares, share =>
        {
            var sorted = share.ToArray();
            Array.Sort(sorted);
            return sorted;
        });
    }

    int[] Unstable(CoverFile first, CoverFile second, HashSet<int> numbers)
    {
        var counted = ByFixture(first.Openers.Concat(second.Openers));
        var one = first.Hits.ToLookup(h => h.Mutant, h => counted(h.Owner));
        var two = second.Hits.ToLookup(h => h.Mutant, h => counted(h.Owner));
        return one.Select(g => g.Key).Union(two.Select(g => g.Key)).Where(m => numbers.Contains(m) && !one[m].ToHashSet().SetEquals(two[m])).ToArray();
    }

    // A runner that runs a fixture's one-time set-up in its first test gives that test's window to the fixture (the openers). The first
    // test can change with the tests that the run has, as in TUnit, so each test of such a fixture counts as its fixture.
    Func<int, int> ByFixture(IEnumerable<int> openers)
    {
        var opened = new HashSet<int>();
        foreach (var test in openers) opened.Add(_fixtureOf[test]);
        return owner => owner >= 0 && _fixtureOf[owner] is >= 0 and var fixture && opened.Contains(fixture) ? -2 - fixture : owner;
    }

    // A mutant whose code also ran in a test that the runs leave out is partial: its survivor runs cold, where that test runs too. So is
    // an unstable mutant when such a test ran any mutant's code, since its tests aren't known.
    void Cover(Covered[] covered, int[] fresh, int[] leftOut, int fixtureCount)
    {
        _covering.Clear();
        _hitOwners.Clear();
        _openers.Clear();
        _partial.Clear();
        _unstable.Clear();
        var left = leftOut.ToHashSet();
        // A skipped test runs no code, so it doesn't cover what its fixture's set-up ran.
        var testsOf = fresh.Concat(leftOut).Where(t => _coldOutcomes[t] != 'S').GroupBy(t => _fixtureOf[t]).ToDictionary(g => g.Key, g => g.ToArray());
        var ownersOf = new Dictionary<int, List<int>>();
        var ranCode = new HashSet<int>();
        foreach (var share in covered)
        {
            _unstable.UnionWith(share.Unstable);
            _openers.UnionWith(share.First.File.Openers);
            foreach (var (owner, mutant) in share.First.File.Hits)
            {
                if (!ownersOf.TryGetValue(mutant, out var owners)) ownersOf.Add(mutant, owners = []);
                owners.Add(owner);
                ranCode.Add(owner);
            }
        }
        (_testMicros, _setupMicros, _outsideMicros) = Times(Array.ConvertAll(covered, c => c.First), new long[_testNames.Length], new long[fixtureCount]);
        (_warmTestMicros, _warmSetupMicros, var warmOutside) = Times(Array.ConvertAll(covered, c => c.Second), (long[])_testMicros.Clone(), (long[])_setupMicros.Clone());
        _warmOutsideMicros = covered.Any(c => c.Second.File.Tests.Count > 0) ? warmOutside : _outsideMicros;
        _beforeMicros = new long[_testNames.Length];
        var beforeFixture = new long[fixtureCount];
        foreach (var share in covered)
        {
            // A worker runs one test at a time, so a share's fixtures ran one after the other, in the order in which they finished, which
            // the [Order] attribute can make another order than the test numbers'.
            var spent = 0L;
            foreach (var (fixture, micros) in share.First.File.Fixtures)
            {
                beforeFixture[fixture] = spent;
                spent += micros;
            }
            foreach (var test in share.First.File.Tests.Keys) _beforeMicros[test] = _fixtureOf[test] is >= 0 and var fixture ? beforeFixture[fixture] : spent;
        }
        foreach (var (mutant, list) in ownersOf)
        {
            var owners = list.Distinct().Order().ToArray();
            _hitOwners.Add(mutant, owners);
            if (Array.BinarySearch(owners, -1) >= 0 || _loadedMutants.Contains(mutant))
            {
                Everywhere(mutant);
                continue;
            }
            var tests = new HashSet<int>();
            foreach (var owner in owners)
            {
                if (owner >= 0) tests.Add(owner);
                else if (testsOf.TryGetValue(-2 - owner, out var fixtureTests)) tests.UnionWith(fixtureTests);
            }
            var covering = tests.Where(t => !left.Contains(t)).Order().ToArray();
            if (covering.Length < tests.Count) _partial.Add(mutant);
            _covering.Add(mutant, covering);
        }
        foreach (var mutant in _loadedMutants)
        {
            if (!_covering.ContainsKey(mutant)) Everywhere(mutant);
        }
        if (Array.Exists(leftOut, t => ranCode.Contains(t) || _fixtureOf[t] >= 0 && ranCode.Contains(-2 - _fixtureOf[t]))) _partial.UnionWith(_unstable);

        void Everywhere(int mutant)
        {
            _covering.Add(mutant, fresh);
            if (leftOut.Length > 0) _partial.Add(mutant);
        }
    }

    // A fixture's time in coverage.bin holds its tests' times, which come off. The time outside every fixture is the framework's own, and
    // the set-up fixtures' one-time set-ups, which each run pays.
    (long[] Tests, long[] Setups, long Outside) Times((CoverFile File, double Seconds)[] passes, long[] tests, long[] setups)
    {
        var outside = 0L;
        foreach (var (file, seconds) in passes)
        {
            if (file.Tests.Count == 0) continue;
            var inFixtures = 0L;
            var ofFixture = new Dictionary<int, long>();
            foreach (var (test, run) in file.Tests)
            {
                tests[test] = run.Micros;
                if (_fixtureOf[test] is >= 0 and var fixture) CollectionsMarshal.GetValueRefOrAddDefault(ofFixture, fixture, out _) += run.Micros;
                else inFixtures += run.Micros;
            }
            foreach (var (fixture, micros) in file.Fixtures)
            {
                setups[fixture] = Math.Max(0, micros - ofFixture.GetValueOrDefault(fixture));
                inFixtures += micros;
            }
            outside = Math.Max(outside, (long)(seconds * 1e6) - inFixtures);
        }
        return (tests, setups, outside);
    }

    // A warm run stops tightly, since its TIMEOUT runs again in a new worker. That run's TIMEOUT is final, so it stops loosely. Slack is in ms.
    const int WarmHungTimes = 10, WarmHungSlack = 2000, FreshHungTimes = 20, FreshHungSlack = 5000;

    // A test's time takes in its fixture's one-time set-up and tear-down, which a runner can run in the window of its first test. A test
    // that times itself gets no limit, since a mutant can make it run much longer before it decides.
    void WriteTestTimes(WorkerSlot[] slots)
    {
        var times = new long[_testMicros.Length];
        for (var test = 0; test < times.Length; test++)
        {
            if (_testMicros[test] > 0 && !_timesItself[test]) times[test] = _testMicros[test] + (_fixtureOf[test] is >= 0 and var fixture ? _setupMicros[fixture] : 0);
        }
        var bytes = MemoryMarshal.AsBytes(times.AsSpan()).ToArray();
        foreach (var slot in slots) File.WriteAllBytes(Path.Combine(slot.Data, "times.bin"), bytes);
    }

    CoveringTest[] Fastest(int[] tests, int count) =>
        tests.OrderBy(t => _testMicros[t]).Take(count).Select(t => new CoveringTest(_testNames[t], Math.Round(_testMicros[t] / 1e6, 3), _testMethods[t].Class, _testMethods[t].Method)).ToArray();

    int[] Covering(int number, TestSet set)
    {
        if (!_covering.TryGetValue(number, out var covering)) return [];
        return ReferenceEquals(covering, set.Tests) ? covering : Array.FindAll(covering, t => Array.BinarySearch(set.Tests, t) >= 0);
    }

    // In the rerun, only the tests outside the filter, which the mutant hasn't survived yet.
    int[] Runs(int number, TestSet set) => Unsurvived(Covering(number, set));

    int[] Unsurvived(int[] tests) => _rerun ? Array.FindAll(tests, t => !_inFilter[t]) : tests;

    // The other tests of a covering test's fixture run too when its class can keep a value, since neither pass shows a value, such as a
    // Lazy field, that one test fills and another reads.
    int[] FreshTests(int number, bool all = false)
    {
        if (all || _unstable.Contains(number) || _once.ContainsKey(number)) return _freshTests.Tests;
        var covering = Covering(number, _freshTests);
        if (ReferenceEquals(covering, _freshTests.Tests)) return covering;
        var fixtures = new HashSet<int>();
        foreach (var test in covering)
        {
            if (_fixtureOf[test] is >= 0 and var fixture && !_stateless[fixture]) fixtures.Add(fixture);
        }
        return Array.FindAll(_freshTests.Tests, t => fixtures.Contains(_fixtureOf[t]) || Array.BinarySearch(covering, t) >= 0);
    }

    // In microseconds. A group that the process didn't run yet takes its first-pass time, which holds the first run's cost, such as JIT,
    // and the most time that a share took before its group, since a static set-up that it needs can be in that time.
    long Predicted(int[] tests, IReadOnlySet<int> ran)
    {
        var micros = ran.Count > 0 ? _warmOutsideMicros : _outsideMicros;
        var before = 0L;
        var fixtures = new HashSet<int>();
        foreach (var test in tests)
        {
            var warm = ran.Contains(Group(test));
            micros += warm ? _warmTestMicros[test] : _testMicros[test];
            if (_fixtureOf[test] is >= 0 and var fixture && fixtures.Add(fixture)) micros += warm ? _warmSetupMicros[fixture] : _setupMicros[fixture];
            if (!warm) before = Math.Max(before, _beforeMicros[test]);
        }
        return micros + before;
    }

    static readonly IReadOnlySet<int> _newProcess = ImmutableHashSet<int>.Empty;

    // In milliseconds. A run in a new worker gets twice as much, so it is also the retry of a warm TIMEOUT.
    int BudgetFor(int[] tests, IReadOnlySet<int> ran)
    {
        var predicted = Predicted(tests, ran) / 1000.0;
        return (int)Math.Min(int.MaxValue, Math.Clamp(4 * predicted, 1500, Math.Max(30_000, 2 * predicted)));
    }

    double Earlier(string id) => _results.TryGetValue(id, out var result) ? result.Seconds : 0;

    async Task<(Result? Result, string? Fresh, string? Cold, int Test)> RunWarmAsync(WorkerSlot slot, Mutant mutant)
    {
        var tests = Runs(mutant.Number, _warmTests);
        // A replay that failed can take a mutant's last tests out of the warm runs after the mutant went in the queue.
        if (tests.Length == 0) return (null, "the warm runs left its tests out", null, -1);
        for (var restarts = 0; ;)
        {
            if (slot.Worker is null && await StartAsync(slot) is { } failure)
            {
                slot.Dead = true;
                return (null, null, $"the worker didn't start again: {failure}", -1);
            }
            // After a start, the tests run for the first time in the process.
            var budget = BudgetFor(tests, slot.Ran);
            var wait = TimeSpan.FromMilliseconds(budget + 60_000.0);
            var reply = await SendAsync(slot, $"RUN {mutant.Number} {budget},0,{WarmHungTimes},{WarmHungSlack} {TestsFor(mutant, tests)}", wait);
            if (reply is not null && reply.StartsWith("RESTART ", StringComparison.Ordinal) && ++restarts <= 3)
            {
                // A test of the last run was left running, so the worker ran nothing.
                await StopAsync(slot);
                continue;
            }
            if (reply is null)
            {
                var crashed = await slot.Worker!.ExitedAsync(2000);
                await StopAsync(slot);
                return (null, crashed ? "the worker crashed" : "it timed out warm", null, -1);
            }
            if (RunReply.Parse(reply) is not { } res)
            {
                await StopAsync(slot);
                return (null, null, $"the worker gave a bad reply: {(reply.Length > 200 ? reply[..200] + " ..." : reply)}", -1);
            }
            slot.WorkingSet = res.WorkingSet;
            if (res.Status == "SURVIVED")
            {
                MarkRan(slot, tests);
                MaySurvive();
            }
            else if (res.Killer >= 0) slot.Ran.Add(Group(res.Killer));
            // A guard throws only in the mutant's code, and a mutant's loop on another thread runs on after the run, so these restart it.
            if (res.Status == "TIMEOUT" || (res.State & 6) != 0) await StopAsync(slot);
            if ((res.State & 4) != 0) return (Rerun(_stackOverflow), null, null, -1);
            // A guard that fired is a timeout, also when the code caught what it threw.
            if (res.Status == "TIMEOUT" || (res.State & 2) != 0) return (null, "it timed out warm", null, res.Killer);
            // The tests that the warm runs left out don't run in a new worker either.
            if (res.Status == "SURVIVED") return _partial.Contains(mutant.Number) ? (null, null, "survived without the tests left out warm", -1) : (null, (res.State & 1) == 0 ? "not reached" : "survived", null, -1);
            // A worker's heap holds what its earlier runs left, so that can make the mutant's run the one that runs out of it.
            if (OutOfHeap(res.Message))
            {
                await StopAsync(slot);
                return (null, "it ran out of memory warm", null, res.Killer);
            }
            if ((res.State & 1) == 0) return (null, "killed, but the mutant's code didn't run", null, res.Killer);
            // A value that the framework made then, such as a TestCaseSource argument, came from the original code, and the clean replay can't
            // show that, since it runs the original code too.
            if (_loadedMutants.Contains(mutant.Number)) return (null, "killed, but its code ran with the mutant off while the framework loaded the tests", null, res.Killer);
            // A one-time tear-down that fails has no test of its own to replay.
            if (res.Killer < 0) return (null, "killed in a one-time tear-down", null, -1);
            var reach = await SendAsync(slot, "REACH", wait);
            if (reach != "REACHED")
            {
                await StopAsync(slot);
                return (null, "killed, but the worker didn't say which tests reached its code", null, res.Killer);
            }
            if (PathChanged(mutant.Number, Path.Combine(slot.Data, "reach.bin"))) return (null, "killed, but a test took another path through its code than in the coverage pass", null, res.Killer);
            var clean = await SendAsync(slot, $"CLEAN {BudgetFor([res.Killer], slot.Ran)} {res.Killer}", wait);
            if (clean is not null && clean.StartsWith("CLEAN PASSED", StringComparison.Ordinal)) return (Rerun(Killed(res), res.Killer), null, null, -1);
            await StopAsync(slot);
            if (clean is not null && clean.StartsWith("CLEAN FAILED", StringComparison.Ordinal)) await CheckReplayAsync(slot, res.Killer);
            return (null, "the replay with no mutant on failed", null, res.Killer);
        }
    }

    // State that an earlier run left can change a test's path, such as a value that one test cached and another reads. worker.cs gives
    // reach.bin's layout, where REACH writes it.
    bool PathChanged(int number, string reachFile)
    {
        var data = MemoryMarshal.Cast<byte, int>(File.ReadAllBytes(reachFile).AsSpan());
        var ran = data.Slice(1, data[0]);
        var reached = data.Slice(2 + data[0], data[1 + data[0]]);
        var at = 2 + data[0] + data[1 + data[0]];
        var counted = ByFixture(_openers.Concat(data.Slice(at + 1, data[at]).ToArray()));
        var hit = new HashSet<int>();
        foreach (var owner in _hitOwners.GetValueOrDefault(number) ?? []) hit.Add(counted(owner));
        var reaches = new HashSet<int>();
        foreach (var owner in reached) reaches.Add(counted(owner));
        foreach (var owner in ran)
        {
            if (hit.Contains(counted(owner)) != reaches.Contains(counted(owner))) return true;
        }
        return false;
    }

    // The tests run in one run of the framework, as cold, since this result is final: a split runs a fixture's one-time set-up twice and
    // changes the framework's order. A kill in a run of one fixture alone counts only when its test then passes with the mutant off, since
    // a test can fail without the fixtures that run before it.
    async Task<(Result? Result, string? Cold)> RunFreshAsync(WorkerSlot slot, Mutant mutant, bool all = false, int first = -1)
    {
        var tests = first >= 0 ? FixtureTests(first) : FreshTests(mutant.Number, all);
        if (tests.Length == 0) return (null, "the tests that run its code were left out warm");
        // A test with a time limit of its own, such as 10 s, fails at that limit when the mutant stops what it waits for. A cold run's
        // limit lets it fail, so this run's limit does too, since the two must give the same result. But a loop keeps a core busy, and a
        // wait doesn't, so a busy run stops sooner.
        var warmLimit = BudgetFor(tests, _newProcess);
        var budget = (int)Math.Min(int.MaxValue, Math.Max(2L * warmLimit, 1000L * ShortestLimit));
        var busy = Math.Min(budget, Math.Max(warmLimit, 1000 * BusyLimit));
        var ready = TimeSpan.FromMilliseconds(budget + 4.0 * _startupMs + 10_000);
        if (await StartAsync(slot, mutant.Number, ready) is { } failure) return (null, $"a new worker couldn't run it: {failure}");
        var reply = await SendAsync(slot, $"RUN {mutant.Number} {budget},{busy},{FreshHungTimes},{FreshHungSlack} {Ranges(tests)}", TimeSpan.FromMilliseconds(budget + 60_000.0));
        if (reply is null) return (Rerun(await slot.Worker!.ExitedAsync(2000) ? new("CRASHED", "the test host crashed", [], 0) : TimedOut(budget)), null);
        if (RunReply.Parse(reply) is not { } res) return (null, $"the worker gave a bad reply: {(reply.Length > 200 ? reply[..200] + " ..." : reply)}");
        if ((res.State & 4) != 0) return (Rerun(_stackOverflow), null);
        var reached = (res.State & 1) != 0 || _loadedMutants.Contains(mutant.Number);
        var timedOut = res.Status == "TIMEOUT" || (res.State & 2) != 0;
        if (first >= 0 && (res.Status == "SURVIVED" || !reached)) return await FullRunAsync(allTests: false);
        // The mutant's code didn't run, so the failure or the hang came from elsewhere, such as a test that clashed with a run beside it.
        // A cold run, which runs each test of the filter, decides.
        if (res.Status != "SURVIVED" && !reached) return (null, $"its {(timedOut ? "TIMEOUT" : "kill")} in a new worker didn't run its code");
        if (timedOut) return (Rerun(TimedOut(res.Ms > 0 ? (int)res.Ms : budget, res.Killer, res.Ms > 0 && res.Ms < budget - 1000) with { Reached = (res.State & 1) != 0 }, res.Killer), null);
        if (res.Status != "SURVIVED")
        {
            // A second run in this worker can't reach code that runs once in a process, so a once mutant has no better kill.
            var better = res.Killer >= 0 && !_once.ContainsKey(mutant.Number) ? await BetterKillAsync(slot, mutant, tests, res.Killer) : null;
            if (better is null && first >= 0 && (res.Killer < 0 || !await PassesAsync(slot, res.Killer))) return await FullRunAsync(allTests: false);
            return (FreshKill(better ?? res), null);
        }
        MaySurvive();
        // The tests that the runs leave out don't run in a new worker either.
        if (_partial.Contains(mutant.Number)) return (null, "survived without the tests left out warm");
        // The covering tests ran its code in the coverage pass but not in a new process, so another fixture made that happen, such as by
        // state that it left or a thread that a test left running. Then all the tests run, as for an unstable mutant.
        if (!reached && !ReferenceEquals(tests, _freshTests.Tests)) return await FullRunAsync(allTests: true);
        MarkRan(slot, tests);
        return (await LongerAsync(slot, mutant) ?? new("SURVIVED", mutant.Spec.Bug, [], 0, (res.State & 1) != 0), null);

        async Task<(Result? Result, string? Cold)> FullRunAsync(bool allTests)
        {
            await StopAsync(slot);
            return await RunFreshAsync(slot, mutant, allTests);
        }
    }

    async Task<bool> PassesAsync(WorkerSlot slot, int test)
    {
        var budget = BudgetFor([test], slot.Ran);
        return await SendAsync(slot, $"CLEAN {budget} {test}", TimeSpan.FromMilliseconds(budget + 60_000.0)) is { } clean && clean.StartsWith("CLEAN PASSED", StringComparison.Ordinal);
    }

    Result FreshKill(RunReply kill)
    {
        var killed = Killed(kill);
        if (OutOfHeap(kill.Message) && WorkerHeapLimit() is > 0 and var limit) killed = killed with { Detail = $"{killed.Detail}{OutOfHeapNote}{limit >> 20} MB" };
        return Rerun(killed, kill.Killer);
    }

    int[] FixtureTests(int test) => _fixtureOf[test] is >= 0 and var fixture && !_stateless[fixture] ? Array.FindAll(_freshTests.Tests, t => _fixtureOf[t] == fixture) : [test];

    // A run in a new worker stops at its first failure in the framework's order, which can be a test that times itself or one that the
    // spec doesn't expect. A warm run tries the expected tests first and those that time themselves last.
    async Task<RunReply?> BetterKillAsync(WorkerSlot slot, Mutant mutant, int[] tests, int killer)
    {
        var expected = mutant.Spec.Expect is { } expect ? SplitNames(expect) : [];
        bool IsExpected(int test) => expected.Length > 0 && Named(_testNames[test], expected);
        if (IsExpected(killer) || expected.Length == 0 && !_timesItself[killer]) return null;
        var wanted = Array.FindAll(tests, t => IsExpected(t) || _timesItself[killer] && !_timesItself[t]);
        if (wanted.Length == 0) return null;
        var budget = (int)Math.Min(int.MaxValue, 2L * BudgetFor(wanted, slot.Ran));
        var wait = TimeSpan.FromMilliseconds(budget + 60_000.0);
        if (await SendAsync(slot, $"RUN {mutant.Number} {budget} {TestsFor(mutant, wanted)}", wait) is not { } reply
            || RunReply.Parse(reply) is not { Status: "KILLED", Killer: >= 0 } better || (better.State & 7) != 1) return null;
        return await PassesAsync(slot, better.Killer) ? better : null;
    }

    // The replay with the mutant off shows when the original code fails in a longer run too. The replay with it on shows a test that
    // gives its own seed, which CsCheck's replay doesn't change, and a test of threads that fails only now and then.
    async Task<Result?> LongerAsync(WorkerSlot slot, Mutant mutant)
    {
        // A value that code run once in a process makes reaches each test that reads it, and an unstable mutant's tests aren't known, so
        // these run all the tests that can run again in one process.
        var tests = _once.ContainsKey(mutant.Number) || _unstable.Contains(mutant.Number) ? Unsurvived(_warmTests.Tests) : Runs(mutant.Number, _warmTests);
        if (tests.Length == 0 || 10 * Predicted(tests, slot.Ran) > 60_000_000 || !File.Exists(Path.Combine(slot.Directory, "CsCheck.dll"))) return null;
        var budget = (int)Math.Min(int.MaxValue, 10L * BudgetFor(tests, slot.Ran));
        var wait = TimeSpan.FromMilliseconds(budget + 60_000.0);
        if (!IsIter(await SendAsync(slot, "ITER 10", wait))) return null;
        var reply = await SendAsync(slot, $"RUN {mutant.Number} {budget} {TestsFor(mutant, tests)}", wait);
        if (reply is null || RunReply.Parse(reply) is not { Status: "KILLED", Killer: >= 0 } res || (res.State & 2) != 0 || CsCheckSeed(res.Message) is not { } seed) return null;
        var killer = res.Killer;
        if (!IsIter(await SendAsync(slot, $"ITER 1 {seed}", wait))) return null;
        var again = await SendAsync(slot, $"RUN {mutant.Number} {BudgetFor([killer], slot.Ran)} {killer}", wait);
        if (again is null || RunReply.Parse(again) is not { Status: "KILLED", Killer: var replayed } || replayed != killer) return null;
        var killed = Killed(res);
        var kill = Rerun(killed with { Detail = killed.Detail + ", with 10 times CsCheck's iterations" }, killer);
        if (await CleanAsync() == true) return kill;
        // What the mutant left in this process, such as a value in a static cache, can fail the replay, so a new worker replays it too.
        await StopAsync(slot);
        if (await StartAsync(slot) is not null || !IsIter(await SendAsync(slot, $"ITER 1 {seed}", wait))) return null;
        var clean = await CleanAsync();
        if (clean == true) return kill;
        if (clean == false) WarnSeed(_testNames[killer], seed);
        return null;

        async Task<bool?> CleanAsync() => await SendAsync(slot, $"CLEAN {BudgetFor([killer], slot.Ran)} {killer}", wait) switch
        {
            { } passed when passed.StartsWith("CLEAN PASSED", StringComparison.Ordinal) => true,
            { } failed when failed.StartsWith("CLEAN FAILED", StringComparison.Ordinal) => false,
            _ => null,
        };
        static bool IsIter(string? reply) => reply is not null && reply.StartsWith("ITER ", StringComparison.Ordinal) && reply != "ITER 0";
    }

    // The worker puts the seed last when the message is long (EventXml.Message in worker.cs).
    static string? CsCheckSeed(string message)
    {
        const string key = "Set seed: \"";
        var at = message.LastIndexOf(key, StringComparison.Ordinal);
        if (at < 0) return null;
        var seed = message.AsSpan(at + key.Length);
        var end = seed.IndexOf('"');
        if (end <= 0) return null;
        seed = seed[..end];
        foreach (var c in seed)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-') return null;
        }
        return seed.ToString();
    }

    Result TimedOut(int milliseconds, int test = -1, bool busy = false) =>
        new("TIMEOUT", $"no result in {milliseconds / 1000.0:0.#} s{(busy ? " with a core busy" : "")}{(test >= 0 ? " from " + _testNames[test] : "")}", [], 0);

    Result Rerun(Result result, int killer = -1) => _rerun && (killer < 0 || !_inFilter[killer]) ? result with { Detail = result.Detail + ", outside the filter" } : result;

    // The stack guard is in the mutant's code.
    static readonly Result _stackOverflow = new("CRASHED", "a stack overflow, which the mutant's stack guard stopped", [], 0, Reached: true);

    Result Killed(RunReply res)
    {
        var reached = (res.State & 1) != 0;
        if (res.Killer < 0) return new("KILLED", "by " + OutsideTests(res.Message), [], 0, reached);
        var killer = _testNames[res.Killer];
        return new("KILLED", "by " + killer, [killer], 0, reached);
    }

    // A failure outside every test, such as a one-time tear-down that throws, has no test of its own, so its message names the fixture.
    static string OutsideTests(string message) => "the " + (message.IndexOf(": ", StringComparison.Ordinal) is > 0 and var colon ? message[..colon] : "one-time tear-down");

    // A replay can fail from what the mutant left, or because the test fails alone or when it runs again in one process. So a new worker
    // runs the test alone and then again, with no mutant on. A run in a new worker keeps the test, since each test runs there once.
    async Task CheckReplayAsync(WorkerSlot slot, int test)
    {
        if (!_replayChecked.TryAdd(test, true)) return;
        var started = await StartAsync(slot) is null;
        for (var run = 0; run < 2; run++)
        {
            var budget = BudgetFor([test], slot.Ran);
            var reply = started ? await SendAsync(slot, $"CLEAN {budget} {test}", TimeSpan.FromMilliseconds(budget + 60_000.0)) : null;
            if (reply is not null && reply.StartsWith("CLEAN PASSED", StringComparison.Ordinal))
            {
                slot.Ran.Add(Group(test));
                continue;
            }
            await StopAsync(slot);
            if (reply is null || !reply.StartsWith("CLEAN FAILED", StringComparison.Ordinal))
            {
                // A worker that didn't start, a restart or a timeout tells nothing about the test, so a later replay that fails checks it.
                _replayChecked.TryRemove(test, out _);
                return;
            }
            lock (_replayChecked)
            {
                var tests = Array.FindAll(_warmTests.Tests, t => t != test);
                _warmTests = new TestSet(tests, Ranges(tests));
            }
            Console.WriteLine($"warning: {_testNames[test]} fails {(run == 0 ? "when it runs alone" : "when it runs again in one process")}, with no mutant on, so the warm runs leave it out, and a new worker runs each mutant that survives them");
            return;
        }
    }

    // The expected tests go first, so that one of them is the first failure when one fails. The tests that time themselves go last, so
    // that a kill by one of them shows that the others passed.
    string TestsFor(Mutant mutant, int[] tests)
    {
        var expected = mutant.Spec.Expect is { } expect ? SplitNames(expect) : [];
        var first = expected.Length == 0 ? [] : Array.FindAll(tests, t => Named(_testNames[t], expected));
        var last = Array.FindAll(tests, t => _timesItself[t] && Array.BinarySearch(first, t) < 0);
        var others = Array.FindAll(tests, t => Array.BinarySearch(first, t) < 0 && Array.BinarySearch(last, t) < 0);
        return string.Join(" / ", Array.FindAll([first, others, last], list => list.Length > 0).Select(Ranges));
    }

    async Task<string?> StartAsync(WorkerSlot slot, int first = 0, TimeSpan? ready = null, bool heavy = false)
    {
        var log = Path.Combine(_out, $"{slot.Name}{slot.Number}.{++slot.Starts}.log");
        var start = Environment.TickCount64;
        slot.Ran.Clear();
        try { slot.Worker = Worker.Start(_dotnet, slot.Directory, slot.Data, _testAssembly, first, _switchedNames, log, WorkerEnvironment(heavy)); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { return $"{e.Message}, see {log}"; }
        var reply = await slot.Worker.ReadAsync(ready ?? TimeSpan.FromMinutes(10));
        slot.StartupMs = Environment.TickCount64 - start;
        WarmLog(slot, first == 0 ? "(start)" : $"(start with {first})", reply);
        if (reply is null || !reply.StartsWith("READY ", StringComparison.Ordinal))
        {
            await StopAsync(slot);
            return $"{(reply is not null && reply.StartsWith("FAIL ", StringComparison.Ordinal) ? reply[5..] : "it gave no reply")}, see {log}";
        }
        // Tests go by their number in the list, so each worker's list must have the first one's shape.
        if (TestsFile.Read(Path.Combine(slot.Data, "tests.txt")).Shape() != _testsHash)
        {
            await StopAsync(slot);
            // With the mutant on, a test case source can make another number of tests.
            return first == 0 ? "the worker listed the tests differently in two workers" : "the tests are other tests with the mutant on";
        }
        return null;
    }

    static async Task StopAsync(WorkerSlot slot)
    {
        slot.Ran.Clear();
        if (slot.Worker is not { } worker) return;
        slot.Worker = null;
        await worker.DisposeAsync();
    }

    async Task<string?> SendAsync(WorkerSlot slot, string command, TimeSpan wait)
    {
        var reply = await slot.Worker!.SendAsync(command, wait);
        WarmLog(slot, command, reply);
        return reply;
    }

    void WarmLog(WorkerSlot slot, string command, string? reply)
    {
        var line = $"{SecondsSince(_warmStart),9:0.000} {slot.Name}{slot.Number}.{slot.Starts} {(command.Length > 200 ? command[..200] + " ..." : command)} => {reply ?? "(no reply)"}";
        lock (_warmLog)
        {
            _warmWriter ??= new StreamWriter(Path.Combine(_out, "warm.log"), append: true, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
            _warmWriter.WriteLine(line);
        }
    }

    const string NUnitSeedFile = "nunit_random_seed.tmp";

    // A heap limit holds only the GC heap, and each process's native memory comes on top. At 85%, the 8 copies of a baseline that
    // filled their shares left a 31 GB machine so low on memory that Claude Code stopped the run.
    static long MemoryBudget()
    {
        GC.Collect();
        return Math.Max(256L << 20, (long)(0.75 * _machineMemory) - GC.GetGCMemoryInfo().MemoryLoadBytes);
    }

    // With a heap limit, such as DOTNET_GCHeapHardLimit or the 75% that the runtime gives a process in a container, the GC gives that
    // limit as the total, but its high-load threshold stays a share of the whole, and the memory in use stays the machine's.
    static readonly long _machineMemory = MachineMemory();

    static long MachineMemory()
    {
        var info = GC.GetGCMemoryInfo();
        return GC.GetConfigurationVariables().GetValueOrDefault("GCHighMemPercent") is long percent and > 0 and <= 100
            ? Math.Max(info.TotalAvailableMemoryBytes, info.HighMemoryLoadThresholdBytes / percent * 100)
            : info.TotalAvailableMemoryBytes;
    }

    // dotnet test gives the runsettings to the test host, so the workers take them too. The NUnit settings are the two that give the
    // tests their names and random values.
    void ReadRunSettings(string testDirectory)
    {
        XElement? root = null;
        // A runsettings file that doesn't load fails the baseline, which says why.
        if (_runSettings is not null && !_mtp && File.Exists(_runSettings))
        {
            try { root = XDocument.Load(_runSettings).Root; }
            catch (System.Xml.XmlException) { }
        }
        // As in the test host: VSTest keeps the first value of a variable given twice. The NUnit adapter skips a parameter with no name or
        // value, and its dictionary holds only the first value of a name given twice.
        foreach (var variable in root?.Element("RunConfiguration")?.Element("EnvironmentVariables")?.Elements() ?? []) _workerEnvironment.TryAdd(variable.Name.LocalName, variable.Value);
        _workerParameters = (root?.Element("TestRunParameters")?.Elements("Parameter") ?? [])
            .Where(p => p.Attribute("name") is not null && p.Attribute("value") is not null).DistinctBy(p => p.Attribute("name")!.Value)
            .Select(p => Line(p.Attribute("name")!.Value, p.Attribute("value")!.Value)).ToArray();
        if (!File.Exists(Path.Combine(testDirectory, "nunit.framework.dll"))) return;

        // NUnit makes its random values, such as those that [Random] puts in the tests' names, from one seed. The adapter takes it from the
        // runsettings, or else from the file that its discovery leaves beside the tests. A new seed tests other values than those that passed
        // in the baseline, so every worker takes the project's seed, or else 0, which makes each run of a spec test the same values.
        var nunit = root?.Element("NUnit");
        var seed = Seed(nunit?.Element("RandomSeed")?.Value);
        if (seed is null && File.Exists(Path.Combine(testDirectory, NUnitSeedFile))) seed = Seed(File.ReadAllText(Path.Combine(testDirectory, NUnitSeedFile)));
        var randomSeed = Line("RandomSeed", (seed ?? 0).ToString(CultureInfo.InvariantCulture));
        _workerSettings = nunit?.Element("DefaultTestNamePattern")?.Value is { Length: > 0 } pattern ? [randomSeed, Line("DefaultTestNamePattern", pattern)] : [randomSeed];

        static int? Seed(string? text) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seed) ? seed : null;
        static string Line(string name, string value) => Escape(name) + "\t" + Escape(value);
        static string Escape(string text) => text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
    }

    static string Ranges(int[] sorted)
    {
        var text = new StringBuilder();
        for (var i = 0; i < sorted.Length;)
        {
            var end = i;
            while (end + 1 < sorted.Length && sorted[end + 1] == sorted[end] + 1) end++;
            if (text.Length > 0) text.Append(' ');
            text.Append(sorted[i]);
            if (end > i) text.Append('-').Append(sorted[end]);
            i = end + 1;
        }
        return text.ToString();
    }

    static async Task Settle(Task task)
    {
        try { await task; }
        catch (Exception) { }
    }
}

// worker.cs gives coverage.bin's layout, where COVER writes it.
sealed record CoverFile(Dictionary<int, (char Outcome, long Micros)> Tests, (int Owner, int Mutant)[] Hits, (int Fixture, long Micros)[] Fixtures, int[] Openers)
{
    public static readonly CoverFile Empty = new([], [], [], []);

    public static CoverFile Read(string path)
    {
        var data = MemoryMarshal.Cast<byte, long>(File.ReadAllBytes(path).AsSpan());
        var at = 0;
        var tests = new Dictionary<int, (char, long)>((int)data[at]);
        for (var count = (int)data[at++]; count > 0; count--, at += 2) tests[(int)(data[at] & 0xFFFFFFFF)] = ((data[at] >> 32) switch { 1 => 'P', 2 => 'F', _ => 'S' }, data[at + 1]);
        var hits = new (int, int)[(int)data[at++]];
        for (var i = 0; i < hits.Length; i++, at++) hits[i] = ((int)(data[at] >> 32), (int)data[at]);
        var fixtures = new (int, long)[(int)data[at++]];
        for (var i = 0; i < fixtures.Length; i++, at += 2) fixtures[i] = ((int)data[at], data[at + 1]);
        var openers = new int[(int)data[at++]];
        for (var i = 0; i < openers.Length; i++, at++) openers[i] = (int)data[at];
        return new(tests, hits, fixtures, openers);
    }
}

sealed record Covered(int[] Differ, int[] Again, (CoverFile File, double Seconds) First, (CoverFile File, double Seconds) Second, int[] Unstable, string? Error);

sealed record TestsFile(string[] FixtureNames, string[] Names, int[] Fixtures, (string Class, string Method)[] Methods, (int Test, string Name, string Value)[] Traits, bool[] Stateless, string[] Short)
{
    public static TestsFile Read(string path)
    {
        var lines = File.ReadAllLines(path);
        var at = 0;
        var fixtureNames = Section('F', Unescape);
        var tests = Section('T', line => (Fixture: int.Parse(line.AsSpan(0, line.IndexOf('\t')), CultureInfo.InvariantCulture), Name: Unescape(line[(line.IndexOf('\t') + 1)..])));
        var methods = Section('M', line => (Unescape(line[..line.IndexOf('\t')]), Unescape(line[(line.IndexOf('\t') + 1)..])));
        if (methods.Length != tests.Length) throw new RunException($"{path} gives {methods.Length} test methods for {tests.Length} tests");
        var traits = Section('P', line => line.Split('\t') is [var test, var name, var value] ? (int.Parse(test, CultureInfo.InvariantCulture), Unescape(name), Unescape(value)) : throw new RunException($"{path} has a trait line with no test, name and value"));
        var stateless = new bool[fixtureNames.Length];
        foreach (var fixture in Section('S', line => int.Parse(line, NumberStyles.None, CultureInfo.InvariantCulture))) stateless[fixture] = true;
        var names = Array.ConvertAll(tests, t => t.Name);
        var fixtures = Array.ConvertAll(tests, t => t.Fixture);
        var short_ = new string[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            var fixture = fixtures[i] >= 0 ? fixtureNames[fixtures[i]] + "." : "";
            short_[i] = fixture.Length > 0 && names[i].StartsWith(fixture, StringComparison.Ordinal) ? names[i][fixture.Length..] : names[i];
        }
        return new(fixtureNames, names, fixtures, methods, traits, stateless, short_);

        T[] Section<T>(char letter, Func<string, T> parse)
        {
            if (at >= lines.Length || lines[at].Length < 2 || lines[at][0] != letter) throw new RunException($"{path} has no {letter} section where it should");
            var count = int.Parse(lines[at++].AsSpan(2), CultureInfo.InvariantCulture);
            var items = new T[count];
            for (var i = 0; i < count; i++) items[i] = parse(lines[at++]);
            return items;
        }
    }

    public string MethodName(int test) => Methods[test].Class + "." + Methods[test].Method;

    public bool Named(int test, string[] names) => names.Length > 0 && (MutantRun.Matches(Short[test], names) || MutantRun.Matches(MethodName(test), names));

    public Dictionary<string, (string Class, string Method)> MethodNames()
    {
        var methods = new Dictionary<string, (string Class, string Method)>(StringComparer.Ordinal);
        for (var i = 0; i < Short.Length; i++) methods.TryAdd(Short[i], Methods[i]);
        return methods;
    }

    // Commands give tests by their number, so every worker's list must have this shape. Names aren't in it, since a test's name can hold a
    // value that differs in each run, such as the time.
    public string Shape()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < Names.Length; i++) hash.AppendData(Encoding.UTF8.GetBytes($"{Fixtures[i]}\t{Methods[i].Class}\t{Methods[i].Method}\n"));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // A name keeps to its line, with \\, \r, \n and \t for a backslash, a line break and a tab.
    public static string Unescape(string text)
    {
        if (!text.Contains('\\')) return text;
        var name = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i + 1 == text.Length) name.Append(text[i]);
            else name.Append(text[++i] switch { 'r' => '\r', 'n' => '\n', 't' => '\t', var c => c });
        }
        return name.ToString();
    }
}

// The worker picks the tests from its own list, so a filter in dotnet test's syntax means the same for every framework.
sealed class TestFilter
{
    readonly Func<TestsFile, int, bool> _matches;

    TestFilter(Func<TestsFile, int, bool> matches) => _matches = matches;

    public bool Matches(TestsFile list, int test) => _matches(list, test);

    public static TestFilter Parse(string text)
    {
        var at = 0;
        var filter = Or();
        if (at < text.Length) throw Error($"{text[at]} where it should end");
        return new(filter);

        Func<TestsFile, int, bool> Or()
        {
            var left = And();
            while (Next('|'))
            {
                var (first, second) = (left, And());
                left = (list, test) => first(list, test) || second(list, test);
            }
            return left;
        }

        Func<TestsFile, int, bool> And()
        {
            var left = Term();
            while (Next('&'))
            {
                var (first, second) = (left, Term());
                left = (list, test) => first(list, test) && second(list, test);
            }
            return left;
        }

        Func<TestsFile, int, bool> Term()
        {
            if (Next('('))
            {
                var group = Or();
                return Next(')') ? group : throw Error("a ( with no )");
            }
            var property = Read(inProperty: true);
            if (at == text.Length || text[at] is '&' or '|' or ')')
                return property.Length > 0 ? Condition("FullyQualifiedName", "~", property) : throw Error("an empty condition");
            var operation = text[at] is '=' or '~' ? text[at].ToString() : text.AsSpan(at).StartsWith("!=") || text.AsSpan(at).StartsWith("!~") ? text.Substring(at, 2) : throw Error($"{text[at]} where =, !=, ~ or !~ should be");
            at += operation.Length;
            var value = Read(inProperty: false);
            return property.Length == 0 || value.Length == 0 ? throw Error($"a condition with no {(property.Length == 0 ? "property" : "value")}") : Condition(property, operation, value);
        }

        string Read(bool inProperty)
        {
            var read = new StringBuilder();
            for (; at < text.Length; at++)
            {
                var c = text[at];
                if (c == '\\' && at + 1 < text.Length) c = text[++at];
                else if (c is '&' or '|' or '(' or ')' || inProperty && (c is '=' or '~' || c == '!' && at + 1 < text.Length && text[at + 1] is '=' or '~')) break;
                read.Append(c);
            }
            return read.ToString().Trim();
        }

        bool Next(char c)
        {
            while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
            if (at == text.Length || text[at] != c) return false;
            at++;
            return true;
        }

        RunException Error(string what) => new($"the filter {text} has {what}, at character {at + 1}");
    }

    static Func<TestsFile, int, bool> Condition(string property, string operation, string value)
    {
        Func<string, bool> test = operation[^1] == '=' ? v => v.Equals(value, StringComparison.OrdinalIgnoreCase) : v => v.Contains(value, StringComparison.OrdinalIgnoreCase);
        return operation[0] == '!' ? (list, i) => !Values(list, i, property).Any(test) : (list, i) => Values(list, i, property).Any(test);
    }

    static IEnumerable<string> Values(TestsFile list, int test, string property) => property.ToUpperInvariant() switch
    {
        "FULLYQUALIFIEDNAME" => [list.MethodName(test), list.Names[test]],
        "NAME" => [list.Methods[test].Method, list.Short[test]],
        "DISPLAYNAME" => [list.Short[test], list.Names[test]],
        "CLASSNAME" => [list.Methods[test].Class],
        "CATEGORY" or "TESTCATEGORY" => Traits(list, test, n => n.Equals("Category", StringComparison.OrdinalIgnoreCase) || n.Equals("TestCategory", StringComparison.OrdinalIgnoreCase)),
        _ => Traits(list, test, n => n.Equals(property, StringComparison.OrdinalIgnoreCase)),
    };

    // The traits are in the order of their tests.
    static IEnumerable<string> Traits(TestsFile list, int test, Func<string, bool> named)
    {
        var traits = list.Traits;
        var lo = 0;
        var hi = traits.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (traits[mid].Test < test) lo = mid + 1;
            else hi = mid;
        }
        for (var i = lo; i < traits.Length && traits[i].Test == test; i++)
        {
            if (named(traits[i].Name)) yield return traits[i].Value;
        }
    }
}

// Commands and replies go over a named pipe, and stdout and stderr go to the log. So nothing that a test writes can look like a
// reply. Stdin closes at once, so that a test, or a process that it starts, reads nothing.
sealed class Worker : IAsyncDisposable
{
    readonly Process _process;
    readonly NamedPipeServerStream _pipe;
    readonly Task _connected;
    readonly StreamWriter _input;
    readonly StreamReader _output;
    readonly StreamWriter _log;
    bool _logClosed;
    // A busy worker doesn't read QUIT, so DisposeAsync kills it at once.
    volatile bool _busy = true;

    Worker(Process process, NamedPipeServerStream pipe, Task connected, StreamWriter log)
    {
        _process = process;
        _pipe = pipe;
        _connected = connected;
        // Not AutoFlush, which would flush before the worker connects.
        _input = new StreamWriter(pipe, new UTF8Encoding(false), 1 << 16, leaveOpen: true) { NewLine = "\n" };
        _output = new StreamReader(pipe, new UTF8Encoding(false), false, 1 << 16, leaveOpen: true);
        _log = log;
    }

    // The test project's runtimeconfig.json and deps.json make assemblies and native libraries resolve as they do under dotnet test.
    // The pipe has buffers, so that a write doesn't wait for the worker to read it.
    public static Worker Start(string dotnet, string slot, string data, string testAssembly, int first, string[] libraries, string log, IReadOnlyDictionary<string, string> environment)
    {
        var stem = Path.Combine(slot, Path.GetFileNameWithoutExtension(testAssembly));
        var name = "cscheck-" + Guid.NewGuid().ToString("N");
        // A fault after the log opens leaves no process, pipe or file open, since a worker would hold the slot's files.
        var writer = new StreamWriter(log) { AutoFlush = true };
        NamedPipeServerStream? pipe = null;
        Process? process = null;
        try
        {
            pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1 << 16, 1 << 16);
            var connected = pipe.WaitForConnectionAsync();
            var info = new ProcessStartInfo(dotnet, ["exec", "--runtimeconfig", stem + ".runtimeconfig.json", "--depsfile", stem + ".deps.json", Path.Combine(slot, MutantRun.WorkerAssembly + ".dll"), Path.Combine(slot, testAssembly), name, data, first.ToString(CultureInfo.InvariantCulture), .. libraries])
            {
                WorkingDirectory = slot,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            MutantRun.SetEnvironment(info);
            foreach (var (key, value) in environment) info.Environment[key] = value;
            process = Process.Start(info) ?? throw new InvalidOperationException($"couldn't start {dotnet}");
            process.StandardInput.Close();
            var worker = new Worker(process, pipe, connected, writer);
            process.OutputDataReceived += (_, e) => worker.Log(e.Data);
            process.ErrorDataReceived += (_, e) => worker.Log(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return worker;
        }
        catch
        {
            if (process is not null)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception) { }
                process.Dispose();
            }
            pipe?.Dispose();
            writer.Dispose();
            throw;
        }
    }

    void Log(string? line)
    {
        if (line is null) return;
        lock (_log)
        {
            if (!_logClosed) _log.WriteLine(line);
        }
    }

    public async Task<string?> SendAsync(string command, TimeSpan timeout)
    {
        _busy = true;
        try
        {
            await _input.WriteLineAsync(command);
            await _input.FlushAsync();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { return null; }
        return await ReadAsync(timeout);
    }

    public async Task<string?> ReadAsync(TimeSpan timeout)
    {
        try
        {
            // A worker that exits before it connects ends the wait at once, not at the timeout.
            if (!_connected.IsCompleted && await Task.WhenAny(_connected, _process.WaitForExitAsync()).WaitAsync(timeout) != _connected) return null;
            var line = await _output.ReadLineAsync().WaitAsync(timeout);
            if (line is not null) _busy = false;
            return line;
        }
        catch (Exception e) when (e is TimeoutException or IOException or ObjectDisposedException or InvalidOperationException) { return null; }
    }

    // This never throws, since it runs in finally blocks.
    public async ValueTask DisposeAsync()
    {
        try
        {
            // Each wait also lets the last lines of the log arrive.
            if (_process.HasExited) await ExitedAsync(5000);
            else
            {
                if (!_busy && _pipe.IsConnected)
                {
                    try { await QuitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                    catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException) { }
                }
                if (_busy || !await ExitedAsync(5000))
                {
                    _process.Kill(entireProcessTree: true);
                    await ExitedAsync(5000);
                }
            }
        }
        // Kill throws AggregateException when it can't stop a process of the tree, and others when the process ended first.
        catch (Exception) { }
        finally
        {
            try { await _pipe.DisposeAsync(); }
            catch (Exception) { }
            lock (_log)
            {
                _logClosed = true;
                _log.Dispose();
            }
            _process.Dispose();
        }
    }

    async Task QuitAsync()
    {
        await _input.WriteLineAsync("QUIT");
        await _input.FlushAsync();
    }

    // WaitForExitAsync also waits for the output to close, which a process that a test started can hold open after the worker exits.
    public async Task<bool> ExitedAsync(int milliseconds)
    {
        using var timeout = new CancellationTokenSource(milliseconds);
        try
        {
            await _process.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (OperationCanceledException) { return _process.HasExited; }
    }
}

// Roslyn loads from csc's folder, so that it reads each language version as csc does, unless that copy is older than the package.
// Once an assembly loads, it can't load from another folder, so the script runs its entry point again in a load context of its own.
// The context can load Roslyn only after UseCompiler, so no code that runs before it may name a Roslyn type. The rule applies to
// fields, records, signatures, the locals of async methods, and each method that the JIT could inline into one of them.
static class SdkRoslyn
{
    const string Key = "cscheck:compiler-directory";

    public static int? Enter(string[] args)
    {
        var self = typeof(SdkRoslyn).Assembly;
        if (AssemblyLoadContext.GetLoadContext(self) != AssemblyLoadContext.Default) return null;
        var copy = new Context().LoadFromAssemblyPath(self.Location);
        return (int)copy.EntryPoint!.Invoke(null, BindingFlags.DoNotWrapExceptions, null, [args], null)!;
    }

    public static void UseCompiler(string compiler) => AppContext.SetData(Key, Path.GetDirectoryName(compiler));

    sealed class Context() : AssemblyLoadContext("cscheck")
    {
        bool? _fromSdk;

        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name is not ("Microsoft.CodeAnalysis" or "Microsoft.CodeAnalysis.CSharp")) return null;
            var directory = AppContext.GetData(Key) as string ?? throw new InvalidOperationException($"{name.Name} was needed before the compiler's folder was known");
            _fromSdk ??= File.Exists(Path.Combine(directory, "Microsoft.CodeAnalysis.dll")) && File.Exists(Path.Combine(directory, "Microsoft.CodeAnalysis.CSharp.dll"))
                && AssemblyName.GetAssemblyName(Path.Combine(directory, "Microsoft.CodeAnalysis.dll")).Version >= name.Version;
            return _fromSdk.Value ? LoadFromAssemblyPath(Path.Combine(directory, name.Name + ".dll")) : null;
        }
    }
}

sealed record SwitchRequest(Library Library, string[] GeneratedFiles, string Folder, int Offset, MutantEdit[] Edits, Func<string, (string Text, Encoding Encoding)> Read, StringComparer Paths);

sealed record SwitchOutcome(string?[] Verdicts, int[] Numbers, int Count, (int Index, string Path)[] Replaced, string SwitchClass, string? Problem, string?[] Once)
{
    public static SwitchOutcome Failed(int mutants, string problem) => new(new string?[mutants], new int[mutants], 0, [], "", problem, new string?[mutants]);
}

// Each public method takes and gives no Roslyn type and is never inlined, so that no method that runs before UseCompiler names one.
static class Analysis
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string?[] Risks(Edit[] edits, string[] mutatedTexts, Library[] libraries, StringComparer paths)
    {
        var trees = new Trees(paths);
        var risks = new string?[edits.Length];
        for (var k = 0; k < edits.Length; k++)
        {
            var (root, parse) = trees.Root(edits[k], libraries[k]);
            risks[k] = Risk(root, mutatedTexts[k], edits[k].Index, edits[k].Length, parse);
        }
        return risks;
    }

    // Line ends become \n, so that a checkout with CRLF gives the same hash. The full name holds namespaces, outer types and type
    // parameter counts, so that the same text in two types of one name gives two hashes. Two sites of an everySite mutant in one
    // member would have the same hash, so each adds its number among them.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Place[] Places(Edit[] edits, Library[] libraries, StringComparer paths)
    {
        var trees = new Trees(paths);
        var texts = new string[edits.Length];
        var members = new (string Name, string Type)[edits.Length];
        var sites = new Dictionary<(string Of, string Text), int>();
        for (var k = 0; k < edits.Length; k++)
        {
            var (edit, library) = (edits[k], libraries[k]);
            var (root, _) = trees.Root(edit, library);
            var span = edit.Length > 0 ? new TextSpan(edit.Index, edit.Length) : new TextSpan(Math.Max(0, edit.Index - 1), 1);
            var (name, fullName, type, scope) = MemberOf(root.FindNode(span, getInnermostNodeForTie: true), span, type => trees.Declarations(type, edit.File, library));
            members[k] = (name, type);
            texts[k] = string.Join('\0', fullName, string.Join('\n', Array.ConvertAll(scope, s => Lf(s.ToString()))), Lf(edit.Spec.Find), Lf(edit.Spec.Replace));
            if (edit.Spec.SiteOf is { } of) CollectionsMarshal.GetValueRefOrAddDefault(sites, (of, texts[k]), out _)++;
        }
        var numbered = new Dictionary<(string Of, string Text), int>();
        var places = new Place[edits.Length];
        for (var k = 0; k < edits.Length; k++)
        {
            var (edit, (name, type)) = (edits[k], members[k]);
            var site = edit.Spec.SiteOf is { } of && sites[(of, texts[k])] > 1 ? ++CollectionsMarshal.GetValueRefOrAddDefault(numbered, (of, texts[k]), out _) : 0;
            var text = site > 0 ? $"{texts[k]}\0site {site}" : texts[k];
            places[k] = new Place(name, edit.Text.AsSpan(0, edit.Index).Count('\n') + 1, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 4), type);
        }
        return places;

        static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    sealed class Trees(StringComparer paths)
    {
        readonly Dictionary<Library, CSharpParseOptions> _options = new(ReferenceEqualityComparer.Instance);
        readonly Dictionary<string, SyntaxNode> _roots = new(paths);
        readonly Dictionary<Library, Dictionary<string, List<(int Index, TypeDeclarationSyntax Type)>>> _partials = new(ReferenceEqualityComparer.Instance);

        public (SyntaxNode Root, CSharpParseOptions Options) Root(Edit edit, Library library)
        {
            var parse = Options(library);
            if (!_roots.TryGetValue(edit.File, out var root)) _roots.Add(edit.File, root = CSharpSyntaxTree.ParseText(edit.Text, parse).GetRoot());
            return (root, parse);
        }

        CSharpParseOptions Options(Library library)
        {
            if (!_options.TryGetValue(library, out var parse)) _options.Add(library, parse = CSharpCommandLineParser.Default.Parse(library.Arguments, library.Directory, sdkDirectory: null).ParseOptions);
            return parse;
        }

        public TypeDeclarationSyntax[] Declarations(TypeDeclarationSyntax type, string file, Library library)
        {
            if (!type.Modifiers.Any(SyntaxKind.PartialKeyword)) return [type];
            if (!_partials.TryGetValue(library, out var partials)) _partials.Add(library, partials = Partials(library));
            var name = FullName(type);
            var own = Partial(type.SyntaxTree.GetRoot()).Where(t => FullName(t) == name);
            var others = partials.GetValueOrDefault(name) ?? [];
            var at = library.SourceIndexes.GetValueOrDefault(file, -1);
            return [.. others.Where(d => d.Index < at).Select(d => d.Type).Concat(own).Concat(others.Where(d => d.Index > at).Select(d => d.Type))];
        }

        Dictionary<string, List<(int Index, TypeDeclarationSyntax Type)>> Partials(Library library)
        {
            var found = new Dictionary<string, List<(int, TypeDeclarationSyntax)>>(StringComparer.Ordinal);
            foreach (var (source, index) in library.SourceIndexes.OrderBy(s => s.Value))
            {
                if (!_roots.TryGetValue(source, out var root))
                {
                    if (!File.Exists(source)) continue;
                    var text = MutantRun.ReadSource(source).Text;
                    if (!text.Contains("partial", StringComparison.Ordinal)) continue;
                    root = CSharpSyntaxTree.ParseText(text, Options(library)).GetRoot();
                }
                foreach (var type in Partial(root)) (CollectionsMarshal.GetValueRefOrAddDefault(found, FullName(type), out _) ??= []).Add((index, type));
            }
            return found;
        }

        static IEnumerable<TypeDeclarationSyntax> Partial(SyntaxNode root) =>
            root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax).OfType<TypeDeclarationSyntax>().Where(t => t.Modifiers.Any(SyntaxKind.PartialKeyword));
    }

    // With no counts, the name matches the type that candidates.cs gives.
    static string FullName(BaseTypeDeclarationSyntax type, bool counts = true) => string.Join('.', type.AncestorsAndSelf().Select(a => a switch
    {
        TypeDeclarationSyntax { TypeParameterList.Parameters.Count: > 0 and var count } t when counts => $"{t.Identifier.ValueText}`{count}",
        BaseTypeDeclarationSyntax t => t.Identifier.ValueText,
        BaseNamespaceDeclarationSyntax n => n.Name.ToString(),
        _ => null,
    }).OfType<string>().Reverse());

    // The names must match those of uncovered.cs and candidates.cs.
    static (string Name, string FullName, string Type, SyntaxNode[] Scope) MemberOf(SyntaxNode node, TextSpan span, Func<TypeDeclarationSyntax, TypeDeclarationSyntax[]> declarations)
    {
        foreach (var ancestor in node.AncestorsAndSelf())
        {
            var member = ancestor switch
            {
                MethodDeclarationSyntax m => m.Identifier.ValueText,
                ConstructorDeclarationSyntax => "ctor",
                DestructorDeclarationSyntax => "Finalize",
                PropertyDeclarationSyntax p => p.Initializer is { } initializer && initializer.Span.Contains(span) ? "ctor" : p.Identifier.ValueText,
                IndexerDeclarationSyntax => "this",
                EventDeclarationSyntax e => e.Identifier.ValueText,
                OperatorDeclarationSyntax o => OperatorName(o),
                ConversionOperatorDeclarationSyntax c => c.ImplicitOrExplicitKeyword.IsKind(SyntaxKind.ImplicitKeyword) ? "op_Implicit" : c.CheckedKeyword.IsKind(SyntaxKind.CheckedKeyword) ? "op_CheckedExplicit" : "op_Explicit",
                FieldDeclarationSyntax or EventFieldDeclarationSyntax or PrimaryConstructorBaseTypeSyntax or ParameterListSyntax { Parent: TypeDeclarationSyntax } => "ctor",
                GlobalStatementSyntax => "Main",
                _ => null,
            };
            if (member is null) continue;
            SyntaxNode[] scope = member switch
            {
                "ctor" when ancestor.FirstAncestorOrSelf<TypeDeclarationSyntax>() is { } type => ConstructionOf(declarations(type)),
                "Main" when ancestor.Parent is CompilationUnitSyntax unit => [.. unit.Members.OfType<GlobalStatementSyntax>()],
                _ => [ancestor],
            };
            var owner = TypeOf(ancestor);
            return ($"{owner?.Identifier.ValueText ?? "Program"}.{member}", $"{(owner is null ? "Program" : FullName(owner))}.{member}", owner is null ? "Program" : FullName(owner, counts: false), scope);
        }
        return TypeOf(node) is { } holder ? (holder.Identifier.ValueText, FullName(holder), FullName(holder, counts: false), [holder]) : ("", "", "", [node.SyntaxTree.GetRoot()]);

        static BaseTypeDeclarationSyntax? TypeOf(SyntaxNode node) => node.FirstAncestorOrSelf<BaseTypeDeclarationSyntax>(t => t.Identifier.ValueText.Length > 0);
    }

    static SyntaxNode[] ConstructionOf(TypeDeclarationSyntax[] declarations)
    {
        var scope = new List<SyntaxNode>();
        foreach (var type in declarations)
        {
            if (type.ParameterList is { } parameters) scope.Add(parameters);
            if (type.BaseList?.Types.FirstOrDefault(t => t is PrimaryConstructorBaseTypeSyntax) is { } primaryBase) scope.Add(primaryBase);
            foreach (var member in type.Members)
            {
                if (member is ConstructorDeclarationSyntax or BaseFieldDeclarationSyntax or PropertyDeclarationSyntax { Initializer: not null }) scope.Add(member);
            }
        }
        return [.. scope];
    }

    // A C# 14 instance ++ or -- has no parameter.
    static string OperatorName(OperatorDeclarationSyntax o)
    {
        var text = o.OperatorToken.Text;
        var name = (text, o.ParameterList.Parameters.Count) switch
        {
            ("+", 1) => "UnaryPlus",
            ("-", 1) => "UnaryNegation",
            ("++" or "--", 0) => _operators[text] + "Assignment",
            _ => _operators.GetValueOrDefault(text, text),
        };
        return o.CheckedKeyword.IsKind(SyntaxKind.CheckedKeyword) ? "op_Checked" + name : "op_" + name;
    }

    static readonly Dictionary<string, string> _operators = new()
    {
        { "+", "Addition" }, { "-", "Subtraction" }, { "*", "Multiply" }, { "/", "Division" }, { "%", "Modulus" },
        { "&", "BitwiseAnd" }, { "|", "BitwiseOr" }, { "^", "ExclusiveOr" }, { "<<", "LeftShift" }, { ">>", "RightShift" }, { ">>>", "UnsignedRightShift" },
        { "==", "Equality" }, { "!=", "Inequality" }, { "<", "LessThan" }, { ">", "GreaterThan" }, { "<=", "LessThanOrEqual" }, { ">=", "GreaterThanOrEqual" },
        { "!", "LogicalNot" }, { "~", "OnesComplement" }, { "++", "Increment" }, { "--", "Decrement" }, { "true", "True" }, { "false", "False" },
        { "+=", "AdditionAssignment" }, { "-=", "SubtractionAssignment" }, { "*=", "MultiplicationAssignment" }, { "/=", "DivisionAssignment" },
        { "%=", "ModulusAssignment" }, { "&=", "BitwiseAndAssignment" }, { "|=", "BitwiseOrAssignment" }, { "^=", "ExclusiveOrAssignment" },
        { "<<=", "LeftShiftAssignment" }, { ">>=", "RightShiftAssignment" }, { ">>>=", "UnsignedRightShiftAssignment" },
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static SwitchOutcome Switch(SwitchRequest request)
    {
        var library = request.Library;
        var mutants = request.Edits.Length;
        var source = LibraryCompilation.Create(library.Arguments, library.Directory, Path.GetFileNameWithoutExtension(library.AssemblyFileName), request.GeneratedFiles,
            path => request.Read(path) is var (text, encoding) ? SourceText.From(text, encoding) : null!, request.Paths);
        if (source.Problems.Length > 0) return SwitchOutcome.Failed(mutants, $"Roslyn read its csc arguments with an error: {source.Problems[0]}");
        var files = new Dictionary<string, SwitchFile>(request.Paths);
        foreach (var edit in request.Edits)
        {
            if (!files.ContainsKey(edit.File) && source.Trees.TryGetValue(edit.File, out var tree)) files.Add(edit.File, new SwitchFile(tree.FilePath, tree));
        }
        var switchClass = Path.Combine(request.Folder, SwitchClass.FileName);
        string SwitchedPath(int index, string path) => Path.Combine(request.Folder, index.ToString(CultureInfo.InvariantCulture), Path.GetFileName(path));
        var plan = Switcher.Plan(source.Compilation, source.ParseOptions, files, request.Edits, SwitchedPath, switchClass, new ParallelOptions(), request.Paths, source.WarningsAreErrors);
        var count = 0;
        foreach (var number in plan.Numbers) count = Math.Max(count, number);
        var once = new string?[mutants];
        for (var i = 0; i < mutants; i++)
        {
            if (plan.Verdict[i] is not null) continue;
            var file = files[request.Edits[i].File];
            foreach (var body in plan.Classified[i].Bodies) once[i] ??= file.Slots[body.Slot].Once;
        }
        if (plan.Files.Length == 0) return new(plan.Verdict, plan.Numbers, count, [], switchClass, null, once);
        var mutated = new Dictionary<int, SyntaxTree>();
        for (var i = 0; i < mutants; i++)
        {
            if (plan.Verdict[i] is null) mutated.Add(plan.Numbers[i], plan.Classified[i].Mutated!);
        }
        var problems = new string?[plan.Files.Length];
        Parallel.For(0, plan.Files.Length, k =>
        {
            var found = SwitchChecks.RoundTrip(plan.Files[k].File, plan.Files[k], n => mutated[n], limit: 1);
            if (found.Count > 0) problems[k] = $"{Path.GetFileName(plan.Files[k].File.Path)}: {found[0]}";
        });
        if (Array.Find(problems, p => p is not null) is { } problem) return SwitchOutcome.Failed(mutants, $"the rewrite failed its check, in {problem}");
        Directory.CreateDirectory(request.Folder);
        File.WriteAllText(switchClass, SwitchClass.Source(plan.Largest, request.Offset, source.ParseOptions.LanguageVersion, SwitchClass.SeesNotNullIfNotNull(source.Compilation)), new UTF8Encoding(false));
        var replaced = new (int Index, string Path)[plan.Files.Length];
        for (var k = 0; k < plan.Files.Length; k++)
        {
            var file = plan.Files[k];
            var original = Path.GetFullPath(file.File.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(file.Tree.FilePath)!);
            File.WriteAllText(file.Tree.FilePath, file.Tree.GetText().ToString(), request.Read(original).Encoding);
            replaced[k] = (library.SourceIndexes[original], file.Tree.FilePath);
        }
        return new(plan.Verdict, plan.Numbers, count, replaced, switchClass, null, once);
    }

    static string? Risk(SyntaxNode root, string mutatedText, int start, int length, CSharpParseOptions options)
    {
        // An edit at the very end of the file starts past its last character.
        if (root.FindTrivia(Math.Min(start, Math.Max(0, root.FullSpan.End - 1))).IsKind(SyntaxKind.DisabledTextTrivia)) return "is in code an #if leaves out of this build, so it changes nothing";
        if (SyntaxFactory.AreEquivalent(root, CSharpSyntaxTree.ParseText(mutatedText, options).GetRoot(), topLevel: false)) return "only changes whitespace or comments, so it changes nothing";
        var span = Changed(root.SyntaxTree.GetText(), mutatedText, start, length);
        // The ; that a change ends with belongs to its declaration or statement. So only the text before it counts, as when an arrow
        // body becomes { }.
        if (root.FindToken(span.End - 1) is { RawKind: (int)SyntaxKind.SemicolonToken } semicolon && semicolon.SpanStart > span.Start && span.End >= semicolon.Span.End)
            span = TextSpan.FromBounds(span.Start, semicolon.SpanStart);
        var node = root.FindNode(span, getInnermostNodeForTie: true);
        if (node.FirstAncestorOrSelf<ParameterSyntax>() is { Default: { } value } parameter && value.Span.IntersectsWith(span)
            && parameter.Parent?.Parent is BaseMethodDeclarationSyntax or IndexerDeclarationSyntax or DelegateDeclarationSyntax or TypeDeclarationSyntax && !IsPrivate(parameter.Parent.Parent))
            return "changes a parameter's default value, which C# compiles into each caller, so calls from the tests keep the old one";
        if (node.FirstAncestorOrSelf<FieldDeclarationSyntax>() is { } field && field.Modifiers.Any(SyntaxKind.ConstKeyword) && !IsPrivate(field))
            return "changes a const, which C# compiles into each caller, so the tests and other libraries keep the old value";
        if (node.FirstAncestorOrSelf<EnumMemberDeclarationSyntax>() is { Parent: EnumDeclarationSyntax enumDeclaration } && !IsPrivate(enumDeclaration))
            return "changes an enum member's value, which C# compiles into each caller, so the tests keep the old one";
        return node.AncestorsAndSelf().Any(a => a is BlockSyntax or ArrowExpressionClauseSyntax or EqualsValueClauseSyntax or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax or GlobalStatementSyntax or AttributeListSyntax)
            ? null
            : "is outside a method body, and the tests aren't recompiled, so a changed signature fails when they run";
    }

    // A find can hold more than its change, so that it is unique. The text that it shares with its replace at either end isn't part
    // of the change.
    static TextSpan Changed(SourceText text, string mutated, int start, int length)
    {
        var replaced = mutated.Length - text.Length + length;
        var prefix = 0;
        while (prefix < length && prefix < replaced && text[start + prefix] == mutated[start + prefix]) prefix++;
        var suffix = 0;
        while (suffix < length - prefix && suffix < replaced - prefix && text[start + length - 1 - suffix] == mutated[start + replaced - 1 - suffix]) suffix++;
        var from = start + prefix;
        var to = start + length - suffix;
        return from < to ? TextSpan.FromBounds(from, to) : new TextSpan(Math.Max(0, from - 1), 1);
    }

    // Only its own library uses a private member, and the run compiles that library again, so a mutant there takes full effect.
    static bool IsPrivate(SyntaxNode declaration) => declaration is MemberDeclarationSyntax member
        && (member.Modifiers.Any(SyntaxKind.PrivateKeyword) && !member.Modifiers.Any(SyntaxKind.ProtectedKeyword)
            || !member.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword) || m.IsKind(SyntaxKind.InternalKeyword) || m.IsKind(SyntaxKind.ProtectedKeyword))
                && member.Parent is TypeDeclarationSyntax and not InterfaceDeclarationSyntax);
}

// Only Analysis calls into the switched build below, so its code can name Roslyn types.

enum BodyShape : byte { Block, Arrow, PropertyArrow, Initializer }

enum BodyEnd : byte { Value, Void, Iterator }

readonly record struct Slot(SyntaxNode Owner, SyntaxNode Body, TextSpan Region, BodyShape Shape, TypeSyntax? Type = null)
{
    public string? Once => Owner switch
    {
        ConstructorDeclarationSyntax constructor when constructor.Modifiers.Any(SyntaxKind.StaticKeyword) => "a static constructor runs once in a process",
        VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax declaration } when declaration.Modifiers.Any(SyntaxKind.StaticKeyword) => "a static initialiser runs once in a process",
        PropertyDeclarationSyntax property when Shape == BodyShape.Initializer && property.Modifiers.Any(SyntaxKind.StaticKeyword) => "a static initialiser runs once in a process",
        _ => null,
    };

    public int Start => Body switch
    {
        BlockSyntax block => block.OpenBraceToken.Span.End,
        ArrowExpressionClauseSyntax arrow => arrow.ArrowToken.Span.End,
        _ => Body.SpanStart,
    };
}

static class BodySlots
{
    public static Slot[] Of(SyntaxNode root)
    {
        var slots = new List<Slot>();
        Collect(root, slots);
        return [.. slots];
    }

    // Member bodies never nest, so the walk doesn't go into them. A property's initialiser comes after its accessors, so the slots stay
    // in text order.
    static void Collect(SyntaxNode node, List<Slot> slots)
    {
        foreach (var child in node.ChildNodes())
        {
            switch (child)
            {
                case BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax:
                    Collect(child, slots);
                    break;
                case BaseMethodDeclarationSyntax { Body: var body, ExpressionBody: var arrow } when (body ?? (SyntaxNode?)arrow) is { } methodBody:
                    slots.Add(SlotOf(child, methodBody)!.Value);
                    break;
                case PropertyDeclarationSyntax { ExpressionBody: { } propertyArrow }:
                    slots.Add(SlotOf(child, propertyArrow)!.Value);
                    break;
                case IndexerDeclarationSyntax { ExpressionBody: { } indexerArrow }:
                    slots.Add(SlotOf(child, indexerArrow)!.Value);
                    break;
                case BasePropertyDeclarationSyntax { AccessorList: { } accessors } declaration:
                    foreach (var accessor in accessors.Accessors)
                    {
                        if ((accessor.Body ?? (SyntaxNode?)accessor.ExpressionBody) is { } accessorBody) slots.Add(SlotOf(accessor, accessorBody)!.Value);
                    }
                    if (declaration is PropertyDeclarationSyntax { Initializer.Value: var value } property && InitializerOf(property, value) is { } propertySlot) slots.Add(propertySlot);
                    break;
                case BaseFieldDeclarationSyntax field:
                    foreach (var variable in field.Declaration.Variables)
                    {
                        if (variable.Initializer is { Value: var initial } && InitializerOf(variable, initial) is { } fieldSlot) slots.Add(fieldSlot);
                    }
                    break;
            }
        }
    }

    public static Slot? InitializerOf(SyntaxNode owner, ExpressionSyntax value) => owner switch
    {
        VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Parent: BaseFieldDeclarationSyntax field } declaration } when InitializerProblem(field, declaration.Type, value) is null
            => new(owner, value, value.Span, BodyShape.Initializer, declaration.Type),
        PropertyDeclarationSyntax property when InitializerProblem(property, property.Type, value) is null => new(owner, value, value.Span, BodyShape.Initializer, property.Type),
        _ => null,
    };

    // As<T> can't take a ref struct or a pointer type. An array initialiser's copies need the array type in the declaration.
    // A table's rows are often in #region blocks, which a copy of the whole value can hold. CopyProblem sends a value with only one
    // end of a #region cold.
    public static string? InitializerProblem(MemberDeclarationSyntax member, TypeSyntax type, ExpressionSyntax value) =>
        member.Modifiers.Any(SyntaxKind.ConstKeyword) ? "const"
        : member.Parent is TypeDeclarationSyntax { Modifiers: var modifiers } && modifiers.Any(SyntaxKind.RefKeyword) ? "an initialiser in a ref struct"
        : type.DescendantNodesAndSelf().Any(n => n is PointerTypeSyntax or FunctionPointerTypeSyntax) ? "an initialiser of a pointer type"
        : !Seats.Copyable(value, regions: true) ? "an initialiser that declares a variable or holds a directive other than #region"
        : value is InitializerExpressionSyntax && ArrayOf(type) is null ? "an array initialiser whose type isn't an array type"
        : null;

    public static ArrayTypeSyntax? ArrayOf(TypeSyntax type) => type switch
    {
        ArrayTypeSyntax array => array,
        NullableTypeSyntax { ElementType: ArrayTypeSyntax array } => array,
        _ => null,
    };

    static Slot? SlotOf(SyntaxNode owner, SyntaxNode body) => (owner, body) switch
    {
        (BaseMethodDeclarationSyntax method, BlockSyntax block) when block == method.Body => new(owner, body, block.Span, BodyShape.Block),
        (BaseMethodDeclarationSyntax method, ArrowExpressionClauseSyntax arrow) when arrow == method.ExpressionBody => new(owner, body, Region(arrow, method.SemicolonToken), BodyShape.Arrow),
        (AccessorDeclarationSyntax accessor, BlockSyntax block) when block == accessor.Body && accessor.Parent?.Parent is BasePropertyDeclarationSyntax => new(owner, body, block.Span, BodyShape.Block),
        (AccessorDeclarationSyntax accessor, ArrowExpressionClauseSyntax arrow) when arrow == accessor.ExpressionBody && accessor.Parent?.Parent is BasePropertyDeclarationSyntax => new(owner, body, Region(arrow, accessor.SemicolonToken), BodyShape.Arrow),
        (PropertyDeclarationSyntax property, ArrowExpressionClauseSyntax arrow) when arrow == property.ExpressionBody => new(owner, body, Region(arrow, property.SemicolonToken), BodyShape.PropertyArrow),
        (IndexerDeclarationSyntax indexer, ArrowExpressionClauseSyntax arrow) when arrow == indexer.ExpressionBody => new(owner, body, Region(arrow, indexer.SemicolonToken), BodyShape.PropertyArrow),
        _ => null,
    };

    // The text before the body must be the same in both trees.
    public static Slot? At(SyntaxNode root, Slot original)
    {
        if (original.Shape == BodyShape.Initializer)
            return root.FindToken(original.Region.Start).GetPreviousToken() is { RawKind: (int)SyntaxKind.EqualsToken, Parent: EqualsValueClauseSyntax { Value: var value, Parent: { } holder } }
                && value.SpanStart == original.Region.Start && holder.RawKind == original.Owner.RawKind ? InitializerOf(holder, value) : null;
        var body = root.FindToken(original.Region.Start).Parent;
        return body is not null && body.SpanStart == original.Region.Start
            && body.Parent is { } owner && owner.RawKind == original.Owner.RawKind && SlotOf(owner, body) is { } slot && Aligned(slot.Shape, original.Shape) ? slot : null;
    }

    // The switched build writes an arrow as a block. So a block and an arrow align, as when a mutant makes void M() => x(); into
    // void M() { }.
    public static bool Aligned(BodyShape a, BodyShape b) => a == b || a is BodyShape.Block or BodyShape.Arrow && b is BodyShape.Block or BodyShape.Arrow;

    static TextSpan Region(ArrowExpressionClauseSyntax arrow, SyntaxToken semicolon) =>
        TextSpan.FromBounds(arrow.SpanStart, semicolon.IsMissing ? arrow.Span.End : semicolon.Span.End);

    // A switch case must not fall through. A body that returns a value can't reach its end.
    public static BodyEnd End(Slot slot) => slot switch
    {
        { Shape: BodyShape.PropertyArrow or BodyShape.Initializer } => BodyEnd.Value,
        { Owner: AccessorDeclarationSyntax accessor } => accessor.Keyword.IsKind(SyntaxKind.GetKeyword) ? IteratorOr(slot.Body, BodyEnd.Value) : BodyEnd.Void,
        { Owner: ConstructorDeclarationSyntax or DestructorDeclarationSyntax } => BodyEnd.Void,
        { Owner: MethodDeclarationSyntax method } => IteratorOr(slot.Body, ReturnsNothing(method.ReturnType, method.Modifiers) ? BodyEnd.Void : BodyEnd.Value),
        { Owner: OperatorDeclarationSyntax op } => IteratorOr(slot.Body, ReturnsNothing(op.ReturnType, op.Modifiers) ? BodyEnd.Void : BodyEnd.Value),
        _ => IteratorOr(slot.Body, BodyEnd.Value),
    };

    // A yield is a statement, so the walk doesn't go into expressions. A local function's yield makes only that function an iterator.
    static BodyEnd IteratorOr(SyntaxNode body, BodyEnd end) =>
        body is BlockSyntax && body.DescendantNodes(n => n is StatementSyntax and not LocalFunctionStatementSyntax or SwitchSectionSyntax or CatchClauseSyntax or FinallyClauseSyntax or ElseClauseSyntax)
            .Any(n => n is YieldStatementSyntax) ? BodyEnd.Iterator : end;

    // A local function keeps each copy in a method of its own, so the switched method stays small for the JIT and for csc. It takes
    // the member's parameters under the same names, which needs C# 8. It can't hold an iterator's or an async method's body, set a
    // readonly field, or use a struct's this.
    public static string? InlineReason(Slot slot, BodyEnd end, LanguageVersion version)
    {
        if (slot.Shape == BodyShape.Initializer) return "an initialiser";
        var member = Member(slot);
        if (version < LanguageVersion.CSharp8) return "the language version is before C# 8";
        if (end == BodyEnd.Iterator) return "an iterator";
        if (member.Modifiers.Any(SyntaxKind.AsyncKeyword)) return "an async method";
        if (slot.Owner is ConstructorDeclarationSyntax or DestructorDeclarationSyntax || slot.Owner is AccessorDeclarationSyntax accessor && accessor.Keyword.IsKind(SyntaxKind.InitKeyword))
            return "a constructor or an init accessor";
        if (member.Parent is ExtensionBlockDeclarationSyntax) return "an extension member";
        foreach (var parameter in Parameters(slot))
        {
            if (parameter.Identifier.IsKind(SyntaxKind.ArgListKeyword)) return "__arglist";
        }
        if (!IsStatic(slot) && member.Parent is not (ClassDeclarationSyntax or RecordDeclarationSyntax { ClassOrStructKeyword.RawKind: not (int)SyntaxKind.StructKeyword }))
            return "an instance member of a struct or an interface";
        return null;
    }

    static MemberDeclarationSyntax Member(Slot slot) => slot.Owner as MemberDeclarationSyntax ?? (MemberDeclarationSyntax)slot.Owner.Parent!.Parent!;

    public static bool IsStatic(Slot slot) => Member(slot).Modifiers.Any(SyntaxKind.StaticKeyword);

    public static SeparatedSyntaxList<ParameterSyntax> Parameters(Slot slot) => Member(slot) switch
    {
        BaseMethodDeclarationSyntax method => method.ParameterList.Parameters,
        IndexerDeclarationSyntax indexer => indexer.ParameterList.Parameters,
        _ => default,
    };

    public static (string Returns, bool ByRef, TypeSyntax? Value) LocalSignature(Slot slot)
    {
        var member = Member(slot);
        if (slot.Owner is AccessorDeclarationSyntax accessor && !accessor.Keyword.IsKind(SyntaxKind.GetKeyword))
            return ("void", false, ((BasePropertyDeclarationSyntax)member).Type);
        var type = member switch
        {
            MethodDeclarationSyntax method => method.ReturnType,
            OperatorDeclarationSyntax op => op.ReturnType,
            ConversionOperatorDeclarationSyntax conversion => conversion.Type,
            BasePropertyDeclarationSyntax property => property.Type,
            _ => throw new InvalidOperationException($"no local function for a {member.Kind()}"),
        };
        return (type.ToString(), type is RefTypeSyntax, null);
    }

    public static bool ReturnsNothing(TypeSyntax type, SyntaxTokenList modifiers) =>
        type is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword }
        || modifiers.Any(SyntaxKind.AsyncKeyword) && (type switch { QualifiedNameSyntax q => q.Right, AliasQualifiedNameSyntax a => a.Name, _ => type }) is not GenericNameSyntax;

    // Each mutant gets a copy of the body, so an #if or a #region that the body holds must also end in it.
    public static string? CopyProblem(Slot slot)
    {
        if (!slot.Owner.ContainsDirectives) return null;
        foreach (var trivia in slot.Owner.DescendantTrivia(slot.Region))
        {
            if (trivia.GetStructure() is DirectiveTriviaSyntax directive && slot.Region.Contains(trivia.Span)
                && directive.GetRelatedDirectives().Exists(d => !slot.Region.Contains(d.Span)))
                return "its body holds part of an #if or a #region";
        }
        return null;
    }

    // A stray break, goto case or goto default doesn't compile alone. In the rewrite's own switch it compiles, so the whole check
    // wouldn't see it.
    public static bool HasStrayJump(Slot slot)
    {
        foreach (var node in slot.Body.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
        {
            var inSwitchOnly = node.IsKind(SyntaxKind.GotoCaseStatement) || node.IsKind(SyntaxKind.GotoDefaultStatement);
            if (!inSwitchOnly && node is not BreakStatementSyntax) continue;
            var held = false;
            for (var parent = node.Parent; !held && parent is not null && parent != slot.Body; parent = parent.Parent)
                held = parent is SwitchStatementSyntax || !inSwitchOnly && parent is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax;
            if (!held) return true;
        }
        return false;
    }
}

sealed class SwitchFile
{
    public SwitchFile(string path, SyntaxTree tree)
    {
        Path = path;
        Tree = tree;
        Text = tree.GetText();
        var root = tree.GetRoot();
        Slots = BodySlots.Of(root);
        Ends = Array.ConvertAll(Slots, BodySlots.End);
        var version = ((CSharpParseOptions)tree.Options).LanguageVersion;
        InlineReasons = new string?[Slots.Length];
        for (var i = 0; i < Slots.Length; i++) InlineReasons[i] = BodySlots.InlineReason(Slots[i], Ends[i], version);
        // A #line path can't hold a quote or a line break. The rewrite's own #line directives would clash with the file's.
        Cold = path.AsSpan().IndexOfAny('"', '\n', '\r') >= 0 ? "its path can't go in a #line directive"
            : root.GetFirstDirective(d => d is LineDirectiveTriviaSyntax or LineSpanDirectiveTriviaSyntax) is not null ? "its file has #line directives"
            : null;
    }

    public string Path { get; }
    public SyntaxTree Tree { get; }
    public SourceText Text { get; }
    public Slot[] Slots { get; }
    public BodyEnd[] Ends { get; }
    public string?[] InlineReasons { get; }
    public string? Cold { get; }
}

sealed record ChangedBody(int Slot, TextSpan Original, TextSpan Mutated, Slot MutatedSlot);

sealed record Classified(string? Cold, ChangedBody[] Bodies, SyntaxTree? Mutated)
{
    public static Classified ColdFor(string reason) => new(reason, [], null);
}

static class Classifier
{
    public static Classified Classify(SwitchFile file, int index, int length, string replacement)
    {
        if (file.Cold is { } cold) return Classified.ColdFor(cold);
        var change = new TextSpan(index, length);
        var original = file.Slots;
        var end = index + length;
        // A change outside the bodies that it touches needs no parse to run cold.
        var (first, last) = Touched(original, index, end);
        if (first < 0 || index < original[first].Region.Start || end > original[last].Region.End)
            return Classified.ColdFor(Placement.Of(file.Tree.GetRoot(), change, "outside the member bodies"));
        var removed = file.Text.ToString(change);
        if (removed == replacement) return Classified.ColdFor("changes nothing");
        var mutated = file.Tree.WithChangedText(file.Text.WithChanges(new TextChange(change, replacement)));
        var delta = replacement.Length - length;
        // A change in one body that keeps its place leaves the rest of the file as it was. But a directive in the change can give the
        // text after it a new meaning.
        Slot[] slots;
        if (first == last && removed.IndexOf('#') < 0 && replacement.IndexOf('#') < 0 && BodySlots.At(mutated.GetRoot(), original[first]) is { } one
            && one.Region.End == original[first].Region.End + delta)
            slots = [one];
        else if (Compare(file, mutated, change, delta, first, last, out var inBody) is { } all) slots = all;
        else return Classified.ColdFor(Placement.Of(file.Tree.GetRoot(), change, inBody!));
        var mutatedText = mutated.GetText();
        var bodies = new List<ChangedBody>();
        var changed = new TextSpan(index, replacement.Length);
        for (var i = first; i <= last; i++)
        {
            var slot = slots[i - first];
            if (first < last && SameText(file.Text, original[i].Region, mutatedText, slot.Region)) continue;
            if ((BodySlots.CopyProblem(original[i]) ?? BodySlots.CopyProblem(slot)) is { } problem) return Classified.ColdFor(problem);
            // A copy beside the original leaves the original's yields in the method, which keep it an iterator, or not one.
            if (file.Ends[i] != BodySlots.End(slot)) return Classified.ColdFor("changes whether the body is an iterator");
            bodies.Add(new(i, Clamp(change, original[i].Region), Clamp(changed, slot.Region), slot));
        }
        return bodies.Count == 0 ? Classified.ColdFor("changes nothing") : new(null, [.. bodies], mutated);
    }

    // The slots are in order and don't overlap.
    static (int First, int Last) Touched(Slot[] slots, int index, int end)
    {
        int low = 0, high = slots.Length;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (slots[middle].Region.End < index || slots[middle].Region.End == index && slots[middle].Shape != BodyShape.Initializer) low = middle + 1;
            else high = middle;
        }
        var last = low - 1;
        while (last + 1 < slots.Length && Touches(slots[last + 1], index, end)) last++;
        return last < low ? (-1, -1) : (low, last);
    }

    // Text put at either end of an initialiser's value, as in 1L or -1, can join the value.
    static bool Touches(Slot slot, int index, int end) => slot.Shape == BodyShape.Initializer
        ? end >= slot.Region.Start && index <= slot.Region.End
        : end > slot.Region.Start && index < slot.Region.End;

    static Slot[]? Compare(SwitchFile file, SyntaxTree mutated, TextSpan change, int delta, int first, int last, out string? inBody)
    {
        var original = file.Slots;
        var slots = BodySlots.Of(mutated.GetRoot());
        var (index, end) = (change.Start, change.End);
        inBody = "changes which members have bodies";
        if (original.Length != slots.Length)
        {
            if (first == last && original[first].Shape == BodyShape.Initializer && MutatedProblem(mutated, original[first]) is { } problem) inBody = problem;
            return null;
        }
        for (var i = 0; i < original.Length; i++)
        {
            var (o, m) = (original[i].Region, slots[i].Region);
            var aligned = BodySlots.Aligned(original[i].Shape, slots[i].Shape) && original[i].Owner.RawKind == slots[i].Owner.RawKind
                && (i >= first && i <= last || (end <= o.Start ? m.Start == o.Start + delta && m.End == o.End + delta : m == o));
            if (!aligned) return null;
        }
        inBody = "outside the member bodies";
        if (slots[first].Region.Start != original[first].Region.Start || slots[last].Region.End != original[last].Region.End + delta) return null;
        var mutatedText = mutated.GetText();
        for (var i = first; i < last; i++)
        {
            if (!SameText(file.Text, TextSpan.FromBounds(original[i].Region.End, original[i + 1].Region.Start), mutatedText, TextSpan.FromBounds(slots[i].Region.End, slots[i + 1].Region.Start)))
                return null;
        }
        inBody = null;
        return slots[first..(last + 1)];
    }

    // The owner starts before the value, so it is in the same place in both files.
    static string? MutatedProblem(SyntaxTree mutated, Slot original) =>
        mutated.GetRoot().FindToken(original.Owner.SpanStart).Parent?.AncestorsAndSelf().FirstOrDefault(n => n.RawKind == original.Owner.RawKind) switch
        {
            VariableDeclaratorSyntax { Initializer.Value: var value, Parent: VariableDeclarationSyntax { Parent: BaseFieldDeclarationSyntax field } declaration } => BodySlots.InitializerProblem(field, declaration.Type, value),
            PropertyDeclarationSyntax { Initializer.Value: var value } property => BodySlots.InitializerProblem(property, property.Type, value),
            _ => null,
        };

    static TextSpan Clamp(TextSpan span, TextSpan region) => TextSpan.FromBounds(Math.Clamp(span.Start, region.Start, region.End), Math.Clamp(span.End, region.Start, region.End));

    static bool SameText(SourceText a, TextSpan aSpan, SourceText b, TextSpan bSpan) => a.GetSubText(aSpan).ContentEquals(b.GetSubText(bSpan));
}

static class Runs
{
    // A copy in braces is a scope of its own, so no code outside the run may use a name that the run declares.
    // A run with a using declaration goes on to the end of its list, so that the variable's Dispose call stays in the same place.
    public static TextSpan? Of(Slot slot, TextSpan change)
    {
        if (slot.Body is not BlockSyntax body) return null;
        for (var node = Seats.NodeAt(body, change); node is not null; node = node.Parent)
        {
            if (node is BlockSyntax or SwitchSectionSyntax)
            {
                if (InList(node, change) is { } run) return node == body && run == TextSpan.FromBounds(body.Statements[0].SpanStart, body.Statements[^1].Span.End) ? null : run;
                if (node == body) return null;
                if (node.Parent is BlockSyntax or SwitchSectionSyntax or LabeledStatementSyntax) continue;
            }
            // A statement that isn't in a list is a scope of its own, so it needs no check of the names that it declares.
            if (node is StatementSyntax statement && statement.Parent is not (BlockSyntax or SwitchSectionSyntax or LabeledStatementSyntax)
                && statement.Span.Contains(change) && !HasDirectives(statement, statement.Span))
                return statement.Span;
        }
        return null;
    }

    static SyntaxList<StatementSyntax> Statements(SyntaxNode list) => list is BlockSyntax block ? block.Statements : ((SwitchSectionSyntax)list).Statements;

    static TextSpan? InList(SyntaxNode list, TextSpan change)
    {
        var statements = Statements(list);
        int first = -1, last = -1;
        for (var i = 0; i < statements.Count; i++)
        {
            var full = statements[i].FullSpan;
            if (change.Length > 0 ? full.OverlapsWith(change) : full.Start <= change.Start && change.Start < full.End)
            {
                if (first < 0) first = i;
                last = i;
            }
        }
        if (first < 0) return null;
        // A change in the trivia next to a statement takes in its neighbour, so that the copies never start or end in a comment.
        while (true)
        {
            if (!Closed(list, statements, ref first, ref last)) return null;
            if (change.Start < statements[first].SpanStart)
            {
                if (first == 0) return null;
                first--;
            }
            else if (change.End > statements[last].Span.End)
            {
                if (last == statements.Count - 1) return null;
                last++;
            }
            else break;
        }
        var span = TextSpan.FromBounds(statements[first].SpanStart, statements[last].Span.End);
        return HasDirectives(list, span) ? null : span;
    }

    // A name declared in a switch section is in scope in every section, so a use in another section fails.
    static bool Closed(SyntaxNode list, SyntaxList<StatementSyntax> statements, ref int first, ref int last)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var usingDeclaration = false;
        int declaredFirst = first, declaredLast = first - 1;
        while (true)
        {
            for (var i = first; i <= last; i++)
            {
                if (i < declaredFirst || i > declaredLast) Declare(statements[i], names, ref usingDeclaration);
            }
            (declaredFirst, declaredLast) = (first, last);
            if (usingDeclaration && last < statements.Count - 1)
            {
                last = statements.Count - 1;
                continue;
            }
            if (names.Count == 0) return true;
            var grown = false;
            for (var i = 0; i < statements.Count; i++)
            {
                if (i >= first && i <= last || !Uses(statements[i], names)) continue;
                if (i < first) first = i;
                else last = i;
                grown = true;
            }
            if (list is SwitchSectionSyntax section)
            {
                foreach (var other in ((SwitchStatementSyntax)section.Parent!).Sections)
                {
                    if (other != section && Uses(other, names)) return false;
                }
            }
            if (!grown) return true;
        }
    }

    // This follows Roslyn's LocalScopeBinder.BuildLocals. More names than that only make a run larger.
    static void Declare(StatementSyntax statement, HashSet<string> names, ref bool usingDeclaration)
    {
        while (statement is LabeledStatementSyntax labeled)
        {
            names.Add(labeled.Identifier.ValueText);
            statement = labeled.Statement;
        }
        SyntaxNode? expressions = null;
        switch (statement)
        {
            case LocalDeclarationStatementSyntax declaration:
                foreach (var variable in declaration.Declaration.Variables) names.Add(variable.Identifier.ValueText);
                usingDeclaration |= declaration.UsingKeyword.IsKind(SyntaxKind.UsingKeyword);
                expressions = declaration.Declaration;
                break;
            case LocalFunctionStatementSyntax function:
                names.Add(function.Identifier.ValueText);
                break;
            case ExpressionStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax or YieldStatementSyntax or GotoStatementSyntax:
                expressions = statement;
                break;
            case IfStatementSyntax ifStatement:
                expressions = ifStatement.Condition;
                break;
            case SwitchStatementSyntax switchStatement:
                expressions = switchStatement.Expression;
                break;
            case LockStatementSyntax lockStatement:
                expressions = lockStatement.Expression;
                break;
        }
        if (expressions is null) return;
        foreach (var node in expressions.DescendantNodesAndSelf(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)))
        {
            if (node is SingleVariableDesignationSyntax designation) names.Add(designation.Identifier.ValueText);
        }
    }

    static bool Uses(SyntaxNode node, HashSet<string> names)
    {
        var used = _used.GetValue(node, NamesUsed);
        foreach (var name in names)
        {
            if (used.Contains(name)) return true;
        }
        return false;
    }

    static readonly ConditionalWeakTable<SyntaxNode, HashSet<string>> _used = new();

    static HashSet<string> NamesUsed(SyntaxNode node)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in node.DescendantTokens())
        {
            if (token.IsKind(SyntaxKind.IdentifierToken) && token.Parent is SimpleNameSyntax name
                && !(name.Parent is MemberAccessExpressionSyntax access && access.Name == name || name.Parent is MemberBindingExpressionSyntax || name.Parent is QualifiedNameSyntax qualified && qualified.Right == name))
                used.Add(token.ValueText);
        }
        return used;
    }

    // With regions, a #region or an #endregion doesn't count, since neither changes anything that csc sees.
    public static bool HasDirectives(SyntaxNode node, TextSpan span, bool regions = false)
    {
        if (!node.ContainsDirectives) return false;
        foreach (var trivia in node.DescendantTrivia(span))
        {
            if (trivia.IsDirective && span.Contains(trivia.Span) && !(regions && (trivia.IsKind(SyntaxKind.RegionDirectiveTrivia) || trivia.IsKind(SyntaxKind.EndRegionDirectiveTrivia))))
                return true;
        }
        return false;
    }
}

enum SeatKind : byte { Expression, Run, Body }

readonly record struct Seat(SeatKind Kind, TextSpan Span);

static class Seats
{
    // The smallest seat comes first. The body's switch would take a stray break in an inline copy, but an expression or a run is
    // behind an if, which takes none.
    public static Seat[] Ladder(SwitchFile file, ChangedBody body)
    {
        var slot = file.Slots[body.Slot];
        if (slot.Shape == BodyShape.Initializer) return [new(SeatKind.Body, slot.Region)];
        var seats = new List<Seat>(3);
        if (ExpressionSeat(slot, body) is { } expression) seats.Add(expression);
        if (Runs.Of(slot, body.Original) is { } run && Resumes(slot, body, run)) seats.Add(new(SeatKind.Run, run));
        if (file.InlineReasons[body.Slot] is null || !BodySlots.HasStrayJump(body.MutatedSlot)) seats.Add(new(SeatKind.Body, slot.Region));
        return [.. seats];
    }

    // Two runs that cross become their union, since one switch can't hold part of another. Only runs of one list cross. Their
    // union is a closed run of that list. A seat inside another goes in the other's original text, so it needs no union.
    public static Dictionary<TextSpan, TextSpan> Merged(IEnumerable<Seat> seats)
    {
        var distinct = seats.Where(s => s.Kind == SeatKind.Run).Select(s => s.Span).Distinct().ToArray();
        var merged = (TextSpan[])distinct.Clone();
        for (var changed = true; changed;)
        {
            changed = false;
            for (var a = 0; a < merged.Length; a++)
            {
                for (var b = 0; b < merged.Length; b++)
                {
                    var (x, y) = (merged[a], merged[b]);
                    if (!(x.Start < y.Start && y.Start < x.End && x.End < y.End)) continue;
                    var union = TextSpan.FromBounds(x.Start, y.End);
                    for (var c = 0; c < merged.Length; c++)
                    {
                        if (merged[c] == x || merged[c] == y) merged[c] = union;
                    }
                    changed = true;
                }
            }
        }
        var map = new Dictionary<TextSpan, TextSpan>(distinct.Length);
        for (var k = 0; k < distinct.Length; k++) map.Add(distinct[k], merged[k]);
        return map;
    }

    public static Seat MergedSeat(Seat seat, Dictionary<TextSpan, TextSpan> merged) => seat.Kind == SeatKind.Run ? seat with { Span = merged[seat.Span] } : seat;

    // A change can reach past the body's node, as into an arrow's ;. FindToken takes no position at a node's end.
    public static SyntaxNode NodeAt(SyntaxNode body, TextSpan change)
    {
        var full = body.FullSpan;
        var span = TextSpan.FromBounds(Math.Clamp(change.Start, full.Start, full.End), Math.Clamp(change.End, full.Start, full.End));
        return span.Length > 0 ? body.FindNode(span, getInnermostNodeForTie: true) : TokenAt(body, span.Start).Parent ?? body;
    }

    public static SyntaxToken TokenAt(SyntaxNode body, int position) =>
        body.FindToken(Math.Clamp(position, body.FullSpan.Start, Math.Max(body.FullSpan.Start, body.FullSpan.End - 1)));

    // An edit can open a comment that takes in the statements after the run, which a copy of the run would leave in place.
    static bool Resumes(Slot slot, ChangedBody body, TextSpan run)
    {
        var next = slot.Body.FindToken(run.End - 1).GetNextToken();
        var at = next.SpanStart + body.Mutated.End - body.Original.End;
        var mutated = body.MutatedSlot.Body.FindToken(at);
        return mutated.SpanStart == at && mutated.RawKind == next.RawKind && mutated.Span.Length == next.Span.Length;
    }

    // The seat holds the change, so its ends move as the change's ends do.
    public static TextSpan CopySpan(TextSpan seat, ChangedBody body) =>
        TextSpan.FromBounds(seat.Start + body.Mutated.Start - body.Original.Start, seat.End + body.Mutated.End - body.Original.End);

    // In a seat, (Active == n ? copy : original) means what the copy alone means, when the two have one type. The whole check makes
    // sure of that.
    static Seat? ExpressionSeat(Slot slot, ChangedBody body)
    {
        var change = body.Original;
        if (!slot.Body.Span.Contains(change)) return null;
        for (var node = NodeAt(slot.Body, change); node is not null && node != slot.Body; node = node.Parent)
        {
            if (node is StatementSyntax) return null;
            if (node is not ExpressionSyntax expression || !IsSeat(expression)) continue;
            if (!Copyable(expression)) return null;
            var copy = CopySpan(expression.Span, body);
            var mutatedBody = body.MutatedSlot.Body;
            if (!mutatedBody.Span.Contains(copy)) return null;
            return mutatedBody.FindNode(copy) is ExpressionSyntax mutated && mutated.Span == copy && mutated.Parent?.RawKind == expression.Parent!.RawKind && IsSeat(mutated) && Copyable(mutated)
                ? new(SeatKind.Expression, expression.Span) : null;
        }
        return null;
    }

    static bool IsSeat(ExpressionSyntax e) => e.Parent switch
    {
        IfStatementSyntax s => s.Condition == e,
        WhileStatementSyntax s => s.Condition == e,
        DoStatementSyntax s => s.Condition == e,
        ForStatementSyntax s => s.Condition == e,
        WhenClauseSyntax or CatchFilterClauseSyntax => true,
        SwitchExpressionArmSyntax arm => arm.Expression == e,
        // A using declaration disposes what the conditional gives, which has the original's type. An array initialiser, as in
        // int[] a = { 1, 2 }, is not an expression that a conditional can hold.
        EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type: not (RefTypeSyntax or ScopedTypeSyntax), Parent: LocalDeclarationStatementSyntax local } } } =>
            !local.IsConst && e is not InitializerExpressionSyntax,
        CommonForEachStatementSyntax s => s.Expression == e,
        SwitchStatementSyntax s => s.Expression == e,
        UsingStatementSyntax s => s.Expression == e,
        LockStatementSyntax s => s.Expression == e,
        ArrowExpressionClauseSyntax { Parent: var owner } => owner switch
        {
            LocalFunctionStatementSyntax f => !BodySlots.ReturnsNothing(f.ReturnType, f.Modifiers),
            MethodDeclarationSyntax m => !BodySlots.ReturnsNothing(m.ReturnType, m.Modifiers),
            AccessorDeclarationSyntax a => a.Keyword.IsKind(SyntaxKind.GetKeyword),
            OperatorDeclarationSyntax o => !BodySlots.ReturnsNothing(o.ReturnType, o.Modifiers),
            ConversionOperatorDeclarationSyntax or PropertyDeclarationSyntax or IndexerDeclarationSyntax => true,
            _ => false,
        },
        _ => false,
    };

    // The copy and the original can't both declare a variable. But each may declare one in a lambda or a nested switch expression's
    // arm, which is a scope of its own. A throw has no type. A stackalloc's type depends on where it is.
    public static bool Copyable(ExpressionSyntax e, bool regions = false)
    {
        if (e is ThrowExpressionSyntax or RefExpressionSyntax || Runs.HasDirectives(e, e.Span, regions)) return false;
        foreach (var node in e.DescendantNodesAndSelf(n => n is not (AnonymousFunctionExpressionSyntax or SwitchExpressionArmSyntax)))
        {
            if (node is SingleVariableDesignationSyntax or StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax) return false;
        }
        return true;
    }
}

static class Placement
{
    public static string Of(SyntaxNode root, TextSpan change, string inBody)
    {
        var span = change.Length > 0 ? change : new TextSpan(Math.Max(0, change.Start - 1), 1);
        if (root.FindTrivia(span.Start).IsKind(SyntaxKind.DisabledTextTrivia)) return "in code that #if leaves out";
        if (root.FindToken(span.End - 1) is { RawKind: (int)SyntaxKind.SemicolonToken } semicolon && semicolon.SpanStart > span.Start && span.End >= semicolon.Span.End)
            span = TextSpan.FromBounds(span.Start, semicolon.SpanStart);
        var node = root.FindNode(span, getInnermostNodeForTie: true);
        var member = node.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().FirstOrDefault();
        switch (member)
        {
            case null: return "outside any member";
            case GlobalStatementSyntax: return "top-level statement";
            case EnumMemberDeclarationSyntax: return "enum value";
            case BaseMethodDeclarationSyntax method:
                if (Within(method.Body, span) || Within(method.ExpressionBody, span)) return inBody;
                if (method is ConstructorDeclarationSyntax { Initializer: { } initializer } && Within(initializer, span)) return "constructor initialiser";
                if (method.ParameterList.Parameters.Any(p => Within(p.Default, span))) return "parameter default";
                if (method.AttributeLists.Any(a => Within(a, span)) || method.ParameterList.Parameters.Any(p => p.AttributeLists.Any(a => Within(a, span)))) return "attribute";
                return "signature";
            case BasePropertyDeclarationSyntax property:
                if (property is PropertyDeclarationSyntax { Initializer: { } initial } withInitial && Within(initial, span))
                    return BodySlots.InitializerProblem(withInitial, withInitial.Type, initial.Value) ?? inBody;
                if (property.AttributeLists.Any(a => Within(a, span))) return "attribute";
                if (property is IndexerDeclarationSyntax indexer && indexer.ParameterList.Parameters.Any(p => Within(p.Default, span))) return "parameter default";
                return property.AccessorList?.Accessors.Any(a => Within(a.Body, span) || Within(a.ExpressionBody, span)) == true
                    || property is PropertyDeclarationSyntax { ExpressionBody: { } pe } && Within(pe, span) || property is IndexerDeclarationSyntax { ExpressionBody: { } ie } && Within(ie, span) ? inBody : "signature";
            case BaseFieldDeclarationSyntax field:
                if (field.AttributeLists.Any(a => Within(a, span))) return "attribute";
                if (field.Modifiers.Any(SyntaxKind.ConstKeyword)) return "const";
                if (field.Declaration.Variables.FirstOrDefault(v => Within(v.Initializer, span)) is { Initializer.Value: var fieldValue })
                    return BodySlots.InitializerProblem(field, field.Declaration.Type, fieldValue) ?? inBody;
                return "signature";
            case BaseTypeDeclarationSyntax type:
                if (type.AttributeLists.Any(a => Within(a, span))) return "attribute";
                if (type is TypeDeclarationSyntax { ParameterList: { } parameters } && parameters.Parameters.Any(p => Within(p.Default, span))) return "parameter default";
                if (type.BaseList is { } baseList && Within(baseList, span)) return baseList.Types.Any(t => t is PrimaryConstructorBaseTypeSyntax && Within(t, span)) ? "primary constructor base" : "signature";
                return "signature";
            default: return "other: " + member.Kind();
        }
    }

    static bool Within(SyntaxNode? node, TextSpan span) => node is not null && node.Span.Contains(span);
}

static class Prune
{
    public static string? FirstError(Compilation compilation, SwitchFile file, Classified mutant, string? optionsPath, ConcurrentDictionary<(SyntaxTree, int), HashSet<string>> known)
    {
        var mutated = optionsPath is null ? mutant.Mutated! : mutant.Mutated!.WithFilePath(optionsPath);
        var model = compilation.ReplaceSyntaxTree(file.Tree, mutated).GetSemanticModel(mutated);
        foreach (var body in mutant.Bodies)
        {
            var scope = Scope(file.Slots[body.Slot]);
            var before = known.GetOrAdd((file.Tree, scope.SpanStart), _ => ErrorsIn(compilation.GetSemanticModel(file.Tree), scope).Select(Key).ToHashSet());
            foreach (var error in ErrorsIn(model, Scope(body.MutatedSlot)))
            {
                if (!before.Contains(Key(error))) return Text(error);
            }
        }
        return null;
    }

    // Roslyn carries an initialiser's null state into the constructors and the initialisers after it. It also warns on a primary
    // constructor's parameter that no member reads.
    static SyntaxNode Scope(Slot slot)
    {
        var member = slot.Owner.FirstAncestorOrSelf<MemberDeclarationSyntax>() ?? slot.Owner;
        return slot.Shape == BodyShape.Initializer && member.Parent is TypeDeclarationSyntax type ? type : member;
    }

    // The text is as csc writes it, so that it matches a cold mutant's NO_COMPILE.
    public static string Text(Diagnostic error)
    {
        var span = error.Location.GetMappedLineSpan();
        return $"{Path.GetFileName(span.Path)}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1}): error {error.Id}: {error.GetMessage(CultureInfo.InvariantCulture)}";
    }

    static IEnumerable<Diagnostic> ErrorsIn(SemanticModel model, SyntaxNode scope) => model.GetDiagnostics(scope.FullSpan).Where(d => d.Severity == DiagnosticSeverity.Error);

    static string Key(Diagnostic error) => error.Id + error.GetMessage();
}

sealed record SwitchMutant(int Number, Classified Classified, Seat[] Seats);

readonly record struct Branch(int Number, TextSpan Span, TextSpan Copy = default, TextSpan Source = default);

sealed record Scaffold(int Slot, SeatKind Kind, TextSpan Span, Branch[] Branches, TextSpan Original);

// Inserts at one position go in Order, so that braces nest and a return comes just before its value.
readonly record struct Insert(int Position, int Order, int Sequence, string Text, int Replaces = 0, TextSpan Scope = default) : IComparable<Insert>
{
    public const int Close = 0, Open = 1, Enter = 2, Loop = 3, Probe = 4, Return = 5;

    public int CompareTo(Insert other) =>
        Position != other.Position ? Position.CompareTo(other.Position) : Order != other.Order ? Order.CompareTo(other.Order) : Sequence.CompareTo(other.Sequence);
}

readonly record struct ProbeSite(StatementSyntax? Statement, int Position, LocalFunctionStatementSyntax? Function = null);

// The scaffolds' spans count from the slot's start, so that a cached slot text can go at a new place in the file.
sealed record SlotText(string Key, string Text, Scaffold[] Scaffolds);

sealed record Rewritten(TextChange[] Changes, Scaffold[] Scaffolds, int[] Fresh, bool Changed);

static class Rewriter
{
    public const string Switch = "global::CsCheckMutants.MutantSwitch.";
    public const string LocalName = "CsCheckMutant";

    readonly record struct Entry(int Number, ChangedBody Body, SourceText Mutated, bool First, Seat Seat);

    sealed class Group(SeatKind kind, TextSpan span)
    {
        public SeatKind Kind { get; } = kind;
        public TextSpan Span { get; } = span;
        public List<Entry> Entries { get; } = [];
        public List<Group> Children { get; } = [];
        public List<Insert> Inserts { get; } = [];
    }

    readonly record struct Context(SwitchFile File, int Slot, List<Scaffold> Scaffolds);

    // #line keeps every line of every copy at its line in the original or the mutated file. It hides the lines that the rewrite adds.
    // The cache keeps each slot's text, so that a slot whose mutants and seats are the same costs nothing in the next pass.
    public static Rewritten Rewrite(SwitchFile file, IEnumerable<SwitchMutant> mutants, Dictionary<int, SlotText> cache)
    {
        var bySlot = new SortedDictionary<int, List<Entry>>();
        foreach (var mutant in mutants)
        {
            var bodies = mutant.Classified.Bodies;
            var mutated = mutant.Classified.Mutated!.GetText();
            for (var b = 0; b < bodies.Length; b++)
            {
                if (!bySlot.TryGetValue(bodies[b].Slot, out var list)) bySlot.Add(bodies[b].Slot, list = []);
                list.Add(new(mutant.Number, bodies[b], mutated, b == 0, mutant.Seats[b]));
            }
        }
        var changes = new TextChange[bySlot.Count + 1];
        var scaffolds = new List<Scaffold>();
        var fresh = new List<int>();
        var own = new List<Scaffold>();
        var sb = new StringBuilder();
        var header = AfterAppDirectives(file.Tree);
        LineDirective(sb, LineOf(file.Text, header), file.Path);
        changes[0] = new(new TextSpan(header, 0), sb.ToString());
        var delta = sb.Length;
        var k = 0;
        foreach (var (index, entries) in bySlot)
        {
            var key = Key(entries);
            if (!cache.TryGetValue(index, out var slotText) || slotText.Key != key)
            {
                sb.Clear();
                own.Clear();
                EmitSlot(sb, new(file, index, own), entries);
                slotText = new(key, sb.ToString(), [.. own]);
                cache[index] = slotText;
                fresh.Add(index);
            }
            var region = file.Slots[index].Region;
            var offset = region.Start + delta;
            foreach (var scaffold in slotText.Scaffolds) scaffolds.Add(Shift(scaffold, offset));
            changes[++k] = new(region, slotText.Text);
            delta += slotText.Text.Length - region.Length;
        }
        var removed = 0;
        foreach (var index in cache.Keys.Where(i => !bySlot.ContainsKey(i)).ToArray())
        {
            cache.Remove(index);
            removed++;
        }
        return new(changes, [.. scaffolds], [.. fresh], fresh.Count + removed > 0);
    }

    static string Key(List<Entry> entries)
    {
        var sb = new StringBuilder();
        foreach (var entry in entries) sb.Append(entry.Number).Append(':').Append((int)entry.Seat.Kind).Append(':').Append(entry.Seat.Span.Start).Append(':').Append(entry.Seat.Span.Length).Append(';');
        return sb.ToString();
    }

    static Scaffold Shift(Scaffold scaffold, int offset) => scaffold with
    {
        Span = Shift(scaffold.Span, offset),
        Original = Shift(scaffold.Original, offset),
        Branches = Array.ConvertAll(scaffold.Branches, b => b with { Span = Shift(b.Span, offset), Copy = b.Copy.IsEmpty ? default : Shift(b.Copy, offset) }),
    };

    static TextSpan Shift(TextSpan span, int offset) => new(span.Start + offset, span.Length);

    static int LineOf(SourceText text, int position) => text.Lines.GetLineFromPosition(position).LineNumber + 1;

    // A mutant's file is the original before its first changed body. So only a later body needs the mutant's own line table, which
    // holds a start for each line of the file.
    static int CopyLine(SwitchFile file, Entry entry, int position) => LineOf(entry.First ? file.Text : entry.Mutated, position);

    // These are the characters that end SourceText's lines. The loop needs no line table.
    static bool HasLineBreak(SourceText text, TextSpan span)
    {
        for (var p = span.Start; p < span.End; p++)
        {
            if (text[p] is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029') return true;
        }
        return false;
    }

    // A file-based app's #! and #: lines must come first, so the first #line goes after them.
    static int AfterAppDirectives(SyntaxTree tree)
    {
        var position = 0;
        foreach (var trivia in tree.GetRoot().GetFirstToken(includeZeroWidth: true).LeadingTrivia)
        {
            if (trivia.IsKind(SyntaxKind.ShebangDirectiveTrivia) || trivia.IsKind(SyntaxKind.IgnoredDirectiveTrivia)) position = trivia.FullSpan.End;
        }
        return position;
    }

    static void EmitSlot(StringBuilder sb, Context context, List<Entry> entries)
    {
        var file = context.File;
        var slot = file.Slots[context.Slot];
        if (slot.Shape == BodyShape.Initializer)
        {
            InitializerScaffold(sb, context, slot, entries);
            return;
        }
        var groups = Groups(entries);
        var covers = new List<Insert>();
        var wrapped = new HashSet<int>();
        foreach (var entry in entries) PutBefore(covers, wrapped, Site(slot, entry.Body.Original, entry.Body.MutatedSlot, entry.Body.Mutated), $"{Switch}Cover({entry.Number}); ", Insert.Probe, entry.Number);
        covers.Sort();
        var top = Distribute(covers, groups);
        var bodies = entries.FindAll(e => e.Seat.Kind == SeatKind.Body);
        if (bodies.Count > 0)
        {
            BodyScaffold(sb, context, slot, bodies, top, groups);
            return;
        }
        if (slot.Shape == BodyShape.PropertyArrow) sb.Append("{get");
        AppendBody(sb, context, file.Text, slot, file.Ends[context.Slot], top, groups);
        if (slot.Shape == BodyShape.PropertyArrow) sb.Append('}');
    }

    static List<Group> Groups(List<Entry> entries)
    {
        var all = new List<Group>();
        var bySeat = new Dictionary<Seat, Group>();
        var merged = Seats.Merged(entries.Select(e => e.Seat));
        foreach (var entry in entries)
        {
            if (entry.Seat.Kind == SeatKind.Body) continue;
            var seat = Seats.MergedSeat(entry.Seat, merged);
            if (!bySeat.TryGetValue(seat, out var group))
            {
                bySeat.Add(seat, group = new(seat.Kind, seat.Span));
                all.Add(group);
            }
            group.Entries.Add(entry);
        }
        foreach (var group in all) group.Entries.Sort((a, b) => a.Number.CompareTo(b.Number));
        all.Sort((a, b) => a.Span.Start != b.Span.Start ? a.Span.Start.CompareTo(b.Span.Start) : b.Span.Length.CompareTo(a.Span.Length));
        var top = new List<Group>();
        var open = new Stack<Group>();
        foreach (var group in all)
        {
            while (open.Count > 0 && !open.Peek().Span.Contains(group.Span)) open.Pop();
            (open.Count > 0 ? open.Peek().Children : top).Add(group);
            open.Push(group);
        }
        return top;
    }

    // The inserts must be in order, and each list stays so.
    static List<Insert> Distribute(List<Insert> inserts, List<Group> groups)
    {
        var top = new List<Insert>();
        foreach (var insert in inserts)
        {
            var list = top;
            var level = groups;
            while (level.Find(g => Holds(g.Span, insert.Scope)) is { } holder)
            {
                list = holder.Inserts;
                level = holder.Children;
            }
            list.Add(insert);
        }
        return top;
    }

    // A probe at a group's start or end is outside it, and so is a wrapped statement that is the group itself. Each comes before or
    // after the group's switch.
    static bool Holds(TextSpan group, TextSpan scope) => group.Start < scope.Start && (scope.IsEmpty ? scope.Start < group.End : scope.End <= group.End);

    // The original goes last, so that the text after it keeps its lines.
    static void EmitGroup(StringBuilder sb, Context context, Group group)
    {
        var file = context.File;
        var start = sb.Length;
        var branches = new Branch[group.Entries.Count];
        TextSpan original;
        if (group.Kind == SeatKind.Expression)
        {
            var lines = HasLineBreak(file.Text, group.Span) || group.Entries.Exists(e => HasLineBreak(e.Mutated, Seats.CopySpan(group.Span, e.Body)));
            sb.Append('(');
            if (lines) sb.Append("\n#line hidden\n");
            for (var k = 0; k < group.Entries.Count; k++)
            {
                var entry = group.Entries[k];
                var copy = Seats.CopySpan(group.Span, entry.Body);
                var branchStart = sb.Length;
                sb.Append(Switch).Append("Active == ").Append(entry.Number).Append(" && ").Append(Switch).Append("In() ? ");
                var copyStart = sb.Length;
                sb.Append('(');
                if (lines)
                {
                    sb.Append('\n');
                    LineDirective(sb, CopyLine(file, entry, copy.Start), file.Path);
                }
                AppendCopy(sb, entry, copy, reach: null);
                if (lines) sb.Append("\n#line hidden\n");
                sb.Append(')');
                branches[k] = new(entry.Number, TextSpan.FromBounds(branchStart, sb.Length), TextSpan.FromBounds(copyStart, sb.Length), copy);
                sb.Append(" : ");
            }
            var originalStart = sb.Length;
            sb.Append('(');
            if (lines)
            {
                sb.Append('\n');
                LineDirective(sb, LineOf(file.Text, group.Span.Start), file.Path);
            }
            EmitRange(sb, context, file.Text, group.Span.Start, group.Span.End, group.Inserts, group.Children);
            sb.Append(')');
            original = TextSpan.FromBounds(originalStart, sb.Length);
            sb.Append(')');
        }
        else
        {
            sb.Append("\n#line hidden\n{");
            for (var k = 0; k < group.Entries.Count; k++)
            {
                var entry = group.Entries[k];
                var copy = Seats.CopySpan(group.Span, entry.Body);
                var branchStart = sb.Length;
                sb.Append(k == 0 ? "if (" : " else if (").Append(Switch).Append("Active == ").Append(entry.Number).Append(") {\n");
                LineDirective(sb, CopyLine(file, entry, copy.Start), file.Path);
                AppendCopy(sb, entry, copy, ReachSite(file, entry));
                sb.Append("\n#line hidden\n}");
                branches[k] = new(entry.Number, TextSpan.FromBounds(branchStart, sb.Length), Source: copy);
            }
            sb.Append(" else {\n");
            LineDirective(sb, LineOf(file.Text, group.Span.Start), file.Path);
            var originalStart = sb.Length;
            EmitRange(sb, context, file.Text, group.Span.Start, group.Span.End, group.Inserts, group.Children);
            original = TextSpan.FromBounds(originalStart, sb.Length);
            sb.Append("}}");
        }
        context.Scaffolds.Add(new(context.Slot, group.Kind, TextSpan.FromBounds(start, sb.Length), branches, original));
    }

    static void EmitRange(StringBuilder sb, Context context, SourceText text, int from, int to, List<Insert> inserts, List<Group> groups)
    {
        var at = from;
        var k = 0;
        foreach (var group in groups)
        {
            AppendWithInserts(sb, text, at, group.Span.Start, inserts, ref k);
            EmitGroup(sb, context, group);
            at = group.Span.End;
        }
        AppendWithInserts(sb, text, at, to, inserts, ref k);
    }

    static void AppendCopy(StringBuilder sb, Entry entry, TextSpan copy, ProbeSite? reach)
    {
        var inserts = CopyInserts(entry.Body.MutatedSlot, copy, copy.Start, reach);
        var k = 0;
        AppendWithInserts(sb, entry.Mutated, copy.Start, copy.End, inserts, ref k);
    }

    static ProbeSite ReachSite(SwitchFile file, Entry entry) => Site(entry.Body.MutatedSlot, entry.Body.Mutated, file.Slots[entry.Body.Slot], entry.Body.Original);

    // An expression copy has no Enter or Ran, since its condition calls In, which does both.
    static List<Insert> CopyInserts(Slot slot, TextSpan copy, int start, ProbeSite? reach)
    {
        var inserts = new List<Insert>();
        var wrapped = new HashSet<int>();
        if (reach is { } site)
        {
            inserts.Add(new(start, Insert.Enter, 0, $"{Switch}Enter(); "));
            // A change that removes whole statements has its probe outside them, which is outside the copy.
            PutBefore(inserts, wrapped, Within(site, copy) ? site : new(null, start), $"{Switch}Ran(); ", Insert.Probe, 0);
        }
        foreach (var node in slot.Body.DescendantNodes(copy))
        {
            if (LoopBody(node) is { } loopBody && copy.Contains(loopBody.Span)) PutBefore(inserts, wrapped, new(loopBody, loopBody.SpanStart), $"{Switch}Loop(); ", Insert.Loop, 0);
        }
        inserts.Sort();
        return inserts;
    }

    static bool Within(ProbeSite site, TextSpan copy) => site switch
    {
        { Function: { } function } => copy.Contains(function.Span),
        { Statement: { } statement } => copy.Contains(statement.Span),
        _ => copy.Start <= site.Position && site.Position <= copy.End,
    };

    static StatementSyntax? LoopBody(SyntaxNode node) => node switch
    {
        ForStatementSyntax f => f.Statement,
        CommonForEachStatementSyntax f => f.Statement,
        WhileStatementSyntax w => w.Statement,
        DoStatementSyntax d => d.Statement,
        _ => null,
    };

    static void BodyScaffold(StringBuilder sb, Context context, Slot slot, List<Entry> mutants, List<Insert> covers, List<Group> groups)
    {
        var file = context.File;
        var start = sb.Length;
        var end = file.Ends[context.Slot];
        var inline = file.InlineReasons[context.Slot] is not null;
        var parameters = BodySlots.Parameters(slot);
        var (returns, byRef, value) = inline ? default : BodySlots.LocalSignature(slot);
        sb.Append("\n#line hidden\n").Append(slot.Shape == BodyShape.PropertyArrow ? "{get{" : "{").Append("switch(").Append(Switch).Append("Active){");
        var branches = new Branch[inline ? mutants.Count : 2 * mutants.Count];
        var b = 0;
        foreach (var entry in mutants)
        {
            var caseStart = sb.Length;
            sb.Append("\ncase ").Append(entry.Number).Append(':');
            if (inline)
            {
                sb.Append('\n');
                AppendBodyCopy(sb, context, entry, end);
                sb.Append('\n').Append(end switch { BodyEnd.Void => "return;", BodyEnd.Iterator => "yield break;", _ => "" });
                branches[b++] = new(entry.Number, TextSpan.FromBounds(caseStart, sb.Length), Source: entry.Body.MutatedSlot.Region);
                continue;
            }
            sb.Append(' ');
            if (end == BodyEnd.Void) Call(sb, entry.Number, parameters, value).Append(" return;");
            else Call(sb.Append(byRef ? "return ref " : "return "), entry.Number, parameters, value);
            branches[b++] = new(entry.Number, TextSpan.FromBounds(caseStart, sb.Length));
        }
        sb.Append("}\n");
        if (!inline)
        {
            var signature = new StringBuilder("(");
            for (var p = 0; p < parameters.Count; p++)
            {
                if (p > 0) signature.Append(", ");
                var parameter = parameters[p];
                // An extension method's this can't go on a local function's parameter.
                if (parameter.Modifiers.Any(SyntaxKind.ThisKeyword)) parameter = parameter.WithModifiers(SyntaxFactory.TokenList(parameter.Modifiers.Where(m => !m.IsKind(SyntaxKind.ThisKeyword))));
                signature.Append(parameter.ToString());
            }
            if (value is not null) signature.Append(parameters.Count > 0 ? ", " : "").Append(value.ToString()).Append(" value");
            signature.Append(")\n");
            var prefix = (BodySlots.IsStatic(slot) ? "static " : "") + returns + " " + LocalName;
            foreach (var entry in mutants)
            {
                var functionStart = sb.Length;
                sb.Append(prefix).Append(entry.Number).Append(signature);
                AppendBodyCopy(sb, context, entry, end);
                sb.Append('\n');
                branches[b++] = new(entry.Number, TextSpan.FromBounds(functionStart, sb.Length), Source: entry.Body.MutatedSlot.Region);
            }
        }
        LineDirective(sb, LineOf(file.Text, slot.Region.Start), file.Path);
        var originalStart = sb.Length;
        AppendBody(sb, context, file.Text, slot, end, covers, groups);
        var original = TextSpan.FromBounds(originalStart, sb.Length);
        sb.Append(slot.Shape == BodyShape.PropertyArrow ? "}}" : "}");
        context.Scaffolds.Add(new(context.Slot, SeatKind.Body, TextSpan.FromBounds(start, sb.Length), branches, original));
    }

    // As<T> converts each value to the member's type, as the initialiser does. So each value means what it means alone, whatever the
    // types of the others. The scaffold is a whole body's, since each copy is the whole value.
    static void InitializerScaffold(StringBuilder sb, Context context, Slot slot, List<Entry> entries)
    {
        var file = context.File;
        var span = slot.Region;
        var ordered = entries.ToArray();
        Array.Sort(ordered, (a, b) => a.Number.CompareTo(b.Number));
        var lines = HasLineBreak(file.Text, span) || Array.Exists(ordered, e => HasLineBreak(e.Mutated, e.Body.MutatedSlot.Region));
        var type = OneLine(slot.Type!);
        // A mutant can make an array initialiser some other value, such as null, or the other way round.
        string Open(SyntaxNode value) => $"{Switch}As<{type}>(" + (value is InitializerExpressionSyntax ? $"new {OneLine(BodySlots.ArrayOf(slot.Type!)!)} " : "");
        var start = sb.Length;
        var branches = new Branch[ordered.Length];
        sb.Append('(');
        if (lines) sb.Append("\n#line hidden\n");
        for (var k = 0; k < ordered.Length; k++)
        {
            var entry = ordered[k];
            var copy = entry.Body.MutatedSlot.Region;
            var branchStart = sb.Length;
            sb.Append(Switch).Append("On(").Append(entry.Number).Append(") ? ").Append(Open(entry.Body.MutatedSlot.Body));
            var copyStart = sb.Length;
            if (lines)
            {
                sb.Append('\n');
                LineDirective(sb, CopyLine(file, entry, copy.Start), file.Path);
            }
            AppendCopy(sb, entry, copy, reach: null);
            if (lines) sb.Append("\n#line hidden\n");
            var copyEnd = sb.Length;
            sb.Append(')');
            branches[k] = new(entry.Number, TextSpan.FromBounds(branchStart, sb.Length), TextSpan.FromBounds(copyStart, copyEnd), copy);
            sb.Append(" : ");
        }
        sb.Append(Open(slot.Body));
        if (lines)
        {
            sb.Append('\n');
            LineDirective(sb, LineOf(file.Text, span.Start), file.Path);
        }
        var originalStart = sb.Length;
        Append(sb, file.Text, span.Start, span.End);
        var original = TextSpan.FromBounds(originalStart, sb.Length);
        sb.Append("))");
        context.Scaffolds.Add(new(context.Slot, SeatKind.Body, TextSpan.FromBounds(start, sb.Length), branches, original));
    }

    // The type goes in the lines that the rewrite adds, so it gets no line break and no comment.
    static string OneLine(TypeSyntax type) =>
        type.DescendantTrivia().All(t => t.IsKind(SyntaxKind.WhitespaceTrivia)) ? type.ToString() : string.Join(" ", type.DescendantTokens().Select(t => t.Text));

    static void AppendBodyCopy(StringBuilder sb, Context context, Entry entry, BodyEnd end)
    {
        var slot = entry.Body.MutatedSlot;
        LineDirective(sb, CopyLine(context.File, entry, slot.Region.Start), context.File.Path);
        AppendBody(sb, context, entry.Mutated, slot, end, CopyInserts(slot, slot.Body.Span, slot.Start, ReachSite(context.File, entry)), []);
        sb.Append("\n#line hidden");
    }

    static StringBuilder Call(StringBuilder sb, int number, SeparatedSyntaxList<ParameterSyntax> parameters, TypeSyntax? value)
    {
        sb.Append(LocalName).Append(number).Append('(');
        for (var p = 0; p < parameters.Count; p++)
        {
            if (p > 0) sb.Append(", ");
            var modifiers = parameters[p].Modifiers;
            sb.Append(modifiers.Any(SyntaxKind.OutKeyword) ? "out "
                : modifiers.Any(SyntaxKind.RefKeyword) ? modifiers.Any(SyntaxKind.ReadOnlyKeyword) ? "in " : "ref "
                : modifiers.Any(SyntaxKind.InKeyword) ? "in " : "");
            sb.Append(parameters[p].Identifier.Text);
        }
        if (value is not null) sb.Append(parameters.Count > 0 ? ", value" : "value");
        return sb.Append(");");
    }

    static void LineDirective(StringBuilder sb, int line, string path) => sb.Append("#line ").Append(line).Append(" \"").Append(path).Append("\"\n");

    // The Cover in the original and the Ran in the copy go in the same place. A change with no text in this body is a point. The
    // statement after the point may not be the one that held the text, as when a switch section loses its last label. Then the probe
    // goes before the statement that holds the text in the other body, if that statement is in both bodies. The point can be in the
    // trivia after that statement, as when an edit of whole lines adds or removes an else or a catch.
    static ProbeSite Site(Slot slot, TextSpan change, Slot other, TextSpan otherChange)
    {
        var own = WithoutTrivia(slot.Body, change);
        if (own.Length == 0 && WithoutTrivia(other.Body, otherChange) is { Length: > 0 } held && Target(other, held).Statement is { } holder && holder.SpanStart < held.Start)
        {
            var start = holder.SpanStart + change.Start - otherChange.Start;
            if (slot.Body.Span.Contains(start))
            {
                for (var node = slot.Body.FindToken(start).Parent; node is not null && node.SpanStart == start; node = node.Parent)
                {
                    if (node is StatementSyntax statement && statement.RawKind == holder.RawKind
                        && change.Start <= Math.Max(statement.Span.End, statement.GetLastToken().GetNextToken(includeZeroWidth: true).SpanStart))
                        return new(statement, start);
                }
            }
        }
        return Target(slot, own);
    }

    // No node holds the trivia at the ends of a change, such as the line break that a deletion of a statement takes with it.
    static TextSpan WithoutTrivia(SyntaxNode body, TextSpan change)
    {
        int start = -1, end = -1;
        foreach (var token in body.DescendantTokens(change))
        {
            if (!token.Span.OverlapsWith(change)) continue;
            if (start < 0) start = Math.Max(change.Start, token.SpanStart);
            end = Math.Min(change.End, token.Span.End);
        }
        return start < 0 ? change : TextSpan.FromBounds(start, end);
    }

    // A local function can run before its declaration, often from a return above it. So a change in one has its probe in the
    // function's own body.
    static ProbeSite Target(Slot slot, TextSpan change)
    {
        var body = slot.Body;
        var from = Seats.NodeAt(body, change);
        if (change.Length == 0 || change.Start >= body.FullSpan.End)
        {
            var token = Seats.TokenAt(body, change.Start);
            if (change.Start >= token.Span.End && token.GetNextToken() is { RawKind: not 0 } next && body.Span.Contains(next.SpanStart)) token = next;
            if (token.IsKind(SyntaxKind.CloseBraceToken) && token.Parent is BlockSyntax && change.Start <= token.SpanStart) return new(null, token.SpanStart);
            if (change.Length == 0) from = token.Parent ?? body;
        }
        for (var node = from; node is not null && node != body; node = node.Parent)
        {
            if (node is LocalFunctionStatementSyntax function)
                return function.Body is { } block ? new(block, block.SpanStart) : new(null, function.ExpressionBody!.ArrowToken.SpanStart, function);
            if (node is StatementSyntax statement) return new(statement, statement.SpanStart);
        }
        return new(null, slot.Start);
    }

    // A probe goes on the line of the statement that it comes before, so that no line moves.
    static void PutBefore(List<Insert> inserts, HashSet<int> wrapped, ProbeSite site, string text, int order, int sequence)
    {
        var (statement, position, function) = site;
        var scope = new TextSpan(position, 0);
        if (function is { ExpressionBody: { } arrow })
        {
            scope = TextSpan.FromBounds(position, function.SemicolonToken.Span.End);
            if (wrapped.Add(position))
            {
                inserts.Add(new(position, Insert.Open, 0, "{ ", arrow.ArrowToken.Span.Length, scope));
                if (arrow.Expression is not ThrowExpressionSyntax && !BodySlots.ReturnsNothing(function.ReturnType, function.Modifiers)) inserts.Add(new(position, Insert.Return, 0, "return ", 0, scope));
                inserts.Add(new(function.SemicolonToken.Span.End, Insert.Close, 0, " }", 0, scope));
            }
        }
        else if (statement is BlockSyntax block)
        {
            position = block.OpenBraceToken.Span.End;
            scope = new TextSpan(position, 0);
        }
        else if (statement is { Parent: not (BlockSyntax or SwitchSectionSyntax) })
        {
            scope = statement.Span;
            if (wrapped.Add(statement.SpanStart))
            {
                inserts.Add(new(statement.SpanStart, Insert.Open, 0, "{ ", 0, scope));
                inserts.Add(new(statement.Span.End, Insert.Close, 0, " }", 0, scope));
            }
        }
        inserts.Add(new(position, order, sequence, text, 0, scope));
    }

    static void AppendBody(StringBuilder sb, Context context, SourceText text, Slot slot, BodyEnd end, List<Insert> inserts, List<Group> groups)
    {
        if (slot.Body is BlockSyntax)
        {
            EmitRange(sb, context, text, slot.Region.Start, slot.Region.End, inserts, groups);
            return;
        }
        var arrow = (ArrowExpressionClauseSyntax)slot.Body;
        var from = arrow.ArrowToken.Span.End;
        sb.Append("{ ");
        var k = 0;
        while (k < inserts.Count && inserts[k].Position == from) sb.Append(inserts[k++].Text);
        if (end != BodyEnd.Void && arrow.Expression is not ThrowExpressionSyntax) sb.Append("return ");
        // The region ends with the member's ;, which the copy keeps as its statement's.
        EmitRange(sb, context, text, from, slot.Region.End, k == 0 ? inserts : inserts.GetRange(k, inserts.Count - k), groups);
        sb.Append(" }");
    }

    static void AppendWithInserts(StringBuilder sb, SourceText text, int from, int to, List<Insert> inserts, ref int k)
    {
        var at = from;
        for (; k < inserts.Count && inserts[k].Position <= to; k++)
        {
            var position = Math.Max(at, inserts[k].Position);
            Append(sb, text, at, position);
            sb.Append(inserts[k].Text);
            at = position + inserts[k].Replaces;
        }
        Append(sb, text, at, to);
    }

    static void Append(StringBuilder sb, SourceText text, int from, int to)
    {
        if (to > from) sb.Append(text.ToString(TextSpan.FromBounds(from, to)));
    }
}

sealed record SwitchedFile(SwitchFile File, SyntaxTree Tree, Scaffold[] Scaffolds);

// Local means that the branch itself is the cause, as for the check of a copy's type, and not the code before it.
readonly record struct SwitchError(SwitchedFile? File, int Slot, int[] Mutants, bool Own, string Error, bool Local = false);

static class WholeCheck
{
    // #line maps every copy to the same lines, so Blame places an error by its unmapped span.
    public static SwitchError[] Errors(Compilation compilation, SwitchedFile[] files, SyntaxTree switchClass, ParallelOptions options, Func<SwitchedFile, int, bool>? check = null)
    {
        var switched = compilation.AddSyntaxTrees(switchClass);
        foreach (var file in files) switched = switched.ReplaceSyntaxTree(file.File.Tree, file.Tree);
        var members = new List<(SwitchedFile File, TextSpan Span, Scaffold[] Scaffolds)>();
        foreach (var file in files)
        {
            var root = file.Tree.GetRoot();
            foreach (var group in file.Scaffolds.GroupBy(s => (root.FindNode(s.Span).FirstAncestorOrSelf<MemberDeclarationSyntax>() ?? root).FullSpan))
            {
                var scaffolds = group.ToArray();
                if (check is null || Array.Exists(scaffolds, s => check(file, s.Slot))) members.Add((file, group.Key, scaffolds));
            }
        }
        var errors = new ConcurrentBag<SwitchError>();
        Parallel.ForEach(members, options, member =>
        {
            var model = switched.GetSemanticModel(member.File.Tree);
            foreach (var error in model.GetDiagnostics(member.Span))
            {
                if (error.Severity == DiagnosticSeverity.Error) errors.Add(Blame(member.File, member.Scaffolds, error.Location.SourceSpan, error.ToString()));
            }
            foreach (var scaffold in member.Scaffolds)
            {
                if (scaffold.Kind == SeatKind.Expression) CheckTypes(model, member.File, scaffold, errors);
            }
        });
        foreach (var error in switched.GetSemanticModel(switchClass).GetDiagnostics())
        {
            if (error.Severity == DiagnosticSeverity.Error) errors.Add(new(null, -1, [], false, error.ToString()));
        }
        // In order, so that the same build always blames the same error first.
        return [.. errors.OrderBy(e => e.File?.Tree.FilePath, StringComparer.Ordinal).ThenBy(e => e.Slot).ThenBy(e => e.Mutants.Length > 0 ? e.Mutants[0] : 0).ThenBy(e => e.Error, StringComparer.Ordinal)];
    }

    // A copy can break the flow of the code after it. So an error in the original text can come from any copy in the member. A copy
    // of the whole body returns before the original text, so Blame gives its mutants only when the member has no others.
    static SwitchError Blame(SwitchedFile file, Scaffold[] scaffolds, TextSpan span, string error)
    {
        Scaffold? smallest = null;
        foreach (var scaffold in scaffolds)
        {
            foreach (var branch in scaffold.Branches)
            {
                if (branch.Span.Contains(span)) return new(file, scaffold.Slot, [branch.Number], true, error);
            }
            if (scaffold.Span.Contains(span) && (smallest is null || scaffold.Span.Length < smallest.Span.Length)) smallest = scaffold;
        }
        if (smallest is not null && !smallest.Original.Contains(span)) return new(file, smallest.Slot, Numbers([smallest]), false, error);
        var inPlace = Numbers(Array.FindAll(scaffolds, s => s.Kind != SeatKind.Body));
        return new(file, (smallest ?? scaffolds[0]).Slot, inPlace.Length > 0 ? inPlace : Numbers(scaffolds), false, error);
    }

    static int[] Numbers(Scaffold[] scaffolds)
    {
        var numbers = new SortedSet<int>();
        foreach (var scaffold in scaffolds)
        {
            foreach (var branch in scaffold.Branches) numbers.Add(branch.Number);
        }
        return [.. numbers];
    }

    // A copy must have the original's type, so that the conditional converts neither. Nullability doesn't count, since csc gives only
    // warnings for it. In a when clause or a switch statement's expression, a copy must not be a constant. C# checks which cases a
    // constant can reach (CS8510, CS8120), and the conditional hides that.
    static void CheckTypes(SemanticModel model, SwitchedFile file, Scaffold scaffold, ConcurrentBag<SwitchError> errors)
    {
        var root = file.Tree.GetRoot();
        var original = model.GetTypeInfo(root.FindNode(scaffold.Original));
        SyntaxNode seat = root.FindNode(scaffold.Span);
        while (seat.Parent is ParenthesizedExpressionSyntax) seat = seat.Parent;
        var cases = seat.Parent is WhenClauseSyntax || seat.Parent is SwitchStatementSyntax s && s.Expression == seat;
        foreach (var branch in scaffold.Branches)
        {
            var node = root.FindNode(branch.Copy);
            var copy = model.GetTypeInfo(node);
            if (!SymbolEqualityComparer.Default.Equals(original.Type, copy.Type) || !SymbolEqualityComparer.Default.Equals(original.ConvertedType, copy.ConvertedType))
                errors.Add(new(file, scaffold.Slot, [branch.Number], true, $"the copy's type, {copy.Type?.ToDisplayString() ?? "none"}, isn't the original's, {original.Type?.ToDisplayString() ?? "none"}", true));
            else if (cases && model.GetConstantValue(node).HasValue)
                errors.Add(new(file, scaffold.Slot, [branch.Number], true, "the copy is a constant, which C# checks the cases against", true));
        }
    }
}

// OptionsPath is the path of the mutant's cold copy. The prune reads the .editorconfig severities there, as csc does when it compiles
// the copy, so that both give the same NO_COMPILE.
readonly record struct MutantEdit(string File, int Index, int Length, string Replacement, string? OptionsPath = null);

sealed record SwitchPlan(string?[] Verdict, int[] Numbers, int[] Levels, Seat[][]?[] Ladders, Classified[] Classified, SwitchedFile[] Files, int Largest, int Passes, int Escalated);

static class Switcher
{
    public const int MaxPasses = 6;
    public const int InitializerCopies = 1_000_000;

    public static SwitchPlan Plan(Compilation compilation, CSharpParseOptions parseOptions, IReadOnlyDictionary<string, SwitchFile> files, MutantEdit[] edits,
        Func<int, string, string> switchedPath, string switchClassPath, ParallelOptions options, StringComparer paths, bool warningsAreErrors = false)
    {
        var fileOf = Array.ConvertAll(edits, e => files.GetValueOrDefault(e.File));
        var classified = new Classified[edits.Length];
        Parallel.For(0, edits.Length, options, i => classified[i] = fileOf[i] is { } file
            ? Classifier.Classify(file, edits[i].Index, edits[i].Length, edits[i].Replacement)
            : Classified.ColdFor("its file isn't compiled into the library"));
        var ladders = new Seat[edits.Length][][];
        Parallel.For(0, edits.Length, options, i =>
        {
            if (classified[i].Cold is null) ladders[i] = Array.ConvertAll(classified[i].Bodies, b => Seats.Ladder(fileOf[i]!, b));
        });
        var verdict = new string?[edits.Length];
        var live = new List<int>();
        for (var i = 0; i < edits.Length; i++)
        {
            if (classified[i].Cold is { } reason) verdict[i] = "cold: " + reason;
            // The original compiles, so a syntax error is the mutant's, and fails csc whatever seat its copy takes. A seat's own text
            // could close one, so the check is on the mutant's own file.
            else if (classified[i].Mutated!.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error) verdict[i] = "NO_COMPILE: " + Prune.Text(error);
            else if (Array.Exists(ladders[i], l => l.Length == 0)) verdict[i] = "cold: the body's switch would take its break or goto case, and no smaller seat holds the change";
            else live.Add(i);
        }
        var copied = new Dictionary<(SwitchFile File, int Slot), long>();
        foreach (var i in live)
        {
            foreach (var body in classified[i].Bodies)
            {
                if (fileOf[i]!.Slots[body.Slot].Shape != BodyShape.Initializer) continue;
                ref var total = ref CollectionsMarshal.GetValueRefOrAddDefault(copied, (fileOf[i]!, body.Slot), out _);
                total += body.MutatedSlot.Region.Length;
                if (total > InitializerCopies) verdict[i] = "cold: its initialiser is too long for a copy for each of its mutants";
            }
        }
        live.RemoveAll(i => verdict[i] is not null);
        var fileIndex = new Dictionary<SwitchFile, int>();
        foreach (var key in files.Keys.Order(paths)) fileIndex.TryAdd(files[key], fileIndex.Count);
        var known = new ConcurrentDictionary<(SyntaxTree, int), HashSet<string>>();
        var alone = new Dictionary<int, string?>();
        // A copy can hide a warning that the mutant's own build gives, such as for code that a constant condition makes unreachable.
        if (warningsAreErrors)
        {
            PruneAlone([.. live]);
            foreach (var i in live)
            {
                if (alone[i] is { } error) verdict[i] = "NO_COMPILE: " + error;
            }
            live.RemoveAll(i => verdict[i] is not null);
        }
        // Each member's mutants get numbers in sequence, so that a body's switch is a jump table.
        var order = live.OrderBy(i => fileIndex[fileOf[i]!]).ThenBy(i => classified[i].Bodies[0].Slot).ThenBy(i => i).ToArray();
        var numbers = new int[edits.Length];
        var byNumber = new int[order.Length + 1];
        for (var k = 0; k < order.Length; k++)
        {
            numbers[order[k]] = k + 1;
            byNumber[k + 1] = order[k];
        }
        var levels = new int[edits.Length];
        var caches = fileIndex.Keys.ToDictionary(f => f, _ => new Dictionary<int, SlotText>());
        var previous = new Dictionary<SwitchFile, SwitchedFile>();
        // A mutant that waits keeps its text, so the next pass checks the blamed slots again, even when their text is the same.
        var recheck = new List<(SwitchFile File, int Slot)>();
        SwitchedFile[] switched = [];
        int largest = 0, passes = 0, escalated = 0;
        while (true)
        {
            passes++;
            Budget(fileOf, classified, verdict, levels, ladders);
            largest = 0;
            var byFile = new Dictionary<SwitchFile, List<SwitchMutant>>();
            for (var i = 0; i < edits.Length; i++)
            {
                if (verdict[i] is not null) continue;
                largest = Math.Max(largest, numbers[i]);
                if (!byFile.TryGetValue(fileOf[i]!, out var list)) byFile.Add(fileOf[i]!, list = []);
                var seats = new Seat[ladders[i].Length];
                for (var b = 0; b < seats.Length; b++) seats[b] = SeatAt(ladders[i][b], levels[i]);
                list.Add(new(numbers[i], classified[i], seats));
            }
            var keys = byFile.Keys.OrderBy(f => fileIndex[f]).ToArray();
            var dirty = new ConcurrentDictionary<(SwitchFile File, int Slot), byte>();
            foreach (var slot in recheck) dirty[slot] = 0;
            recheck.Clear();
            switched = new SwitchedFile[keys.Length];
            Parallel.For(0, keys.Length, options, k =>
            {
                var file = keys[k];
                var rewritten = Rewriter.Rewrite(file, byFile[file], caches[file]);
                foreach (var slot in rewritten.Fresh) dirty[(file, slot)] = 0;
                if (!rewritten.Changed && previous.TryGetValue(file, out var same))
                {
                    switched[k] = same;
                    return;
                }
                var text = file.Text.WithChanges(rewritten.Changes);
                var added = 0;
                foreach (var change in rewritten.Changes) added += change.NewText!.Length;
                var path = switchedPath(fileIndex[file], file.Path);
                // An incremental parse pays when the copies are a small part of the file. It costs more than a full parse when they are
                // most of it.
                var tree = added * 4 < file.Text.Length
                    ? file.Tree.WithChangedText(text).WithFilePath(path)
                    : CSharpSyntaxTree.ParseText(SourceText.From(text.ToString(), file.Text.Encoding), parseOptions, path);
                switched[k] = new(file, tree, rewritten.Scaffolds);
            });
            previous.Clear();
            for (var k = 0; k < keys.Length; k++) previous.Add(keys[k], switched[k]);
            var switchTree = CSharpSyntaxTree.ParseText(SourceText.From(SwitchClass.Source(largest, 0, parseOptions.LanguageVersion, SwitchClass.SeesNotNullIfNotNull(compilation)), Encoding.UTF8), parseOptions, switchClassPath);
            if (switched.Length == 0) break;
            var errors = WholeCheck.Errors(compilation, switched, switchTree, options, (f, s) => dirty.ContainsKey((f.File, s)));
            if (errors.Length == 0) break;
            var classError = Array.Find(errors, e => e.File is null);
            if (classError.Error is not null)
            {
                ColdAll(verdict, "cold (whole check): the switch class doesn't compile: " + classError.Error);
                switched = [];
                break;
            }
            var bySlot = new Dictionary<(SwitchFile File, int Slot), List<int>>();
            for (var i = 0; i < edits.Length; i++)
            {
                if (verdict[i] is not null) continue;
                foreach (var body in classified[i].Bodies)
                {
                    if (!bySlot.TryGetValue((fileOf[i]!, body.Slot), out var list)) bySlot.Add((fileOf[i]!, body.Slot), list = []);
                    list.Add(i);
                }
            }
            if (passes > MaxPasses)
            {
                var colded = 0;
                foreach (var error in errors)
                {
                    var members = bySlot.GetValueOrDefault((error.File!.File, error.Slot), []).Concat(error.Mutants.Select(n => byNumber[n]));
                    foreach (var i in members)
                    {
                        if (verdict[i] is not null) continue;
                        verdict[i] = $"cold (whole check): its body still has an error after {MaxPasses} passes: {error.Error}";
                        colded++;
                    }
                }
                if (colded > 0) continue;
                ColdAll(verdict, $"cold (whole check): the whole check still fails after {passes} passes");
                switched = [];
                break;
            }
            var blamed = new SortedDictionary<int, (bool Own, string Error)>();
            foreach (var error in errors)
            {
                foreach (var number in error.Mutants)
                {
                    var i = byNumber[number];
                    if (verdict[i] is not null) continue;
                    if (!blamed.TryGetValue(i, out var was) || error.Own && !was.Own) blamed[i] = (error.Own, error.Error);
                }
            }
            PruneAlone([.. blamed.Keys]);
            // An error in a branch may come from the code before it: C# reports a variable that isn't assigned only at its first use,
            // which can be in another mutant's copy.
            var suspectSlots = new HashSet<(SwitchFile File, int Slot)>();
            foreach (var error in errors)
            {
                if (error.Own && !error.Local && alone[byNumber[error.Mutants[0]]] is null) suspectSlots.Add((error.File!.File, error.Slot));
            }
            PruneAlone([.. suspectSlots.SelectMany(s => bySlot.GetValueOrDefault(s, [])).Distinct()]);
            var culpritSlots = new HashSet<(SwitchFile File, int Slot)>();
            foreach (var slot in suspectSlots)
            {
                foreach (var i in bySlot.GetValueOrDefault(slot, []))
                {
                    if (alone[i] is not { } aloneError) continue;
                    culpritSlots.Add(slot);
                    if (blamed.ContainsKey(i)) continue;
                    verdict[i] = "NO_COMPILE: " + aloneError;
                    foreach (var body in classified[i].Bodies) recheck.Add((fileOf[i]!, body.Slot));
                }
            }
            // A mutant waits a pass when another mutant may cause its error. That other mutant doesn't compile alone, or an error in
            // its own branch moves it up its ladder.
            var waiting = new HashSet<int>();
            foreach (var error in errors)
            {
                if (error.Own && !error.Local && culpritSlots.Contains((error.File!.File, error.Slot)) && alone[byNumber[error.Mutants[0]]] is null) waiting.Add(byNumber[error.Mutants[0]]);
            }
            foreach (var error in errors)
            {
                if (error.Own || error.Mutants.Length < 2) continue;
                if (!Array.Exists(error.Mutants, n => blamed.TryGetValue(byNumber[n], out var b) && (b.Own || alone[byNumber[n]] is not null))) continue;
                foreach (var number in error.Mutants)
                {
                    if (blamed.TryGetValue(byNumber[number], out var b) && !b.Own && alone[byNumber[number]] is null) waiting.Add(byNumber[number]);
                }
            }
            foreach (var (i, (_, error)) in blamed)
            {
                foreach (var body in classified[i].Bodies) recheck.Add((fileOf[i]!, body.Slot));
                if (alone[i] is { } aloneError) verdict[i] = "NO_COMPILE: " + aloneError;
                else if (passes < MaxPasses && waiting.Contains(i)) continue;
                else if (passes < MaxPasses && levels[i] < MaxLevel(ladders[i]))
                {
                    levels[i]++;
                    escalated++;
                }
                else verdict[i] = "cold (whole check): " + error;
            }
        }
        void PruneAlone(int[] mutants)
        {
            var unknown = Array.FindAll(mutants, i => !alone.ContainsKey(i));
            var results = new string?[unknown.Length];
            Parallel.For(0, unknown.Length, options, k => results[k] = Prune.FirstError(compilation, fileOf[unknown[k]]!, classified[unknown[k]], edits[unknown[k]].OptionsPath, known));
            for (var k = 0; k < unknown.Length; k++) alone.Add(unknown[k], results[k]);
        }
        return new(verdict, numbers, levels, ladders, classified, switched, largest, passes, escalated);
    }

    static void ColdAll(string?[] verdict, string why)
    {
        for (var i = 0; i < verdict.Length; i++) verdict[i] ??= why;
    }

    public static Seat SeatAt(Seat[] ladder, int level) => ladder[Math.Min(level, ladder.Length - 1)];

    static int MaxLevel(Seat[][] ladders)
    {
        var most = 0;
        foreach (var ladder in ladders) most = Math.Max(most, ladder.Length - 1);
        return most;
    }

    // Past one of its limits, the JIT never optimises a method. Of the limits, 2,000 blocks comes first. In 15 public libraries, 99%
    // of the methods of 500 tokens or more had at most 0.157 blocks a token. So 10,000 tokens stay under it. A copy costs 1.5 times its
    // tokens, which a measure of the IL found. A copy in a local function is a method of its own, so it costs only the call.
    const int MaxTokens = 10_000, CaseTokens = 15;

    static void Budget(SwitchFile?[] fileOf, Classified[] classified, string?[] verdict, int[] levels, Seat[][][] ladders)
    {
        var bySlot = new Dictionary<(SwitchFile File, int Slot), List<(int Mutant, int Body)>>();
        for (var i = 0; i < fileOf.Length; i++)
        {
            if (verdict[i] is not null) continue;
            for (var b = 0; b < classified[i].Bodies.Length; b++)
            {
                var key = (fileOf[i]!, classified[i].Bodies[b].Slot);
                if (!bySlot.TryGetValue(key, out var list)) bySlot.Add(key, list = []);
                list.Add((i, b));
            }
        }
        foreach (var ((file, slot), list) in bySlot)
        {
            // An initialiser's copies go in the type's constructors: a static constructor runs once, and an instance constructor that is
            // past a limit only runs slower.
            if (file.Slots[slot].Shape == BodyShape.Initializer) continue;
            var body = file.Slots[slot].Body.DescendantTokens().Count();
            var inline = file.InlineReasons[slot] is not null;
            var call = CaseTokens + BodySlots.Parameters(file.Slots[slot]).Count;
            var seats = CopySeats(list, ladders, levels);
            var costs = new int[list.Count];
            var total = body;
            for (var k = 0; k < list.Count; k++)
            {
                var (i, b) = list[k];
                costs[k] = seats[k].Kind != SeatKind.Body ? Tokens(classified[i].Mutated!.GetRoot(), Seats.CopySpan(seats[k].Span, classified[i].Bodies[b])) * 3 / 2 + CaseTokens
                    : inline ? body * 3 / 2 + CaseTokens : call;
                total += costs[k];
            }
            if (total <= MaxTokens) continue;
            var order = new int[list.Count];
            for (var k = 0; k < order.Length; k++) order[k] = k;
            Array.Sort(order, (a, b) => costs[b] != costs[a] ? costs[b].CompareTo(costs[a]) : list[a].Mutant.CompareTo(list[b].Mutant));
            foreach (var k in order)
            {
                if (inline || total <= MaxTokens) break;
                var (i, b) = list[k];
                if (verdict[i] is not null || seats[k].Kind == SeatKind.Body) continue;
                levels[i] = Math.Max(levels[i], ladders[i][b].Length - 1);
                total += call - costs[k];
                costs[k] = call;
            }
            foreach (var k in order)
            {
                if (total <= MaxTokens) break;
                var i = list[k].Mutant;
                if (verdict[i] is not null) continue;
                verdict[i] = "cold: its method can't hold another copy under the JIT's limits";
                total -= costs[k];
            }
        }
    }

    static int Tokens(SyntaxNode root, TextSpan span) => root.DescendantTokens(span).Count(t => span.Contains(t.Span));

    // Where runs cross, a run's copy takes its group's statements, which are more than its own.
    static Seat[] CopySeats(List<(int Mutant, int Body)> list, Seat[][][] ladders, int[] levels)
    {
        var seats = new Seat[list.Count];
        for (var k = 0; k < seats.Length; k++) seats[k] = SeatAt(ladders[list[k].Mutant][list[k].Body], levels[list[k].Mutant]);
        var merged = Seats.Merged(seats);
        return Array.ConvertAll(seats, s => Seats.MergedSeat(s, merged));
    }
}

static class SwitchClass
{
    public const string FileName = "CsCheckMutants.MutantSwitch.cs";

    /// <summary>The environment variable that holds the worker's first mutant, which worker.cs sets before its first call into a library.</summary>
    public const string FirstMutantVariable = "CSCHECK_FIRST_MUTANT";

    // It compiles at C# 7.3, for netstandard2.0 libraries. The worker's numbers run on through the switched libraries, so each library
    // takes only its own, which follow its offset. The first mutant also comes from the environment, since a module initialiser runs
    // before the worker's first Set and can run mutated code. Only the first run of a mutant's code in a generation sets its bit, so
    // code that runs again costs one read. With TUnit, the worker knows of a test only later, so each hit reads an ambient generation.
    public static string Source(int largestNumber, int offset, LanguageVersion version, bool notNullIfNotNull) => """
        // <auto-generated/>
        namespace CsCheckMutants
        {
            internal static class MutantSwitch
            {
                static readonly int _start = StartMutant();
                public static int Active = Own(_start);
                static bool _covering = _start == 0;
                static readonly long[] _covered = new long[__WORDS__];
                static int _generation;
                static long[] _records = new long[4096];
                static int _recordCount;
                static int _ran;
                static bool _ranSinceSet;
                static int[] _ranIn = new int[64];
                static int _ranInCount;
                static volatile bool _halted;
                static bool _timedOut;
                static bool _deep;
                static readonly object _lock = new object();
                static global::System.Func<int> _ambient;
                static int[] _last;
                static int _lastRan;

                [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
                public static void Cover(int number) { if (_covering && (_covered[number >> 6] & 1L << number) == 0) Mark(number); }

                [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
                static void Mark(int number)
                {
                    if (_ambient != null) { MarkAmbient(number); return; }
                    var at = number >> 6;
                    var bit = 1L << number;
                    while (true)
                    {
                        var word = _covered[at];
                        if ((word & bit) != 0 || global::System.Threading.Interlocked.CompareExchange(ref _covered[at], word | bit, word) == word) return;
                    }
                }

                static void MarkAmbient(int number)
                {
                    var generation = _ambient();
                    var last = _last;
                    if (global::System.Threading.Volatile.Read(ref last[number]) == generation) return;
                    lock (_lock)
                    {
                        if (last[number] == generation) return;
                        last[number] = generation;
                        if (_recordCount == _records.Length) global::System.Array.Resize(ref _records, _recordCount * 2);
                        _records[_recordCount++] = (long)generation << 32 | (uint)(number + __OFFSET__);
                    }
                }

                // The active mutant's code ran. Only its first run in a generation writes, so the threads that run it share the field.
                [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
                public static void Ran() { if (_ambient != null) RanAmbient(); else if (_ran == 0) { _ran = 1; _ranSinceSet = true; } }

                [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
                static void RanAmbient()
                {
                    _ranSinceSet = true;
                    var generation = _ambient();
                    if (global::System.Threading.Volatile.Read(ref _lastRan) == generation) return;
                    lock (_lock)
                    {
                        if (_lastRan == generation) return;
                        _lastRan = generation;
                        if (_ranInCount == _ranIn.Length) global::System.Array.Resize(ref _ranIn, _ranInCount * 2);
                        _ranIn[_ranInCount++] = generation;
                    }
                }

                public static void Enter() { if (_halted) ThrowTimeout(); CheckStack(); }

                [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
                public static void Loop() { if (_halted) ThrowTimeout(); }

                // The condition of an expression copy: Ran and Enter, and then true.
                public static bool In() { Ran(); Enter(); return true; }

                // The condition of an initialiser's copy: In when its mutant is on, and else a cover of the original.
                public static bool On(int number) { if (Active == number) return In(); Cover(number); return false; }

                // An initialiser's value, converted to the member's type as the initialiser converts it.
                [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
                __AS__

                [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
                static void ThrowTimeout() { _timedOut = true; throw new global::System.TimeoutException("cscheck: the mutant ran past its time budget"); }

                // A mutant that recurses with no end stops here, since no process lives through a stack overflow.
                static void CheckStack()
                {
                    try { global::System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack(); }
                    catch (global::System.InsufficientExecutionStackException) { _deep = true; throw; }
                }

                static int StartMutant()
                {
                    int start;
                    return int.TryParse(global::System.Environment.GetEnvironmentVariable("__VARIABLE__"), global::System.Globalization.NumberStyles.None,
                        global::System.Globalization.CultureInfo.InvariantCulture, out start) ? start : -1;
                }

                static int Own(int active) { return active > __OFFSET__ && active <= __LAST__ ? active - __OFFSET__ : 0; }

                // The records of the generation that ends: the generation, if the active mutant's code ran in it, and while the switch covers, a
                // generation and mutant number for each bit, which it clears. The caller holds the lock.
                static void Flush()
                {
                    if (global::System.Threading.Interlocked.Exchange(ref _ran, 0) != 0)
                    {
                        if (_ranInCount == _ranIn.Length) global::System.Array.Resize(ref _ranIn, _ranInCount * 2);
                        _ranIn[_ranInCount++] = _generation;
                    }
                    if (!_covering) return;
                    for (var at = 0; at < _covered.Length; at++)
                    {
                        if (_covered[at] == 0) continue;
                        var word = unchecked((ulong)global::System.Threading.Interlocked.Exchange(ref _covered[at], 0));
                        var number = (at << 6) + __OFFSET__;
                        while (word != 0)
                        {
                            if ((word & 0xFF) == 0) { word >>= 8; number += 8; continue; }
                            if ((word & 1) != 0)
                            {
                                if (_recordCount == _records.Length) global::System.Array.Resize(ref _records, _recordCount * 2);
                                _records[_recordCount++] = (long)_generation << 32 | (uint)number;
                            }
                            word >>= 1;
                            number++;
                        }
                    }
                }

                public static void Set(int active, bool covering)
                {
                    Active = Own(active);
                    _halted = false; _timedOut = false; _deep = false; _ranSinceSet = false;
                    lock (_lock)
                    {
                        Flush();
                        _ranInCount = 0;
                        _lastRan = 0;
                        _covering = covering;
                        if (covering) global::System.Array.Clear(_covered, 0, _covered.Length);
                    }
                }
                public static void Begin(int generation) { lock (_lock) { Flush(); _generation = generation; } }
                public static void Ambient(global::System.Func<int> generation) { lock (_lock) { Flush(); _last = new int[_covered.Length * 64]; _ambient = generation; } }
                public static void Halt() { _halted = true; }
                public static int State() { return (_ranSinceSet ? 1 : 0) | (_timedOut ? 2 : 0) | (_deep ? 4 : 0); }
                public static long[] TakeCovered() { lock (_lock) { Flush(); var covered = new long[_recordCount]; global::System.Array.Copy(_records, covered, _recordCount); _recordCount = 0; return covered; } }
                public static int[] TakeRanIn() { lock (_lock) { Flush(); var ranIn = new int[_ranInCount]; global::System.Array.Copy(_ranIn, ranIn, _ranInCount); _ranInCount = 0; return ranIn; } }
            }
        }
        """.Replace("__AS__", As(version, notNullIfNotNull))
        .Replace("__WORDS__", Invariant((largestNumber >> 6) + 1)).Replace("__OFFSET__", Invariant(offset)).Replace("__LAST__", Invariant(offset + largestNumber))
        .Replace("__VARIABLE__", FirstMutantVariable);

    /// <summary>Whether a library sees the attribute that lets As keep a value's null state. netstandard2.0 doesn't have it.</summary>
    public static bool SeesNotNullIfNotNull(Compilation compilation) =>
        compilation.GetTypeByMetadataName("System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute") is { } attribute && compilation.IsSymbolAccessibleWithin(attribute, compilation.Assembly);

    // A T? parameter takes a value that may be null with no warning, as the member can, such as one with [AllowNull]. A T parameter
    // warns. T? converts as T does. C# 9 is the first to allow T? on a type parameter with no constraint. The result keeps the
    // value's null state, since Roslyn carries an initialiser's null state into the constructors and the initialisers after it.
    static string As(LanguageVersion version, bool notNullIfNotNull)
    {
        var keepsState = notNullIfNotNull ? "[return: global::System.Diagnostics.CodeAnalysis.NotNullIfNotNull(\"value\")]\n        " : "";
        return version >= LanguageVersion.CSharp9
            ? "#nullable enable\n        " + keepsState + "public static T As<T>(T? value) { return value!; }\n#nullable restore"
            : keepsState + "public static T As<T>(T value) { return value; }";
    }

    static string Invariant(int number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

// The generators' trees are the files that csc wrote to /generatedfilesout in the unchanged build, so that no generator runs in this
// process. A generator built against a newer Roslyn than this process's would not load. Also, csc's own output can't differ from
// csc's. Nullable analysis is off when no compiler warning is an error, since it gives only warnings. It is about a third of the
// time that a body takes to bind.
sealed record LibraryCompilation(CSharpCommandLineArguments Arguments, CSharpParseOptions ParseOptions, Compilation Compilation, Dictionary<string, SyntaxTree> Trees, string[] Problems, bool WarningsAreErrors)
{
    public static LibraryCompilation Create(string[] arguments, string directory, string assemblyName, string[] generatedFiles, Func<string, SourceText> read, StringComparer paths)
    {
        var parsed = CSharpCommandLineParser.Default.Parse(arguments, directory, sdkDirectory: null);
        var problems = parsed.Errors.Where(e => e.Severity == DiagnosticSeverity.Error).Select(e => "csc argument: " + e.GetMessage()).ToArray();
        var set = AnalyzerConfigSet.Create(ImmutableArray.CreateRange(parsed.AnalyzerConfigPaths, p => AnalyzerConfig.Parse(SourceText.From(File.ReadAllText(p)), p)));
        var files = parsed.SourceFiles;
        var warningsAreErrors = MakesWarningsErrors(parsed.CompilationOptions, set, files);
        var parseOptions = warningsAreErrors
            ? parsed.ParseOptions
            : parsed.ParseOptions.WithFeatures(parsed.ParseOptions.Features.Append(new("run-nullable-analysis", "never")));
        var trees = new SyntaxTree[files.Length + generatedFiles.Length];
        Parallel.For(0, trees.Length, i =>
        {
            var path = i < files.Length ? files[i].Path : generatedFiles[i - files.Length];
            trees[i] = CSharpSyntaxTree.ParseText(read(path), parseOptions, path);
        });
        var references = ImmutableArray.CreateRange(parsed.MetadataReferences, r => MetadataReference.CreateFromFile(r.Reference, r.Properties));
        // The arguments have no /out, so the caller gives the assembly name, which InternalsVisibleTo checks.
        var options = parsed.CompilationOptions
            .WithSyntaxTreeOptionsProvider(new TreeOptions(set))
            .WithSourceReferenceResolver(new SourceFileResolver(ImmutableArray<string>.Empty, directory, parsed.PathMap));
        var byPath = new Dictionary<string, SyntaxTree>(files.Length, paths);
        for (var i = 0; i < files.Length; i++) byPath.Add(Path.GetFullPath(trees[i].FilePath), trees[i]);
        return new(parsed, parseOptions, CSharpCompilation.Create(assemblyName, trees, references, options), byPath, problems, warningsAreErrors);
    }

    // The bulk dotnet_analyzer_diagnostic settings don't reach compiler diagnostics.
    static bool MakesWarningsErrors(CSharpCompilationOptions options, AnalyzerConfigSet set, ImmutableArray<CommandLineSourceFile> files)
    {
        static bool Any(IEnumerable<KeyValuePair<string, ReportDiagnostic>> severities) =>
            severities.Any(s => s.Value == ReportDiagnostic.Error && s.Key.StartsWith("CS", StringComparison.OrdinalIgnoreCase));
        if (options.GeneralDiagnosticOption == ReportDiagnostic.Error || Any(options.SpecificDiagnosticOptions) || Any(set.GlobalConfigOptions.TreeOptions)) return true;
        foreach (var file in files)
        {
            if (Any(set.GetOptionsForSourcePath(file.Path).TreeOptions)) return true;
        }
        return false;
    }

    sealed class TreeOptions(AnalyzerConfigSet set) : SyntaxTreeOptionsProvider
    {
        readonly ConcurrentDictionary<string, AnalyzerConfigOptionsResult> _results = new();

        AnalyzerConfigOptionsResult For(SyntaxTree tree) => _results.GetOrAdd(tree.FilePath, set.GetOptionsForSourcePath);

        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) =>
            For(tree).AnalyzerOptions.TryGetValue("generated_code", out var value) && bool.TryParse(value, out var generated)
                ? generated ? GeneratedKind.MarkedGenerated : GeneratedKind.NotGenerated
                : GeneratedKind.Unknown;

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            For(tree).TreeOptions.TryGetValue(diagnosticId, out severity);

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            set.GlobalConfigOptions.TreeOptions.TryGetValue(diagnosticId, out severity);
    }
}

// Without its copies, probes and scaffolds, a switched file is its original token for token, with each token at its line. Each
// copy without its probes is its mutant's text, with each token at its line in the mutated file. Both sides leave out the
// brackets, semicolons, arrows, and return and get keywords that the rewrite adds or takes away.
static class SwitchChecks
{
    public static List<string> RoundTrip(SwitchFile original, SwitchedFile switched, Func<int, SyntaxTree> mutatedOf, int limit = 10)
    {
        var problems = new List<string>();
        var tree = switched.Tree;
        var root = tree.GetRoot();
        var kept = new List<SyntaxToken>();
        foreach (var token in root.DescendantTokens())
        {
            if (Counts(token) && InOriginalText(token.Span, switched.Scaffolds)) kept.Add(token);
        }
        Compare(problems, "the original text", kept, Tokens(original.Tree, original.Tree.GetRoot().FullSpan), original.Path, limit);
        foreach (var scaffold in switched.Scaffolds)
        {
            foreach (var branch in scaffold.Branches)
            {
                if (branch.Source.IsEmpty || problems.Count >= limit) continue;
                var copy = branch.Copy.IsEmpty ? branch.Span : branch.Copy;
                var tokens = new List<SyntaxToken>();
                foreach (var token in root.DescendantTokens(copy))
                {
                    if (copy.Contains(token.Span) && Counts(token) && tree.GetLineVisibility(token.SpanStart) != LineVisibility.Hidden) tokens.Add(token);
                }
                Compare(problems, $"the copy of mutant {branch.Number}", tokens, Tokens(mutatedOf(branch.Number), branch.Source), original.Path, limit);
            }
        }
        return problems;
    }

    static bool InOriginalText(TextSpan span, Scaffold[] scaffolds)
    {
        foreach (var scaffold in scaffolds)
        {
            if (!scaffold.Span.Contains(span)) continue;
            if (!scaffold.Original.Contains(span)) return false;
        }
        return true;
    }

    static List<SyntaxToken> Tokens(SyntaxTree tree, TextSpan span)
    {
        var tokens = new List<SyntaxToken>();
        foreach (var token in tree.GetRoot().DescendantTokens(span))
        {
            if (span.Contains(token.Span) && !token.Span.IsEmpty && !Structural(token)) tokens.Add(token);
        }
        return tokens;
    }

    static bool Counts(SyntaxToken token) => !token.Span.IsEmpty && !Structural(token) && !InProbe(token);

    static bool Structural(SyntaxToken token) => token.Kind() is SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken or SyntaxKind.OpenParenToken
        or SyntaxKind.CloseParenToken or SyntaxKind.SemicolonToken or SyntaxKind.EqualsGreaterThanToken or SyntaxKind.ReturnKeyword or SyntaxKind.GetKeyword;

    static bool InProbe(SyntaxToken token) =>
        token.Parent?.FirstAncestorOrSelf<ExpressionStatementSyntax>() is { Expression: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: var type } } }
        && type is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "MutantSwitch", Expression: AliasQualifiedNameSyntax { Name.Identifier.ValueText: "CsCheckMutants" } };

    static void Compare(List<string> problems, string what, List<SyntaxToken> switched, List<SyntaxToken> expected, string path, int limit)
    {
        var count = Math.Min(switched.Count, expected.Count);
        for (var k = 0; k < count && problems.Count < limit; k++)
        {
            var (s, e) = (switched[k], expected[k]);
            var line = e.SyntaxTree!.GetLineSpan(e.Span).StartLinePosition.Line + 1;
            if (s.Text != e.Text)
            {
                problems.Add($"{what}: token {k} is '{s.Text}' where line {line} has '{e.Text}'");
                return;
            }
            var mapped = s.SyntaxTree!.GetMappedLineSpan(s.Span);
            var visible = s.SyntaxTree.GetLineVisibility(s.SpanStart) != LineVisibility.Hidden;
            if (!visible || mapped.StartLinePosition.Line + 1 != line || !string.Equals(mapped.Path, path, StringComparison.OrdinalIgnoreCase))
                problems.Add($"{what}: '{s.Text}' of line {line} maps to {(visible ? "" : "hidden ")}line {mapped.StartLinePosition.Line + 1} of {mapped.Path}");
        }
        if (switched.Count != expected.Count && problems.Count < limit)
            problems.Add($"{what}: {switched.Count} tokens where there are {expected.Count}");
    }
}
