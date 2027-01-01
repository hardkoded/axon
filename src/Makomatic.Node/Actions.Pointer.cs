namespace Makomatic.Internal;

/// <summary>What the pointer lands on at a point.</summary>
internal enum Aim
{
    /// <summary>The element, or content inside it that takes no press of its own.</summary>
    Target,

    /// <summary>A control inside the element (a row's inline button): a click there presses it, not the element.</summary>
    Control,

    /// <summary>Something outside the element.</summary>
    Other,
}

/// <summary>What <see cref="Sheet"/> says of the sheet on a window.</summary>
internal enum SheetKind
{
    None,

    /// <summary>A sheet, by its key (<see cref="Element.SheetKey"/>).</summary>
    Key,

    /// <summary>A sheet the caller could name no key for: no sheet now is known to be it.</summary>
    Unnamed,
}

/// <summary>The sheet on a window that held its focus when a point was taken.</summary>
internal readonly record struct Sheet(SheetKind Kind, string? Key)
{
    public static Sheet None => new(SheetKind.None, null);
    public static Sheet Unnamed => new(SheetKind.Unnamed, null);
    public static Sheet Named(string key) => new(SheetKind.Key, key);
}

/// <summary>
/// The window a point was taken in, which must still take a click at it. <see cref="Content"/>: the point is on a node
/// that takes no click of its own (one the snapshot gave no ref): no control may be under it.
/// </summary>
internal sealed record PointTarget(int Pid, uint Window, Sheet Sheet, bool Content);

/// <summary>Physical pointer input: the hit test that says where a click lands, and the checks of a point taken in a window.</summary>
internal static partial class Actions
{
    /// <summary>The most steps a walk up from the element under the pointer takes: deeper than any window a snapshot reads.</summary>
    private const int MaxWalk = 256;

    /// <summary>Roles whose element takes a click of its own: a press, or the text a double-click selects.</summary>
    private static bool Presses(string axRole) => axRole is "AXButton" or "AXCheckBox" or "AXSwitch" or "AXRadioButton" or "AXPopUpButton" or "AXMenuButton" or "AXLink"
        or "AXDisclosureTriangle" or "AXIncrementor" or "AXSlider" or "AXTextField" or "AXTextArea" or "AXComboBox";

    /// <summary>
    /// Whether an element under the pointer takes a click of its own: by its role, or, for a role that may be
    /// decoration or a control (an image, a group), by the press it offers. Fails when the app did not answer.
    /// </summary>
    private static int TakesClick(string axRole, Element element, out bool clicks)
    {
        clicks = true;
        if (Presses(axRole)) return Ax.Success;
        clicks = false;
        // A role that never takes input (a separator, a splitter) is content. Any other one (a text label, an image, a
        // group a custom control draws itself in) is a control of its own when it offers a press, as the snapshot
        // gives it a ref for one.
        if (Roles.Inert(Roles.Role(axRole, null))) return Ax.Success;
        var error = element.Actions(out var names);
        if (error == Ax.CannotComplete) return error;
        clicks = error == Ax.Success && Array.Exists(names, static name => name is "AXPress" or "AXOpen" or "AXConfirm");
        return Ax.Success;
    }

    /// <summary>
    /// What the pointer lands on at a point on screen, relative to <paramref name="element"/>, asked of the whole
    /// system: a floating panel of another app over the element is what a click there reaches. Fails when the app did
    /// not answer. The walk goes up from the element under the pointer: each step says whether it is the element, and
    /// else whether it takes a click of its own; it ends at the top, or after <see cref="MaxWalk"/> steps, without
    /// reaching the element.
    /// </summary>
    private static int AimAt(Element element, double x, double y, out Aim aim)
    {
        aim = Aim.Other;
        var error = Element.SystemWide().ElementAt(x, y, out var next);
        if (error != Ax.Success) return error;
        var control = false;
        for (var step = 0; step < MaxWalk; step++)
        {
            if (next is not { } hit) return Ax.Success;
            if (hit.Equals(element))
            {
                aim = control ? Aim.Control : Aim.Target;
                return Ax.Success;
            }

            var roleError = hit.Attribute("AXRole", out var role);
            if (roleError == Ax.CannotComplete) return roleError;
            var axRole = roleError == Ax.Success ? role.AsText ?? "" : "";
            var clickError = TakesClick(axRole, hit, out var clicks);
            if (clickError != Ax.Success) return clickError;
            var parentError = hit.Attribute("AXParent", out var parent);
            if (parentError == Ax.CannotComplete) return parentError;
            next = parentError == Ax.Success ? parent.AsElement : null;
            control = control || clicks;
        }

        return Ax.Success;
    }

    /// <summary>
    /// Whether the pointer may go where the hit test says it lands: <paramref name="clicks"/> refuses a control inside
    /// the element, which a hover does not press. A hit test the app did not answer is a stall, never a covering element.
    /// </summary>
    private static void Aimed(int error, Aim aim, bool clicks, string when)
    {
        if (error != Ax.Success) throw Unread(error, "find the element under the pointer");
        switch (aim)
        {
            case Aim.Target:
            case Aim.Control when !clicks:
                return;
            case Aim.Control:
                throw Failure.Refused(Codes.ActionFailed, $"{when}, a control inside this element is under the pointer, so the click would press it");
            default:
                throw Failure.Refused(Codes.ActionFailed, $"{when}, another element is under the pointer, so no click was sent there");
        }
    }

    /// <summary>Physical pointer input at the element's center, once its window is forward and nothing covers it.</summary>
    private static void Physical(RefEntry entry, Pointer action)
    {
        var window = WindowOf(entry, "the pointer");
        Go("pointer");
        Raise(entry.Pid, window);
        var (x, y) = Center(entry.Element);
        Aimed(AimAt(entry.Element, x, y, out var aim), aim, action.Clicks, "before the move");
        // Raising the window and the hit test can take a second on a slow app: the caller may have given up meanwhile.
        // The pointer's move can reveal a control over the element (a row's inline button): the first click checks the
        // point again. A double-click's second click follows at once, as part of the same gesture.
        Input.MovePointer(x, y, action, click =>
        {
            if (click != 1)
            {
                Go("pointer");
                return;
            }

            // Whether a click may go: the caller still wants it, the point still lands on the element, and the caller
            // still wants it after that check, which waits on the app.
            Go("pointer");
            Aimed(AimAt(entry.Element, x, y, out var now), now, true, "after the move");
            Go("pointer");
            RecordEntryAction(entry, entry.Element);
        });
    }

    /// <summary>
    /// Whether a click at a point taken in a window may go: the app is frontmost, the window holds its focus, and the
    /// sheet on it (<paramref name="now"/>) is the one that was there when the point was taken
    /// (<paramref name="then"/>): none opened, none closed, and none took another's place. A sheet with no key is
    /// never known to be the same one.
    /// </summary>
    private static void TakesPoint(bool frontmost, bool holds, Sheet now, Sheet then)
    {
        if (!frontmost) throw Failure.Refused(Codes.ActionFailed, "another app came forward over the window the point was taken in, so no click was sent");
        if (!holds) throw Failure.Refused(Codes.ActionFailed, "another window took focus from the one the point was taken in, so no click was sent");
        if (now.Kind == SheetKind.None && then.Kind == SheetKind.None) return;
        if (then.Kind == SheetKind.None) throw Failure.Refused(Codes.ActionFailed, "a sheet opened over the window the point was taken in, so no click was sent");
        if (now.Kind == SheetKind.None) throw Failure.Refused(Codes.ActionFailed, "the sheet the point was taken on closed, so no click was sent to what was under it");
        if (now.Kind == SheetKind.Key && then.Kind == SheetKind.Key && now.Key == then.Key) return;
        throw Failure.Refused(Codes.ActionFailed, "another sheet took the place of the one the point was taken on, or it cannot be told apart from one, so no click was sent");
    }

    /// <summary>
    /// <see cref="TakesPoint"/> for a window of the target's process, read now, and the point on top of that window,
    /// not of another app's or window's over it. A read the app did not answer in time is a stall.
    /// </summary>
    private static void WindowTakesPoint(PointTarget target, double x, double y)
    {
        var window = Windows.Find(target.Pid, target.Window);
        var app = Element.Application(target.Pid);
        var frontmost = Frontmost(target.Pid);
        var error = app.Attribute("AXFocusedWindow", out var value);
        if (error == Ax.CannotComplete) throw Unread(error, "read the app's focused window");
        var focused = error == Ax.Success ? value.AsElement : null;
        var holds = focused is not null && Holds(focused, window, "read the app's focused window");
        var now = focused is null || focused.Equals(window) ? Sheet.None : Sheet.Named(focused.SheetKey);
        TakesPoint(frontmost, holds, now, target.Sheet);
        PointLands(AimAt(window, x, y, out var aim), aim, target.Content);
    }

    /// <summary>
    /// For a hover: the point is on the window it was taken in, not on another app's or window's over it, which the
    /// move would reach. A hover presses nothing, so a control under the point, focus, and sheets are not checked.
    /// </summary>
    private static void WindowOnPoint(PointTarget target, double x, double y)
    {
        var window = Windows.Find(target.Pid, target.Window);
        var error = AimAt(window, x, y, out var aim);
        if (error != Ax.Success) throw Unread(error, "find the element under the pointer");
        if (aim == Aim.Other) throw Failure.Refused(Codes.ActionFailed, "another window or app is on top at the point, so the pointer was not moved");
    }

    /// <summary>
    /// Whether a click at a point may go where the hit test (relative to the window) says it lands. A tap at a point
    /// names no element, so any control of the window may be there, unless the point was taken on
    /// <paramref name="content"/>, a node that takes no click of its own: a control there now (one coming forward
    /// revealed) would take the click.
    /// </summary>
    private static void PointLands(int error, Aim aim, bool content)
    {
        if (error != Ax.Success) throw Unread(error, "find the element under the pointer");
        switch (aim)
        {
            case Aim.Target:
            case Aim.Control when !content:
                return;
            case Aim.Control:
                throw Failure.Refused(Codes.ActionFailed, "a control is under the pointer at the node the point was taken on (over it, or one it is in), so no click was sent");
            default:
                throw Failure.Refused(Codes.ActionFailed, "another window or app is on top at the point, so no click was sent");
        }
    }

    /// <summary>
    /// Physical pointer input at a point on screen, sent only while <paramref name="inputId"/> is not cancelled and
    /// <paramref name="deadline"/> has not passed. With <paramref name="target"/> (the app, the window the point was
    /// taken in, the sheet on it then, and whether the point is on a node that takes no click of its own), the first
    /// click goes only while that window still takes it, checked after the move.
    /// </summary>
    internal static void PointerAt(double x, double y, string kind, uint? inputId, Deadline deadline, PointTarget? target)
    {
        var action = kind switch
        {
            "hover" => Pointer.Move,
            "tap" => Pointer.Click(false, 1),
            "doubleTap" => Pointer.Click(false, 2),
            "secondaryTap" => Pointer.Click(true, 1),
            _ => throw Failure.Refused(Codes.ActionNotSupported, $"no pointer action {kind}"),
        };
        Guarded(inputId, deadline, () =>
        {
            // A point another window or app already covers is refused before the move, which would reach that window:
            // nothing is sent. The check after the move is for one that opens meanwhile, before a click. A hover
            // presses nothing, so it is checked only for a window or app over the point, which the move alone would reach.
            if (target is not null)
            {
                Go("pointer");
                if (action.Clicks) WindowTakesPoint(target, x, y);
                else WindowOnPoint(target, x, y);
            }

            Input.MovePointer(x, y, action, click =>
            {
                Go("pointer");
                // A sheet or window that opened during the move would take the click: the first one checks, and the
                // caller once more after that check, which waits on the app.
                if (target is null || click != 1) return;
                WindowTakesPoint(target, x, y);
                Go("pointer");
                Windows.RecordWindowAction(target.Pid, target.Window, null);
            });
        });
    }

    /// <summary>
    /// Checks during a drag that the target's app is still frontmost and that the point lands on that app (the target
    /// window, or its preview popover, tooltip, or sheet) rather than on another app's window.
    /// </summary>
    private static void AppOnPoint(PointTarget target, double x, double y)
    {
        if (!Frontmost(target.Pid)) throw Failure.Refused(Codes.ActionFailed, "another app came forward over the window, so the pointer was not moved");
        var error = Element.SystemWide().ElementAt(x, y, out var hit);
        if (error != Ax.Success) throw Unread(error, "find the element under the pointer");
        if (hit?.Pid != target.Pid) throw Failure.Refused(Codes.ActionFailed, "another app is on top at the point, so the pointer was not moved");
    }

    /// <summary>Moves the real pointer to a point on screen, sending drag events while <paramref name="holder"/> has a button down.</summary>
    internal static void MouseMove(double x, double y, int? steps, uint holder, uint? inputId, Deadline deadline, PointTarget? target)
    {
        var to = Mouse.FinitePoint(x, y);
        var (drag, from) = Mouse.Snapshot(holder);
        var points = Mouse.Waypoints(from, to, steps, drag is not null);
        Guarded(inputId, deadline, () => Input.MouseMove(
            points,
            from,
            drag,
            (px, py) =>
            {
                Go("mouse move");
                if (target is null) return;
                if (drag is not null) AppOnPoint(target, px, py);
                else WindowOnPoint(target, px, py);
            },
            // The tracker is held across the last cancel check, the drag check, the post, and the last point, so a
            // timed-out drag waypoint cannot post after `mouseUp`.
            (point, post) => Mouse.WithTracker(tracker =>
            {
                Go("mouse move");
                if (drag is not null && tracker.ActiveDrag(holder) != drag) throw Failure.Refused(Codes.ActionFailed, "the held mouse button was released while dragging");
                post();
                tracker.SetLastPoint(holder, point);
                return true;
            })));
    }

    /// <summary>Presses a button down at a point without releasing it, and records it under <paramref name="holder"/>.</summary>
    internal static void MouseDown(double x, double y, string button, uint holder, uint? inputId, Deadline deadline, PointTarget? target)
    {
        var point = Mouse.FinitePoint(x, y);
        var pressed = Mouse.ParseButton(button);
        Failure AlreadyDown() => Failure.Refused(Codes.ActionFailed, $"the {Mouse.NameOf(pressed)} mouse button is already down; release it with screen.mouse.up() first");
        if (Mouse.IsHeld(holder, pressed)) throw AlreadyDown();
        Guarded(inputId, deadline, () =>
        {
            Go("mouse down");
            // Every press checks the window and the sheet, so a second button cannot land on an overlay window.
            if (target is not null) WindowTakesPoint(target, point.X, point.Y);
            // The tracker is held across the last cancel check, the post, and the state change, so a concurrent release
            // never finds it empty right before a timed-out press posts.
            Mouse.WithTracker(tracker =>
            {
                if (tracker.IsHeld(holder, pressed)) throw AlreadyDown();
                Go("mouse down");
                var eventNumber = tracker.AllocEventNumber();
                Input.PostMouseDown(point, pressed, eventNumber);
                tracker.Press(holder, pressed, eventNumber, point);
                return true;
            });
            Thread.Sleep(20);
        });
    }

    /// <summary>Releases a button <paramref name="holder"/> has down at its last point; one it does not hold posts nothing.</summary>
    internal static void MouseUp(string button, uint holder, uint? inputId, Deadline deadline)
    {
        var released = Mouse.ParseButton(button);
        Guarded(inputId, deadline, () =>
        {
            var posted = Mouse.WithTracker(tracker =>
            {
                if (tracker.HeldButtonOf(holder, released) is not { } held) return false;
                Go("mouse up");
                var point = ReleasePoint(tracker.LastPoint(holder));
                Input.PostMouseUp(point, held);
                tracker.ReleaseOne(holder, released, point);
                return true;
            });
            if (posted) Thread.Sleep(20);
        });
    }

    /// <summary>Releases every button <paramref name="holder"/> has down, newest first, and forgets its pointer state.</summary>
    internal static int ReleasePointer(uint holder)
    {
        var released = Mouse.WithTracker(tracker =>
        {
            var (held, last) = tracker.HeldAll(holder);
            if (held.Count > 0)
            {
                var point = ReleasePoint(last);
                foreach (var item in held)
                {
                    Input.PostMouseUp(point, item);
                    tracker.ReleaseOne(holder, item.Button, point);
                }
            }

            tracker.ClearHolder(holder);
            return held.Count;
        });
        if (released > 0) Thread.Sleep(20);
        return released;
    }

    /// <summary>Where a held button is released: the holder's last point, else where the pointer is now.</summary>
    private static (double X, double Y) ReleasePoint((double X, double Y)? last) =>
        last ?? Input.CurrentCursorPoint() ?? throw Failure.Refused(Codes.ActionFailed, "could not read the pointer location to release the mouse button");
}
