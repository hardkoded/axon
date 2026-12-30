using System.Runtime.InteropServices;
using System.Text;

namespace Makomatic.Internal;

/// <summary>Where an event goes: into one process's event queue, or through the HID system, as physical input.</summary>
internal readonly record struct Route(int? Pid)
{
    /// <summary>Through the HID system, as physical input.</summary>
    public static Route Physical => new(null);

    /// <summary>Into one process's event queue.</summary>
    public static Route Process(int pid) => new(pid);
}

/// <summary>What a pointer does at a point: a move alone, or a move and <see cref="Count"/> clicks.</summary>
internal readonly record struct Pointer(bool Clicks, bool Right, long Count)
{
    public static Pointer Move => new(false, false, 0);

    public static Pointer Click(bool right, long count) => new(true, right, count);
}

/// <summary>A parsed combo: its key and modifier flags.</summary>
internal sealed class Combo
{
    internal Combo(ushort code, char? character, char? @base, ulong flags)
    {
        Code = code;
        Character = character;
        Base = @base;
        Flags = flags;
    }

    /// <summary>The key's virtual key code.</summary>
    internal ushort Code { get; }

    /// <summary>The character the key types, if any.</summary>
    internal char? Character { get; }

    /// <summary>The character the key types without Shift: a menu lists Command-Shift-1 as <c>1</c> with the Shift bit, not as <c>!</c>.</summary>
    internal char? Base { get; }

    /// <summary>The modifiers, as <c>CGEventFlags</c>.</summary>
    internal ulong Flags { get; }

    /// <summary>
    /// The key equivalent a menu item lists for this combo: its character and its other modifiers as accessibility
    /// writes them (<see cref="Input.MenuShift"/>, <see cref="Input.MenuOption"/>, <see cref="Input.MenuControl"/>).
    /// <c>null</c> without Command, or for a key that types no character.
    /// </summary>
    internal (char Character, long Modifiers)? MenuEquivalent()
    {
        if ((Flags & Input.Command) == 0) return null;
        if (Base is not { } character) return null;
        long modifiers = 0;
        if ((Flags & Input.Shift) != 0) modifiers |= Input.MenuShift;
        if ((Flags & Input.Alternate) != 0) modifiers |= Input.MenuOption;
        if ((Flags & Input.Control) != 0) modifiers |= Input.MenuControl;
        return (char.ToLowerInvariant(character), modifiers);
    }

    /// <summary>
    /// Whether the combo is Copy or Cut, Command-C or Command-X with no other modifier, which an app answers by
    /// writing the general pasteboard.
    /// </summary>
    internal bool WritesClipboard => MenuEquivalent() is ('c' or 'x', 0);
}

/// <summary>
/// Keyboard and pointer events. A key or text either goes to one process (<c>CGEventPostToPid</c>, which its key
/// window receives while the app stays in the background) or, with physical input, through the HID system like a
/// real keyboard. Pointer events are always physical: a click carries only a point on screen.
/// </summary>
internal static unsafe partial class Input
{
    private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    /// <summary>The <c>CGEventFlags</c> of the modifiers.</summary>
    internal const ulong Shift = 0x20000, Control = 0x40000, Alternate = 0x80000, Command = 0x100000;

    /// <summary>The bits accessibility writes for a menu item's modifiers besides Command (<c>kAXMenuItemModifier*</c>).</summary>
    internal const long MenuShift = 1, MenuOption = 2, MenuControl = 4;

    /// <summary>Command, Control, or Option: the modifiers that make a key a shortcut.</summary>
    private const ulong Shortcut = Command | Control | Alternate;

    /// <summary><c>kCGEventSourceStateHIDSystemState</c>.</summary>
    private const int HidSystemState = 1;

    /// <summary><c>kCGHIDEventTap</c>.</summary>
    private const uint HidTap = 0;

    /// <summary><c>kCGMouseEventClickState</c>.</summary>
    private const uint ClickState = 1;

    private const uint LeftMouseDown = 1, LeftMouseUp = 2, RightMouseDown = 3, RightMouseUp = 4, MouseMoved = 5;
    private const uint LeftButton = 0, RightButton = 1, CenterButton = 2;
    private const uint LeftMouseDragged = 6, RightMouseDragged = 7, OtherMouseDown = 25, OtherMouseUp = 26, OtherMouseDragged = 27;

    /// <summary><c>kCGMouseEventNumber</c>, <c>kCGMouseEventButtonNumber</c>, <c>kCGMouseEventDeltaX</c> and <c>DeltaY</c>.</summary>
    private const uint EventNumber = 0, ButtonNumber = 3, DeltaX = 4, DeltaY = 5;
    private const ushort ReturnKey = 36, TabKey = 48;

    [LibraryImport(Graphics)] private static partial nint CGEventSourceCreate(int state);
    [LibraryImport(Graphics)] private static partial nint CGEventCreateKeyboardEvent(nint source, ushort code, [MarshalAs(UnmanagedType.U1)] bool down);
    [LibraryImport(Graphics)] private static partial nint CGEventCreateMouseEvent(nint source, uint type, CGPoint point, uint button);
    [LibraryImport(Graphics)] private static partial void CGEventSetFlags(nint @event, ulong flags);
    [LibraryImport(Graphics)] private static partial void CGEventKeyboardSetUnicodeString(nint @event, nuint length, char* text);
    [LibraryImport(Graphics)] private static partial void CGEventSetIntegerValueField(nint @event, uint field, long value);
    [LibraryImport(Graphics)] private static partial void CGEventPost(uint tap, nint @event);
    [LibraryImport(Graphics)] private static partial void CGEventPostToPid(int pid, nint @event);
    [LibraryImport(Graphics)] private static partial nint CGEventCreate(nint source);
    [LibraryImport(Graphics)] private static partial CGPoint CGEventGetLocation(nint @event);

    private static ushort? NamedKey(string name) => name switch
    {
        "return" or "enter" => 36,
        "tab" => 48,
        "space" => 49,
        "backspace" or "delete" => 51,
        "escape" or "esc" => 53,
        "forwarddelete" => 117,
        "home" => 115,
        "end" => 119,
        "pageup" => 116,
        "pagedown" => 121,
        "left" => 123,
        "right" => 124,
        "down" => 125,
        "up" => 126,
        "f1" => 122,
        "f2" => 120,
        "f3" => 99,
        "f4" => 118,
        "f5" => 96,
        "f6" => 97,
        "f7" => 98,
        "f8" => 100,
        "f9" => 101,
        "f10" => 109,
        "f11" => 103,
        "f12" => 111,
        _ => null,
    };

    private static ushort? CharacterKey(int character) => character switch
    {
        'a' => 0,
        's' => 1,
        'd' => 2,
        'f' => 3,
        'h' => 4,
        'g' => 5,
        'z' => 6,
        'x' => 7,
        'c' => 8,
        'v' => 9,
        'b' => 11,
        'q' => 12,
        'w' => 13,
        'e' => 14,
        'r' => 15,
        'y' => 16,
        't' => 17,
        '1' => 18,
        '2' => 19,
        '3' => 20,
        '4' => 21,
        '6' => 22,
        '5' => 23,
        '=' => 24,
        '9' => 25,
        '7' => 26,
        '-' => 27,
        '8' => 28,
        '0' => 29,
        ']' => 30,
        'o' => 31,
        'u' => 32,
        '[' => 33,
        'i' => 34,
        'p' => 35,
        'l' => 37,
        'j' => 38,
        '\'' => 39,
        'k' => 40,
        ';' => 41,
        '\\' => 42,
        ',' => 43,
        '/' => 44,
        'n' => 45,
        'm' => 46,
        '.' => 47,
        '`' => 50,
        _ => null,
    };

    /// <summary>What a key types with Shift held, on the US layout the key codes follow.</summary>
    private static char? Shifted(char character)
    {
        if (char.IsAsciiLetterLower(character)) return char.ToUpperInvariant(character);
        return character switch
        {
            '1' => '!',
            '2' => '@',
            '3' => '#',
            '4' => '$',
            '5' => '%',
            '6' => '^',
            '7' => '&',
            '8' => '*',
            '9' => '(',
            '0' => ')',
            '-' => '_',
            '=' => '+',
            '[' => '{',
            ']' => '}',
            '\\' => '|',
            ';' => ':',
            '\'' => '"',
            ',' => '<',
            '.' => '>',
            '/' => '?',
            '`' => '~',
            _ => null,
        };
    }

    /// <summary>
    /// Whether a combo's key adds Shift: a capital letter does, so it types a capital, but not under Command, Control,
    /// or Option, where it is its key alone, as on the web: <c>cmd+A</c> is Command-A.
    /// </summary>
    private static bool AddsShift(int character, ulong flags) => character is >= 'A' and <= 'Z' && (flags & Shortcut) == 0;

    /// <summary>The text with its ASCII capitals lowered, and every other character as it is.</summary>
    private static string AsciiLower(string text) =>
        string.Create(text.Length, text, static (span, source) =>
        {
            for (var index = 0; index < span.Length; index++)
            {
                var character = source[index];
                span[index] = character is >= 'A' and <= 'Z' ? (char)(character + 32) : character;
            }
        });

    /// <summary>Checks that a key combo can be pressed on this Mac's keyboard layout, and sends nothing.</summary>
    internal static void CheckCombo(string combo) => ParseCombo(combo);

    /// <summary>Parses <c>cmd+shift+a</c>: modifiers, then one key (<see cref="AddsShift"/> says when a capital letter adds Shift).</summary>
    internal static Combo ParseCombo(string combo)
    {
        var parts = combo.Split('+');
        if (parts.Length == 0) throw Failure.Refused(Codes.InvalidArgs, "an empty key combo");
        var last = parts[^1];
        ulong flags = 0;
        foreach (var modifier in parts.AsSpan(0, parts.Length - 1))
        {
            var lowered = AsciiLower(modifier);
            flags |= lowered switch
            {
                "cmd" or "command" or "meta" => Command,
                "shift" => Shift,
                "ctrl" or "control" => Control,
                "alt" or "option" => Alternate,
                _ => throw Failure.Refused(Codes.InvalidArgs, $"\"{lowered}\" is not a modifier"),
            };
        }

        // One character, which a surrogate pair is too: anything longer, or nothing, is a key's name.
        var runes = last.EnumerateRunes();
        if (runes.MoveNext() && runes.Current is var character && !runes.MoveNext())
        {
            if (AddsShift(character.Value, flags)) flags |= Shift;
            var lower = character.Value is >= 'A' and <= 'Z' ? character.Value + 32 : character.Value;
            // Checked on the character, before any key code: on another layout the US key for q types something else.
            if (lower == 'q' && (flags & Command) != 0) throw Failure.Refused(Codes.PolicyDenied, "Command-Q quits the app; end it with closeApp");
            var us = CharacterKey(lower) ?? throw Failure.Refused(Codes.ActionNotSupported, $"\"{character}\" has no key of its own");
            // Every character with a key of its own is ASCII.
            var key = (char)lower;
            // A shortcut carries only its key code, and macOS reads its character from the layout: the code must be the
            // key that types the character on this Mac's layout, in its Command layer for a Command shortcut. Text and
            // Shift keys carry their characters, as typed.
            var code = us;
            if ((flags & Shortcut) != 0)
            {
                var layer = (flags & Command) != 0 ? Layer.Command : Layer.Plain;
                var table = Layout.Characters(layer)
                    ?? throw Failure.Refused(Codes.ActionFailed, "the keyboard layout could not be read, so the shortcut's key is unknown");
                code = Layout.CodeFor(key, table)
                    ?? throw Failure.Refused(Codes.ActionNotSupported, $"no key types \"{key}\" without Shift on this Mac's keyboard layout (on AZERTY, the digits need Shift)");
            }

            // With Shift the key types its shifted character; one with none on the US layout is left to the app to work out.
            var typed = (flags & Shift) != 0 ? Shifted(key) : key;
            return new Combo(code, typed, key, flags);
        }

        var name = AsciiLower(last);
        var named = NamedKey(name) ?? throw Failure.Refused(Codes.ActionNotSupported, $"\"{last}\" is not a key");
        char? space = name == "space" ? ' ' : null;
        return new Combo(named, space, space, flags);
    }

    /// <summary>A new event source the caller releases.</summary>
    private static nint Source()
    {
        var source = CGEventSourceCreate(HidSystemState);
        return source != 0 ? source : throw Failure.Refused(Codes.Internal, "could not create an event source");
    }

    private static void Post(nint @event, Route route)
    {
        if (route.Pid is { } pid) CGEventPostToPid(pid, @event);
        else CGEventPost(HidTap, @event);
    }

    /// <summary>Presses and releases one combo.</summary>
    internal static void Press(Combo combo, Route route)
    {
        var source = Source();
        try
        {
            var plain = (combo.Flags & Shortcut) == 0;
            foreach (var down in (ReadOnlySpan<bool>)[true, false])
            {
                var @event = CGEventCreateKeyboardEvent(source, combo.Code, down);
                if (@event == 0) throw Failure.Refused(Codes.Internal, "could not create a key event");
                CGEventSetFlags(@event, combo.Flags);
                if (plain && combo.Character is { } character) CGEventKeyboardSetUnicodeString(@event, 1, &character);
                Post(@event, route);
                CF.CFRelease(@event);
                Thread.Sleep(4);
            }
        }
        finally
        {
            CF.CFRelease(source);
        }
    }

    /// <summary>One key event's worth of text to type: one character (a surrogate pair stays whole), or Return or Tab.</summary>
    internal readonly record struct Piece(PieceKind Kind, Rune Text);

    internal enum PieceKind
    {
        Text,
        Return,
        Tab,
    }

    /// <summary>
    /// Cuts text into key events, one per character as a keyboard sends them: a handler that reads each key (a field
    /// that checks every digit, or moves focus after one) sees every character. A surrogate pair is one character, so
    /// it is never split; a line break is Return (<c>\r\n</c> is one) and a tab is Tab.
    /// </summary>
    internal static List<Piece> Pieces(string text)
    {
        var pieces = new List<Piece>(text.Length);
        var afterReturn = false;
        foreach (var character in text.EnumerateRunes())
        {
            var follows = afterReturn;
            afterReturn = character.Value == '\r';
            switch (character.Value)
            {
                case '\r':
                    pieces.Add(new Piece(PieceKind.Return, default));
                    break;
                case '\n':
                    // The line feed of a `\r\n` went with its carriage return.
                    if (!follows) pieces.Add(new Piece(PieceKind.Return, default));
                    break;
                case '\t':
                    pieces.Add(new Piece(PieceKind.Tab, default));
                    break;
                default:
                    pieces.Add(new Piece(PieceKind.Text, character));
                    break;
            }
        }

        return pieces;
    }

    /// <summary>
    /// Types text as keystrokes that carry their characters, whatever the keyboard layout (<see cref="Pieces"/>).
    /// Before each event it checks <paramref name="run"/> and <paramref name="deadline"/>: a cancelled run, or one out
    /// of time, sends nothing more, so keys never keep going after the caller gave up, when another app may have taken
    /// the keyboard. <paramref name="still"/> is asked before each key too (it throws a <see cref="Failure"/> to stop
    /// the typing): a Return can open another window or app, and the keys after it must not follow the keyboard there.
    /// <paramref name="finished"/> runs once after the last key, so the caller can wait for the app to take it: a key
    /// posted to the app is only in its queue, and a read right after typing would miss it.
    /// </summary>
    internal static void TypeText(string text, Route route, Runs.Run run, Deadline deadline, Action still, Action finished)
    {
        var source = Source();
        try
        {
            // The key that types each character on this Mac's layout, and Shift when it takes Shift, so a control that
            // reads the key code sees the key a person would press; a character no key types keeps code 0, and its text
            // says what it is.
            var plain = Layout.Characters(Layer.Plain) ?? [];
            var shifted = Layout.Characters(Layer.Shift) ?? [];
            // A stop before the first key sent nothing; after it, the keys sent stay sent.
            var sent = false;
            var units = stackalloc char[2];
            foreach (var piece in Pieces(text))
            {
                // The focus check reads the app and can take a while: the cancel and the deadline are checked after it,
                // right before the key goes.
                try
                {
                    still();
                }
                catch (Failure failure)
                {
                    throw Stopped(failure, sent);
                }

                if (run.Cancelled) throw Stopped(Failure.Refused(Codes.Timeout, "typing was cancelled"), sent);
                if (deadline.Expired) throw Stopped(Failure.Refused(Codes.Timeout, "typing ran out of time"), sent);
                if (piece.Kind != PieceKind.Text)
                {
                    try
                    {
                        Press(new Combo(piece.Kind == PieceKind.Tab ? TabKey : ReturnKey, null, null, 0), route);
                    }
                    catch (Failure failure)
                    {
                        throw Stopped(failure, sent);
                    }

                    sent = true;
                    continue;
                }

                sent = true;
                var length = piece.Text.EncodeToUtf16(new Span<char>(units, 2));
                var (code, shift) = KeyCode(piece.Text, plain, shifted);
                foreach (var down in (ReadOnlySpan<bool>)[true, false])
                {
                    var @event = CGEventCreateKeyboardEvent(source, code, down);
                    if (@event == 0) throw Failure.Unconfirmed(Codes.Internal, "could not create a key event");
                    // Only the Shift the character takes: a key the user holds would otherwise ride along on an
                    // HID-state event and turn text into a shortcut.
                    CGEventSetFlags(@event, shift ? Shift : 0);
                    CGEventKeyboardSetUnicodeString(@event, (nuint)length, units);
                    Post(@event, route);
                    CF.CFRelease(@event);
                }

                Thread.Sleep(1);
            }
        }
        finally
        {
            CF.CFRelease(source);
        }

        finished();
    }

    /// <summary>A failure that stopped the typing: one after the first key says the keys sent stay sent, and may have reached the app.</summary>
    private static Failure Stopped(Failure failure, bool sent) =>
        sent ? failure.WithMessage($"{failure.Message}; the text sent before then stays sent").AsDelivered() : failure;

    /// <summary>
    /// The key a typed character takes on a layout, and whether it takes Shift: the key that types it with no
    /// modifier, else the one that types it with Shift, else code 0 with no Shift.
    /// </summary>
    internal static (ushort Code, bool Shift) KeyCode(Rune character, List<(ushort Code, char Character)> plain, List<(ushort Code, char Character)> shifted)
    {
        // A layout's tables hold no character outside the basic plane.
        if (!character.IsBmp) return (0, false);
        var unit = (char)character.Value;
        if (Layout.CodeFor(unit, plain) is { } code) return (code, false);
        return Layout.CodeFor(unit, shifted) is { } withShift ? (withShift, true) : ((ushort)0, false);
    }

    /// <summary>
    /// Moves the real pointer to a point on screen, and clicks there. <paramref name="proceed"/> is asked before the
    /// move (with 0) and before each click (with its number, from 1), and throws a <see cref="Failure"/> to stop, so
    /// nothing more is sent once the caller gave up; a failure after the move may have reached the app.
    /// </summary>
    internal static void MovePointer(double x, double y, Pointer action, Action<long> proceed)
    {
        var source = Source();
        nint moved = 0, pressed = 0, released = 0;
        try
        {
            var point = new CGPoint { X = x, Y = y };
            moved = CGEventCreateMouseEvent(source, MouseMoved, point, LeftButton);
            if (moved == 0) throw Failure.Refused(Codes.Internal, "could not create a pointer event");
            proceed(0);
            CGEventPost(HidTap, moved);
            Thread.Sleep(30);
            if (!action.Clicks) return;
            var (down, up, button) = action.Right ? (RightMouseDown, RightMouseUp, RightButton) : (LeftMouseDown, LeftMouseUp, LeftButton);
            for (long click = 1; click <= action.Count; click++)
            {
                pressed = CGEventCreateMouseEvent(source, down, point, button);
                released = CGEventCreateMouseEvent(source, up, point, button);
                if (pressed == 0 || released == 0) throw Failure.Unconfirmed(Codes.Internal, "could not create a pointer event");
                // Each click checks the caller still wants it; a button pressed is always released.
                try
                {
                    proceed(click);
                }
                catch (Failure failure)
                {
                    throw failure.AsDelivered();
                }

                foreach (var @event in (ReadOnlySpan<nint>)[pressed, released])
                {
                    CGEventSetIntegerValueField(@event, ClickState, click);
                    CGEventPost(HidTap, @event);
                    Thread.Sleep(15);
                }

                Release(ref pressed);
                Release(ref released);
            }
        }
        finally
        {
            Release(ref moved);
            Release(ref pressed);
            Release(ref released);
            CF.CFRelease(source);
        }
    }

    /// <summary>A physical button's event types and button number: down, dragged, up.</summary>
    private static (uint Down, uint Dragged, uint Up, uint Button) MouseTypes(MouseButton button) => button switch
    {
        MouseButton.Left => (LeftMouseDown, LeftMouseDragged, LeftMouseUp, LeftButton),
        MouseButton.Right => (RightMouseDown, RightMouseDragged, RightMouseUp, RightButton),
        _ => (OtherMouseDown, OtherMouseDragged, OtherMouseUp, CenterButton),
    };

    /// <summary>Where the pointer is, for a held button that must be released with no stored point; null when it cannot be read.</summary>
    internal static (double X, double Y)? CurrentCursorPoint()
    {
        var source = Source();
        nint created = 0;
        try
        {
            created = CGEventCreate(source);
            if (created == 0) return null;
            var location = CGEventGetLocation(created);
            return (location.X, location.Y);
        }
        finally
        {
            Release(ref created);
            CF.CFRelease(source);
        }
    }

    /// <summary>The whole-pixel delta between two points, from rounded endpoints so interpolated steps add up with no drift.</summary>
    internal static long RoundedDelta(double from, double to) =>
        (long)(Math.Round(to, MidpointRounding.AwayFromZero) - Math.Round(from, MidpointRounding.AwayFromZero));

    /// <summary>
    /// Moves the real pointer through <paramref name="points"/>, as moves with no button held and drags while
    /// <paramref name="drag"/> holds one. <paramref name="before"/> runs outside the tracker lock before each point (for
    /// the hit test); <paramref name="commit"/> runs the last cancel check, the post, and the last point together. A
    /// failure after the first post counts as delivered.
    /// </summary>
    internal static void MouseMove(
        IReadOnlyList<(double X, double Y)> points,
        (double X, double Y)? start,
        HeldButton? drag,
        Action<double, double> before,
        Action<(double X, double Y), Action> commit)
    {
        var source = Source();
        try
        {
            var previous = start ?? (points.Count > 0 ? points[0] : (0, 0));
            var sent = false;
            for (var index = 0; index < points.Count; index++)
            {
                var (x, y) = points[index];
                var (kind, button) = drag is { } held ? (MouseTypes(held.Button).Dragged, MouseTypes(held.Button).Button) : (MouseMoved, LeftButton);
                var moved = CGEventCreateMouseEvent(source, kind, new CGPoint { X = x, Y = y }, button);
                if (moved == 0)
                {
                    throw sent
                        ? Failure.Unconfirmed(Codes.Internal, "could not create a pointer event")
                        : Failure.Refused(Codes.Internal, "could not create a pointer event");
                }

                try
                {
                    CGEventSetIntegerValueField(moved, DeltaX, RoundedDelta(previous.X, x));
                    CGEventSetIntegerValueField(moved, DeltaY, RoundedDelta(previous.Y, y));
                    if (drag is { } pressed)
                    {
                        CGEventSetIntegerValueField(moved, EventNumber, pressed.EventNumber);
                        if (pressed.Button == MouseButton.Middle) CGEventSetIntegerValueField(moved, ButtonNumber, CenterButton);
                    }

                    try
                    {
                        before(x, y);
                        var posted = moved;
                        commit((x, y), () => CGEventPost(HidTap, posted));
                    }
                    catch (Failure failure) when (sent)
                    {
                        throw failure.AsDelivered();
                    }
                }
                finally
                {
                    Release(ref moved);
                }

                sent = true;
                previous = (x, y);
                Thread.Sleep(index == points.Count - 1 ? 20 : 8);
            }
        }
        finally
        {
            CF.CFRelease(source);
        }
    }

    /// <summary>Posts a button press at a point, with no sleep, so the caller can hold the tracker lock across it.</summary>
    internal static void PostMouseDown((double X, double Y) point, MouseButton button, long eventNumber)
    {
        var (down, _, _, number) = MouseTypes(button);
        PostButton(down, point, button, number, eventNumber);
    }

    /// <summary>Posts a held button's release at a point, with no sleep.</summary>
    internal static void PostMouseUp((double X, double Y) point, HeldButton held)
    {
        var (_, _, up, number) = MouseTypes(held.Button);
        PostButton(up, point, held.Button, number, held.EventNumber);
    }

    private static void PostButton(uint kind, (double X, double Y) point, MouseButton button, uint number, long eventNumber)
    {
        var source = Source();
        nint created = 0;
        try
        {
            created = CGEventCreateMouseEvent(source, kind, new CGPoint { X = point.X, Y = point.Y }, number);
            if (created == 0) throw Failure.Refused(Codes.Internal, "could not create a pointer event");
            CGEventSetIntegerValueField(created, ClickState, 1);
            CGEventSetIntegerValueField(created, EventNumber, eventNumber);
            if (button == MouseButton.Middle) CGEventSetIntegerValueField(created, ButtonNumber, CenterButton);
            CGEventPost(HidTap, created);
        }
        finally
        {
            Release(ref created);
            CF.CFRelease(source);
        }
    }

    private static void Release(ref nint @event)
    {
        if (@event != 0) CF.CFRelease(@event);
        @event = 0;
    }
}
