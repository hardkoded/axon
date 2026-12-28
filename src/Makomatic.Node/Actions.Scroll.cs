namespace Makomatic.Internal;

/// <summary>Scrolling a list or scroll area by its scroll bar, or by the page actions an element takes.</summary>
internal static partial class Actions
{
    /// <summary>About how many of a scroll bar's increments make a page.</summary>
    private const double LinesPerPage = 8.0;

    /// <summary>A scroll area's scroll bar for one axis. A SwiftUI <c>List</c> lists it only as a child, with no <c>AXVerticalScrollBar</c>.</summary>
    internal static Element? ScrollBar(Element element, bool vertical)
    {
        if (element.ElementOf(vertical ? "AXVerticalScrollBar" : "AXHorizontalScrollBar") is { } bar) return bar;
        var orientation = vertical ? "AXVerticalOrientation" : "AXHorizontalOrientation";
        if (element.Elements("AXChildren", 16, out var children) != Ax.Success) return null;
        foreach (var child in children)
        {
            if (child.Text("AXRole") != "AXScrollBar") continue;
            var matches = child.Text("AXOrientation") is { } shown
                ? shown == orientation
                // No orientation: a vertical bar is taller than it is wide.
                : child.Frame is { } frame && (frame.Height > frame.Width) == vertical;
            if (matches) return child;
        }

        return null;
    }

    /// <summary>Scrolls a scroll area by moving its scroll bar, <paramref name="pages"/> of its visible size.</summary>
    private static void Scroll(Element element, string direction, double pages)
    {
        var vertical = direction is "up" or "down";
        // A node that scrolls itself along the axis is the one moved; one that does not, a list or table, scrolls
        // through the scroll area that holds it. The enclosing pane comes last, so a swipe on a nested list never
        // moves the pane around it.
        var (_, role) = RoleOf(element, "scroll");
        var own = ScrollsItself(role, ScrollBar(element, vertical) is not null, ActionNames(element, "scroll"), direction);
        var target = own ? null : EnclosingScrollArea(element, vertical);
        try
        {
            ScrollBy(target ?? element, direction, pages);
        }
        catch (Failure failure) when (failure is { Code: Codes.ActionNotSupported, Delivered: false })
        {
            // An element that takes none of the ways to scroll: say so, not which attribute it lacks. Like a window
            // with nothing to scroll, it is not actionable, not a capability the engine lacks.
            throw Failure.Refused(Codes.ActionFailed, $"nothing here scrolls {direction}");
        }
    }

    /// <summary>
    /// Whether a node scrolls itself along <paramref name="direction"/>, by the rule the snapshot offers
    /// <c>Scroll</c> with: a scroll bar for the axis, or, for any role but a scroll area, the page action for the
    /// direction. SwiftUI gives every scroll area the page actions, also one whose content fits or that scrolls only
    /// along the other axis, and the action then moves nothing while it answers success.
    /// </summary>
    private static bool ScrollsItself(string role, bool bar, string[] actions, string direction) =>
        bar || (role != "scrollarea" && actions.Contains(PageAction(direction)));

    /// <summary>The nearest scroll area above <paramref name="element"/>, a few levels up, with a scroll bar for the axis.</summary>
    private static Element? EnclosingScrollArea(Element element, bool vertical)
    {
        var current = element.ElementOf("AXParent");
        for (var step = 0; step < 4 && current is not null; step++)
        {
            if (current.Text("AXRole") == "AXScrollArea" && ScrollBar(current, vertical) is not null) return current;
            current = current.ElementOf("AXParent");
        }

        return null;
    }

    /// <summary>The accessibility action that scrolls an element a page in <paramref name="direction"/>.</summary>
    private static string PageAction(string direction) => direction switch
    {
        "down" => "AXScrollDownByPage",
        "up" => "AXScrollUpByPage",
        "right" => "AXScrollRightByPage",
        _ => "AXScrollLeftByPage",
    };

    /// <summary>
    /// Performs a scroll action <paramref name="count"/> times. Each goes through the cancel check; a failure after
    /// the first follows a scroll that landed.
    /// </summary>
    private static void Repeat(Element element, string action, long count)
    {
        for (long sent = 0; sent < count; sent++)
        {
            try
            {
                Perform(element, action, "scroll");
            }
            catch (Failure failure) when (sent != 0)
            {
                throw failure.AsDelivered();
            }
        }
    }

    /// <summary>How many times a scroll action goes for a number of steps: the nearest whole number, and once at least.</summary>
    private static long Times(double steps)
    {
        var rounded = Math.Round(steps, MidpointRounding.AwayFromZero);
        if (double.IsNaN(rounded) || rounded < 1.0) return 1;
        return rounded >= long.MaxValue ? long.MaxValue : (long)rounded;
    }

    private static void ScrollBy(Element element, string direction, double pages)
    {
        var vertical = direction is "up" or "down";
        var forward = direction is "down" or "right";
        if (ScrollBar(element, vertical) is { } bar)
        {
            // A position the app did not answer is no position: one step from the top could move the view the wrong way.
            var error = bar.Attribute("AXValue", out var value);
            if (error == Ax.CannotComplete) throw Unread(error, "scroll");
            double? current = error == Ax.Success && value.Kind == AxKind.Number ? value.A : null;
            var frame = element.Frame ?? new Rect(0.0, 0.0, 0.0, 0.0);
            var visible = vertical ? frame.Height : frame.Width;
            var contents = element.ElementOf("AXContents");
            if (contents is null && element.Elements("AXChildren", 16, out var children) == Ax.Success)
            {
                contents = Array.Find(children, static child => child.Text("AXRole") != "AXScrollBar");
            }

            var content = contents?.Frame is { } inner ? vertical ? inner.Height : inner.Width : 0.0;
            var step = content > visible && visible > 0.0 ? pages * visible / (content - visible) : pages * 0.25;
            if (current is { } position && Settable(bar, "AXValue", "scroll"))
            {
                var next = Math.Clamp(position + (forward ? step : -step), 0.0, 1.0);
                Go("scroll");
                var written = bar.SetNumber("AXValue", next);
                if (written != Ax.Success) throw WriteFailed(written, "scroll");
                return;
            }

            // A step is about a line: as many as make the pages asked for, so a fast swipe goes further than a slow one.
            Repeat(bar, forward ? "AXIncrement" : "AXDecrement", Times(pages * LinesPerPage));
            return;
        }

        var names = ActionNames(element, "scroll");
        var (_, role) = RoleOf(element, "scroll");
        if (ScrollsItself(role, false, names, direction))
        {
            Repeat(element, PageAction(direction), Times(pages));
            return;
        }

        throw Failure.Refused(Codes.ActionFailed, $"nothing here scrolls {direction}");
    }
}
