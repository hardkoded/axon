namespace Makomatic.Internal;

/// <summary>
/// The app's status items: what it puts at the right of the menu bar (an <c>NSStatusItem</c>). Accessibility lists
/// them under the app's <c>AXExtrasMenuBar</c>, in no window: each item, the menu it has, and a popover it shows.
/// System agents such as Control Center and SystemUIServer have no <c>AXExtrasMenuBar</c> of their own: on earlier
/// macOS versions they expose <c>AXMenuExtra</c> items directly under <c>AXMenuBar</c>, and on macOS 27+
/// <c>com.apple.MenuBarAgent</c> hosts them in its <c>AXExtrasMenuBar</c> inside <c>AXHostingView</c> wrappers whose
/// ancestor <c>AXApplication</c> is the owning process. They are read as a snapshot of their own, a <c>menubar</c> of
/// one node per item, which <c>surface.ts</c> puts beside the window's.
/// </summary>
internal static partial class StatusItems
{
    /// <summary>The level of a status item in its snapshot: under the app, and under the <c>menubar</c> that holds the items.</summary>
    private const int ItemLevel = 3;

    private const string What = "the status items";

    private static readonly string[] RoleAndSubroleNames = ["AXRole", "AXSubrole"];

    /// <summary>Result of inspecting one status bar child to unwrap <c>AXHostingView</c> wrappers.</summary>
    private enum UnwrapKind
    {
        Items,
        Stalled,
        TimedOut,
    }

    /// <summary>
    /// Reads the app's status items; null for an app that shows none. A read the app did not answer in time fails, and
    /// can be made again: it is no proof the app shows none.
    /// </summary>
    internal static RawSnapshot? Take(SnapshotRequest request)
    {
        if (request.Deadline.Expired) return TimedOutSnapshot(request);
        StatusBar? discovered;
        try
        {
            discovered = Discover(request.Pid, request.Deadline);
        }
        catch (Failure failure) when (failure.Code == Codes.Timeout || (failure.Code == Codes.AppUnresponsive && request.Deadline.Expired))
        {
            return TimedOutSnapshot(request);
        }

        if (discovered is null) return null;
        if (request.Deadline.Expired) return TimedOutSnapshot(request);
        // A menu on screen is a window of the app (or its MenuBarAgent host) at the menu level: with none, every status
        // menu is closed, and no item's menu is asked where it is.
        var menusOpen = Windows.HasOpenMenu(request.Pid, discovered.HostPid);
        // Recheck after the window-server scan so the walk does not send `AXFocusedUIElement` past the deadline.
        if (request.Deadline.Expired) return TimedOutSnapshot(request);
        var walk = new Walk(request, Home.Items);
        // Which element holds the app's focus, as a window's walk asks: a stall leaves it unknown.
        var focusError = Element.Application(request.Pid).Attribute("AXFocusedUIElement", out var focus);
        walk.Focus(focusError == Ax.Success ? focus.AsElement : null, focusError == Ax.CannotComplete);
        // An item's own request asks for its children too when the walk goes below it, as the walk's own nodes do.
        var withChildren = ItemLevel < Math.Max(request.MaxDepth, 1);
        var nodes = new List<RawNode>();
        // Whether an item was left unread: a hole inside one item's menu cuts that item's children, not the menubar's.
        var cut = discovered.Lost;
        if (discovered.Lost) walk.Lose();
        foreach (var raw in discovered.Items)
        {
            // Each read of an item waits on the app, and adds to the node budget: past the deadline, or with the budget
            // spent by an earlier item's menu, the rest are left unread, and the read says so.
            if (walk.Spent())
            {
                cut = true;
                break;
            }

            if (!discovered.UnwrapHosts)
            {
                if (!ReadItem(raw, menusOpen, walk, nodes, withChildren)) cut = true;
                continue;
            }

            var kind = UnwrapItem(raw, walk, out var unwrapped);
            if (kind == UnwrapKind.Stalled)
            {
                walk.Lose();
                cut = true;
                continue;
            }

            var stop = kind == UnwrapKind.TimedOut;
            if (stop) cut = true;
            foreach (var item in unwrapped)
            {
                if (walk.Spent())
                {
                    cut = true;
                    stop = true;
                    break;
                }

                if (!ReadItem(item, menusOpen, walk, nodes, withChildren)) cut = true;
            }

            if (stop) break;
        }

        if (nodes.Count == 0 && !cut)
        {
            Snapshot.StillTrusted(What);
            return null;
        }

        // A menubar that lists only some of the items: one that looks unique may have a twin left unread, so it takes no
        // item's id, as a window's node whose children a hole or the deadline cut does.
        var menubar = new RawNode { Role = "menubar", Children = nodes, SubtreeTruncated = cut };
        var tree = new RawNode { Role = "application", Children = [menubar] };
        // The items of a long list out of view, when the request asks for them, as a window's read takes them last.
        walk.Fill(tree);
        // After every read, the late one too: a permission lost during it reads like elements that are not there.
        Snapshot.StillTrusted(What);
        return walk.Finish(tree, null, null);
    }

    /// <summary>
    /// Returns an empty, timed-out status-item snapshot without sending any further accessibility requests (including
    /// <c>AXFocusedUIElement</c>), so <c>observe()</c> preserves an already-read window while <c>locate()</c> fails
    /// with <c>OPERATION_TIMEOUT</c>.
    /// </summary>
    private static RawSnapshot TimedOutSnapshot(SnapshotRequest request)
    {
        Snapshot.StillTrusted(What);
        var walk = new Walk(request, Home.Items);
        walk.MarkTimedOut();
        var menubar = new RawNode { Role = "menubar", SubtreeTruncated = true };
        var tree = new RawNode { Role = "application", Children = [menubar] };
        return walk.Finish(tree, null, null);
    }

    /// <summary>
    /// Reads one status item and appends its node to <paramref name="nodes"/>. Returns false when the item stalled and
    /// left a hole in the menubar.
    /// </summary>
    private static bool ReadItem(Element item, bool menusOpen, Walk walk, List<RawNode> nodes, bool withChildren)
    {
        var holes = walk.Holes;
        bool? open;
        var error = ItemMenu(item, menusOpen, out var menu, out var showing);
        if (error != Ax.Success)
        {
            if (LeavesHole(error, item))
            {
                walk.Lose();
                return false;
            }

            return true;
        }

        if (menu is null)
        {
            open = null;
        }
        else if (showing)
        {
            open = true;
        }
        else
        {
            // A closed menu still lists every item it has, none of them on screen.
            walk.LeaveOut(menu);
            open = false;
        }

        if (walk.OutOfTime()) return false;
        // Nothing clips a status item: it sits in the menu bar, outside every window.
        if (walk.Node(new AxNode(item, withChildren), ItemLevel, false, null) is not { } node)
        {
            // An item that stalled is still there, unread; one that is gone leaves no hole.
            return walk.Holes == holes;
        }

        // At the depth limit an item's children are counted, not read: its closed menu is none of what was left unread.
        if (open == false && node.ChildrenCount is { } count) node.ChildrenCount = count - 1 > 0 ? count - 1 : null;
        if (open is { } shown) node.States.Add(shown ? "expanded" : "collapsed");
        // An item that shows only an image, and gives it no description, has its tooltip for a name, as on the web a
        // `title` names a control with no other name.
        if (node.Name is null)
        {
            node.Name = node.Hint;
            node.Hint = null;
        }

        nodes.Add(node);
        return true;
    }

    /// <summary>
    /// Unwraps an <c>AXHostingView</c> wrapper to its direct children (<c>AXMenuBarItem</c>), or returns the element
    /// itself. Stops before enumerating children once the walk is out of time, and reports a stall so the caller can
    /// record a hole without aborting readable siblings.
    /// </summary>
    private static UnwrapKind UnwrapItem(Element element, Walk walk, out List<Element> items)
    {
        items = [];
        var error = RoleAndSubrole(element, out var role, out var subrole);
        if (error == Ax.CannotComplete) return UnwrapKind.Stalled;
        if (error == Ax.InvalidElement) return UnwrapKind.Items;
        if (error == Ax.Success && IsHostingView(role, subrole))
        {
            if (walk.OutOfTime()) return UnwrapKind.TimedOut;
            var listError = Children(element, out var hosted);
            if (listError == Ax.CannotComplete) return UnwrapKind.Stalled;
            if (listError == Ax.Success) items = hosted;
            return UnwrapKind.Items;
        }

        items.Add(element);
        return UnwrapKind.Items;
    }

    /// <summary>
    /// Whether an element in <c>AXMenuBar</c> is a menu bar status item (<c>AXMenuExtra</c>) rather than a regular
    /// application menu (Apple, File, Edit, ...). Regular app menus leave <c>AXSubrole</c> unset.
    /// </summary>
    private static bool IsMenuExtra(string? axRole, string? subrole) => axRole == "AXMenuBarItem" && subrole == "AXMenuExtra";

    /// <summary>
    /// Whether an element in a status bar is a <c>MenuBarAgent</c> hosting wrapper (<c>AXGroup</c> with
    /// <c>AXHostingView</c>) whose direct children are the hosted status items (<c>AXMenuBarItem</c>).
    /// </summary>
    private static bool IsHostingView(string? axRole, string? subrole) => axRole == "AXGroup" && subrole == "AXHostingView";

    /// <summary>Reads an element's <c>AXRole</c> and <c>AXSubrole</c> in one request.</summary>
    private static int RoleAndSubrole(Element element, out string? role, out string? subrole)
    {
        role = null;
        subrole = null;
        var error = element.Attributes(RoleAndSubroleNames, out var values);
        if (error != Ax.Success) return error;
        role = values[0].AsText;
        subrole = values[1].AsText;
        return Ax.Success;
    }

    /// <summary>
    /// Whether a failed read of a status item's menu leaves a hole in the read. A menu the app did not answer about is
    /// not a closed one, and a menu gone while its item stays was swapped for another during the read: the item is
    /// still there, unread. Only an item that is gone itself leaves none, as the walk skips a gone element.
    /// </summary>
    private static bool LeavesHole(int error, Element item) => error == Ax.CannotComplete || !Gone(item);

    /// <summary>Whether a status item no longer answers, because it is gone.</summary>
    private static bool Gone(Element item) => item.Attribute("AXRole", out _) == Ax.InvalidElement;

    /// <summary>
    /// The menu a status item has, and whether it is open; none for an item with no menu, such as one that shows a
    /// popover. <paramref name="menusOpen"/> is whether the app has any menu on screen: with none, the menu is closed,
    /// unasked.
    /// </summary>
    private static int ItemMenu(Element item, bool menusOpen, out Element? menu, out bool open)
    {
        open = false;
        var error = Menu(item, out menu);
        if (error != Ax.Success || menu is null || !menusOpen) return error;
        return Showing(menu, out open);
    }

    /// <summary>The menu a status item has, open or closed; null for none. A stall fails as the AX error.</summary>
    internal static int Menu(Element item, out Element? menu)
    {
        menu = null;
        var error = Children(item, out var children);
        if (error != Ax.Success) return error;
        foreach (var child in children)
        {
            var roleError = child.Attribute("AXRole", out var role);
            if (roleError == Ax.Success)
            {
                if (role.AsText == "AXMenu")
                {
                    menu = child;
                    return Ax.Success;
                }
            }
            else if (roleError == Ax.CannotComplete)
            {
                // A child that did not say what it is may be the menu.
                return roleError;
            }
        }

        return Ax.Success;
    }

    /// <summary>
    /// Whether a status item's menu is on screen. The item always lists its menu, with every item in it: only one on
    /// screen has a place there. A stall, or an element gone meanwhile, fails as the AX error.
    /// </summary>
    internal static int Showing(Element menu, out bool showing)
    {
        showing = false;
        var error = menu.ReadFrame(out var frame);
        if (error != Ax.Success) return error;
        if (Placed(frame))
        {
            showing = true;
            return Ax.Success;
        }

        error = Children(menu, out var entries);
        if (error != Ax.Success) return error;
        // Every entry's frame is read before any is judged: one that stalls or is gone fails the answer.
        var placed = false;
        foreach (var entry in entries)
        {
            error = entry.ReadFrame(out var entryFrame);
            if (error != Ax.Success) return error;
            placed |= Placed(entryFrame);
        }

        showing = placed;
        return Ax.Success;
    }

    /// <summary>An element's children; a stall or a gone element fails as the AX error, anything else reads as none.</summary>
    private static int Children(Element element, out List<Element> children)
    {
        children = [];
        var error = element.Elements("AXChildren", Snapshot.MaxChildren, out var elements);
        if (error is Ax.CannotComplete or Ax.InvalidElement) return error;
        if (error == Ax.Success) children.AddRange(elements);
        return Ax.Success;
    }

    /// <summary>
    /// Whether a menu has a place on screen, from its frame or one of its items': a closed one reports no size for any
    /// of them, and an open one can report none for itself while its items have theirs.
    /// </summary>
    private static bool Placed(Rect? frame) => frame is { Width: > 0.0, Height: > 0.0 };
}
