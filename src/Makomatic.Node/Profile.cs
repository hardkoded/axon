using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Makomatic.Internal;

/// <summary>
/// Where a call's time goes, by the kind of request: on with <c>MAKOMATIC_PROFILE=1</c>, read with the
/// addon's <c>profile()</c>. Off, a timer costs one branch.
/// </summary>
internal static class Profile
{
    public static readonly bool On = Environment.GetEnvironmentVariable("MAKOMATIC_PROFILE") == "1";
    private static readonly ConcurrentDictionary<string, long[]> Totals = new();

    public static Timer Time(string what) => new(what, On ? Stopwatch.GetTimestamp() : 0);

    internal readonly struct Timer(string what, long from) : IDisposable
    {
        public void Dispose()
        {
            if (!On) return;
            var total = Totals.GetOrAdd(what, static _ => new long[2]);
            Interlocked.Add(ref total[0], Stopwatch.GetTimestamp() - from);
            Interlocked.Increment(ref total[1]);
        }
    }

    /// <summary>One line per kind of request: how many, the total, and the mean; then clears the totals.</summary>
    public static string Report()
    {
        var text = new StringBuilder();
        foreach (var (what, total) in Totals.OrderByDescending(entry => entry.Value[0]))
        {
            var ms = total[0] * 1000.0 / Stopwatch.Frequency;
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $"{what,-18} n={total[1],7} total={ms,10:F2}ms mean={ms * 1000 / Math.Max(total[1], 1),8:F1}us\n");
        }

        Totals.Clear();
        return text.ToString();
    }
}
