namespace Makomatic.Internal;

/// <summary>
/// The input runs a caller can cancel: every call that sends input is given an id, and checks before each input it
/// sends whether that id was cancelled.
/// </summary>
internal static class Runs
{
    /// <summary>How far behind the newest run a leftover cancel mark is dropped.</summary>
    private const uint StaleIds = 4096;

    private static readonly Dictionary<uint, bool> Live = new();
    private static uint last;

    /// <summary>A fresh input id, never 0, wrapping past <see cref="uint.MaxValue"/>.</summary>
    public static uint NextInputId()
    {
        while (true)
        {
            var id = Interlocked.Increment(ref last);
            if (id != 0) return id;
        }
    }

    /// <summary>Marks the input run cancelled: it sends nothing more. A cancel that comes before the run starts holds too.</summary>
    public static void Cancel(uint id)
    {
        lock (Live) Live[id] = true;
    }

    /// <summary>Whether the live run with this id was cancelled; false for no id, or once its run ended.</summary>
    public static bool Cancelled(uint? id)
    {
        if (id is not { } named) return false;
        lock (Live) return Live.GetValueOrDefault(named);
    }

    /// <summary>Registers a run while it lives, so <see cref="Cancel"/> can reach it; dispose it when the run ends.</summary>
    public static Run Start(uint? id)
    {
        if (id is { } named)
        {
            lock (Live)
            {
                // A cancel that came after its run ended left a mark; ids only grow, so marks far behind this one go.
                foreach (var other in Live.Keys.Where(other => other < named && named - other >= StaleIds).ToArray()) Live.Remove(other);
                Live.TryAdd(named, false);
            }
        }

        return new Run(id);
    }

    internal readonly struct Run(uint? id) : IDisposable
    {
        public uint? Id => id;
        public bool Cancelled => Runs.Cancelled(id);

        public void Dispose()
        {
            if (id is not { } named) return;
            lock (Live) Live.Remove(named);
        }
    }
}
