using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>One node of a snapshot, as <c>nodes.ts</c> reads it.</summary>
internal sealed class RawNode
{
    public string? RefId;
    public string Role = "unknown";
    public string? Name;
    public string? Value;
    public string? Description;
    public string? Hint;

    /// <summary>A heading's level, 1-based.</summary>
    public uint? Level;
    public string? Placeholder;
    public string? NativeId;
    public List<string> States = [];
    public string[] Actions = [];

    /// <summary>The axes a node offered <c>Scroll</c> scrolls along.</summary>
    public string[] ScrollAxes = [];
    public Rect? Bounds;
    public bool SubtreeTruncated;
    public int? ChildrenCount;

    /// <summary>How many children of a long list the read left out because they are out of view.</summary>
    public int Elided;

    /// <summary>The deferred children this node waits for, by their place in the walk's list; -1 for none.</summary>
    public int Deferred = -1;
    public List<RawNode> Children = [];

    public void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        if (RefId is not null) writer.WriteString("ref_id"u8, RefId);
        writer.WriteString("role"u8, Role);
        if (Name is not null) writer.WriteString("name"u8, Name);
        if (Value is not null) writer.WriteString("value"u8, Value);
        if (Description is not null) writer.WriteString("description"u8, Description);
        if (Hint is not null) writer.WriteString("hint"u8, Hint);
        if (Level is { } level) writer.WriteNumber("level"u8, level);
        if (Placeholder is not null) writer.WriteString("placeholder"u8, Placeholder);
        if (NativeId is not null)
        {
            writer.WriteStartObject("native_id"u8);
            writer.WriteString("kind"u8, "ax_identifier"u8);
            writer.WriteString("value"u8, NativeId);
            writer.WriteEndObject();
        }

        Strings(writer, "states"u8, States);
        Strings(writer, "available_actions"u8, Actions);
        Strings(writer, "scroll_axes"u8, ScrollAxes);
        if (Bounds is { } bounds)
        {
            writer.WritePropertyName("bounds"u8);
            Json.Write(writer, bounds);
        }

        if (SubtreeTruncated) writer.WriteBoolean("subtree_truncated"u8, true);
        if (ChildrenCount is { } count) writer.WriteNumber("children_count"u8, count);
        if (Elided != 0) writer.WriteNumber("elided"u8, Elided);
        if (Children.Count > 0)
        {
            writer.WriteStartArray("children"u8);
            foreach (var child in Children) child.Write(writer);
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void Strings(Utf8JsonWriter writer, ReadOnlySpan<byte> name, IReadOnlyList<string> values)
    {
        if (values.Count == 0) return;
        writer.WriteStartArray(name);
        for (var index = 0; index < values.Count; index++) writer.WriteStringValue(values[index]);
        writer.WriteEndArray();
    }
}

/// <summary>What a snapshot is asked for.</summary>
internal sealed record SnapshotRequest(int Pid, int MaxDepth, bool Interactive, bool OffscreenItems, Deadline Deadline);

/// <summary>A snapshot, as <c>snapshot</c> answers.</summary>
internal sealed class RawSnapshot
{
    public required string SnapshotId;
    public bool Complete;
    public bool TimedOut;
    public bool RootUnread;
    public bool Truncated;
    public int RefCount;
    public required RawNode Tree;
    public string? WindowId;
    public string? WindowTitle;

    public void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("snapshot_id"u8, SnapshotId);
        writer.WriteBoolean("complete"u8, Complete);
        if (TimedOut) writer.WriteBoolean("timed_out"u8, true);
        if (RootUnread) writer.WriteBoolean("root_unread"u8, true);
        writer.WriteBoolean("truncated"u8, Truncated);
        writer.WriteNumber("ref_count"u8, RefCount);
        writer.WritePropertyName("tree"u8);
        Tree.Write(writer);
        if (WindowId is not null)
        {
            writer.WriteStartObject("window"u8);
            writer.WriteString("id"u8, WindowId);
            if (WindowTitle is not null) writer.WriteString("title"u8, WindowTitle);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }
}

/// <summary>Where an element is, as far as showing it goes.</summary>
internal enum Placement
{
    /// <summary>In its window and every scroll area it is in.</summary>
    Shown,

    /// <summary>Outside a scroll area it is in, or its window: a scroll into view can bring it back.</summary>
    ScrolledOut,

    /// <summary>In a minimized window: no scroll shows it.</summary>
    Minimized,

    /// <summary>A control with no width or height and nothing inside it: it draws nothing, wherever it is.</summary>
    Collapsed,
}

/// <summary>
/// One window's accessibility tree, read into the raw snapshot shape <c>nodes.ts</c> projects: a node per element, a
/// ref for every control, and the tree cut where the depth limit, the node budget, or the deadline stops it.
/// </summary>
internal static partial class Snapshot
{
    /// <summary>The most nodes one snapshot reads; a window with more is read in part (<c>truncated</c>).</summary>
    public const int MaxNodes = 8_000;

    /// <summary>The most children read under one node; the rest are left out, and the node says so.</summary>
    public const int MaxChildren = MaxNodes;

    /// <summary>The fewest children a list must have before its items out of view are read last.</summary>
    public const int LongList = 100;

    /// <summary>The most ancestors <see cref="PlacementOf"/> walks up from an element to its window.</summary>
    private const int MaxAncestors = 256;

    private static readonly string[] WindowAttributes = ["AXPosition", "AXSize", "AXTitle", "AXRole", "AXCloseButton", "AXMinimizeButton", "AXZoomButton", "AXFullScreenButton"];

    public static string? Label(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>A heading level an app answered: a whole number from 1 up. Anything else is no level.</summary>
    public static uint? LevelOf(in AxValue value) =>
        value.Kind == AxKind.Number && Math.Truncate(value.A) == value.A && value.A >= 1.0 && value.A <= uint.MaxValue ? (uint)value.A : null;

    /// <summary>
    /// The value a node shows as text. A web view reports a heading's level as its value, a number, and the heading's
    /// text as its title, so a heading's number is its level and never its text.
    /// </summary>
    public static string? ShownValue(string role, in AxValue value) => value.Kind == AxKind.Number && role == "heading" ? null : value.Display;

    /// <summary>Roles that float above their window: an open menu and a popover.</summary>
    public static bool Floats(string role) => role is "menu" or "popover";

    /// <summary>
    /// The part of the screen a node's children can show in. What a scroll area shows is its own frame; an open menu
    /// and a popover float above the window, so their items are not cut by the window's frame.
    /// </summary>
    public static Rect? InnerClip(string role, Rect? bounds, Rect? clip)
    {
        if (role == "scrollarea" && bounds is { } frame) return clip is { } outer ? Intersect(outer, frame) : frame;
        return Floats(role) ? null : clip;
    }

    /// <summary>The overlap of two rectangles, empty when they do not meet.</summary>
    public static Rect Intersect(Rect a, Rect b)
    {
        var x = Math.Max(a.X, b.X);
        var y = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.X + a.Width, b.X + b.Width);
        var bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);
        return new Rect(x, y, Math.Max(right - x, 0.0), Math.Max(bottom - y, 0.0));
    }

    /// <summary>Whether <paramref name="inner"/> lies wholly outside <paramref name="outer"/>.</summary>
    public static bool Outside(Rect inner, Rect outer)
    {
        // A node with no size has no place to judge: an open menu reports a zero frame while its items have real ones.
        if (inner.Width <= 0.0 || inner.Height <= 0.0) return false;
        return outer.Width <= 0.0
            || outer.Height <= 0.0
            || inner.X + inner.Width <= outer.X
            || inner.X >= outer.X + outer.Width
            || inner.Y + inner.Height <= outer.Y
            || inner.Y >= outer.Y + outer.Height;
    }

    /// <summary>The state a box's value shows: off (0), on (1), or mixed (2), from a number, a boolean, or the words toolkits use.</summary>
    public static int? ParseToggle(in AxValue value)
    {
        switch (value.Kind)
        {
            case AxKind.Number:
                return double.IsNaN(value.A) ? 0 : (int)Math.Clamp(Math.Truncate(value.A), 0.0, 255.0);
            case AxKind.Bool:
                return value.A != 0 ? 1 : 0;
            case AxKind.Text:
                Span<char> lowered = stackalloc char[16];
                var trimmed = value.Text.AsSpan().Trim();
                if (trimmed.Length > lowered.Length) return null;
                var length = trimmed.ToLowerInvariant(lowered);
                return lowered[..length] switch
                {
                    "1" or "true" or "on" or "checked" => 1,
                    "0" or "false" or "off" or "unchecked" => 0,
                    "2" or "mixed" or "indeterminate" => 2,
                    _ => null,
                };
            default:
                return null;
        }
    }

    /// <summary>
    /// Whether a node shows as expanded. A disclosure triangle shows its state as its value, and an outline row says
    /// whether its children show as <c>AXDisclosing</c>; <c>AXExpanded</c> wins when an element has both.
    /// </summary>
    public static bool Expanded(string role, bool? expanded, bool? disclosing, int? toggle) => (expanded ?? disclosing) == true || (role == "disclosure" && toggle == 1);

    /// <summary>Whether a node shows as selected. A menu reports its highlighted item as selected: that is where the pointer is, not a choice.</summary>
    public static bool Selected(string role, bool? selected, int? toggle) => (selected == true && role != "menuitem") || (role == "tab" && toggle == 1);

    /// <summary>The name a row or cell takes from the text inside it: every text, in reading order, joined by spaces.</summary>
    public static string? ContentName(List<string> texts, int from)
    {
        string? only = null;
        System.Text.StringBuilder? joined = null;
        for (var index = from; index < texts.Count; index++)
        {
            var text = texts[index].AsSpan().Trim();
            if (text.IsEmpty) continue;
            if (only is null && joined is null)
            {
                only = text.ToString();
                continue;
            }

            joined ??= new System.Text.StringBuilder(only);
            joined.Append(' ').Append(text);
        }

        return Label(joined?.ToString() ?? only);
    }

    /// <summary>
    /// The text of the element that labels another (<c>AXTitleUIElement</c>). Fails with <see cref="Ax.CannotComplete"/>
    /// for a read the app did not answer in time: a name it may have had.
    /// </summary>
    public static int LabelOf(Element element, out string? label)
    {
        label = null;
        var error = element.Attributes(["AXValue", "AXTitle"], out var values);
        if (error == Ax.CannotComplete) return error;
        if (error != Ax.Success) return Ax.Success;
        foreach (var value in values)
        {
            if (Label(value.AsText) is { } text)
            {
                label = text;
                break;
            }
        }

        return Ax.Success;
    }

    /// <summary>
    /// Where an element is now, by the test the snapshot reads <c>offscreen</c> with: its frame against the window and
    /// every scroll area it is in, up to a menu or popover. Fails when the app did not answer in time, or with
    /// <see cref="Ax.InvalidElement"/> when the element or an ancestor is gone.
    /// </summary>
    public static int PlacementOf(Element element, out Placement placement)
    {
        placement = Placement.Shown;
        // Every frame is read so that a stall fails the placement: a frame the app did not answer is no proof it shows.
        var error = element.ReadFrame(out var frame);
        if (error != Ax.Success) return error;
        if (frame is { } own && (own.Width <= 0.0 || own.Height <= 0.0))
        {
            // A count the app did not answer in time is no proof the control holds nothing.
            var countError = element.Count("AXChildren", out var count);
            if (countError is Ax.CannotComplete or Ax.InvalidElement) return countError;
            if (countError != Ax.Success || count == 0)
            {
                placement = Placement.Collapsed;
                return Ax.Success;
            }
        }

        Rect? clip = null;
        // A parent the app did not answer in time may be a scroll area that hides the element: a stall fails.
        var parentError = Parent(element, out var next);
        if (parentError != Ax.Success) return parentError;
        for (var step = 0; step < MaxAncestors && next is not null; step++)
        {
            var parent = next;
            var roleError = parent.Attribute("AXRole", out var roleValue);
            if (roleError is Ax.CannotComplete or Ax.InvalidElement) return roleError;
            var role = roleError == Ax.Success ? roleValue.AsText ?? "" : "";
            if (Floats(Roles.Role(role, null))) break;
            if (role == "AXWindow")
            {
                var minimizedError = parent.Attribute("AXMinimized", out var minimized);
                if (minimizedError == Ax.CannotComplete) return minimizedError;
                if (minimizedError == Ax.Success && minimized.Kind == AxKind.Bool && minimized.A != 0)
                {
                    placement = Placement.Minimized;
                    return Ax.Success;
                }
            }

            if (role is "AXScrollArea" or "AXWindow")
            {
                var frameError = parent.ReadFrame(out var parentFrame);
                if (frameError != Ax.Success) return frameError;
                if (parentFrame is { } shown) clip = clip is { } current ? Intersect(current, shown) : shown;
            }

            if (role == "AXWindow") break;
            parentError = Parent(parent, out next);
            if (parentError != Ax.Success) return parentError;
        }

        if (frame is { } placed && clip is { } visible && Outside(placed, visible)) placement = Placement.ScrolledOut;
        return Ax.Success;

        static int Parent(Element of, out Element? parent)
        {
            parent = null;
            var error = of.Attribute("AXParent", out var value);
            if (error is Ax.CannotComplete or Ax.InvalidElement) return error;
            if (error == Ax.Success) parent = value.AsElement;
            return Ax.Success;
        }
    }

    /// <summary>
    /// Accessibility permission taken away during a walk answers every read with an error the walk takes for an
    /// element's own answer: the tree would read as complete, and empty where it was not read.
    /// </summary>
    public static void StillTrusted(string what)
    {
        if (!Ax.Trusted) throw Failure.Refused(Codes.PermDenied, $"this process lost its Accessibility permission while it read {what}");
    }

    /// <summary>Reads window <paramref name="id"/> of a process.</summary>
    public static RawSnapshot Take(SnapshotRequest request, uint id)
    {
        // Which element holds the app's focus is asked for while the window is found and read.
        using var whole = Profile.Time("snapshot (whole)");
        var focus = Pool.Start(() =>
        {
            using var timing = Profile.Time("focus");
            var error = Element.Application(request.Pid).Attribute("AXFocusedUIElement", out var value);
            return (Error: error, Element: value.AsElement);
        });
        Element window;
        using (Profile.Time("find window")) window = Windows.Find(request.Pid, id);
        var root = new AxNode(window, request.MaxDepth > 1);
        Pool.Push(() => root.Read());
        // The window's frame, title, role, and title-bar buttons are one request.
        int error;
        AxValue[] values;
        using (Profile.Time("window attrs")) error = window.Attributes(WindowAttributes, out values);
        // The window must answer: one that does not is gone, or its app is.
        var answered = error != Ax.Success ? error : values[3].Has ? Ax.Success : values[3].Error;
        switch (answered)
        {
            case Ax.InvalidElement:
                throw Failure.Refused(Codes.WindowNotFound, $"window {id} closed");
            case Ax.CannotComplete:
                throw Failure.Refused(Codes.AppUnresponsive, "the app did not answer in time").WithDetails(Failure.Retryable);
            case Ax.ApiDisabled:
                throw Failure.Refused(Codes.PermDenied, "this process has no Accessibility permission");
        }

        if (error != Ax.Success) values = new AxValue[WindowAttributes.Length];
        Rect? bounds = values[0].Kind == AxKind.Point && values[1].Kind == AxKind.Size ? new Rect(values[0].A, values[0].B, values[1].A, values[1].B) : null;
        var title = values[2].AsText;
        // The title-bar buttons the window names as its own; none when it names none, so the walk falls back to their subrole.
        List<Element>? chrome = null;
        for (var index = 4; index < 8; index++)
        {
            if (values[index].AsElement is { } button) (chrome ??= []).Add(button);
        }

        // The band of the screen the title-bar buttons sit in, from the top of the highest to the bottom of the lowest.
        (double Top, double Bottom)? band = null;
        if (chrome is not null)
        {
            var frames = chrome.ConvertAll(button => Pool.Start(() =>
            {
                using var timing = Profile.Time("chrome frame");
                return button.Frame;
            }));
            foreach (var read in frames)
            {
                if (read.Result is not { } frame) continue;
                band = band is { } known ? (Math.Min(known.Top, frame.Y), Math.Max(known.Bottom, frame.Y + frame.Height)) : (frame.Y, frame.Y + frame.Height);
            }
        }

        var walk = new Walk(request, Home.Of(id)) { Chrome = chrome, TitleBar = band };
        walk.ReadAhead(root, bounds);
        var (focusError, focused) = focus.Result;
        walk.Focus(focusError == Ax.Success ? focused : null, focusError == Ax.CannotComplete);
        RawNode? tree;
        using (Profile.Time("walk")) tree = walk.Node(root, 1, true, bounds);
        if (tree is not null)
        {
            var expandedOrigins = new List<Element>();
            // Some AppKit/SwiftUI toolbar popup menus attach outside AXWindow's own AXChildren while open on screen.
            if (request.MaxDepth > 1 && !HasMenu(tree) && !walk.OutOfTime()) AppendDetachedMenus(walk, request, id, window, bounds, tree, expandedOrigins);
            walk.Fill(tree);
            foreach (var control in expandedOrigins)
            {
                if (walk.RefIdOf(control) is { } reference) MarkExpandedByRef(tree, reference);
            }
        }

        walk.Stop();
        StillTrusted("the window");
        if (tree is null) throw Failure.Refused(Codes.WindowNotFound, $"window {id} could not be read");
        return walk.Finish(tree, id.ToString(System.Globalization.CultureInfo.InvariantCulture), title);
    }
}
