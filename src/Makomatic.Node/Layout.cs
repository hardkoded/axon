using System.Runtime.InteropServices;

namespace Makomatic.Internal;

/// <summary>A modifier layer of a layout: what its keys type with no modifier, with Shift, or with Command.</summary>
internal enum Layer
{
    Plain,
    Shift,
    Command,
}

/// <summary>
/// The keyboard layout a shortcut is typed on. A key combo with Command, Control, or Option carries only a key code,
/// and macOS reads its character from the layout, so the code for <c>ControlOrMeta+a</c> must be the one that types
/// <c>a</c> on this Mac's layout: on French AZERTY the key that types <c>a</c> on a US keyboard types <c>q</c>.
/// </summary>
internal static unsafe partial class Layout
{
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";

    /// <summary><c>kUCKeyActionDown</c>.</summary>
    private const ushort KeyDown = 0;

    /// <summary><c>kUCKeyTranslateNoDeadKeysMask</c>: a dead key answers its own character, not nothing.</summary>
    private const uint NoDeadKeys = 1;

    /// <summary>Every virtual key code a keyboard has.</summary>
    private const ushort KeyCodes = 128;

    [LibraryImport(Carbon)] private static partial nint TISCopyCurrentASCIICapableKeyboardLayoutInputSource();
    [LibraryImport(Carbon)] private static partial nint TISGetInputSourceProperty(nint source, nint key);
    [LibraryImport(Carbon)] private static partial byte LMGetKbdType();
    [LibraryImport(Carbon)] private static partial int UCKeyTranslate(void* layout, ushort code, ushort action, uint modifiers, uint keyboardType, uint options, uint* deadKeys, nuint max, nuint* actual, char* characters);
    [LibraryImport(CF.Lib)] private static partial byte* CFDataGetBytePtr(nint data);

    private static readonly nint LayoutDataKey = CF.Constant(NativeLibrary.Load(Carbon), "kTISPropertyUnicodeKeyLayoutData");

    /// <summary>
    /// Text Input Sources aborts the process when two threads call it at once, and native calls run on a pool of
    /// threads: one read at a time.
    /// </summary>
    private static readonly Lock Reading = new();

    /// <summary>The layer's bit in UCKeyTranslate's modifier state: <c>shiftKey &gt;&gt; 8</c> or <c>cmdKey &gt;&gt; 8</c>.</summary>
    private static uint State(Layer layer) => layer switch
    {
        Layer.Shift => 2,
        Layer.Command => 1,
        _ => 0,
    };

    /// <summary>
    /// What each key code types on the current ASCII-capable layout, the one macOS matches Command shortcuts against,
    /// in one modifier layer: a layout such as Dvorak-QWERTY Command types other characters with Command held.
    /// <c>null</c> when the layout cannot be read.
    /// </summary>
    internal static List<(ushort Code, char Character)>? Characters(Layer layer)
    {
        lock (Reading)
        {
            var source = TISCopyCurrentASCIICapableKeyboardLayoutInputSource();
            if (source == 0) return null;
            List<(ushort Code, char Character)>? table = null;
            // Borrowed from the source: not released.
            var data = TISGetInputSourceProperty(source, LayoutDataKey);
            if (data != 0)
            {
                var layout = CFDataGetBytePtr(data);
                uint keyboard = LMGetKbdType();
                table = new List<(ushort Code, char Character)>();
                var buffer = stackalloc char[4];
                for (ushort code = 0; code < KeyCodes; code++)
                {
                    uint dead = 0;
                    nuint length = 0;
                    var status = UCKeyTranslate(layout, code, KeyDown, State(layer), keyboard, NoDeadKeys, &dead, 4, &length, buffer);
                    if (status != 0 || length != 1) continue;
                    // Half of a surrogate pair is no character.
                    if (!char.IsSurrogate(buffer[0])) table.Add((code, buffer[0]));
                }
            }

            CF.CFRelease(source);
            return table;
        }
    }

    /// <summary>
    /// The key code that types <paramref name="character"/> in a layout's table, the lowest when several do. A keypad
    /// key is no match: an app can tell a keypad shortcut apart, and the main keys are what a shortcut names.
    /// </summary>
    internal static ushort? CodeFor(char character, List<(ushort Code, char Character)> table)
    {
        ushort? lowest = null;
        foreach (var (code, typed) in table)
        {
            if (typed == character && !Keypad(code) && (lowest is not { } found || code < found)) lowest = code;
        }

        return lowest;
    }

    /// <summary>Whether a virtual key code is on the numeric keypad (<c>kVK_ANSI_Keypad*</c>), which every layout maps the same way.</summary>
    private static bool Keypad(ushort code) => code is 65 or 67 or 69 or 71 or 75 or 76 or 78 or (>= 81 and <= 89) or 91 or 92;
}
