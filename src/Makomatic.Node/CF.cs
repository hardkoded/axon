using System.Runtime.InteropServices;

namespace Makomatic.Internal;

[StructLayout(LayoutKind.Sequential)]
internal struct CFRange
{
    public nint Location;
    public nint Length;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CGPoint
{
    public double X;
    public double Y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CGSize
{
    public double Width;
    public double Height;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CGRect
{
    public CGPoint Origin;
    public CGSize Size;
}

/// <summary>A rectangle in screen points, top-left origin.</summary>
internal readonly record struct Rect(double X, double Y, double Width, double Height);

/// <summary>CoreFoundation, as far as the driver uses it.</summary>
internal static unsafe partial class CF
{
    internal const string Lib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const nint Float64 = 6;

    [LibraryImport(Lib)] internal static partial void CFRelease(nint value);
    [LibraryImport(Lib)] internal static partial nint CFRetain(nint value);
    [LibraryImport(Lib)] internal static partial byte CFEqual(nint a, nint b);
    [LibraryImport(Lib)] internal static partial nuint CFHash(nint value);
    [LibraryImport(Lib), SuppressGCTransition] internal static partial nuint CFGetTypeID(nint value);
    [LibraryImport(Lib)] internal static partial nuint CFStringGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint CFBooleanGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint CFNumberGetTypeID();
    [LibraryImport(Lib)] internal static partial nuint CFArrayGetTypeID();
    [LibraryImport(Lib), SuppressGCTransition] internal static partial nint CFArrayGetCount(nint array);
    [LibraryImport(Lib), SuppressGCTransition] internal static partial nint CFArrayGetValueAtIndex(nint array, nint index);
    [LibraryImport(Lib)] internal static partial nint CFArrayCreate(nint allocator, nint* values, nint count, nint callbacks);
    [LibraryImport(Lib)] internal static partial nint CFStringCreateWithCharacters(nint allocator, char* characters, nint length);
    [LibraryImport(Lib), SuppressGCTransition] internal static partial nint CFStringGetLength(nint text);
    [LibraryImport(Lib)] internal static partial void CFStringGetCharacters(nint text, CFRange range, char* buffer);
    [LibraryImport(Lib), SuppressGCTransition] internal static partial byte CFBooleanGetValue(nint value);
    [LibraryImport(Lib)] internal static partial byte CFNumberGetValue(nint number, nint type, void* value);
    [LibraryImport(Lib)] internal static partial nint CFNumberCreate(nint allocator, nint type, void* value);
    [LibraryImport(Lib)] internal static partial nint CFDictionaryGetValue(nint dictionary, nint key);

    internal static readonly nint Library = NativeLibrary.Load(Lib);
    internal static readonly nuint StringType = CFStringGetTypeID();
    internal static readonly nuint BooleanType = CFBooleanGetTypeID();
    internal static readonly nuint NumberType = CFNumberGetTypeID();
    internal static readonly nuint ArrayType = CFArrayGetTypeID();
    internal static readonly nint True = *(nint*)NativeLibrary.GetExport(Library, "kCFBooleanTrue");
    internal static readonly nint False = *(nint*)NativeLibrary.GetExport(Library, "kCFBooleanFalse");
    private static readonly nint ArrayCallbacks = NativeLibrary.GetExport(Library, "kCFTypeArrayCallBacks");

    /// <summary>A new string the caller releases.</summary>
    internal static nint NewString(ReadOnlySpan<char> text)
    {
        fixed (char* characters = text) return CFStringCreateWithCharacters(0, characters, text.Length);
    }

    /// <summary>A new array of CoreFoundation values the caller releases.</summary>
    internal static nint NewArray(ReadOnlySpan<nint> values)
    {
        fixed (nint* pointer = values) return CFArrayCreate(0, pointer, values.Length, ArrayCallbacks);
    }

    internal static nint NewNumber(double value) => CFNumberCreate(0, Float64, &value);

    internal static string ToString(nint text)
    {
        var length = (int)CFStringGetLength(text);
        return length == 0 ? "" : string.Create(length, text, static (span, source) =>
        {
            fixed (char* buffer = span) CFStringGetCharacters(source, new CFRange { Length = span.Length }, buffer);
        });
    }

    /// <summary>The string's UTF-16 units copied into <paramref name="buffer"/>; -1 when it does not fit.</summary>
    internal static int CopyCharacters(nint text, Span<char> buffer)
    {
        var length = (int)CFStringGetLength(text);
        if (length > buffer.Length) return -1;
        if (length > 0)
        {
            fixed (char* pointer = buffer) CFStringGetCharacters(text, new CFRange { Length = length }, pointer);
        }

        return length;
    }

    /// <summary>A number as a double; false when it does not fit one exactly.</summary>
    internal static bool TryNumber(nint number, out double value)
    {
        double result = 0;
        var exact = CFNumberGetValue(number, Float64, &result) != 0;
        value = result;
        return exact;
    }

    internal static bool TryInt64(nint number, out long value)
    {
        long result = 0;
        var exact = CFNumberGetValue(number, 4, &result) != 0;
        value = result;
        return exact;
    }

    /// <summary>A static string key of a framework, such as <c>kCGWindowNumber</c>.</summary>
    internal static nint Constant(nint library, string symbol) => *(nint*)NativeLibrary.GetExport(library, symbol);
}

/// <summary>CoreFoundation strings made once and kept for the life of the process: attribute and action names.</summary>
internal static class Names
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, nint> Made = new();

    internal static nint Of(string name) => Made.TryGetValue(name, out var made) ? made : Made.GetOrAdd(name, static text => CF.NewString(text));
}
