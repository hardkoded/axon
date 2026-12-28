using System.Globalization;
using System.Runtime.InteropServices;

namespace Makomatic.Internal;

internal enum AxKind : byte
{
    /// <summary>No value: the slot was empty, or carried <see cref="AxValue.Error"/>.</summary>
    None,
    Text,
    Number,
    Bool,
    Element,
    Array,
    Point,
    Size,

    /// <summary>A text range: its start (<see cref="AxValue.A"/>) and length (<see cref="AxValue.B"/>), in UTF-16 units.</summary>
    Range,
    Other,
}

/// <summary>One attribute's value, decoded.</summary>
internal struct AxValue
{
    public AxKind Kind;

    /// <summary>The AX error that stands in the value's place when <see cref="Kind"/> is <see cref="AxKind.None"/>.</summary>
    public int Error;
    public string? Text;
    public double A;
    public double B;
    public Element? Element;
    public AxValue[]? Items;

    public readonly bool Has => Kind != AxKind.None;
    public readonly string? AsText => Kind == AxKind.Text ? Text : null;
    public readonly Element? AsElement => Kind == AxKind.Element ? Element : null;

    public readonly bool? AsBool => Kind switch
    {
        AxKind.Bool => A != 0,
        AxKind.Number => A != 0.0,
        _ => null,
    };

    /// <summary>The value as the text a node shows: a string as it is, a number in its shortest form.</summary>
    public readonly string? Display => Kind switch
    {
        AxKind.Text => Text,
        AxKind.Number => Ax.FormatNumber(A),
        AxKind.Bool => A != 0 ? "1" : "0",
        _ => null,
    };
}

/// <summary>
/// The accessibility API: typed attribute reads and writes, and the AX error codes. Every call is a synchronous
/// request to the app's process, bounded by the messaging timeout.
/// </summary>
internal static unsafe partial class Ax
{
    public const int Success = 0;
    public const int Failure = -25200;
    public const int IllegalArgument = -25201;
    public const int InvalidElement = -25202;
    public const int CannotComplete = -25204;
    public const int AttributeUnsupported = -25205;
    public const int ActionUnsupported = -25206;
    public const int NotImplemented = -25208;
    public const int ApiDisabled = -25211;
    public const int NoValue = -25212;

    internal const uint ValuePoint = 1;
    internal const uint ValueSize = 2;
    internal const uint ValueRange = 4;
    internal const uint ValueError = 5;

    /// <summary>How long one request to another app may take before it gives up, in seconds.</summary>
    private const float MessagingTimeoutSeconds = 1.0f;

    private const string Lib = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    [LibraryImport(Lib)] internal static partial nint AXUIElementCreateApplication(int pid);
    [LibraryImport(Lib)] internal static partial nint AXUIElementCreateSystemWide();
    [LibraryImport(Lib)] internal static partial int AXUIElementCopyAttributeValue(nint element, nint attribute, out nint value);
    [LibraryImport(Lib)] internal static partial int AXUIElementCopyAttributeValues(nint element, nint attribute, nint index, nint max, out nint values);
    [LibraryImport(Lib)] internal static partial int AXUIElementGetAttributeValueCount(nint element, nint attribute, out nint count);
    [LibraryImport(Lib)] internal static partial int AXUIElementCopyMultipleAttributeValues(nint element, nint attributes, uint options, out nint values);
    [LibraryImport(Lib)] internal static partial int AXUIElementSetAttributeValue(nint element, nint attribute, nint value);
    [LibraryImport(Lib)] internal static partial int AXUIElementIsAttributeSettable(nint element, nint attribute, out byte settable);
    [LibraryImport(Lib)] internal static partial int AXUIElementPerformAction(nint element, nint action);
    [LibraryImport(Lib)] internal static partial int AXUIElementCopyActionNames(nint element, out nint names);
    [LibraryImport(Lib)] internal static partial int AXUIElementSetMessagingTimeout(nint element, float seconds);
    [LibraryImport(Lib)] internal static partial int AXUIElementCopyElementAtPosition(nint application, float x, float y, out nint element);
    [LibraryImport(Lib)] internal static partial int AXUIElementGetPid(nint element, out int pid);
    [LibraryImport(Lib)] internal static partial nuint AXUIElementGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint AXValueGetTypeID();
    [LibraryImport(Lib)] internal static partial uint AXValueGetType(nint value);
    [LibraryImport(Lib)] internal static partial byte AXValueGetValue(nint value, uint kind, void* result);
    [LibraryImport(Lib)] internal static partial nint AXValueCreate(uint kind, void* value);
    [LibraryImport(Lib)] internal static partial byte AXIsProcessTrusted();

    /// <summary>Private, and stable since macOS 10.6: the window server's id of a window element.</summary>
    [LibraryImport(Lib)] internal static partial int _AXUIElementGetWindow(nint element, out uint id);

    internal static readonly nuint ElementType = AXUIElementGetTypeID();
    internal static readonly nuint ValueType = AXValueGetTypeID();
    private static int initialized;

    /// <summary>Whether this process may use the accessibility API.</summary>
    public static bool Trusted => AXIsProcessTrusted() != 0;

    /// <summary>
    /// Sets, once for the process, how long every request to another app may take before it fails with
    /// <see cref="CannotComplete"/>: a request to an app that hangs then ends in this time.
    /// </summary>
    public static void Init()
    {
        if (Interlocked.Exchange(ref initialized, 1) != 0) return;
        var system = AXUIElementCreateSystemWide();
        if (system == 0) return;
        AXUIElementSetMessagingTimeout(system, MessagingTimeoutSeconds);
        CF.CFRelease(system);
    }

    /// <summary>A number as a node shows it: <c>1</c>, not <c>1.0</c>, and never in exponent form.</summary>
    public static string FormatNumber(double number)
    {
        if (double.IsNaN(number)) return "NaN";
        if (double.IsInfinity(number)) return number > 0 ? "inf" : "-inf";
        if (Math.Truncate(number) == number && Math.Abs(number) < 1e15) return ((long)number).ToString(CultureInfo.InvariantCulture);
        var shortest = number.ToString("R", CultureInfo.InvariantCulture);
        var exponentAt = shortest.IndexOf('E');
        if (exponentAt < 0) return shortest;
        // The shortest digits that round-trip, written out in full.
        var exponent = int.Parse(shortest.AsSpan(exponentAt + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var mantissa = shortest.AsSpan(0, exponentAt);
        var negative = mantissa[0] == '-';
        if (negative) mantissa = mantissa[1..];
        var point = mantissa.IndexOf('.');
        var digits = point < 0 ? mantissa.ToString() : string.Concat(mantissa[..point], mantissa[(point + 1)..]);
        var pointAt = (point < 0 ? mantissa.Length : point) + exponent;
        string text;
        if (pointAt <= 0) text = "0." + new string('0', -pointAt) + digits;
        else if (pointAt >= digits.Length) text = digits + new string('0', pointAt - digits.Length);
        else text = string.Concat(digits.AsSpan(0, pointAt), ".", digits.AsSpan(pointAt));
        return negative ? "-" + text : text;
    }

    /// <summary>A readable name for an AX error, for messages.</summary>
    public static string Describe(int error) => error switch
    {
        Failure => "the app's accessibility answered with a failure",
        IllegalArgument => "the app refused the value",
        InvalidElement => "the element no longer exists",
        CannotComplete => "the app did not answer in time",
        AttributeUnsupported => "the element has no such attribute",
        ActionUnsupported => "the element does not take that action",
        NotImplemented => "the app does not implement accessibility for it",
        ApiDisabled => "accessibility is not allowed for this process",
        NoValue => "the attribute has no value",
        _ => "the accessibility request failed",
    };

    /// <summary>Decodes one CoreFoundation value; an AX error a batch read put in the value's place comes back as <see cref="AxValue.Error"/>.</summary>
    internal static AxValue Decode(nint value)
    {
        if (value == 0) return new AxValue { Error = NoValue };
        var kind = CF.CFGetTypeID(value);
        if (kind == CF.StringType) return new AxValue { Kind = AxKind.Text, Text = CF.ToString(value) };
        if (kind == CF.BooleanType) return new AxValue { Kind = AxKind.Bool, A = CF.CFBooleanGetValue(value) };
        if (kind == CF.NumberType) return CF.TryNumber(value, out var number) ? new AxValue { Kind = AxKind.Number, A = number } : new AxValue { Kind = AxKind.Other };
        if (kind == ElementType) return new AxValue { Kind = AxKind.Element, Element = Element.Retained(value) };
        if (kind == CF.ArrayType)
        {
            var count = (int)CF.CFArrayGetCount(value);
            var items = new List<AxValue>(Math.Max(count, 0));
            for (var index = 0; index < count; index++)
            {
                var item = Decode(CF.CFArrayGetValueAtIndex(value, index));
                if (item.Has) items.Add(item);
            }

            return new AxValue { Kind = AxKind.Array, Items = items.ToArray() };
        }

        if (kind != ValueType) return new AxValue { Kind = AxKind.Other };
        switch (AXValueGetType(value))
        {
            case ValuePoint:
                CGPoint point = default;
                AXValueGetValue(value, ValuePoint, &point);
                return new AxValue { Kind = AxKind.Point, A = point.X, B = point.Y };
            case ValueSize:
                CGSize size = default;
                AXValueGetValue(value, ValueSize, &size);
                return new AxValue { Kind = AxKind.Size, A = size.Width, B = size.Height };
            case ValueRange:
                CFRange range = default;
                AXValueGetValue(value, ValueRange, &range);
                return new AxValue { Kind = AxKind.Range, A = Math.Max(range.Location, 0), B = Math.Max(range.Length, 0) };
            case ValueError:
                var error = 0;
                AXValueGetValue(value, ValueError, &error);
                return new AxValue { Error = error };
            default:
                return new AxValue { Kind = AxKind.Other };
        }
    }
}

/// <summary>An owned accessibility element: an immutable token naming an element in another process.</summary>
internal sealed unsafe class Element : IEquatable<Element>, IDisposable
{
    private nint handle;

    private Element(nint owned) => handle = owned;

    ~Element() => Release();

    /// <summary>The raw <c>AXUIElementRef</c>. The caller keeps this element alive (<see cref="GC.KeepAlive"/>) across the native call it passes it to: the finalizer releases it.</summary>
    public nint Handle => handle;

    /// <summary>Takes over a reference the caller owns.</summary>
    public static Element Owned(nint value) => new(value);

    /// <summary>Wraps a reference the caller borrowed, retaining it.</summary>
    public static Element Retained(nint value) => new(CF.CFRetain(value));

    /// <summary>The element for an app's process.</summary>
    public static Element Application(int pid) => new(Ax.AXUIElementCreateApplication(pid));

    /// <summary>The system-wide element: what it finds at a point is whatever is on top there, of any app.</summary>
    public static Element SystemWide() => new(Ax.AXUIElementCreateSystemWide());

    /// <summary>Another owner of the same element.</summary>
    public Element Clone()
    {
        var clone = Retained(handle);
        GC.KeepAlive(this);
        return clone;
    }

    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    private void Release()
    {
        var owned = Interlocked.Exchange(ref handle, 0);
        if (owned != 0) CF.CFRelease(owned);
    }

    public bool Equals(Element? other)
    {
        var equal = other is not null && (handle == other.handle || CF.CFEqual(handle, other.handle) != 0);
        GC.KeepAlive(this);
        GC.KeepAlive(other);
        return equal;
    }
    public override bool Equals(object? other) => Equals(other as Element);
    public override int GetHashCode()
    {
        var result = (int)CF.CFHash(handle);
        GC.KeepAlive(this);
        return result;
    }

    /// <summary>
    /// A key naming a sheet or window as a string the engine can hand back: its window server id, else <c>ax-</c> and
    /// the element's hash, which CoreFoundation keeps equal for elements that are equal.
    /// </summary>
    public string SheetKey
    {
        get
        {
            var result = WindowId is { } id ? id.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"ax-{CF.CFHash(handle):x}";
            GC.KeepAlive(this);
            return result;
        }
    }

    /// <summary>One attribute. The error is <see cref="Ax.NoValue"/> or <see cref="Ax.AttributeUnsupported"/> when it has none.</summary>
    public int Attribute(string name, out AxValue value)
    {
        value = default;
        var error = Ax.AXUIElementCopyAttributeValue(handle, Names.Of(name), out var raw);
        GC.KeepAlive(this);
        if (error != Ax.Success) return error;
        if (raw == 0) return Ax.NoValue;
        value = Ax.Decode(raw);
        CF.CFRelease(raw);
        return value.Has ? Ax.Success : value.Error;
    }

    /// <summary>
    /// Several attributes in one request, each without a value when it has none. Fails when the whole request failed,
    /// the element is gone, or the app did not answer one of them in time.
    /// </summary>
    public int Attributes(ReadOnlySpan<string> names, out AxValue[] values)
    {
        values = new AxValue[names.Length];
        Span<nint> keys = stackalloc nint[names.Length];
        for (var index = 0; index < names.Length; index++) keys[index] = Names.Of(names[index]);
        var array = CF.NewArray(keys);
        var error = Ax.AXUIElementCopyMultipleAttributeValues(handle, array, 0, out var raw);
        GC.KeepAlive(this);
        CF.CFRelease(array);
        if (error != Ax.Success) return error;
        if (raw == 0) return Ax.Success;
        var count = (int)CF.CFArrayGetCount(raw);
        var failed = Ax.Success;
        for (var index = 0; index < names.Length; index++)
        {
            values[index] = index < count ? Ax.Decode(CF.CFArrayGetValueAtIndex(raw, index)) : new AxValue { Error = Ax.NoValue };
            if (failed == Ax.Success && !values[index].Has && values[index].Error is Ax.InvalidElement or Ax.CannotComplete) failed = values[index].Error;
        }

        CF.CFRelease(raw);
        return failed;
    }

    /// <summary>How many values an array attribute holds.</summary>
    public int Count(string name, out int count)
    {
        var error = Ax.AXUIElementGetAttributeValueCount(handle, Names.Of(name), out var raw);
        GC.KeepAlive(this);
        count = error == Ax.Success ? (int)Math.Max(raw, 0) : 0;
        return error;
    }

    /// <summary>Up to <paramref name="max"/> elements of an array attribute, from the first.</summary>
    public int Elements(string name, int max, out Element[] elements)
    {
        elements = [];
        var error = Ax.AXUIElementCopyAttributeValues(handle, Names.Of(name), 0, max, out var raw);
        GC.KeepAlive(this);
        if (error != Ax.Success) return error;
        if (raw == 0) return Ax.Success;
        elements = ElementsOf(raw);
        CF.CFRelease(raw);
        return Ax.Success;
    }

    /// <summary>The elements of a CoreFoundation array, leaving out anything else it holds.</summary>
    internal static Element[] ElementsOf(nint array)
    {
        if (CF.CFGetTypeID(array) != CF.ArrayType) return [];
        var count = (int)CF.CFArrayGetCount(array);
        var found = new Element[count];
        var kept = 0;
        for (var index = 0; index < count; index++)
        {
            var item = CF.CFArrayGetValueAtIndex(array, index);
            if (item != 0 && CF.CFGetTypeID(item) == Ax.ElementType) found[kept++] = Retained(item);
        }

        if (kept != count) Array.Resize(ref found, kept);
        return found;
    }

    public string? Text(string name) => Attribute(name, out var value) == Ax.Success ? value.AsText : null;
    public bool? Boolean(string name) => Attribute(name, out var value) == Ax.Success ? value.AsBool : null;
    public Element? ElementOf(string name) => Attribute(name, out var value) == Ax.Success ? value.AsElement : null;

    /// <summary>The element's frame in screen points, top-left origin.</summary>
    public Rect? Frame => ReadFrame(out var frame) == Ax.Success ? frame : null;

    /// <summary>
    /// The frame, failing with <see cref="Ax.CannotComplete"/> when the app did not answer in time and with
    /// <see cref="Ax.InvalidElement"/> when the element is gone: neither is proof the element has no frame.
    /// </summary>
    public int ReadFrame(out Rect? frame)
    {
        frame = null;
        var error = Attributes(["AXPosition", "AXSize"], out var values);
        if (error is Ax.CannotComplete or Ax.InvalidElement) return error;
        if (error != Ax.Success) return Ax.Success;
        if (values[0].Kind == AxKind.Point && values[1].Kind == AxKind.Size) frame = new Rect(values[0].A, values[0].B, values[1].A, values[1].B);
        return Ax.Success;
    }

    public int Settable(string name, out bool settable)
    {
        var error = Ax.AXUIElementIsAttributeSettable(handle, Names.Of(name), out var raw);
        GC.KeepAlive(this);
        settable = error == Ax.Success && raw != 0;
        return error;
    }

    public int SetText(string name, string value)
    {
        var text = CF.NewString(value);
        var error = Set(name, text);
        CF.CFRelease(text);
        return error;
    }

    public int SetBool(string name, bool value) => Set(name, value ? CF.True : CF.False);

    public int SetNumber(string name, double value)
    {
        var number = CF.NewNumber(value);
        var error = Set(name, number);
        CF.CFRelease(number);
        return error;
    }

    /// <summary>Sets a text range attribute, such as <c>AXSelectedTextRange</c>, in UTF-16 units.</summary>
    public int SetRange(string name, int location, int length)
    {
        var range = new CFRange { Location = location, Length = length };
        var value = Ax.AXValueCreate(Ax.ValueRange, &range);
        if (value == 0) return Ax.Failure;
        var error = Set(name, value);
        CF.CFRelease(value);
        return error;
    }

    public int SetElements(string name, ReadOnlySpan<Element> values)
    {
        Span<nint> raw = values.Length <= 64 ? stackalloc nint[values.Length] : new nint[values.Length];
        for (var index = 0; index < values.Length; index++) raw[index] = values[index].handle;
        var array = CF.NewArray(raw);
        var error = Set(name, array);
        CF.CFRelease(array);
        return error;
    }

    public int Set(string name, nint value)
    {
        var result = Ax.AXUIElementSetAttributeValue(handle, Names.Of(name), value);
        GC.KeepAlive(this);
        return result;
    }

    public int Perform(string action)
    {
        var result = Ax.AXUIElementPerformAction(handle, Names.Of(action));
        GC.KeepAlive(this);
        return result;
    }

    /// <summary>The names of the actions the element takes.</summary>
    public int Actions(out string[] names)
    {
        names = [];
        var error = Ax.AXUIElementCopyActionNames(handle, out var raw);
        GC.KeepAlive(this);
        if (error != Ax.Success) return error;
        if (raw == 0) return Ax.Success;
        if (CF.CFGetTypeID(raw) == CF.ArrayType)
        {
            var count = (int)CF.CFArrayGetCount(raw);
            var found = new List<string>(count);
            for (var index = 0; index < count; index++)
            {
                var item = CF.CFArrayGetValueAtIndex(raw, index);
                if (item != 0 && CF.CFGetTypeID(item) == CF.StringType) found.Add(CF.ToString(item));
            }

            names = found.ToArray();
        }

        CF.CFRelease(raw);
        return Ax.Success;
    }

    /// <summary>Sets this element's own messaging timeout, for a request expected to wait (an action that opens a menu).</summary>
    public void SetTimeout(float seconds)
    {
        Ax.AXUIElementSetMessagingTimeout(handle, seconds);
        GC.KeepAlive(this);
    }

    /// <summary>The id of the process the element belongs to.</summary>
    public int? Pid
    {
        get
        {
            int? result = Ax.AXUIElementGetPid(handle, out var pid) == Ax.Success ? pid : null;
            GC.KeepAlive(this);
            return result;
        }
    }

    /// <summary>The window server's id of a window element.</summary>
    public uint? WindowId
    {
        get
        {
            uint? result = Ax._AXUIElementGetWindow(handle, out var id) == Ax.Success && id != 0 ? id : null;
            GC.KeepAlive(this);
            return result;
        }
    }

    /// <summary>
    /// The element at a point on screen, of this app, or of any app on the system-wide element: none when none is
    /// there, an error when the app did not answer.
    /// </summary>
    public int ElementAt(double x, double y, out Element? element)
    {
        element = null;
        var error = Ax.AXUIElementCopyElementAtPosition(handle, (float)x, (float)y, out var raw);
        GC.KeepAlive(this);
        if (error == Ax.Success && raw != 0) element = Owned(raw);
        return error is Ax.Success or Ax.NoValue ? Ax.Success : error;
    }
}
