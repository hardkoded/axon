using System.Text;
using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>
/// An app's menu bar, read through its accessibility tree, and one of its items pressed. The menus are read closed: a
/// Cocoa app lists every item of its main menu whether or not the menu is open, and presses one the same way, so
/// nothing opens on screen and the app may stay in the background.
/// </summary>
internal static class AppMenu
{
    /// <summary>How deep submenus are followed, past the menu bar: a cycle in a broken tree stops here, far below any app's nesting.</summary>
    private const int MaxDepth = 32;

    /// <summary>The modifier bits of <c>AXMenuItemCmdModifiers</c>. With none of them, the key goes with Command alone.</summary>
    private const long ModifierShift = 1;
    private const long ModifierOption = 1 << 1;
    private const long ModifierControl = 1 << 2;
    private const long ModifierNoCommand = 1 << 3;

    /// <summary>The bits above name keys the <c>press</c> grammar cannot (Fn, the globe key): such a key equivalent is left out.</summary>
    private const long ModifiersNamed = ModifierShift | ModifierOption | ModifierControl | ModifierNoCommand;

    private static readonly string[] FunctionKeys = ["F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12"];

    private static readonly string[] ItemAttributes =
        ["AXRole", "AXTitle", "AXEnabled", "AXMenuItemMarkChar", "AXMenuItemCmdChar", "AXMenuItemCmdGlyph", "AXMenuItemCmdModifiers"];

    /// <summary>One item of a menu, or of the menu bar.</summary>
    /// <param name="Title">The item's title.</param>
    /// <param name="Enabled">Whether the item can be chosen.</param>
    /// <param name="Checked">The item shows a mark: a check, a dot, or a dash.</param>
    /// <param name="Shortcut">Its key equivalent in the <c>press</c> grammar (<c>Shift+Meta+D</c>), when it has one this reader can name.</param>
    /// <param name="Submenu">The items of its submenu; absent for an item that runs something.</param>
    internal sealed record Item(string Title, bool Enabled, bool Checked, string? Shortcut, List<Item>? Submenu)
    {
        public void Write(Utf8JsonWriter writer)
        {
            writer.WriteStartObject();
            writer.WriteString("title"u8, Title);
            writer.WriteBoolean("enabled"u8, Enabled);
            writer.WriteBoolean("checked"u8, Checked);
            if (Shortcut is not null) writer.WriteString("shortcut"u8, Shortcut);
            if (Submenu is not null)
            {
                writer.WriteStartArray("submenu"u8);
                foreach (var item in Submenu) item.Write(writer);
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }
    }

    /// <summary>One item of one menu, as <c>menu.click</c> matches a path against it: no shortcut and no submenu read.</summary>
    internal readonly record struct LevelItem(string Title, bool Enabled, bool HasSubmenu)
    {
        public void Write(Utf8JsonWriter writer)
        {
            writer.WriteStartObject();
            writer.WriteString("title"u8, Title);
            writer.WriteBoolean("enabled"u8, Enabled);
            writer.WriteBoolean("hasSubmenu"u8, HasSubmenu);
            writer.WriteEndObject();
        }
    }

    /// <summary>The key a menu shows as a glyph rather than a character (<c>AXMenuItemCmdGlyph</c>), by its name in the <c>press</c> grammar.</summary>
    private static string? GlyphKey(long glyph) => glyph switch
    {
        0x02 => "Tab",
        0x04 => "Enter",
        0x09 => "Space",
        0x0A => "Delete",
        0x0B => "Enter",
        0x17 => "Backspace",
        0x1B => "Escape",
        0x62 => "PageUp",
        0x64 => "ArrowLeft",
        0x65 => "ArrowRight",
        0x66 => "Home",
        0x68 => "ArrowUp",
        0x69 => "End",
        0x6A => "ArrowDown",
        0x6B => "PageDown",
        >= 0x6F and <= 0x7A => FunctionKey(glyph - 0x6F + 1),
        _ => null,
    };

    private static string? FunctionKey(long number) => number >= 1 && number <= FunctionKeys.Length ? FunctionKeys[number - 1] : null;

    /// <summary>
    /// The key a menu names by a character from Unicode's private range for function keys
    /// (<c>NSUpArrowFunctionKey</c> and the rest), or by a control character. A printed character is named only when a
    /// native press can press it: a letter, a digit, or unshifted US punctuation. Shifted punctuation (<c>?</c>,
    /// <c>!</c>) is left out, as is <c>+</c>, the grammar's separator.
    /// </summary>
    private static string? CharacterKey(Rune character) => character.Value switch
    {
        0xF700 => "ArrowUp",
        0xF701 => "ArrowDown",
        0xF702 => "ArrowLeft",
        0xF703 => "ArrowRight",
        >= 0xF704 and <= 0xF70F => FunctionKey(character.Value - 0xF704 + 1),
        0xF728 => "Delete",
        0xF729 => "Home",
        0xF72B => "End",
        0xF72C => "PageUp",
        0xF72D => "PageDown",
        0x08 or 0x7F => "Backspace",
        0x09 => "Tab",
        0x0D or 0x03 => "Enter",
        0x1B => "Escape",
        0x20 => "Space",
        _ when character.IsAscii && (char.IsAsciiLetterOrDigit((char)character.Value) || ",./;'[]\\-=`".Contains((char)character.Value)) => character.ToString(),
        _ => null,
    };

    /// <summary>
    /// The current keyboard layout's key tables, read once per menu read: a native press of a shortcut with Command,
    /// Control, or Alt needs the key that types its character on this layout (<see cref="Input.ParseCombo"/>), in the
    /// Command layer when Command is held. A table that cannot be read has no keys, as the press then refuses.
    /// </summary>
    private sealed class Keys
    {
        private readonly List<(ushort Code, char Character)>? command = Layout.Characters(Layer.Command);
        private readonly List<(ushort Code, char Character)>? plain = Layout.Characters(Layer.Plain);

        public bool Has(char character, bool withCommand) =>
            (withCommand ? command : plain) is { } table && Layout.CodeFor(char.ToLowerInvariant(character), table) is not null;
    }

    /// <summary>
    /// A key equivalent in the <c>press</c> grammar: Control, Alt, Shift, and Meta, in the order macOS shows them,
    /// then the key. <paramref name="keys"/> says whether this Mac's layout has a key for a character with Command
    /// held or not; a shortcut whose character has none (<c>Control+2</c> on AZERTY, where the digits need Shift) is
    /// left out.
    /// </summary>
    private static string? Shortcut(string? character, long? glyph, long modifiers, Keys keys)
    {
        if ((modifiers & ~ModifiersNamed) != 0) return null;
        var command = (modifiers & ModifierNoCommand) == 0;
        string key;
        if (!string.IsNullOrEmpty(character))
        {
            var runes = character.EnumerateRunes();
            runes.MoveNext();
            var first = runes.Current;
            if (runes.MoveNext()) return null;
            if (CharacterKey(first) is not { } named) return null;
            var printed = named.Length == 1 && first.Value is > 0x20 and < 0x7F;
            if (printed && (command || (modifiers & (ModifierControl | ModifierOption)) != 0) && !keys.Has((char)first.Value, command)) return null;
            key = named;
        }
        else
        {
            if (glyph is not { } shown || GlyphKey(shown) is not { } named) return null;
            key = named;
        }

        var parts = new List<string>(5);
        if ((modifiers & ModifierControl) != 0) parts.Add("Control");
        if ((modifiers & ModifierOption) != 0) parts.Add("Alt");
        if ((modifiers & ModifierShift) != 0) parts.Add("Shift");
        if (command) parts.Add("Meta");
        // A menu shows a letter capitalized. With no Control, Alt, or Meta, a native press of a capital adds Shift, so
        // a key equivalent of the letter alone is named in lower case.
        if (key.Length == 1 && parts.TrueForAll(static part => part == "Shift")) key = key.ToLowerInvariant();
        parts.Add(key);
        return string.Join('+', parts);
    }

    /// <summary>The app's menu bar element. An app with none (an agent app, or one still starting) fails as <c>ELEMENT_NOT_FOUND</c>.</summary>
    private static Element MenuBar(int pid)
    {
        var error = Element.Application(pid).Attribute("AXMenuBar", out var value);
        if (error == Ax.Success && value.AsElement is { } element) return element;
        if (error is Ax.Success or Ax.NoValue or Ax.AttributeUnsupported) throw Failure.Refused(Codes.ElementNotFound, "the app has no menu bar");
        throw Actions.Unread(error, "read the app's menu bar");
    }

    /// <summary>
    /// The items of a menu bar, or of the menu an item opens: the menu bar's own children, or the items of an item's
    /// one <c>AXMenu</c> child. The menu bar leaves out its first menu, the system's Apple menu (Restart, Shut Down,
    /// Log Out), which belongs to no app. AppKit puts it first in every app's menu bar, so its place names it,
    /// whatever the title reads in the system's language; <c>Actions.Menus.cs</c> skips it the same way.
    /// </summary>
    private static ReadOnlySpan<Element> ItemsOf(Element element, bool menuBar)
    {
        var children = AllChildren(element);
        if (menuBar) return children.Length > 0 ? children.AsSpan(1) : [];
        return children.Length > 0 ? AllChildren(children[0]) : [];
    }

    /// <summary>Every child of a menu, however many it has.</summary>
    private static Element[] AllChildren(Element element)
    {
        var error = element.Count("AXChildren", out var count);
        if (error != Ax.Success) throw Actions.Unread(error, "read a menu");
        error = element.Elements("AXChildren", count, out var children);
        if (error != Ax.Success) throw Actions.Unread(error, "read a menu");
        return children;
    }

    /// <summary>One item's attributes.</summary>
    /// <param name="Title">The item's title.</param>
    /// <param name="Enabled">Whether the item can be chosen.</param>
    /// <param name="Checked">The item shows a mark.</param>
    /// <param name="Shortcut">Its key equivalent, when it was read and has a name.</param>
    /// <param name="HasSubmenu">Whether it opens a submenu: an item of the menu bar always does, a menu item when it has a child.</param>
    private sealed record ItemFacts(string Title, bool Enabled, bool Checked, string? Shortcut, bool HasSubmenu);

    /// <summary>A number as a whole one, cut toward zero and kept in range; no number at all is 0.</summary>
    private static long Whole(double number) =>
        double.IsNaN(number) ? 0 : number >= long.MaxValue ? long.MaxValue : number <= long.MinValue ? long.MinValue : (long)number;

    /// <summary>
    /// An item's facts, <c>null</c> for a separator: an item with no title. Its shortcut is read only with the
    /// layout's <paramref name="keys"/>, which a read that presses nothing skips.
    /// </summary>
    private static ItemFacts? Facts(Element element, bool inMenuBar, Keys? keys)
    {
        var error = element.Attributes(ItemAttributes, out var values);
        if (error != Ax.Success) throw Actions.Unread(error, "read a menu item");
        long? Number(int index) => values[index].Kind == AxKind.Number ? Whole(values[index].A) : null;
        var title = values[1].AsText ?? "";
        if (title.Length == 0) return null;
        // A leaf item has no children to count; any other failure is a read that did not complete.
        var hasSubmenu = inMenuBar;
        if (!hasSubmenu)
        {
            var counted = element.Count("AXChildren", out var count);
            hasSubmenu = counted switch
            {
                Ax.Success => count > 0,
                Ax.NoValue or Ax.AttributeUnsupported => false,
                _ => throw Actions.Unread(counted, "read a menu item"),
            };
        }

        return new ItemFacts(
            title,
            values[2].AsBool ?? true,
            !string.IsNullOrEmpty(values[3].AsText),
            keys is not null && !hasSubmenu ? Shortcut(values[4].AsText, Number(5), Number(6) ?? 0, keys) : null,
            hasSubmenu);
    }

    private static List<Item> ReadItems(Element element, bool menuBar, int depth, Keys keys, Deadline deadline)
    {
        var found = new List<Item>();
        foreach (var item in ItemsOf(element, menuBar))
        {
            if (deadline.Expired) throw Failure.TimedOut("read the menu bar");
            if (Facts(item, menuBar, keys) is not { } facts) continue;
            var submenu = facts.HasSubmenu && depth < MaxDepth ? ReadItems(item, false, depth + 1, keys, deadline) : null;
            found.Add(new Item(facts.Title, facts.Enabled, facts.Checked, facts.Shortcut, submenu));
        }

        return found;
    }

    /// <summary>
    /// Every item of the app's menu bar, with their submenus, from the menu named for the app on. Items macOS adds to
    /// an app's menus (in Edit and Window) are listed too, in the system's language. Items with no title (a separator,
    /// an icon-only item), hidden items, and the Apple menu are not.
    /// </summary>
    internal static List<Item> Read(int pid, Deadline deadline) =>
        OfLiveApp(pid, () => ReadItems(MenuBar(pid), true, 0, new Keys(), deadline));

    /// <summary>
    /// The outcome of a call on the app <paramref name="pid"/>, unless it failed with nothing sent and the app is
    /// gone: a read of a menu of an app that quit fails as a stall or a gone element, which the caller would read
    /// again until its time ran out.
    /// </summary>
    private static T OfLiveApp<T>(int pid, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Failure failure) when (!failure.Delivered && !Processes.Alive(pid))
        {
            throw Failure.Refused(Codes.AppNotFound, $"no process {pid} is running");
        }
    }

    /// <summary>
    /// The items of the menu <paramref name="path"/> opens, one exact title per level from the menu bar down (an empty
    /// path: the menu bar's own). Only the menus on the path are read, however large the others are. A title that is
    /// missing, that two items share, or whose item opens no submenu is refused.
    /// </summary>
    internal static List<LevelItem> Level(int pid, List<string> path, Deadline deadline) => OfLiveApp(pid, () => LevelOf(pid, path, deadline));

    /// <summary><see cref="Level"/>, without the check that a failure is not an app that quit.</summary>
    private static List<LevelItem> LevelOf(int pid, List<string> path, Deadline deadline)
    {
        var current = MenuBar(pid);
        var inMenuBar = true;
        var walked = new List<string>(path.Count);
        foreach (var title in path)
        {
            if (deadline.Expired) throw Failure.TimedOut("read a menu");
            walked.Add(title);
            if (Find(LevelItems(current, inMenuBar, deadline), title, walked) is not { } found)
            {
                throw Failure.Refused(Codes.ElementNotFound, $"the menu has no item {Quoted(walked)}");
            }

            if (!found.Facts.HasSubmenu) throw Failure.Refused(Codes.ElementNotFound, $"{Quoted(walked)} opens no submenu");
            current = found.Element;
            inMenuBar = false;
        }

        var items = new List<LevelItem>();
        foreach (var (_, facts) in LevelItems(current, inMenuBar, deadline)) items.Add(new LevelItem(facts.Title, facts.Enabled, facts.HasSubmenu));
        return items;
    }

    /// <summary>
    /// Presses the menu item <paramref name="path"/> names, one title per level from the menu bar down, each the one
    /// item with exactly that title. <paramref name="titles"/> holds, per level, the titles of every item the caller
    /// read there: the caller chose the path on that read (by a pattern, say), so a level that now reads otherwise is
    /// refused and the caller reads again. It must run something: an item that opens a submenu, a disabled one, or a
    /// title two items share is refused too, and nothing is pressed. The press runs the item's action as choosing it
    /// from the open menu does.
    /// </summary>
    internal static void Click(int pid, List<string> path, List<List<string>> titles, uint? inputId, Deadline deadline)
    {
        if (path.Count == 0) throw Failure.Refused(Codes.InvalidArgs, "name a menu item by its path from the menu bar");
        if (titles.Count != path.Count) throw Failure.Refused(Codes.InvalidArgs, "give the titles read at each level of the path");
        OfLiveApp(pid, () => Actions.Guarded(inputId, deadline, () =>
        {
            var current = MenuBar(pid);
            var inMenuBar = true;
            var walked = new List<string>(path.Count);
            for (var index = 0; index < path.Count; index++)
            {
                var title = path[index];
                walked.Add(title);
                var items = LevelItems(current, inMenuBar, deadline);
                if (!Same(items, titles[index]))
                {
                    var at = index == 0 ? "the menu bar" : Quoted(walked.GetRange(0, index));
                    throw Failure.Refused(Codes.ActionFailed, $"{at} changed since it was read");
                }

                if (Find(items, title, walked) is not { } found)
                {
                    throw Failure.Refused(Codes.ElementNotFound, $"the menu has no item {Quoted(walked)}");
                }

                var last = index == path.Count - 1;
                if (!last && !found.Facts.HasSubmenu) throw Failure.Refused(Codes.ElementNotFound, $"{Quoted(walked)} opens no submenu");
                if (last && found.Facts.HasSubmenu) throw Failure.Refused(Codes.ActionFailed, $"{Quoted(walked)} opens a submenu: name an item in it");
                if (last && !found.Facts.Enabled) throw Failure.Refused(Codes.ActionFailed, $"{Quoted(walked)} is disabled");
                current = found.Element;
                inMenuBar = false;
            }

            // An error answer cannot show the item did not run (it may have rebuilt the menu as it ran): `Perform`
            // reads the item again to tell, and reports an unclear answer as delivered, so the caller does not press
            // it twice.
            Actions.Perform(current, "AXPress", "press the menu item");
            return true;
        }));
    }

    /// <summary>Whether a menu's items read now carry exactly the titles the caller read, in order.</summary>
    private static bool Same(List<(Element Element, ItemFacts Facts)> items, List<string> read)
    {
        if (items.Count != read.Count) return false;
        for (var index = 0; index < items.Count; index++)
        {
            if (items[index].Facts.Title != read[index]) return false;
        }

        return true;
    }

    /// <summary>The items of one menu with their facts, separators left out, read until the deadline.</summary>
    private static List<(Element Element, ItemFacts Facts)> LevelItems(Element parent, bool menuBar, Deadline deadline)
    {
        var found = new List<(Element Element, ItemFacts Facts)>();
        foreach (var item in ItemsOf(parent, menuBar))
        {
            if (deadline.Expired) throw Failure.TimedOut("read a menu");
            if (Facts(item, menuBar, null) is { } facts) found.Add((item, facts));
        }

        return found;
    }

    /// <summary>
    /// The one item of a menu with exactly <paramref name="title"/>. Two such items are refused: pressing the first
    /// could run another command than the one the caller meant.
    /// </summary>
    private static (Element Element, ItemFacts Facts)? Find(List<(Element Element, ItemFacts Facts)> items, string title, List<string> walked)
    {
        (Element Element, ItemFacts Facts)? found = null;
        foreach (var item in items)
        {
            if (item.Facts.Title != title) continue;
            if (found is not null) throw Failure.Refused(Codes.ActionFailed, $"the menu has more than one item {Quoted(walked)}");
            found = item;
        }

        return found;
    }

    private static string Quoted(List<string> path)
    {
        var text = new StringBuilder();
        foreach (var title in path)
        {
            if (text.Length > 0) text.Append(" > ");
            text.Append('"').Append(title).Append('"');
        }

        return text.ToString();
    }
}
