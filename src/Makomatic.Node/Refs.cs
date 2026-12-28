using System.Globalization;

namespace Makomatic.Internal;

/// <summary>Where an element was read: a window, or the app's status items (<see cref="StatusItems"/>), in no window.</summary>
internal readonly record struct Home(uint Window, bool StatusItems)
{
    public static Home Of(uint window) => new(window, false);
    public static readonly Home Items = new(0, true);
}

/// <summary>One element a ref names, and where it was read.</summary>
internal sealed record RefEntry(Element Element, int Pid, Home Home);

/// <summary>
/// The elements snapshots handed out refs for, held in this process: an action names a ref, and acts on that very
/// element. The oldest refs are dropped first once there are too many.
/// </summary>
internal static class Refs
{
    /// <summary>How many refs stay usable, across every snapshot.</summary>
    private const int MaxRefs = 100_000;

    private static readonly Dictionary<string, RefEntry> Entries = new();
    private static readonly Queue<string> Order = new();
    private static readonly ulong Base = (ulong)(DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100 ^ ((ulong)Environment.ProcessId << 32);
    private static ulong next;

    /// <summary>A snapshot id no other snapshot of this process has: a ref from another run or process never resolves here.</summary>
    public static string SnapshotId()
    {
        var value = unchecked(Base + Interlocked.Increment(ref next) * 0x9E37_79B9_7F4A_7C15UL);
        Span<char> digits = stackalloc char[14];
        var at = digits.Length;
        do
        {
            digits[--at] = "0123456789abcdefghijklmnopqrstuvwxyz"[(int)(value % 36)];
            value /= 36;
        }
        while (value != 0);
        digits[--at] = 's';
        return new string(digits[at..]);
    }

    /// <summary>Keeps a snapshot's refs, dropping the oldest beyond the cap.</summary>
    public static void InsertAll(List<(string Reference, RefEntry Entry)> entries)
    {
        lock (Entries)
        {
            foreach (var (reference, entry) in entries)
            {
                Order.Enqueue(reference);
                Entries[reference] = entry;
            }

            while (Order.Count > MaxRefs) Entries.Remove(Order.Dequeue());
        }
    }

    public static RefEntry? Get(string reference)
    {
        lock (Entries) return Entries.GetValueOrDefault(reference);
    }

    /// <summary>Drops every ref of a process, once it quit.</summary>
    public static void ForgetProcess(int pid)
    {
        lock (Entries)
        {
            var kept = new Queue<string>(Order.Count);
            foreach (var reference in Order)
            {
                if (!Entries.TryGetValue(reference, out var entry)) continue;
                if (entry.Pid == pid) Entries.Remove(reference);
                else kept.Enqueue(reference);
            }

            Order.Clear();
            foreach (var reference in kept) Order.Enqueue(reference);
        }
    }

    internal static string Id(string snapshot, int number) => string.Create(CultureInfo.InvariantCulture, $"@{snapshot}:e{number}");
}
