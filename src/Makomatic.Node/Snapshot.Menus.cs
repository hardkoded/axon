namespace Makomatic.Internal;

/// <summary>Open popup menus macOS attaches outside their window's own tree, and which window each belongs to.</summary>
internal static partial class Snapshot
{
    /// <summary>Margin in points around a window within which an adjacent dropped popup menu still counts as anchored to it.</summary>
    private const double MenuAnchorMargin = 24.0;

    /// <summary>
    /// Whether a control opens its own menu when clicked, so <c>AXShowMenu</c> alone counts as a click and an open
    /// <c>AXMenu</c> child marks it expanded.
    /// </summary>
    internal static bool OpensMenuOnClick(string axRole) => Actions.IsMenuButton(axRole);

    /// <summary>Whether <paramref name="node"/> or any of its descendants is a <c>menu</c>.</summary>
    internal static bool HasMenu(RawNode node) => node.Role == "menu" || node.Children.Exists(HasMenu);

    /// <summary>Whether an <c>AXParent</c> role belongs to the app's menu bar or status bar rather than a window's popup menu.</summary>
    internal static bool IsMenuBarParentRole(string role) => role is "AXMenuBarItem" or "AXMenuBar" or "AXExtrasMenuBar";

    /// <summary>
    /// Whether <paramref name="menu"/> belongs to the menu bar or status bar, which the menu and status item reads own
    /// instead of a window's snapshot. Walks up <c>AXParent</c> so nested submenus are excluded too.
    /// </summary>
    private static bool IsMenuBarMenu(Element menu)
    {
        var cursor = menu.ElementOf("AXParent");
        for (var step = 0; step < 16 && cursor is { } current; step++)
        {
            if (current.Text("AXRole") is { } role)
            {
                if (IsMenuBarParentRole(role)) return true;
                if (role is "AXWindow" or "AXApplication") break;
            }

            cursor = current.ElementOf("AXParent");
        }

        return false;
    }

    /// <summary>
    /// The non-menu owning <c>AXWindow</c> server id of <paramref name="menu"/>, when macOS exposes one through
    /// <c>AXWindow</c>, <c>AXTopLevelUIElement</c>, or <c>AXParent</c>.
    /// </summary>
    private static uint? ExplicitMenuOwner(Element menu, List<uint> menuIds)
    {
        foreach (var attribute in (ReadOnlySpan<string>)["AXWindow", "AXTopLevelUIElement"])
        {
            if (menu.ElementOf(attribute)?.WindowId is { } owner && !menuIds.Contains(owner)) return owner;
        }

        var cursor = menu.ElementOf("AXParent");
        for (var step = 0; step < 16 && cursor is { } current; step++)
        {
            if (current.Text("AXRole") == "AXWindow" && current.WindowId is { } owner && !menuIds.Contains(owner)) return owner;
            cursor = current.ElementOf("AXParent");
        }

        return null;
    }

    /// <summary>The app's active regular window id (<c>AXFocusedWindow</c>, else <c>AXMainWindow</c>), ignoring menu-layer windows.</summary>
    private static uint? ActiveRegularWindowId(Element app, List<uint> menuIds)
    {
        foreach (var attribute in (ReadOnlySpan<string>)["AXFocusedWindow", "AXMainWindow"])
        {
            if (app.ElementOf(attribute)?.WindowId is { } id && !menuIds.Contains(id)) return id;
        }

        return null;
    }

    /// <summary>The screen bounds of an open <c>AXMenu</c>, falling back to its menu-layer window's bounds or its first placed item.</summary>
    private static Rect? MenuBounds(Element menu, Rect? fallback)
    {
        static bool HasArea(Rect? rect) => rect is { Width: > 0, Height: > 0 };
        var own = menu.Frame;
        if (HasArea(own)) return own;
        if (HasArea(fallback)) return fallback;
        if (menu.Elements("AXChildren", 4, out var children) != Ax.Success) return null;
        foreach (var child in children)
        {
            var frame = child.Frame;
            if (HasArea(frame)) return frame;
        }

        return null;
    }

    /// <summary>Intersection area of two rectangles, or 0 when disjoint.</summary>
    private static double IntersectionArea(Rect a, Rect b)
    {
        var overlap = Intersect(a, b);
        return overlap.Width * overlap.Height;
    }

    private static Rect Expand(Rect rect, double margin) => new(rect.X - margin, rect.Y - margin, rect.Width + margin * 2, rect.Height + margin * 2);

    /// <summary>Whether a detached popup menu belongs to <paramref name="target"/> rather than another window of the same process.</summary>
    internal static bool DetachedMenuBelongsToWindow(
        uint target, uint? explicitOwner, uint? actionOwner, uint? activeOwner, Rect? bounds, IReadOnlyList<(uint Id, Rect Bounds)> regular)
    {
        if (explicitOwner is { } stated) return stated == target;
        if (bounds is { } menu)
        {
            // Keep every window that intersects or borders the popup, so an active owning window whose popup spills into
            // a neighboring window is never discarded in favor of the neighbor.
            var nearby = new List<uint>();
            foreach (var (id, frame) in regular)
            {
                if (IntersectionArea(menu, Expand(frame, MenuAnchorMargin)) > 0) nearby.Add(id);
            }

            // When only one window is near the popup, geometry alone establishes ownership, and an earlier click or key
            // press in a disjoint window must not override it.
            if (nearby.Count == 1) return nearby[0] == target;
            if (nearby.Count > 1)
            {
                if (actionOwner is { } action && nearby.Contains(action)) return action == target;
                if (activeOwner is { } active && nearby.Contains(active)) return active == target;
                // Ambiguous overlapping or adjacent windows with no explicit, action, or active owner: leave unresolved.
                return false;
            }
        }

        if (actionOwner is { } acted) return acted == target;
        if (activeOwner is { } front) return front == target;
        return regular.Count == 1 && regular[0].Id == target;
    }

    /// <summary>Walks up <c>AXParent</c> from an element returned by AX hit-testing to find an enclosing <c>AXMenu</c>.</summary>
    private static Element? EnclosingMenu(Element element)
    {
        Element? cursor = element;
        for (var step = 0; step < 8 && cursor is { } current; step++)
        {
            if (current.Text("AXRole") == "AXMenu") return current;
            cursor = current.ElementOf("AXParent");
        }

        return null;
    }

    /// <summary>
    /// The detached open popup menus found for a window: <see cref="Stalled"/> when a candidate did not answer and
    /// stayed unread, <see cref="TimedOut"/> when the deadline passed before every read was done.
    /// </summary>
    private sealed record DetachedMenus(List<(Element Menu, Element? Control)> Menus, bool Stalled, bool TimedOut);

    /// <summary>Whether any candidate that stalled during discovery remained absent from the menus read by its end.</summary>
    internal static bool HasUnreadStalled<T>(IReadOnlyList<T> stalled, IReadOnlyList<T> found) => stalled.Any(candidate => !found.Contains(candidate));

    /// <summary>
    /// Open popup <c>AXMenu</c> elements owned by <paramref name="pid"/> that belong to <paramref name="window"/> and that
    /// macOS attached outside the window's own <c>AXChildren</c>, each with the driver-recorded originating control when
    /// known. Stops between AX reads once <paramref name="deadline"/> expires.
    /// </summary>
    private static DetachedMenus DetachedOpenMenus(
        int pid, uint target, Element window, Rect? windowBounds, Element? focused,
        List<Windows.MenuWindow> menuWindows, List<(uint Id, Rect Bounds)> regular, Deadline deadline)
    {
        if (deadline.Expired) return new([], false, true);
        var app = Element.Application(pid);
        var menuIds = menuWindows.ConvertAll(menu => menu.Id);
        var menuOwners = Windows.ResolveMenuOwners(pid, menuIds);
        var activeOwner = ActiveRegularWindowId(app, menuIds);
        var allRegular = new List<(uint Id, Rect Bounds)>(regular);
        if (windowBounds is { } own && !allRegular.Exists(entry => entry.Id == target)) allRegular.Add((target, own));

        var found = new List<(Element Menu, Rect? Bounds, Element? Control)>();
        var stalledCandidates = new List<Element>();
        var timedOut = false;

        // Whether the deadline passed, noted so the caller knows the discovery was cut short.
        bool Expired() => timedOut |= deadline.Expired;

        void Consider(Element candidate, uint? hintMenuId, Rect? hintBounds)
        {
            if (Expired()) return;
            if (found.Exists(entry => entry.Menu.Equals(candidate)) || IsMenuBarMenu(candidate)) return;
            var error = StatusItems.Showing(candidate, out var showing);
            if (error == Ax.CannotComplete) stalledCandidates.Add(candidate);
            if (error != Ax.Success || !showing || Expired()) return;
            var explicitOwner = ExplicitMenuOwner(candidate, menuIds);
            var bounds = MenuBounds(candidate, hintBounds);
            (uint Window, Element? Control)? record = null;
            if (hintMenuId is { } hint && menuOwners.TryGetValue(hint, out var hinted)) record = hinted;
            if (record is null && bounds is { } placed)
            {
                foreach (var menu in menuWindows)
                {
                    if (menu.Bounds is not { } frame || IntersectionArea(placed, frame) <= 0) continue;
                    if (menuOwners.TryGetValue(menu.Id, out var overlapped)) record = overlapped;
                    break;
                }
            }

            if (record is null && menuWindows.Count == 1 && menuOwners.TryGetValue(menuWindows[0].Id, out var sole)) record = sole;
            if (DetachedMenuBelongsToWindow(target, explicitOwner, record?.Window, activeOwner, bounds, allRegular))
            {
                found.Add((candidate, bounds, record?.Control));
            }
        }

        if (!timedOut && app.Elements("AXChildren", 64, out var appChildren) == Ax.Success)
        {
            foreach (var child in appChildren)
            {
                if (Expired()) break;
                if (child.Text("AXRole") == "AXMenu") Consider(child, null, null);
            }
        }

        if (!timedOut && focused is not null)
        {
            Element? cursor = focused;
            for (var step = 0; step < 16; step++)
            {
                if (Expired() || cursor is not { } current) break;
                if (current.Text("AXRole") == "AXMenu")
                {
                    Consider(current, null, null);
                    break;
                }

                cursor = current.ElementOf("AXParent");
            }
        }

        if (!timedOut && menuWindows.Count > 0)
        {
            List<(Element Element, uint? Id)> appWindows;
            try
            {
                appWindows = Windows.AxWindows(app);
            }
            catch (Failure)
            {
                appWindows = [];
            }

            foreach (var (candidate, id) in appWindows)
            {
                if (Expired()) break;
                if (candidate.Equals(window)) continue;
                var index = menuWindows.FindIndex(menu => menu.Id == id);
                if (index < 0) continue;
                var menuWindow = menuWindows[index];
                if (candidate.Text("AXRole") == "AXMenu")
                {
                    Consider(candidate, menuWindow.Id, menuWindow.Bounds);
                    continue;
                }

                if (candidate.Elements("AXChildren", 16, out var children) == Ax.Success)
                {
                    foreach (var child in children)
                    {
                        if (Expired()) break;
                        if (child.Text("AXRole") == "AXMenu") Consider(child, menuWindow.Id, menuWindow.Bounds);
                    }
                }

                if (timedOut) break;
            }
        }

        // A standalone NSMenu.popUp(positioning:at:in:nil) opens a layer-101 window whose AXMenu is absent from AXWindows
        // and the application's AXChildren, but reachable by application-scoped AX hit-testing inside its bounds.
        if (!timedOut)
        {
            foreach (var menuWindow in menuWindows)
            {
                if (Expired()) break;
                if (menuWindow.Bounds is not { Width: > 0, Height: > 0 } bounds) continue;
                if (found.Exists(entry => entry.Bounds is { } seen && IntersectionArea(seen, bounds) > 0)) continue;
                var centerX = bounds.X + bounds.Width * 0.5;
                foreach (var fraction in (ReadOnlySpan<double>)[0.25, 0.5, 0.75])
                {
                    if (Expired()) break;
                    if (app.ElementAt(centerX, bounds.Y + bounds.Height * fraction, out var hit) == Ax.Success
                        && hit is not null && EnclosingMenu(hit) is { } menu)
                    {
                        Consider(menu, menuWindow.Id, bounds);
                        break;
                    }
                }

                if (timedOut) break;
            }
        }

        var stalled = HasUnreadStalled(stalledCandidates, found.ConvertAll(entry => entry.Menu));
        return new(found.ConvertAll(entry => (entry.Menu, entry.Control)), stalled, Expired());
    }

    /// <summary>The detached popup menus of window <paramref name="id"/>, read with the window found and its focus asked.</summary>
    private static DetachedMenus? OpenMenusOf(int pid, uint id, Deadline deadline)
    {
        var (menuWindows, regular) = Windows.MenuWindowsAndRegular(pid);
        if (menuWindows.Count == 0) return null;
        Element window;
        try
        {
            window = Windows.Find(pid, id);
        }
        catch (Failure)
        {
            return null;
        }

        var focused = Element.Application(pid).ElementOf("AXFocusedUIElement");
        return DetachedOpenMenus(pid, id, window, window.Frame, focused, menuWindows, regular, deadline);
    }

    /// <summary>The first detached on-screen popup <c>AXMenu</c> owned by window <paramref name="id"/> of <paramref name="pid"/>, if any.</summary>
    internal static Element? OpenPopupMenu(int pid, uint id, Deadline deadline) =>
        OpenMenusOf(pid, id, deadline) is { Menus: [var first, ..] } ? first.Menu : null;

    /// <summary>The already-open detached popup <c>AXMenu</c> opened by <paramref name="control"/> in window <paramref name="id"/>, if any.</summary>
    internal static Element? OpenPopupMenuForControl(int pid, uint id, Element control, Deadline deadline)
    {
        if (OpenMenusOf(pid, id, deadline) is not { } open) return null;
        foreach (var (menu, origin) in open.Menus)
        {
            if (origin is not null && origin.Equals(control)) return menu;
        }

        return null;
    }

    /// <summary>Appends the window's detached popup menus to its tree, and notes which controls opened them.</summary>
    private static void AppendDetachedMenus(
        Walk walk, SnapshotRequest request, uint id, Element window, Rect? bounds, RawNode tree, List<Element> expandedOrigins)
    {
        var (menuWindows, regular) = Windows.MenuWindowsAndRegular(request.Pid);
        if (menuWindows.Count == 0) return;
        var discovered = DetachedOpenMenus(request.Pid, id, window, bounds, walk.Focused, menuWindows, regular, request.Deadline);
        walk.RecordDetachedDiscovery(discovered.Stalled, discovered.TimedOut, tree);
        foreach (var (menu, origin) in discovered.Menus)
        {
            if (walk.Spent())
            {
                tree.SubtreeTruncated = true;
                break;
            }

            if (walk.Node(new AxNode(menu, request.MaxDepth > 2), 2, false, null) is not { } node) continue;
            if (origin is not null) expandedOrigins.Add(origin);
            tree.Children.Add(node);
        }
    }

    /// <summary>
    /// Marks the node <paramref name="reference"/> names as <c>expanded</c> when it is a <c>menubutton</c> or
    /// <c>combobox</c> not already so, as an inline <c>AXMenu</c> child would, for detached popup menus appended to the
    /// window root.
    /// </summary>
    internal static bool MarkExpandedByRef(RawNode node, string reference)
    {
        if (node.RefId == reference)
        {
            if (node.Role is "menubutton" or "combobox" && !node.States.Contains("expanded")) node.States.Add("expanded");
            return true;
        }

        return node.Children.Exists(child => MarkExpandedByRef(child, reference));
    }
}
