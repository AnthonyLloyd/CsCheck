#!/usr/bin/env dotnet
#:property TargetFramework=net8.0
#:property AssemblyName=CsCheckMutants.Worker
#:property UseAppHost=false
#:property PublishAot=false
#:property Optimize=true
#:property ManagePackageVersionsCentrally=false
#:property TreatWarningsAsErrors=false
#:property RunAnalyzers=false
#:property LangVersion=latest
#:property Nullable=enable

// The warm test host that mutants.cs starts in each copy of a test project's output. It starts with the project's runtimeconfig.json
// and deps.json, so assemblies and native libraries resolve as they do under dotnet test. It loads the tests once, through the test
// framework's own runner in this process. Then it runs the tests that each command names, with one reply for each command. The
// commands and replies go over the parent's named pipe, since a test, or a process that it starts, can write to stdout. The worker
// uses only the BCL and binds each framework by name, so one net8.0 build runs in a test project on any .NET from 8.
// dotnet exec --runtimeconfig <test>.runtimeconfig.json --depsfile <test>.deps.json worker.dll <test dll> <pipe name> <data folder>
//   <first mutant> [<library>...]
//
// Each library is one that mutants.cs built with its mutants behind a switch, the CsCheckMutants.MutantSwitch class. A first mutant
// other than 0 is on from the start. So it is on while a library's module initialiser runs and while the framework finds the tests,
// as in a new test host. On the testing platform, the first worker finds the tests before READY, with no mutant on. It writes them to
// platform-tests.txt beside the data folder, where each later worker reads them.
//
// The worker writes its files in the data folder, so that none of the test project's own files changes. With no first mutant, it
// writes loaded.txt there, with the number of each mutant whose statements ran while the libraries and the tests loaded. The parent
// writes the project's test run parameters to parameters.txt there, with a name and a value on each line, split by a tab. It writes
// NUnit's settings to settings.txt in the same way: the seed, and any test name pattern. The VSTest adapters read runsettings.xml
// there, a copy of the project's runsettings, when the project has one.
//
// Each command names tests by their index in tests.txt, one at a time or as ranges such as 12-40. The worker writes tests.txt and
// then replies READY <framework and version>, or FAIL <message> when it can't start. The reply to a command that throws is
// ERROR <message>.
//   COVER <ms> <tests>       Runs the tests with no mutant on, and records which mutants' code each test and fixture runs. Then it
//                            writes coverage.bin and failures.txt, and replies COVERED <ms> <working set bytes>.
//   RUN <mutant> <ms>[,<busy ms>[,<factor>,<slack ms>]] <tests> [/ <tests>]...
//                            Makes the mutant the active one in each library. Then it runs each list in a run of its own, in turn,
//                            to the first failure. It replies RES <mutant> <status> <state> <ms> <killer or -1> <working set bytes>
//                            <message>. The <state> is 1 when the run reached the mutant's code, plus 2 when a guard stopped it. It is
//                            4 more when the stack guard stopped a recursion with no end.
//   REACH                    Writes reach.bin for the last RUN, and replies REACHED.
//   CLEAN <ms> <tests>       Runs the tests with no mutant on, to the first failure. Then it replies CLEAN PASSED <ms>, or it replies
//                            CLEAN FAILED <ms> <the test that failed, or -1 for a failure outside every test>.
//   ITER <factor> [<seed>]   Sets CsCheck's Check.Iter to the factor times its first value, and Check.Seed to the seed or its first
//                            value. Then it replies ITER <iterations>, or ITER 0 when the tests don't use CsCheck.
//   QUIT
//
// coverage.bin holds four lists of longs, and each list starts with the number of items in it. The first gives each test's outcome
// in the high 32 bits and its index in the low, and then its microseconds. The second gives each hit once, with an owner in the high
// 32 bits and a mutant in the low. The third gives the index of each fixture that ran, and then its microseconds with its one-time
// set-up and tear-down. The fourth gives each test whose window was its fixture's. An owner is a test's index, -2 less a fixture's
// index, or -1 for the code outside every fixture.
//
// reach.bin holds three lists of ints in the same way. The first two give the owners that the last RUN ran and those in which the
// mutant's code ran, in order. The third gives each test whose window was its fixture's. failures.txt has a line for each failure:
// the test, or -1 for a failure outside every test, and then the message. times.bin, which the parent writes after the coverage pass,
// holds each test's microseconds in that pass as a long, or 0 for no limit.
//
// The <ms> is the most time that the framework may take with no event, or for a RUN in all. The process is busy when it uses half a
// core or more, as a loop does. A test that waits for a time limit of its own uses next to none. Past a <busy ms> other than 0, a RUN
// also stops while the process is busy. With a <factor>, a busy RUN also stops when the test that runs is past <factor> times its time
// in times.bin, plus <slack ms>.
//
// Past any of these limits, the guards in the mutant's code throw, and the run gets 500 ms more to end. Then the worker replies
// TIMEOUT <test or -1> [<test that failed>]... to a COVER or a CLEAN, or RES with TIMEOUT to a RUN. It exits with code 87, since
// nothing else stops a test that doesn't return. NUnit 3 fails a test that goes past its [Timeout], but doesn't stop it. So after
// one, the worker replies RESTART <reason> to the next command and exits with code 88. It does the same when a thread that a RUN
// started runs the mutant's code after the run, where the guards throw.

using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

if (args.Length < 4)
{
    Console.Error.WriteLine("usage: dotnet exec --runtimeconfig <test>.runtimeconfig.json --depsfile <test>.deps.json worker.dll <test dll> <pipe name> <data folder> <first mutant> [<library>...]");
    return 2;
}
var pipe = new NamedPipeClientStream(".", args[1], PipeDirection.InOut, PipeOptions.Asynchronous);
pipe.Connect(30_000);
var replies = new Replies(pipe);
var commands = new StreamReader(pipe, new UTF8Encoding(false), false, 1 << 16);
Console.SetIn(TextReader.Null);
// As in VSTest's test host, a failed Debug or Trace assert throws, and doesn't end the process.
Trace.Listeners.Clear();
Trace.Listeners.Add(new AssertListener());
Quiet.Prepare();
Console.Error.WriteLine($"worker: .NET {Environment.Version}, {(System.Runtime.GCSettings.IsServerGC ? "server" : "workstation")} GC, {Environment.ProcessorCount} processors");
var testPath = Path.GetFullPath(args[0]);
var directory = Path.GetDirectoryName(testPath)!;
var data = Path.GetFullPath(args[2]);
Runner runner;
Switches switches;
bool[] setUp;
try
{
    var first = int.Parse(args[3], NumberStyles.None, CultureInfo.InvariantCulture);
    // A library's module initialiser runs before the first Set, so each switch class takes the first mutant from here too.
    Environment.SetEnvironmentVariable("CSCHECK_FIRST_MUTANT", first.ToString(CultureInfo.InvariantCulture));
    switches = Switches.Bind(args[4..]);
    // A framework makes some values once, while it finds the tests, such as NUnit's TestCaseSource arguments or the theory data that
    // xUnit lists. With no mutant on, they come from the original code, as does the work of a module initialiser. A new test host
    // makes them with the mutant's code. So loaded.txt lists each mutant whose statements ran then.
    switches.Set(first, covering: first == 0);
    Environment.CurrentDirectory = directory;
    runner = Runner.For(testPath, data);
    if (first == 0) File.WriteAllLines(Path.Combine(data, "loaded.txt"), Array.ConvertAll(switches.TakeCovered(), record => ((uint)record).ToString(CultureInfo.InvariantCulture)));
    switches.Set(first);
    runner.Find(first);
    (var stateless, setUp) = FixtureClasses.Of(runner.Tests, Assembly.Load(AssemblyName.GetAssemblyName(testPath)));
    runner.Tests.Write(Path.Combine(data, "tests.txt"), stateless);
}
catch (Exception e)
{
    replies.Write("FAIL " + Format.Message(e));
    return 1;
}
replies.Write("READY " + runner.Version);
var host = new Host(runner, switches, replies, directory, data, setUp);
try
{
    for (string? line; (line = commands.ReadLine()) is not null && line != "QUIT";)
    {
        try { host.Execute(line.TrimStart('\uFEFF')); }
        catch (Exception e) { replies.Write("ERROR " + Format.Message(e)); }
    }
}
catch (IOException) { }
// A foreground thread that a test started can keep the process alive.
Environment.Exit(0);
return 0;

enum Outcome : byte { NotRun, Passed, Failed, Skipped, Inconclusive, Warning }

static class Outcomes
{
    // A test can give more than one result, such as data rows that run as one test.
    public static Outcome Merge(Outcome first, Outcome second) => Rank(second) > Rank(first) ? second : first;

    static int Rank(Outcome outcome) => outcome switch { Outcome.Failed => 3, Outcome.Passed => 2, Outcome.NotRun => 0, _ => 1 };
}

sealed class Replies(Stream stream)
{
    readonly StreamWriter _writer = new(stream, new UTF8Encoding(false), 1 << 16) { AutoFlush = false, NewLine = "\n" };

    public void Write(string line)
    {
        // The watchdog's thread can write a reply too.
        lock (_writer)
        {
            _writer.WriteLine(line);
            _writer.Flush();
        }
    }
}

// A fixture is a class of tests, or an NUnit TestFixture suite, of which a parameterised fixture has one for each set of arguments.
// A filter can name a trait, such as a category.
sealed record TestList(string[] Names, int[] Fixtures, string[] FixtureNames, (string Class, string Method)[] Methods, (int Test, string Name, string Value)[] Traits)
{
    public int Count => Names.Length;

    public void Write(string path, bool[] stateless)
    {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false)) { NewLine = "\n" };
        writer.WriteLine($"F {FixtureNames.Length}");
        foreach (var name in FixtureNames) writer.WriteLine(Text.Escape(name));
        writer.WriteLine($"T {Count}");
        for (var i = 0; i < Count; i++) writer.WriteLine($"{Fixtures[i]}\t{Text.Escape(Names[i])}");
        writer.WriteLine($"M {Count}");
        foreach (var (className, method) in Methods) writer.WriteLine($"{Text.Escape(className)}\t{Text.Escape(method)}");
        writer.WriteLine($"P {Traits.Length}");
        foreach (var (test, name, value) in Traits) writer.WriteLine($"{test}\t{Text.Escape(name)}\t{Text.Escape(value)}");
        writer.WriteLine($"S {stateless.Count(s => s)}");
        for (var fixture = 0; fixture < stateless.Length; fixture++)
        {
            if (stateless[fixture]) writer.WriteLine(fixture.ToString(CultureInfo.InvariantCulture));
        }
    }
}

// A class is stateless when it has no place to keep a value from one test for the next. A constructor parameter is such a place,
// since through it a framework gives the tests a fixture that they share. A class has a set-up when it has one-time set-up code that
// a runner can run in the window of the class's first test. The framework makes the value of a constructor parameter or a data
// source property in that window. An assembly-level hook in any class runs in the first test of a run, so every class has a set-up.
static class FixtureClasses
{
    const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public static (bool[] Stateless, bool[] SetUp) Of(TestList list, Assembly tests)
    {
        var stateless = new bool[list.FixtureNames.Length];
        var setUp = new bool[list.FixtureNames.Length];
        Array.Fill(stateless, true);
        var everywhere = Array.Exists(Reflect.Types(tests), type => Read(() => Array.Exists(type.GetMethods(Declared), method => Hook(method) == "Assembly"), true));
        var kinds = new Dictionary<string, (bool Stateless, bool SetUp)>(StringComparer.Ordinal);
        for (var i = 0; i < list.Count; i++)
        {
            if (list.Fixtures[i] is not (>= 0 and var fixture)) continue;
            var className = list.Methods[i].Class;
            if (!kinds.TryGetValue(className, out var kind)) kinds.Add(className, kind = tests.GetType(className, throwOnError: false) is { } type ? Read(() => Kind(type), (false, true)) : (false, true));
            stateless[fixture] &= kind.Stateless;
            setUp[fixture] |= everywhere || kind.SetUp;
        }
        return (stateless, setUp);
    }

    static (bool Stateless, bool SetUp) Kind(Type type)
    {
        var injected = Array.Exists(type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic), c => c.GetParameters().Length > 0);
        var (stateless, setUp) = (!injected, injected);
        for (var t = type; t is not null && t != typeof(object); t = t.BaseType)
        {
            stateless &= !Array.Exists(t.GetFields(Declared), field => !field.IsLiteral && !(field.IsInitOnly && Unchanging(field.FieldType)));
            setUp |= Array.Exists(t.GetMethods(Declared), method => Hook(method) == "Class")
                || Array.Exists(t.GetProperties(Declared), property => property.CustomAttributes.Any(a => a.AttributeType.Name.Contains("DataSource", StringComparison.Ordinal)));
        }
        return (stateless, setUp);
    }

    static string? Hook(MethodInfo method)
    {
        foreach (var attribute in method.CustomAttributes)
        {
            var name = attribute.AttributeType.FullName;
            if (name is "Microsoft.VisualStudio.TestTools.UnitTesting.ClassInitializeAttribute" or "Microsoft.VisualStudio.TestTools.UnitTesting.ClassCleanupAttribute") return "Class";
            if (name is "Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyInitializeAttribute" or "Microsoft.VisualStudio.TestTools.UnitTesting.AssemblyCleanupAttribute") return "Assembly";
            if (name is not ("TUnit.Core.BeforeAttribute" or "TUnit.Core.AfterAttribute" or "TUnit.Core.BeforeEveryAttribute" or "TUnit.Core.AfterEveryAttribute")
                || attribute.ConstructorArguments is not [{ ArgumentType.IsEnum: true } scope, ..]) continue;
            var level = Enum.GetName(scope.ArgumentType, scope.Value!);
            // BeforeEvery(Class) runs for every class.
            if (level is "Assembly" or "TestSession" || level == "Class" && name.EndsWith("EveryAttribute", StringComparison.Ordinal)) return "Assembly";
            if (level == "Class") return "Class";
        }
        return null;
    }

    static bool Unchanging(Type type)
    {
        if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)) return true;
        for (var t = type; t is not null; t = t.BaseType)
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition().FullName == "CsCheck.Gen`1") return true;
        }
        return false;
    }

    static T Read<T>(Func<T> read, T unreadable)
    {
        try { return read(); }
        catch (Exception e) when (e is TypeLoadException or FileNotFoundException or FileLoadException or BadImageFormatException or NotSupportedException) { return unreadable; }
    }
}

sealed class TestListBuilder
{
    readonly List<string> _names = [];
    readonly List<int> _fixtures = [];
    readonly List<(string, string)> _methods = [];
    readonly List<string> _fixtureNames = [];
    readonly Dictionary<string, int> _fixtureOf = new(StringComparer.Ordinal);
    readonly List<(int, string, string)> _traits = [];

    public int Add(string name, string className, string method, IEnumerable<(string Name, string Value)>? traits = null)
    {
        if (!_fixtureOf.TryGetValue(className, out var fixture))
        {
            fixture = _fixtureNames.Count;
            _fixtureOf.Add(className, fixture);
            _fixtureNames.Add(className);
        }
        var test = _names.Count;
        _names.Add(name);
        _fixtures.Add(fixture);
        _methods.Add((className, method));
        foreach (var (traitName, value) in traits ?? []) _traits.Add((test, traitName, value));
        return test;
    }

    // A framework's display name can be the method's name alone.
    public static string Qualified(string className, string display) =>
        className.Length == 0 || display.StartsWith(className + ".", StringComparison.Ordinal) ? display : $"{className}.{display}";

    public int FixtureOf(string className) => _fixtureOf.GetValueOrDefault(className, -1);

    public TestList Build()
    {
        if (_names.Count == 0) throw new InvalidOperationException("the framework found no runnable tests");
        return new([.. _names], [.. _fixtures], [.. _fixtureNames], [.. _methods], [.. _traits]);
    }
}

// Each start and end comes on the thread that runs the test's or fixture's code. So the host gives the code between them to that test
// or fixture.
interface IEvents
{
    void TestStarted(int test);

    void TestEnded(int test, Outcome outcome, long micros, string message);

    void FixtureStarted(int fixture);

    void FixtureEnded(int fixture, long micros);

    // A failure with no test of its own, such as a one-time tear-down that throws.
    void Failed(string message);

    void Restart(string reason);
}

// A test that isn't in Tests, such as one that a run makes, is -1 in the events.
abstract class Runner(string version)
{
    TestList? _tests;

    public string Version { get; } = version;

    public TestList Tests { get => _tests ?? throw new InvalidOperationException("the runner hasn't found its tests"); protected set => _tests = value; }

    // MSTest runs a class initialise, and TUnit a class hook, in the window of the class's first test in each run. So that window is
    // the class's.
    public virtual bool SetUpInFirstTest => false;

    // A runner whose events come later, on another thread, gives the framework's context of the test that runs on this flow.
    public virtual Func<object?>? CurrentContext => null;

    public virtual int TestOf(object context) => -1;

    // A runner that finds its tests in a run finds them here, after loaded.txt, with no record of the code that the run runs.
    public virtual void Find(int first) { }

    public abstract object Selection(int[] tests);

    public abstract void Run(object selection, IEvents events);

    public abstract void Stop();

    public static Runner For(string testPath, string data)
    {
        var directory = Path.GetDirectoryName(testPath)!;
        bool Has(string pattern) => Directory.EnumerateFiles(directory, pattern).Any();
        var adapters = Has("*testadapter.dll");
        if (Has("nunit.framework.dll")) return NUnitRunner.Load(testPath, data);
        if (Has("xunit.v3.core.dll")) return Xunit3Runner.Load(testPath);
        if (Has("TUnit.Engine.dll") || !adapters && Has("Microsoft.Testing.Platform.dll")) return MtpRunner.Load(testPath, data);
        if (adapters) return VsTestRunner.Load(testPath, data);
        throw new InvalidOperationException("the tests use no framework that the worker runs: NUnit, xUnit, MSTest, TUnit, or another on the testing platform");
    }

    protected static Assembly LoadTests(string testPath)
    {
        var tests = Assembly.Load(AssemblyName.GetAssemblyName(testPath));
        // Only .NET 9 and later have SetEntryAssembly. The testing platform and xUnit read the entry assembly.
        typeof(Assembly).GetMethod("SetEntryAssembly", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, [tests]);
        return tests;
    }

    protected static string VersionOf(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? assembly.GetName().Version?.ToString(3) ?? "?";
}

sealed class NUnitRunner : Runner
{
    readonly Action<Action<string>, string> _run;
    readonly Action _stop;
    readonly Action<string> _route;
    readonly int[] _ids, _testOfId, _fixtureOfId;
    readonly int _firstId;
    IEvents _events = null!;

    NUnitRunner(string version, Explored explored, Action<Action<string>, string> run, Action stop) : base(version)
    {
        Tests = explored.Tests;
        _run = run;
        _stop = stop;
        _ids = explored.Ids;
        _firstId = explored.FirstId;
        _testOfId = new int[explored.LastId - explored.FirstId + 1];
        _fixtureOfId = new int[_testOfId.Length];
        Array.Fill(_testOfId, -1);
        Array.Fill(_fixtureOfId, -1);
        for (var i = 0; i < explored.Ids.Length; i++) _testOfId[explored.Ids[i] - _firstId] = i;
        for (var f = 0; f < explored.FixtureIds.Length; f++) _fixtureOfId[explored.FixtureIds[f] - _firstId] = f;
        _route = Route;
    }

    public static NUnitRunner Load(string testPath, string data)
    {
        var testAssembly = Assembly.Load(AssemblyName.GetAssemblyName(testPath));
        var nunit = Assembly.Load(new AssemblyName("nunit.framework"));
        var controller = Activator.CreateInstance(nunit.GetType("NUnit.Framework.Api.FrameworkController", throwOnError: true)!, testAssembly, "0-", Settings(testPath, data))!;
        var loaded = Delegates.For<Func<string>>(controller, "LoadTests")();
        if (EventXml.Attribute(EventXml.StartTag(loaded), " runstate=\"").SequenceEqual("NotRunnable"))
            throw new InvalidOperationException("NUnit couldn't load the tests: " + EventXml.Property(loaded, "_SKIPREASON"));
        var explored = Explored.Read(Delegates.For<Func<string, string>>(controller, "ExploreTests")("<filter/>"));
        var run = BindRun(controller, Delegates.For<Func<Action<string>, string, string>>(controller, "RunTests"));
        // With force false, a stop lets the test that runs end.
        Action stop = Delegates.TryFor<Action<bool>>(controller, "StopRun") is { } stopRun ? () => stopRun(false) : Delegates.For<Action>(controller, "StopRun");
        return new NUnitRunner("NUnit " + VersionOf(nunit), explored, run, stop);
    }

    // With no test workers and synchronous events, each event comes in order, on the thread that then runs the test's or fixture's
    // set-up. The seed and the runsettings' test name pattern make NUnit's random values and test names the same in each worker.
    static Dictionary<string, object> Settings(string testPath, string data)
    {
        var settings = new Dictionary<string, object> { { "NumberOfTestWorkers", 0 }, { "SynchronousEvents", true }, { "WorkDirectory", Path.GetDirectoryName(testPath)! } };
        foreach (var (name, value) in Text.Lines(Path.Combine(data, "settings.txt")))
            settings.Add(name, name == "RandomSeed" ? int.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : value);
        var parameters = new Dictionary<string, string>();
        foreach (var (name, value) in Text.Lines(Path.Combine(data, "parameters.txt"))) parameters.Add(name, value);
        if (parameters.Count > 0) settings.Add("TestParametersDictionary", parameters);
        return settings;
    }

    // RunTests is RunAsync, a wait for the end, and then the whole result as XML, at about 30 microseconds for each test. The private
    // RunAsync skips the XML.
    static Action<Action<string>, string> BindRun(object controller, Func<Action<string>, string, string> runTests)
    {
        try
        {
            if (Delegates.TryFor<Action<Action<string>, string>>(controller, "RunAsync") is { } start
                && controller.GetType().GetProperty("Runner") is { } runnerProperty && runnerProperty.GetValue(controller) is { } runner
                && runnerProperty.PropertyType.GetMethod("WaitForCompletion", [typeof(int)]) is { } wait)
            {
                var waitForCompletion = wait.CreateDelegate<Func<int, bool>>(runner);
                return (onEvent, filter) =>
                {
                    start(onEvent, filter);
                    waitForCompletion(Timeout.Infinite);
                };
            }
            Console.Error.WriteLine("worker: this NUnit has no RunAsync or Runner.WaitForCompletion to bind, so each run returns its result as XML");
        }
        catch (Exception e) { Console.Error.WriteLine($"worker: RunAsync didn't bind, so each run returns its result as XML: {Format.Message(e)}"); }
        return (onEvent, filter) => runTests(onEvent, filter);
    }

    // NUnit runs an explicit test, or a test under an explicit fixture, when a filter names it, so the filter has only runnable tests.
    public override object Selection(int[] tests)
    {
        var builder = new StringBuilder(32 + 22 * tests.Length);
        builder.Append(tests.Length == 1 ? "<filter>" : "<filter><or>");
        foreach (var test in tests) builder.Append("<id>0-").Append(_ids[test]).Append("</id>");
        return builder.Append(tests.Length == 1 ? "</filter>" : "</or></filter>").ToString();
    }

    public override void Run(object selection, IEvents events)
    {
        _events = events;
        _run(_route, (string)selection);
    }

    public override void Stop() => _stop();

    void Route(string xml)
    {
        var span = xml.AsSpan();
        if (span.StartsWith("<start-test ")) _events.TestStarted(Find(EventXml.Attribute(EventXml.StartTag(span), " id=\""), _testOfId));
        else if (span.StartsWith("<test-case ")) TestEnded(span);
        else if (span.StartsWith("<test-suite ")) SuiteEnded(span);
        else if (span.StartsWith("<start-suite ")) _events.FixtureStarted(Find(EventXml.Attribute(EventXml.StartTag(span), " id=\""), _fixtureOfId));
    }

    void TestEnded(ReadOnlySpan<char> xml)
    {
        var tag = EventXml.StartTag(xml);
        var outcome = EventXml.OutcomeOf(EventXml.Attribute(tag, " result=\""));
        if (outcome == Outcome.Failed && EventXml.Attribute(tag, " label=\"").StartsWith("Test exceeded Timeout value")) _events.Restart("NUnit left a test running past its [Timeout]");
        _events.TestEnded(Find(EventXml.Attribute(tag, " id=\""), _testOfId), outcome, EventXml.Micros(EventXml.Attribute(tag, " duration=\"")), outcome == Outcome.Failed ? EventXml.Message(xml) : "");
    }

    // NUnit reports a failed one-time set-up on each of its tests too, so only a failed one-time tear-down is a failure of its own.
    void SuiteEnded(ReadOnlySpan<char> xml)
    {
        var tag = EventXml.StartTag(xml);
        _events.FixtureEnded(Find(EventXml.Attribute(tag, " id=\""), _fixtureOfId), EventXml.Micros(EventXml.Attribute(tag, " duration=\"")));
        if (EventXml.Attribute(tag, " result=\"").SequenceEqual("Failed") && EventXml.Attribute(tag, " site=\"").SequenceEqual("TearDown"))
            _events.Failed($"one-time tear-down of {EventXml.Attribute(tag, " fullname=\"")}: {EventXml.Message(xml)}");
    }

    int Find(ReadOnlySpan<char> id, int[] indexOfId)
    {
        var dash = id.IndexOf('-');
        if (dash < 0 || !int.TryParse(id[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return -1;
        var at = number - _firstId;
        return (uint)at < (uint)indexOfId.Length ? indexOfId[at] : -1;
    }
}

// A test's traits include the properties of each suite above it, since an NUnit filter reads a category there too. In NUnit's XML,
// the properties of a test or suite come before the tests in it.
sealed record Explored(TestList Tests, int[] Ids, int[] FixtureIds, int FirstId, int LastId)
{
    public static Explored Read(string xml)
    {
        var names = new List<string>();
        var fixtures = new List<int>();
        var ids = new List<int>();
        var methods = new List<(string, string)>();
        var fixtureNames = new List<string>();
        var fixtureIds = new List<int>();
        var traits = new List<(int, string, string)>();
        int firstId = int.MaxValue, lastId = int.MinValue;
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { IgnoreWhitespace = true, IgnoreComments = true, DtdProcessing = DtdProcessing.Prohibit });
        ReadBelow(-1, "Runnable", -1, []);
        if (names.Count == 0) throw new InvalidOperationException("NUnit found no runnable tests");
        return new(new([.. names], [.. fixtures], [.. fixtureNames], [.. methods], [.. traits]), [.. ids], [.. fixtureIds], firstId, lastId);

        void ReadBelow(int depth, string state, int fixture, List<(string, string)> properties)
        {
            while (reader.Read() && reader.Depth > depth)
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.LocalName is "test-suite" or "test-case") ReadTest(state, fixture, properties);
                // NUnit's own properties, such as _SKIPREASON, start with an underscore.
                else if (reader.LocalName == "property" && reader.Depth == depth + 2 && reader.GetAttribute("name") is { Length: > 0 } name && name[0] != '_')
                    properties.Add((name, reader.GetAttribute("value") ?? ""));
            }
        }

        void ReadTest(string suiteState, int fixture, List<(string, string)> suiteProperties)
        {
            var id = Id(reader.GetAttribute("id"));
            firstId = Math.Min(firstId, id);
            lastId = Math.Max(lastId, id);
            var state = suiteState != "Runnable" ? suiteState : reader.GetAttribute("runstate") ?? "Runnable";
            var fullName = reader.GetAttribute("fullname") ?? reader.GetAttribute("name") ?? "";
            var properties = new List<(string, string)>(suiteProperties);
            if (reader.LocalName == "test-case")
            {
                var method = (reader.GetAttribute("classname") ?? "", reader.GetAttribute("methodname") ?? "");
                if (!reader.IsEmptyElement) ReadBelow(reader.Depth, state, fixture, properties);
                if (state == "Runnable")
                {
                    foreach (var (name, value) in properties) traits.Add((names.Count, name, value));
                    names.Add(fullName);
                    fixtures.Add(fixture);
                    ids.Add(id);
                    methods.Add(method);
                }
                return;
            }
            if (reader.GetAttribute("type") == "TestFixture")
            {
                fixture = fixtureNames.Count;
                fixtureNames.Add(fullName);
                fixtureIds.Add(id);
            }
            if (!reader.IsEmptyElement) ReadBelow(reader.Depth, state, fixture, properties);
        }
    }

    static int Id(string? id) =>
        id is not null && id.IndexOf('-') is >= 0 and var dash && int.TryParse(id.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new InvalidOperationException($"NUnit gave a test the id {id}");
}

// The worker finds the tests once and then runs any of them, as xUnit's own console runner does in one run. With no parallel runs and
// SynchronousMessageReporting, each message comes in order, on the thread of the test or class that it starts or ends. A theory's
// data rows are test cases of their own when xUnit can list them.
sealed class Xunit3Runner : Runner
{
    readonly object _controller, _options, _sink;
    readonly MethodInfo _run;
    readonly Type _caseType;
    readonly object[] _cases;
    readonly Dictionary<string, int> _indexOf;
    readonly TestListBuilder _list;
    readonly Dictionary<string, int> _fixtureOfClass = new(StringComparer.Ordinal);
    CancellationTokenSource _cancel = new();
    IEvents _events = null!;
    string? _failure;

    Xunit3Runner(string version, object controller, object options, MethodInfo run, Type caseType, object[] cases, Dictionary<string, int> indexOf, TestListBuilder list) : base(version)
    {
        _controller = controller;
        _options = options;
        _run = run;
        _caseType = caseType;
        _cases = cases;
        _indexOf = indexOf;
        _list = list;
        Tests = list.Build();
        _sink = CallProxy.Create(run.GetParameters()[0].ParameterType, (method, args) => method.Name == "OnMessage" ? OnMessage(args[0]!) : null);
    }

    public static Xunit3Runner Load(string testPath)
    {
        var testAssembly = LoadTests(testPath);
        var core = Assembly.Load(new AssemblyName("xunit.v3.core"));
        var runner = Assembly.Load(new AssemblyName("xunit.v3.runner.common"));
        var inProcess = Assembly.Load(new AssemblyName("xunit.v3.runner.inproc.console"));
        if (core.GetType("Xunit.TestContext", true)!.GetMethod("SetForInitialization", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) is { } initialise) initialise.Invoke(null, Reflect.Defaults(initialise));
        var config = Activator.CreateInstance(runner.GetType("Xunit.Runner.Common.TestAssemblyConfiguration", true)!)!;
        var reader = runner.GetType("Xunit.Runner.Common.ConfigReader_Json", true)!;
        var load = reader.GetMethods(BindingFlags.Public | BindingFlags.Static).First(m => m.Name == "Load" && m.GetParameters() is [_, { ParameterType: var file }, ..] && file == typeof(string));
        var loadArgs = Reflect.Defaults(load);
        loadArgs[0] = config;
        loadArgs[1] = testPath;
        load.Invoke(null, loadArgs);
        // On the testing platform, the "xUnit" section of testconfig.json has the same settings, and wins.
        var testConfig = Path.ChangeExtension(testPath, ".testconfig.json");
        if (File.Exists(testConfig) && reader.GetMethod("LoadFromJson") is { } fromJson
            && JsonNode.Parse(File.ReadAllText(testConfig), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })?["xUnit"] is JsonObject section)
        {
            var jsonArgs = Reflect.Defaults(fromJson);
            jsonArgs[0] = config;
            jsonArgs[1] = section.ToJsonString();
            fromJson.Invoke(null, jsonArgs);
        }
        if (!Reflect.TrySet(config, "ParallelMode", "None")) Reflect.TrySet(config, "ParallelizeTestCollections", false);
        Reflect.TrySet(config, "MaxParallelThreads", 1);
        Reflect.TrySet(config, "PreEnumerateTheories", true);
        Reflect.TrySet(config, "SynchronousMessageReporting", true);
        var options = runner.GetType("Xunit.Runner.Common.TestFrameworkOptions", true)!;
        var discoveryOptions = options.GetMethod("ForDiscovery")!.Invoke(null, Reflect.With(options.GetMethod("ForDiscovery")!, config))!;
        var executionOptions = options.GetMethod("ForExecution")!.Invoke(null, Reflect.With(options.GetMethod("ForExecution")!, config))!;
        var framework = core.GetType("Xunit.v3.ExtensibilityPointFactory", true)!.GetMethod("GetTestFramework", [typeof(Assembly)])!.Invoke(null, [testAssembly])!;
        var startup = inProcess.GetType("Xunit.Runner.InProc.SystemConsole.ProjectAssemblyRunner")?.GetMethod("InvokePipelineStartup", BindingFlags.Public | BindingFlags.Static) is { } invoke
            ? Reflect.Await(invoke.Invoke(null, Reflect.With(invoke, testAssembly))!) : null;
        if (startup is not null) framework.GetType().GetMethod("SetTestPipelineStartup")?.Invoke(framework, [startup]);
        var controllerType = core.GetType("Xunit.v3.InProcessFrontController", true)!;
        var controller = Activator.CreateInstance(controllerType, framework, testAssembly, null)!;
        var find = controllerType.GetMethod("Find")!;
        var filterType = find.GetParameters()[2].ParameterType;
        var caseType = filterType.GetGenericArguments()[0];
        var testCase = Expression.Parameter(caseType);
        var found = new List<object>();
        Func<object, ValueTask<bool>> add = c =>
        {
            found.Add(c);
            return ValueTask.FromResult(true);
        };
        var filter = Expression.Lambda(filterType, Expression.Constant(true), testCase).Compile();
        var callbackType = find.GetParameters()[5].ParameterType;
        var callbackTypes = callbackType.GetGenericArguments();
        var parameters = new ParameterExpression[callbackTypes.Length - 1];
        parameters[0] = testCase;
        for (var i = 1; i < parameters.Length; i++) parameters[i] = Expression.Parameter(callbackTypes[i]);
        var callback = Expression.Lambda(callbackType, Expression.Invoke(Expression.Constant(add), Expression.Convert(testCase, typeof(object))), parameters).Compile();
        Reflect.Await(find.Invoke(controller, [null, discoveryOptions, filter, new CancellationTokenSource(), null, callback])!);
        var uniqueId = Reflect.Property(caseType, "UniqueID");
        var display = Reflect.Property(caseType, "TestCaseDisplayName");
        var className = Reflect.Property(caseType, "TestClassName");
        var method = Reflect.Property(caseType, "TestMethodName");
        var isExplicit = Reflect.Property(caseType, "Explicit");
        var traits = Reflect.Property(caseType, "Traits");
        var list = new TestListBuilder();
        var cases = new List<object>();
        var indexOf = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in found)
        {
            var testClass = className.GetValue(c) as string ?? "";
            var id = (string)uniqueId.GetValue(c)!;
            // xUnit runs an explicit test when a run names it. A theory's rows with the same data share an id, so the worker can't
            // tell their messages apart.
            if (isExplicit.GetValue(c) is true || indexOf.ContainsKey(id)) continue;
            indexOf.Add(id, list.Add(TestListBuilder.Qualified(testClass, display.GetValue(c) as string ?? ""), testClass, method.GetValue(c) as string ?? "", Reflect.Pairs(traits.GetValue(c))));
            cases.Add(c);
        }
        var version = $"xUnit {VersionOf(core)}{(startup is null ? "" : ", with a pipeline startup")}";
        return new Xunit3Runner(version, controller, executionOptions, controllerType.GetMethod("Run")!, caseType, [.. cases], indexOf, list);
    }

    public override object Selection(int[] tests)
    {
        var selected = Array.CreateInstance(_caseType, tests.Length);
        for (var i = 0; i < tests.Length; i++) selected.SetValue(_cases[tests[i]], i);
        return selected;
    }

    public override void Run(object selection, IEvents events)
    {
        _events = events;
        _cancel = new CancellationTokenSource();
        Reflect.Await(_run.Invoke(_controller, [_sink, _options, selection, _cancel])!);
    }

    public override void Stop() => _cancel.Cancel();

    object? OnMessage(object message)
    {
        var type = message.GetType();
        switch (type.Name)
        {
            case "TestClassStarting":
                var fixture = _list.FixtureOf(Reflect.Text(message, "TestClassName"));
                _fixtureOfClass[Reflect.Text(message, "TestClassUniqueID")] = fixture;
                _events.FixtureStarted(fixture);
                break;
            case "TestClassFinished":
                _events.FixtureEnded(_fixtureOfClass.GetValueOrDefault(Reflect.Text(message, "TestClassUniqueID"), -1), SecondsAsMicros(message));
                break;
            case "TestCaseStarting":
                _failure = null;
                _events.TestStarted(_indexOf.GetValueOrDefault(Reflect.Text(message, "TestCaseUniqueID"), -1));
                break;
            case "TestFailed":
                _failure ??= FailureOf(message);
                break;
            case "TestCaseFinished":
                var total = Count(message, "TestsTotal");
                var failed = Count(message, "TestsFailed");
                var notRun = Count(message, "TestsNotRun");
                var outcome = failed > 0 ? Outcome.Failed : notRun == total ? Outcome.NotRun : notRun + Count(message, "TestsSkipped") == total ? Outcome.Skipped : Outcome.Passed;
                _events.TestEnded(_indexOf.GetValueOrDefault(Reflect.Text(message, "TestCaseUniqueID"), -1), outcome, SecondsAsMicros(message), _failure ?? "");
                break;
            case "ErrorMessage" or "TestAssemblyCleanupFailure" or "TestCollectionCleanupFailure" or "TestClassCleanupFailure" or "TestMethodCleanupFailure" or "TestCaseCleanupFailure" or "TestCleanupFailure":
                _events.Failed($"{type.Name}: {FailureOf(message)}");
                break;
        }
        return true;
    }

    static int Count(object message, string name) => message.GetType().GetProperty(name)?.GetValue(message) is int count ? count : 0;

    static long SecondsAsMicros(object message) => message.GetType().GetProperty("ExecutionTime")?.GetValue(message) is decimal seconds ? (long)(seconds * 1_000_000m) : 0;

    static string FailureOf(object message)
    {
        var types = message.GetType().GetProperty("ExceptionTypes")?.GetValue(message) as string?[];
        var messages = message.GetType().GetProperty("Messages")?.GetValue(message) as string?[];
        return Format.Failure($"{(types is [{ } exceptionType, ..] ? exceptionType + ": " : "")}{(messages is [{ } text, ..] ? text : "")}");
    }
}

sealed class VsTestRunner : Runner
{
    readonly (object Executor, MethodInfo Run, MethodInfo Cancel)[] _executors;
    readonly object[] _cases;
    readonly int[] _executorOf;
    readonly Type _caseType;
    readonly object _context, _handle;
    readonly Dictionary<Guid, int> _indexOf;
    readonly PropertyInfo _id, _resultCase, _resultOutcome, _resultDuration, _resultError;
    IEvents _events = null!;
    volatile int _executing = -1;
    bool _stopped;
    int _test = -1;
    Outcome _outcome;
    long _micros;
    string? _failure;
    Outcome? _ended;

    VsTestRunner(Assembly model, (object, MethodInfo, MethodInfo)[] executors, object[] cases, int[] executorOf, Dictionary<Guid, int> indexOf, TestList tests, object context) : base("VSTest " + VersionOf(model))
    {
        Tests = tests;
        _executors = executors;
        _cases = cases;
        _executorOf = executorOf;
        _indexOf = indexOf;
        _context = context;
        _caseType = model.GetType("Microsoft.VisualStudio.TestPlatform.ObjectModel.TestCase", true)!;
        var resultType = model.GetType("Microsoft.VisualStudio.TestPlatform.ObjectModel.TestResult", true)!;
        _id = _caseType.GetProperty("Id")!;
        _resultCase = resultType.GetProperty("TestCase")!;
        _resultOutcome = resultType.GetProperty("Outcome")!;
        _resultDuration = resultType.GetProperty("Duration")!;
        _resultError = resultType.GetProperty("ErrorMessage")!;
        _handle = CallProxy.Create(model.GetType("Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter.IFrameworkHandle", true)!, Handle);
    }

    public override bool SetUpInFirstTest => true;

    public static VsTestRunner Load(string testPath, string data)
    {
        var directory = Path.GetDirectoryName(testPath)!;
        var testAssembly = LoadTests(testPath);
        var model = Assembly.Load(new AssemblyName("Microsoft.VisualStudio.TestPlatform.ObjectModel"));
        Type Model(string name) => model.GetType("Microsoft.VisualStudio.TestPlatform.ObjectModel." + name, throwOnError: true)!;
        var discovererType = Model("Adapter.ITestDiscoverer");
        var executorType = Model("Adapter.ITestExecutor");
        var caseType = Model("TestCase");
        var xml = RunSettings(testAssembly, data);
        var settings = CallProxy.Create(Model("Adapter.IRunSettings"), (method, _) => method.Name == "get_SettingsXml" ? xml : null);
        var context = CallProxy.Create(Model("Adapter.IRunContext"), (method, _) => method.Name switch
        {
            "get_RunSettings" => settings,
            "get_TestRunDirectory" or "get_SolutionDirectory" => data,
            _ => null,
        });
        var found = new List<object>();
        var sink = CallProxy.Create(Model("Adapter.ITestCaseDiscoverySink"), (method, args) =>
        {
            if (method.Name == "SendTestCase") found.Add(args[0]!);
            return null;
        });
        var logger = CallProxy.Create(Model("Logging.IMessageLogger"), Log);
        var executors = new List<(object, MethodInfo, MethodInfo)>();
        var executorOfUri = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var adapters = new List<string>();
        foreach (var file in Directory.GetFiles(directory, "*testadapter.dll"))
        {
            adapters.Add(Path.GetFileNameWithoutExtension(file));
            foreach (var type in Reflect.Types(LoadAdapter(file)))
            {
                if (!type.IsClass || type.IsAbstract || type.GetConstructor(Type.EmptyTypes) is null) continue;
                object? instance = null;
                if (discovererType.IsAssignableFrom(type) && Extensions(type) is var extensions && (extensions.Length == 0 || extensions.Contains(".dll", StringComparer.OrdinalIgnoreCase)))
                {
                    instance = Activator.CreateInstance(type)!;
                    discovererType.GetMethod("DiscoverTests")!.Invoke(instance, [new[] { testPath }, context, logger, sink]);
                }
                if (executorType.IsAssignableFrom(type) && AttributeText(type, "ExtensionUriAttribute") is { } uri && !executorOfUri.ContainsKey(uri))
                {
                    executorOfUri.Add(uri, executors.Count);
                    var run = executorType.GetMethods().Single(m => m.Name == "RunTests" && m.GetParameters()[0].ParameterType.GetGenericArguments() is [var element] && element == caseType);
                    executors.Add((instance ?? Activator.CreateInstance(type)!, run, executorType.GetMethod("Cancel")!));
                }
            }
        }
        var executorUri = caseType.GetProperty("ExecutorUri")!;
        var fullyQualifiedName = caseType.GetProperty("FullyQualifiedName")!;
        var displayName = caseType.GetProperty("DisplayName")!;
        var id = caseType.GetProperty("Id")!;
        var traits = caseType.GetProperty("Traits")!;
        var properties = caseType.GetProperty("Properties")!;
        var valueOf = caseType.GetMethod("GetPropertyValue", [Model("TestProperty")])!;
        var list = new TestListBuilder();
        var cases = new List<object>();
        var executorOf = new List<int>();
        var indexOf = new Dictionary<Guid, int>();
        foreach (var testCase in found)
        {
            if (!executorOfUri.TryGetValue(((Uri)executorUri.GetValue(testCase)!).OriginalString, out var executor)) continue;
            var qualified = (string)fullyQualifiedName.GetValue(testCase)!;
            var dot = qualified.LastIndexOf('.');
            var className = dot < 0 ? "" : qualified[..dot];
            if (!indexOf.TryAdd((Guid)id.GetValue(testCase)!, cases.Count)) continue;
            list.Add(TestListBuilder.Qualified(className, displayName.GetValue(testCase) as string ?? qualified), className, qualified[(dot + 1)..], TraitsOf(testCase));
            cases.Add(testCase);
            executorOf.Add(executor);
        }
        if (cases.Count == 0) throw new InvalidOperationException($"the VSTest adapters ({string.Join(", ", adapters)}) found no tests that they run");
        return new VsTestRunner(model, [.. executors], [.. cases], [.. executorOf], indexOf, list.Build(), context);

        // MSTest keeps its categories in a property of their own, not in the traits.
        IEnumerable<(string, string)> TraitsOf(object testCase)
        {
            foreach (var trait in (System.Collections.IEnumerable)traits.GetValue(testCase)!) yield return (Reflect.Text(trait, "Name"), Reflect.Text(trait, "Value"));
            foreach (var property in (System.Collections.IEnumerable)properties.GetValue(testCase)!)
            {
                if (Reflect.Text(property, "Label") == "TestCategory" && valueOf.Invoke(testCase, [property]) is string[] categories)
                    foreach (var category in categories) yield return ("TestCategory", category);
            }
        }
    }

    static Assembly LoadAdapter(string file)
    {
        try { return Assembly.Load(AssemblyName.GetAssemblyName(file)); }
        catch (FileNotFoundException) { return Assembly.LoadFrom(file); }
    }

    static string[] Extensions(Type type) => [.. type.GetCustomAttributesData().Where(a => a.AttributeType.Name == "FileExtensionAttribute").Select(a => a.ConstructorArguments[0].Value as string ?? "")];

    static string? AttributeText(Type type, string attribute) =>
        type.GetCustomAttributesData().FirstOrDefault(a => a.AttributeType.Name == attribute) is { ConstructorArguments: [{ Value: string text }, ..] } ? text : null;

    // No test runs in parallel, so that each test's events come in order, on the thread that runs it.
    static string RunSettings(Assembly testAssembly, string data)
    {
        var path = Path.Combine(data, "runsettings.xml");
        XElement root;
        try { root = File.Exists(path) ? XElement.Load(path) : new XElement("RunSettings"); }
        catch (XmlException) { root = new XElement("RunSettings"); }
        Set("RunConfiguration/DisableParallelization", "true");
        Set("RunConfiguration/DisableAppDomain", "true");
        Set("RunConfiguration/TargetFrameworkVersion", testAssembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName ?? ".NETCoreApp,Version=v8.0");
        Set("RunConfiguration/ResultsDirectory", Path.Combine(data, "TestResults"));
        Set("MSTest/Parallelize/Workers", "1");
        Set("MSTest/Parallelize/Scope", "ClassLevel");
        Set("xUnit/ParallelizeTestCollections", "false");
        Set("xUnit/MaxParallelThreads", "1");
        return root.ToString();

        void Set(string elementPath, string value)
        {
            var element = root;
            foreach (var name in elementPath.Split('/'))
            {
                var child = element.Element(name);
                if (child is null) element.Add(child = new XElement(name));
                element = child;
            }
            element.Value = value;
        }
    }

    public override object Selection(int[] tests)
    {
        var groups = new List<(int Executor, Array Cases)>();
        foreach (var group in tests.GroupBy(test => _executorOf[test]))
        {
            var selected = Array.CreateInstance(_caseType, group.Count());
            var at = 0;
            foreach (var test in group) selected.SetValue(_cases[test], at++);
            groups.Add((group.Key, selected));
        }
        return groups.ToArray();
    }

    public override void Run(object selection, IEvents events)
    {
        _events = events;
        _stopped = false;
        try
        {
            foreach (var (executor, cases) in ((int, Array)[])selection)
            {
                if (_stopped) break;
                _executing = executor;
                _executors[executor].Run.Invoke(_executors[executor].Executor, [cases, _context, _handle]);
            }
        }
        finally
        {
            _executing = -1;
            End();
        }
    }

    // The adapter stops after the test that runs.
    public override void Stop()
    {
        _stopped = true;
        if (_executing is >= 0 and var executor) _executors[executor].Cancel.Invoke(_executors[executor].Executor, null);
    }

    object? Handle(MethodInfo method, object?[] args)
    {
        switch (method.Name)
        {
            case "RecordStart":
                End();
                _test = IndexOf(args[0]!);
                (_outcome, _micros, _failure, _ended) = (Outcome.NotRun, 0, null, null);
                _events.TestStarted(_test);
                return null;
            case "RecordResult":
                var test = IndexOf(_resultCase.GetValue(args[0])!);
                var outcome = OutcomeOf(_resultOutcome.GetValue(args[0]));
                var micros = (long)((TimeSpan)_resultDuration.GetValue(args[0])!).TotalMicroseconds;
                var failure = outcome == Outcome.Failed ? Format.Failure(_resultError.GetValue(args[0]) as string ?? "") : null;
                // A result with no start of its own is a test of its own. So is each later data row of a test that MSTest runs as one.
                if (test != _test || test < 0)
                {
                    _events.TestStarted(test);
                    _events.TestEnded(test, outcome, micros, failure ?? "");
                    return null;
                }
                _outcome = Outcomes.Merge(_outcome, outcome);
                _micros += micros;
                _failure ??= failure;
                if (_ended is not null) End();
                return null;
            case "RecordEnd":
                // MSTest ends a test before it gives the test's result, so the end waits for the result.
                if (IndexOf(args[0]!) != _test) return null;
                if (_outcome == Outcome.NotRun) _ended = OutcomeOf(args[1]);
                else End();
                return null;
            default:
                return Log(method, args);
        }
    }

    void End()
    {
        if (_test < 0) return;
        _events.TestEnded(_test, _outcome == Outcome.NotRun ? _ended ?? Outcome.NotRun : _outcome, _micros, _failure ?? "");
        _test = -1;
    }

    static object? Log(MethodInfo method, object?[] args)
    {
        if (method.Name == "SendMessage" && Convert.ToInt32(args[0], CultureInfo.InvariantCulture) == 2) Console.Error.WriteLine("worker: the adapter said: " + args[1]);
        return method.Name == "LaunchProcessWithDebuggerAttached" ? -1 : null;
    }

    int IndexOf(object testCase) => _indexOf.GetValueOrDefault((Guid)_id.GetValue(testCase)!, -1);

    // VSTest's TestOutcome: None, Passed, Failed, Skipped, NotFound.
    static Outcome OutcomeOf(object? outcome) => Convert.ToInt32(outcome, CultureInfo.InvariantCulture) switch { 1 => Outcome.Passed, 2 => Outcome.Failed, 3 => Outcome.Skipped, _ => Outcome.NotRun };
}

// Each run is a session of the testing platform, built as the project's generated entry point builds one. The platform's messages
// come later, on another thread. So a test's window comes from the framework's own current test, TUnit's TestContext.Current, which
// the switch classes read at each hit. With another framework, all the code runs outside every test, so each mutant's tests are all
// the tests.
sealed class MtpRunner : Runner
{
    readonly MethodInfo _createBuilder, _register, _addConsumer;
    readonly Type _builderType;
    readonly Delegate _consumerFactory;
    readonly Consumer _consumer;
    readonly string _shared, _testPath;
    readonly string[] _common;
    readonly bool _tunit;
    readonly Func<object?>? _context;
    readonly Func<object, string?>? _idOf;
    string[] _uids = [];
    Dictionary<string, int> _indexOf = [];

    MtpRunner(string version, string testPath, string data, Assembly testAssembly, Assembly platform) : base(version)
    {
        var types = platform.GetExportedTypes();
        Type Named(string name) => types.Single(t => t.Name == name);
        _builderType = Named("ITestApplicationBuilder");
        _createBuilder = Named("TestApplication").GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == "CreateBuilderAsync" && m.GetParameters()[0].ParameterType == typeof(string[]));
        _register = Reflect.Types(testAssembly).Single(t => t.Name == "SelfRegisteredExtensions").GetMethod("AddSelfRegisteredExtensions", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var consumerType = Named("IDataConsumer");
        var update = Named("TestNodeUpdateMessage");
        _consumer = new Consumer(update, Named("TestNodeStateProperty"), Named("TimingProperty"), types.SingleOrDefault(t => t.Name == "TestMethodIdentifierProperty"), types.SingleOrDefault(t => t.Name == "TestMetadataProperty"));
        var proxy = CallProxy.Create(consumerType, (method, args) => method.Name switch
        {
            "get_Uid" => "CsCheckMutantsConsumer",
            "get_Version" => "1.0.0",
            "get_DisplayName" or "get_Description" => "cscheck mutants",
            "IsEnabledAsync" => Task.FromResult(true),
            "get_DataTypesConsumed" => new[] { update },
            "ConsumeAsync" => _consumer.Consume(args[1]!),
            _ => throw new NotSupportedException(method.Name),
        });
        _addConsumer = _builderType.GetProperty("TestHost")!.PropertyType.GetMethods().Single(m => m.Name == "AddDataConsumer" && !m.IsGenericMethod && m.GetParameters() is [{ ParameterType: { IsGenericType: true } factory }] && factory.GetGenericArguments()[^1] == consumerType);
        _consumerFactory = Expression.Lambda(_addConsumer.GetParameters()[0].ParameterType, Expression.Constant(proxy, consumerType), Expression.Parameter(typeof(IServiceProvider))).Compile();
        _shared = Path.Combine(Path.GetDirectoryName(data)!, "platform-tests.txt");
        _testPath = testPath;
        _common = ["--no-ansi", "--no-progress", "--results-directory", Path.Combine(data, "TestResults")];
        var directory = Path.GetDirectoryName(testPath)!;
        _tunit = File.Exists(Path.Combine(directory, "TUnit.Core.dll"));
        if (_tunit) (_context, _idOf) = Ambient(Assembly.Load(new AssemblyName("TUnit.Core")).GetType("TUnit.Core.TestContext", throwOnError: true)!, "TestDetails", "TestId");
    }

    public override bool SetUpInFirstTest => _tunit;

    public override Func<object?>? CurrentContext => _context;

    public override int TestOf(object context) => _idOf!(context) is { } id ? _indexOf.GetValueOrDefault(id, -1) : -1;

    public static MtpRunner Load(string testPath, string data)
    {
        var testAssembly = LoadTests(testPath);
        var platform = Assembly.Load(new AssemblyName("Microsoft.Testing.Platform"));
        var framework = File.Exists(Path.Combine(Path.GetDirectoryName(testPath)!, "TUnit.Core.dll")) ? "TUnit " + VersionOf(Assembly.Load(new AssemblyName("TUnit.Core"))) : "a framework";
        return new MtpRunner($"{framework} on the testing platform {VersionOf(platform)}", testPath, data, testAssembly, platform);
    }

    // The platform gives its list of tests to no consumer, so the list comes from a process of its own, which runs no test. A platform
    // too old for the list runs each test once instead. A test that runs only alone, such as TUnit's [Explicit], is in the list, but
    // gives no result in a run of others.
    public override void Find(int first)
    {
        List<(string Uid, string Class, string Method, string Name, (string, string)[] Traits)> found;
        if (File.Exists(_shared)) found = [.. Text.Rows(_shared).Select(row => (row[0], row[1], row[2], row[3], Pairs(row)))];
        else
        {
            if (first != 0) throw new InvalidOperationException($"there's no {_shared} from a first worker");
            if (Listed() is not { } listed)
            {
                listed = [];
                var seen = new HashSet<string>(StringComparer.Ordinal);
                _consumer.OnTest = (uid, outcome, _, _, info) =>
                {
                    if (outcome != Outcome.NotRun && seen.Add(uid)) listed.Add((uid, info.Class, info.Method, info.Name, info.Traits));
                };
                Session(_common);
            }
            found = listed;
            found.Sort((a, b) => string.CompareOrdinal(a.Uid, b.Uid));
            var temporary = $"{_shared}.{Environment.ProcessId}";
            File.WriteAllLines(temporary, found.Select(t => string.Join('\t', [Text.Escape(t.Uid), Text.Escape(t.Class), Text.Escape(t.Method), Text.Escape(t.Name), .. t.Traits.SelectMany(p => (string[])[Text.Escape(p.Item1), Text.Escape(p.Item2)])])));
            try { File.Move(temporary, _shared); }
            catch (IOException) { File.Delete(temporary); }
        }
        var list = new TestListBuilder();
        foreach (var test in found) list.Add(test.Name, test.Class, test.Method, test.Traits);
        Tests = list.Build();
        _uids = [.. found.Select(t => t.Uid)];
        _indexOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < _uids.Length; i++) _indexOf.TryAdd(_uids[i], i);

        static (string, string)[] Pairs(string[] row)
        {
            var pairs = new (string, string)[(row.Length - 4) / 2];
            for (var i = 0; i < pairs.Length; i++) pairs[i] = (row[4 + 2 * i], row[5 + 2 * i]);
            return pairs;
        }
    }

    List<(string Uid, string Class, string Method, string Name, (string, string)[] Traits)>? Listed()
    {
        var start = new ProcessStartInfo(Environment.ProcessPath ?? "dotnet") { WorkingDirectory = Path.GetDirectoryName(_testPath)!, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var argument in (string[])["exec", _testPath, "--list-tests", "json", .. _common[^2..]]) start.ArgumentList.Add(argument);
        JsonNode? document;
        try
        {
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0 || output.IndexOf('{') is var at && at < 0) return null;
            document = JsonNode.Parse(output[at..]);
        }
        catch (Exception e) when (e is JsonException or System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
        if (document?["tests"] is not JsonArray tests) return null;
        var listed = new List<(string, string, string, string, (string, string)[])>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var test in tests)
        {
            if (test?["uid"]?.GetValue<string>() is not { } uid || !seen.Add(uid)) continue;
            var name = test["displayName"]?.GetValue<string>() ?? uid;
            var type = test["type"];
            var space = type?["namespace"]?.GetValue<string>() ?? "";
            var typeName = type?["typeName"]?.GetValue<string>() ?? "";
            var className = space.Length == 0 ? typeName : typeName.Length == 0 ? space : $"{space}.{typeName}";
            var traits = test["traits"] is JsonArray pairs ? pairs.Select(p => (p?["key"]?.GetValue<string>() ?? "", p?["value"]?.GetValue<string>() ?? "")).ToArray() : [];
            listed.Add((uid, className, type?["methodName"]?.GetValue<string>() ?? name, TestListBuilder.Qualified(className, name), traits));
        }
        return listed.Count > 0 ? listed : null;
    }

    public override object Selection(int[] tests) =>
        tests.Length == _uids.Length ? (string[])[] : (string[])["--filter-uid", .. tests.Select(test => _uids[test])];

    public override void Run(object selection, IEvents events)
    {
        // A start that comes late makes no window, so with no context all the code runs outside every test.
        _consumer.OnTest = (uid, outcome, micros, message, _) =>
        {
            var test = _indexOf.GetValueOrDefault(uid, -1);
            if (outcome != Outcome.NotRun) events.TestEnded(test, outcome, micros, message);
            else if (_context is not null) events.TestStarted(test);
        };
        Session(_tunit ? [.. _common, "--maximum-parallel-tests", "1", .. (string[])selection] : [.. _common, .. (string[])selection]);
    }

    // The worker can't stop a session from outside, and a run's lists are short.
    public override void Stop() { }

    void Session(string[] args)
    {
        var builderTask = (Task)_createBuilder.Invoke(null, _createBuilder.GetParameters().Length == 1 ? [args] : [args, null])!;
        var builder = Reflect.Await(builderTask)!;
        _register.Invoke(null, [builder, args]);
        _addConsumer.Invoke(_builderType.GetProperty("TestHost")!.GetValue(builder), [_consumerFactory]);
        var app = Reflect.Await((Task)_builderType.GetMethod("BuildAsync")!.Invoke(builder, null)!)!;
        try { Reflect.Await((Task)app.GetType().GetMethod("RunAsync")!.Invoke(app, null)!); }
        finally { (app as IDisposable)?.Dispose(); }
    }

    // The switch classes read the context at each hit, so Ambient compiles its readers.
    static (Func<object?>, Func<object, string?>) Ambient(Type contextType, string first, string second)
    {
        var current = contextType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly) ?? contextType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)!;
        var outer = Reflect.Property(contextType, first);
        var inner = Reflect.Property(outer.PropertyType, second);
        var context = Expression.Lambda<Func<object?>>(Expression.Convert(Expression.Property(null, current), typeof(object))).Compile();
        var details = Getter(outer);
        var id = Getter(inner);
        return (context, value => details(value) is { } found ? id(found)?.ToString() : null);

        static Func<object, object?> Getter(PropertyInfo property)
        {
            var parameter = Expression.Parameter(typeof(object));
            return Expression.Lambda<Func<object, object?>>(Expression.Convert(Expression.Property(Expression.Convert(parameter, property.DeclaringType!), property), typeof(object)), parameter).Compile();
        }
    }

    sealed class Consumer(Type update, Type stateType, Type timingType, Type? methodType, Type? metadataType)
    {
        readonly PropertyInfo _node = update.GetProperty("TestNode")!;
        readonly Dictionary<Type, MethodInfo> _single = [];
        MethodInfo? _metadata;

        public Action<string, Outcome, long, string, (string Class, string Method, string Name, (string, string)[] Traits)> OnTest { get; set; } = (_, _, _, _, _) => { };

        public Task Consume(object data)
        {
            if (!update.IsInstanceOfType(data)) return Task.CompletedTask;
            var node = _node.GetValue(data)!;
            var nodeType = node.GetType();
            var uid = nodeType.GetProperty("Uid")!.GetValue(node)!;
            var properties = nodeType.GetProperty("Properties")!.GetValue(node)!;
            var state = Single(properties, stateType);
            var outcome = state?.GetType().Name switch
            {
                "InProgressTestNodeStateProperty" => Outcome.NotRun,
                "PassedTestNodeStateProperty" => Outcome.Passed,
                "SkippedTestNodeStateProperty" => Outcome.Skipped,
                "FailedTestNodeStateProperty" or "ErrorTestNodeStateProperty" or "TimeoutTestNodeStateProperty" or "CancelledTestNodeStateProperty" => Outcome.Failed,
                _ => (Outcome?)null,
            };
            if (outcome is null) return Task.CompletedTask;
            var timing = Single(properties, timingType);
            var global = timing?.GetType().GetProperty("GlobalTiming")?.GetValue(timing);
            var micros = global?.GetType().GetProperty("Duration")?.GetValue(global) is TimeSpan duration ? (long)duration.TotalMicroseconds : 0;
            var message = outcome == Outcome.Failed ? Format.Failure(state!.GetType().GetProperty("Exception")?.GetValue(state) is Exception e ? $"{e.GetType().Name}: {e.Message}" : Reflect.Text(state, "Explanation")) : "";
            var name = nodeType.GetProperty("DisplayName")!.GetValue(node) as string ?? "";
            var method = methodType is null ? null : Single(properties, methodType);
            var className = method is null ? "" : Join(Reflect.Text(method, "Namespace"), Reflect.Text(method, "TypeName"));
            OnTest((string)uid.GetType().GetProperty("Value")!.GetValue(uid)!, outcome.Value, micros, message,
                (className, method is null ? name : Reflect.Text(method, "MethodName"), TestListBuilder.Qualified(className, name), outcome == Outcome.NotRun ? [] : Traits(properties)));
            return Task.CompletedTask;
        }

        static string Join(string space, string type) => space.Length == 0 ? type : type.Length == 0 ? space : $"{space}.{type}";

        (string, string)[] Traits(object properties)
        {
            if (metadataType is null) return [];
            _metadata ??= properties.GetType().GetMethods().Single(m => m.Name == "OfType" && m.IsGenericMethod && m.GetParameters().Length == 0).MakeGenericMethod(metadataType);
            return [.. ((System.Collections.IEnumerable)_metadata.Invoke(properties, null)!).Cast<object>().Select(p => (Reflect.Text(p, "Key"), Reflect.Text(p, "Value")))];
        }

        object? Single(object properties, Type type)
        {
            if (!_single.TryGetValue(type, out var single))
                _single.Add(type, single = properties.GetType().GetMethods().Single(m => m.Name == "SingleOrDefault" && m.IsGenericMethod && m.GetParameters().Length == 0).MakeGenericMethod(type));
            return single.Invoke(properties, null);
        }
    }
}

public class CallProxy : DispatchProxy
{
    internal Func<MethodInfo, object?[], object?> Call { get; set; } = (_, _) => null;

    internal static object Create(Type interfaceType, Func<MethodInfo, object?[], object?> call)
    {
        var proxy = DispatchProxy.Create(interfaceType, typeof(CallProxy));
        ((CallProxy)proxy).Call = call;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var result = Call(targetMethod!, args ?? []);
        var returns = targetMethod!.ReturnType;
        // The generated proxy can't unbox a null result to a value type.
        return result is null && returns.IsValueType && returns != typeof(void) ? Activator.CreateInstance(returns) : result;
    }
}

static class Reflect
{
    // GetProperty on an interface doesn't find a property that it inherits from another interface.
    public static PropertyInfo Property(Type type, string name) =>
        type.GetProperty(name) ?? type.GetInterfaces().Select(i => i.GetProperty(name)).FirstOrDefault(p => p is not null) ?? throw new MissingMemberException(type.FullName, name);

    public static string Text(object target, string name) => target.GetType().GetProperty(name)?.GetValue(target) as string ?? "";

    public static IEnumerable<(string, string)> Pairs(object? dictionary)
    {
        foreach (var pair in dictionary as System.Collections.IEnumerable ?? Array.Empty<object>())
        {
            var key = Text(pair!, "Key");
            if (pair!.GetType().GetProperty("Value")?.GetValue(pair) is System.Collections.IEnumerable values and not string)
                foreach (var value in values) yield return (key, value as string ?? "");
        }
    }

    public static bool TrySet(object target, string name, object value)
    {
        if (target.GetType().GetProperty(name) is not { CanWrite: true } property) return false;
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        property.SetValue(target, type.IsEnum ? Enum.Parse(type, (string)value) : value);
        return true;
    }

    public static object?[] Defaults(MethodInfo method) =>
        Array.ConvertAll(method.GetParameters(), p => p.HasDefaultValue ? p.DefaultValue : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null);

    public static object?[] With(MethodInfo method, object first)
    {
        var values = Defaults(method);
        values[0] = first;
        return values;
    }

    public static object? Await(object awaitable)
    {
        var task = awaitable as Task ?? (Task)awaitable.GetType().GetMethod("AsTask")!.Invoke(awaitable, null)!;
        task.GetAwaiter().GetResult();
        return task.GetType().IsGenericType ? task.GetType().GetProperty("Result")!.GetValue(task) : null;
    }

    public static Type[] Types(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return [.. e.Types.OfType<Type>()]; }
    }
}

// The worker binds each switch class once, so that a RUN sets its mutant with no reflection. A mutant's number is the same in each
// library, and each library holds only its own mutants' numbers.
sealed class Switches(Switches.Library[] libraries)
{
    public sealed record Library(Action<int, bool> Set, Action<int> Begin, Func<int> State, Action Halt, Func<long[]> TakeCovered, Func<int[]> TakeRanIn, Action<Func<int>>? Ambient);

    public static Switches Bind(string[] names) => new(Array.ConvertAll(names, name =>
    {
        var type = Assembly.Load(new AssemblyName(name)).GetType("CsCheckMutants.MutantSwitch")
            ?? throw new InvalidOperationException($"{name} has no switch class, so it isn't the switched build");
        return new Library(Delegates.ForStatic<Action<int, bool>>(type, "Set"), Delegates.ForStatic<Action<int>>(type, "Begin"), Delegates.ForStatic<Func<int>>(type, "State"),
            Delegates.ForStatic<Action>(type, "Halt"), Delegates.ForStatic<Func<long[]>>(type, "TakeCovered"), Delegates.ForStatic<Func<int[]>>(type, "TakeRanIn"),
            Delegates.TryForStatic<Action<Func<int>>>(type, "Ambient"));
    }));

    public void Set(int active, bool covering = false)
    {
        foreach (var library in libraries) library.Set(active, covering);
    }

    public void Begin(int generation)
    {
        foreach (var library in libraries) library.Begin(generation);
    }

    public void Ambient(Func<int> generation)
    {
        foreach (var library in libraries) (library.Ambient ?? throw new InvalidOperationException("a switched library has no Ambient, so it's from another version of mutants.cs"))(generation);
    }

    public long[] TakeCovered()
    {
        var taken = Array.ConvertAll(libraries, library => library.TakeCovered());
        return [.. taken.SelectMany(records => records)];
    }

    // Only the library that holds the active mutant gives any generations.
    public int[] TakeRanIn()
    {
        int[] ranIn = [];
        foreach (var library in libraries)
        {
            if (library.TakeRanIn() is { Length: > 0 } some) ranIn = some;
        }
        return ranIn;
    }

    public int State()
    {
        var state = 0;
        foreach (var library in libraries) state |= library.State();
        return state;
    }

    // Only the active mutant's guards read the flag, so the original code runs on as it was.
    public void Halt()
    {
        foreach (var library in libraries) library.Halt();
    }
}

// The delegate type must match the method's parameters and return type exactly. A non-public method binds too, as RunAsync needs.
static class Delegates
{
    public static T For<T>(object target, string name) where T : Delegate =>
        TryFor<T>(target, name) ?? throw new MissingMethodException(target.GetType().FullName, name);

    public static T? TryFor<T>(object target, string name) where T : Delegate =>
        (T?)Delegate.CreateDelegate(typeof(T), target, name, ignoreCase: false, throwOnBindFailure: false);

    public static T ForStatic<T>(Type type, string name) where T : Delegate =>
        TryForStatic<T>(type, name) ?? throw new MissingMethodException(type.FullName, name);

    public static T? TryForStatic<T>(Type type, string name) where T : Delegate =>
        (T?)Delegate.CreateDelegate(typeof(T), type, name, ignoreCase: false, throwOnBindFailure: false);
}

sealed class Host : IEvents
{
    readonly Runner _runner;
    readonly TestList _tests;
    readonly Switches _switches;
    readonly Replies _replies;
    readonly string _directory;
    readonly string _data;
    readonly Watchdog _watchdog;
    readonly Outcome[] _outcomes;
    readonly long[] _micros, _startedAt;
    // In a COVER or a RUN, each test and fixture that starts gets a new generation, as does the code outside every fixture. So the
    // switch classes record which mutants' code ran in each. No generation comes twice in a process, so a second COVER records again.
    readonly List<int> _owners = [];
    readonly int[] _fixtureGeneration;
    readonly bool[] _setUp;
    readonly bool[] _fixtureSeen;
    readonly List<int> _openers = [];
    readonly List<(int Fixture, long Micros)> _fixtureMicros = [];
    readonly Func<object?>? _context;
    readonly int[] _windowOf;
    readonly object _lock = new();
    Window? _window;
    int[] _reaches = [];
    CsCheckSettings? _csCheck;
    bool _csCheckBound;
    int _nextGeneration = 2, _firstGeneration, _outsideGeneration;
    volatile bool _tracking;
    bool _failFast, _halted;
    int _failed, _killer;
    string? _message, _restart;
    List<(int Test, string Message)>? _coverFailures;
    long[]? _times;

    public Host(Runner runner, Switches switches, Replies replies, string directory, string data, bool[] setUp)
    {
        _runner = runner;
        _setUp = runner.SetUpInFirstTest ? setUp : new bool[setUp.Length];
        _tests = runner.Tests;
        _switches = switches;
        _replies = replies;
        _directory = directory;
        _data = data;
        _watchdog = new Watchdog(replies, switches.Halt);
        _outcomes = new Outcome[_tests.Count];
        _micros = new long[_tests.Count];
        _startedAt = new long[_tests.Count];
        _fixtureGeneration = new int[_tests.FixtureNames.Length];
        _fixtureSeen = new bool[_tests.FixtureNames.Length];
        _context = runner.CurrentContext;
        _windowOf = _context is null ? [] : new int[_tests.Count];
        if (_context is not null) switches.Ambient(AmbientGeneration);
    }

    sealed record Window(object Context, int Generation);

    public void Execute(string line)
    {
        // After a RUN, the guards in the mutant's code throw, so a thread that is still there shows in the state.
        if (_restart is null && _halted && _switches.State() != 0) _restart = "a thread that the last run started ran the mutant's code after the run";
        if (_restart is not null)
        {
            _replies.Write("RESTART " + _restart);
            Environment.Exit(88);
        }
        var (verb, rest) = Split(line);
        switch (verb)
        {
            case "COVER": Cover(rest); break;
            case "RUN": Run(rest); break;
            case "REACH": Reach(); break;
            case "CLEAN": Clean(rest); break;
            case "ITER": Iter(rest); break;
            default: throw new FormatException($"there's no command {verb}");
        }
    }

    void Cover(string rest)
    {
        var (budget, list) = Split(rest);
        var (tests, selection) = List(list);
        foreach (var test in tests)
        {
            _outcomes[test] = Outcome.NotRun;
            _micros[test] = 0;
        }
        _fixtureMicros.Clear();
        _coverFailures = [];
        var start = Stopwatch.GetTimestamp();
        Begin(failFast: false);
        _watchdog.Begin(0, Number(budget), test => $"TIMEOUT {test}{FailedSoFar()}");
        Track();
        _switches.Set(0, covering: true);
        try { RunTests(selection); }
        finally
        {
            _switches.Set(0);
            EndTracking();
            _watchdog.End();
        }
        var hits = new HashSet<long>();
        foreach (var record in _switches.TakeCovered()) hits.Add((long)OwnerOf((int)(record >>> 32)) << 32 | (uint)record);
        var data = new long[4 + 2 * tests.Length + hits.Count + 2 * _fixtureMicros.Count + _openers.Count];
        var at = 0;
        data[at++] = tests.Length;
        foreach (var test in tests)
        {
            data[at++] = (long)_outcomes[test] << 32 | (uint)test;
            data[at++] = _micros[test];
        }
        data[at++] = hits.Count;
        foreach (var hit in hits) data[at++] = hit;
        data[at++] = _fixtureMicros.Count;
        foreach (var (fixture, micros) in _fixtureMicros)
        {
            data[at++] = fixture;
            data[at++] = micros;
        }
        data[at++] = _openers.Count;
        foreach (var opener in _openers) data[at++] = opener;
        using (var file = File.Create(Path.Combine(_data, "coverage.bin"))) file.Write(MemoryMarshal.AsBytes(data.AsSpan()));
        File.WriteAllLines(Path.Combine(_data, "failures.txt"), _coverFailures.Select(f => $"{f.Test}\t{Text.Escape(f.Message)}"));
        _coverFailures = null;
        _replies.Write($"COVERED {Format.Ms(start)} {Environment.WorkingSet}");
    }

    void Track()
    {
        lock (_lock)
        {
            _owners.Clear();
            Array.Clear(_fixtureGeneration);
            Array.Clear(_fixtureSeen);
            _openers.Clear();
            Array.Clear(_windowOf);
            _window = null;
            _firstGeneration = _nextGeneration;
            _outsideGeneration = NewGeneration(-1);
            _tracking = true;
        }
    }

    // After this, a thread that a test started makes no generation, so the owners don't change while the host reads them.
    void EndTracking()
    {
        lock (_lock) _tracking = false;
    }

    int NewGeneration(int owner)
    {
        _owners.Add(owner);
        var generation = _nextGeneration++;
        if (_context is null) _switches.Begin(generation);
        return generation;
    }

    // A generation from before the last Track can only come from code that ran outside every fixture.
    int OwnerOf(int generation) => (uint)(generation - _firstGeneration) < (uint)_owners.Count ? _owners[generation - _firstGeneration] : -1;

    // The switch classes call this at each hit, in the tests' own code, so it never throws.
    int AmbientGeneration()
    {
        try
        {
            var context = _context!();
            if (context is null) return _outsideGeneration;
            if (_window is { } window && ReferenceEquals(window.Context, context)) return window.Generation;
            lock (_lock)
            {
                if (!_tracking) return _outsideGeneration;
                var test = _runner.TestOf(context);
                var generation = test < 0 ? _outsideGeneration : _windowOf[test] != 0 ? _windowOf[test] : _windowOf[test] = FirstWindow(test);
                _window = new Window(context, generation);
                return generation;
            }
        }
        catch (Exception) { return _outsideGeneration; }
    }

    int FirstWindow(int test)
    {
        var fixture = _tests.Fixtures[test];
        if (fixture < 0 || !_setUp[fixture] || _fixtureSeen[fixture]) return NewGeneration(test);
        _fixtureSeen[fixture] = true;
        _openers.Add(test);
        return NewGeneration(-2 - fixture);
    }

    void Run(string rest)
    {
        var (mutant, afterMutant) = Split(rest);
        var (budget, lists) = Split(afterMutant);
        var number = Number(mutant);
        var selections = Array.ConvertAll(lists.Split(" / "), part => List(part).Selection);
        var limits = Array.ConvertAll(budget.Split(','), Number);
        var start = Stopwatch.GetTimestamp();
        Begin(failFast: true);
        _watchdog.Begin(limits[0], limits[0], test => $"RES {mutant} TIMEOUT {_switches.State()} {Format.Ms(start)} {test} {Environment.WorkingSet} the worker stopped the run after {Format.Ms(start)} ms",
            limits.ElementAtOrDefault(1), TestTimes(), limits.ElementAtOrDefault(2), limits.ElementAtOrDefault(3));
        int state;
        Track();
        _switches.Set(number);
        try
        {
            foreach (var selection in selections)
            {
                RunTests(selection);
                if (_failed > 0) break;
            }
        }
        finally
        {
            // Set clears the state and the generations.
            state = _switches.State();
            _reaches = _switches.TakeRanIn();
            // Work that outlives a test, such as a timer, then runs the original code.
            _switches.Set(0);
            EndTracking();
            _switches.Halt();
            _halted = true;
            _watchdog.End();
        }
        _replies.Write($"RES {mutant} {(_failed > 0 ? "KILLED" : "SURVIVED")} {state} {Format.Ms(start)} {_killer} {Environment.WorkingSet} {_message}");
    }

    long[]? TestTimes()
    {
        if (_times is null && File.Exists(Path.Combine(_data, "times.bin")))
        {
            var times = MemoryMarshal.Cast<byte, long>(File.ReadAllBytes(Path.Combine(_data, "times.bin"))).ToArray();
            if (times.Length == _tests.Count) _times = times;
        }
        return _times;
    }

    void Reach()
    {
        var ran = _owners.Distinct().Order().ToArray();
        var reached = _reaches.Select(OwnerOf).Distinct().Order().ToArray();
        var data = new int[3 + ran.Length + reached.Length + _openers.Count];
        data[0] = ran.Length;
        ran.CopyTo(data, 1);
        data[1 + ran.Length] = reached.Length;
        reached.CopyTo(data, 2 + ran.Length);
        data[2 + ran.Length + reached.Length] = _openers.Count;
        _openers.CopyTo(data, 3 + ran.Length + reached.Length);
        using (var file = File.Create(Path.Combine(_data, "reach.bin"))) file.Write(MemoryMarshal.AsBytes(data.AsSpan()));
        _replies.Write("REACHED");
    }

    // An error in the bind gives the reply ERROR, and the next ITER binds again.
    void Iter(string rest)
    {
        var (factor, seed) = Split(rest);
        if (!_csCheckBound)
        {
            _csCheck = CsCheckSettings.Bind();
            _csCheckBound = true;
        }
        _replies.Write($"ITER {_csCheck?.Set(Number(factor), seed.Length == 0 ? null : seed) ?? 0}");
    }

    void Clean(string rest)
    {
        var (budget, list) = Split(rest);
        var selection = List(list).Selection;
        var start = Stopwatch.GetTimestamp();
        Begin(failFast: true);
        _watchdog.Begin(0, Number(budget), test => $"TIMEOUT {test}");
        try { RunTests(selection); }
        finally { _watchdog.End(); }
        _replies.Write(_failed > 0 ? $"CLEAN FAILED {Format.Ms(start)} {_killer}" : $"CLEAN PASSED {Format.Ms(start)}");
    }

    // A framework doesn't put back a current directory that a test changed.
    void RunTests(object selection)
    {
        Environment.CurrentDirectory = _directory;
        _runner.Run(selection, this);
    }

    void Begin(bool failFast)
    {
        _failFast = failFast;
        _failed = 0;
        _killer = -1;
        _message = null;
    }

    (int[] Tests, object Selection) List(string list)
    {
        var tests = Tests(list);
        return (tests, _runner.Selection(tests));
    }

    int[] Tests(string list)
    {
        var tests = new List<int>();
        foreach (var token in list.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var dash = token.IndexOf('-');
            var from = Number(dash < 0 ? token : token[..dash]);
            var to = dash < 0 ? from : Number(token[(dash + 1)..]);
            if (from > to || to >= _tests.Count) throw new FormatException($"there's no test {token}");
            for (var test = from; test <= to; test++) tests.Add(test);
        }
        if (tests.Count == 0) throw new FormatException("the command names no tests");
        return [.. tests];
    }

    static (string Head, string Tail) Split(string text)
    {
        var space = text.IndexOf(' ');
        return space < 0 ? (text, "") : (text[..space], text[(space + 1)..]);
    }

    static int Number(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

    // With synchronous events, a start comes on the thread that then runs the test's set-up, so the generation is in place first.
    public void TestStarted(int test)
    {
        _watchdog.Progress(test, start: true);
        if (test >= 0) _startedAt[test] = Stopwatch.GetTimestamp();
        if (!_tracking || _context is not null || test < 0) return;
        FirstWindow(test);
    }

    // The fixture's generation holds the code that its one-time set-up and tear-down run, and the code between its tests.
    public void FixtureStarted(int fixture)
    {
        _watchdog.Progress(-1);
        if (_tracking && _context is null && fixture >= 0) _fixtureGeneration[fixture] = NewGeneration(-2 - fixture);
    }

    public void TestEnded(int test, Outcome outcome, long micros, string message)
    {
        _watchdog.Progress();
        if (test >= 0)
        {
            // A framework's time can leave out part of the time between a test's events, such as a set-up. The watchdog's limit on a
            // test counts that part.
            if (_startedAt[test] is > 0 and var started) micros = Math.Max(micros, (long)Stopwatch.GetElapsedTime(started).TotalMicroseconds);
            _startedAt[test] = 0;
            _outcomes[test] = Outcomes.Merge(_outcomes[test], outcome);
            _micros[test] += micros;
            if (_tracking && _context is null)
            {
                var fixture = _tests.Fixtures[test];
                _switches.Begin(fixture >= 0 && _fixtureGeneration[fixture] != 0 ? _fixtureGeneration[fixture] : _outsideGeneration);
                // A skipped test runs no one-time set-up, so the fixture's next test opens its window.
                if (outcome is Outcome.Skipped or Outcome.NotRun && _openers.Count > 0 && _openers[^1] == test)
                {
                    _openers.RemoveAt(_openers.Count - 1);
                    _fixtureSeen[fixture] = false;
                }
            }
        }
        if (outcome == Outcome.Failed) Failure(test, message);
    }

    public void FixtureEnded(int fixture, long micros)
    {
        _watchdog.Progress(-1);
        if (!_tracking || fixture < 0) return;
        _fixtureMicros.Add((fixture, micros));
        if (_context is null) _switches.Begin(_outsideGeneration);
    }

    public void Failed(string message) => Failure(-1, message);

    public void Restart(string reason) => _restart ??= reason;

    // The watchdog's thread calls this for its TIMEOUT reply.
    string FailedSoFar()
    {
        lock (_lock) return string.Concat((_coverFailures ?? []).Where(f => f.Test >= 0).Select(f => f.Test).Distinct().Select(test => " " + test.ToString(CultureInfo.InvariantCulture)));
    }

    void Failure(int test, string message)
    {
        _failed++;
        lock (_lock) _coverFailures?.Add((test, message));
        if (_message is not null) return;
        _killer = test;
        _message = message;
        if (_failFast) _runner.Stop();
    }
}

// Check.Iter and Check.Seed are static properties from CsCheck 5, and static fields before.
sealed class CsCheckSettings
{
    readonly (Func<object?> Get, Action<object?> Set, Type Type) _iter, _seed;
    readonly long _firstIter;
    readonly object? _firstSeed;

    CsCheckSettings((Func<object?>, Action<object?>, Type) iter, (Func<object?>, Action<object?>, Type) seed)
    {
        _iter = iter;
        _seed = seed;
        _firstIter = Convert.ToInt64(_iter.Get(), CultureInfo.InvariantCulture);
        _firstSeed = _seed.Get();
    }

    public static CsCheckSettings? Bind() =>
        Type.GetType("CsCheck.Check, CsCheck", throwOnError: false) is { } check && Member(check, "Iter") is { } iter && Member(check, "Seed") is { } seed ? new(iter, seed) : null;

    static (Func<object?>, Action<object?>, Type)? Member(Type type, string name)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        if (type.GetProperty(name, flags) is { CanRead: true, CanWrite: true } property) return (() => property.GetValue(null), value => property.SetValue(null, value), property.PropertyType);
        if (type.GetField(name, flags) is { IsInitOnly: false, IsLiteral: false } field) return (() => field.GetValue(null), value => field.SetValue(null, value), field.FieldType);
        return null;
    }

    public long Set(int factor, string? seed)
    {
        _iter.Set(Convert.ChangeType(_firstIter * factor, _iter.Type, CultureInfo.InvariantCulture));
        _seed.Set(seed ?? _firstSeed);
        return Convert.ToInt64(_iter.Get(), CultureInfo.InvariantCulture);
    }
}

// The runners run one test at a time.
sealed class Watchdog
{
    readonly Replies _replies;
    readonly Action _halt;
    readonly object _lock = new();
    readonly Process _process = Process.GetCurrentProcess();
    long _runDeadline, _eventDeadline, _eventBudget, _overrunAt, _busyDeadline, _sampledAt, _testDeadline, _factor, _slack;
    long[]? _times;
    TimeSpan _sampledCpu;
    bool _busy;
    int _test = -1;
    Func<int, string>? _reply;

    public Watchdog(Replies replies, Action halt)
    {
        _replies = replies;
        _halt = halt;
        new Thread(Watch) { IsBackground = true, Name = "cscheck watchdog", Priority = ThreadPriority.AboveNormal }.Start();
    }

    public void Begin(int runMilliseconds, int eventMilliseconds, Func<int, string> reply, int busyMilliseconds = 0, long[]? times = null, int factor = 0, int slackMilliseconds = 0)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            _reply = reply;
            _test = -1;
            _overrunAt = 0;
            _eventBudget = eventMilliseconds * Stopwatch.Frequency / 1000;
            _eventDeadline = now + _eventBudget;
            _runDeadline = runMilliseconds > 0 ? now + runMilliseconds * Stopwatch.Frequency / 1000 : long.MaxValue;
            _busyDeadline = busyMilliseconds > 0 ? now + busyMilliseconds * Stopwatch.Frequency / 1000 : long.MaxValue;
            _times = factor > 0 ? times : null;
            _factor = factor;
            _slack = slackMilliseconds * Stopwatch.Frequency / 1000;
            _testDeadline = 0;
        }
    }

    public void End()
    {
        lock (_lock) _reply = null;
    }

    // A slow test that does finish clears its overrun, but a RUN past its own time doesn't.
    public void Progress(int test = -1, bool start = false)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            _test = test;
            _eventDeadline = now + _eventBudget;
            if (now <= _runDeadline) _overrunAt = 0;
            _testDeadline = start && _times is { } times && test >= 0 && times[test] > 0 ? now + _factor * times[test] * Stopwatch.Frequency / 1_000_000 + _slack : 0;
        }
    }

    void Watch()
    {
        var grace = Stopwatch.Frequency / 2;
        while (true)
        {
            Thread.Sleep(50);
            lock (_lock)
            {
                if (_reply is null) continue;
                var now = Stopwatch.GetTimestamp();
                if (now - _sampledAt >= Stopwatch.Frequency)
                {
                    var cpu = _process.TotalProcessorTime;
                    _busy = (cpu - _sampledCpu).TotalSeconds * Stopwatch.Frequency >= 0.5 * (now - _sampledAt);
                    (_sampledCpu, _sampledAt) = (cpu, now);
                }
                if (_overrunAt == 0)
                {
                    if (now > _runDeadline || now > _eventDeadline || _busy && (now > _busyDeadline || _testDeadline > 0 && now > _testDeadline))
                    {
                        _overrunAt = now;
                        // A loop in the mutant's code then throws at its next guard, so that the run can end with no exit.
                        _halt();
                    }
                }
                else if (now - _overrunAt > grace)
                {
                    // In the lock, so that the main thread waits in End and writes no reply of its own after this one.
                    _replies.Write(_reply(_test));
                    Environment.Exit(87);
                }
            }
        }
    }
}

// NUnit gives each event as a string of XML, so the worker finds the few parts that it reads in place.
static class EventXml
{
    public static ReadOnlySpan<char> StartTag(ReadOnlySpan<char> xml)
    {
        var end = xml.IndexOf('>');
        return end < 0 ? xml : xml[..end];
    }

    // The name starts with a space, so that id doesn't match parentId.
    public static ReadOnlySpan<char> Attribute(ReadOnlySpan<char> tag, ReadOnlySpan<char> spaceNameQuote)
    {
        var at = tag.IndexOf(spaceNameQuote);
        if (at < 0) return default;
        var value = tag[(at + spaceNameQuote.Length)..];
        var end = value.IndexOf('"');
        return end < 0 ? default : value[..end];
    }

    public static Outcome OutcomeOf(ReadOnlySpan<char> result) => result switch
    {
        "Passed" => Outcome.Passed,
        "Failed" => Outcome.Failed,
        "Skipped" => Outcome.Skipped,
        "Inconclusive" => Outcome.Inconclusive,
        "Warning" => Outcome.Warning,
        _ => Outcome.NotRun,
    };

    public static long Micros(ReadOnlySpan<char> seconds) =>
        double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? (long)(value * 1_000_000) : 0;

    public static string Message(ReadOnlySpan<char> xml)
    {
        var at = xml.IndexOf("<message>");
        if (at < 0) return "";
        var text = xml[(at + "<message>".Length)..];
        var end = text.IndexOf("</message>");
        if (end >= 0) text = text[..end];
        if (text.StartsWith("<![CDATA[")) text = text["<![CDATA[".Length..];
        if (text.EndsWith("]]>")) text = text[..^"]]>".Length];
        return Format.Failure(text);
    }

    public static string Property(string xml, string name)
    {
        var key = $"name=\"{name}\" value=\"";
        var at = xml.IndexOf(key, StringComparison.Ordinal);
        if (at < 0) return "no reason given";
        var value = xml.AsSpan(at + key.Length);
        var end = value.IndexOf('"');
        return Format.OneLine(end < 0 ? value : value[..end]);
    }
}

static class Format
{
    public static string Ms(long startTimestamp) => Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture);

    public static string Message(Exception e)
    {
        while (e is TargetInvocationException { InnerException: { } inner }) e = inner;
        return OneLine($"{e.GetType().Name}: {e.Message}");
    }

    // A reply is one line.
    public static string OneLine(ReadOnlySpan<char> text)
    {
        text = text.Trim();
        if (text.Length > 300) text = text[..300];
        var line = new StringBuilder(text.Length);
        foreach (var c in text) line.Append(char.IsControl(c) ? ' ' : c);
        return line.ToString();
    }

    // A failed Assert in a CsCheck Sample stays in the framework's result. So the message lists each such failure before CsCheck's own,
    // which gives the seed that replays it. A seed past the part that the reply keeps goes at its end. So does the runtime's text for a
    // full heap, which the tool looks for (OutOfHeapText in mutants.cs). That text comes after CsCheck's input, in an inner exception.
    public static string Failure(ReadOnlySpan<char> text)
    {
        var line = OneLine(text);
        const string seedKey = "Set seed: \"";
        var seed = text.LastIndexOf(seedKey);
        var seedEnd = seed < 0 ? -1 : text[(seed + seedKey.Length)..].IndexOf('"');
        var kept = line.IndexOf(seedKey, StringComparison.Ordinal) is >= 0 and var keyAt && line.IndexOf('"', keyAt + seedKey.Length) > keyAt + seedKey.Length;
        if (seedEnd > 0 && !kept) line = $"{line} ... {text.Slice(seed, seedKey.Length + seedEnd + 1)}";
        const string outOfHeap = "Exception of type 'System.OutOfMemoryException' was thrown.";
        return text.Contains(outOfHeap, StringComparison.Ordinal) && !line.Contains(outOfHeap, StringComparison.Ordinal) ? $"{line} ... {outOfHeap}" : line;
    }
}

// The parent writes and reads these rows with the same escape. A test's name can hold a tab or a line break.
static class Text
{
    public static string Escape(string text) =>
        text.AsSpan().IndexOfAny("\\\r\n\t") < 0 ? text : text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    public static string Unescape(string text)
    {
        if (!text.Contains('\\')) return text;
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i + 1 == text.Length) builder.Append(text[i]);
            else builder.Append(text[++i] switch { 'r' => '\r', 'n' => '\n', 't' => '\t', var c => c });
        }
        return builder.ToString();
    }

    public static IEnumerable<string[]> Rows(string path) => File.ReadLines(path).Select(line => Array.ConvertAll(line.Split('\t'), Unescape));

    public static IEnumerable<(string Name, string Value)> Lines(string path) =>
        File.Exists(path) ? Rows(path).Where(row => row is [{ Length: > 0 }, _]).Select(row => (row[0], row[1])) : [];
}

// A worker runs each test again for each mutant. Verify fails a second run of a snapshot test in one process. A failed snapshot test
// opens a diff tool and changes the clipboard. TUnit writes reports after each session.
static class Quiet
{
    // Call this before the tests load, so that the handler sees Verify load.
    public static void Prepare()
    {
        foreach (var name in (string[])["DiffEngine_Disabled", "Verify_DisableClipboard", "TUNIT_DISABLE_HTML_REPORTER", "TUNIT_DISABLE_JSON_REPORT", "TUNIT_DISABLE_GITHUB_REPORTER", "TUNIT_DISABLE_ARTIFACT_UPLOAD", "TUNIT_DISABLE_LOGO"])
            Environment.SetEnvironmentVariable(name, "true");
        foreach (var name in (string[])["TESTINGPLATFORM_TELEMETRY_OPTOUT", "DOTNET_CLI_TELEMETRY_OPTOUT"]) Environment.SetEnvironmentVariable(name, "1");
        AppDomain.CurrentDomain.AssemblyLoad += (_, e) =>
        {
            if (e.LoadedAssembly.FullName?.StartsWith("Verify,", StringComparison.Ordinal) == true) AllowNamesAgain(e.LoadedAssembly);
        };
    }

    static void AllowNamesAgain(Assembly verify)
    {
        try
        {
            if (verify.GetType("VerifyTests.VerifierSettings") is { } settings && Delegates.TryForStatic<Action>(settings, "DisableRequireUniquePrefix") is { } disable) disable();
            else Console.Error.WriteLine("warning: this Verify has no DisableRequireUniquePrefix, so a second run of a snapshot test fails");
        }
        catch (Exception e) { Console.Error.WriteLine("warning: couldn't turn off Verify's unique prefix check: " + Format.Message(e)); }
    }
}

sealed class AssertListener : DefaultTraceListener
{
    public AssertListener() => AssertUiEnabled = false;

    public override void Fail(string? message, string? detailMessage) =>
        throw new DebugAssertException(string.IsNullOrEmpty(detailMessage) ? message ?? "" : $"{message} {detailMessage}");
}

sealed class DebugAssertException(string message) : Exception(message);
