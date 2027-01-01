using System.Runtime.InteropServices;

namespace Makomatic.Internal;

/// <summary>The actions an element lists that a snapshot reads.</summary>
[Flags]
internal enum Acts
{
    None = 0,
    Press = 1 << 0,
    Open = 1 << 1,
    Confirm = 1 << 2,
    ShowMenu = 1 << 3,
    ScrollToVisible = 1 << 4,
    ScrollDownByPage = 1 << 5,
    ScrollUpByPage = 1 << 6,
    ScrollLeftByPage = 1 << 7,
    ScrollRightByPage = 1 << 8,
    Increment = 1 << 9,
    Decrement = 1 << 10,
}

/// <summary>The attributes a snapshot asks whether it can set.</summary>
internal enum Sets
{
    Selected,
    Value,
    Focused,
    SelectedText,
    Expanded,
    Disclosing,
}

/// <summary>What a node's attributes say, read in one request.</summary>
internal sealed class NodeRead
{
    /// <summary>The AX error of the whole read; the fields below are unset when it failed.</summary>
    public int Error;
    public string Role = "unknown";
    public string AxRole = "";
    public string? Subrole;
    public string? Title;
    public string? Description;
    public AxValue Value;
    public string? Identifier;
    public bool? Enabled;
    public bool? Focused;
    public bool? Selected;
    public bool? Expanded;
    public bool? Disclosing;
    public Rect? Bounds;
    public string? Placeholder;
    public string? Help;
    public Element? TitleElement;

    /// <summary>A vertical scroll bar, listed as an attribute.</summary>
    public bool VerticalBar;

    /// <summary>A horizontal scroll bar, listed as an attribute.</summary>
    public bool HorizontalBar;
    public uint? HeadingLevel;

    /// <summary>Whether the same request asked for the children too.</summary>
    public bool ChildrenAsked;
    public int ChildrenError;
    public Element[]? Children;

    public bool Secure => Roles.IsSecureField(AxRole, Subrole);

    /// <summary>What an unread window stands in as.</summary>
    public static NodeRead BareWindow() => new() { Role = "window", AxRole = "AXWindow" };
}

/// <summary>The actions a control takes, in the raw vocabulary, the axes it scrolls along, and how many reads behind them stalled.</summary>
internal sealed record ActionsRead(string[] Actions, string[] Axes, int Lost);

/// <summary>The children of an element, at most the node budget, how many it has, and how many reads behind them stalled.</summary>
internal sealed record ChildrenRead(AxNode[] Nodes, int Count, int Lost);

/// <summary>
/// One element of a snapshot and every answer the app gave about it. Each answer is asked for once, by whichever
/// thread wants it first, so the threads that read ahead and the walk that builds the tree share one set of requests.
/// </summary>
internal sealed unsafe class AxNode(Element element, bool withChildren)
{
    private static readonly string[] Attributes =
    [
        "AXRole", "AXSubrole", "AXTitle", "AXDescription", "AXValue", "AXIdentifier", "AXEnabled", "AXFocused", "AXSelected", "AXExpanded",
        "AXPosition", "AXSize", "AXPlaceholderValue", "AXHelp", "AXTitleUIElement", "AXVerticalScrollBar", "AXHorizontalScrollBar", "AXHeadingLevel",
        "AXDisclosing", "AXChildren",
    ];

    private const int Own = 19;
    private static readonly nint Keys = KeyArray(Own);
    private static readonly nint KeysWithChildren = KeyArray(Own + 1);
    private static readonly string[] SetNames = ["AXSelected", "AXValue", "AXFocused", "AXSelectedText", "AXExpanded", "AXDisclosing"];
    private static readonly string[] FrameAndRole = ["AXPosition", "AXSize", "AXRole"];
    private static readonly string[] ValueAndTitle = ["AXValue", "AXTitle"];

    public readonly Element Element = element;
    private readonly Once<NodeRead> read = new();
    private Once<(int Error, Acts Acts)>? acts;
    private Once<ActionsRead>? actions;
    private Once<ChildrenRead>? children;
    private Once<(int Error, int Count)>? childCount;
    private Once<(int Error, int Count)>? visibleCount;
    private Once<(bool Stalled, string? Text)>? label;
    private Once<(int Error, Rect? Frame, bool Floats)>? place;
    private Once<bool>? verticalBar;
    private Once<bool>? horizontalBar;
    private Once<(int Error, bool Settable)>?[]? settable;

    private static nint KeyArray(int count)
    {
        Span<nint> keys = stackalloc nint[count];
        for (var index = 0; index < count; index++) keys[index] = Names.Of(Attributes[index]);
        return CF.NewArray(keys);
    }

    private static Once<T> Slot<T>(ref Once<T>? slot) => slot ?? Interlocked.CompareExchange(ref slot, new Once<T>(), null) ?? slot;

    /// <summary>The node's attributes.</summary>
    public NodeRead Read() => read.Get(this, static node => node.ReadNow());

    private NodeRead ReadNow()
    {
        var result = new NodeRead { ChildrenAsked = withChildren };
        nint raw;
        using (Profile.Time(withChildren ? "read+children" : "read")) result.Error = Ax.AXUIElementCopyMultipleAttributeValues(Element.Handle, withChildren ? KeysWithChildren : Keys, 0, out raw);
        GC.KeepAlive(Element);
        using var decoding = Profile.Time("decode");
        if (result.Error != Ax.Success) return result;
        if (raw == 0)
        {
            result.ChildrenError = Ax.NoValue;
            return result;
        }

        var count = (int)CF.CFArrayGetCount(raw);
        Span<AxValue> values = new AxValue[Own];
        for (var index = 0; index < Own; index++)
        {
            values[index] = index < count ? Ax.Decode(CF.CFArrayGetValueAtIndex(raw, index)) : new AxValue { Error = Ax.NoValue };
            // A gone element fails the whole read, and so does a stall: a value the app did not answer in time is not a value it lacks.
            if (result.Error == Ax.Success && !values[index].Has && values[index].Error is Ax.InvalidElement or Ax.CannotComplete) result.Error = values[index].Error;
        }

        if (withChildren)
        {
            var listed = Own < count ? CF.CFArrayGetValueAtIndex(raw, Own) : 0;
            if (listed != 0 && CF.CFGetTypeID(listed) == CF.ArrayType) result.Children = Element.ElementsOf(listed);
            else
            {
                var decoded = Ax.Decode(listed);
                if (decoded.Has) result.Children = [];
                else result.ChildrenError = decoded.Error;
            }
        }

        CF.CFRelease(raw);
        if (result.Error != Ax.Success) return result;
        result.AxRole = values[0].AsText ?? "";
        result.Subrole = values[1].AsText;
        result.Title = Snapshot.Label(values[2].AsText);
        result.Description = Snapshot.Label(values[3].AsText);
        result.Value = values[4];
        result.Identifier = Snapshot.Label(values[5].AsText);
        result.Enabled = values[6].AsBool;
        result.Focused = values[7].AsBool;
        result.Selected = values[8].AsBool;
        result.Expanded = values[9].AsBool;
        result.Disclosing = values[18].AsBool;
        if (values[10].Kind == AxKind.Point && values[11].Kind == AxKind.Size) result.Bounds = new Rect(values[10].A, values[10].B, values[11].A, values[11].B);
        result.Placeholder = Snapshot.Label(values[12].AsText);
        result.Help = Snapshot.Label(values[13].AsText);
        result.TitleElement = values[14].AsElement;
        // Only an element is a scroll bar: macOS may answer an attribute the area does not support with null.
        result.VerticalBar = values[15].Kind == AxKind.Element;
        result.HorizontalBar = values[16].Kind == AxKind.Element;
        result.HeadingLevel = Snapshot.LevelOf(values[17]);
        result.Role = Roles.Role(result.AxRole, result.Subrole);
        return result;
    }

    /// <summary>Which of the actions a snapshot reads the element lists.</summary>
    public (int Error, Acts Acts) Acts() => Slot(ref acts).Get(this, static node =>
    {
        int error;
        nint raw;
        using (Profile.Time("actions")) error = Ax.AXUIElementCopyActionNames(node.Element.Handle, out raw);
        GC.KeepAlive(node.Element);
        if (error != Ax.Success || raw == 0) return (error, Internal.Acts.None);
        var found = Internal.Acts.None;
        if (CF.CFGetTypeID(raw) == CF.ArrayType)
        {
            var count = CF.CFArrayGetCount(raw);
            Span<char> name = stackalloc char[32];
            for (nint index = 0; index < count; index++)
            {
                var item = CF.CFArrayGetValueAtIndex(raw, index);
                if (item == 0 || CF.CFGetTypeID(item) != CF.StringType) continue;
                var length = CF.CopyCharacters(item, name);
                if (length < 0) continue;
                found |= name[..length] switch
                {
                    "AXPress" => Internal.Acts.Press,
                    "AXOpen" => Internal.Acts.Open,
                    "AXConfirm" => Internal.Acts.Confirm,
                    "AXShowMenu" => Internal.Acts.ShowMenu,
                    "AXScrollToVisible" => Internal.Acts.ScrollToVisible,
                    "AXScrollDownByPage" => Internal.Acts.ScrollDownByPage,
                    "AXScrollUpByPage" => Internal.Acts.ScrollUpByPage,
                    "AXScrollLeftByPage" => Internal.Acts.ScrollLeftByPage,
                    "AXScrollRightByPage" => Internal.Acts.ScrollRightByPage,
                    "AXIncrement" => Internal.Acts.Increment,
                    "AXDecrement" => Internal.Acts.Decrement,
                    _ => Internal.Acts.None,
                };
            }
        }

        CF.CFRelease(raw);
        return (Ax.Success, found);
    });

    /// <summary>Whether an attribute can be set.</summary>
    public (int Error, bool Settable) Settable(Sets attribute)
    {
        var slots = settable ?? Interlocked.CompareExchange(ref settable, new Once<(int, bool)>?[SetNames.Length], null) ?? settable;
        return Slot(ref slots[(int)attribute]).Get((this, attribute), static state =>
        {
            using var timing = Profile.Time("settable");
            var error = state.Item1.Element.Settable(SetNames[(int)state.attribute], out var can);
            return (error, can);
        });
    }

    /// <summary>How many children the element has.</summary>
    public (int Error, int Count) ChildCount() => Slot(ref childCount).Get(this, static node =>
    {
        using var timing = Profile.Time("child count");
        return (node.Element.Count("AXChildren", out var count), count);
    });

    /// <summary>How many of its children the element draws.</summary>
    public (int Error, int Count) VisibleCount() => Slot(ref visibleCount).Get(this, static node =>
    {
        using var timing = Profile.Time("visible count");
        return (node.Element.Count("AXVisibleChildren", out var count), count);
    });

    /// <summary>The text of the element that labels this one (<c>AXTitleUIElement</c>); stalled for a read the app did not answer in time.</summary>
    public (bool Stalled, string? Text) Label(Element title) => Slot(ref label).Get(title, static title =>
    {
        using var timing = Profile.Time("label");
        var error = title.Attributes(ValueAndTitle, out var values);
        if (error == Ax.CannotComplete) return (true, null);
        if (error != Ax.Success) return (false, null);
        foreach (var value in values)
        {
            if (Snapshot.Label(value.AsText) is { } text) return (false, text);
        }

        return (false, (string?)null);
    });

    /// <summary>Where the element is and whether its role floats above the window, for a long list's scan of what is out of view.</summary>
    public (int Error, Rect? Frame, bool Floats) Place() => Slot(ref place).Get(this, static node =>
    {
        using var timing = Profile.Time("place");
        var error = node.Element.Attributes(FrameAndRole, out var values);
        if (error != Ax.Success) return (error, null, false);
        var floats = values[2].AsText is { } role && Snapshot.Floats(Roles.Role(role, null));
        Rect? frame = values[0].Kind == AxKind.Point && values[1].Kind == AxKind.Size ? new Rect(values[0].A, values[0].B, values[1].A, values[1].B) : null;
        return (Ax.Success, frame, floats);
    });

    /// <summary>The actions a control takes and the axes it scrolls along.</summary>
    public ActionsRead Actions(NodeRead attributes) => Slot(ref actions).Get((this, attributes), static state => state.Item1.ActionsNow(state.attributes));

    /// <summary>The same, for attributes that stand in for a read that failed: asked each time.</summary>
    public ActionsRead ActionsNow(NodeRead attributes)
    {
        var role = attributes.Role;
        var lost = 0;
        var names = Internal.Acts.None;
        if (!Roles.Inert(role))
        {
            var (error, listed) = Acts();
            if (error == Ax.Success) names = listed;
            else if (error == Ax.CannotComplete) lost++;
        }

        // A stall leaves a hole in the read: a field the app did not answer about is not read-only.
        bool Can(Sets attribute, ref int holes)
        {
            var (error, can) = Settable(attribute);
            if (error == Ax.Success) return can;
            if (error == Ax.CannotComplete) holes++;
            return false;
        }

        bool Has(Acts action) => (names & action) != 0;
        var found = new List<string>(6);
        var showsMenu = Snapshot.OpensMenuOnClick(attributes.AxRole) && Has(Internal.Acts.ShowMenu);
        if (Has(Internal.Acts.Press) || Has(Internal.Acts.Open) || Has(Internal.Acts.Confirm) || showsMenu || (role is "row" or "cell" or "treeitem" or "option" or "tab" && Can(Sets.Selected, ref lost)))
        {
            found.Add("Click");
            if (Roles.Toggleable(role)) found.Add("Toggle");
        }

        if (Has(Internal.Acts.ShowMenu) && role is not ("window" or "sheet" or "dialog" or "application")) found.Add("RightClick");
        if (Has(Internal.Acts.ScrollToVisible)) found.Add("ScrollTo");
        // SwiftUI gives every scroll area the page actions, also one whose content fits: only a scroll bar says a
        // scroll area scrolls. A viewport swipe goes to the first node offered Scroll, so one that cannot scroll must not be.
        bool vertical, horizontal;
        if (role == "scrollarea")
        {
            vertical = attributes.VerticalBar || ScrollBar(attributes, true);
            horizontal = attributes.HorizontalBar || ScrollBar(attributes, false);
        }
        else
        {
            vertical = Has(Internal.Acts.ScrollDownByPage) || Has(Internal.Acts.ScrollUpByPage);
            horizontal = Has(Internal.Acts.ScrollLeftByPage) || Has(Internal.Acts.ScrollRightByPage);
        }

        string[] axes = (vertical, horizontal) switch
        {
            (true, true) => ["vertical", "horizontal"],
            (true, false) => ["vertical"],
            (false, true) => ["horizontal"],
            _ => [],
        };
        if (axes.Length > 0) found.Add("Scroll");
        var valueSettable = Roles.BearsValue(role) && Can(Sets.Value, ref lost);
        // A stepper steps toward a number only when it shows one.
        var steps = (Has(Internal.Acts.Increment) || Has(Internal.Acts.Decrement)) && attributes.Value.Kind == AxKind.Number;
        if (steps || valueSettable) found.Add("SetValue");
        if (role == "combobox" || Roles.Collection(role)) found.Add("Select");
        if ((Roles.Interactive(role) || Roles.Collection(role)) && Can(Sets.Focused, ref lost)) found.Add("SetFocus");
        // An AppKit password field takes keystrokes but restricts AXSelectedText: a value it lets be set says it takes text.
        if (Roles.TakesText(role) && ((attributes.Secure && valueSettable) || Can(Sets.SelectedText, ref lost))) found.Add("TypeText");
        if (Roles.Expandable(role) && (Has(Internal.Acts.Press) || showsMenu || Can(Sets.Expanded, ref lost) || Can(Sets.Disclosing, ref lost)))
        {
            found.Add("Expand");
            found.Add("Collapse");
        }

        return new ActionsRead(found.ToArray(), axes, lost);
    }

    /// <summary>
    /// Whether a scroll area that lists no scroll bar as an attribute holds one among its first children: one with
    /// the orientation asked for, or, with none, one taller than it is wide for a vertical bar.
    /// </summary>
    private bool ScrollBar(NodeRead attributes, bool vertical) => Slot(ref vertical ? ref verticalBar : ref horizontalBar).Get((this, attributes, vertical), static state =>
    {
        var (node, attributes, vertical) = state;
        var orientation = vertical ? "AXVerticalOrientation" : "AXHorizontalOrientation";
        var listed = node.Children(attributes, attributes.Role, true).Nodes;
        for (var index = 0; index < listed.Length && index < 16; index++)
        {
            var child = listed[index];
            var own = child.Read();
            if (own.Error != Ax.Success || own.AxRole != "AXScrollBar") continue;
            using var timing = Profile.Time("orientation");
            if (child.Element.Text("AXOrientation") is { } shown)
            {
                if (shown == orientation) return true;
            }
            else if (own.Bounds is { } frame && (frame.Height > frame.Width) == vertical)
            {
                return true;
            }
        }

        return false;
    });

    /// <summary>The children of the element. <paramref name="deeper"/> says whether they are read to their own children too.</summary>
    public ChildrenRead Children(NodeRead attributes, string role, bool deeper) => Slot(ref children).Get((this, attributes, role, deeper), static state =>
    {
        var (node, attributes, role, deeper) = state;
        var lost = 0;
        Element[] elements = [];
        var count = 0;
        var large = Roles.Large(role);
        if (attributes.ChildrenAsked && (attributes.ChildrenError == Ax.Success || !large))
        {
            if (attributes.ChildrenError == Ax.CannotComplete) lost++;
            elements = attributes.Children ?? [];
            count = elements.Length;
        }
        else if (large)
        {
            // A long list is asked how many it holds, then for them: as many as a snapshot reads in all.
            var (error, held) = node.ChildCount();
            if (error == Ax.Success) count = held;
            else if (error == Ax.CannotComplete) lost++;
            if (count > 0)
            {
                using var timing = Profile.Time("children (list)");
                var listError = node.Element.Elements("AXChildren", Snapshot.MaxChildren, out elements);
                if (listError == Ax.CannotComplete) lost++;
                if (listError != Ax.Success) elements = [];
            }
        }
        else
        {
            int error;
            nint raw;
            using (Profile.Time("children")) error = Ax.AXUIElementCopyAttributeValue(node.Element.Handle, Names.Of("AXChildren"), out raw);
            GC.KeepAlive(node.Element);
            if (error == Ax.CannotComplete) lost++;
            if (error == Ax.Success && raw != 0)
            {
                elements = Element.ElementsOf(raw);
                CF.CFRelease(raw);
            }

            count = elements.Length;
        }

        var kept = Math.Min(elements.Length, Snapshot.MaxChildren);
        // A row builds its cells when they are asked for, so a list's children are asked for theirs only once they are known to show.
        var nested = deeper && !large;
        var nodes = new AxNode[kept];
        for (var index = 0; index < kept; index++) nodes[index] = new AxNode(elements[index], nested);
        return new ChildrenRead(nodes, count, lost);
    });
}
