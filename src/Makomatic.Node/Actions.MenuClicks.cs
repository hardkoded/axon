namespace Makomatic.Internal;

/// <summary>
/// What a click does to the menus on screen, and the waits for it: a menu a press opened, a pick from a status item's
/// menu, and the status item's own toggle.
/// </summary>
internal static partial class Actions
{
    /// <summary>How long a press on a menu button waits for a menu before trying <c>AXShowMenu</c> as a fallback, in milliseconds.</summary>
    private const double MenuFallbackWait = 500;

    /// <summary>
    /// Whether a menu opened by the action is visible now, either as a menu-layer window of <paramref name="pid"/> or as
    /// an <c>AXMenu</c> child of <paramref name="element"/> (which covers XPC open/save panel menus owned by another
    /// process).
    /// </summary>
    private static bool IsShown(int pid, Element? element, int before) =>
        Windows.OpenMenus(pid) > before || (element is not null && CurrentMenu(element, out var menu) == Ax.Success && menu is not null);

    /// <summary>Waits a moment for a menu an action opened to show, so the next read finds it; returns whether one showed.</summary>
    private static bool ShownWithin(int pid, Element? element, int before, double wait, Deadline deadline) =>
        Until(Deadline.Earlier(deadline, Deadline.In(wait)), () => IsShown(pid, element, before));

    /// <summary>
    /// Waits a moment for a menu an action opened to show, so the next read finds it; an action that opens none waits
    /// it out and is still done.
    /// </summary>
    private static bool Shown(int pid, Element? element, int before, Deadline deadline) => ShownWithin(pid, element, before, MenuShowWait, deadline);

    /// <summary>
    /// Waits a moment for what a press on an item of a status menu does to the menus on screen,
    /// <paramref name="before"/> of them: a pick closes every one, a moment after it lands, and an item with a submenu
    /// shows it. What comes next (a read, a press that opens the menu again) then does not find a menu still closing,
    /// or a submenu not shown yet. An item that changes neither waits it out and is still done.
    /// </summary>
    private static void Settled(int pid, int before, Deadline deadline) =>
        Until(Deadline.Earlier(deadline, Deadline.In(MenuShowWait)), () =>
        {
            var open = Windows.OpenMenus(pid);
            return open == 0 || open > before;
        });

    /// <summary>
    /// A click on a status item, as the pointer's: it opens the item's menu, and closes the menu when it is open. A
    /// press sent to an item whose menu is open leaves the menu on screen, so that menu is closed in its place, as a
    /// pop-up's is. An item with no menu (one that shows a popover, or acts by itself) takes the press and nothing is
    /// waited for.
    /// </summary>
    private static void ClickStatusItem(Element item, int pid, Deadline deadline)
    {
        var error = StatusItems.Menu(item, out var menu);
        if (error != Ax.Success) throw Unread(error, "click");
        if (menu is null)
        {
            Perform(item, "AXPress", "click");
            return;
        }

        error = StatusItems.Showing(menu, out var showing);
        if (error != Ax.Success) throw Unread(error, "click");
        if (!showing)
        {
            Perform(item, "AXPress", "click");
            Until(Deadline.Earlier(deadline, Deadline.In(MenuShowWait)), () => StatusItems.Showing(menu, out var now) == Ax.Success && now);
            return;
        }

        // The reads above wait on the app: an action that ran out of time or was cancelled meanwhile sends nothing.
        Go("click");
        var menuPid = menu.Pid ?? pid;
        if (CloseMenu(menuPid, menu)) return;
        throw Failure.Unconfirmed(Codes.ActionFailed, "the status item's menu stayed open");
    }
}
