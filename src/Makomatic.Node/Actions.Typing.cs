namespace Makomatic.Internal;

/// <summary>Typing a text key by key into a field or window, each key only while the keyboard is still where typing began.</summary>
internal static partial class Actions
{
    /// <summary>How often the wait for a typed key reads the field.</summary>
    private static readonly TimeSpan KeyPoll = TimeSpan.FromMilliseconds(2);

    /// <summary>The longest wait for the app to take a typed key before the next one goes, in milliseconds.</summary>
    private const double KeySettle = 250;

    /// <summary>The wait after a typed key when the field's length cannot be read, so its effect cannot be seen, in milliseconds.</summary>
    private const double KeySettleUnread = 30;

    /// <summary>Maximum ancestor hops when an element reports no <c>AXWindow</c> attribute and ownership is checked via <c>AXParent</c>.</summary>
    private const int MaxWindowParentHops = 64;

    /// <summary>Types text into the focused element <paramref name="entry"/> names.</summary>
    private static void TypeText(RefEntry entry, string text, bool physical, Deadline deadline)
    {
        var window = WindowOf(entry, "typing");
        new Typing(entry.Pid, entry.Home.StatusItems ? null : entry.Home.Window, window, entry.Element, physical, deadline).Send(text);
    }

    /// <summary>
    /// Types text into a window of <paramref name="pid"/> without naming a focused control, for apps such as
    /// Calculator whose window takes keystrokes with no focused accessibility element.
    /// </summary>
    internal static void TypeWindow(int pid, uint windowId, string text, bool physical, uint? inputId, Deadline deadline) => Guarded(inputId, deadline, () =>
    {
        // A call given up on before it began reads nothing either.
        Go("type");
        var window = Windows.Find(pid, windowId);
        new Typing(pid, windowId, window, null, physical, deadline).Send(text);
    });

    /// <summary>
    /// Whether <paramref name="expected"/> holds the app's keyboard focus, as the snapshot reads it:
    /// <c>AXFocusedUIElement</c> (<paramref name="appFocused"/>) is authoritative whenever the app supplies one; only
    /// when the app supplies none does <paramref name="expected"/>'s own <c>AXFocused</c> decide.
    /// </summary>
    private static bool ElementHoldsFocus(Element expected, Element? appFocused)
    {
        if (appFocused is not null) return appFocused.Equals(expected);
        var error = Stalled(expected.Attribute("AXFocused", out var value), out var answered);
        if (error != Ax.Success) throw Unread(error, "type");
        return answered && value.AsBool == true;
    }

    /// <summary>
    /// Whether an accessibility element explicitly reports itself disabled (<c>AXEnabled == false</c>). A stall fails
    /// so a busy app does not look enabled; any other read failure treats the element as enabled.
    /// </summary>
    private static bool IsDisabled(Element element)
    {
        var error = Stalled(element.Attribute("AXEnabled", out var value), out var answered);
        if (error != Ax.Success) throw Unread(error, "type");
        return answered && value.AsBool == false;
    }

    /// <summary>What an element holds, in characters, as the app answers it: a change says the app took the key sent last.</summary>
    private static double? TypedLength(Element element) =>
        element.Attribute("AXNumberOfCharacters", out var count) == Ax.Success && count.Kind == AxKind.Number ? count.A : null;

    /// <summary>One run of typing into a window of an app: what the keys go to, and what was seen of the keys sent so far.</summary>
    private sealed class Typing(int pid, uint? windowId, Element window, Element? element, bool physical, Deadline deadline)
    {
        /// <summary>
        /// The window that held the keyboard when typing began. When the read before the first key found none, it is
        /// pinned to the first focused window confirmed, so a sheet opened by an earlier key cannot pass through its
        /// parent (while a sheet already focused before the first key stays allowed).
        /// </summary>
        private Element? typingIn;

        /// <summary>
        /// The element that held the keyboard when the last key went, and its length then; unset before the first key.
        /// It is the field typing began in until a Tab, or a code field's next box, takes the keys within the window.
        /// </summary>
        private (Element? Target, double? Count)? sentTo;

        /// <summary>
        /// Set once a key showed no change in its whole wait: a field that drops or caps characters would spend the
        /// wait on every key after it, so the rest get the short one.
        /// </summary>
        private bool quiet;

        private Element App => Element.Application(pid);

        public void Send(string text)
        {
            // Text sent to the app goes to its key window, which must be the one the field is in, as for `Press`.
            if (!physical) KeyWindow(pid, window);
            // The app owns focus: typing goes into the field that holds it (or the window when none is named) and never
            // moves focus back to it (a delete's handler, or a window coming forward, may have moved it on).
            Route route;
            if (physical)
            {
                Raise(pid, window);
                route = Route.Physical;
            }
            else
            {
                route = Route.Process(pid);
            }

            // Each key goes only while the window that held the keyboard when typing began still does: a Return that
            // opened another window, a sheet on this one included, or another app must not take the rest of the text
            // with it. A field in a sheet that was there from the start keeps its sheet. Read before the field's own
            // check, so a window a focus handler opens after it shows as a change at the first key, and one it opened
            // before fails that check. If this initial read finds none, `HoldsTypingWindow` pins the exact window
            // confirmed on the first key so later keys cannot fall back to parent-window matching for a newly opened
            // sheet.
            typingIn = ElementAttribute(App, "AXFocusedWindow", "type");
            if (typingIn is not null && !Holds(typingIn, window, "type"))
            {
                throw Failure.Refused(Codes.ActionFailed, "another window took the keyboard before typing began, so nothing was typed");
            }

            // Coming forward can run a handler that opens a sheet or another window, and the app can move focus on:
            // the keys would then go there. When typing targets a specific control, it must hold the app's focus
            // before the first key; whenever a native focused element exists, verify it belongs to the target window
            // (not another window or a status-item popover) and is enabled even when typing through the window (for
            // example below `maxDepth`).
            var initialFocus = ElementAttribute(App, "AXFocusedUIElement", "type");
            if (element is not null && !ElementHoldsFocus(element, initialFocus))
            {
                throw Failure.Refused(Codes.ActionFailed, "the field lost keyboard focus before typing began, so nothing was typed");
            }

            if (initialFocus is not null && !InWindow(initialFocus))
            {
                throw Failure.Refused(Codes.ActionFailed, "the control that has keyboard focus belongs to another window or status item; nothing was typed");
            }

            if ((initialFocus ?? element) is { } first && IsDisabled(first))
            {
                throw Failure.Refused(Codes.ActionFailed, "the control that has keyboard focus is disabled; nothing was typed");
            }

            if (current is not { } running) throw Failure.Refused(Codes.Internal, "type ran outside an action");
            Input.TypeText(text, route, running.Run, deadline, Still, () => TakenLast(sentTo));
        }

        /// <summary>
        /// A key posted to the app is in its queue, not yet handled: wait until the element it went to shows it, or
        /// focus moved, so a window the key opened (a handler on the text, a Return) holds the keyboard by the time
        /// the next check reads it, and the text has landed by the time typing answers.
        /// </summary>
        private void TakenLast((Element? Target, double? Count)? last)
        {
            if (last is not var (target, before)) return;
            var settle = Deadline.Earlier(deadline, Deadline.In(quiet ? KeySettleUnread : KeySettle));
            if (target is null || before is not { } count)
            {
                var left = settle.Left;
                Thread.Sleep(left < TimeSpan.FromMilliseconds(KeySettleUnread) ? left : TimeSpan.FromMilliseconds(KeySettleUnread));
                return;
            }

            // A fine poll of its own: the app takes a key within a millisecond or two, and `Until`'s coarse one would
            // add its whole interval to every key.
            var seen = Taken();
            while (!seen && !settle.Expired)
            {
                Thread.Sleep(KeyPoll);
                seen = Taken();
            }

            if (!seen) quiet = true;

            bool Taken()
            {
                if (TypedLength(target) is not { } now || now != count) return true;
                return App.ElementOf("AXFocusedUIElement") is { } focused ? !focused.Equals(target) : target.Boolean("AXFocused") == false;
            }
        }

        /// <summary>
        /// Checks, before a key, that the keyboard is still where typing began, and notes what the key goes to. It
        /// throws to stop the typing.
        /// </summary>
        private void Still()
        {
            var last = sentTo;
            var first = last is null;
            TakenLast(last);
            // The element the key will reach, read before the checks below, so nothing reads the app between them and
            // the key: focus that moves while they run is caught by them, not followed. A stall fails the check so a
            // busy app never looks enabled or focused, and a control that disables itself (or takes focus while
            // disabled) after an earlier key stops typing before the next key goes.
            var appFocused = FocusedChecked();
            if (first && element is not null && !ElementHoldsFocus(element, appFocused))
            {
                throw Failure.Refused(Codes.ActionFailed, "the field lost keyboard focus before typing began, so nothing was typed");
            }

            var target = LiveTarget(appFocused);
            var count = target is null ? null : TypedLength(target);
            if (target is not null)
            {
                if (!InWindow(target))
                {
                    throw Failure.Refused(Codes.ActionFailed, first
                        ? "the control that has keyboard focus belongs to another window or status item; nothing was typed"
                        : "typing stopped: keyboard focus moved to another window or status item");
                }

                if (IsDisabled(target)) throw Failure.Refused(Codes.ActionFailed, "the control that has keyboard focus is disabled");
            }

            var focused = ElementAttribute(App, "AXFocusedWindow", "type");
            var held = HoldsTypingWindow(focused);
            var forward = !physical || Frontmost(pid);
            if (!held || !forward) throw LostKeyboard();
            if (first || element is null)
            {
                // Re-read focus after `AXFocusedWindow` (which waits on the app): before the first key a handler may
                // have moved focus to another field, and on the window-only path a disabled or foreign-window control
                // may have taken focus during the window read.
                var confirmed = FocusedChecked();
                var next = ConfirmLiveTarget(first, target, confirmed, out var changed);
                target = next;
                if (changed)
                {
                    var rechecked = ElementAttribute(App, "AXFocusedWindow", "type");
                    if (!HoldsTypingWindow(rechecked)) throw LostKeyboard();
                    count = target is null ? null : TypedLength(target);
                }

                // Those reads wait on the app too, and a physical key goes to whatever app is frontmost: the frontmost
                // check is the last read before it, as for `Press`, so another app that came forward meanwhile is
                // still caught.
                if (physical && !Frontmost(pid))
                {
                    throw Failure.Refused(Codes.ActionFailed, first
                        ? "another app came forward before typing began, so nothing was typed"
                        : "typing stopped: the window lost the keyboard to another window or app");
                }
            }

            if (first && windowId is { } id)
            {
                Go("type");
                Windows.RecordWindowAction(pid, id, null);
            }

            sentTo = (target, count);
        }

        private Failure LostKeyboard() =>
            Failure.Refused(Codes.ActionFailed, $"typing stopped: {(element is not null ? "the field's window" : "the window")} lost the keyboard to another window or app");

        /// <summary>The app's focused element, for a check a key waits on: a stall fails it, as a retry may get past it, never as focus that moved.</summary>
        private Element? FocusedChecked() => ElementAttribute(App, "AXFocusedUIElement", "type");

        /// <summary>
        /// Which element will receive the next keystroke. When the app supplies <c>AXFocusedUIElement</c>, that
        /// element (so <c>Tab</c> within the window is followed and <c>AXEnabled</c> is checked on the new control).
        /// When the app supplies none and typing targeted a specific control, that control must still report
        /// <c>AXFocused == true</c>; if it lost focus, typing stops rather than sending keys to an unverified control.
        /// </summary>
        private Element? LiveTarget(Element? appFocused)
        {
            if (appFocused is not null) return appFocused;
            if (element is null) return null;
            return ElementHoldsFocus(element, null)
                ? element
                : throw Failure.Refused(Codes.ActionFailed, "typing stopped: the control lost keyboard focus and the app reports no focused element");
        }

        /// <summary>
        /// Whether <paramref name="focused"/>, the app's focused window, still holds the window typing began in,
        /// pinning <see cref="typingIn"/> to the first confirmed focused window when the read before the first key
        /// found none.
        /// </summary>
        private bool HoldsTypingWindow(Element? focused)
        {
            if (typingIn is not null) return focused is not null && focused.Equals(typingIn);
            if (focused is null || !Holds(focused, window, "type")) return false;
            typingIn = focused;
            return true;
        }

        /// <summary>
        /// Whether <paramref name="candidate"/>, a window element owning a focused control, belongs to the target
        /// window (and the pinned <see cref="typingIn"/> window once confirmed). When typing began in a sheet,
        /// controls inside that sheet may report either the sheet or its parent window as their <c>AXWindow</c>.
        /// </summary>
        private bool MatchesTargetWindow(Element candidate)
        {
            if (typingIn is not null) return candidate.Equals(typingIn) || candidate.Equals(window);
            return candidate.Equals(window) || Holds(candidate, window, "type");
        }

        /// <summary>
        /// Whether <paramref name="live"/>, a native focused element, belongs to the window (or its pinned
        /// <see cref="typingIn"/> sheet). Checks identity with the target window first, then <c>AXWindow</c>, and only
        /// when <c>AXWindow</c> is absent walks <c>AXParent</c> up to <see cref="MaxWindowParentHops"/> so elements in
        /// another window or a status-item popover (under <c>AXExtrasMenuBar</c>, in no window) are refused.
        /// </summary>
        private bool InWindow(Element live)
        {
            if (live.Equals(window) || (typingIn is not null && live.Equals(typingIn))) return true;
            if (ElementAttribute(live, "AXWindow", "type") is { } owner) return MatchesTargetWindow(owner);
            var node = live;
            for (var hop = 0; hop < MaxWindowParentHops; hop++)
            {
                if (ElementAttribute(node, "AXParent", "type") is not { } parent) return false;
                if (parent.Equals(window) || (typingIn is not null && parent.Equals(typingIn))) return true;
                if (parent.Equals(node)) return false;
                node = parent;
            }

            return false;
        }

        /// <summary>
        /// Revalidates the focused control after <c>AXFocusedWindow</c> is read. On the first key, a named control
        /// must still hold focus and any live target is rechecked for window ownership and disabled state; on later
        /// keys of window-only typing, a control that took focus during the window read is checked for window
        /// ownership and disabled state and replaces <paramref name="previous"/>.
        /// </summary>
        private Element? ConfirmLiveTarget(bool firstKey, Element? previous, Element? confirmed, out bool changed)
        {
            Element? next;
            if (confirmed is not null)
            {
                if (element is not null && firstKey && !confirmed.Equals(element))
                {
                    throw Failure.Refused(Codes.ActionFailed, "the field lost keyboard focus before typing began, so nothing was typed");
                }

                next = confirmed;
            }
            else if (element is not null)
            {
                if (!ElementHoldsFocus(element, null))
                {
                    throw Failure.Refused(Codes.ActionFailed, firstKey
                        ? "the field lost keyboard focus before typing began, so nothing was typed"
                        : "typing stopped: the control lost keyboard focus and the app reports no focused element");
                }

                next = element;
            }
            else
            {
                next = null;
            }

            changed = !Same(next, previous);
            if ((changed || firstKey) && next is not null)
            {
                if (!InWindow(next))
                {
                    throw Failure.Refused(Codes.ActionFailed, firstKey
                        ? "the control that has keyboard focus belongs to another window or status item; nothing was typed"
                        : "typing stopped: keyboard focus moved to another window or status item");
                }

                if (IsDisabled(next))
                {
                    throw Failure.Refused(Codes.ActionFailed, firstKey
                        ? "the control that has keyboard focus is disabled; nothing was typed"
                        : "the control that has keyboard focus is disabled");
                }
            }

            return next;
        }
    }
}
