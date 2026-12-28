namespace Makomatic.Internal;

/// <summary>Finding an app's status items: in its own bars, or hosted for it by <c>com.apple.MenuBarAgent</c>.</summary>
internal static partial class StatusItems
{
    /// <summary>The macOS 27+ system agent that hosts Control Center's status items in its <c>AXExtrasMenuBar</c>.</summary>
    private const string MenuBarAgent = "com.apple.MenuBarAgent";

    /// <summary>The most <c>AXParent</c> hops walked from a hosted status item to reach its owning <c>AXApplication</c>.</summary>
    private const int MaxHostAncestors = 8;

    /// <summary>Status items discovered for an app, together with host and completeness state from discovery.</summary>
    /// <param name="Items">The items, or the wrappers that hold them.</param>
    /// <param name="HostPid">The <c>MenuBarAgent</c> process that hosts them, when one does.</param>
    /// <param name="UnwrapHosts">Whether <paramref name="Items"/> may contain <c>AXHostingView</c> wrappers that must be unwrapped lazily during the snapshot walk.</param>
    /// <param name="Lost">At least one candidate stalled during discovery and was left unread.</param>
    private sealed record StatusBar(List<Element> Items, int? HostPid, bool UnwrapHosts, bool Lost);

    /// <summary>Result of reading one of the target app's own menu bars (<c>AXExtrasMenuBar</c> or <c>AXMenuBar</c>).</summary>
    private enum OwnBar
    {
        Items,
        Absent,
        Gone,
    }

    /// <summary>Result of scanning candidate status items from <c>AXMenuBar</c> or <c>com.apple.MenuBarAgent</c>.</summary>
    private sealed record Scan(List<Element> Items, bool TimedOut, bool Lost);

    /// <summary>Ownership decision for one child of <c>com.apple.MenuBarAgent</c>'s <c>AXExtrasMenuBar</c>.</summary>
    private enum HostMatch
    {
        Owned,
        Other,
        Stalled,
        TimedOut,
    }

    /// <summary>
    /// Finds the status items belonging to <paramref name="pid"/>: first from its own <c>AXExtrasMenuBar</c>, then for
    /// non-Dock agents from <c>AXMenuExtra</c> children of its <c>AXMenuBar</c> (macOS &lt;= 26 Control Center /
    /// SystemUIServer), and finally from items hosted for known system agents in <c>com.apple.MenuBarAgent</c>'s
    /// <c>AXExtrasMenuBar</c> (macOS 27+ Control Center). Null for an app that shows none.
    /// </summary>
    private static StatusBar? Discover(int pid, Deadline deadline)
    {
        var app = Element.Application(pid);
        var dock = Launch.InDock(pid);
        switch (ReadOwnExtras(app, deadline, out var own))
        {
            case OwnBar.Items when own.Count > 0:
                return new StatusBar(own, null, SearchFallbacks(dock), false);
            case OwnBar.Gone:
                Snapshot.StillTrusted(What);
                return null;
        }

        // Regular Dock apps own the main AXMenuBar (Apple, File, Edit, ...) and expose status items via AXExtrasMenuBar;
        // only accessory/background agents put AXMenuExtra items in AXMenuBar or host them through MenuBarAgent.
        if (!SearchFallbacks(dock))
        {
            Snapshot.StillTrusted(What);
            return null;
        }

        if (deadline.Expired) throw Failure.TimedOut(What);
        var menuBarLost = false;
        switch (ReadMenuBarExtras(app, deadline, out var extras))
        {
            case OwnBar.Items when extras!.TimedOut:
                throw Failure.TimedOut(What);
            case OwnBar.Items when extras!.Items.Count > 0:
                return new StatusBar(extras.Items, null, false, extras.Lost);
            case OwnBar.Items:
                menuBarLost = extras!.Lost;
                break;
            case OwnBar.Gone:
                Snapshot.StillTrusted(What);
                return null;
        }

        if (!UsesMenuBarAgent(Launch.BundleId(pid)))
        {
            if (menuBarLost) throw Unresponsive("the app did not answer in time");
            Snapshot.StillTrusted(What);
            return null;
        }

        if (deadline.Expired) throw Failure.TimedOut(What);
        var (hostPid, scan) = HostedInMenuBarAgent(pid, deadline);
        if (scan.TimedOut) throw Failure.TimedOut(What);
        if (scan.Items.Count > 0) return new StatusBar(scan.Items, hostPid, true, scan.Lost || menuBarLost);
        if (scan.Lost) throw Unresponsive("MenuBarAgent did not answer in time");
        if (menuBarLost) throw Unresponsive("the app did not answer in time");
        Snapshot.StillTrusted(What);
        return null;
    }

    /// <summary>
    /// Translates an AX error on a bar attribute or its child list without re-checking Accessibility trust on every
    /// ordinary absence (<see cref="Ax.NoValue"/> / <see cref="Ax.AttributeUnsupported"/>): <see cref="Discover"/>
    /// checks the trust once on every exit with no items, while <see cref="Ax.ApiDisabled"/> fails immediately.
    /// </summary>
    private static OwnBar BarError(int error)
    {
        switch (error)
        {
            case Ax.InvalidElement:
                return OwnBar.Gone;
            case Ax.CannotComplete:
                throw Unresponsive("the app did not answer in time");
            case Ax.ApiDisabled:
                Snapshot.StillTrusted(What);
                return OwnBar.Absent;
            default:
                return OwnBar.Absent;
        }
    }

    /// <summary>Reads the raw children of the app's own <c>AXExtrasMenuBar</c> without querying any individual child's attributes.</summary>
    private static OwnBar ReadOwnExtras(Element app, Deadline deadline, out List<Element> items)
    {
        items = [];
        var error = app.Attribute("AXExtrasMenuBar", out var value);
        if (error != Ax.Success) return BarError(error);
        if (value.AsElement is not { } bar) return OwnBar.Absent;
        if (deadline.Expired) throw Failure.TimedOut(What);
        error = Children(bar, out items);
        return error == Ax.Success ? OwnBar.Items : BarError(error);
    }

    /// <summary>Reads <c>AXMenuExtra</c> items from the app's <c>AXMenuBar</c> within <paramref name="deadline"/>.</summary>
    private static OwnBar ReadMenuBarExtras(Element app, Deadline deadline, out Scan? scan)
    {
        scan = null;
        var error = app.Attribute("AXMenuBar", out var value);
        if (error != Ax.Success) return BarError(error);
        if (value.AsElement is not { } bar) return OwnBar.Absent;
        if (deadline.Expired) throw Failure.TimedOut(What);
        error = Children(bar, out var raw);
        if (error != Ax.Success) return BarError(error);
        scan = CollectMenuBarExtras(raw, deadline);
        return OwnBar.Items;
    }

    /// <summary>
    /// Whether fallback status-item discovery (<c>AXMenuBar</c> extras and <c>MenuBarAgent</c> hosted items) and
    /// <c>AXHostingView</c> unwrapping should run for an app. Regular Dock apps (<c>true</c>) own the main application
    /// menu bar and expose status items directly in <c>AXExtrasMenuBar</c>; skipping fallbacks and unwrapping avoids
    /// extra requests and never touches their regular Apple/File/Edit menus.
    /// </summary>
    private static bool SearchFallbacks(bool? inDock) => inDock != true;

    /// <summary>
    /// Whether <paramref name="bundleId"/> is a macOS system agent whose status items macOS 27+ hosts inside
    /// <c>com.apple.MenuBarAgent</c>'s <c>AXExtrasMenuBar</c>. Limiting the shared-host lookup to these agents keeps
    /// ordinary accessory/LSUIElement apps independent of <c>MenuBarAgent</c>'s latency or stalls.
    /// </summary>
    private static bool UsesMenuBarAgent(string? bundleId) => bundleId is "com.apple.controlcenter" or "com.apple.systemuiserver";

    /// <summary>
    /// Filters <c>AXMenuBar</c> children to only <c>AXMenuExtra</c> status items (unwrapping <c>AXHostingView</c>
    /// wrappers), stopping immediately once the deadline passes and recording a loss on per-child stalls instead of
    /// aborting.
    /// </summary>
    private static Scan CollectMenuBarExtras(List<Element> raw, Deadline deadline)
    {
        var items = new List<Element>();
        var lost = false;
        foreach (var child in raw)
        {
            if (deadline.Expired) return new Scan(items, true, lost);
            var error = RoleAndSubrole(child, out var role, out var subrole);
            if (error != Ax.Success)
            {
                lost |= error == Ax.CannotComplete;
                continue;
            }

            if (IsMenuExtra(role, subrole))
            {
                items.Add(child);
            }
            else if (IsHostingView(role, subrole))
            {
                if (deadline.Expired) return new Scan(items, true, lost);
                // A stall fails the list; anything else that fails it reads as no children, and adds nothing.
                var listError = Children(child, out var hosted);
                if (listError != Ax.Success)
                {
                    lost |= listError == Ax.CannotComplete;
                    continue;
                }

                foreach (var item in hosted)
                {
                    if (deadline.Expired) return new Scan(items, true, lost);
                    var itemError = RoleAndSubrole(item, out var itemRole, out var itemSubrole);
                    if (itemError != Ax.Success)
                    {
                        lost |= itemError == Ax.CannotComplete;
                        continue;
                    }

                    if (IsMenuExtra(itemRole, itemSubrole)) items.Add(item);
                }
            }
        }

        return new Scan(items, false, lost);
    }

    /// <summary>
    /// Filters <c>MenuBarAgent</c> bar children to those owned by the target process, stopping immediately once the
    /// deadline passes and recording a loss on per-child stalls instead of aborting.
    /// </summary>
    private static Scan CollectHostedItems(List<Element> raw, int ownerPid, int agentPid, Deadline deadline)
    {
        var items = new List<Element>();
        var lost = false;
        foreach (var child in raw)
        {
            if (deadline.Expired) return new Scan(items, true, lost);
            switch (HostedFor(child, ownerPid, agentPid, deadline))
            {
                case HostMatch.Owned:
                    items.Add(child);
                    break;
                case HostMatch.Stalled:
                    lost = true;
                    break;
                case HostMatch.TimedOut:
                    return new Scan(items, true, lost);
            }
        }

        return new Scan(items, false, lost);
    }

    /// <summary>Finds status items hosted for <paramref name="pid"/> inside <c>com.apple.MenuBarAgent</c>'s <c>AXExtrasMenuBar</c> (macOS 27+).</summary>
    private static (int? HostPid, Scan Scan) HostedInMenuBarAgent(int pid, Deadline deadline)
    {
        var timedOut = false;
        var lost = false;
        foreach (var agentPid in Launch.RunningCopies(MenuBarAgent))
        {
            if (agentPid == pid) continue;
            if (deadline.Expired)
            {
                timedOut = true;
                break;
            }

            var error = Element.Application(agentPid).Attribute("AXExtrasMenuBar", out var value);
            if (error != Ax.Success || value.AsElement is not { } bar)
            {
                if (error == Ax.CannotComplete) lost = true;
                else if (error == Ax.ApiDisabled) Snapshot.StillTrusted(What);
                continue;
            }

            if (deadline.Expired)
            {
                timedOut = true;
                break;
            }

            // A gone bar reads as no items here; only a stall says more.
            error = Children(bar, out var raw);
            if (error != Ax.Success)
            {
                lost |= error == Ax.CannotComplete;
                continue;
            }

            var scan = CollectHostedItems(raw, pid, agentPid, deadline);
            timedOut |= scan.TimedOut;
            lost |= scan.Lost;
            if (scan.Items.Count > 0) return (agentPid, new Scan(scan.Items, timedOut, lost));
            if (timedOut) break;
        }

        return (null, new Scan([], timedOut, lost));
    }

    /// <summary>
    /// Whether <paramref name="element"/> in <c>MenuBarAgent</c>'s <c>AXExtrasMenuBar</c> belongs to
    /// <paramref name="ownerPid"/>, determined by checking the element's own pid or walking <c>AXParent</c> up to its
    /// owning <c>AXApplication</c>. Stops immediately without querying <c>AXRole</c> once the element or any
    /// <c>AXParent</c> belongs to a third process (neither the agent nor the owner), so an unrelated hung app cannot
    /// stall or fail this read.
    /// </summary>
    private static HostMatch HostedFor(Element element, int ownerPid, int agentPid, Deadline deadline)
    {
        var current = element;
        var elementPid = current.Pid;
        if (elementPid == ownerPid) return HostMatch.Owned;
        if (elementPid is { } other && other != agentPid) return HostMatch.Other;
        for (var hop = 0; hop < MaxHostAncestors; hop++)
        {
            if (deadline.Expired) return HostMatch.TimedOut;
            var parentError = current.Attribute("AXParent", out var parentValue);
            if (parentError == Ax.CannotComplete) return HostMatch.Stalled;
            if (parentError != Ax.Success || parentValue.AsElement is not { } parent) return HostMatch.Other;
            var pid = parent.Pid;
            if (pid is { } owner && owner != agentPid && owner != ownerPid) return HostMatch.Other;
            if (deadline.Expired) return HostMatch.TimedOut;
            var roleError = parent.Attribute("AXRole", out var role);
            if (roleError == Ax.CannotComplete) return HostMatch.Stalled;
            if (roleError == Ax.Success && role.AsText == "AXApplication") return pid == ownerPid ? HostMatch.Owned : HostMatch.Other;
            current = parent;
        }

        return HostMatch.Other;
    }

    /// <summary>Retryable failure when the app or its menu bar host did not answer in time.</summary>
    private static Failure Unresponsive(string message) => Failure.Refused(Codes.AppUnresponsive, message).WithDetails(Failure.Retryable);
}
