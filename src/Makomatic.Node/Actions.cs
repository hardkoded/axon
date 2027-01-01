using System.Text.Json;

namespace Makomatic.Internal;

/// <summary>What <see cref="Actions.Act"/> does.</summary>
internal enum ActionKind
{
    Click,
    DoubleClick,
    RightClick,
    Focus,
    Clear,
    Check,
    ScrollTo,
    Hover,
    SetValue,
    SelectAll,
    Select,
    Scroll,
    Type,
}

/// <summary>
/// One action and what it carries: <see cref="Text"/> for a value to set, a label to select, or a text to type;
/// <see cref="Wanted"/> for a check; <see cref="Direction"/> and <see cref="Pages"/> for a scroll;
/// <see cref="Physical"/> for typing.
/// </summary>
internal readonly record struct ActionRequest(ActionKind Kind, string Text = "", bool Wanted = false, string Direction = "down", double Pages = 0.5, bool Physical = false);

/// <summary>
/// Whether a press may do Select All, Copy, Cut, and Paste on the focused text of an app in the background through
/// accessibility, and what a Paste then inserts. Off, the key goes to the app as before: for a caller that keeps no
/// copied text, which a Cut done this way would lose. On, the edits are done through accessibility, and a Paste
/// inserts <see cref="Paste"/>, the text the caller copied last.
/// </summary>
internal readonly record struct BackgroundEdits(bool On, string? Paste)
{
    public static BackgroundEdits Off => new(false, null);
}

/// <summary>
/// Actions on the element a ref names, through the accessibility API unless they need the real pointer or keyboard.
/// Each one says whether anything reached the app when it fails, and checks its effect where the element shows it (a
/// box's state, a field's value, a list's choice).
/// </summary>
internal static partial class Actions
{
    /// <summary>How long an action that opens a menu or a modal waits for the app to answer before it counts as delivered.</summary>
    private const float BlockingActionSeconds = 0.5f;

    /// <summary>How long an effect is polled for before the action is reported unconfirmed, in milliseconds.</summary>
    private const double EffectWait = 1_000;

    /// <summary>How long an action that opens a menu waits for it to show, in milliseconds.</summary>
    private const double MenuShowWait = 1_000;

    /// <summary>How often an effect is polled.</summary>
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(30);

    /// <summary>
    /// How long before the deadline a wait that ends in a refusal gives up, in milliseconds: the engine cuts the call
    /// off at that same deadline, and a refusal that came after it would read as input that may have reached the app.
    /// </summary>
    internal const double AnswerMargin = 200;

    /// <summary>How long an action that answered with an error is watched for its element going away, the sign that it landed.</summary>
    private const double GoneWait = 300;

    /// <summary>The longest a press reads the app's menu bar for its shortcut's item. TextEdit's takes about 150 ms.</summary>
    private const double MenuScan = 1000;

    /// <summary>What the scan leaves of a press's budget for the window and focus checks and the key itself.</summary>
    private const double SendReserve = 500;

    /// <summary>How long each read that confirms a refusal may take: a few, after the scan, within <see cref="SendReserve"/>.</summary>
    private const float RecheckSeconds = 0.1f;

    /// <summary>The action this thread runs: its input run, which a cancel marks, and its deadline.</summary>
    [ThreadStatic]
    private static (Runs.Run Run, Deadline Deadline)? current;

    /// <summary>Whether two elements are the same one; two that are both missing are the same.</summary>
    private static bool Same(Element? a, Element? b) => a is null ? b is null : a.Equals(b);

    /// <summary>The failure for an AX error of a request that changed nothing.</summary>
    private static Failure Refused(int error, string what) => error switch
    {
        Ax.InvalidElement => Failure.Refused(Codes.StaleRef, $"{what}: the element no longer exists"),
        Ax.ActionUnsupported or Ax.AttributeUnsupported or Ax.NotImplemented => Failure.Refused(Codes.ActionNotSupported, $"{what}: {Ax.Describe(error)}"),
        Ax.ApiDisabled => Failure.Refused(Codes.PermDenied, $"{what}: {Ax.Describe(error)}"),
        Ax.IllegalArgument => Failure.Refused(Codes.ActionFailed, $"{what}: {Ax.Describe(error)}"),
        _ => Failure.Unconfirmed(Codes.ActionFailed, $"{what}: {Ax.Describe(error)}"),
    };

    /// <summary>
    /// The failure of an AX attribute write: only a refusal says nothing was sent. Any other answer may follow a write
    /// the app took, whose handler ran (one that replaced the element answers a gone element), so it counts as delivered.
    /// </summary>
    private static Failure WriteFailed(int error, string what) => Refuses(error) ? Refused(error, what) : Refused(error, what).AsDelivered();

    /// <summary>
    /// Refuses to send input once the caller gave up on the action: it was cancelled, or its deadline passed. The
    /// reads before an input can take long on a slow app, and input sent after the caller moved on would land unasked.
    /// </summary>
    internal static void Go(string what)
    {
        if (current is not { } running) return;
        if (running.Run.Cancelled) throw Failure.Refused(Codes.Timeout, $"{what}: the action was cancelled before its input was sent");
        if (running.Deadline.Expired) throw Failure.Refused(Codes.Timeout, $"{what}: the action's time ran out before its input was sent");
    }

    /// <summary>
    /// Whether the caller cancelled the running action. Unlike <see cref="Go"/>, a deadline that passed does not
    /// count: cleanup such as closing a menu runs past it, but never past a cancel, after which the caller has moved on.
    /// </summary>
    private static bool Cancelled() => current is { } running && running.Run.Cancelled;

    /// <summary>
    /// The failure for a read that failed before anything was sent: nothing reached the app. A read the app did not
    /// answer in time is a stall, which a retry may get past.
    /// </summary>
    internal static Failure Unread(int error, string what) => Windows.Unread(error, what);

    /// <summary>
    /// A read whose only failure that counts is a stall: the app did not answer in time, which says nothing about the
    /// answer and passes up as <see cref="Ax.CannotComplete"/>. Any other failure reads as no answer
    /// (<paramref name="answered"/> false).
    /// </summary>
    internal static int Stalled(int error, out bool answered)
    {
        answered = error == Ax.Success;
        return error == Ax.CannotComplete ? error : Ax.Success;
    }

    /// <summary>
    /// The element an attribute names, such as the app's focused element or key window. A read the app did not answer
    /// in time fails as a stall, which a retry may get past, never as focus that moved; any other failure reads as none.
    /// </summary>
    internal static Element? ElementAttribute(Element element, string name, string what) => Windows.ElementAttribute(element, name, what);

    /// <summary>Whether <paramref name="focused"/>, the app's focused window, holds <paramref name="window"/>'s focus (<see cref="Windows.HoldsFocus"/>). A stall fails as one.</summary>
    internal static bool Holds(Element focused, Element window, string what)
    {
        var error = Windows.HoldsFocus(focused, window, out var holds);
        return error == Ax.Success ? holds : throw Unread(error, what);
    }

    /// <summary>
    /// Whether an attribute can be set. A stall fails, so a busy app does not read as one whose control takes no
    /// input; any other failure reads as not settable.
    /// </summary>
    private static bool Settable(Element element, string name, string what)
    {
        var error = element.Settable(name, out var settable);
        if (error == Ax.CannotComplete) throw Unread(error, what);
        return error == Ax.Success && settable;
    }

    /// <summary>The actions an element takes. A stall, a gone element, or no permission fails; any other failure reads as none.</summary>
    private static string[] ActionNames(Element element, string what)
    {
        var error = element.Actions(out var names);
        if (error is Ax.CannotComplete or Ax.InvalidElement or Ax.ApiDisabled) throw Unread(error, what);
        return error == Ax.Success ? names : [];
    }

    /// <summary>
    /// Every element of an array attribute, however many it holds. A read the app did not answer fails: a list read in
    /// part cannot show an option is missing.
    /// </summary>
    private static Element[] All(Element element, string name, string what)
    {
        var countError = element.Count(name, out var listed);
        if (countError == Ax.CannotComplete) throw Unread(countError, what);
        // A count the element does not give: read up to a generous cap instead.
        var count = countError == Ax.Success ? Math.Max(listed, 1) : 4096;
        var error = element.Elements(name, count, out var elements);
        if (error == Ax.CannotComplete) throw Unread(error, what);
        return error == Ax.Success ? elements : [];
    }

    /// <summary>The element a ref names, checked to still exist.</summary>
    private static RefEntry Resolve(string reference)
    {
        var entry = Refs.Get(reference) ?? throw Failure.Refused(Codes.StaleRef, $"{reference} names no element of a recent snapshot");
        return entry.Element.Attribute("AXRole", out _) switch
        {
            Ax.InvalidElement => throw Failure.Refused(Codes.StaleRef, $"{reference}: the element no longer exists"),
            Ax.CannotComplete => throw Failure.Refused(Codes.AppUnresponsive, "the app did not answer in time").WithDetails(Failure.Retryable),
            _ => entry,
        };
    }

    /// <summary>
    /// The window an element was read in, which physical input and typing go through. A control of a status item (in
    /// its menu, or a popover it shows) is in none: it takes what accessibility sends to the element itself, and
    /// nothing else.
    /// </summary>
    private static Element WindowOf(RefEntry entry, string what) => entry.Home.StatusItems
        ? throw Failure.Refused(Codes.ActionNotSupported, $"the control belongs to a status item, in no window, and {what} goes through a window")
        : Windows.Find(entry.Pid, entry.Home.Window);

    /// <summary>Polls <paramref name="check"/> until it holds or the effect wait (bounded by the deadline) ends.</summary>
    private static bool Until(Deadline deadline, Func<bool> check)
    {
        var end = Deadline.Earlier(Deadline.In(EffectWait), deadline);
        while (true)
        {
            if (check()) return true;
            if (end.Left <= Poll) return check();
            Thread.Sleep(Poll);
        }
    }

    /// <summary>
    /// When the watch for an element going away ends: after <see cref="GoneWait"/>, and in time for the answer to
    /// reach the caller before the action's deadline. An answer that comes after it is cut off, and reads as an action
    /// that may have landed even when the app refused it.
    /// </summary>
    private static Deadline GoneWaitEnd(Deadline? deadline)
    {
        var end = Deadline.In(GoneWait);
        return deadline is { } limit ? Deadline.Earlier(end, limit.Minus(AnswerMargin)) : end;
    }

    /// <summary>
    /// Performs an AX action. Once the action is sent, an error answer cannot show that nothing happened, so the
    /// element is read again to tell (<see cref="Answered"/>).
    /// </summary>
    internal static void Perform(Element element, string action, string what)
    {
        Go(what);
        element.SetTimeout(BlockingActionSeconds);
        try
        {
            var error = element.Perform(action);
            if (error == Ax.Success) return;
            int? then;
            // "No such attribute" is watched too: a SwiftUI alert's button answers it once its press closed the alert.
            if (error != Ax.AttributeUnsupported && (Refuses(error) || error == Ax.InvalidElement))
            {
                then = null;
            }
            else if (error == Ax.CannotComplete)
            {
                // The app answers again or not: one read tells, and another would wait out the same stall.
                then = ErrorOf(element.Attribute("AXRole", out _));
            }
            else
            {
                // A press that closes what holds its element (a dismissed alert) can leave it readable a moment more.
                var end = GoneWaitEnd(current?.Deadline);
                while (true)
                {
                    then = ErrorOf(element.Attribute("AXRole", out _));
                    if (then == Ax.InvalidElement || end.Expired) break;
                    Thread.Sleep(Poll);
                }
            }

            Answered(error, then, what);
        }
        finally
        {
            element.SetTimeout(0);
        }

        static int? ErrorOf(int error) => error == Ax.Success ? null : error;
    }

    /// <summary>
    /// Errors with which the app refuses an action before taking it: no such action or attribute, no permission, a bad
    /// argument.
    /// </summary>
    private static bool Refuses(int error) => error is Ax.ActionUnsupported or Ax.AttributeUnsupported or Ax.NotImplemented or Ax.ApiDisabled or Ax.IllegalArgument;

    /// <summary>
    /// What an action's error answer means, from the error and a read of the element after it
    /// (<paramref name="then"/>, its error, <c>null</c> when the element still answers):
    /// refused outright: nothing reached the app;
    /// "no such attribute" with the element gone after: a SwiftUI alert's button answers so once its press closed the
    /// alert, so it landed; with the element unread after (the button's handler keeps the app busy), it may have landed;
    /// the element gone as the action was sent: the action may have closed what held it, so it may have landed;
    /// gone after: the action closed what held it (an alert's button, a panel's), so it landed;
    /// a timeout while the app still answers: the action opened a menu or a modal and runs inside the app's handler;
    /// a timeout the app does not answer after: it may never have taken the action, delivered but unverified;
    /// any other error: it may have landed, delivered but unverified. The caller reads the effect where it can.
    /// </summary>
    private static void Answered(int error, int? then, string what)
    {
        if (error == Ax.AttributeUnsupported && then == Ax.InvalidElement) return;
        if (error == Ax.AttributeUnsupported && then is not null) throw Refused(error, what).AsDelivered();
        if (Refuses(error)) throw Refused(error, what);
        if (error == Ax.InvalidElement) throw Failure.Unconfirmed(Codes.ActionFailed, $"{what}: the element went away as the action was sent");
        if (then == Ax.InvalidElement) return;
        if (error == Ax.CannotComplete && then is null) return;
        if (error == Ax.CannotComplete) throw Failure.Unconfirmed(Codes.AppUnresponsive, $"{what}: the app did not answer the action, or anything after it");
        throw Refused(error, what).AsDelivered();
    }

    /// <summary>
    /// The element's AX role and its role in the snapshot's vocabulary. A read the app did not answer in time fails as
    /// a stall, and a gone element as a stale ref, so either is retried rather than read as a control without the
    /// role; any other failure reads as none.
    /// </summary>
    private static (string AxRole, string Role) RoleOf(Element element, string what)
    {
        var error = element.Attributes(["AXRole", "AXSubrole"], out var values);
        // A stall is retried, and so is an element gone since it was resolved: the locator finds its replacement.
        if (error is Ax.CannotComplete or Ax.InvalidElement) throw Unread(error, what);
        var axRole = error == Ax.Success ? values[0].AsText ?? "" : "";
        var subrole = error == Ax.Success ? values[1].AsText : null;
        return (axRole, Roles.Role(axRole, subrole));
    }

    /// <summary>
    /// The state a box shows, read as the snapshot reads it, so a check confirms the state an observation would
    /// report: <c>1</c>, <c>true</c>, and <c>on</c> are checked, <c>0</c> and <c>off</c> unchecked, <c>2</c> and
    /// <c>mixed</c> mixed.
    /// </summary>
    private static int? ToggleState(Element element) => element.Attribute("AXValue", out var value) == Ax.Success ? Snapshot.ParseToggle(value) : null;

    /// <summary>The text a value attribute holds now.</summary>
    private static string? ValueText(Element element) => element.Attribute("AXValue", out var value) == Ax.Success ? value.Display : null;

    /// <summary>The element's center on screen.</summary>
    private static (double X, double Y) Center(Element element)
    {
        var frame = element.Frame ?? throw Failure.Refused(Codes.ActionFailed, "the element has no frame on screen");
        if (frame.Width <= 0.0 || frame.Height <= 0.0) throw Failure.Refused(Codes.ActionFailed, "the element has no area on screen");
        return (frame.X + frame.Width / 2.0, frame.Y + frame.Height / 2.0);
    }

    /// <summary>Brings the window forward and the app with it, for physical input. A sheet or an alert on it may take focus.</summary>
    internal static void Raise(int pid, Element window)
    {
        var app = Element.Application(pid);
        // Each write moves the focus: none goes once the caller gave up.
        Go("bring the window forward");
        app.SetBool("AXFrontmost", true);
        Go("bring the window forward");
        window.Perform("AXRaise");
        Go("bring the window forward");
        window.SetBool("AXMain", true);
        var deadline = Deadline.In(1_500);
        var error = Ax.Success;
        var forward = false;
        Until(deadline, () =>
        {
            error = Forward(app, window, out forward);
            return error == Ax.Success && forward;
        });
        // An app that did not answer in time may have come forward: no proof it did not, and a retry may get past it.
        if (error != Ax.Success) throw Unread(error, "bring the window forward");
        if (!forward) throw Failure.Refused(Codes.ActionFailed, "the window could not be brought forward");
    }

    /// <summary>Whether the app is frontmost with <paramref name="window"/> holding its focus. A stall fails as <see cref="Ax.CannotComplete"/>.</summary>
    private static int Forward(Element app, Element window, out bool forward)
    {
        forward = false;
        var error = Stalled(app.Attribute("AXFrontmost", out var frontmost), out var answered);
        if (error != Ax.Success) return error;
        if (!answered || frontmost.AsBool != true) return Ax.Success;
        error = Stalled(app.Attribute("AXFocusedWindow", out var focused), out answered);
        if (error != Ax.Success) return error;
        return answered && focused.AsElement is { } holder ? Windows.HoldsFocus(holder, window, out forward) : Ax.Success;
    }

    /// <summary>
    /// Waits within the action's budget for a control to be enabled, as an actionability wait does, and refuses it if
    /// it stays disabled: a disabled AppKit control may still offer AXPress and acknowledge it while ignoring it. A
    /// control with no enabled state goes at once.
    /// </summary>
    private static void Enabled(Element element, Deadline deadline, string what)
    {
        var refuseAt = deadline.Minus(AnswerMargin);
        while (true)
        {
            var error = element.Attribute("AXEnabled", out var value);
            if (error == Ax.Success && value.AsBool == false)
            {
                if (refuseAt.Left <= Poll) throw Failure.Refused(Codes.ActionFailed, "the control is disabled");
                Go(what);
                Thread.Sleep(Poll);
                continue;
            }

            if (error is Ax.CannotComplete or Ax.InvalidElement or Ax.ApiDisabled) throw Unread(error, what);
            return;
        }
    }

    /// <summary>
    /// Brings an element a scroll area holds out of view into view (<c>AXScrollToVisible</c>), and waits for it to
    /// show. An element already on screen gets nothing; one in a minimized window, one with no size, or one that
    /// cannot be scrolled, is refused, as an action on it would reach a control the user cannot. <c>true</c> when it
    /// scrolled the list.
    /// </summary>
    private static bool Reveal(Element element, Deadline deadline, string what)
    {
        var error = Snapshot.PlacementOf(element, out var placement);
        if (error != Ax.Success) throw Unread(error, what);
        switch (placement)
        {
            case Placement.Shown:
                return false;
            case Placement.Minimized:
                throw Failure.Refused(Codes.ActionFailed, "the element's window is minimized, so the user cannot reach it; restore the window first");
            case Placement.Collapsed:
                throw Failure.Refused(Codes.ActionFailed, "the element has no size on screen, so the user cannot reach it");
        }

        if (!ActionNames(element, what).Contains("AXScrollToVisible"))
        {
            throw Failure.Refused(Codes.ActionFailed, "the element is off screen and cannot be scrolled into view; scroll its list first");
        }

        Perform(element, "AXScrollToVisible", "scroll into view");
        // A list can replace a row's element as it scrolls the row in: the element is gone then, and no wait shows it.
        var gone = false;
        var shown = Until(deadline, () =>
        {
            var read = Snapshot.PlacementOf(element, out var now);
            if (read == Ax.Success) return now == Placement.Shown;
            if (read != Ax.InvalidElement) return false;
            gone = true;
            return true;
        });
        if (gone) throw Failure.Unconfirmed(Codes.StaleRef, "the list replaced the element as it scrolled it into view");
        if (shown) return true;
        throw Failure.Unconfirmed(Codes.ActionFailed, "the element is still off screen after it was scrolled into view");
    }

    /// <summary>
    /// What an action did once <see cref="Reveal"/> scrolled its list: the scroll moved the app's content, so a failure
    /// after it is no longer "nothing sent".
    /// </summary>
    private static T AfterScroll<T>(bool scrolled, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Failure failure) when (scrolled)
        {
            throw failure.AsDelivered();
        }
    }

    private static void AfterScroll(bool scrolled, Action work) => AfterScroll(scrolled, () =>
    {
        work();
        return true;
    });

    private static void Click(RefEntry entry, Deadline deadline)
    {
        var element = entry.Element;
        Enabled(element, deadline, "click");
        // The engine checked the node shows before the call; the wait above can outlast that, as the window minimizes
        // or a list scrolls meanwhile.
        var scrolled = Reveal(element, deadline, "click");
        AfterScroll(scrolled, () => ClickShown(entry, deadline));
    }

    /// <summary>Whether an accessibility role names a menu or pop-up button whose primary click opens a menu.</summary>
    internal static bool IsMenuButton(string axRole) => axRole is "AXPopUpButton" or "AXMenuButton";

    /// <summary>
    /// The primary AX action a click sends for <paramref name="axRole"/>, given the actions the element exposes. A menu
    /// or pop-up button that only offers <c>AXShowMenu</c> opens its menu through <c>AXShowMenu</c>.
    /// </summary>
    internal static string? ClickAction(string axRole, string[] names)
    {
        foreach (var name in (ReadOnlySpan<string>)["AXPress", "AXOpen", "AXConfirm"])
        {
            if (names.Contains(name)) return name;
        }

        return IsMenuButton(axRole) && names.Contains("AXShowMenu") ? "AXShowMenu" : null;
    }

    /// <summary>
    /// Whether any ancestor role up to the window is <c>AXWebArea</c>. Web controls with <c>aria-haspopup</c> map to
    /// <c>AXPopUpButton</c>/<c>AXMenuButton</c> and expose <c>AXShowMenu</c> for their context menu, never for opening
    /// a web dropdown.
    /// </summary>
    internal static bool HasWebAreaAncestor(Func<string?> nextParentRole)
    {
        for (var step = 0; step < 64; step++)
        {
            var role = nextParentRole();
            if (role is "AXWebArea") return true;
            if (role is null or "AXWindow" or "AXApplication") return false;
        }

        return false;
    }

    /// <summary>Whether <paramref name="element"/> sits inside an <c>AXWebArea</c>.</summary>
    private static bool InWebArea(Element element)
    {
        var cursor = element.ElementOf("AXParent");
        return HasWebAreaAncestor(() =>
        {
            if (cursor is not { } parent) return null;
            cursor = parent.ElementOf("AXParent");
            return parent.Text("AXRole") ?? "";
        });
    }

    /// <summary>Whether <paramref name="element"/> exposes an open <c>AXMenu</c> or <c>AXPopover</c> child, or reports <c>AXExpanded</c>.</summary>
    private static bool ShowsPopupChild(Element element) =>
        element.Boolean("AXExpanded") == true
        || (element.Elements("AXChildren", 32, out var children) == Ax.Success && Array.Exists(children, child => child.Text("AXRole") is "AXMenu" or "AXPopover"));

    /// <summary>
    /// Whether a click on <paramref name="axRole"/> that sent <paramref name="primary"/> without opening a menu should
    /// fall back to <c>AXShowMenu</c>. Only native (non-<c>AXWebArea</c>) menu/pop-up buttons that were closed beforehand
    /// and also expose <c>AXShowMenu</c> fall back: ordinary toolbar <c>AXButton</c>s expose it for toolbar
    /// customization, and web <c>aria-haspopup</c> buttons expose it for their context menu.
    /// </summary>
    internal static bool ShouldFallbackToShowMenu(string axRole, string primary, string[] names, bool alreadyOpen, bool inWebArea) =>
        IsMenuButton(axRole) && primary != "AXShowMenu" && !alreadyOpen && !inWebArea && names.Contains("AXShowMenu");

    /// <summary>
    /// Resolves the <c>AXShowMenu</c> fallback after <c>AXPress</c> acknowledged a menu-button click without opening a
    /// menu. If <c>AXShowMenu</c> failed and no menu opened, fails unconfirmed since <c>AXPress</c> already ran.
    /// </summary>
    internal static void FallbackShowMenuOutcome(Action showMenu, Func<bool> menuShown)
    {
        try
        {
            showMenu();
        }
        catch (Failure failure)
        {
            if (!menuShown()) throw failure.AsDelivered();
        }
    }

    /// <summary><see cref="Go"/> as an answer rather than a failure: whether input may still be sent.</summary>
    private static bool MayGo(string what)
    {
        try
        {
            Go(what);
            return true;
        }
        catch (Failure)
        {
            return false;
        }
    }

    /// <summary>
    /// Records that <paramref name="entry"/>'s window (if any) is about to receive input, optionally on
    /// <paramref name="control"/>, so any detached popup menu opened by that input is attributed to it.
    /// </summary>
    private static void RecordEntryAction(RefEntry entry, Element? control)
    {
        if (!entry.Home.StatusItems) Windows.RecordWindowAction(entry.Pid, entry.Home.Window, control);
    }

    /// <summary><see cref="Click"/> on an element that shows.</summary>
    private static void ClickShown(RefEntry entry, Deadline deadline)
    {
        var element = entry.Element;
        var (axRole, role) = RoleOf(element, "click");
        // A tap on a text field puts the keyboard there. AppKit's password field also offers AXConfirm, which the
        // action choice below would send in its place, leaving the keyboard in the field before.
        if (role == "textfield" && Settable(element, "AXFocused", "click"))
        {
            Focus(entry, deadline);
            return;
        }

        var inStatusItems = entry.Home.StatusItems;
        if (inStatusItems && axRole == "AXMenuBarItem")
        {
            ClickStatusItem(element, entry.Pid, deadline);
            return;
        }

        var names = ActionNames(element, "click");
        if (ClickAction(axRole, names) is { } action)
        {
            var opensMenu = IsMenuButton(axRole);
            // Only a press that opens a menu waits for it, so only it counts the open menus, a read of every window there is.
            var alreadyOpen = opensMenu && ((CurrentMenu(element, out var open0) == Ax.Success && open0 is not null) || ShowsPopupChild(element));
            var allowFallback = ShouldFallbackToShowMenu(axRole, action, names, alreadyOpen, false) && !InWebArea(element);
            int? before = opensMenu ? Windows.OpenMenus(entry.Pid) : null;
            int? beforeRegular = allowFallback ? Windows.MenuWindowsAndRegular(entry.Pid).Regular.Count : null;
            // A press on an item of a status menu changes what is open: it closes the menu, or shows the item's submenu.
            // Hosted status items (MenuBarAgent) draw their menu window under the host's PID, not the target app's.
            (int Pid, int Open)? pickedFrom = null;
            if (inStatusItems && axRole == "AXMenuItem")
            {
                var pid = element.Pid ?? entry.Pid;
                var open = Windows.OpenMenus(pid);
                if (open > 0) pickedFrom = (pid, open);
            }

            Go("click");
            RecordEntryAction(entry, element);
            Perform(element, action, "click");
            if (before is { } count)
            {
                if (!allowFallback)
                {
                    Shown(entry.Pid, element, count, deadline);
                }
                else
                {
                    bool Opened() =>
                        IsShown(entry.Pid, element, count)
                        || ShowsPopupChild(element)
                        || Windows.MenuWindowsAndRegular(entry.Pid).Regular.Count > beforeRegular;

                    if (!Until(Deadline.Earlier(deadline, Deadline.In(MenuFallbackWait)), Opened) && MayGo("click") && !Opened())
                    {
                        FallbackShowMenuOutcome(() => Perform(element, "AXShowMenu", "click"), () => IsShown(entry.Pid, element, count));
                        Shown(entry.Pid, element, count, deadline);
                    }
                }
            }

            if (!entry.Home.StatusItems) Windows.BindOpenMenus(entry.Pid);
            if (pickedFrom is { } picked) Settled(picked.Pid, picked.Open, deadline);
            return;
        }

        // An NSTableView's row is selected through its table (`AXSelectedRows`), and a cell in a row through that row:
        // neither takes a press, and the row's own `AXSelected` may not be writable.
        Element? row = null;
        if (role is "row" or "treeitem")
        {
            row = element;
        }
        else if (role == "cell" && element.ElementOf("AXParent") is { } parent && parent.Text("AXRole") is "AXRow" or "AXOutlineRow")
        {
            row = parent;
        }

        if (row is not null)
        {
            var list = row.ElementOf("AXParent");
            if (ChooseRow(entry, list, row, deadline, "the row did not become selected")) return;
        }

        if (role is "cell" or "option" or "tab" && Settable(element, "AXSelected", "click"))
        {
            Go("select");
            RecordEntryAction(entry, element);
            var written = element.SetBool("AXSelected", true);
            if (written != Ax.Success) throw WriteFailed(written, "select");
            if (Until(deadline, () => element.Boolean("AXSelected") == true)) return;
            throw Failure.Unconfirmed(Codes.ActionFailed, "the element did not become selected");
        }

        if (Roles.TakesText(role) && Settable(element, "AXFocused", "click"))
        {
            Focus(entry, deadline);
            return;
        }

        throw Failure.Refused(Codes.ActionNotSupported, $"this {role} takes no click through accessibility");
    }

    private static void Focus(RefEntry entry, Deadline deadline)
    {
        var element = entry.Element;
        // A stall before the write is no proof the element lacks focus: nothing is sent, and a retry may get past it.
        var error = HoldsKeyboard(element, out var holds);
        if (error != Ax.Success) throw Unread(error, "focus");
        if (holds) return;
        Go("focus");
        RecordEntryAction(entry, null);
        // A focus write that failed after the app took it (a focus handler that replaced the element) may have run its
        // handlers: only a refusal shows nothing was sent, as for `SetValue`.
        var written = element.SetBool("AXFocused", true);
        if (written != Ax.Success) throw WriteFailed(written, "focus");
        Until(deadline, () =>
        {
            error = HoldsKeyboard(element, out holds);
            return error == Ax.Success && holds;
        });
        if (error != Ax.Success) throw Failure.Unconfirmed(Codes.AppUnresponsive, "focus: the app did not answer in time after the element was focused");
        if (!holds) throw Failure.Unconfirmed(Codes.ActionFailed, "focus: the element did not take keyboard focus");
    }

    /// <summary>
    /// Whether the element holds the keyboard. The app's focused element is the one source, as the snapshot reads it:
    /// a table's cell reports the table's focus as its own <c>AXFocused</c>.
    /// </summary>
    private static int HoldsKeyboard(Element element, out bool holds)
    {
        holds = false;
        if (element.Pid is { } pid)
        {
            var error = Stalled(Element.Application(pid).Attribute("AXFocusedUIElement", out var focused), out var answered);
            if (error != Ax.Success) return error;
            holds = answered && focused.AsElement is { } holder && holder.Equals(element);
            return Ax.Success;
        }

        var own = Stalled(element.Attribute("AXFocused", out var value), out var read);
        if (own != Ax.Success) return own;
        holds = read && value.AsBool == true;
        return Ax.Success;
    }

    /// <summary>
    /// Runs <paramref name="work"/> as the action <paramref name="inputId"/> names: until it returns, every input it
    /// sends first checks that the action was not cancelled and is still in time (<see cref="Go"/>).
    /// </summary>
    internal static T Guarded<T>(uint? inputId, Deadline deadline, Func<T> work)
    {
        var run = Runs.Start(inputId);
        current = (run, deadline);
        try
        {
            return work();
        }
        finally
        {
            current = null;
            run.Dispose();
        }
    }

    internal static void Guarded(uint? inputId, Deadline deadline, Action work) => Guarded(inputId, deadline, () =>
    {
        work();
        return true;
    });

    /// <summary>Runs one action on the element <paramref name="reference"/> names.</summary>
    internal static void Act(string reference, ActionRequest action, uint? inputId, Deadline deadline) =>
        Guarded(inputId, deadline, () => Run(reference, action, deadline));

    private static void Run(string reference, ActionRequest action, Deadline deadline)
    {
        var entry = Resolve(reference);
        var element = entry.Element;
        switch (action.Kind)
        {
            case ActionKind.Click:
                Click(entry, deadline);
                break;
            // A press on a disabled control is acknowledged and ignored: each wait for it to be enabled, as a tap
            // does. A hover presses nothing, so it goes to a disabled control too.
            case ActionKind.DoubleClick:
                Enabled(element, deadline, "double click");
                Physical(entry, Pointer.Click(false, 2));
                break;
            case ActionKind.Hover:
                Physical(entry, Pointer.Move);
                break;
            case ActionKind.RightClick:
                Enabled(element, deadline, "right click");
                // Refused before the scroll below, which would move the list for nothing.
                if (!ActionNames(element, "right click").Contains("AXShowMenu"))
                {
                    throw Failure.Refused(Codes.ActionNotSupported, "this element has no context menu");
                }

                var scrolled = Reveal(element, deadline, "right click");
                AfterScroll(scrolled, () => Go("right click"));
                var menuPid = element.Pid ?? entry.Pid;
                var before = Windows.OpenMenus(menuPid);
                RecordEntryAction(entry, element);
                AfterScroll(scrolled, () => Perform(element, "AXShowMenu", "right click"));
                Shown(menuPid, null, before, deadline);
                if (!entry.Home.StatusItems) Windows.BindOpenMenus(entry.Pid);
                break;
            case ActionKind.Focus:
                Focus(entry, deadline);
                break;
            case ActionKind.Clear:
                SetValue(element, "", deadline);
                break;
            case ActionKind.Check:
                Check(element, action.Wanted, deadline);
                break;
            case ActionKind.ScrollTo:
                Reveal(element, deadline, "scroll into view");
                break;
            case ActionKind.SetValue:
                SetValue(element, action.Text, deadline);
                break;
            case ActionKind.SelectAll:
                SelectAll(element, deadline);
                break;
            case ActionKind.Select:
                Select(entry, action.Text, deadline);
                break;
            case ActionKind.Scroll:
                Scroll(element, action.Direction, action.Pages);
                break;
            case ActionKind.Type:
                TypeText(entry, action.Text, action.Physical, deadline);
                break;
        }
    }

    /// <summary>
    /// Presses a key combo into a window of <paramref name="pid"/>. Without physical input the key goes to the
    /// process, which hands it to its key window: the window must be that one. With it, the window comes forward
    /// first. No key goes out once <paramref name="inputId"/> was cancelled or <paramref name="deadline"/> passed.
    /// With <paramref name="focused"/>, the key goes only while the element that ref names holds the app's focus: a
    /// window that came forward can open a sheet that takes it, and a locator's key must reach its own control.
    ///
    /// Without physical input and with <paramref name="edits"/> on, Select All, Copy, Cut, and Paste into an app in
    /// the background are done on its focused text through accessibility (<see cref="InBackground"/>), since AppKit
    /// disables their menu items there. Paste inserts the text <paramref name="edits"/> names, what the session
    /// copied last. Answers the text a Copy or Cut took that way. An edit done so sends no key and never calls
    /// <paramref name="beforeSend"/>, so it leaves the clipboard alone.
    ///
    /// <paramref name="beforeSend"/> runs once the menu scan passed, before the last checks on the app, and again
    /// after them, before the key; either call can refuse the key.
    /// </summary>
    internal static string? Press(int pid, uint window, string combo, bool physical, string? focused, BackgroundEdits edits, uint? inputId, Deadline deadline, Action beforeSend)
    {
        var parsed = Input.ParseCombo(combo);
        return Guarded(inputId, deadline, () =>
        {
            var element = Windows.Find(pid, window);
            var control = focused is null
                ? null
                : Refs.Get(focused) ?? throw Failure.Refused(Codes.StaleRef, $"{focused} names no element of a recent snapshot");
            Route route;
            if (physical)
            {
                Raise(pid, element);
                route = Route.Physical;
            }
            else
            {
                if (edits.On && EditOf(parsed) is { } edit && !Frontmost(pid))
                {
                    // The edit acts on the focused text, which must be in the window the key is for.
                    KeyWindow(pid, element);
                    if (InBackground(pid, element, edit, control?.Element, edits.Paste, deadline, out var copied)) return copied;
                }

                // Before the focus checks: the menu scan takes time, in which a sheet can open and take the key.
                BackgroundShortcut(pid, parsed, deadline);
                KeyWindow(pid, element);
                route = Route.Process(pid);
            }

            // After the menu scan, which can take a second, and before the window, focus, and frontmost reads, so the
            // last check on the app still comes right before the key: the hook can take a while. It runs again after
            // those reads. A press cancelled or out of time by now, as one that waited for another Copy's turn, reads
            // no clipboard.
            Go("press");
            beforeSend();
            // A key sent as physical input goes to whatever app is frontmost: the user may have switched apps since
            // the raise, while the app still names its own focused control. The window check waits on the app, so it
            // comes first.
            if (physical) KeyWindow(pid, element);
            // The control a locator's key is for must hold the app's focus, read after the window check: a sheet that
            // opened during it took the focus, and its default button would take the key.
            if (control is not null && !Same(ElementAttribute(Element.Application(pid), "AXFocusedUIElement", "press"), control.Element))
            {
                throw Failure.Refused(Codes.ActionFailed, "the control lost keyboard focus before the key was sent, so nothing was sent");
            }

            // The frontmost check is the last read before a physical key, so a switch to another app is still caught.
            if (physical && !Frontmost(pid))
            {
                throw Failure.Refused(Codes.ActionFailed, "another app came forward before the key was sent, so nothing was sent");
            }

            // Again after the last reads, before the cancellation and deadline check: a read only, so nothing slow
            // comes between the last check on the app and the key.
            beforeSend();
            Go("press");
            Windows.RecordWindowAction(pid, window, null);
            try
            {
                Input.Press(parsed, route);
            }
            catch (Failure failure)
            {
                throw failure.AsDelivered();
            }

            return (string?)null;
        });
    }

    /// <summary>
    /// Whether a shortcut whose menu <paramref name="item"/> the scan read as disabled is still refused, read again
    /// just before the refusal: the app may have come to the front, or enabled the item, while the scan read the rest
    /// of the menu bar. Only an app that reads as in the background, with the item read as disabled, is refused; a
    /// read that fails sends the key.
    /// </summary>
    private static bool StillRefused(int pid, Element item)
    {
        return Read(Element.Application(pid), "AXFrontmost") == false && Read(item, "AXEnabled") == false;

        static bool? Read(Element element, string name)
        {
            element.SetTimeout(RecheckSeconds);
            var value = element.Boolean(name);
            element.SetTimeout(0);
            return value;
        }
    }

    /// <summary>
    /// When the menu scan of a press that starts now ends: after <see cref="MenuScan"/>, and
    /// <see cref="SendReserve"/> before the press's <paramref name="deadline"/>, so a scan that uses all its time
    /// still leaves the key time to go out. With less than that left, the scan reads nothing and the key is sent.
    /// </summary>
    private static Deadline MenuScanEnd(Deadline deadline) => Deadline.Earlier(Deadline.In(MenuScan), deadline.Minus(SendReserve));

    /// <summary>
    /// Refuses a shortcut the app would ignore: one whose menu item is disabled while the app is in the background, as
    /// AppKit disables the items that act on a window's content (Bold, Close, Save) in an app with no key window. The
    /// key would still arrive, and the press would succeed with no effect.
    /// </summary>
    private static void BackgroundShortcut(int pid, Combo combo, Deadline deadline)
    {
        if (combo.MenuEquivalent() is not { } equivalent) return;
        if (Frontmost(pid)) return;
        // The scan only explains a key: it gets a bounded share of the budget, and the key goes out unexplained after it.
        if (FindMenuItem(pid, equivalent.Character, equivalent.Modifiers, MenuScanEnd(deadline)) is not { Enabled: false } item) return;
        if (!StillRefused(pid, item.Element)) return;
        var details = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(details))
        {
            writer.WriteStartObject();
            writer.WriteString("cause"u8, "menu_item_disabled_in_background"u8);
            writer.WriteStartArray("menuItem"u8);
            foreach (var title in item.Path) writer.WriteStringValue(title);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        throw Failure.Refused(
            Codes.ActionFailed,
            $"the shortcut's menu item \"{string.Join(" › ", item.Path)}\" is disabled while the app is in the background, so the key would do nothing; nothing was sent. Bring the app to the front (open it headed, or with physicalInput) and press again")
            .WithDetails(System.Text.Encoding.UTF8.GetString(details.WrittenSpan));
    }

    /// <summary>Whether the app is the frontmost one. A read the app did not answer in time is a stall.</summary>
    private static bool Frontmost(int pid)
    {
        var error = Element.Application(pid).Attribute("AXFrontmost", out var value);
        if (error == Ax.CannotComplete) throw Unread(error, "read whether the app is frontmost");
        return error == Ax.Success && value.AsBool == true;
    }

    /// <summary>
    /// Refuses unless <paramref name="window"/> is the app's key window, or holds the focused sheet or alert: a key or
    /// text sent to the app goes to its key window, and would land in another one.
    /// </summary>
    private static void KeyWindow(int pid, Element window)
    {
        if (ElementAttribute(Element.Application(pid), "AXFocusedWindow", "read the app's key window") is { } focused
            && Holds(focused, window, "read the app's key window"))
        {
            return;
        }

        throw Failure.Refused(Codes.ActionFailed, "the window is not the app's key window, so a key sent to the app would land elsewhere")
            .WithDetails("{\"cause\":\"exact_window_focus_unconfirmed\"}");
    }

    /// <summary>
    /// Brings a window of <paramref name="pid"/> forward, only while <paramref name="inputId"/> is not cancelled and
    /// <paramref name="deadline"/> has not passed: finding the window can wait on the app, and the caller may have
    /// moved on by then.
    /// </summary>
    internal static void FocusWindow(int pid, uint window, uint? inputId, Deadline deadline) => Guarded(inputId, deadline, () =>
    {
        // A call given up on before it began reads nothing either.
        Go("bring the window forward");
        Raise(pid, Windows.Find(pid, window));
    });

    /// <summary>
    /// Closes a window of <paramref name="pid"/> as its close button does, and waits for it to leave the app's
    /// windows. A window that asks before it closes (unsaved changes) stays open: the press landed, and the failure
    /// says so.
    /// </summary>
    internal static void CloseWindow(int pid, uint window, uint? inputId, Deadline deadline) => Guarded(inputId, deadline, () =>
    {
        // A call given up on before it began reads nothing either.
        Go("close the window");
        var element = Windows.Find(pid, window);
        var button = element.ElementOf("AXCloseButton") ?? throw Failure.Refused(Codes.ActionNotSupported, "the window has no close button");
        if (button.Boolean("AXEnabled") == false)
        {
            throw Failure.Refused(Codes.ActionFailed, "the window's close button is disabled, as it is while a sheet is open on the window");
        }

        // A press that closes its own window may answer with an error: the window lists tell whether it closed.
        Failure? pressed = null;
        try
        {
            Perform(button, "AXPress", "close the window");
        }
        catch (Failure failure)
        {
            pressed = failure;
        }

        if (Until(deadline, () => Windows.Closed(pid, window))) return;
        if (pressed is not null) throw pressed;
        throw Failure.Unconfirmed(Codes.ActionFailed, "the window stayed open after its close button was pressed; it may be asking to save its changes");
    });
}
