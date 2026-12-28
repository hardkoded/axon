using System.Globalization;

namespace Makomatic.Internal;

/// <summary>A control's state and value: a box checked or unchecked, a stepper stepped, a field's text set or selected.</summary>
internal static partial class Actions
{
    /// <summary>The states a box can show: off, on, and mixed.</summary>
    private const int BoxStates = 3;

    /// <summary>The most presses a stepper gets to reach a value.</summary>
    private const int MaxSteps = 500;

    /// <summary>The gap between 1 and the next double above it.</summary>
    private const double MachineEpsilon = 2.220446049250313e-16;

    /// <summary>
    /// Whether an uncheck asks a selected radio button to clear itself, which only selecting another does: a press
    /// would run its handler and leave it selected.
    /// </summary>
    private static bool ClearsOnlyByAnother(string role, bool wanted, int? shown) => role == "radiobutton" && !wanted && shown == 1;

    private static void Check(Element element, bool wanted, Deadline deadline)
    {
        // A press on anything but a box would run its handler (a submit, a delete) before the check could fail.
        var (_, role) = RoleOf(element, "check");
        if (!Roles.Toggleable(role)) throw Failure.Refused(Codes.ActionNotSupported, $"a {role} has no checked state to set");
        var target = wanted ? 1 : 0;
        var what = wanted ? "check" : "uncheck";
        var shown = Read();
        if (shown != target)
        {
            // A disabled AppKit box acknowledges a press and ignores it: wait for it to be enabled, then read it
            // again, as the app may have set it meanwhile. A box that already shows the state asked for is left alone,
            // disabled or not.
            Enabled(element, deadline, what);
            shown = Read();
        }

        // A box whose state cannot be read may already show the one asked for: a press would turn it the other way.
        // Both refusals come before the scroll below, as a refusal says nothing reached the app.
        if (shown is null)
        {
            throw Failure.Refused(Codes.ActionNotSupported, $"the {role} shows no checked state the engine can read, so pressing it could undo the one asked for");
        }

        if (ClearsOnlyByAnother(role, wanted, shown))
        {
            throw Failure.Refused(Codes.ActionFailed, "a selected radio button is cleared only by selecting another one; nothing was pressed");
        }

        // A box a scroll area holds out of view is pressed all the same through accessibility, out of the user's reach.
        var scrolled = shown != target && Reveal(element, deadline, what);
        if (scrolled)
        {
            // The list moved: the app may have set the box as it came into view, and a press now could undo that.
            shown = AfterScroll(true, Read);
            if (shown == target) return;
            if (shown is null)
            {
                throw Failure.Unconfirmed(Codes.ActionFailed, $"the {role}'s state could not be read once it was scrolled into view, so it was not pressed");
            }
        }

        var reached = AfterScroll(scrolled, () => PressToState(
            target,
            shown,
            () => Perform(element, "AXPress", what),
            () =>
            {
                var before = shown;
                Until(deadline, () => ToggleState(element) != before);
                shown = ToggleState(element);
                return shown;
            }));
        if (!reached) throw Failure.Unconfirmed(Codes.ActionFailed, $"the box is still not {(wanted ? "checked" : "unchecked")}");

        int? Read()
        {
            var error = element.Attribute("AXValue", out var value);
            if (error is Ax.CannotComplete or Ax.InvalidElement) throw Unread(error, what);
            return error == Ax.Success ? Snapshot.ParseToggle(value) : null;
        }
    }

    /// <summary>
    /// Presses a box until it shows <paramref name="target"/>, at most once per state it can show: an AppKit box goes
    /// mixed, on, off, so unchecking a mixed box takes two presses. <paramref name="settle"/> waits for the state a
    /// press led to. It stops early when the state cannot be read or a press changed nothing, so a box that does not
    /// answer is not pressed again and again. A failed first press sent nothing; a failed later one follows a press
    /// that landed. A press that answered with an error but may have landed is judged by the state it led to: a
    /// SwiftUI control in a sheet answers its first press so.
    /// </summary>
    private static bool PressToState(int target, int? shown, Action press, Func<int?> settle)
    {
        if (shown == target) return true;
        var before = shown;
        for (var attempt = 0; attempt < BoxStates; attempt++)
        {
            Failure? pressed = null;
            try
            {
                press();
            }
            catch (Failure failure)
            {
                pressed = attempt == 0 ? failure : failure.AsDelivered();
            }

            if (pressed is { Delivered: false }) throw pressed;
            var now = settle();
            if (now == target) return true;
            if (now is null || now == before) return pressed is null ? false : throw pressed;
            before = now;
        }

        return false;
    }

    /// <summary>
    /// Whether two stepper values are the same number: a step of 0.1 sums to 0.30000000000000004, not 0.3.
    /// <paramref name="step"/>, once a press showed it, bounds the tolerance to half a step, so no rounding allowance
    /// hides a whole step.
    /// </summary>
    private static bool SameNumber(double a, double b, double? step)
    {
        // Whole numbers a float holds exactly compare exactly: a step of 1 apart is a step, however large the value (a
        // Unix time in microseconds). Others compare up to a few hundred float epsilons of the larger, the error of
        // summing fractional steps such as 0.1.
        const double Exact = 9_007_199_254_740_992.0;
        if (Math.Truncate(a) == a && Math.Truncate(b) == b && Math.Abs(a) <= Exact && Math.Abs(b) <= Exact) return a == b;
        var rounding = MachineEpsilon * 256.0 * Math.Max(Math.Max(Math.Abs(a), Math.Abs(b)), 1.0);
        return Math.Abs(a - b) <= (step is { } size ? Math.Min(rounding, Math.Abs(size) / 2.0) : rounding);
    }

    /// <summary>
    /// Steps a value toward <paramref name="target"/>, one increment or decrement at a time, until it shows it. It
    /// stops when the value cannot be read or a step changed nothing. When a step goes past the target (the step does
    /// not divide the distance), it steps back to the value it started from, so a value the stepper cannot take leaves
    /// it as it was. It never steps past <paramref name="deadline"/>: the steps sent by then stay sent, delivered but
    /// unverified. A failed first step sent nothing; a failed later one follows steps that landed. A step that
    /// answered with an error but may have landed is judged by the value it led to.
    ///
    /// A start within rounding of the target, but not equal to it, may be the target summed by earlier steps or a
    /// value a small step away from it: one step tells which, and when it was the target, a step back puts it as it was.
    ///
    /// Its failures name no value: the target may be a secret, and the ledger that redacts one does not match it
    /// re-parsed as a number (<c>0042</c> as <c>42</c>), nor the stepper's values a step from it.
    /// </summary>
    private static bool StepTo(double target, double? shown, Deadline deadline, Action<bool> step, Func<double?> settle)
    {
        if (shown is not { } start) return false;
        if (start == target) return true;
        var probing = SameNumber(start, target, null);
        double? size = null;
        var now = start;
        for (var attempt = 0; attempt < MaxSteps; attempt++)
        {
            if (!(probing && attempt == 0) && SameNumber(now, target, size)) return true;
            if (deadline.Expired)
            {
                var late = Failure.Refused(Codes.Timeout, "the stepper ran out of time before it reached the value");
                throw attempt == 0 ? late : late.AsDelivered();
            }

            var up = now < target;
            Failure? stepped = null;
            try
            {
                step(up);
            }
            catch (Failure failure)
            {
                stepped = attempt == 0 ? failure : failure.AsDelivered();
            }

            if (stepped is { Delivered: false }) throw stepped;
            if (settle() is not { } next) return stepped is null ? false : throw stepped;
            // A press that changed nothing leaves the very number it found: any difference is a step, however small.
            if (next == now) return stepped is null ? false : throw stepped;
            // A step that went the other way wrapped around the stepper's range: stepping on would only cycle through it.
            if ((up && next < now) || (!up && next > now))
            {
                throw Failure.Unconfirmed(Codes.ActionFailed, "the stepper went the other way on a step toward the value: it wraps, and cannot reach the value");
            }

            size = Math.Abs(next - now);
            var startWasTarget = probing && attempt == 0 && SameNumber(start, target, size);
            if (startWasTarget || (!SameNumber(next, target, size) && ((up && next > target) || (!up && next < target))))
            {
                // Put back the value it had before the fill, a step at a time: a fill the stepper cannot take must not
                // leave it changed. As many steps back as went forward, and none more once a step changes nothing.
                var value = next;
                for (var back = 0; back <= attempt; back++)
                {
                    if (SameNumber(value, start, size)) break;
                    try
                    {
                        step(!up);
                    }
                    catch (Failure)
                    {
                        break;
                    }

                    if (settle() is { } settled && !SameNumber(settled, value, size)) value = settled;
                    else break;
                }

                if (startWasTarget)
                {
                    return SameNumber(value, start, size)
                        ? true
                        : throw Failure.Unconfirmed(Codes.ActionFailed, "the stepper already showed about the value; a step to tell it from the value left it changed");
                }

                var past = Failure.Unconfirmed(Codes.ActionFailed, "the stepper's step goes past the value");
                throw SameNumber(value, start, size)
                    ? past.WithMessage($"{past.Message}; it was stepped back to where it started")
                    : past.WithMessage($"{past.Message}, and could not be stepped back to where it started");
            }

            now = next;
        }

        return SameNumber(now, target, size);
    }

    /// <summary>
    /// The number a stepper shows, from its <c>AXValue</c>. A read the app did not answer in time, or of an element
    /// that is gone, is no proof the stepper shows no number: it fails before anything is sent, a stall as one a retry
    /// may get past. A value that is no number is <c>null</c>.
    /// </summary>
    private static double? ShownNumber(Element element, string what)
    {
        var error = element.Attribute("AXValue", out var value);
        if (error is Ax.CannotComplete or Ax.InvalidElement) throw Unread(error, what);
        return error == Ax.Success && value.Kind == AxKind.Number ? value.A : null;
    }

    /// <summary>A number attribute's value now; <c>null</c> when it has none, or the read failed.</summary>
    private static double? Number(Element element, string name) =>
        element.Attribute(name, out var value) == Ax.Success && value.Kind == AxKind.Number ? value.A : null;

    /// <summary>
    /// Whether a stepper's target lies outside the range it reports: below <paramref name="min"/> or above
    /// <paramref name="max"/>. A bound it does not report limits nothing.
    /// </summary>
    private static bool OutsideRange(double target, double? min, double? max) => (min is { } low && target < low) || (max is { } high && target > high);

    /// <summary>The number a text names, when it names a finite one: <c>NaN</c> or <c>inf</c> is no value a control can take.</summary>
    private static double? Finite(string text) =>
        double.TryParse(text.AsSpan().Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var number)
        && double.IsFinite(number)
            ? number
            : null;

    /// <summary>
    /// Whether an <c>AXValue</c> read back after a numeric write matches <paramref name="expected"/>, either exactly
    /// or as its 32-bit float round-trip: AppKit controls such as <c>NSSlider</c> can store their value as a 32-bit
    /// float, so writing <c>0.6</c> reads back as <c>0.6000000238418579</c>.
    /// </summary>
    private static bool NumericMatches(in AxValue read, double expected)
    {
        if (!double.IsFinite(expected)) return false;
        double actual;
        if (read.Kind == AxKind.Number && double.IsFinite(read.A)) actual = read.A;
        else if (read.Kind == AxKind.Text && Finite(read.Text ?? "") is { } named) actual = named;
        else return false;
        if (actual == expected) return true;
        var rounded = (float)expected;
        return float.IsFinite(rounded) && rounded != 0.0f && actual == rounded;
    }

    /// <summary>A count the app answered as a number, as a whole one: cut toward zero, and none below zero.</summary>
    private static long Units(double count) => double.IsNaN(count) || count <= 0.0 ? 0 : count >= long.MaxValue ? long.MaxValue : (long)count;

    private static void SetValue(Element element, string text, Deadline deadline)
    {
        // A disabled field takes no value: wait for it to be enabled, as a fill's actionability wait does.
        Enabled(element, deadline, "set value");
        var (axRole, role) = RoleOf(element, "set value");
        var secure = axRole == "AXSecureTextField" || element.Text("AXSubrole") == "AXSecureTextField";
        if (!Settable(element, "AXValue", "set value"))
        {
            // A stepper whose value cannot be written still steps toward a number.
            var names = ActionNames(element, "set value");
            var steps = names.Contains("AXIncrement") || names.Contains("AXDecrement");
            var current = steps ? ShownNumber(element, "set value") : null;
            if (current is { } first && Finite(text) is { } target)
            {
                // A value outside the range the stepper reports is one no step reaches: refused before any press.
                if (OutsideRange(target, Number(element, "AXMinValue"), Number(element, "AXMaxValue")))
                {
                    throw Failure.Refused(Codes.ActionFailed, $"the value is outside the range of this {role}");
                }

                // The number read above, not a second read, which a stall would turn into no number and a fill that
                // stops short without a step.
                double? shown = first;
                var reached = StepTo(
                    target,
                    shown,
                    deadline,
                    up => Perform(element, up ? "AXIncrement" : "AXDecrement", "step the value"),
                    () =>
                    {
                        var before = shown;
                        Until(deadline, () => Number(element, "AXValue") != before);
                        shown = Number(element, "AXValue");
                        return shown;
                    });
                if (reached) return;
                throw Failure.Unconfirmed(Codes.ActionFailed, $"the {role} stopped short of the value");
            }

            throw Failure.Refused(Codes.ActionNotSupported, $"the value of this {role} cannot be set");
        }

        // Whether the value is a number (a slider's), read before anything is sent: a read the app did not answer in
        // time is no proof it is text, and writing text to a number fails.
        var read = element.Attribute("AXValue", out var held);
        if (read == Ax.CannotComplete) throw Unread(read, "set value");
        var numeric = read == Ax.Success && held.Kind == AxKind.Number;
        // A field that holds focus commits its text the way typing does; one that cannot take focus still takes the
        // value. Focus moved by this call has reached the app (its handlers may have run), so a later failure is no
        // longer "nothing sent". A focus write that failed after the app took it (a focus handler that replaced the
        // field) may still have run its handlers: only a refusal shows it did not.
        var movedFocus = false;
        if (Roles.TakesText(role) && Settable(element, "AXFocused", "set value") && element.Boolean("AXFocused") != true)
        {
            Go("set value");
            var focused = element.SetBool("AXFocused", true);
            movedFocus = focused == Ax.Success || !Refuses(focused);
        }

        // The reads above can take long on a slow app; the caller may have given up since.
        try
        {
            Go("set value");
        }
        catch (Failure failure) when (movedFocus)
        {
            throw failure.AsDelivered();
        }

        var targetNumber = numeric ? Finite(text) : null;
        var written = targetNumber is { } number ? element.SetNumber("AXValue", number) : element.SetText("AXValue", text);
        // A write the app answered with anything but a refusal may have run its change handler (one that replaced the
        // field answers a gone element): only a refusal says nothing was sent.
        if (written != Ax.Success) throw movedFocus ? Refused(written, "set value").AsDelivered() : WriteFailed(written, "set value");
        if (secure)
        {
            // A secure field shows no value, but counts its characters: the count says the text landed whole (one a
            // formatter cut short does not), with no secret read. A field that counts none is taken at the write's word.
            long wanted = text.Length;
            if (SecureCount(element, out var counted) && counted is null) return;
            if (Until(deadline, () => SecureCount(element, out var now) && now == wanted)) return;
            throw Failure.Unconfirmed(Codes.ActionFailed, "the secure field did not take the whole text set");
        }

        // An empty AppKit text field may answer no value at all, which reads as empty, as the projection reads it.
        if (Until(deadline, Shows)) return;
        throw Failure.Unconfirmed(Codes.ActionFailed, "the value did not change to the text set");

        bool Shows()
        {
            var error = element.Attribute("AXValue", out var value);
            if (error == Ax.Success) return targetNumber is { } expected ? NumericMatches(value, expected) : value.Display == text;
            return error == Ax.NoValue && targetNumber is null && Roles.TakesText(role) && text.Length == 0;
        }
    }

    /// <summary>
    /// What a secure field's character count answers: <paramref name="count"/> is <c>null</c> for a field that counts
    /// none, which is taken at the write's word. <c>false</c> for a read the app did not answer in time, or for a
    /// field gone since the write (a change handler that replaced it): neither is proof the field counts none, so the
    /// fill is not confirmed by it, as a plain field's is not.
    /// </summary>
    private static bool SecureCount(Element element, out long? count)
    {
        count = null;
        var error = element.Attribute("AXNumberOfCharacters", out var value);
        if (error is Ax.CannotComplete or Ax.InvalidElement) return false;
        if (error == Ax.Success && value.Kind == AxKind.Number) count = Units(value.A);
        return true;
    }

    /// <summary>
    /// Selects all the text of a field through accessibility. A select-all key (Cmd+A) sent to an app in the
    /// background goes to its menu bar, not the field, so the delete after it would remove one character.
    /// </summary>
    private static void SelectAll(Element element, Deadline deadline)
    {
        if (!Settable(element, "AXSelectedTextRange", "select all"))
        {
            throw Failure.Refused(Codes.ActionNotSupported, "select all: the field's selection cannot be set");
        }

        // A secure field shows no value, but still counts its characters. A field with neither cannot be shown to be
        // selected whole: a range of 0 would read as done and leave its text in place.
        long length;
        var error = element.Attribute("AXNumberOfCharacters", out var counted);
        if (error == Ax.Success && counted.Kind == AxKind.Number && counted.A >= 0.0) length = Units(counted.A);
        else if (error == Ax.CannotComplete) throw Unread(error, "select all");
        else length = ValueText(element)?.Length ?? throw Failure.Refused(Codes.ActionNotSupported, "select all: the field's length cannot be read");
        Go("select all");
        var written = element.SetRange("AXSelectedTextRange", 0, (int)Math.Min(length, int.MaxValue));
        if (written != Ax.Success) throw WriteFailed(written, "select all");
        if (Until(deadline, () => element.Attribute("AXSelectedTextRange", out var range) == Ax.Success && range.Kind == AxKind.Range && range.A == 0 && range.B == length)) return;
        throw Failure.Unconfirmed(Codes.ActionFailed, "select all: the field's text did not become selected");
    }
}
