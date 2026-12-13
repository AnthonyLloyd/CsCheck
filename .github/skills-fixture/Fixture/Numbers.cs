namespace Fixture;

/// <summary>The members that skills-check.ps1 mutates: each mutant shows one way that mutants.cs runs a mutant.</summary>
public static class Numbers
{
    // A static initialiser runs once in a process, so its mutants run in a new worker.
    static readonly int _limit = 100;
    // C# compiles a const into each use, so its mutants run cold.
    const int Step = 1;
    static readonly Dictionary<int, int> _squares = [];

    public static int Clamp(int value, int low, int high) => value < low ? low : value > high ? high : value;

    // The cache keeps the first result, so a warm run of a mutant here sees the original's result.
    public static int Square(int n)
    {
        if (!_squares.TryGetValue(n, out var square)) _squares.Add(n, square = n * n);
        return square;
    }

    public static bool UnderLimit(int value) => value < _limit;

    public static long Sum(int n)
    {
        long sum = 0;
        for (long i = 1; i <= n; i++) sum += i;
        return sum;
    }

    public static int[] Upto(int n)
    {
        var values = new List<int>();
        for (var i = 1; i <= n; i += Step) values.Add(i);
        return [.. values];
    }

    public static int Next(int n) => n + 1;

    // Its test waits for it with a time limit of its own, so a mutant that never completes it fails that test at the limit.
    public static Task Ready() => Task.CompletedTask;
}
