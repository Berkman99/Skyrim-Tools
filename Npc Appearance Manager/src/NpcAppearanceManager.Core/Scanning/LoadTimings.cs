using System.Diagnostics;
using NpcAppearanceManager.Core.Logging;

namespace NpcAppearanceManager.Core.Scanning;

/// <summary>
/// How long each step of loading the NPC list takes, and what in it took longest (a plugin, or a mod's face files),
/// so NAM.log shows why a load is slow: a step that takes a minute or more is written there when it ends, and the step
/// under way when NAM is closed during loading.
/// </summary>
public sealed class LoadTimings
{
    public static readonly TimeSpan SlowStep = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private readonly Dictionary<string, long> _items = [];
    private string? _step;
    private long _stepStart;
    private long _nested;
    private readonly List<(string Step, TimeSpan Took)> _done = [];

    /// <summary>Every step that ended and how long it took ("step 4.2 s, ..."), for NAM.log.</summary>
    public string Steps()
    {
        lock (_lock) return string.Join(", ", _done.Select(d => $"{d.Step.ToLowerInvariant()} {Format(d.Took)}"));
    }

    /// <summary>Ends the step under way (see <see cref="End"/>) and starts timing the next one.</summary>
    public void Start(string step)
    {
        lock (_lock)
        {
            End();
            _step = step;
            _stepStart = Stopwatch.GetTimestamp();
            _items.Clear();
            _nested = 0;
        }
    }

    /// <summary>Time spent on one thing in the step, since <paramref name="start"/> (a <see cref="Stopwatch.GetTimestamp"/>).</summary>
    public void Add(string item, long start) => AddTicks(item, Stopwatch.GetTimestamp() - start);

    /// <summary>
    /// Like <see cref="Add"/>, for work done inside another thing being timed: <see cref="Nested"/> grows by it, so the
    /// outer thing can leave it out of its own time.
    /// </summary>
    public void AddNested(string item, long start)
    {
        var ticks = Stopwatch.GetTimestamp() - start;
        lock (_lock) _nested += ticks;
        AddTicks(item, ticks);
    }

    /// <summary>All the time added with <see cref="AddNested"/> in this step so far.</summary>
    public long Nested { get { lock (_lock) return _nested; } }

    /// <summary>Like <see cref="Add"/>, without the nested time added since <paramref name="nestedBefore"/> (<see cref="Nested"/> then).</summary>
    public void AddOwn(string item, long start, long nestedBefore) =>
        AddTicks(item, Stopwatch.GetTimestamp() - start - (Nested - nestedBefore));

    private void AddTicks(string item, long ticks)
    {
        lock (_lock) _items[item] = _items.GetValueOrDefault(item) + ticks;
    }

    /// <summary>Ends the step under way; NAM.log gets how long it took when that's a minute or more.</summary>
    public void End()
    {
        lock (_lock)
        {
            if (_step == null) return;
            var took = Stopwatch.GetElapsedTime(_stepStart);
            _done.Add((_step, took));
            if (took >= SlowStep) NamLog.Write(Describe($"{_step} took {Format(took)}.", "Slowest"));
            _step = null;
        }
    }

    /// <summary>The step under way and the longest part of it so far (null: none), for when NAM is closed during loading.</summary>
    public string? Current()
    {
        lock (_lock)
            return _step == null ? null : Describe($"{_step} had run for {Format(Stopwatch.GetElapsedTime(_stepStart))}.", "Slowest so far");
    }

    private string Describe(string took, string slowestLabel)
    {
        if (_items.Count == 0) return took;
        var slowest = _items.MaxBy(i => i.Value);
        return $"{took} {slowestLabel}: {slowest.Key} ({Format(TimeSpan.FromSeconds((double)slowest.Value / Stopwatch.Frequency))}).";
    }

    /// <summary>"7 min 12 s", or "4.2 s" under a minute.</summary>
    public static string Format(TimeSpan time) =>
        time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes} min {time.Seconds} s" : $"{time.TotalSeconds:0.#} s";
}
