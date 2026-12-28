using System.Text;

namespace Makomatic.Internal;

/// <summary>
/// The menu bar item a key shortcut stands for. An app in the background has no key window, so AppKit disables the
/// menu items that act on a window's content (Bold, Close, Save) and their shortcuts do nothing. A key sent to the
/// process still arrives, so without this check such a press succeeds and changes nothing.
/// </summary>
internal static partial class Actions
{
    /// <summary>
    /// A menu item's key equivalent bit that says Command is not held (<c>kAXMenuItemModifierNoCommand</c>); the
    /// others are <see cref="Input.MenuShift"/>, <see cref="Input.MenuOption"/>, and <see cref="Input.MenuControl"/>.
    /// </summary>
    private const long NoCommand = 8;

    /// <summary>How deep the walk goes below a menu bar item: Format › Font › Bold is two levels below Format.</summary>
    private const int MenuDepth = 3;

    /// <summary>At most this many menus in the bar, and items in one menu, are read.</summary>
    private const int MenuCount = 32;
    private const int MenuItems = 200;

    private static readonly string[] MenuItemAttributes = ["AXTitle", "AXMenuItemCmdChar", "AXMenuItemCmdModifiers", "AXEnabled"];

    /// <summary>
    /// A menu item found for a shortcut: its titles from the menu bar down, whether it was enabled when read, and its
    /// element, to read that again.
    /// </summary>
    private sealed record MenuItem(List<string> Path, bool Enabled, Element Element);

    /// <summary>How a walk of one menu ended.</summary>
    private enum MenuWalk
    {
        /// <summary>An enabled item lists the shortcut (<see cref="MenuSearch.Found"/>).</summary>
        Enabled,

        /// <summary>A read failed or the deadline passed: what was found so far proves nothing.</summary>
        Unread,

        /// <summary>The menu was read whole, or as deep and as far as the walk goes.</summary>
        Done,
    }

    /// <summary>
    /// Whether an item's key equivalent (the character and modifier bits accessibility reads) is Command with
    /// <paramref name="character"/> and the <paramref name="modifiers"/> bits, the character compared without case (a
    /// menu lists <c>B</c> for Command-B).
    /// </summary>
    private static bool MatchesShortcut(string? listed, long listedModifiers, char character, long modifiers)
    {
        if (listed is null) return false;
        var runes = listed.EnumerateRunes();
        if (!runes.MoveNext()) return false;
        var first = runes.Current;
        if (runes.MoveNext()) return false;
        return (listedModifiers & NoCommand) == 0
            && Rune.ToLowerInvariant(first) == Rune.ToLowerInvariant(new Rune(character))
            && listedModifiers == modifiers;
    }

    /// <summary>
    /// Finds the item of <paramref name="pid"/>'s menu bar whose shortcut is Command with
    /// <paramref name="character"/> and the <paramref name="modifiers"/> bits: the first enabled one, else the first
    /// disabled one, since AppKit passes a key over a disabled item to the next item that lists it. <c>null</c> when
    /// no item lists it, the app has no menu bar, a read fails, the menu bar holds more than the walk reads, or
    /// <paramref name="deadline"/> passes first: the key is then sent as before, since this check only explains a key
    /// that would do nothing.
    /// </summary>
    private static MenuItem? FindMenuItem(int pid, char character, long modifiers, Deadline deadline)
    {
        var search = new MenuSearch(character, modifiers, deadline);
        var app = Element.Application(pid);
        if (search.Open(app) != Ax.Success) return null;
        var barError = app.Attribute("AXMenuBar", out var barValue);
        app.SetTimeout(0);
        if (barError != Ax.Success || barValue.AsElement is not { } bar) return null;
        if (search.Open(bar) != Ax.Success) return null;
        var topsError = bar.Elements("AXChildren", MenuCount, out var tops);
        bar.SetTimeout(0);
        if (topsError != Ax.Success) return null;
        search.Partial |= tops.Length == MenuCount;
        // The first item is the Apple menu, which lists no shortcut of the app's.
        for (var index = 1; index < tops.Length; index++)
        {
            var top = tops[index];
            string? title = null;
            if (search.Open(top) == Ax.Success)
            {
                title = top.Text("AXTitle");
                top.SetTimeout(0);
            }

            var path = new List<string> { title ?? "" };
            switch (search.Walk(top, path, MenuDepth))
            {
                case MenuWalk.Enabled:
                    return search.Found;
                case MenuWalk.Unread:
                    return null;
            }
        }

        // A disabled item proves the key does nothing only if no enabled one could be in what the walk did not read.
        return search.Partial ? null : search.Disabled;
    }

    /// <summary>A walk of the menu bar for one shortcut, holding the first disabled item that lists it.</summary>
    private sealed class MenuSearch(char character, long modifiers, Deadline deadline)
    {
        /// <summary>The first disabled item that lists the shortcut.</summary>
        public MenuItem? Disabled;

        /// <summary>The enabled item that lists the shortcut, once a walk ended with <see cref="MenuWalk.Enabled"/>.</summary>
        public MenuItem? Found;

        /// <summary>The walk stopped at <see cref="MenuDepth"/>, <see cref="MenuCount"/>, or <see cref="MenuItems"/> with more to read.</summary>
        public bool Partial;

        /// <summary>
        /// Gives <paramref name="element"/> the time left for one read, which the caller makes next and then ends with
        /// <c>SetTimeout(0)</c>: an app that answers slowly cannot hold the walk past its deadline, which counts as an
        /// app that did not answer (<see cref="Ax.CannotComplete"/>).
        /// </summary>
        public int Open(Element element)
        {
            var left = deadline.Left;
            if (left <= TimeSpan.Zero) return Ax.CannotComplete;
            element.SetTimeout((float)left.TotalSeconds);
            return Ax.Success;
        }

        /// <summary>
        /// What a menu or an item holds, at most <paramref name="max"/> elements. An item with no submenu and an empty
        /// menu (TextEdit's File › Import From Device with no device near) answer <see cref="Ax.IllegalArgument"/>,
        /// since the read asks for elements from index 0: they hold nothing. <c>null</c> for any other error, such as
        /// an app that did not answer or an element that went away: what it holds is unknown.
        /// </summary>
        private Element[]? Children(Element element, int max)
        {
            if (Open(element) != Ax.Success) return null;
            var error = element.Elements("AXChildren", max, out var children);
            element.SetTimeout(0);
            return error switch
            {
                Ax.Success => children,
                Ax.IllegalArgument or Ax.NoValue or Ax.AttributeUnsupported => [],
                _ => null,
            };
        }

        /// <summary>Looks through the menu <paramref name="parent"/> opens, and the submenus below it down to <paramref name="depth"/> levels.</summary>
        public MenuWalk Walk(Element parent, List<string> path, int depth)
        {
            if (Children(parent, 1) is not { } menus) return MenuWalk.Unread;
            if (menus.Length == 0) return MenuWalk.Done;
            if (depth == 0)
            {
                Partial = true;
                return MenuWalk.Done;
            }

            if (Children(menus[0], MenuItems) is not { } items) return MenuWalk.Unread;
            Partial |= items.Length == MenuItems;
            foreach (var item in items)
            {
                if (Open(item) != Ax.Success) return MenuWalk.Unread;
                var error = item.Attributes(MenuItemAttributes, out var values);
                item.SetTimeout(0);
                if (error != Ax.Success) return MenuWalk.Unread;
                var title = values[0].AsText ?? "";
                var listedModifiers = values[2].Kind == AxKind.Number ? Whole(values[2].A) : 0;
                path.Add(title);
                if (MatchesShortcut(values[1].AsText, listedModifiers, character, modifiers))
                {
                    var enabled = values[3].AsBool != false;
                    var found = new MenuItem([.. path], enabled, item);
                    if (enabled)
                    {
                        Found = found;
                        return MenuWalk.Enabled;
                    }

                    Disabled ??= found;
                }

                var ended = Walk(item, path, depth - 1);
                if (ended != MenuWalk.Done) return ended;
                path.RemoveAt(path.Count - 1);
            }

            return MenuWalk.Done;
        }

        /// <summary>A number as a whole one, cut toward zero and kept in range; no number at all is 0.</summary>
        private static long Whole(double number) =>
            double.IsNaN(number) ? 0 : number >= long.MaxValue ? long.MaxValue : number <= long.MinValue ? long.MinValue : (long)number;
    }
}
