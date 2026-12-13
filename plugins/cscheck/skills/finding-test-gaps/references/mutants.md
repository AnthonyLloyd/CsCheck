# Mutants in detail

## The code mutants

`candidates.cs` lists the code mutants of a file from its syntax, and a run of a spec with `files` runs every one. They come in two tiers.

The first tier holds the kinds that found gaps worth a test in the trials behind this skill, most productive first:

1. Force a condition. The code sets an `if`, `?:`, `when` or loop condition, or a bool that the member returns or assigns, to `true` or `false`. Or it drops one operand of `&&` or `||`. Examples are one item from a chain of `x == A || x == B` checks, one clause of a compound rule, or the guard that picks a fast path.
2. Drop an item from a list, set or switch: a name from a set of names to skip, a `case`, an `else if`.
3. Delete a statement or assignment that adds to the result: an `Add`, a `Sort`, one member of a `with`, a `Where` or other filter. When one survives, ask which input would expose it. It's often a kind of input, with fields of its own, that no test or generator has.
4. Swap a call for its sibling: `Any` and `All`, `Min` and `Max`, `First` and `Last`, `Single` and `SingleOrDefault`, `Floor` and `Ceiling`, `AddDays` and `AddMonths`, a priority queue's `EnqueueDequeue` and `DequeueEnqueue`.
5. Swap two arguments of the same type, such as `start` and `end`, `from` and `to`, or the two sides of a subtraction or a `CompareTo`.
6. Flip a `true` or `false` flag, and change what an early return of a number gives, such as the value for an empty input.

The first tier also has boundaries, dropped null checks and `??` fallbacks, local time for UTC, a dropped `.Date`, `FirstOrDefault` made `First` and `x / 2.0` made `x / 2`. It drops each flag of an enum's `A | B`. It doesn't pass on a value that the code was given: an optional or nullable parameter, or one of its type's primary constructor or a field, such as a serialiser that it was built with, but not a logger or a cancellation token. In one trial, these showed a dropped TTL, serialiser and comparer. It also has `IsNullOrEmpty` and `IsNullOrWhiteSpace` that let null, an empty or a blank string through. In another, one of these showed that no test gave a blank string, and no other mutant showed that.

Boundaries were the noisiest kind: of 7 moved from `<` to `<=`, only the one on a count was worth a test, and none on an instant was. So a boundary survivor is equivalent where the two sides can't really be equal, such as on an exact instant, whatever today's callers pass. closing-test-gaps' edge probes test the boundaries themselves.

The rest tier holds the other usual mutations, and the kinds that no trial has measured yet:
- operators swapped: arithmetic, comparisons that aren't already forced or dropped as an operand, bitwise, compound assignments, `++` and `--`, a unary minus, and `&&` and `||` in a chain of three or more;
- `!`, `~` and `checked` dropped, and `is` made `is not`;
- strings emptied, an empty one given text, and `Substring` and `Trim` made empty;
- `??` that always takes its fallback, on a value that the code wasn't given or a logger or cancellation token, or that tries its fallback first; an empty collection given an item; and one of one item, or of more than 10, emptied;
- `break`, `continue`, `yield` and `goto` skipped, and a member's body emptied;
- LINQ, string and `Math` swaps, and regex mutations, in a pattern passed to `Regex` or in a `[GeneratedRegex]`;
- a name and a call swapped as arguments, such as `existing` and `Load(key)` in `Merge(existing, Load(key))`, and a named argument left out;
- another member of the same enum, nearest first, such as `MidpointRounding.ToEven` for `AwayFromZero`;
- another member read on the same object, such as `range.End` for `range.Start`, or `Capacity` for `Count`;
- another clock: `DateTime.Now` and `UtcNow` made `Today`, and `Today` made `Now` and `UtcNow`;
- a case-insensitive comparison made case-sensitive;
- a call that normalises its value dropped, such as `Math.Abs`, `Math.Clamp`, `Path.GetFullPath`, `Trim`, `ToLower` or `Normalize`;
- a defensive copy dropped, such as `new List<T>(x)` or `[.. x]` made `x`, and an eager `ToArray()` or `ToList()` dropped;
- one more and one less on a length, a count or an index.

A rest-tier survivor shows as one line in its member's group. The rest tier sets the member's band only when no first-tier code mutant of the member has a result. In the trials, these usual kinds found little that the first tier didn't. So judge a rest-tier survivor only where it changes the member's own logic. Examples are arithmetic in a calculation, a string in code that parses, formats or matches text, and a regex's pattern. Others are bit operations in flags or a hash, and a jump in a loop's own logic.

The list of what not to write, below, also gives the rest-tier survivors that are seldom worth a test. `candidates.cs` doesn't negate a condition or a bool, and doesn't swap `&&` for `||` in a chain of two. A forced condition both ways and each dropped operand already show what those would.

`candidates.cs` reads only the syntax, so some code mutants don't compile, such as a swap of two arguments of different types, or a read of a member that the type doesn't have. The run takes these out before any test runs. It leaves out the first item of the list of what not to write, and the code outside a member's body, except a `[GeneratedRegex]`.

## Mutants to write by hand

The code can't see what a value means. So write these by hand for each member, where the code invites them. Write one mutant for each kind that the member has a site for: a member with logic gets 1 to 4, and a getter or a forwarder gets none. Don't write one that `<name>.candidates.json` beside the spec already has, killed or not, since it would run twice.
- a similar but wrong value that the code can't list. Examples are one name routed another way, another calendar or time zone, and the last item for the first. Others are an index argument given as `0`, and a constant, flag or default changed where the library reads it. spec.md says why a `const` needs care;
- another source of the same value: a cached value in place of a fresh one, a stored date where today's is meant, the local date where the UTC one is meant, or a day added;
- an argument not passed on that the code doesn't see: a value that the member works out, or one passed under another name, given as `null` or its default;
- a `Dispose` whose job is to dispose of what it holds, such as a list's items, which the code leaves out with the rest of disposal;
- integer division from a dropped cast, or the wrong rounding;
- the repo's own bug classes. The bugs that its past fixes show are the likeliest ones still in it, so turn the commonest into kinds of mutant.

One idea often fits several places, such as `CultureInfo.InvariantCulture` made `CultureInfo.CurrentCulture`. Write it once with `"everySite": true`, as spec.md shows.

## What not to write

These were only noise in the trials. So don't write them, and call a code mutant of these kinds "not worth a test", unless the item names an exception that the code is:
- logging, tracing, metrics, sleeps, cancellation checks, assertions, disposal (except the `Dispose` above), exception messages and parallelism defaults, which `candidates.cs` leaves out too. A metric is the exception where it is the only output of a decision, such as the outcome of a check that it counts. In one trial, the labels of such outcomes were worth a test;
- date arithmetic moved by one, such as `AddDays(n)` to `AddDays(n + 1)`;
- a dropped call that normalises a value, such as `Trim`, or a case-sensitive comparison, except in code that parses or matches text;
- separators that only collide for contrived input;
- a value that never decides the result;
- input outside what the code must support, such as a null that the serialiser never writes.

## Equivalent or not

Judge whether a mutant changes behaviour from the code, not its comments, which can be stale. A mutant that only makes the code slower, such as a removed `return` that prunes a search, is equivalent unless the docs promise a complexity. Then, if it's worth a test, count the calls through a key type whose `CompareTo` increments a counter, and don't time it. A dropped defensive copy is equivalent only if neither the input nor the result can change afterwards.
