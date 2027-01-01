namespace Makomatic.Internal;

/// <summary>Which window and control opened each menu-layer window of one process.</summary>
internal sealed class PopupOwnership
{
    /// <summary>How long after a driver action on a window a newly appearing menu-layer window is attributed to that window, in milliseconds.</summary>
    public const long ActionWindow = 3_000;

    /// <summary>Menu window server id to its owning regular window and originating control, kept while that menu window stays on screen.</summary>
    private readonly Dictionary<uint, (uint Window, Element? Control)> owners = new();

    /// <summary>The most recent driver action on a regular window, with the menus open before it.</summary>
    private (uint Window, Element? Control, List<uint> Open, long At)? recent;

    public void RecordAction(uint window, Element? control, List<uint> open, long now)
    {
        // Bind any menus opened by the previous action before overwriting it, so an immediate follow-up call (a tap and
        // then a select with no snapshot between) still sees who opened them.
        Resolve(open, now);
        recent = (window, control, open, now);
    }

    public void Bind(List<uint> current, long now) => Resolve(current, now);

    public void Clear() => owners.Clear();

    public Dictionary<uint, (uint Window, Element? Control)> Resolve(List<uint> current, long now)
    {
        foreach (var menu in owners.Keys.Where(menu => !current.Contains(menu)).ToList()) owners.Remove(menu);
        if (recent is { } action)
        {
            if (now - action.At <= ActionWindow)
            {
                foreach (var menu in current)
                {
                    if (!action.Open.Contains(menu)) owners.TryAdd(menu, (action.Window, action.Control));
                }
            }
            else
            {
                recent = null;
            }
        }

        return new(owners);
    }
}
