using System.Diagnostics;

namespace Makomatic.Internal;

/// <summary>A point in time a call must end by.</summary>
internal readonly struct Deadline(long ticks)
{
    public static Deadline After(long from, double timeoutMs) =>
        new(from + (long)((ulong)Math.Max(timeoutMs, 0.0) * (double)Stopwatch.Frequency / 1000.0));

    /// <summary>A deadline <paramref name="timeoutMs"/> from now.</summary>
    public static Deadline In(double timeoutMs) => After(Stopwatch.GetTimestamp(), timeoutMs);

    /// <summary>The one of two deadlines that comes first.</summary>
    public static Deadline Earlier(Deadline a, Deadline b) => a.Ticks <= b.Ticks ? a : b;

    /// <summary>The deadline that comes <paramref name="milliseconds"/> before this one.</summary>
    public Deadline Minus(double milliseconds) => new(ticks - (long)(milliseconds * Stopwatch.Frequency / 1000.0));

    private long Ticks => ticks;

    public bool Expired => Stopwatch.GetTimestamp() >= ticks;

    /// <summary>How long is left, never negative.</summary>
    public TimeSpan Left => Expired ? TimeSpan.Zero : Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), ticks);
}
